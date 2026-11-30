using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.LiveMap.StandIn;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>
    /// The stand-in's producer logic against the relay's model of the producer leg (the same rules the vectors pin), in virtual time:
    /// every message the producer hands over must be accepted; discards, controls, opt-outs, rotation and the dot cap are exercised.
    /// </summary>
    [TestFixture]
    public class StandInCoreTests
    {
        /// <summary>A producer, the relay model and a virtual clock.</summary>
        private sealed class Rig
        {
            public SyntheticWorld World;
            public ProducerCore Core;
            public ProducerSessionModel Relay = new ProducerSessionModel();
            public ProducerRateLimiter Rate = new ProducerRateLimiter();
            public long Now;
            public int StepMs = 20;
            public bool SocketOpen = true;
            public List<RegionData> Sent = new List<RegionData>();
            public Control Control;
            public List<string> ControlLog = new List<string>();
            public List<string> StallLog = new List<string>();

            public Rig(SyntheticWorld world, Control control = null, ProducerCoreOptions options = null)
            {
                World = world;
                Control = control ?? DefaultLadder.DefaultControl();
                Core = new ProducerCore(options ?? new ProducerCoreOptions { Indices = new SeededIndexSource(7) });
                Assert.That(Relay.OnHello(Session.Hello()), Is.Null);
                Assert.That(Relay.OnRelayMessage(new RelayMessage { Hello = new RelayHello { Control = Control } }), Is.Null);
                Assert.That(Core.OnRelayHello(new RelayHello { Control = Control }, 0), Is.Null);
            }

            public void SendControl(Control c)
            {
                Control = c;
                ControlLog.Add($"{c.ControlSeq}@{Now}(L{ParamsRules.Level(c.Params)} {c.Params.FrameIntervalMs}ms)");
                Assert.That(Relay.OnRelayMessage(new RelayMessage { Control = c }, Now), Is.Null);
                Assert.That(Core.OnControl(c, Now), Is.Null);
            }

            public void Run(int ms)
            {
                long end = Now + ms;
                for (; Now < end; Now += StepMs)
                {
                    World.Step(StepMs);
                    Core.Tick(Now, () => World.TakeSample());
                    if (SocketOpen)
                    {
                        var m = Core.TakeMessage(Now);
                        if (m != null)
                        {
                            var v = Relay.OnProducerMessage(new ProducerMessage { Data = m }, Now);
                            Assert.That(v, Is.Null, $"t={Now} message {m.MessageSeq} (control {m.ControlSeq}, effective {m.Effective.FrameIntervalMs}ms x{m.Effective.FramesPerMessage} L{m.Effective.Layout} k{m.Effective.Kinds} c{m.Effective.AggregateCellM} p{m.Effective.Paused}, {m.Frames.Count} frames): {v}\ncontrols: {string.Join(", ", ControlLog)}\nlast messages: {string.Join(" ", Sent.TakeLast(6).Select(x => $"#{x.MessageSeq}@c{x.ControlSeq}"))}\nstalls: {string.Join(", ", StallLog)}");
                            var rv = Rate.OnDataMessage(Now, m);
                            Assert.That(rv, Is.Null, $"t={Now} message {m.MessageSeq} ({m.Effective.FrameIntervalMs}ms x{m.Effective.FramesPerMessage}, {m.Frames.Count} frames): {rv}\ncontrols: {string.Join(", ", ControlLog)}\nrecent: {string.Join(" ", Sent.TakeLast(14).Select(x => $"#{x.MessageSeq}[{x.Frames.Count}f {x.Effective.FrameIntervalMs}x{x.Effective.FramesPerMessage}]"))}");

                            Sent.Add(m);
                        }
                    }
                }
            }

            public IEnumerable<Frame> Frames => Sent.SelectMany(m => m.Frames);
            public IEnumerable<EntityState> States => Frames.SelectMany(f => f.States);
        }

        private static SyntheticWorld Populated(int seed = 3, int av = 8, int phys = 5, int veh = 3, int emit = 3)
        {
            var w = new SyntheticWorld(seed);
            w.Populate(av, phys, veh, emit);
            foreach (var o in w.Objects) { o.Vx = o.Vy = 0; o.Moving = false; } // stay put unless a test moves them
            return w;
        }

        private static Control Level(int level, uint seq, Func<Control, Control> tweak = null)
        {
            var c = DefaultLadder.DefaultControl(seq);
            c.Params = DefaultLadder.Level(level);
            return tweak == null ? c : tweak(c);
        }

        public static IEnumerable<int> Seeds() => Enumerable.Range(11, 80);

        [Test]
        public void FirstFrameIsASnapshotAndStateMatchesTheWorld()
        {
            var rig = new Rig(Populated());
            rig.Run(2000);
            var first = rig.Sent[0].Frames[0];
            Assert.That(first.Kind, Is.EqualTo(FrameKind.Snapshot));
            Assert.That(first.Epoch, Is.EqualTo(1u));
            Assert.That(first.FrameSeq, Is.EqualTo(1ul));
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(19));
            Assert.That(rig.Core.Engine.LiveCount, Is.EqualTo(19));
            Assert.That(rig.Relay.Stream.Live.Keys.OrderBy(k => k), Is.EqualTo(rig.Core.Engine.LiveIndices.OrderBy(k => k)));
        }

        [Test]
        public void IndicesAreRandomAndNotDerivedFromSimulatorIds()
        {
            var w = Populated();
            var rig = new Rig(w, options: new ProducerCoreOptions { Indices = new CryptoIndexSource() });
            rig.Run(1000);
            var indices = rig.Relay.Stream.Live.Keys.OrderBy(k => k).ToList();
            var ids = w.Objects.Select(o => (uint)o.Id).ToList();
            Assert.That(indices.Count, Is.EqualTo(19));
            Assert.That(indices.Intersect(ids).Count(), Is.LessThan(19), "indices are not the simulator ids");
            Assert.That(indices.Select((v, i) => v - (uint)i).Distinct().Count(), Is.GreaterThan(1), "indices are not consecutive");
        }

        [Test]
        public void MovingEntitiesAreSentAsDeltasAndStillEntitiesAreNotRepeated()
        {
            var w = Populated();
            var rig = new Rig(w);
            rig.Run(1000);
            var mover = w.Objects.First(o => o.Kind == EntityKind.Vehicle);
            mover.Moving = true;
            mover.Vx = 5;
            rig.Run(2000);
            var later = rig.Sent.SelectMany(m => m.Frames).Where(f => f.Kind == FrameKind.Delta).ToList();
            Assert.That(later, Is.Not.Empty);
            Assert.That(later.All(f => MotionBlob.Count(f.Motion, 1) <= 1), Is.True, "only the one moving entity has records");
        }

        [Test]
        public void StateChangesHideRemoveAndUpdateWithTheRateLimit()
        {
            var w = Populated();
            var rig = new Rig(w);
            rig.Run(1000);
            var ball = w.Objects.First(o => o.Kind == EntityKind.Physical);
            var car = w.Objects.First(o => o.Kind == EntityKind.Vehicle);
            var av = w.Objects.First(o => o.Kind == EntityKind.Avatar);
            // Flickering colour: at most one updated per second.
            for (int i = 0; i < 20; i++)
            {
                w.Recolour(ball, 0x01000000u | (uint)(i * 1000));
                rig.Run(100);
            }

            int updates = rig.States.Count(s => s.Op == Op.Updated);
            Assert.That(updates, Is.InRange(1, 3));
            w.Derez(car);
            av.Visible = false;
            rig.Run(400);
            Assert.That(rig.States.Count(s => s.Op == Op.Removed), Is.EqualTo(1));
            Assert.That(rig.States.Count(s => s.Op == Op.Hidden), Is.EqualTo(1));
            // The avatar comes back under a new index, but not before the re-add interval.
            long hiddenAt = rig.Now;
            av.Visible = true;
            rig.Run(600);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(17), "still within the re-add interval");
            rig.Run(1000);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(18));
        }

        [Test]
        public void OptOutHidesAtOnceAndTheEntityStaysOutUntilItLeaves()
        {
            var w = Populated();
            var av = w.Objects.First(o => o.Kind == EntityKind.Avatar);
            av.X = 100; av.Y = 100;
            var rig = new Rig(w);
            rig.Run(1500);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(19));
            // The parcel under the avatar opts out of avatars.
            w.OptOuts = new OptOutWorld
            {
                Parcels =
                {
                    new ParcelInfo { Id = "private", X0 = 20, Y0 = 20, X1 = 30, Y1 = 30, OptOut = OptOut.Avatars },
                    new ParcelInfo { Id = "rest", X0 = 0, Y0 = 0, X1 = 63, Y1 = 63, OptOut = OptOut.None },
                },
            };
            int before = rig.Sent.Count;
            rig.Run(200);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(18), "the avatar is gone from the relay's live set within a frame or two");
            Assert.That(rig.Sent.Count, Is.GreaterThan(before));
            // A user who opts out is also suppressed; unknown is suppressed.
            var other = w.Objects.Where(o => o.Kind == EntityKind.Avatar && o != av).First();
            other.UserOptOut = UserFlag.Unknown;
            rig.Run(300);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(17));
            // A vehicle carrying an opted-out avatar is suppressed too.
            var car = w.Objects.First(o => o.Kind == EntityKind.Vehicle);
            car.Seated.Add(new SyntheticObject { UserOptOut = UserFlag.On });
            rig.Run(300);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(16));
        }

        [Test]
        public void HideAfterAQueuedBacklogDiscardsAndSendsASnapshotWithoutTheEntity()
        {
            var w = Populated();
            var av = w.Objects.First(o => o.Kind == EntityKind.Avatar);
            av.X = 100; av.Y = 100;
            var control = Level(1, 1);
            control.Params.FramesPerMessage = 5; // batches of five frames
            var rig = new Rig(w, control);
            rig.Run(6000);
            // The socket stalls; a message waits; the avatar enters a private parcel.
            rig.SocketOpen = false;
            rig.Run(1500);
            w.OptOuts = new OptOutWorld
            {
                Parcels =
                {
                    new ParcelInfo { Id = "private", X0 = 20, Y0 = 20, X1 = 30, Y1 = 30, OptOut = OptOut.Avatars },
                    new ParcelInfo { Id = "rest", X0 = 0, Y0 = 0, X1 = 63, Y1 = 63, OptOut = OptOut.None },
                },
            };
            rig.Run(100);
            rig.SocketOpen = true;
            rig.Run(100);
            Assert.That(rig.Core.DiscardedMessages, Is.GreaterThan(0));
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(18), string.Join("\n", rig.Sent.TakeLast(8).Select(m => $"msg {m.MessageSeq} ctl {m.ControlSeq} fpm {m.Effective.FramesPerMessage}: " + string.Join(" | ", m.Frames.Select(f => $"f{f.FrameSeq} k{f.Kind} e{f.Epoch} t{f.TMs} states[{string.Join(",", f.States.Select(x => x.Index + ":" + x.Op))}]")))));
            Assert.That(rig.Frames.Last(f => f.Kind == FrameKind.Snapshot).States.Count, Is.EqualTo(18));
        }

        [Test]
        public void DiscardsAreHealedBySnapshots()
        {
            var w = Populated();
            var rig = new Rig(w);
            rig.Run(3000);
            uint epoch = rig.Relay.Stream.Epoch;
            var movers = w.Objects.Take(6).ToList();
            foreach (var o in movers) { o.Moving = true; }
            for (int round = 0; round < 6; round++)
            {
                rig.SocketOpen = false;
                foreach (var o in movers) { o.Vx = round + 1; o.Vy = 0.5f; }
                var extra = w.AddPhysical(30 + round, 30, 20);
                rig.Run(1200); // messages pile up; all but the newest are discarded
                w.Derez(extra);
                rig.SocketOpen = true;
                rig.Run(3000);
            }

            Assert.That(rig.Core.DiscardedMessages, Is.GreaterThan(3));
            Assert.That(rig.Relay.Stream.Epoch, Is.EqualTo(epoch), "same-epoch healing: no rotation here");
            // Numbering has no gaps.
            Assert.That(rig.Sent.Select(m => m.MessageSeq), Is.EqualTo(Enumerable.Range(1, rig.Sent.Count).Select(i => (ulong)i)));
            // The relay's live set agrees with the engine's.
            Assert.That(rig.Relay.Stream.Live.Keys.OrderBy(k => k), Is.EqualTo(rig.Core.Engine.LiveIndices.OrderBy(k => k)));
        }

        [Test]
        public void DiscardedRotationIsHealedIntoTheNextEpoch()
        {
            var w = Populated();
            var c = DefaultLadder.DefaultControl(1);
            c.RotationIntervalS = 60;
            var rig = new Rig(w, c);
            rig.Run(59_000);
            Assert.That(rig.Relay.Stream.Epoch, Is.EqualTo(1u));
            rig.SocketOpen = false;
            rig.Run(2000); // the rotation snapshot is built and discarded
            rig.SocketOpen = true;
            rig.Run(2000);
            Assert.That(rig.Relay.Stream.Epoch, Is.EqualTo(2u), "the heal after a lost rotation uses the next epoch");
            Assert.That(rig.Core.DiscardedMessages, Is.GreaterThan(0));
        }

        [Test]
        public void RotationGivesEveryEntityANewIndexInTheNextEpoch()
        {
            var rig = new Rig(Populated(), DefaultLadder.DefaultControl(1));
            rig.Control.RotationIntervalS = 60;
            rig.SendControl(new Control { ControlSeq = 2, Params = DefaultLadder.Level(0), SnapshotIntervalFrames = 25, StateMinIntervalMs = 1000, MaxEntities = 1000, RotationIntervalS = 60 });
            rig.Run(130_000);
            Assert.That(rig.Relay.Stream.Epoch, Is.GreaterThanOrEqualTo(2u));
            var snaps = rig.Frames.Where(f => f.Kind == FrameKind.Snapshot).ToList();
            Assert.That(snaps.Select(f => f.Epoch).Distinct().Count(), Is.EqualTo((int)rig.Relay.Stream.Epoch));
            var firstOfEpoch = snaps.GroupBy(f => f.Epoch).Select(g => g.First()).ToList();
            Assert.That(firstOfEpoch.Count, Is.GreaterThanOrEqualTo(2));
        }

        [Test]
        public void PeriodicSnapshotsAreSent()
        {
            var rig = new Rig(Populated());
            rig.Run(30_000); // 150 frames at 5 fps, interval 25 frames
            int snapshots = rig.Frames.Count(f => f.Kind == FrameKind.Snapshot);
            Assert.That(snapshots, Is.InRange(5, 7));
            Assert.That(rig.Relay.Stream.Epoch, Is.EqualTo(1u));
        }

        [Test]
        public void HeartbeatsKeepTheSessionAliveWhenNothingIsDue()
        {
            var w = new SyntheticWorld(1);
            var rig = new Rig(w, Level(3, 1)); // 1000 ms frames
            rig.Run(60_000);
            var times = new List<long>();
            Assert.That(rig.Sent.Count, Is.GreaterThan(30));
            // never more than 5 s between messages (checked on the virtual clock through the model's message_seq and our own record)
            Assert.That(rig.Sent.Last().MessageSeq, Is.EqualTo((ulong)rig.Sent.Count));
        }

        [Test]
        public void HeartbeatCadenceWithSlowFramesIsAtMostFiveSeconds()
        {
            var w = Populated(emit: 0);
            var c = DefaultLadder.DefaultControl(1);
            c.Params = new Params { FrameIntervalMs = 4000, FramesPerMessage = 10, Layout = 2, Kinds = 15 };
            var rig = new Rig(w, c);
            var times = new List<long>();
            for (int i = 0; i < 40_000 / 20; i++)
            {
                rig.Run(20);
                if (rig.Sent.Count > times.Count) { times.Add(rig.Now); }
            }

            Assert.That(times.Count, Is.GreaterThan(7), string.Join(",", times));
            for (int i = 1; i < times.Count; i++)
            {
                Assert.That(times[i] - times[i - 1], Is.LessThanOrEqualTo(5000 + 40), $"message {i}");
            }
        }

        [Test]
        public void ControlLadderIsFollowedUpAndDown()
        {
            var w = Populated();
            var rig = new Rig(w);
            rig.Run(2000);
            uint seq = 1;
            foreach (int level in new[] { 1, 2, 3, 4, 5, 6, 0, 3, 5, 0 })
            {
                var c = Level(level, ++seq);
                if (level == 4) { c.Params.Kinds = 7; }
                rig.SendControl(c);
                rig.Run(6000);
                var e = rig.Core.LastEffective;
                Assert.That(ParamsRules.Level(e), Is.EqualTo((uint)level), $"level {level}");
                if (level == 6)
                {
                    Assert.That(rig.Relay.Stream.Mode, Is.EqualTo(ParamsRules.Mode.Paused));
                    Assert.That(rig.Relay.Stream.Live, Is.Empty);
                }
            }

            Assert.That(rig.Relay.Stream.Mode, Is.EqualTo(ParamsRules.Mode.Dots));
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(19));
            Assert.That(rig.Relay.Stream.Epoch, Is.GreaterThan(1u));
        }

        [Test]
        public void KindsDropRemovesTheDroppedKindsInTheFirstFrame()
        {
            var w = Populated();
            var rig = new Rig(w);
            rig.Run(2000);
            var c = Level(0, 2);
            c.Params.Kinds = 7; // emitters dropped
            rig.SendControl(c);
            rig.Run(2000);
            Assert.That(rig.Relay.Stream.Live.Values.Any(l => l.State.Kind == EntityKind.Emitter), Is.False);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(16));
            var removed = rig.States.Count(s => s.Op == Op.Removed);
            Assert.That(removed, Is.EqualTo(3), string.Join("\n", rig.Sent.Select(m => $"msg {m.MessageSeq} ctl {m.ControlSeq} kinds {m.Effective.Kinds}: " + string.Join(" | ", m.Frames.Select(f => $"f{f.FrameSeq} k{f.Kind} e{f.Epoch} t{f.TMs} states[{string.Join(",", f.States.Select(x => x.Index + ":" + x.Op))}]")))));
        }

        [Test]
        public void CoarseLayoutStartsANewEpochWithASnapshot()
        {
            var rig = new Rig(Populated());
            rig.Run(2000);
            rig.SendControl(Level(2, 2));
            rig.Run(2000);
            Assert.That(rig.Relay.Stream.Epoch, Is.EqualTo(2u));
            Assert.That(rig.Relay.Stream.EpochLayout, Is.EqualTo(Layout.Coarse));
            var f = rig.Frames.First(x => x.Epoch == 2);
            Assert.That(f.Kind, Is.EqualTo(FrameKind.Snapshot));
        }

        [Test]
        public void OverTheDotCapTheProducerAggregatesAndReturnsAfterTenSeconds()
        {
            var w = Populated(av: 30, phys: 0, veh: 0, emit: 0);
            var c = DefaultLadder.DefaultControl(1);
            c.MaxEntities = 20;
            var rig = new Rig(w, c);
            rig.Run(3000);
            Assert.That(rig.Relay.Stream.Mode, Is.EqualTo(ParamsRules.Mode.Aggregate));
            Assert.That(rig.Core.CapAggregate, Is.True);
            // Now below the cap but above 90% of it: stays aggregate.
            foreach (var o in w.Objects.Take(11).ToList()) { w.Derez(o); } // 19 left: 95% of 20
            rig.Run(15_000);
            Assert.That(rig.Relay.Stream.Mode, Is.EqualTo(ParamsRules.Mode.Aggregate));
            foreach (var o in w.Objects.Take(2).ToList()) { w.Derez(o); } // 17 left: below 90%
            rig.Run(9000);
            Assert.That(rig.Relay.Stream.Mode, Is.EqualTo(ParamsRules.Mode.Aggregate), "not before 10 s");
            rig.Run(4000);
            Assert.That(rig.Relay.Stream.Mode, Is.EqualTo(ParamsRules.Mode.Dots));
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(17));
        }

        [Test]
        public void ARegionOpenedOverTheCapStartsWithAnAggregateFrame()
        {
            var w = Populated(av: 30, phys: 0, veh: 0, emit: 0);
            var c = DefaultLadder.DefaultControl(1);
            c.MaxEntities = 20;
            var rig = new Rig(w, c);
            rig.Run(400);
            var first = rig.Sent[0].Frames[0];
            Assert.That(first.Kind, Is.EqualTo(FrameKind.Aggregate));
            Assert.That(first.Epoch, Is.EqualTo(1u));
            Assert.That(rig.Sent[0].Effective.AggregateCellM, Is.EqualTo(32u));
        }

        [Test]
        public void SelfDegradationNeverSendsMoreThanTheControl()
        {
            var w = Populated();
            var rig = new Rig(w);
            rig.Run(1500);
            rig.Core.SelfLimit = new Params { FrameIntervalMs = 1000, FramesPerMessage = 3, Layout = 2, Kinds = 7 };
            rig.Run(8000);
            Assert.That(rig.Core.LastEffective.FrameIntervalMs, Is.EqualTo(1000u));
            Assert.That(rig.Core.LastEffective.Layout, Is.EqualTo(2u));
            Assert.That(rig.Core.LastEffective.Kinds, Is.EqualTo(7u));
        }

        [Test]
        public void EntitiesLeavingTheRegionAreRemoved()
        {
            var w = Populated();
            var runner = w.Objects.First(o => o.Kind == EntityKind.Physical);
            runner.X = 250; runner.Vx = 20; runner.Moving = true;
            var rig = new Rig(w);
            rig.Run(2000);
            Assert.That(rig.States.Any(s => s.Op == Op.Removed), Is.True);
            Assert.That(rig.Relay.Stream.Live.Count, Is.EqualTo(18));
        }

        [Test]
        public void EmittersCarryParticlesAndAvatarsCarryNoAppearance()
        {
            var rig = new Rig(Populated());
            rig.Run(1000);
            foreach (var l in rig.Relay.Stream.Live.Values)
            {
                if (l.State.Kind == EntityKind.Emitter) { Assert.That(l.State.Particles, Is.Not.Null); }
                if (l.State.Kind == EntityKind.Avatar) { Assert.That((l.State.Color, l.State.SizeClass, l.State.Particles), Is.EqualTo((0u, 0u, (ParticleSummary)null))); }
            }
        }

        [Test]
        public void ControlWithInvalidRangesIsRefusedByTheProducer()
        {
            var core = new ProducerCore();
            Assert.That(core.OnRelayHello(new RelayHello { Control = DefaultLadder.DefaultControl() }, 0), Is.Null);
            var bad = DefaultLadder.DefaultControl(2);
            bad.MaxEntities = 5000;
            Assert.That(core.OnControl(bad, 10)?.CloseCode, Is.EqualTo(4000));
            Assert.That(core.OnControl(DefaultLadder.DefaultControl(1), 10)?.Rule, Is.EqualTo("control-goes-back"));
        }

        [Test]
        public void LargeBatchesEndEarlyToStayUnderTheMessageLimit()
        {
            var w = new SyntheticWorld(2);
            var rnd = new Random(2);
            for (int i = 0; i < 4000; i++)
            {
                var a = w.AddAvatar(70 + (float)rnd.NextDouble() * 120, 70 + (float)rnd.NextDouble() * 120, 30);
                a.Vx = (float)rnd.NextDouble() * 4 - 2;
                a.Vy = (float)rnd.NextDouble() * 4 - 2;
            }

            var c = DefaultLadder.DefaultControl(1);
            c.Params = new Params { FrameIntervalMs = 1000, FramesPerMessage = 10, Layout = 1, Kinds = 15 };
            c.MaxEntities = 4096;
            var rig = new Rig(w, c) { StepMs = 100 };
            rig.Run(30_000);
            Assert.That(rig.Sent.Count, Is.GreaterThan(3));
            Assert.That(rig.Sent.Max(m => Wire.Encode(new ProducerMessage { Data = m }).Length), Is.LessThanOrEqualTo(Limits.ProducerMessageBytes));
            Assert.That(rig.Sent.Any(m => m.Frames.Count is > 0 and < 10), Is.True, "batches ended early on size");
            Assert.That(rig.Relay.Stream.Live.Count, Is.GreaterThan(3900));
        }

        [Test]
        public void ASlowSessionOpensWithAHeartbeatAndBatchesFramesLater()
        {
            var c = DefaultLadder.DefaultControl(1);
            c.Params = new Params { FrameIntervalMs = 4000, FramesPerMessage = 5, Layout = 1, Kinds = 15 };
            var rig = new Rig(Populated(), c);
            rig.Run(40_000);
            Assert.That(rig.Sent[0].Frames.Count, Is.EqualTo(0), "the first message is a heartbeat while the first batch fills");
            var first = rig.Frames.First();
            Assert.That((first.Kind, first.FrameSeq, first.Epoch), Is.EqualTo((FrameKind.Snapshot, 1ul, 1u)));
        }

        [Test]
        public void ASlowerControlIsNamedWithinTheOldInterval()
        {
            var rig = new Rig(Populated());
            rig.Run(3000);
            var c = DefaultLadder.DefaultControl(2);
            c.Params = new Params { FrameIntervalMs = 10_000, FramesPerMessage = 1, Layout = 2, Kinds = 7 }; // everything changes at once
            rig.SendControl(c);
            rig.Run(2500);
            var named = rig.Sent.First(m => m.ControlSeq == 2);
            Assert.That(named.Frames.Count, Is.GreaterThan(0), "the first frame under the control is already out");
            Assert.That(rig.Relay.Stream.Epoch, Is.EqualTo(2u));
        }

        [TestCaseSource(nameof(Seeds))]
        public void RandomisedScenariosAreAcceptedByTheRelayModel(int seed)
        {
            var rnd = new Random(seed);
            var w = new SyntheticWorld(seed);
            w.Populate(10, 6, 4, 4);
            var c = DefaultLadder.DefaultControl(1);
            c.MaxEntities = 40;
            var rig = new Rig(w, c, new ProducerCoreOptions { Indices = new SeededIndexSource(seed) });
            uint seq = 1;
            long lastControlAt = -100_000;
            for (int step = 0; step < 220; step++)
            {
                switch (rnd.Next(14))
                {
                    case 0: w.Derez(w.Objects[rnd.Next(w.Objects.Count)]); break;
                    case 1: w.AddAvatar(rnd.Next(256), rnd.Next(256)); break;
                    case 2: w.AddVehicle(rnd.Next(256), rnd.Next(256), 30); break;
                    case 3: w.AddEmitter(rnd.Next(256), rnd.Next(256), 30); break;
                    case 4: w.Objects[rnd.Next(w.Objects.Count)].Visible = rnd.Next(2) == 0; break;
                    case 5: w.Recolour(w.Objects.First(o => o.Kind == EntityKind.Physical || o.Kind == EntityKind.Vehicle), 0x01000000u | (uint)rnd.Next(0xffffff)); break;
                    case 6 when rig.Now - lastControlAt >= 8000:
                    {
                        lastControlAt = rig.Now;
                        var cc = DefaultLadder.DefaultControl(++seq);
                        int level = rnd.Next(7);
                        cc.Params = DefaultLadder.Level(level, rnd.Next(2) == 0 ? 7u : 5u);
                        cc.MaxEntities = (uint)(10 + rnd.Next(60));
                        cc.SnapshotIntervalFrames = (uint)(5 + rnd.Next(40));
                        cc.StateMinIntervalMs = (uint)(250 + rnd.Next(4) * 250);
                        cc.RotationIntervalS = 60;
                        rig.SendControl(cc);
                        break;
                    }

                    case 7: rig.SocketOpen = rnd.Next(3) != 0; rig.StallLog.Add($"{(rig.SocketOpen ? "open" : "stall")}@{rig.Now}"); break;
                    case 8:
                    {
                        w.OptOuts = new OptOutWorld
                        {
                            Region = rnd.Next(10) == 0 ? OptOut.Avatars : OptOut.None,
                            Parcels =
                            {
                                new ParcelInfo { Id = "p", X0 = 0, Y0 = 0, X1 = 31, Y1 = 63, OptOut = (OptOut)rnd.Next(3) },
                                new ParcelInfo { Id = "q", X0 = 32, Y0 = 0, X1 = 63, Y1 = 63, OptOut = OptOut.None },
                            },
                        };
                        break;
                    }

                    case 9: w.Objects[rnd.Next(w.Objects.Count)].UserOptOut = (UserFlag)rnd.Next(3); break;
                    case 10: foreach (var o in w.Objects.Where(o => o.Moving)) { o.Vx = rnd.Next(-30, 30); o.Vy = rnd.Next(-30, 30); } break;
                    default: break;
                }

                rig.Run(rnd.Next(1, 25) * 100);
            }

            rig.SocketOpen = true;
            rig.Run(5000);
            Assert.That(rig.Sent.Count, Is.GreaterThan(20));
            // Every frame the relay accepted keeps the numbering gap-free.
            Assert.That(rig.Frames.Select(f => f.FrameSeq), Is.EqualTo(Enumerable.Range(1, rig.Frames.Count()).Select(i => (ulong)i)));
        }
    }
}
