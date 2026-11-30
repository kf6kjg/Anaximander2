using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anaximander.LiveMap.StandIn;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>The subscriber leg end to end, in process: stand-in producers, the relay, and subscribers checked by the specification's subscriber model.</summary>
    [TestFixture]
    public class StreamTests
    {
        private TestRelay _relay;
        private Producers _producers;
        private readonly List<TestSubscriber> _subs = new List<TestSubscriber>();

        [SetUp]
        public async Task SetUp()
        {
            _relay = await TestRelay.StartAsync();
            _producers = new Producers();
        }

        [TearDown]
        public async Task TearDown()
        {
            foreach (var s in _subs) { await s.DisposeAsync(); }
            _subs.Clear();
            await _producers.DisposeAsync();
            await _relay.DisposeAsync();
        }

        private async Task<TestSubscriber> Subscriber(uint zoom = 1, uint x = 1000, uint y = 1000, uint kinds = 0, int? receiveBuffer = null)
        {
            var s = await TestSubscriber.ConnectAsync(_relay.Base, receiveBuffer);
            _subs.Add(s);
            uint step = 1u << (int)(zoom - 1);
            uint ax = x / step * step, ay = y / step * step;
            await s.SubscribeAsync(zoom, ax, ay, ax, ay, kinds);
            return s;
        }

        private static HashSet<uint> LiveIndices(TestSubscriber s, uint x, uint y) =>
            s.Region(x, y)?.Stream.Live.Keys.ToHashSet() ?? new HashSet<uint>();

        [Test]
        public async Task JoinGivesARelayStreamFromOneAndThenDeltas()
        {
            var world = Producers.World(3, 4, 3, 2, 2, moving: true);
            var region = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, region, 1000, 1000, world);
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Updates(1000, 1000).Sum(u => u.Frames.Count) >= 15), Is.True, "frames arrive");
            Assert.That(s.Clean, Is.True, s.Problems);
            var first = s.Updates(1000, 1000).First();
            Assert.That(first.Stream, Is.EqualTo(1u));
            Assert.That(first.Frames[0].Kind, Is.EqualTo(FrameKind.Snapshot));
            Assert.That((first.Frames[0].FrameSeq, first.Frames[0].TMs, first.Frames[0].Epoch), Is.EqualTo((1ul, 0ul, 1u)));
            Assert.That(first.Level, Is.EqualTo(0u));
            Assert.That(s.Updates(1000, 1000).Skip(1).SelectMany(u => u.Frames).Any(f => f.Kind == FrameKind.Delta), Is.True, "then deltas");
            // The relay forwards the producer's indices within an epoch: the subscriber's live set is the producer's.
            Assert.That(await Wait.For(() => LiveIndices(s, 1000, 1000).SetEquals(p.Core.Engine.LiveIndices)), Is.True,
                $"subscriber {string.Join(",", LiveIndices(s, 1000, 1000))} producer {string.Join(",", p.Core.Engine.LiveIndices)}");
        }

        [Test]
        public async Task ProducerReconnectStartsANewStream()
        {
            var world = Producers.World(4, 3, 2, 0, 0);
            var region = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, region, 1000, 1000, world);
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true), Is.True);
            // The relay closes the producer (as for any violation); the stand-in reconnects as a new session.
            var session = _relay.Core.Registry.CurrentSession(region);
            session.Socket.Close(4000, "test");
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.StreamNo >= 2 && s.Region(1000, 1000).Stream.HasFrame, 8000), Is.True, "stream 2");
            Assert.That(s.Updates(1000, 1000).Any(u => u.Status == 1), Is.True, "stale in between");
            var start = s.Updates(1000, 1000).First(u => u.Stream == 2 && u.Frames.Count > 0).Frames[0];
            Assert.That((start.FrameSeq, start.TMs, start.Epoch, start.Kind), Is.EqualTo((1ul, 0ul, 1u, FrameKind.Snapshot)));
            Assert.That(s.Clean, Is.True, s.Problems);
            Assert.That(p.Connections, Is.GreaterThanOrEqualTo(2));
        }

        [Test]
        public async Task ResyncStartsAHigherStream()
        {
            var world = Producers.World(5, 3, 1, 0, 0);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true), Is.True);
            await s.ResyncAsync(1000, 1000);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.StreamNo == 2 && s.Region(1000, 1000).Stream.HasFrame), Is.True);
            Assert.That(s.Clean, Is.True, s.Problems);
            // Resync for a region outside the subscription is ignored (no close, no stream).
            await s.ResyncAsync(5, 5);
            await Task.Delay(300);
            Assert.That(s.Ended, Is.False);
            Assert.That(s.Region(5, 5), Is.Null);
        }

        [Test]
        public async Task ZoomFloorAggregatesThenDotsAgain()
        {
            var world = Producers.World(6, 6, 3, 1, 1);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var s = await Subscriber(zoom: 5);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Mode == ParamsRules.Mode.Aggregate), Is.True, "aggregate at zoom 5");
            var agg = s.Updates(1000, 1000).First(u => u.Frames.Count > 0);
            Assert.That(agg.Level, Is.EqualTo(5u));
            Assert.That(agg.Params.AggregateCellM, Is.EqualTo(32u));
            var counts = agg.Frames[0].Aggregate;
            Assert.That(counts.Length, Is.EqualTo(4 * 8 * 8));
            Assert.That(counts.Sum(b => (int)b), Is.EqualTo(11), "every live entity counted once");
            // Resampled to the floor's 2 s interval.
            await Task.Delay(2500);
            var aggFrames = s.Updates(1000, 1000).SelectMany(u => u.Frames).ToList();
            for (int i = 1; i < aggFrames.Count; i++)
            {
                Assert.That(aggFrames[i].TMs - aggFrames[i - 1].TMs, Is.GreaterThanOrEqualTo(1800ul), "about one frame per 2 s");
            }

            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Mode == ParamsRules.Mode.Dots && s.Region(1000, 1000).Stream.Live.Count == 11), Is.True, "dots again");
            var back = s.Updates(1000, 1000).SelectMany(u => u.Frames).First(f => f.Kind == FrameKind.Snapshot);
            Assert.That(back.Epoch, Is.EqualTo(2u), "the next epoch of the relay's own stream");
            Assert.That(s.Region(1000, 1000).StreamNo, Is.EqualTo(1u), "same stream");
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task ZoomThreeIsCoarseAtOneSecond()
        {
            var world = Producers.World(7, 5, 0, 0, 0);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var s = await Subscriber(zoom: 3);
            await Task.Delay(3500);
            var ups = s.Updates(1000, 1000).Where(u => u.Frames.Count > 0).ToList();
            Assert.That(ups.Count, Is.GreaterThanOrEqualTo(2));
            Assert.That(ups.All(u => u.Level == 3 && u.Params.Layout == 2 && u.Params.FrameIntervalMs == 1000), Is.True);
            var frames = ups.SelectMany(u => u.Frames).ToList();
            for (int i = 1; i < frames.Count; i++)
            {
                Assert.That(frames[i].TMs - frames[i - 1].TMs, Is.GreaterThanOrEqualTo(900ul), "about one frame per second");
            }

            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task KindsFilterDeliversOnlyThoseKinds()
        {
            var world = Producers.World(8, 3, 3, 3, 3);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var s = await Subscriber(kinds: 4);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Live.Count == 3), Is.True);
            Assert.That(s.Region(1000, 1000).Stream.Live.Values.All(e => e.State.Kind == EntityKind.Vehicle), Is.True);
            Assert.That(s.Updates(1000, 1000).All(u => u.Params.Kinds == 15 && u.Level == 0), Is.True, "the filter is not a quality reduction");
            // A new filter starts the streams again (higher stream numbers).
            await s.SubscribeAsync(1, 1000, 1000, 1000, 1000, 1);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.StreamNo >= 2 && s.Region(1000, 1000).Stream.Live.Count == 3
                && s.Region(1000, 1000).Stream.Live.Values.All(e => e.State.Kind == EntityKind.Avatar)), Is.True);
            // The subscriber model applies the new filter as soon as Subscribe is sent; updates already in flight may be discarded
            // (gap C-01): only kind-not-allowed discards of the first stream are tolerated here.
            lock (s.Gate)
            {
                Assert.That(s.MessageViolations, Is.Empty);
                Assert.That(s.RegionViolations.All(r => r.V.Rule == "kind-not-allowed"), Is.True, s.Problems);
            }
        }

        [Test]
        public async Task HiddenReachesSubscribersAsRemoved()
        {
            var world = Producers.World(9, 3, 3, 0, 0, moving: false);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Live.Count == 6), Is.True);
            var physical = world.Objects.First(o => o.Kind == EntityKind.Physical);
            physical.Visible = false; // the producer sends hidden (op 3)
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Live.Count == 5), Is.True);
            var states = s.Updates(1000, 1000).SelectMany(u => u.Frames).SelectMany(f => f.States).ToList();
            Assert.That(states.Any(st => st.Op == Op.Hidden), Is.False, "the public never sees hidden");
            Assert.That(states.Count(st => st.Op == Op.Removed), Is.EqualTo(1));
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task OptOutsFailClosedAndAreRemoved()
        {
            var world = Producers.World(10, 4, 2, 0, 0, moving: false);
            _producers.Start(_relay.Base, Guid.NewGuid(), 1000, 1000, world);
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Live.Count == 6), Is.True);
            // A user whose flag is unknown is suppressed (fail closed), as is everything in a parcel with an unknown opt-out.
            world.Objects.First(o => o.Kind == EntityKind.Avatar).UserOptOut = UserFlag.Unknown;
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Live.Count == 5), Is.True, "unknown user flag hides the avatar");
            world.OptOuts = new OptOutWorld { Region = OptOut.None, Parcels = { new ParcelInfo { Id = "p", X0 = 0, Y0 = 0, X1 = 63, Y1 = 63, OptOut = OptOut.Unknown } } };
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Live.Count == 0), Is.True, "an unknown parcel opt-out hides everything");
            Assert.That(s.Updates(1000, 1000).SelectMany(u => u.Frames).SelectMany(f => f.States).Any(st => st.Op == Op.Hidden), Is.False);
            // A region opted out with "all": the producer closes normally and the region is gone at once.
            world.OptOuts = new OptOutWorld { Region = OptOut.All, Parcels = { new ParcelInfo { Id = "p", X0 = 0, Y0 = 0, X1 = 63, Y1 = 63 } } };
            Assert.That(await Wait.For(() => s.Region(1000, 1000) == null), Is.True, "gone");
            lock (s.Gate)
            {
                Assert.That(s.Messages.SelectMany(m => m.Gone).Any(g => g.GridX == 1000 && g.Reason == 1), Is.True);
            }

            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task StaleThenGoneAfterAnUncleanEnd()
        {
            await _relay.DisposeAsync();
            _relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, StaleGraceMs = 800, MaxSubscribersPerAddress = 100, AttemptIntervalMs = 0,
            }));
            var world = Producers.World(11, 2, 0, 0, 0);
            var region = Guid.NewGuid();
            var p = _producers.Start(_relay.Base, region, 1000, 1000, world, o => { o.BackoffInitialMs = 5000; o.BackoffMaxMs = 10000; });
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true), Is.True);
            _relay.Core.Registry.CurrentSession(region).Socket.Abort(); // the connection drops without a close
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Status == 1), Is.True, "stale");
            long staleAt = Environment.TickCount64;
            Assert.That(await Wait.For(() => s.Region(1000, 1000) == null, 3000), Is.True, "gone after the grace");
            Assert.That(Environment.TickCount64 - staleAt, Is.GreaterThan(500));
            lock (s.Gate)
            {
                Assert.That(s.Messages.SelectMany(m => m.Gone).Single().Reason, Is.EqualTo(1u));
            }

            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task ProducerPauseAndAggregateReachSubscribersThroughTheControlChannel()
        {
            await _relay.DisposeAsync();
            _relay = await TestRelay.StartAsync(TestRelay.Options(o => new RelayOptions
            {
                KeyDigests = o.KeyDigests, Port = 0, MaxSubscribersPerAddress = 100, AttemptIntervalMs = 0, AdaptiveQuality = false,
            }));
            var world = Producers.World(12, 4, 2, 0, 0);
            var region = Guid.NewGuid();
            _producers.Start(_relay.Base, region, 1000, 1000, world);
            var s = await Subscriber();
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.HasFrame == true), Is.True);
            var session = _relay.Core.Registry.CurrentSession(region);
            var c = DefaultLadder.DefaultControl(2);
            c.Params = DefaultLadder.Level(6);
            Assert.That(await session.SendControlAsync(c), Is.True);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Level == 6), Is.True, "paused");
            Assert.That(s.Region(1000, 1000).Stream.Live, Is.Empty);
            c = DefaultLadder.DefaultControl(3);
            c.Params = DefaultLadder.Level(5);
            Assert.That(await session.SendControlAsync(c), Is.True);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Mode == ParamsRules.Mode.Aggregate, 8000), Is.True, "aggregate");
            c = DefaultLadder.DefaultControl(4);
            Assert.That(await session.SendControlAsync(c), Is.True);
            Assert.That(await Wait.For(() => s.Region(1000, 1000)?.Stream.Mode == ParamsRules.Mode.Dots && s.Region(1000, 1000).Level == 0, 8000), Is.True, "dots");
            Assert.That(_relay.Core.Registry.CurrentSession(region), Is.SameAs(session), "the same session throughout");
            Assert.That(session.NewestControl.ControlSeq, Is.EqualTo(4u));
            Assert.That(s.Clean, Is.True, s.Problems);
        }

        [Test]
        public async Task ManyRegionsAndTheirTiles()
        {
            for (uint i = 0; i < 4; i++)
            {
                _producers.Start(_relay.Base, Guid.NewGuid(), 1000 + i % 2, 1000 + i / 2, Producers.World(20 + (int)i, 2, 1, 0, 0));
            }

            var s = await TestSubscriber.ConnectAsync(_relay.Base);
            _subs.Add(s);
            await s.SubscribeAsync(2, 1000, 1000, 1000, 1000); // one zoom-2 tile holds 2 x 2 regions
            Assert.That(await Wait.For(() => { lock (s.Gate) { return s.Model.Regions.Count == 4 && s.Model.Regions.Values.All(r => r.Stream.HasFrame); } }), Is.True);
            await s.SubscribeAsync(1, 1001, 1001, 1001, 1001);
            Assert.That(await Wait.For(() => { lock (s.Gate) { return s.Model.Regions.Count == 1; } }), Is.True, "three left the subscription");
            lock (s.Gate)
            {
                Assert.That(s.Messages.SelectMany(m => m.Gone).Count(g => g.Reason == 0), Is.EqualTo(3));
            }

            Assert.That(s.Clean, Is.True, s.Problems);
        }
    }
}
