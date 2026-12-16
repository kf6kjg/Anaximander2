using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Anaximander.LiveMap.Load;
using Anaximander.LiveMap.StandIn;
using NUnit.Framework;

namespace Anaximander.LiveMap.Relay.Tests
{
    /// <summary>The load harness (Source/LiveMap.Load, docs/live-map-load.md) and the stand-in hooks it relies on.</summary>
    [TestFixture]
    [NonParallelizable] // runs the published relay executable and compares measured rates
    public class LoadHarnessTests
    {
        [Test]
        public void HistogramPercentilesAreBucketEdges()
        {
            var h = new Histogram();
            for (int i = 1; i <= 100; i++) { h.Add(i); }
            h.Add(5_000);
            var s = h.Snapshot();
            Assert.That(Histogram.Count(s), Is.EqualTo(101));
            Assert.That(Histogram.Percentile(s, 50), Is.EqualTo(51).Within(1));
            Assert.That(Histogram.Percentile(s, 99), Is.EqualTo(100));
            Assert.That(Histogram.Percentile(s, 100), Is.EqualTo(5_000));
            Assert.That(Histogram.Max(s), Is.EqualTo(5_000));
            Assert.That(Histogram.Percentile(new Histogram().Snapshot(), 50), Is.EqualTo(-1));
            var later = h.Snapshot();
            h.Add(7);
            Assert.That(Histogram.Count(Histogram.Diff(h.Snapshot(), later)), Is.EqualTo(1));
        }

        [Test]
        public void StatsMedianPercentileAndSlope()
        {
            Assert.That(Stats.Median(new[] { 3.0, 1, 2 }), Is.EqualTo(2));
            Assert.That(Stats.Median(new[] { 4.0, 1, 2, 3 }), Is.EqualTo(2.5));
            Assert.That(Stats.Percentile(new[] { 1.0, 2, 3, 4, 5 }, 90), Is.EqualTo(4.6).Within(1e-9));
            Assert.That(Stats.Slope(new[] { 0.0, 1, 2, 3 }, new[] { 5.0, 7, 9, 11 }), Is.EqualTo(2).Within(1e-9));
        }

        [Test]
        public void SweepsExpandAsCartesianAndZipWithNamedPoints()
        {
            var file = JsonSerializer.Deserialize<ScenarioFile>(@"{ ""scenarios"": [
              { ""name"": ""a"", ""producers"": { ""regions"": 1 }, ""subscribers"": [ { ""count"": 5 } ],
                ""relay"": { ""config"": { ""Quality.UnwatchedLevel"": 0 } },
                ""sweep"": { ""producers/regions"": [10, 20], ""subscribers/0/count"": [1, 2, 3], ""relay/config/Quality.UnwatchedLevel"": [4] } },
              { ""name"": ""b"", ""sweepMode"": ""zip"", ""subscribers"": [ { ""count"": 5 } ], ""sweep"": { ""producers/regions"": [10, 20, 30], ""subscribers/0/count"": [1, 2, 3] } },
              { ""name"": ""c"" } ] }", ScenarioIo.Json);
            var a = ScenarioIo.Expand(file.Scenarios[0]);
            Assert.That(a, Has.Count.EqualTo(6));
            Assert.That(a.Select(p => (p.Scenario.Producers.Regions, p.Scenario.Subscribers[0].Count)), Is.EquivalentTo(new[] { (10, 1), (10, 2), (10, 3), (20, 1), (20, 2), (20, 3) }));
            Assert.That(a.All(p => p.Scenario.Relay.Config["Quality.UnwatchedLevel"].GetInt32() == 4), Is.True);
            Assert.That(a[0].Point, Is.EqualTo("regions=10,0.count=1,Quality.UnwatchedLevel=4"));
            var b = ScenarioIo.Expand(file.Scenarios[1]);
            Assert.That(b.Select(p => (p.Scenario.Producers.Regions, p.Scenario.Subscribers[0].Count)), Is.EqualTo(new[] { (10, 1), (20, 2), (30, 3) }));
            Assert.That(ScenarioIo.Expand(file.Scenarios[2]).Single().Point, Is.Empty);
        }

        [Test]
        public void TheDefaultScenarioFileLoadsAndEveryPointIsValid()
        {
            string path = Path.Combine(AppContext.BaseDirectory, "scenarios", "default.json");
            Assert.That(File.Exists(path), Is.True, path);
            var all = ScenarioIo.Load(path);
            Assert.That(all.Select(s => s.Name).Distinct().Count(), Is.EqualTo(all.Count), "names are unique");
            foreach (var s in all)
            {
                foreach (var (point, label) in ScenarioIo.Expand(s))
                {
                    string toml = ScenarioRunner.Toml(point, "k");
                    // Every generated configuration must be one the relay itself accepts.
                    string dir = Path.Combine(Path.GetTempPath(), "load-toml-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(dir);
                    try
                    {
                        File.WriteAllText(Path.Combine(dir, "c.toml"), toml);
                        Assert.DoesNotThrow(() => RelayOptions.FromSettings(RelayConfigLoader.ReadFile(Path.Combine(dir, "c.toml"))), s.Name + " " + label);
                    }
                    finally { Directory.Delete(dir, true); }

                    Assert.That(point.Producers.Entities, Is.InRange(1, 4096), s.Name);
                    foreach (var g in point.Subscribers) { Assert.That(g.Zoom, Is.InRange(1, 8), s.Name); Assert.That(g.TilesX * g.TilesY, Is.LessThanOrEqualTo(64), s.Name); }
                }
            }
        }

        [Test]
        public void TheClockProbeCarriesTheProducersClockAtBothLayouts()
        {
            foreach (uint step in new uint[] { 0, 2 })
            {
                long clock = 0;
                var world = new SyntheticWorld(5);
                world.Populate(5, 5, 2, 1);
                world.AddClockProbe(() => clock);
                var core = new ProducerCore(new ProducerCoreOptions());
                var control = DefaultLadder.DefaultControl(1);
                control.Params = DefaultLadder.Level((int)step);
                core.OnRelayHello(new RelayHello { Control = control }, 0);
                int seen = 0;
                for (long t = 0; t < 3000; t += 20)
                {
                    clock = 70_000 + t; // beyond 16 bits: only the low bits count
                    world.Step(20);
                    core.Tick(t, () => world.TakeSample());
                    var data = core.TakeMessage(t);
                    if (data == null) { continue; }
                    foreach (var f in data.Frames)
                    {
                        uint layout = data.Effective.Layout;
                        foreach (var r in MotionBlob.Read(f.Motion, layout).Where(r => ClockProbe.IsProbe(layout, r.Z)))
                        {
                            long age = ClockProbe.AgeMs(layout, r.X, clock);
                            // Layout 1 keeps every millisecond: a frame is taken at most one 20 ms tick after it was sampled. Layout 2 keeps 256 ms steps
                            // (the middle of the step is reported) and level 2 batches five frames, so the oldest is 800 ms old.
                            Assert.That(age, Is.InRange(layout == Layout.Full ? 0 : -128, layout == Layout.Full ? 40 : 800 + 256), "layout " + layout);
                            seen++;
                        }
                    }
                }

                Assert.That(seen, Is.GreaterThan(5), "the probe is in the frames at layout " + control.Params.Layout);
            }

            Assert.That(ClockProbe.IsProbe(Layout.Full, 960), Is.False, "no other synthetic entity is at the probe's altitude");
            Assert.That(ClockProbe.AgeMs(Layout.Full, 65_530, 10), Is.EqualTo(16), "the clock wraps at 65,536 ms");
        }

        [Test]
        public void OfflineBytesPerEntityFrameAtLevelZeroAreWithinTheRecordSize()
        {
            var c = OfflineBench.RunCell(100, 0, 1, 20, 1.0);
            Assert.That(c.BytesPerEntityFrame, Is.InRange(9.0, 13.0), "an 11-byte motion record plus framing, snapshots every 25 frames");
            Assert.That(c.Fps, Is.EqualTo(5));
            Assert.That(OfflineBench.RunCell(100, 3, 1, 20, 1.0).BytesPerSecond, Is.LessThan(c.BytesPerSecond), "level 3 is poorer than level 0");
            Assert.That(OfflineBench.RunCell(100, 8, 1, 20, 1.0).BytesPerSecond, Is.LessThan(100), "paused: heartbeats only");
        }

        [Test]
        [Category("RelayProcess")]
        public async Task ASmallScenarioRunsAgainstThePublishedRelayExecutable()
        {
            if (!OperatingSystem.IsLinux()) { Assert.Ignore("reads /proc"); }
            var s = new Scenario
            {
                Name = "smoke", Reps = 1, WarmupSec = 2, DurationSec = 5,
                Producers = new ProducerConfig { Regions = 4, Entities = 30, StartupSpreadMs = 500, Flicker = 2, ChurnPerSec = 1 },
                Subscribers = { new SubscriberGroup { Name = "v", Count = 4, Zoom = 1, TilesX = 2, TilesY = 2, StartAtSec = 1, SpreadMs = 500, Checked = 4 } },
                Events = { new ScenarioEvent { AtSec = 3, Action = "reconnectSubscribers", Fraction = 0.5, SpreadMs = 200 } },
            };
            s.Relay.Config["Quality.UnwatchedLevel"] = JsonSerializer.SerializeToElement(0);
            string outDir = Path.Combine(Path.GetTempPath(), "load-smoke-" + Guid.NewGuid().ToString("N"));
            try
            {
                var runner = new ScenarioRunner(new RunOptions { RelayDll = ProcessTests.RelayDll(), OutDir = outDir, WorkRoot = Path.Combine(outDir, "work"), TaintOtherCores = 1000 });
                var r = (await runner.RunScenarioAsync(s, TestContext.Out.WriteLine)).Single();
                Assert.That(r.Tainted, Is.False, r.TaintReason + string.Join("\n", r.Notes));
                Assert.That(r.RelayExitCode, Is.EqualTo(130));
                Assert.That(r.Metrics["prod_active_mean"], Is.GreaterThan(3));
                Assert.That(r.Metrics["prod_in_bps_per_region"], Is.GreaterThan(500));
                Assert.That(r.Metrics["sub_msgs_ps"], Is.GreaterThan(1));
                Assert.That(r.Metrics["violations"], Is.EqualTo(0), string.Join("\n", r.Notes));
                Assert.That(r.Metrics["lat_n"], Is.GreaterThan(5), "the age probe reaches the clients");
                Assert.That(r.Metrics["relay_cpu_cores_mean"], Is.GreaterThan(0));
                Assert.That(r.Metrics["relay_rss_mb_max"], Is.GreaterThan(20));
                Assert.That(File.Exists(r.Series), Is.True);
                Assert.That(r.Metrics.ContainsKey("ev_reconnect_at3_n"), Is.True);
                Assert.That(Report.Markdown("smoke", "", new[] { r }), Does.Contain("| - | 1 |"));
            }
            finally { try { Directory.Delete(outDir, true); } catch (Exception) { } }
        }
    }
}
