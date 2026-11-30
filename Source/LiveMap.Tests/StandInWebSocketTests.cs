using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>The stand-in over a real WebSocket against an in-process fake relay (the relay itself does not exist yet).</summary>
    [TestFixture]
    public class StandInWebSocketTests
    {
        private FakeRelay _relay;
        private CancellationTokenSource _cts;
        private readonly List<Task> _runs = new List<Task>();

        [SetUp]
        public async Task SetUp()
        {
            _relay = new FakeRelay();
            await _relay.StartAsync();
            _cts = new CancellationTokenSource();
        }

        [TearDown]
        public async Task TearDown()
        {
            _cts.Cancel();
            try { await Task.WhenAll(_runs).WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception) { }
            _cts.Dispose();
            await _relay.DisposeAsync();
        }

        private StandInProducer Start(Action<StandInOptions> tweak = null, SyntheticWorld world = null)
        {
            world ??= new SyntheticWorld(5);
            if (world.Objects.Count == 0)
            {
                world.Populate(5, 3, 2, 2);
                foreach (var o in world.Objects) { o.Moving = false; }
            }

            var o2 = new StandInOptions
            {
                RelayBaseUri = _relay.BaseUri, ApiKey = _relay.Key, World = world, TickMs = 10, GridX = 1000, GridY = 1001,
                BackoffInitialMs = 50, BackoffMaxMs = 200, BackoffJitter = 0, BackoffResetAfterMs = 100, HelloDeadlineMs = 1000,
                Core = new ProducerCoreOptions { Indices = new SeededIndexSource(9) },
            };
            tweak?.Invoke(o2);
            var p = new StandInProducer(o2);
            _runs.Add(Task.Run(() => p.RunAsync(_cts.Token)));
            return p;
        }

        private static async Task<bool> WaitFor(Func<bool> cond, int ms = 5000)
        {
            var end = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < end)
            {
                if (cond()) { return true; }
                await Task.Delay(10);
            }

            return cond();
        }

        private FakeSession Session(int i) => _relay.Sessions.ElementAt(i);

        [Test]
        public async Task HandshakeAndSteadyState()
        {
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 12), Is.True, "messages arrive");
            var s = Session(0);
            Assert.That(s.Violations, Is.Empty, string.Join("; ", s.Violations));
            Assert.That(s.Subprotocol, Is.EqualTo("anax-live.v1"));
            Assert.That(s.Authorization, Is.EqualTo("test-key"), "the raw key, no prefix");
            Assert.That(s.Hello.GridX, Is.EqualTo(1000u));
            Assert.That(s.Hello.GridY, Is.EqualTo(1001u));
            Assert.That(s.Hello.RegionSizeM, Is.EqualTo(256u));
            Assert.That(s.Hello.SessionNonce, Is.Not.EqualTo(0ul));
            Assert.That(s.Hello.Software, Is.EqualTo("stand-in/1"));
            var first = s.Data.First();
            Assert.That(first.MessageSeq, Is.EqualTo(1ul));
            Assert.That(first.Frames[0].Kind, Is.EqualTo(FrameKind.Snapshot));
            Assert.That(first.Frames[0].Epoch, Is.EqualTo(1u));
            Assert.That(s.Model.Stream.Live.Count, Is.EqualTo(12));
            Assert.That(p.Connections, Is.EqualTo(1));
        }

        [Test]
        public async Task WrongKeyIsRetriedWithDoublingBackoff()
        {
            var p = Start(o => o.ApiKey = "wrong");
            Assert.That(await WaitFor(() => p.BackoffDelaysMs.Count >= 5), Is.True);
            Assert.That(_relay.Sessions, Is.Empty);
            Assert.That(_relay.AuthFailures.Count, Is.GreaterThanOrEqualTo(5));
            Assert.That(p.BackoffDelaysMs.Take(5), Is.EqualTo(new[] { 50, 100, 200, 200, 200 }), "1x, 2x, 4x, then capped (jitter 0)");
            Assert.That(p.LastHttpStatus, Is.EqualTo(403));
        }

        [Test]
        public async Task HttpConflictIsRetriedNeverGivenUp()
        {
            _relay.RefuseWith = attempt => attempt <= 3 ? 409 : (int?)null;
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 3), Is.True);
            Assert.That(_relay.Attempts, Is.EqualTo(4));
        }

        [Test]
        public async Task ReconnectsAfterAnyCloseAsANewSession()
        {
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 6), Is.True);
            await Session(0).CloseAsync(4001, "superseded");
            Assert.That(await WaitFor(() => _relay.Sessions.Count() >= 2 && Session(1).Data.Count >= 3), Is.True, "reconnected");
            await Session(1).Socket.CloseOutputAsync(WebSocketCloseStatusGoing, "bye", CancellationToken.None);
            Assert.That(await WaitFor(() => _relay.Sessions.Count() >= 3 && Session(2).Data.Count >= 3), Is.True, "reconnected after 1001 too");
            var a = Session(0); var b = Session(1);
            Assert.That(b.Hello.SessionNonce, Is.Not.EqualTo(a.Hello.SessionNonce), "a new nonce for each connection");
            var f1 = b.Data.First().Frames[0];
            Assert.That((f1.Kind, f1.Epoch, f1.FrameSeq, f1.TMs < 1000ul), Is.EqualTo((FrameKind.Snapshot, 1u, 1ul, true)), "a new session starts from nothing");
            Assert.That(b.Violations, Is.Empty, string.Join("; ", b.Violations));
            Assert.That(a.Violations, Is.Empty);
            // new indices (not the same mapping): the live sets are drawn afresh
            Assert.That(b.Data.First().MessageSeq, Is.EqualTo(1ul));
        }

        private const System.Net.WebSockets.WebSocketCloseStatus WebSocketCloseStatusGoing = System.Net.WebSockets.WebSocketCloseStatus.EndpointUnavailable;

        [Test]
        public async Task AppliesControlsAndNamesThem()
        {
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 3), Is.True);
            var s = Session(0);
            var c2 = DefaultLadder.DefaultControl(2);
            c2.Params = DefaultLadder.Level(3);
            await s.SendControl(c2);
            Assert.That(await WaitFor(() => s.Data.Any(d => d.ControlSeq == 2)), Is.True, "a message names control 2");
            var named = s.Data.Last(d => d.ControlSeq == 2);
            Assert.That(named.Effective.FrameIntervalMs, Is.GreaterThanOrEqualTo(1000u));
            Assert.That(named.Effective.Layout, Is.EqualTo(2u));
            var c3 = DefaultLadder.DefaultControl(3);
            c3.Params = DefaultLadder.Level(6);
            await s.SendControl(c3);
            Assert.That(await WaitFor(() => s.Model.Stream.Mode == ParamsRules.Mode.Paused), Is.True, "paused");
            Assert.That(s.Violations, Is.Empty, string.Join("; ", s.Violations));
            var c4 = DefaultLadder.DefaultControl(4);
            c4.Params.FrameIntervalMs = 100;
            await s.SendControl(c4);
            Assert.That(await WaitFor(() => s.Model.Stream.Mode == ParamsRules.Mode.Dots && s.Model.Stream.Live.Count == 12), Is.True, "resumed with a snapshot");
            Assert.That(s.Violations, Is.Empty, string.Join("; ", s.Violations));
            Assert.That(p.Connections, Is.EqualTo(1), "no reconnect needed");
        }

        [Test]
        public async Task ClosesWith4000WhenTheRelaySendsAnOutOfRangeControl()
        {
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 2), Is.True);
            var bad = DefaultLadder.DefaultControl(2);
            bad.MaxEntities = 5000;
            await Session(0).SendControl(bad);
            Assert.That(await WaitFor(() => Session(0).ClosedByProducerWith == 4000), Is.True, "closed with 4000");
            Assert.That(await WaitFor(() => _relay.Sessions.Count() >= 2), Is.True, "and reconnected");
        }

        [Test]
        public async Task ClosesWith4003WhenTheRelayNeverAnswersTheHello()
        {
            _relay.AnswerHello = false;
            var p = Start(o => o.HelloDeadlineMs = 300);
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).ClosedByProducerWith == 4003, 3000), Is.True);
        }

        [Test]
        public async Task ClosesWith4000WhenTheRelayRepeatsItsHello()
        {
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 1), Is.True);
            var s = Session(0);
            // bypass the fake's own state machine: send raw bytes
            await s.Socket.SendAsync(Wire.Encode(new RelayMessage { Hello = new RelayHello { Control = DefaultLadder.DefaultControl(5) } }), System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);
            Assert.That(await WaitFor(() => s.ClosedByProducerWith == 4000), Is.True);
        }

        [Test]
        public async Task SlowSocketDiscardsStaleMessagesAndHeals()
        {
            var gate = new SemaphoreSlim(1, 1);
            bool stall = false;
            var world = new SyntheticWorld(11);
            world.Populate(6, 3, 2, 1);
            var p = Start(o => o.BeforeSend = async ct =>
            {
                if (stall) { await gate.WaitAsync(ct); gate.Release(); }
            }, world);
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 5), Is.True);
            var s = Session(0);
            for (int round = 0; round < 3; round++)
            {
                await gate.WaitAsync();
                stall = true;
                await Task.Delay(700);
                stall = false;
                gate.Release();
                await Task.Delay(500);
            }

            Assert.That(p.Core.DiscardedMessages, Is.GreaterThan(0), "stale messages were replaced, not queued");
            Assert.That(await WaitFor(() => s.Data.Count > 40), Is.True);
            Assert.That(s.Violations, Is.Empty, string.Join("; ", s.Violations));
            var seqs = s.Data.Select(d => d.MessageSeq).ToList();
            Assert.That(seqs, Is.EqualTo(Enumerable.Range(1, seqs.Count).Select(i => (ulong)i)), "no gap in message numbering");
        }

        [Test]
        public async Task RegionOptedOutWithAllClosesNormallyAndDoesNotReconnectUntilItChanges()
        {
            var world = new SyntheticWorld(3);
            world.Populate(2, 1, 0, 0);
            var p = Start(null, world);
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 2), Is.True);
            world.OptOuts = new OptOutWorld { Region = OptOut.All, Parcels = { new ParcelInfo { Id = "a", X0 = 0, Y0 = 0, X1 = 63, Y1 = 63 } } };
            Assert.That(await WaitFor(() => Session(0).ClosedByProducerWith == 1000), Is.True, "closed with 1000");
            await Task.Delay(500);
            Assert.That(_relay.Sessions.Count(), Is.EqualTo(1), "no reconnect while the region is opted out with all");
            world.OptOuts = Sample.OpenWorld();
            Assert.That(await WaitFor(() => _relay.Sessions.Count() >= 2 && Session(1).Data.Count >= 2), Is.True);
        }

        [Test]
        public async Task StopClosesWithGoingAway()
        {
            var p = Start();
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 3), Is.True);
            p.RequestStop();
            Assert.That(await WaitFor(() => Session(0).ClosedByProducerWith == 1001), Is.True);
            Assert.That(Session(0).Violations, Is.Empty);
        }

        [Test]
        public async Task HeartbeatsWhenNothingIsDue()
        {
            var c = FakeRelay.DefaultControl();
            c.Params = new Params { FrameIntervalMs = 10000, FramesPerMessage = 1, Layout = 2, Kinds = 15 };
            _relay.InitialControl = c;
            var p = Start(o => o.Core.HeartbeatPeriodMs = 200);
            Assert.That(await WaitFor(() => _relay.Sessions.Any() && Session(0).Data.Count >= 4, 4000), Is.True);
            Assert.That(Session(0).Data.Skip(1).All(d => d.Frames.Count == 0), Is.True, "heartbeats carry no frames");
            Assert.That(Session(0).Violations, Is.Empty, string.Join("; ", Session(0).Violations));
        }
    }
}
