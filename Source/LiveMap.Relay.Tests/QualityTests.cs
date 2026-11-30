using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>The quality policy wired to the relay, in process, with stand-in producers and model-checked subscribers.</summary>
    [TestFixture]
    public class QualityTests
    {
        private TestRelay _relay;
        private Producers _producers;
        private readonly List<TestSubscriber> _subs = new List<TestSubscriber>();

        private static QualitySettings Fast(double inbound = 0, double outbound = 0, long unwatchedMs = 60_000) => new QualitySettings
        {
            CpuFraction = 0, InboundBytesPerSecond = inbound, OutboundBytesPerSecond = outbound, ClearFraction = 0.7,
            DownFraction = 0.5, DownIntervalMs = 600, UpFraction = 0.5, UpClearMs = 2000, UpIntervalMs = 2000,
            UnwatchedStep = Ladder.StepOf(3), UnwatchedDelayMs = unwatchedMs,
        };

        private async Task Start(QualitySettings q, int outputBudget = 262_144, int slowCloseMs = 30_000, Control control = null)
        {
            _relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, MaxSubscribersPerAddress = 100, AttemptIntervalMs = 0, TileDotCap = 1_000_000,
                Quality = q, EvaluateMs = 250, OutputBytesPerSecond = outputBudget, SlowCloseMs = slowCloseMs,
                SubscriberDownIntervalMs = 500, InitialControl = control ?? DefaultLadder.DefaultControl(1),
            }));
        }

        [SetUp]
        public void SetUp() => _producers = new Producers();

        [TearDown]
        public async Task TearDown()
        {
            foreach (var s in _subs) { await s.DisposeAsync(); }
            _subs.Clear();
            await _producers.DisposeAsync();
            if (_relay != null) { await _relay.DisposeAsync(); }
        }

        private async Task<TestSubscriber> Subscriber(uint zoom, uint x, uint y, int? receiveBuffer = null)
        {
            var s = await TestSubscriber.ConnectAsync(_relay.Base, receiveBuffer);
            _subs.Add(s);
            uint step = 1u << (int)(zoom - 1);
            await s.SubscribeAsync(zoom, x / step * step, y / step * step, x / step * step, y / step * step);
            return s;
        }

        private ProducerConnection Session(Guid g) => _relay.Core.Registry.CurrentSession(g);

        [Test]
        public async Task TheProducerFollowsTheRichestZoomAndClientsSeeTheLevel()
        {
            await Start(Fast());
            var g = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(70, 4, 4, 1, 1));
            var far = await Subscriber(6, 1000, 1000);
            Assert.That(await Wait.For(() => p.Core?.Control?.Params.AggregateCellM == 32, 8000), Is.True, "a far-zoomed subscriber never needs level 0: the producer aggregates");
            Assert.That(await Wait.For(() => far.Region(1000, 1000)?.Level == 5 && far.Region(1000, 1000).Stream.Mode == ParamsRules.Mode.Aggregate), Is.True);
            var mid = await Subscriber(3, 1000, 1000);
            Assert.That(await Wait.For(() => p.Core.Control.Params.FrameIntervalMs == 1000 && p.Core.Control.Params.AggregateCellM == 0, 8000), Is.True, "the richest need wins: level 3");
            Assert.That(await Wait.For(() => mid.Region(1000, 1000)?.Level == 3 && mid.Region(1000, 1000).Stream.Live.Count == 10, 8000), Is.True);
            var near = await Subscriber(1, 1000, 1000);
            Assert.That(await Wait.For(() => p.Core.Control.Params.FrameIntervalMs == 200 && p.Core.Control.Params.Layout == 1, 8000), Is.True, "level 0 for a near subscriber, at once");
            Assert.That(await Wait.For(() => near.Region(1000, 1000)?.Level == 0 && near.Region(1000, 1000).Stream.Live.Count == 10, 8000), Is.True);
            await near.CloseAsync();
            Assert.That(await Wait.For(() => p.Core.Control.Params.FrameIntervalMs == 1000, 8000), Is.True, "back to the richest remaining need");
            await Task.Delay(1500);
            foreach (var s in new[] { far, mid })
            {
                Assert.That(s.Clean, Is.True, s.Problems);
                Assert.That(s.Region(1000, 1000).StreamNo, Is.EqualTo(1u), "level changes heal within the stream (snapshots, new epochs)");
            }

            Assert.That(near.Clean, Is.True, near.Problems);
            Assert.That(p.Connections, Is.EqualTo(1), "never closed for a control");
        }

        [Test]
        public async Task AnUnwatchedRegionFallsBackAndRecoversWhenWatched()
        {
            await Start(Fast(unwatchedMs: 500));
            var g = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(71, 3, 3, 0, 0));
            Assert.That(await Wait.For(() => p.Core?.Control?.Params.FrameIntervalMs == 1000 && p.Core.Control.Params.Layout == 2, 8000), Is.True, "level 3 while nobody watches");
            var s = await Subscriber(1, 1000, 1000);
            Assert.That(await Wait.For(() => p.Core.Control.Params.FrameIntervalMs == 200, 5000), Is.True, "level 0 when watched");
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Level == 0 && s.Region(1000, 1000).Stream.Live.Count == 6, 5000), Is.True);
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task OverloadDegradesTheLeastWatchedFirstAndRecovers()
        {
            var control = DefaultLadder.DefaultControl(1);
            control.MaxEntities = 4096;
            await Start(Fast(inbound: 40_000), control: control);
            var calm = Guid.NewGuid();
            var flood = Guid.NewGuid();
            _producers.Start(_relay.Base, calm, 1000, 1000, Producers.World(72, 2, 2, 0, 0));
            var floodWorld = Producers.World(73, 0, 1500, 0, 0); // about 80 KB/s at level 0: twice the inbound budget
            var fp = _producers.Start(_relay.Base, flood, 1001, 1000, floodWorld);
            var calmWatchers = new[] { await Subscriber(1, 1000, 1000), await Subscriber(1, 1000, 1000), await Subscriber(1, 1000, 1000) };
            var floodWatcher = await Subscriber(1, 1001, 1000);
            Assert.That(await Wait.For(() => Session(flood)?.CurrentStep >= 2, 15000), Is.True, "the flooding, least watched region steps down: " + _relay.Core.LastGauges.InboundBytesPerSecond);
            Assert.That(await Wait.For(() => floodWatcher.Region(1001, 1000)?.Level >= 2, 5000), Is.True, "its subscribers see the level");
            Assert.That(Session(calm).CurrentStep, Is.EqualTo(0), "the well-watched region keeps level 0");
            // The flood ends (everything hides): the relay is clear and the region recovers, one step per interval.
            foreach (var o in floodWorld.Objects) { o.Visible = false; }
            Assert.That(await Wait.For(() => Session(flood)?.CurrentStep == 0, 30000), Is.True, "recovered");
            Assert.That(await Wait.For(() => floodWatcher.Region(1001, 1000)?.Level == 0, 5000), Is.True);
            Assert.That(fp.Connections, Is.EqualTo(1), "the producer was never closed");
            foreach (var s in calmWatchers.Append(floodWatcher)) { Assert.That(s.Clean, Is.True, s.Problems); }
        }

        [Test]
        public async Task PauseAtTheTopOfTheLadderAndResume()
        {
            await Start(Fast(inbound: 60)); // even aggregates exceed it: the region ends up paused, then probes back up
            var g = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(74, 6, 6, 0, 0));
            var s = await Subscriber(1, 1000, 1000);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Level == 6, 30000), Is.True, "clients are told: level 6");
            Assert.That(s.Region(1000, 1000).Stream.Live, Is.Empty);
            Assert.That(p.Core.Control.Params.Paused, Is.True);
            int before = s.Updates(1000, 1000).Count;
            Assert.That(await Wait.For(() => s.Updates(1000, 1000).Skip(before).Any(u => u.Level == 5 && u.Frames.Count > 0), 15000), Is.True, "resumed (aggregates) once clear");
            Assert.That(s.Clean, Is.True, s.Problems);
            Assert.That(p.Connections, Is.EqualTo(1));
        }

        [Test]
        public async Task ASlowSubscriberGetsCoarserInsteadOfBeingClosed()
        {
            await Start(Fast(), outputBudget: 12_000, slowCloseMs: 6000);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, Producers.World(75, 0, 300, 0, 0)); // ~20 KB/s at level 0
            var s = await Subscriber(1, 1000, 1000);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Level >= 2, 15000), Is.True, "its own levels rise before the budget is used up");
            await Task.Delay(8000);
            Assert.That(s.Ended, Is.False, "not closed: the coarser stream fits the budget");
            var conn = _relay.Core.Subscribers.Single();
            Assert.That(conn.PressureStep, Is.GreaterThan(0));
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task AReconnectingProducerStartsAtTheRegionsCurrentStep()
        {
            await Start(Fast());
            var g = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(76, 3, 3, 0, 0));
            var s = await Subscriber(5, 1000, 1000);
            Assert.That(await Wait.For(() => Session(g)?.CurrentStep == 7 && s.Region(1000, 1000)?.Stream.Mode == ParamsRules.Mode.Aggregate, 8000), Is.True);
            var first = Session(g); // it has published data, so its end leaves the region stale (not gone) with its subscriber
            first.Socket.Close(4000, "test");
            Assert.That(await Wait.For(() => Session(g) != null && Session(g) != first && Session(g).Active, 8000), Is.True);
            Assert.That(Session(g).CurrentStep, Is.EqualTo(7), "the hello's control is already the region's step");
            Assert.That(Session(g).NewestControl.ControlSeq, Is.EqualTo(1u), "no control needed after the hello");
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.StreamNo == 2 && s.Region(1000, 1000).Stream.Mode == ParamsRules.Mode.Aggregate, 8000), Is.True);
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task AStallingProducerIsNeverClosedForAControlInFlight()
        {
            await Start(Fast());
            var g = Guid.NewGuid();
            bool stall = false;
            var gate = new SemaphoreSlim(0);
            var p = _producers.Start(_relay.Base, g, 1000, 1000, Producers.World(77, 3, 3, 0, 0), o => o.BeforeSend = async ct =>
            {
                if (stall) { await gate.WaitAsync(1500, ct); }
            });
            var near = await Subscriber(1, 1000, 1000);
            Assert.That(await Wait.For(() => p.ActiveSessions == 1), Is.True);
            for (int i = 0; i < 4; i++)
            {
                stall = true;
                // Zoom out and in while the producer's sends stall: controls go out one at a time, each acknowledged before the next.
                await near.SubscribeAsync(i % 2 == 0 ? 6u : 1u, i % 2 == 0 ? 992u : 1000u, i % 2 == 0 ? 992u : 1000u, i % 2 == 0 ? 992u : 1000u, i % 2 == 0 ? 992u : 1000u);
                await Task.Delay(1200);
                stall = false;
                await Task.Delay(1500);
            }

            Assert.That(p.Connections, Is.EqualTo(1), "never closed: " + string.Join(" / ", _relay.Logs.Lines.Where(l => l.Contains("closed"))));
            Assert.That(_relay.Logs.All, Does.Not.Contain("control-deadline"));
            Assert.That(near.Clean, Is.True, near.Problems);
        }

        [Test]
        public async Task PerEntityStateRateIsEnforced()
        {
            await Start(Fast());
            using var raw = await RawClient.UpgradeAsync(_relay.Http, "/" + Constants.ProducerPathPrefix + Guid.NewGuid(), RawClient.WebSocketHeaders());
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Hello = new ProducerHello { GridX = 1500, GridY = 1500, RegionSizeM = 256, SessionNonce = 9 } }));
            var rec = MotionBlob.Write(new[] { new MotionRecord(5, 100, 100, 100, 0, 0, 0) }, 1);
            var e = DefaultLadder.Level(0);
            RegionData M(ulong seq, Frame f) => new RegionData { MessageSeq = seq, ControlSeq = 1, Effective = e, Frames = { f } };
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Data = M(1, new Frame { FrameSeq = 1, TMs = 0, Kind = FrameKind.Snapshot, Epoch = 1, States = { new EntityState { Index = 5, Op = Op.Added, Kind = 2, Color = 0x01102030 } }, Motion = rec }) }));
            await Task.Delay(250);
            // An update 400 ms after the add: sooner than state_min_interval_ms (1000).
            await raw.SendBinaryAsync(Wire.Encode(new ProducerMessage { Data = M(2, new Frame { FrameSeq = 2, TMs = 400, Kind = FrameKind.Delta, Epoch = 1, States = { new EntityState { Index = 5, Op = Op.Updated, Kind = 2, Color = 0x01405060 } } }) }));
            Assert.That(await raw.ReadCloseAsync(), Is.EqualTo(4000));
            Assert.That(_relay.Logs.All, Does.Contain("update-rate"));
        }
    }
}
