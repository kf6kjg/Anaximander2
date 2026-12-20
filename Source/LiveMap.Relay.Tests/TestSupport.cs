using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Relay.Tests
{
    public static class Wait
    {
        public static async Task<bool> For(Func<bool> condition, int ms = 5000)
        {
            long end = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < end)
            {
                if (condition()) { return true; }
                await Task.Delay(10);
            }

            return condition();
        }
    }

    /// <summary>Collects the relay's log lines in memory.</summary>
    public sealed class CaptureLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new ConcurrentQueue<string>();
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }
        public string All => string.Join("\n", Lines);

        private sealed class Logger : ILogger
        {
            private readonly CaptureLogs _owner;
            private readonly string _category;
            public Logger(CaptureLogs owner, string category) { _owner = owner; _category = category; }
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                _owner.Lines.Enqueue($"{logLevel} {_category}: {formatter(state, exception)}{(exception == null ? "" : " " + exception)}");
            }
        }
    }

    /// <summary>An in-process relay on an ephemeral loopback port.</summary>
    public sealed class TestRelay : IAsyncDisposable
    {
        public const string Key = "relay-test-key-0123456789";
        private RelayHost _host;

        public CaptureLogs Logs { get; } = new CaptureLogs();
        internal RelayHost Host => _host;
        internal RelayCore Core => _host.Core;
        public Uri Base => _host.LiveBaseUri;
        public Uri Http => _host.BoundUri;

        public static RelayOptions Options(Func<RelayOptions, RelayOptions> tweak = null)
        {
            var s = new RelaySettings();
            s.Listener.Port = 0;
            s.Producers.APIKeys = Key + ",second-key";
            s.Producers.AttemptIntervalSeconds = 0;
            s.Subscribers.MaxConnectionsPerAddress = 1000;
            var o = RelayOptions.FromSettings(s);
            return tweak == null ? o : tweak(o);
        }

        public static async Task<TestRelay> StartAsync(RelayOptions options = null)
        {
            var r = new TestRelay();
            options ??= Options();
            r._host = new RelayHost(options, b =>
            {
                b.AddProvider(r.Logs);
                b.SetMinimumLevel(LogLevel.Debug);
                b.AddFilter("Microsoft", LogLevel.Debug);
            });
            await r._host.StartAsync();
            return r;
        }

        public async ValueTask DisposeAsync()
        {
            if (_host != null)
            {
                await _host.DisposeAsync();
            }
        }
    }

    /// <summary>Running stand-in producers, stopped and awaited at the end of a test.</summary>
    public sealed class Producers : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly List<Task> _runs = new List<Task>();

        public StandInProducer Start(Uri relay, Guid region, uint gx, uint gy, SyntheticWorld world, Action<StandInOptions> tweak = null, string key = TestRelay.Key)
        {
            var o = new StandInOptions
            {
                RelayBaseUri = relay, ApiKey = key, RegionUuid = region, GridX = gx, GridY = gy, World = world, TickMs = 10,
                BackoffInitialMs = 100, BackoffMaxMs = 400, BackoffJitter = 0, BackoffResetAfterMs = 1000, HelloDeadlineMs = 2000,
                Core = new ProducerCoreOptions { Indices = new CryptoIndexSource() },
            };
            tweak?.Invoke(o);
            var p = new StandInProducer(o);
            _runs.Add(Task.Run(() => p.RunAsync(_cts.Token)));
            return p;
        }

        public static SyntheticWorld World(int seed, int avatars, int physical, int vehicles, int emitters, bool moving = true)
        {
            var w = new SyntheticWorld(seed);
            w.Populate(avatars, physical, vehicles, emitters);
            foreach (var o in w.Objects)
            {
                // Keep everything inside the region: a moving object stays near the middle.
                o.X = 64 + (o.X % 128);
                o.Y = 64 + (o.Y % 128);
                if (!moving) { o.Moving = false; }
            }

            return w;
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await Task.WhenAll(_runs).WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
            _cts.Dispose();
        }
    }

    /// <summary>
    /// A subscriber that checks every message it receives with the specification's subscriber model (<see cref="SubscriberModel"/>):
    /// any message-level violation or region discard is recorded. It can stop reading to act as a slow socket.
    /// </summary>
    public sealed class TestSubscriber : IAsyncDisposable
    {
        private readonly ClientWebSocket _ws = new ClientWebSocket();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly ManualResetEventSlim _reading = new ManualResetEventSlim(true);
        private Task _loop;

        public readonly object Gate = new object();
        public SubscriberModel Model { get; } = new SubscriberModel();
        public List<RelayToSubscriber> Messages { get; } = new List<RelayToSubscriber>();
        public List<byte[]> Raw { get; } = new List<byte[]>();
        public List<Violation> MessageViolations { get; } = new List<Violation>();
        public List<(uint X, uint Y, Violation V)> RegionViolations { get; } = new List<(uint, uint, Violation)>();
        public bool AutoResync { get; set; }
        public int? CloseStatus { get; private set; }
        public bool Ended { get; private set; }
        public int Count { get { lock (Gate) { return Messages.Count; } } }

        public static async Task<TestSubscriber> ConnectAsync(Uri relayBase, int? receiveBuffer = null)
        {
            var s = new TestSubscriber();
            s._ws.Options.AddSubProtocol(Constants.Subprotocol);
            var uri = new Uri(relayBase, Constants.SubscriberPath);
            if (receiveBuffer.HasValue)
            {
                // A small kernel receive buffer so that a subscriber that stops reading pushes back on the relay quickly.
                int size = receiveBuffer.Value;
                var handler = new SocketsHttpHandler
                {
                    ConnectCallback = async (ctx, ct) =>
                    {
                        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = size, NoDelay = true };
                        await sock.ConnectAsync(ctx.DnsEndPoint, ct);
                        return new NetworkStream(sock, ownsSocket: true);
                    },
                };
                await s._ws.ConnectAsync(uri, new HttpMessageInvoker(handler), CancellationToken.None);
            }
            else
            {
                await s._ws.ConnectAsync(uri, CancellationToken.None);
            }

            s._loop = Task.Run(s.ReceiveLoop);
            return s;
        }

        public void Pause() => _reading.Reset();
        public void Resume() => _reading.Set();

        public Task SubscribeAsync(uint zoom, uint x0, uint y0, uint x1, uint y1, uint kinds = 0, ulong features = 0)
        {
            var sub = new Subscribe { Zoom = zoom, TileXMin = x0, TileYMin = y0, TileXMax = x1, TileYMax = y1, Kinds = kinds, Features = features };
            lock (Gate) { Model.OnSubscribeSent(sub); }
            return SendAsync(Wire.Encode(new SubscriberMessage { Subscribe = sub }));
        }

        public Task ResyncAsync(uint x, uint y) => SendAsync(Wire.Encode(new SubscriberMessage { Resync = new Resync { GridX = x, GridY = y } }));

        public Task SendAsync(byte[] bytes, WebSocketMessageType type = WebSocketMessageType.Binary) =>
            _ws.SendAsync(bytes, type, true, CancellationToken.None);

        public SubscriberRegion Region(uint x, uint y)
        {
            lock (Gate) { return Model.Regions.TryGetValue((x, y), out var r) ? r.Clone() : null; }
        }

        public List<RegionUpdate> Updates(uint x, uint y)
        {
            lock (Gate) { return Messages.SelectMany(m => m.Regions).Where(u => u.GridX == x && u.GridY == y).ToList(); }
        }

        public string Problems
        {
            get
            {
                lock (Gate)
                {
                    return string.Join("; ", MessageViolations.Select(v => v.ToString()).Concat(RegionViolations.Select(r => $"({r.X},{r.Y}) {r.V}")));
                }
            }
        }

        public bool Clean { get { lock (Gate) { return MessageViolations.Count == 0 && RegionViolations.Count == 0; } } }

        private async Task ReceiveLoop()
        {
            var buffer = new byte[Limits.RelayToSubscriberBytes + 1];
            try
            {
                while (_ws.State == WebSocketState.Open)
                {
                    _reading.Wait(_cts.Token);
                    int len = 0;
                    ValueWebSocketReceiveResult r;
                    do
                    {
                        r = await _ws.ReceiveAsync(buffer.AsMemory(len), _cts.Token);
                        if (r.MessageType == WebSocketMessageType.Close)
                        {
                            CloseStatus = _ws.CloseStatus.HasValue ? (int)_ws.CloseStatus.Value : 1005;
                            try { await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch (Exception) { }
                            return;
                        }

                        len += r.Count;
                    }
                    while (!r.EndOfMessage && len < buffer.Length);

                    var bytes = buffer.AsSpan(0, len).ToArray();
                    var violations = new List<Violation>();
                    List<(uint X, uint Y)> resync = null;
                    lock (Gate)
                    {
                        Raw.Add(bytes);
                        if (r.MessageType != WebSocketMessageType.Binary || !r.EndOfMessage)
                        {
                            MessageViolations.Add(new Violation(ErrorClass.Decode, 1003, "not-binary-or-too-big", "relay sent a text or oversize message"));
                            continue;
                        }

                        if (!Wire.TryDecode<RelayToSubscriber>(bytes, out var m, out var dv))
                        {
                            MessageViolations.Add(dv);
                            continue;
                        }

                        Messages.Add(m);
                        var v = Model.OnRelayMessage(m, out resync);
                        if (v != null)
                        {
                            MessageViolations.Add(v);
                        }

                        foreach (var rv in Model.LastRegionViolations)
                        {
                            RegionViolations.Add(rv);
                        }
                    }

                    if (AutoResync && resync != null)
                    {
                        foreach (var (x, y) in resync)
                        {
                            await ResyncAsync(x, y);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // the connection ended
            }
            finally
            {
                Ended = true;
            }
        }

        public async Task CloseAsync()
        {
            try
            {
                using var t = new CancellationTokenSource(2000);
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", t.Token);
            }
            catch (Exception) { }
        }

        public async ValueTask DisposeAsync()
        {
            _reading.Set();
            await CloseAsync();
            _cts.Cancel();
            try { if (_loop != null) { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } } catch (Exception) { }
            _ws.Dispose();
            _cts.Dispose();
        }
    }

    /// <summary>A raw TCP client: an upgrade request written by hand and frames built byte by byte, for inputs no WebSocket library sends.</summary>
    public sealed class RawClient : IDisposable
    {
        private readonly TcpClient _tcp = new TcpClient();
        private NetworkStream _stream;

        public int Status { get; private set; }
        public string ResponseHead { get; private set; }

        public static async Task<RawClient> UpgradeAsync(Uri http, string path, IEnumerable<string> headers, int? receiveBuffer = null)
        {
            var c = new RawClient();
            if (receiveBuffer.HasValue) { c._tcp.ReceiveBufferSize = receiveBuffer.Value; }
            await c._tcp.ConnectAsync(http.Host, http.Port);
            c._stream = c._tcp.GetStream();
            var req = new StringBuilder();
            req.Append($"GET {path} HTTP/1.1\r\nHost: {http.Host}:{http.Port}\r\n");
            foreach (var h in headers) { req.Append(h).Append("\r\n"); }
            req.Append("\r\n");
            byte[] b = Encoding.ASCII.GetBytes(req.ToString());
            await c._stream.WriteAsync(b);
            // Read the response head.
            var head = new List<byte>();
            var one = new byte[1];
            using var t = new CancellationTokenSource(5000);
            while (!(head.Count >= 4 && head[^1] == '\n' && head[^2] == '\r' && head[^3] == '\n' && head[^4] == '\r'))
            {
                int n = await c._stream.ReadAsync(one, t.Token);
                if (n == 0) { break; }
                head.Add(one[0]);
            }

            c.ResponseHead = Encoding.ASCII.GetString(head.ToArray());
            var first = c.ResponseHead.Split("\r\n")[0].Split(' ');
            c.Status = first.Length > 1 && int.TryParse(first[1], out int st) ? st : 0;
            return c;
        }

        public static IEnumerable<string> WebSocketHeaders(string subprotocol = Constants.Subprotocol, string authorization = TestRelay.Key, params string[] extra)
        {
            var list = new List<string>
            {
                "Upgrade: websocket", "Connection: Upgrade", "Sec-WebSocket-Version: 13",
                "Sec-WebSocket-Key: " + Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
            };
            if (subprotocol != null) { list.Add("Sec-WebSocket-Protocol: " + subprotocol); }
            if (authorization != null) { list.Add("Authorization: " + authorization); }
            list.AddRange(extra);
            return list;
        }

        /// <summary>Writes one masked client frame.</summary>
        public Task SendFrameAsync(int opcode, byte[] payload, bool fin = true, int rsv = 0)
        {
            var f = new List<byte> { (byte)((fin ? 0x80 : 0) | (rsv << 4) | opcode) };
            int len = payload.Length;
            if (len < 126) { f.Add((byte)(0x80 | len)); }
            else if (len <= 0xffff) { f.Add(0x80 | 126); f.Add((byte)(len >> 8)); f.Add((byte)len); }
            else
            {
                f.Add(0x80 | 127);
                for (int i = 7; i >= 0; i--) { f.Add((byte)((long)len >> (8 * i))); }
            }

            byte[] mask = { 1, 2, 3, 4 };
            f.AddRange(mask);
            for (int i = 0; i < len; i++) { f.Add((byte)(payload[i] ^ mask[i % 4])); }
            return _stream.WriteAsync(f.ToArray()).AsTask();
        }

        public Task SendBinaryAsync(byte[] payload) => SendFrameAsync(2, payload);

        /// <summary>Reads server frames until a close frame; returns its code (null when the connection ends without one).</summary>
        public async Task<int?> ReadCloseAsync(int timeoutMs = 5000, List<byte[]> binary = null)
        {
            using var t = new CancellationTokenSource(timeoutMs);
            try
            {
                while (true)
                {
                    var h = await ReadExactly(2, t.Token);
                    if (h == null) { return null; }
                    int opcode = h[0] & 0x0f;
                    long len = h[1] & 0x7f;
                    if (len == 126) { var e = await ReadExactly(2, t.Token); len = (e[0] << 8) | e[1]; }
                    else if (len == 127) { var e = await ReadExactly(8, t.Token); len = 0; foreach (var x in e) { len = (len << 8) | x; } }
                    var payload = len == 0 ? Array.Empty<byte>() : await ReadExactly((int)len, t.Token);
                    if (payload == null) { return null; }
                    if (opcode == 8)
                    {
                        return payload.Length >= 2 ? (payload[0] << 8) | payload[1] : 1005;
                    }

                    if (opcode == 2) { binary?.Add(payload); }
                }
            }
            catch (Exception e) when (e is IOException || e is OperationCanceledException || e is SocketException)
            {
                return null;
            }
        }

        private async Task<byte[]> ReadExactly(int n, CancellationToken ct)
        {
            var b = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = await _stream.ReadAsync(b.AsMemory(got), ct);
                if (r == 0) { return null; }
                got += r;
            }

            return b;
        }

        public void Dispose() => _tcp.Dispose();
    }

    public static class Http
    {
        /// <summary>A WebSocket upgrade attempt with ClientWebSocket; returns the HTTP status of a refused upgrade (101 on success) and the Retry-After header.</summary>
        public static async Task<(int Status, string RetryAfter, ClientWebSocket Socket)> TryUpgradeAsync(Uri uri, string key = TestRelay.Key, string subprotocol = Constants.Subprotocol)
        {
            var ws = new ClientWebSocket();
            ws.Options.CollectHttpResponseDetails = true;
            if (subprotocol != null) { ws.Options.AddSubProtocol(subprotocol); }
            if (key != null) { ws.Options.SetRequestHeader("Authorization", key); }
            try
            {
                await ws.ConnectAsync(uri, CancellationToken.None);
                return (101, null, ws);
            }
            catch (WebSocketException)
            {
                string retry = ws.HttpResponseHeaders != null && ws.HttpResponseHeaders.TryGetValue("Retry-After", out var v) ? v.FirstOrDefault() : null;
                int status = (int)ws.HttpStatusCode;
                ws.Dispose();
                return (status, retry, null);
            }
        }

        public static Uri Producer(Uri relayBase, Guid region) => new Uri(relayBase, Constants.ProducerPathPrefix + region.ToString("D"));
    }
}
