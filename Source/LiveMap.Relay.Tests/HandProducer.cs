using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>A hand-driven producer: exact frames, exact timing.</summary>
    internal sealed class HandProducer : IAsyncDisposable
    {
        public readonly ClientWebSocket Ws = new ClientWebSocket();
        public ulong Seq;
        public ulong FrameSeq;
        public uint ControlSeq = 1;
        public List<RelayMessage> Received = new List<RelayMessage>();
        public int? CloseStatus;
        private Task _loop;

        public static async Task<HandProducer> Open(Uri relay, Guid region, uint gx, uint gy, ulong features = 0)
        {
            var p = new HandProducer();
            p.Ws.Options.AddSubProtocol(Constants.Subprotocol);
            p.Ws.Options.SetRequestHeader("Authorization", TestRelay.Key);
            await p.Ws.ConnectAsync(Http.Producer(relay, region), CancellationToken.None);
            await p.Send(new ProducerMessage { Hello = new ProducerHello { GridX = gx, GridY = gy, RegionSizeM = 256, SessionNonce = 0x77, Software = "hand/1", Features = features } });
            p._loop = Task.Run(p.Loop);
            Assert.That(await Wait.For(() => { lock (p.Received) { return p.Received.Count > 0; } }), Is.True, "relay hello");
            return p;
        }

        private async Task Loop()
        {
            var buf = new byte[8192];
            try
            {
                while (Ws.State == WebSocketState.Open)
                {
                    var r = await Ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) { CloseStatus = (int?)Ws.CloseStatus; return; }
                    var m = Wire.Decode<RelayMessage>(buf.AsMemory(0, r.Count));
                    lock (Received) { Received.Add(m); if (m.Control != null) { ControlSeq = m.Control.ControlSeq; } }
                }
            }
            catch (Exception) { CloseStatus ??= -1; }
        }

        public Task Send(ProducerMessage m) => Ws.SendAsync(Wire.Encode(m), WebSocketMessageType.Binary, true, CancellationToken.None);

        public Task Data(Params e, params Frame[] frames)
        {
            foreach (var f in frames) { f.FrameSeq = ++FrameSeq; }
            return Send(new ProducerMessage { Data = new RegionData { MessageSeq = ++Seq, ControlSeq = ControlSeq, Effective = e, Frames = frames.ToList() } });
        }

        public static EntityState Avatar(uint index) => new EntityState { Index = index, Op = Op.Added, Kind = EntityKind.Avatar };
        public static MotionRecord Rec(uint index, int x) => new MotionRecord(index, x, 128 * 256, 160, 0, 0, 0);

        public static Frame Snapshot(ulong t, uint epoch, params uint[] avatars) => new Frame
        {
            Kind = FrameKind.Snapshot, TMs = t, Epoch = epoch, States = avatars.Select(Avatar).ToList(),
            Motion = MotionBlob.Write(avatars.Select(i => Rec(i, 128 * 256)).ToList(), Layout.Full),
        };

        public static Frame Move(ulong t, uint epoch, uint index, int x) => new Frame
        {
            Kind = FrameKind.Delta, TMs = t, Epoch = epoch, Motion = MotionBlob.Write(new List<MotionRecord> { Rec(index, x) }, Layout.Full),
        };

        public static Frame Hide(ulong t, uint epoch, uint index) => new Frame
        {
            Kind = FrameKind.Delta, TMs = t, Epoch = epoch, States = new List<EntityState> { new EntityState { Index = index, Op = Op.Hidden } },
        };

        public static Frame Remove(ulong t, uint epoch, uint index) => new Frame
        {
            Kind = FrameKind.Delta, TMs = t, Epoch = epoch, States = new List<EntityState> { new EntityState { Index = index, Op = Op.Removed } },
        };

        public async ValueTask DisposeAsync()
        {
            try { Ws.Abort(); } catch (Exception) { }
            if (_loop != null) { try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { } }
            Ws.Dispose();
        }
    }
}
