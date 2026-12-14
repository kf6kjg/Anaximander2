using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.LiveMap.Visibility;
using NUnit.Framework;

namespace Anaximander.LiveMap.Tests
{
    /// <summary>
    /// Checks of the normative rules that the vector files do not discriminate (a mutation that rounds instead of floors passes every vector),
    /// plus rate and size rules the vectors cannot carry because they need a clock. Each is stated by the prose of docs/live-map.
    /// </summary>
    [TestFixture]
    public class RuleTests
    {
        [Test]
        public void AvatarRoleRoundTripsAndIsAllowedOnlyOnLiveAvatarStates()
        {
            var avatar = new EntityState { Index = 1, Op = Op.Added, Kind = EntityKind.Avatar, AvatarRole = AvatarRole.Bot };
            var frame = new Frame { States = { avatar } };
            var encoded = Wire.Encode(new ProducerMessage { Data = new RegionData { Frames = { frame } } });
            var decoded = Wire.Decode<ProducerMessage>(encoded).Data.Frames.Single().States.Single();
            Assert.That(decoded.AvatarRole, Is.EqualTo(AvatarRole.Bot));
            Assert.That(StateRules.ValidateComplete(decoded), Is.Null);
            Assert.That(avatar.SameAppearance(decoded), Is.True);
            decoded.AvatarRole = AvatarRole.Person;
            Assert.That(avatar.SameAppearance(decoded), Is.False);
            decoded.Kind = EntityKind.Vehicle;
            Assert.That(StateRules.ValidateComplete(decoded), Is.Not.Null);
            Assert.That(StateRules.ValidateEnd(new EntityState { Index = 1, Op = Op.Removed, AvatarRole = AvatarRole.Bot }), Is.Not.Null);
        }

        [Test]
        public void SpriteYawAndAppearanceTravelTogether()
        {
            EntityState Vehicle(string linkset, string reference, uint? yaw) => new EntityState
            {
                Index = 1, Op = Op.Added, Kind = EntityKind.Vehicle, Linkset = linkset, Revision = linkset == null ? null : "1",
                SpriteReference = reference, RootYaw = yaw,
                FootprintWidthCm = linkset != null || reference != null ? 800u : 0, FootprintHeightCm = linkset != null || reference != null ? 1200u : 0,
            };
            Assert.That(StateRules.ValidateComplete(Vehicle("a", null, 0)), Is.Null);
            Assert.That(StateRules.ValidateComplete(Vehicle(null, "0123456789abcdef", 255)), Is.Null);
            Assert.That(StateRules.ValidateComplete(Vehicle("a", null, null)), Is.Not.Null, "an appearance needs its yaw");
            Assert.That(StateRules.ValidateComplete(Vehicle(null, "0123456789abcdef", null)), Is.Not.Null, "a reference needs its yaw");
            Assert.That(StateRules.ValidateComplete(Vehicle(null, null, 0)), Is.Not.Null, "yaw needs a sprite");
            Assert.That(StateRules.ValidateComplete(Vehicle(null, "", 0)), Is.Not.Null, "an empty reference is not a sprite");
        }

        [Test]
        public void QuantizationFloorsEveryFieldNotRounds()
        {
            // z at 1/16 m: 10.99 m is 175.84 sixteenths, floor 175 (round would be 176).
            Assert.That(Quantizer.TryQuantize(Layout.Full, EntityKind.Physical, 10.7f, 20.3f, 10.99f, 0, 0, 0, 1, out var r), Is.True);
            Assert.That((r.X, r.Y, r.Z), Is.EqualTo(((int)Math.Floor(10.7f * 256.0), (int)Math.Floor(20.3f * 256.0), 175)));
            // Layout 2: x = floor(x), z = floor(z / 16).
            Assert.That(Quantizer.TryQuantize(Layout.Coarse, EntityKind.Physical, 10.99f, 20.99f, 31.99f, 0, 0, 0, 1, out var c), Is.True);
            Assert.That((c.X, c.Y, c.Z), Is.EqualTo((10, 20, 1)));
            // Avatar altitude: the centre of the 4 m band, floor(z / 4) * 4 + 2.
            Assert.That(Quantizer.TryQuantize(Layout.Full, EntityKind.Avatar, 1, 1, 23f, 0, 0, 0, 1, out var a), Is.True);
            Assert.That(a.Z, Is.EqualTo(22 * 16));
            Assert.That(Quantizer.TryQuantize(Layout.Full, EntityKind.Avatar, 1, 1, 3.9f, 0, 0, 0, 1, out var a2), Is.True);
            Assert.That(a2.Z, Is.EqualTo(2 * 16));
            // Velocity rounds half up at 0.25 m/s (layout 1) and 1 m/s (layout 2).
            Quantizer.TryQuantize(Layout.Full, EntityKind.Physical, 1, 1, 1, 0.37f, -0.37f, 0.38f, 1, out var v);
            Assert.That((v.Vx, v.Vy, v.Vz), Is.EqualTo((1, -1, 2)));
            Quantizer.TryQuantize(Layout.Coarse, EntityKind.Physical, 1, 1, 1, 0.49f, -0.49f, 7, 1, out var vc);
            Assert.That((vc.Vx, vc.Vy), Is.EqualTo((0, 0)));
            Quantizer.TryQuantize(Layout.Coarse, EntityKind.Physical, 1, 1, 1, 0.5f, -0.5f, 7, 1, out var vc2);
            Assert.That((vc2.Vx, vc2.Vy), Is.EqualTo((1, 0)));
        }

        [Test]
        public void ADecodedPositionLiesInTheSameParcelCellAsTheTruePosition()
        {
            var rnd = new Random(42);
            for (int i = 0; i < 20_000; i++)
            {
                float x = (float)(rnd.NextDouble() * 255.9999), y = (float)(rnd.NextDouble() * 255.9999), z = (float)(rnd.NextDouble() * 200);
                if (i % 5 == 0) { x = MathF.Round(x / 4) * 4 - 1e-4f; x = Math.Clamp(x, 0, 255.99f); } // near a parcel boundary
                foreach (uint layout in new[] { Layout.Full, Layout.Coarse })
                {
                    Assert.That(Quantizer.TryQuantize(layout, EntityKind.Physical, x, y, z, 0, 0, 0, 1, out var rec), Is.True);
                    var d = Quantizer.Dequantize(layout, rec);
                    Assert.That(Math.Floor(d[0] / 4), Is.EqualTo(Math.Floor((double)x / 4)), $"x {x} layout {layout}");
                    Assert.That(Math.Floor(d[1] / 4), Is.EqualTo(Math.Floor((double)y / 4)), $"y {y} layout {layout}");
                    if (layout == Layout.Coarse)
                    {
                        Assert.That(Math.Floor(d[0]), Is.EqualTo(Math.Floor((double)x)), "same 1 m cell");
                    }
                }
            }
        }

        [Test]
        public void TheLowestLinkWithVisibleParticlesCarriesAnEmittersPosition()
        {
            var ps = new ParticleSystem
            {
                BurstPartCount = 5, BurstRateQ = 26, PartMaxAgeQ = 512, StartRgba = new[] { 128, 192, 255, 200 }, EndRgba = new[] { 255, 255, 255, 0 },
                StartScale = new[] { 16, 16 }, EndScale = new[] { 32, 32 },
            };
            var e = new EntityInput { ExtentM = 1 };
            e.Prims.Add(new PrimInput { Link = 4, Particles = ps });
            e.Prims.Add(new PrimInput { Link = 2, Particles = ps });
            e.Prims.Add(new PrimInput { Link = 3 });
            var d = EntityRules.Decide(e, _ => null);
            Assert.That(d.State.Kind, Is.EqualTo(EntityKind.Emitter));
            Assert.That(d.PositionLink, Is.EqualTo(2));
            Assert.That(d.State.Particles.Count, Is.EqualTo(196u), "two systems add up");
        }

        [Test]
        public void EmptyByteFieldsAreNotWritten()
        {
            var f = new Frame { FrameSeq = 1, TMs = 1, Epoch = 1, Motion = new byte[0], Aggregate = new byte[0] };
            Assert.That(Wire.Encode(new ProducerMessage { Data = new RegionData { MessageSeq = 1, Effective = new Params(), Frames = { f } } }),
                Is.EqualTo(Wire.Encode(new ProducerMessage { Data = new RegionData { MessageSeq = 1, Effective = new Params(), Frames = { new Frame { FrameSeq = 1, TMs = 1, Epoch = 1 } } } })));
        }

        [Test]
        public void SoftwareLengthIsMeasuredOnTheWireNotAfterDecoding()
        {
            // 40 bytes that are not valid UTF-8 are 40 bytes on the wire (accepted), although a lossy string would be 120.
            var h = Session.Hello();
            h.SoftwareBytes = Enumerable.Repeat((byte)0xff, 40).ToArray();
            Assert.That(ProducerSessionModel.ValidateHello(h), Is.Null);
            Assert.That(Wire.TryDecode<ProducerMessage>(Wire.Encode(new ProducerMessage { Hello = h }), out var m, out _), Is.True);
            Assert.That(ProducerSessionModel.ValidateHello(m.Hello), Is.Null);
            h.SoftwareBytes = Enumerable.Repeat((byte)'x', 65).ToArray();
            Assert.That(ProducerSessionModel.ValidateHello(h)?.Rule, Is.EqualTo("hello-software"));
        }

        [Test]
        public void SizeLimitsPerDirection()
        {
            Assert.That(Wire.CheckSize(Direction.ProducerToRelay, 262_144), Is.Null);
            Assert.That(Wire.CheckSize(Direction.ProducerToRelay, 262_145)?.CloseCode, Is.EqualTo(1009));
            Assert.That(Wire.CheckSize(Direction.RelayToProducer, 4_096), Is.Null);
            Assert.That(Wire.CheckSize(Direction.RelayToProducer, 4_097)?.CloseCode, Is.EqualTo(1009));
            Assert.That(Wire.CheckSize(Direction.SubscriberToRelay, 1_024), Is.Null);
            Assert.That(Wire.CheckSize(Direction.SubscriberToRelay, 1_025)?.CloseCode, Is.EqualTo(1009));
            Assert.That(Wire.CheckSize(Direction.RelayToSubscriber, 1_048_576), Is.Null);
            Assert.That(Wire.CheckSize(Direction.RelayToSubscriber, 1_048_577)?.CloseCode, Is.EqualTo(1009));
            Assert.That(Wire.TryDecode<SubscriberMessage>(new byte[1025], out _, out var v), Is.False);
            Assert.That(v.Rule, Is.EqualTo("message-size"), "the limit is checked before decoding");
        }

        [Test]
        public void AggregateCountsSaturateAndUseSouthWestRowMajorCells()
        {
            var ents = new List<(uint, float, float)>();
            for (int i = 0; i < 300; i++) { ents.Add((EntityKind.Avatar, 1f, 1f)); }
            ents.Add((EntityKind.Vehicle, 255.5f, 255.5f));
            ents.Add((EntityKind.Emitter, 70f, 10f));
            ents.Add((EntityKind.Physical, 10f, 70f));
            var b = AggregateCells.Compute(64, 15, ents);
            Assert.That(b.Length, Is.EqualTo(4 * 16));
            Assert.That(b[0], Is.EqualTo(255), "saturates");
            Assert.That(b[16 + 1 * 4 + 0], Is.EqualTo(1), "physical: row j = 1, column i = 0");
            Assert.That(b[32 + 15], Is.EqualTo(1), "vehicle in the north-east cell");
            Assert.That(b[48 + 0 * 4 + 1], Is.EqualTo(1), "emitter: column 1 of row 0");
            var masked = AggregateCells.Compute(64, 5, ents); // avatar and vehicle only
            Assert.That(masked.Skip(16).Take(16).All(x => x == 0), Is.True, "physical kind not in the mask counts 0");
            Assert.That(masked.Skip(48).All(x => x == 0), Is.True, "emitter kind not in the mask counts 0");
        }

        [Test]
        public void SubscribeTileCountUsesTheDocumentedFormula()
        {
            // zoom 3: tiles of 4 regions; 1000..1012 is 4 tiles per axis.
            var s = new Subscribe { Zoom = 3, TileXMin = 1000, TileXMax = 1012, TileYMin = 1000, TileYMax = 1012 };
            Assert.That(SubscribeRules.Validate(s, 16), Is.Null);
            Assert.That(SubscribeRules.Validate(s, 15)?.CloseCode, Is.EqualTo(1008));
            s.TileXMax = 1010;
            Assert.That(SubscribeRules.Validate(s, 64)?.Rule, Is.EqualTo("subscribe-aligned"));
        }

        [Test]
        public void MessageRateLimitsNeedAClockAndAreHeldByTheRelayModelsDeadlineRule()
        {
            // The control deadline: a message still naming control 1 more than 2 s plus one frame interval after control 2 was sent is a violation.
            var s = Session.Active();
            Assert.That(s.OnRelayMessage(new RelayMessage { Control = DefaultLadder.DefaultControl(2) }, 10_000), Is.Null);
            var d = new RegionData
            {
                MessageSeq = 1, ControlSeq = 1, Effective = DefaultLadder.Level(0),
            };
            d.Frames.Add(new Frame { FrameSeq = 1, TMs = 0, Kind = FrameKind.Snapshot, Epoch = 1 });
            Assert.That(s.OnData(d, 12_300)?.Rule, Is.EqualTo("control-deadline"), "after 2 s + 200 ms");
            Assert.That(s.OnData(d, 12_100), Is.Null, "still within the deadline");
        }

        [Test]
        public void ProducerMessageRatesAreBoundedPerSecondAndAveraged()
        {
            RegionData M(uint fpm, uint interval, bool frames) => new RegionData
            {
                Effective = new Params { FrameIntervalMs = interval, FramesPerMessage = fpm, Layout = 1, Kinds = 15 },
                Frames = { }, ControlSeq = 1,
            }.With(frames);

            // 5 fps one frame per message: 52 messages per 10 s allowed, five a second is fine for ever.
            var rl = new ProducerRateLimiter();
            for (int i = 0; i < 300; i++) { Assert.That(rl.OnDataMessage(i * 200L, M(1, 200, true)), Is.Null, "message " + i); }
            // The 53rd message with frames within 10 s is over the averaged bound.
            rl = new ProducerRateLimiter();
            Violation v = null;
            for (int i = 0; i < 60 && v == null; i++) { v = rl.OnDataMessage(i * 100L, M(1, 200, true)); }
            Assert.That(v?.Rule, Is.EqualTo("rate-averaged"));
            Assert.That(v.CloseCode, Is.EqualTo(4004));
            // 21 messages in one second.
            rl = new ProducerRateLimiter();
            v = null;
            for (int i = 0; i < 21 && v == null; i++) { v = rl.OnDataMessage(i * 40L, M(1, 100, false)); }
            Assert.That(v?.Rule, Is.EqualTo("rate-per-second"));
            // Messages with a hidden state or a snapshot count toward the per-second bound only.
            rl = new ProducerRateLimiter();
            for (int i = 0; i < 100; i++)
            {
                var hid = M(1, 200, true);
                hid.Frames[0].States.Add(new EntityState { Index = 1, Op = Op.Hidden });
                Assert.That(rl.OnDataMessage(i * 100L, hid), Is.Null, "hide " + i);
            }

            rl = new ProducerRateLimiter();
            for (int i = 0; i < 100; i++)
            {
                var snap = M(1, 200, true);
                snap.Frames[0].Kind = FrameKind.Snapshot;
                Assert.That(rl.OnDataMessage(i * 100L, snap), Is.Null, "snapshot " + i);
            }

            // Heartbeats do not count toward the averaged bound.
            rl = new ProducerRateLimiter();
            for (int i = 0; i < 100; i++) { Assert.That(rl.OnDataMessage(i * 100L, M(1, 200, false)), Is.Null); }
        }

        [Test]
        public void SubscriberRatesAreBounded()
        {
            var rl = new SubscriberRateLimiter();
            for (int i = 0; i < 4; i++) { Assert.That(rl.OnSubscribe(i * 100), Is.Null); }
            Assert.That(rl.OnSubscribe(450)?.CloseCode, Is.EqualTo(4004));
            Assert.That(rl.OnResync(0, 1, 1, true), Is.Null);
            Assert.That(rl.OnResync(500, 1, 2, true), Is.Null, "another region");
            Assert.That(rl.OnResync(999, 1, 1, true)?.CloseCode, Is.EqualTo(4004));
            Assert.That(rl.OnResync(1500, 1, 1, false), Is.Null, "outside the subscription: ignored");
            Assert.That(rl.OnResync(1000, 1, 1, true), Is.Null);
        }

        [Test]
        public void SubscriberAggregateCountsOutsideItsOwnKindsAreAViolation()
        {
            // Regression for relay gap C-12: protocol.md step 4 makes a nonzero count for a kind outside the subscriber's own kinds a
            // violation on the subscriber leg; the model used to check Params.kinds only.
            RegionUpdate Agg(byte[] counts) => new RegionUpdate
            {
                GridX = 1, GridY = 1, Stream = 1, Level = 5,
                Params = new Params { FrameIntervalMs = 2000, FramesPerMessage = 1, Layout = 2, Kinds = 15, AggregateCellM = 32 },
                Frames = { new Frame { FrameSeq = 1, TMs = 0, Kind = FrameKind.Aggregate, Epoch = 1, Aggregate = counts } },
            };

            var avatarCount = new byte[4 * 8 * 8];
            avatarCount[0] = 3; // one avatar block cell
            var vehicleCount = new byte[4 * 8 * 8];
            vehicleCount[2 * 64] = 3; // one vehicle block cell

            var m = new SubscriberModel();
            Assert.That(m.OnRelayMessage(new RelayToSubscriber { Welcome = new SubscriberWelcome { MaxTiles = 64, MaxRegions = 10 } }, out _), Is.Null);
            m.OnSubscribeSent(new Subscribe { Zoom = 1, TileXMin = 1, TileYMin = 1, TileXMax = 1, TileYMax = 1, Kinds = 4 });
            Assert.That(m.OnRelayMessage(new RelayToSubscriber { Regions = { Agg(avatarCount) } }, out var resync), Is.Null);
            Assert.That(resync, Is.EqualTo(new List<(uint, uint)> { (1, 1) }), "avatars counted for a vehicles-only subscriber");
            Assert.That(m.LastRegionViolations.Single().Violation.Rule, Is.EqualTo("aggregate-dropped-kind"));

            var ok = new SubscriberModel();
            ok.OnRelayMessage(new RelayToSubscriber { Welcome = new SubscriberWelcome { MaxTiles = 64, MaxRegions = 10 } }, out _);
            ok.OnSubscribeSent(new Subscribe { Zoom = 1, TileXMin = 1, TileYMin = 1, TileXMax = 1, TileYMax = 1, Kinds = 4 });
            Assert.That(ok.OnRelayMessage(new RelayToSubscriber { Regions = { Agg(vehicleCount) } }, out var none), Is.Null);
            Assert.That(none, Is.Empty);
        }
    }
}

namespace Anaximander.LiveMap.Tests
{
    internal static class RegionDataExtensions
    {
        public static RegionData With(this RegionData d, bool frames)
        {
            if (frames) { d.Frames.Add(new Frame { FrameSeq = 1, Epoch = 1 }); }
            return d;
        }
    }
}

namespace Anaximander.LiveMap.Tests
{
    /// <summary>Regressions from the second review in the shared rules: the token-bucket producer budget (M-1, L-6) and the bounded control history (M-2).</summary>
    [NUnit.Framework.TestFixture]
    public class ReviewRuleTests
    {
        private static RegionData Msg(ulong seq, ulong t, bool frames = true) => new RegionData
        {
            MessageSeq = seq, ControlSeq = 1, Effective = DefaultLadder.Level(0),
            Frames = frames ? new System.Collections.Generic.List<Frame> { new Frame { FrameSeq = seq, TMs = t, Epoch = 1 } } : new System.Collections.Generic.List<Frame>(),
        };

        [NUnit.Framework.Test]
        public void ABurstAfterAStallIsNotAViolation()
        {
            var b = new ProducerRateBudget();
            // Hello at 0; five seconds of level-0 messages (5 per second by t_ms) arrive together at 5 s.
            for (ulong i = 0; i < 25; i++) { NUnit.Framework.Assert.That(b.OnDataMessage(5000, 0, Msg(i + 1, i * 200)), NUnit.Framework.Is.Null, "message " + i); }
            // Then the steady state at 5 per second.
            for (ulong i = 25; i < 200; i++) { NUnit.Framework.Assert.That(b.OnDataMessage(5000 + (long)(i - 25) * 200, 0, Msg(i + 1, i * 200)), NUnit.Framework.Is.Null); }
        }

        [NUnit.Framework.Test]
        public void TheSteadyStateBoundsAreKept()
        {
            var b = new ProducerRateBudget();
            Violation v = null;
            int n = 0;
            for (; n < 2000 && v == null; n++) { v = b.OnDataMessage(n * 20, 0, Msg((ulong)n + 1, (ulong)n * 20, frames: false)); } // 50 heartbeats a second
            NUnit.Framework.Assert.That(v?.Rule, NUnit.Framework.Is.EqualTo("rate-per-second"));
            NUnit.Framework.Assert.That(n * 20, NUnit.Framework.Is.InRange(6000, 8000), "the burst (200 messages) lasts about 6.7 s at 50 per second");
            b = new ProducerRateBudget();
            v = null;
            for (n = 0; n < 2000 && v == null; n++) { v = b.OnDataMessage(n * 100, 0, Msg((ulong)n + 1, (ulong)n * 100)); } // frames at twice the control's rate
            NUnit.Framework.Assert.That(v?.Rule, NUnit.Framework.Is.EqualTo("rate-averaged"));
        }

        [NUnit.Framework.Test]
        public void ProducerTimeMayNotRunAheadOfTheRelay()
        {
            var b = new ProducerRateBudget();
            NUnit.Framework.Assert.That(b.OnDataMessage(1000, 0, Msg(1, 0)), NUnit.Framework.Is.Null);
            NUnit.Framework.Assert.That(b.OnDataMessage(1100, 0, Msg(2, 6000)), NUnit.Framework.Is.Null, "within 5 s of tolerance");
            NUnit.Framework.Assert.That(b.OnDataMessage(1200, 0, Msg(3, 7000))?.Rule, NUnit.Framework.Is.EqualTo("t-ms-ahead"));
        }

        [NUnit.Framework.Test]
        public void TheSessionKeepsOnlyControlsThatCanStillBeNamed()
        {
            var m = new ProducerSessionModel();
            NUnit.Framework.Assert.That(m.OnHello(new ProducerHello { GridX = 1, GridY = 1, RegionSizeM = 256, SessionNonce = 3 }), NUnit.Framework.Is.Null);
            NUnit.Framework.Assert.That(m.OnRelayMessage(new RelayMessage { Hello = new RelayHello { Control = DefaultLadder.DefaultControl(1) } }), NUnit.Framework.Is.Null);
            for (uint c = 2; c < 200; c++)
            {
                NUnit.Framework.Assert.That(m.OnRelayMessage(new RelayMessage { Control = DefaultLadder.DefaultControl(c) }), NUnit.Framework.Is.Null);
                var d = new RegionData { MessageSeq = c - 1, ControlSeq = c, Effective = DefaultLadder.Level(0) };
                NUnit.Framework.Assert.That(m.OnData(d), NUnit.Framework.Is.Null);
            }

            NUnit.Framework.Assert.That(m.RetainedControls, NUnit.Framework.Is.EqualTo(1), "older controls can never be named again");
        }
    }
}
