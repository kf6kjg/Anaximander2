using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;

namespace Anaximander.LiveMap.Load
{
    public static class Clock
    {
        private static readonly long T0 = Stopwatch.GetTimestamp();
        /// <summary>Milliseconds on one monotonic clock shared by every producer and subscriber in this process (the age probe's reference).</summary>
        public static long NowMs => (Stopwatch.GetTimestamp() - T0) * 1000 / Stopwatch.Frequency;
    }

    /// <summary>Everything the subscriber clients count, shared and updated concurrently.</summary>
    public sealed class Metrics
    {
        public long Messages, Bytes, Updates, Snapshots, StreamRestarts, EpochChanges, ResyncsSent, Violations, RegionDiscards, GoneRegions, DecodeFailures;
        public long Closed, ConnectFailures, Connected;
        /// <summary>Age of the probe as seen by deliberately slow or stalled clients (kept apart from <see cref="Latency"/>).</summary>
        public readonly Histogram LatencySlow = new Histogram();
        public readonly long[] LevelUpdates = new long[7];
        public readonly Histogram Latency = new Histogram();
        public readonly Histogram[] LatencyByLevel = Enumerable.Range(0, 7).Select(_ => new Histogram()).ToArray();
        /// <summary>Connect start to the first snapshot of each region (milliseconds), per region per client.</summary>
        public readonly Histogram Ttfs = new Histogram();
        /// <summary>Connect start to a snapshot or aggregate of every region the viewport holds, per client.</summary>
        public readonly Histogram Ready = new Histogram();
        /// <summary>A restarted producer's start to a snapshot of its region arriving, per client.</summary>
        public readonly Histogram Heal = new Histogram();
        public readonly ConcurrentDictionary<string, long> CloseCodes = new ConcurrentDictionary<string, long>();
        public readonly ConcurrentDictionary<string, long> ConnectFailureReasons = new ConcurrentDictionary<string, long>();
        public readonly ConcurrentQueue<string> Problems = new ConcurrentQueue<string>();

        public void Problem(string s) { if (Problems.Count < 50) { Problems.Enqueue(s); } }
        public void CountClose(string key) => CloseCodes.AddOrUpdate(key, 1, (_, v) => v + 1);
    }

    /// <summary>What the clients need from the run: the metrics, the producers' regions and the restart times.</summary>
    public sealed class RunContext
    {
        public Uri RelayBase { get; init; }
        public Metrics Metrics { get; } = new Metrics();
        public int Seed { get; init; }
        /// <summary>Region (x, y) to the clock time of the latest producer restart that clients should time their snapshot against.</summary>
        public ConcurrentDictionary<(uint, uint), long> RestartAt { get; } = new ConcurrentDictionary<(uint, uint), long>();
        public Func<(uint X0, uint Y0, uint X1, uint Y1), int> LiveRegionsIn { get; set; } = _ => 0;
        public long RunStartedMs { get; set; }
        private readonly ConcurrentDictionary<string, SocketsHttpHandler> _handlers = new ConcurrentDictionary<string, SocketsHttpHandler>();

        /// <summary>An HTTP invoker whose connections leave from the given loopback source address, so many clients look like many addresses.</summary>
        public HttpMessageInvoker InvokerFor(IPAddress source)
        {
            var h = _handlers.GetOrAdd(source.ToString(), _ => new SocketsHttpHandler
            {
                UseProxy = false, PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
                ConnectCallback = async (ctx, ct) =>
                {
                    var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        s.Bind(new IPEndPoint(source, 0));
                        await s.ConnectAsync(ctx.DnsEndPoint, ct);
                        return new NetworkStream(s, ownsSocket: true);
                    }
                    catch (Exception) { s.Dispose(); throw; }
                },
            });
            return new HttpMessageInvoker(h, disposeHandler: false);
        }

        public void DisposeHandlers()
        {
            foreach (var h in _handlers.Values) { h.Dispose(); }
            _handlers.Clear();
        }
    }

    internal sealed class RegionTrack
    {
        public uint Stream, Epoch, Layout, Level;
        public bool Ready;
        public long HealedFor = -1;
    }

    /// <summary>
    /// One subscriber client: connects from its own source address, subscribes to a viewport, reads (or does not, or reads slowly) and counts.
    /// Most clients are light (decode, count, scan motion for the clock probe); a few also feed the specification's subscriber model.
    /// </summary>
    public sealed class LoadSubscriber
    {
        private readonly RunContext _ctx;
        private readonly SubscriberGroup _g;
        private readonly int _index, _groupIndex;
        private readonly IPAddress _source;
        private readonly bool _checked;
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private Task _task = Task.CompletedTask;
        private long _stallUntilMs;
        private readonly Random _rng;
        private readonly uint _x0, _y0, _x1, _y1, _rx1, _ry1, _span;

        public LoadSubscriber(RunContext ctx, SubscriberGroup g, int groupIndex, int index, int blockWidth, int blockRows, uint originX, uint originY)
        {
            _ctx = ctx; _g = g; _groupIndex = groupIndex; _index = index;
            _checked = index < g.Checked;
            int perAddress = Math.Max(1, g.PerAddress);
            int addr = index / perAddress;
            _source = IPAddress.Parse($"127.{20 + groupIndex}.{addr / 250}.{addr % 250 + 1}");
            _rng = new Random(ctx.Seed * 100003 + groupIndex * 10007 + index);
            _span = 1u << (g.Zoom - 1);
            int tilesAcrossX = (int)Math.Max(1, (blockWidth + _span - 1) / _span), tilesAcrossY = (int)Math.Max(1, (blockRows + _span - 1) / _span);
            int tx = Math.Min(g.TilesX, tilesAcrossX), ty = Math.Min(g.TilesY, tilesAcrossY);
            while (tx * ty > 64) { if (tx >= ty) { tx--; } else { ty--; } }
            int ox = g.Placement == "origin" ? 0 : _rng.Next(0, tilesAcrossX - tx + 1);
            int oy = g.Placement == "origin" ? 0 : _rng.Next(0, tilesAcrossY - ty + 1);
            _x0 = originX + (uint)ox * _span; _y0 = originY + (uint)oy * _span;
            _x1 = _x0 + (uint)(tx - 1) * _span; _y1 = _y0 + (uint)(ty - 1) * _span;
            _rx1 = _x1 + _span - 1; _ry1 = _y1 + _span - 1;
        }

        public long Bytes, Messages;
        public volatile int CloseCode = -1;
        public volatile bool Connected;
        public int Violations, Discards;
        public string FirstProblem;
        public long ConnectedAtMs, ReadyMs = -1;
        public int Starts;
        /// <summary>The coarsest level any region update has shown this client (0 when it always got full detail).</summary>
        public volatile int MaxLevel;

        public void Start(int delayMs, long stallUntilMs = 0)
        {
            _stallUntilMs = stallUntilMs;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            Starts++;
            _task = Task.Run(() => RunAsync(delayMs, ct));
        }

        public async Task StopAsync()
        {
            _cts.Cancel();
            try { await _task; } catch (Exception) { }
        }

        public async Task RestartAsync(int delayMs)
        {
            await StopAsync();
            Start(delayMs);
        }

        private async Task RunAsync(int delayMs, CancellationToken ct)
        {
            var m = _ctx.Metrics;
            byte[] buf = null;
            try
            {
                if (delayMs > 0) { await Task.Delay(delayMs, ct); }
                long connectStart = Clock.NowMs;
                using var ws = new ClientWebSocket();
                ws.Options.AddSubProtocol(Constants.Subprotocol);
                ws.Options.CollectHttpResponseDetails = true;
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                var uri = new UriBuilder(_ctx.RelayBase) { Path = "/" + Constants.SubscriberPath }.Uri;
                try { await ws.ConnectAsync(uri, _ctx.InvokerFor(_source), ct); }
                catch (WebSocketException e)
                {
                    Interlocked.Increment(ref m.ConnectFailures);
                    m.ConnectFailureReasons.AddOrUpdate(ws.HttpStatusCode.ToString() + (ws.HttpStatusCode == 0 ? e.Message.Substring(0, Math.Min(40, e.Message.Length)) : ""), 1, (_, v) => v + 1);
                    CloseCode = -3;
                    return;
                }

                Connected = true; ConnectedAtMs = Clock.NowMs; ReadyMs = -1; CloseCode = -1;
                Interlocked.Increment(ref m.Connected);
                var tracks = new Dictionary<(uint, uint), RegionTrack>();
                var model = _checked ? new SubscriberModel() : null;
                int expected = 0, ready = 0;
                bool welcomed = false;
                long subscribedAt = 0;
                buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    while (!ct.IsCancellationRequested && (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseSent))
                    {
                        if (welcomed && _stallUntilMs != 0)
                        {
                            // A stalled client does not read: its socket buffers fill and the relay sees a subscriber that does not drain.
                            long wait = _stallUntilMs == long.MaxValue ? 250 : Math.Min(250, _stallUntilMs - Clock.NowMs);
                            if (wait > 0) { await Task.Delay((int)wait, ct); continue; }
                            _stallUntilMs = 0;
                        }

                        int len = 0;
                        ValueWebSocketReceiveResult r;
                        do
                        {
                            if (len == buf.Length)
                            {
                                var bigger = ArrayPool<byte>.Shared.Rent(buf.Length * 2);
                                Buffer.BlockCopy(buf, 0, bigger, 0, len);
                                ArrayPool<byte>.Shared.Return(buf);
                                buf = bigger;
                            }

                            r = await ws.ReceiveAsync(buf.AsMemory(len), ct);
                            if (r.MessageType == WebSocketMessageType.Close)
                            {
                                CloseCode = ws.CloseStatus.HasValue ? (int)ws.CloseStatus.Value : 1005;
                                m.CountClose(CloseCode.ToString());
                                Interlocked.Increment(ref m.Closed);
                                try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch (Exception) { }
                                return;
                            }

                            len += r.Count;
                        }
                        while (!r.EndOfMessage);

                        long tRecv = Clock.NowMs;
                        Messages++; Bytes += len;
                        Interlocked.Increment(ref m.Messages); Interlocked.Add(ref m.Bytes, len);
                        if (!Wire.TryDecode<RelayToSubscriber>(buf.AsMemory(0, len), out var msg, out var violation))
                        {
                            Interlocked.Increment(ref m.DecodeFailures);
                            m.Problem("decode: " + violation);
                            continue;
                        }

                        if (!welcomed)
                        {
                            welcomed = true;
                            if (model != null) { model.OnRelayMessage(msg, out _); }
                            var sub = new Subscribe { Zoom = (uint)_g.Zoom, TileXMin = _x0, TileYMin = _y0, TileXMax = _x1, TileYMax = _y1, Kinds = _g.Kinds };
                            model?.OnSubscribeSent(sub);
                            expected = _ctx.LiveRegionsIn((_x0, _y0, _rx1, _ry1));
                            subscribedAt = Clock.NowMs;
                            await ws.SendAsync(Wire.Encode(new SubscriberMessage { Subscribe = sub }), WebSocketMessageType.Binary, true, ct);
                            if (_g.Stalled) { _stallUntilMs = _g.StallSec > 0 ? Clock.NowMs + _g.StallSec * 1000L : long.MaxValue; }
                            continue;
                        }

                        if (model != null)
                        {
                            var v = model.OnRelayMessage(msg, out var resync);
                            if (v != null)
                            {
                                Violations++; Interlocked.Increment(ref m.Violations);
                                FirstProblem ??= v.ToString();
                                m.Problem("model: " + v);
                            }

                            foreach (var (rx, ry) in resync)
                            {
                                Discards++; Interlocked.Increment(ref m.RegionDiscards); Interlocked.Increment(ref m.ResyncsSent);
                                await ws.SendAsync(Wire.Encode(new SubscriberMessage { Resync = new Resync { GridX = rx, GridY = ry } }), WebSocketMessageType.Binary, true, ct);
                            }
                        }

                        Interlocked.Add(ref m.GoneRegions, msg.Gone.Count);
                        foreach (var g in msg.Gone) { tracks.Remove((g.GridX, g.GridY)); if (ready > 0) { ready = tracks.Values.Count(t => t.Ready); } }
                        foreach (var u in msg.Regions)
                        {
                            Process(u, tracks, tRecv, connectStart, ref ready, expected);
                        }

                        if (ReadyMs < 0 && expected > 0 && ready >= expected)
                        {
                            ReadyMs = tRecv - connectStart;
                            if (_g.ReadDelayMs == 0 && !_g.Stalled) { m.Ready.Add(ReadyMs); }
                        }

                        if (_g.ReadDelayMs > 0) { await Task.Delay(_g.ReadDelayMs, ct); }
                    }
                }
                finally
                {
                    Connected = false;
                    Interlocked.Decrement(ref m.Connected);
                    if (ws.State == WebSocketState.Open)
                    {
                        try { using var t = new CancellationTokenSource(500); await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", t.Token); } catch (Exception) { }
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { CloseCode = CloseCode == -1 ? -2 : CloseCode; if (CloseCode == -2) { _ctx.Metrics.CountClose("-2 (dropped)"); Interlocked.Increment(ref _ctx.Metrics.Closed); } }
            catch (Exception e) { _ctx.Metrics.Problem(e.GetType().Name + ": " + e.Message); }
            finally
            {
                if (buf != null) { ArrayPool<byte>.Shared.Return(buf); }
            }
        }

        private void Process(RegionUpdate u, Dictionary<(uint, uint), RegionTrack> tracks, long tRecv, long connectStart, ref int ready, int expected)
        {
            var m = _ctx.Metrics;
            var key = (u.GridX, u.GridY);
            Interlocked.Increment(ref m.Updates);
            if (!tracks.TryGetValue(key, out var t) || u.Stream != t.Stream)
            {
                if (t != null) { Interlocked.Increment(ref m.StreamRestarts); }
                t = new RegionTrack { Stream = u.Stream };
                tracks[key] = t;
            }

            uint level = Math.Min(6u, u.Level);
            Interlocked.Increment(ref m.LevelUpdates[level]);
            t.Level = level;
            if (level > MaxLevel && u.Status == 0) { MaxLevel = (int)level; }
            if (u.Params != null) { t.Layout = u.Params.Layout; }
            foreach (var f in u.Frames)
            {
                if (f.Kind == FrameKind.Snapshot || f.Kind == FrameKind.Aggregate)
                {
                    if (f.Kind == FrameKind.Snapshot)
                    {
                        Interlocked.Increment(ref m.Snapshots);
                        if (t.Epoch != 0 && f.Epoch != t.Epoch) { Interlocked.Increment(ref m.EpochChanges); }
                        t.Epoch = f.Epoch;
                    }

                    if (!t.Ready)
                    {
                        t.Ready = true;
                        ready++;
                        if (_g.ReadDelayMs == 0 && !_g.Stalled) { m.Ttfs.Add(tRecv - connectStart); }
                    }

                    if (_ctx.RestartAt.TryGetValue(key, out long at) && t.HealedFor != at && tRecv >= at && u.Status == 0)
                    {
                        t.HealedFor = at;
                        if (_g.ReadDelayMs == 0 && !_g.Stalled) { m.Heal.Add(tRecv - at); }
                    }
                }

                byte[] blob = f.Motion;
                if (blob != null && f.Kind != FrameKind.Aggregate && (t.Layout == Layout.Full || t.Layout == Layout.Coarse))
                {
                    int size = t.Layout == Layout.Full ? 11 : 7;
                    for (int off = 0; off + size <= blob.Length; off += size)
                    {
                        int z = t.Layout == Layout.Full ? blob[off + 6] | (blob[off + 7] << 8) : blob[off + 4];
                        if (!ClockProbe.IsProbe(t.Layout, z)) { continue; }
                        int x = t.Layout == Layout.Full ? blob[off + 2] | (blob[off + 3] << 8) : blob[off + 2];
                        long age = ClockProbe.AgeMs(t.Layout, x, tRecv);
                        if (_g.Stalled || _g.ReadDelayMs > 0) { m.LatencySlow.Add(age); continue; }
                        m.Latency.Add(age);
                        m.LatencyByLevel[level].Add(age);
                    }
                }
            }
        }
    }
}
