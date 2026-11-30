using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>One accepted producer connection as the fake relay saw it.</summary>
    public sealed class FakeSession
    {
        public WebSocket Socket;
        public Guid RegionUuid;
        public string Subprotocol;
        public string Authorization;
        public ProducerSessionModel Model = new ProducerSessionModel();
        public ConcurrentQueue<RegionData> Data = new ConcurrentQueue<RegionData>();
        public ConcurrentQueue<Violation> Violations = new ConcurrentQueue<Violation>();
        public ProducerHello Hello;
        public Control LastControl;
        public int? ClosedByProducerWith;
        public volatile bool Ended;
        public readonly object Gate = new object();

        public async Task SendAsync(RelayMessage m)
        {
            byte[] bytes = Wire.Encode(m);
            lock (Gate)
            {
                var v = Model.OnRelayMessage(m, Environment.TickCount64);
                if (v != null) { Violations.Enqueue(v); }
            }

            await Socket.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);
        }

        public Task SendControl(Control c) => SendAsync(new RelayMessage { Control = c });

        public async Task CloseAsync(int code, string reason = "closed")
        {
            try { await Socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, CancellationToken.None); } catch (Exception) { }
        }
    }

    /// <summary>An in-process relay endpoint for the producer leg: validates every message with the protocol model and answers like a relay would.</summary>
    public sealed class FakeRelay : IAsyncDisposable
    {
        private WebApplication _app;
        private int _attempts;

        public string Key = "test-key";
        public Control InitialControl = DefaultControl();
        public bool AnswerHello = true;
        /// <summary>Called for each connection attempt (1-based) before the upgrade: a status code to refuse with, or null.</summary>
        public Func<int, int?> RefuseWith = _ => null;
        public Func<FakeSession, Task> OnActive;
        public ConcurrentQueue<FakeSession> Sessions = new ConcurrentQueue<FakeSession>();
        public ConcurrentQueue<string> AuthFailures = new ConcurrentQueue<string>();
        public Uri BaseUri { get; private set; }
        public int Attempts => _attempts;

        public static Control DefaultControl()
        {
            var c = DefaultLadder.DefaultControl(1);
            c.Params.FrameIntervalMs = 100;
            return c;
        }

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            _app = builder.Build();
            _app.Urls.Add("http://127.0.0.1:0");
            _app.UseWebSockets();
            _app.Map("/live/v1/producer/{id}", Handle);
            await _app.StartAsync();
            var addr = _app.Urls.First();
            BaseUri = new Uri(addr.Replace("http://", "ws://"));
        }

        private async Task Handle(HttpContext ctx)
        {
            int attempt = Interlocked.Increment(ref _attempts);
            var auth = ctx.Request.Headers.Authorization;
            if (auth.Count != 1 || string.IsNullOrWhiteSpace(auth[0]) || auth[0] != Key)
            {
                AuthFailures.Enqueue(auth.ToString());
                ctx.Response.StatusCode = 403;
                return;
            }

            if (!Guid.TryParse((string)ctx.Request.RouteValues["id"], out var uuid) || uuid == Guid.Empty)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            if (!ctx.WebSockets.IsWebSocketRequest || !ctx.WebSockets.WebSocketRequestedProtocols.Contains(Constants.Subprotocol))
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            int? refuse = RefuseWith(attempt);
            if (refuse != null)
            {
                ctx.Response.StatusCode = refuse.Value;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext { SubProtocol = Constants.Subprotocol, DangerousEnableCompression = false });
            var s = new FakeSession { Socket = ws, RegionUuid = uuid, Subprotocol = ctx.WebSockets.WebSocketRequestedProtocols.First(), Authorization = auth[0] };
            Sessions.Enqueue(s);
            await ReceiveLoop(s);
            s.Ended = true;
        }

        private async Task ReceiveLoop(FakeSession s)
        {
            var buffer = new byte[Limits.ProducerMessageBytes + 1];
            while (s.Socket.State == WebSocketState.Open)
            {
                int len = 0;
                ValueWebSocketReceiveResult r;
                try
                {
                    do
                    {
                        r = await s.Socket.ReceiveAsync(buffer.AsMemory(len), CancellationToken.None);
                        if (r.MessageType == WebSocketMessageType.Close)
                        {
                            s.ClosedByProducerWith = s.Socket.CloseStatus.HasValue ? (int)s.Socket.CloseStatus.Value : 1005;
                            try { await s.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None); } catch (Exception) { }
                            return;
                        }

                        len += r.Count;
                    }
                    while (!r.EndOfMessage);
                }
                catch (WebSocketException)
                {
                    return;
                }

                if (r.MessageType == WebSocketMessageType.Text)
                {
                    s.Violations.Enqueue(new Violation(ErrorClass.Decode, 1003, "text", "text message"));
                    await s.CloseAsync(1003);
                    return;
                }

                if (!Wire.TryDecode<ProducerMessage>(buffer.AsMemory(0, len), out var msg, out var v))
                {
                    s.Violations.Enqueue(v);
                    await s.CloseAsync(v.CloseCode ?? 4000);
                    return;
                }

                lock (s.Gate)
                {
                    v = s.Model.OnProducerMessage(msg, Environment.TickCount64);
                }

                if (v != null)
                {
                    s.Violations.Enqueue(v);
                    await s.CloseAsync(v.CloseCode ?? 4000, v.Rule);
                    return;
                }

                if (msg.Hello != null)
                {
                    s.Hello = msg.Hello;
                    if (AnswerHello)
                    {
                        await s.SendAsync(new RelayMessage { Hello = new RelayHello { Control = InitialControl } });
                        if (OnActive != null) { _ = Task.Run(() => OnActive(s)); }
                    }
                }
                else
                {
                    s.Data.Enqueue(msg.Data);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (_app != null)
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
        }
    }
}
