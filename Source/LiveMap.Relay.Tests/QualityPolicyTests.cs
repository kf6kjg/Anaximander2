using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>The pure quality policy: the ladder, the zoom ceiling, fast down and slow up, the hysteresis band, fairness and flapping.</summary>
    [TestFixture]
    public class QualityPolicyTests
    {
        private static readonly Guid A = new Guid("00000000-0000-0000-0000-00000000000a");
        private static readonly Guid B = new Guid("00000000-0000-0000-0000-00000000000b");
        private static readonly Guid C = new Guid("00000000-0000-0000-0000-00000000000c");

        private static QualitySettings Settings(double down = 0.10, double up = 0.10) => new QualitySettings
        {
            CpuFraction = 0, InboundBytesPerSecond = 1000, OutboundBytesPerSecond = 0, ClearFraction = 0.70,
            DownFraction = down, DownIntervalMs = 2000, UpFraction = up, UpClearMs = 30_000, UpIntervalMs = 30_000,
            UnwatchedStep = Ladder.StepOf(3), UnwatchedDelayMs = 10_000, NeedDwellMs = 0,
        };

        private static Gauges Load(double inbound) => new Gauges(0, inbound, 0);
        private static RegionDemand D(Guid g, int subs, int need = 0, double inbound = 0) => new RegionDemand(g, subs, need, inbound);

        [Test]
        public void LadderStepsAreTheSpecificationRowsWithKindsDroppedInOrder()
        {
            var kinds = Enumerable.Range(0, Ladder.MaxStep + 1).Select(s => Ladder.ParamsOf(s).Kinds).ToArray();
            Assert.That(kinds, Is.EqualTo(new uint[] { 15, 15, 15, 15, 7, 5, 1, 15, 15 }), "emitters, physical, vehicles; avatars last");
            Assert.That(Enumerable.Range(0, 9).Select(s => (int)ParamsRules.Level(Ladder.ParamsOf(s))), Is.EqualTo(new[] { 0, 1, 2, 3, 4, 4, 4, 5, 6 }));
            Assert.That(Enumerable.Range(0, 9).Select(Ladder.LevelOf), Is.EqualTo(new[] { 0, 1, 2, 3, 4, 4, 4, 5, 6 }));
            Assert.That(Ladder.ParamsOf(7).AggregateCellM, Is.EqualTo(32u));
            Assert.That(Ladder.ParamsOf(8).Paused, Is.True);
            for (int s = 0; s <= Ladder.MaxStep; s++)
            {
                Assert.That(ParamsRules.ValidateControl(Ladder.ControlFor(s, 7, DefaultLadder.DefaultControl())), Is.Null, "step " + s);
                Assert.That(Ladder.StepOf(Ladder.LevelOf(s)), Is.LessThanOrEqualTo(s));
            }

            Assert.That(new uint[] { 1, 2, 3, 4, 5, 8 }.Select(Ladder.FloorStep), Is.EqualTo(new[] { 0, 0, 3, 3, 7, 7 }), "zoom ceiling");
        }

        [Test]
        public void NeedIsTheRichestStepAnySubscriberCanUseAndAppliesAtOnce()
        {
            var p = new QualityPolicy(Settings());
            var steps = p.Evaluate(1000, Load(0), new[] { D(A, 3, need: Ladder.FloorStep(5)), D(B, 2, need: Ladder.FloorStep(3)) });
            Assert.That(steps[A], Is.EqualTo(7), "only far-zoomed subscribers: aggregates, never level 0");
            Assert.That(steps[B], Is.EqualTo(3));
            steps = p.Evaluate(2000, Load(0), new[] { D(A, 4, need: 0), D(B, 2, need: 3) });
            Assert.That(steps[A], Is.EqualTo(0), "a subscriber zooming in is served at once when the relay is clear");
        }

        [Test]
        public void UnwatchedRegionsFallBackAfterTheDelay()
        {
            var p = new QualityPolicy(Settings());
            Assert.That(p.Evaluate(0, Load(0), new[] { D(A, 0) })[A], Is.EqualTo(0), "a new region starts at full detail");
            Assert.That(p.Evaluate(5_000, Load(0), new[] { D(A, 0) })[A], Is.EqualTo(0));
            Assert.That(p.Evaluate(10_000, Load(0), new[] { D(A, 0) })[A], Is.EqualTo(3), "unwatched");
            Assert.That(p.Evaluate(11_000, Load(0), new[] { D(A, 1, need: 0) })[A], Is.EqualTo(0), "watched again");
            Assert.That(p.Evaluate(12_000, Load(0), new[] { D(A, 0) })[A], Is.EqualTo(0), "a reload keeps the last need for the delay");
        }

        [Test]
        public void OverloadStepsDownQuicklyFewestSubscribersFirst()
        {
            var p = new QualityPolicy(Settings(down: 0.33));
            var regions = new[] { D(A, 5), D(B, 1), D(C, 3) };
            p.Evaluate(0, Load(0), regions);
            var s = p.Evaluate(1000, Load(2000), regions);
            Assert.That((s[A], s[B], s[C]), Is.EqualTo((0, 1, 0)), "one region per round (33% of 3), the least watched");
            s = p.Evaluate(2000, Load(2000), regions);
            Assert.That((s[A], s[B], s[C]), Is.EqualTo((0, 1, 0)), "rounds are 2 s apart");
            s = p.Evaluate(3000, Load(2000), regions);
            Assert.That((s[A], s[B], s[C]), Is.EqualTo((0, 2, 0)), "still the least watched: one step at a time");
        }

        [Test]
        public void TiesGoToTheHeaviestRegion()
        {
            var p = new QualityPolicy(Settings(down: 0.01));
            var s = p.Evaluate(0, Load(5000), new[] { D(A, 1, inbound: 10), D(B, 1, inbound: 900), D(C, 1, inbound: 50) });
            Assert.That((s[A], s[B], s[C]), Is.EqualTo((0, 1, 0)));
        }

        [Test]
        public void TheHysteresisBandHoldsEverything()
        {
            var p = new QualityPolicy(Settings(down: 1));
            var regions = new[] { D(A, 1), D(B, 1) };
            p.Evaluate(0, Load(5000), regions);
            for (long t = 2000; t < 200_000; t += 1000)
            {
                var s = p.Evaluate(t, Load(800), regions); // between 70% and 100% of the budget
                Assert.That((s[A], s[B]), Is.EqualTo((1, 1)), "t " + t);
            }
        }

        [Test]
        public void RecoveryIsSlowOneStepPerIntervalMostWatchedFirst()
        {
            var p = new QualityPolicy(Settings(down: 1, up: 0.5));
            var regions = new[] { D(A, 5), D(B, 1) };
            long t = 0;
            for (int i = 0; i < 3; i++, t += 2000) { p.Evaluate(t, Load(5000), regions); }
            Assert.That(p.StepOf(A), Is.EqualTo(3));
            Assert.That(p.StepOf(B), Is.EqualTo(3));
            // Clear: nothing for 30 s.
            long clearAt = t;
            for (; t < clearAt + 30_000; t += 1000)
            {
                var s = p.Evaluate(t, Load(100), regions);
                Assert.That((s[A], s[B]), Is.EqualTo((3, 3)), "not before 30 s clear");
            }

            var after = p.Evaluate(t, Load(100), regions);
            Assert.That((after[A], after[B]), Is.EqualTo((2, 3)), "one step, the most watched first (50% of 2)");
            var changes = new List<(long, Guid, int)>();
            int lastA = 2, lastB = 3;
            for (t += 1000; t < clearAt + 400_000; t += 1000)
            {
                var s = p.Evaluate(t, Load(100), regions);
                if (s[A] != lastA) { changes.Add((t, A, s[A])); lastA = s[A]; }
                if (s[B] != lastB) { changes.Add((t, B, s[B])); lastB = s[B]; }
            }

            Assert.That((lastA, lastB), Is.EqualTo((0, 0)), "back to level 0 through every step");
            foreach (var g in new[] { A, B })
            {
                var times = changes.Where(c => c.Item2 == g).Select(c => c.Item1).ToList();
                for (int i = 1; i < times.Count; i++) { Assert.That(times[i] - times[i - 1], Is.GreaterThanOrEqualTo(30_000)); }
                Assert.That(changes.Where(c => c.Item2 == g).Select(c => c.Item3), Is.Ordered.Descending, "only up while clear");
            }
        }

        [Test]
        public void ReversibleThroughEveryStepToPauseAndBack()
        {
            var p = new QualityPolicy(Settings(down: 1, up: 1));
            var regions = new[] { D(A, 1) };
            var seen = new List<int>();
            long t = 0;
            for (int i = 0; i < 12; i++, t += 2000) { seen.Add(p.Evaluate(t, Load(5000), regions)[A]); }
            Assert.That(seen.Distinct(), Is.EqualTo(Enumerable.Range(1, 8)), "1, 2, ... 8: never two steps at once, and it stops at pause");
            seen.Clear();
            for (int i = 0; i < 400; i++, t += 1000) { seen.Add(p.Evaluate(t, Load(0), regions)[A]); }
            Assert.That(seen.Distinct(), Is.EqualTo(Enumerable.Range(0, 9).Reverse()), "8 back to 0, one step at a time");
        }

        [TestCase(2_000)]
        [TestCase(10_000)]
        [TestCase(61_000)]
        public void OscillatingLoadDoesNotFlap(long period)
        {
            var p = new QualityPolicy(Settings(down: 1, up: 1));
            var regions = new[] { D(A, 2), D(B, 1) };
            var last = new Dictionary<Guid, (int Step, long At, int Dir)> { [A] = (0, 0, 0), [B] = (0, 0, 0) };
            int changes = 0;
            for (long t = 0; t < 600_000; t += 1000)
            {
                bool high = (t / (period / 2)) % 2 == 0;
                var s = p.Evaluate(t, Load(high ? 1500 : 100), regions);
                foreach (var g in new[] { A, B })
                {
                    if (s[g] == last[g].Step) { continue; }
                    Assert.That(Math.Abs(s[g] - last[g].Step), Is.EqualTo(1), "one step at a time");
                    int dir = Math.Sign(s[g] - last[g].Step);
                    if (dir < 0)
                    {
                        Assert.That(t - last[g].At, Is.GreaterThanOrEqualTo(30_000), "no step up within 30 s of the last change");
                    }

                    last[g] = (s[g], t, dir);
                    changes++;
                }
            }

            // Ten minutes of oscillation: at most one up per region per 30 s, matched by at most as many downs (plus the first fall).
            Assert.That(changes, Is.LessThanOrEqualTo(2 * (2 * 600 / 30) + 2 * Ladder.MaxStep));
        }

        [Test]
        public void RandomisedInvariants()
        {
            var rng = new Random(7);
            var p = new QualityPolicy(Settings(down: 0.3, up: 0.3));
            var ids = Enumerable.Range(1, 12).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
            var prev = new Dictionary<Guid, int>();
            var lastChange = new Dictionary<Guid, long>();
            long clearSince = -1;
            for (long t = 0; t < 2_000_000; t += 1000)
            {
                double load = rng.Next(4) switch { 0 => 1200, 1 => 900, _ => 100 };
                var regions = ids.Where(_ => rng.Next(20) != 0).Select(g => D(g, rng.Next(4), rng.Next(9), rng.Next(1000))).ToList();
                var s = p.Evaluate(t, Load(load), regions);
                clearSince = load < 700 ? (clearSince < 0 ? t : clearSince) : -1;
                foreach (var d in regions)
                {
                    int step = s[d.Region];
                    Assert.That(step, Is.InRange(0, Ladder.MaxStep));
                    if (d.Subscribers > 0) { Assert.That(step, Is.GreaterThanOrEqualTo(d.NeedStep), "never richer than needed"); }
                    Assert.That(p.LoadStepOf(d.Region), Is.InRange(0, Ladder.MaxStep));
                }
            }
        }

        [Test]
        public void ANeedMustHoldForTheDwellBeforeItApplies()
        {
            var p = new QualityPolicy(new QualitySettings { CpuFraction = 0, InboundBytesPerSecond = 0, OutboundBytesPerSecond = 0, NeedDwellMs = 3000 });
            Assert.That(p.Evaluate(0, Load(0), new[] { D(A, 1, need: 0) })[A], Is.EqualTo(0), "the first need applies at once");
            for (long t = 250; t <= 19_500; t += 250) // ends on need 0
            {
                int flip = (t / 250) % 2 == 0 ? 0 : 7;
                Assert.That(p.Evaluate(t, Load(0), new[] { D(A, 1, need: flip) })[A], Is.EqualTo(0), "a flipping need never holds: no change");
            }

            long t2 = 20_000;
            for (; t2 < 23_000; t2 += 250) { Assert.That(p.Evaluate(t2, Load(0), new[] { D(A, 1, need: 7) })[A], Is.EqualTo(0)); }
            Assert.That(p.Evaluate(t2, Load(0), new[] { D(A, 1, need: 7) })[A], Is.EqualTo(7), "held for 3 s: applied");
        }

        [Test]
        public void OutboundAndCpuWithoutInboundEvidenceNeverStepProducers()
        {
            // 550 anonymous subscribers each just under their own pressure threshold exceed a 100 MiB/s outbound budget (review 02, M-5).
            var s = new QualitySettings { CpuFraction = 0.8, InboundBytesPerSecond = 50 * 1024 * 1024, OutboundBytesPerSecond = 100 * 1024 * 1024, NeedDwellMs = 0 };
            var p = new QualityPolicy(s);
            var shares = new AddressShares(s);
            var regions = Enumerable.Range(0, 50).Select(i => D(new Guid(i, 0, 0, new byte[8]), 11, 0, 20_000)).ToList();
            var perAddress = Enumerable.Range(0, 550).ToDictionary(i => "10.0." + (i / 250) + "." + (i % 250), _ => 190.0 * 1024);
            var g = new Gauges(0.95, 1_000_000, 550 * 190.0 * 1024);
            for (long t = 0; t < 600_000; t += 1000)
            {
                var steps = p.Evaluate(t, g, regions);
                Assert.That(steps.Values.All(v => v == 0), Is.True, "t " + t + ": the grid is never paused for subscriber load");
                var (over, clear) = p.ClassifySubscribers(g);
                Assert.That(over, Is.True);
                shares.Evaluate(t, over, clear, perAddress);
            }

            Assert.That(perAddress.Keys.All(a => shares.StepOf(a) > 0), Is.True, "the subscribers are made coarser instead");
            // Subscriber load gone: addresses recover one step per 30 s after 30 s clear.
            var quiet = perAddress.ToDictionary(kv => kv.Key, _ => 1000.0);
            int before = shares.StepOf("10.0.0.0");
            for (long t = 600_000; t < 600_000 + 31_000; t += 1000) { shares.Evaluate(t, false, true, quiet); }
            Assert.That(shares.StepOf("10.0.0.0"), Is.EqualTo(before - 1));
        }

        [Test]
        public void OnlyTheHeaviestAddressesAreSqueezed()
        {
            var s = new QualitySettings { OutboundBytesPerSecond = 1000, DownIntervalMs = 2000 };
            var shares = new AddressShares(s);
            var rates = new Dictionary<string, double> { ["heavy"] = 900, ["light"] = 50, ["mid"] = 400 };
            var steps = shares.Evaluate(0, true, false, rates);
            Assert.That((steps["heavy"], steps["mid"], steps["light"]), Is.EqualTo((1, 1, 0)), "above a fair third of the budget");
            Assert.That(shares.Evaluate(1000, true, false, rates)["heavy"], Is.EqualTo(1), "rounds are 2 s apart");
            Assert.That(shares.Evaluate(2000, true, false, rates)["heavy"], Is.EqualTo(2));
        }

        [Test]
        public void SubscriberPressureRaisesLevelsBeforeTheBudgetAndRecoversSlowly()
        {
            var sp = new SubscriberPressure { BudgetBytesPerSecond = 1000, DownFraction = 0.75, UpFraction = 0.40, SlowSendMs = 2000, DownIntervalMs = 2000, UpClearMs = 30_000, UpIntervalMs = 30_000 };
            Assert.That(sp.Evaluate(0, 800, 0), Is.True, "above 75% of the budget, before it is exceeded");
            Assert.That(sp.Step, Is.EqualTo(1));
            Assert.That(sp.Evaluate(1000, 800, 0), Is.False, "at most one step per 2 s");
            Assert.That(sp.Evaluate(2000, 100, 2500), Is.True, "a stalled send counts too");
            Assert.That(sp.Step, Is.EqualTo(2));
            Assert.That(sp.Evaluate(3000, 500, 0), Is.False, "the band between 40% and 75% holds");
            long t = 4000;
            for (; t < 34_000; t += 1000) { Assert.That(sp.Evaluate(t, 100, 0), Is.False, "t " + t); }
            Assert.That(sp.Evaluate(t, 100, 0), Is.True);
            Assert.That(sp.Step, Is.EqualTo(1));
            Assert.That(sp.Evaluate(t + 1000, 100, 0), Is.False, "one step per 30 s");
            for (int i = 0; i < 20; i++) { sp.Evaluate(100_000 + i * 2000, 5000, 0); }
            Assert.That(sp.Step, Is.EqualTo(Ladder.MaxStep), "up to pause, no further");
        }

        [Test]
        public void SettingsAreValidated()
        {
            var s = new RelaySettings();
            s.Producers.APIKeys = "k";
            s.Quality.SubscriberUpPercent = 80;
            Assert.That(() => RelayOptions.FromSettings(s), Throws.TypeOf<RelayConfigurationException>().With.Message.Contains("SubscriberUpPercent"));
            s.Quality.SubscriberUpPercent = 40;
            s.Quality.UnwatchedLevel = 7;
            Assert.That(() => RelayOptions.FromSettings(s), Throws.TypeOf<RelayConfigurationException>().With.Message.Contains("UnwatchedLevel"));
            s.Quality.UnwatchedLevel = 6;
            var o = RelayOptions.FromSettings(s);
            Assert.That(o.Quality.UnwatchedStep, Is.EqualTo(8));
            Assert.That(o.Quality.CpuFraction, Is.EqualTo(0.6), "stage E default");
            Assert.That(o.Quality.UpClearMs, Is.EqualTo(30_000));
        }

        [Test]
        public void StageEDefaultsArePinnedAndTheSampleFileAgrees()
        {
            // Set from the stage E load measurements (docs/live-map-load.md) for a relay on 4 cores (outbound is the earlier 100 MiB/s, kept); a change needs new evidence and an ADR 0046 amendment.
            var d = new QualityTomlSettings();
            Assert.That((d.CpuPercent, d.InboundBytesPerSecond, d.OutboundBytesPerSecond), Is.EqualTo((60, 24 * 1024 * 1024, 100 * 1024 * 1024)));
            Assert.That((d.ClearPercent, d.DownPercent, d.DownIntervalMilliseconds, d.UpPercent, d.UpClearSeconds, d.UpIntervalSeconds, d.UnwatchedLevel, d.UnwatchedDelaySeconds),
                Is.EqualTo((70, 10, 2000, 10, 30, 30, 3, 10)), "unchanged by stage E");
            var q = new QualitySettings();
            Assert.That((q.CpuFraction, q.InboundBytesPerSecond, q.OutboundBytesPerSecond), Is.EqualTo((0.6, 24.0 * 1024 * 1024, 100.0 * 1024 * 1024)));

            string sample = System.IO.Path.Combine(System.AppContext.BaseDirectory, "LiveMapRelay.sample.toml");
            Assert.That(System.IO.File.Exists(sample), Is.True, sample);
            var settings = RelayConfigLoader.ReadFile(sample);
            Assert.That((settings.Quality.CpuPercent, settings.Quality.InboundBytesPerSecond, settings.Quality.OutboundBytesPerSecond),
                Is.EqualTo((d.CpuPercent, d.InboundBytesPerSecond, d.OutboundBytesPerSecond)), "the sample file shows the defaults");
        }
    }
}
