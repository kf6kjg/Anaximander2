using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.Visibility;

namespace Anaximander.LiveMap.StandIn
{
    public sealed class StandInOptions
    {
        /// <summary>The relay's base URI, ws:// or wss:// (the endpoint path is appended).</summary>
        public Uri RelayBaseUri { get; set; }
        public string ApiKey { get; set; }
        public Guid RegionUuid { get; set; } = Guid.NewGuid();
        public uint GridX { get; set; } = 1000;
        public uint GridY { get; set; } = 1000;
        public string Software { get; set; } = "stand-in/1";
        public SyntheticWorld World { get; set; }
        public ProducerCoreOptions Core { get; set; } = new ProducerCoreOptions();
        public int TickMs { get; set; } = 20;
        public int BackoffInitialMs { get; set; } = Constants.BackoffInitialMs;
        public int BackoffMaxMs { get; set; } = Constants.BackoffMaxMs;
        /// <summary>Random jitter as a fraction of the delay (0.5 = between 50% and 150%).</summary>
        public double BackoffJitter { get; set; } = 0.5;
        /// <summary>A session that stayed active this long restarts the backoff at its initial delay (protocol.md, gap B-20).</summary>
        public int BackoffResetAfterMs { get; set; } = 60_000;
        public bool EnableSprites { get; set; }
        public int HelloDeadlineMs { get; set; } = Constants.HelloDeadlineMs;
        /// <summary>Test hook: awaited before each send, to model a slow socket.</summary>
        public Func<CancellationToken, Task> BeforeSend { get; set; }
        /// <summary>The producer's monotonic clock; milliseconds.</summary>
        public Func<long> Clock { get; set; }
        /// <summary>Load hook: wake at multiples of <see cref="TickMs"/> of the session clock instead of a fixed delay after each pass, so frames keep their interval.</summary>
        public bool AlignToTick { get; set; }
    }

    /// <summary>
    /// A simulator-free producer: connects to a relay's producer endpoint, speaks the producer leg (hello, controls, snapshots, deltas, heartbeats,
    /// aggregates, pause), heals after discards and reconnects with backoff after any close.
    /// </summary>
    public sealed class StandInProducer
    {
        private readonly StandInOptions _o;
        private readonly Random _jitter = new Random();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly ConcurrentQueue<string> _log = new ConcurrentQueue<string>();
        private volatile bool _stopRequested;
        private int _retryAfterMs;

        public StandInProducer(StandInOptions options)
        {
            _o = options;
            _o.World ??= new SyntheticWorld();
        }

        private long _bytesSent, _messagesSent, _framesSent;

        /// <summary>Load hooks: producer messages handed to the socket, their encoded bytes and the frames in them, across all sessions.</summary>
        public long BytesSent => Interlocked.Read(ref _bytesSent);
        public long MessagesSent => Interlocked.Read(ref _messagesSent);
        public long FramesSent => Interlocked.Read(ref _framesSent);

        public int Connections { get; private set; }
        public int ActiveSessions { get; private set; }
        public int? LastCloseCode { get; private set; }
        public int? LastHttpStatus { get; private set; }
        public ProducerCore Core { get; private set; }
        public IEnumerable<string> Log => _log;
        public IReadOnlyList<int> BackoffDelaysMs => _delays;
        private readonly List<int> _delays = new List<int>();

        public void RequestStop() => _stopRequested = true;

        private void Note(string s) => _log.Enqueue(s);

        public async Task RunAsync(CancellationToken ct)
        {
            int attempt = 0;
            while (!ct.IsCancellationRequested && !_stopRequested)
            {
                if (_o.World.OptOuts.Region == OptOut.All || _o.World.OptOuts.Region == OptOut.Unknown && false)
                {
                    // A region opted out with "all" sends nothing: no connection, until the flag changes.
                    await Delay(200, ct);
                    continue;
                }

                long startedAt = _clock.ElapsedMilliseconds;
                bool wasActive = false;
                try
                {
                    wasActive = await RunSessionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception e) when (e is WebSocketException || e is IOException || e is System.Net.Http.HttpRequestException)
                {
                    Note("connection failed: " + e.Message);
                }

                if (ct.IsCancellationRequested || _stopRequested)
                {
                    break;
                }

                if (wasActive && _clock.ElapsedMilliseconds - startedAt >= _o.BackoffResetAfterMs)
                {
                    attempt = 0;
                }

                int delay = (int)Math.Min(_o.BackoffMaxMs, (long)_o.BackoffInitialMs << Math.Min(attempt, 20));
                delay = (int)(delay * (1 - _o.BackoffJitter + 2 * _o.BackoffJitter * _jitter.NextDouble()));
                delay = Math.Max(delay, _retryAfterMs);
                _retryAfterMs = 0;
                _delays.Add(delay);
                attempt++;
                await Delay(delay, ct);
            }
        }

        private static async Task Delay(int ms, CancellationToken ct)
        {
            try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
        }

        private Uri ProducerUri()
        {
            var b = new UriBuilder(_o.RelayBaseUri);
            string path = b.Path.EndsWith("/") ? b.Path : b.Path + "/";
            b.Path = path + Constants.ProducerPathPrefix + _o.RegionUuid.ToString("D");
            return b.Uri;
        }

        /// <summary>One connection. Returns whether it became active (the relay's hello was accepted).</summary>
        private async Task<bool> RunSessionAsync(CancellationToken ct)
        {
            Connections++;
            using var ws = new ClientWebSocket();
            ws.Options.AddSubProtocol(Constants.Subprotocol);
            ws.Options.CollectHttpResponseDetails = true;
            ws.Options.SetRequestHeader("Authorization", _o.ApiKey);
            try
            {
                await ws.ConnectAsync(ProducerUri(), ct);
            }
            catch (WebSocketException)
            {
                LastHttpStatus = (int?)ws.HttpStatusCode;
                _retryAfterMs = 0;
                if (ws.HttpResponseHeaders != null && ws.HttpResponseHeaders.TryGetValue("Retry-After", out var ra)
                    && ra.FirstOrDefault() is string raw && int.TryParse(raw, out int seconds))
                {
                    _retryAfterMs = seconds * 1000;
                }

                throw;
            }

            if (ws.SubProtocol != Constants.Subprotocol)
            {
                await CloseAsync(ws, WebSocketCloseStatus.ProtocolError, "subprotocol", ct);
                return false;
            }

            long t0 = _clock.ElapsedMilliseconds;
            long Now() => _clock.ElapsedMilliseconds - t0;

            var core = new ProducerCore(_o.Core);
            Core = core;
            byte[] nonceBytes = RandomNumberGenerator.GetBytes(8);
            ulong nonce = BitConverter.ToUInt64(nonceBytes, 0);
            if (nonce == 0) { nonce = 1; }
            var hello = new ProducerHello
            {
                Features = _o.EnableSprites ? 1ul : 0ul, MinorVersion = Constants.MinorVersion, GridX = _o.GridX, GridY = _o.GridY, RegionSizeM = Constants.RegionSizeM, SessionNonce = nonce,
                StartUnixMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Software = _o.Software,
            };
            await ws.SendAsync(Wire.Encode(new ProducerMessage { Hello = hello }), WebSocketMessageType.Binary, true, ct);

            var inbox = new BlockingCollection<RelayMessage>();
            int closeCode = 0;
            var receive = Task.Run(async () => closeCode = await ReceiveLoop(ws, inbox, ct), ct);

            bool sprites = false;
            bool active = false;
            Task sendTask = Task.CompletedTask;
            long lastTick = Now();
            try
            {
                while (!ct.IsCancellationRequested && !_stopRequested && ws.State == WebSocketState.Open)
                {
                    long now = Now();
                    while (inbox.TryTake(out var m))
                    {
                        Violation v;
                        if (m.Hello != null)
                        {
                            v = active ? Violation.Semantic("second-relay-hello", "second relay hello") : core.OnRelayHello(m.Hello, now);
                            if (v == null) { active = true; sprites = _o.EnableSprites && (m.Hello.Features & 1) != 0; ActiveSessions++; }
                        }
                        else if (!active) { v = Violation.Semantic("control-before-hello", "a control before the relay's hello"); }
                        else { v = core.OnControl(m.Control, now); }

                        if (v != null)
                        {
                            Note("closing 4000: " + v);
                            await CloseAsync(ws, (WebSocketCloseStatus)4000, v.Rule, ct);
                            return active;
                        }
                    }

                    if (!active && now > _o.HelloDeadlineMs)
                    {
                        await CloseAsync(ws, (WebSocketCloseStatus)4003, "relay hello deadline", ct);
                        return false;
                    }

                    if (active)
                    {
                        if (_o.World.OptOuts.Region == OptOut.All)
                        {
                            await CloseAsync(ws, WebSocketCloseStatus.NormalClosure, "region opted out", ct);
                            return true;
                        }

                        _o.World.Step((int)(now - lastTick));
                        core.Tick(now, () => _o.World.TakeSample());
                        if (sendTask.IsCompleted)
                        {
                            await sendTask; // surface send errors
                            var data = core.TakeMessage(now);
                            if (data != null)
                            {
                                sendTask = SendAsync(ws, data, sprites, ct);
                            }
                        }
                    }

                    lastTick = now;
                    await Task.Delay(_o.AlignToTick ? Math.Max(1, _o.TickMs - (int)(Now() % _o.TickMs)) : _o.TickMs, ct);
                }

                if (_stopRequested && ws.State == WebSocketState.Open && active)
                {
                    core.Flush();
                    await sendTask;
                    var last = core.TakeMessage(Now());
                    if (last != null) { await SendAsync(ws, last, sprites, ct); }
                    await CloseAsync(ws, WebSocketCloseStatus.EndpointUnavailable, "going away", ct); // 1001
                }

                return active;
            }
            finally
            {
                inbox.Dispose();
                try { await receive; } catch (Exception) { /* the connection is gone */ }
                LastCloseCode = ws.CloseStatus.HasValue ? (int)ws.CloseStatus.Value : closeCode == 0 ? (int?)null : closeCode;
                if (active) { ActiveSessions--; }
            }
        }

        private async Task SendAsync(ClientWebSocket ws, RegionData data, bool sprites, CancellationToken ct)
        {
            if (_o.BeforeSend != null)
            {
                await _o.BeforeSend(ct);
            }

            if (ws.State != WebSocketState.Open)
            {
                return;
            }

            if (!sprites)
                foreach (var frame in data.Frames)
                {
                    frame.Orientation = null;
                    foreach (var state in frame.States) state.ClearSpriteFields();
                }

            byte[] bytes = Wire.Encode(new ProducerMessage { Data = data });
            if (bytes.Length > Limits.ProducerMessageBytes)
            {
                throw new InvalidOperationException("message over the producer limit: batches must end early");
            }

            await ws.SendAsync(bytes, WebSocketMessageType.Binary, true, ct);
            Interlocked.Add(ref _bytesSent, bytes.Length);
            Interlocked.Increment(ref _messagesSent);
            Interlocked.Add(ref _framesSent, data.Frames.Count);
        }

        private async Task<int> ReceiveLoop(ClientWebSocket ws, BlockingCollection<RelayMessage> inbox, CancellationToken ct)
        {
            var buffer = new byte[Limits.RelayToProducerBytes + 1];
            while (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseSent)
            {
                int len = 0;
                ValueWebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(buffer.AsMemory(len), ct);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        if (ws.State == WebSocketState.CloseReceived)
                        {
                            try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch (Exception) { }
                        }

                        return ws.CloseStatus.HasValue ? (int)ws.CloseStatus.Value : 1005;
                    }

                    len += r.Count;
                    if (len > Limits.RelayToProducerBytes)
                    {
                        await CloseAsync(ws, WebSocketCloseStatus.MessageTooBig, "relay message too big", ct);
                        return 1009;
                    }
                }
                while (!r.EndOfMessage);

                if (r.MessageType == WebSocketMessageType.Text)
                {
                    await CloseAsync(ws, WebSocketCloseStatus.InvalidMessageType, "text", ct);
                    return 1003;
                }

                if (!Wire.TryDecode<RelayMessage>(buffer.AsMemory(0, len), out var msg, out var v))
                {
                    Note("relay message rejected: " + v);
                    await CloseAsync(ws, v.CloseCode == 1007 ? WebSocketCloseStatus.InvalidPayloadData : (WebSocketCloseStatus)(v.CloseCode ?? 4000), v.Rule, ct);
                    return v.CloseCode ?? 4000;
                }

                if (!inbox.IsAddingCompleted)
                {
                    try { inbox.Add(msg); } catch (ObjectDisposedException) { return 0; } catch (InvalidOperationException) { return 0; }
                }
            }

            return 0;
        }

        private static async Task CloseAsync(ClientWebSocket ws, WebSocketCloseStatus status, string reason, CancellationToken ct)
        {
            if (ws.State != WebSocketState.Open && ws.State != WebSocketState.CloseReceived)
            {
                return;
            }

            using var timeout = new CancellationTokenSource(2000);
            try { await ws.CloseOutputAsync(status, reason.Length > 100 ? reason.Substring(0, 100) : reason, timeout.Token); }
            catch (Exception) { /* closing a dead connection */ }
        }
    }
}
