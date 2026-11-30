using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Configuration;
using DataReader;
using NUnit.Framework;
using RestApi;

namespace UnitTests.EnvironmentAuto {
    /// <summary>Container-free resolution of [Environment] Enabled = auto with a fake probe (ADR 0048).</summary>
    [TestFixture]
    public class EnvironmentSwitchTests {
        private static EnvironmentSchemaResult Found(int endpoints = 1) => new(true, endpoints, Array.Empty<string>());
        private static EnvironmentSchemaResult Absent(int endpoints = 1) => new(false, endpoints, Array.Empty<string>());
        private static EnvironmentSchemaResult Failed(params string[] causes) => new(false, causes.Length, causes);

        private sealed class Probe {
            public int Calls;
            public Func<EnvironmentSchemaResult> Answer = () => Absent();
            public Task<EnvironmentSchemaResult> Ask(CancellationToken ct) { Interlocked.Increment(ref Calls); ct.ThrowIfCancellationRequested(); return Task.FromResult(Answer()); }
        }
        private sealed class Log { public readonly List<string> Info = new(), Warn = new(); }

        private static EnvironmentSwitch Make(AutoBool setting, Probe probe, Log log) => new(setting, probe.Ask, log.Info.Add, log.Warn.Add);

        [TestCase(true)] [TestCase(false)]
        public async Task ExplicitValuesWinWithoutProbing(bool value) {
            var probe = new Probe { Answer = () => value ? Absent() : Found() }; var log = new Log();
            var environment = Make(value, probe, log);
            Assert.That(environment.Enabled, Is.EqualTo(value), "known before any resolution");
            await environment.ResolveAsync(); await environment.ResolveAsync();
            Assert.That(environment.Enabled, Is.EqualTo(value));
            Assert.That(probe.Calls, Is.Zero);
            Assert.That(environment.Reason, Is.EqualTo("explicit"));
            Assert.That(log.Info, Is.EqualTo(new[] { $"[Environment] Enabled resolved to {(value ? "true" : "false")} (explicit)." }));
            Assert.That(log.Warn, Is.Empty);
        }

        [Test]
        public async Task AutoIsOffUntilResolved() {
            var probe = new Probe(); var environment = Make(AutoBool.Auto, probe, new Log());
            Assert.That(environment.Enabled, Is.False);
            Assert.That(probe.Calls, Is.Zero);
            Assert.That(EnvironmentSwitch.FromSetting(AutoBool.Auto).Enabled, Is.False);
            Assert.That(EnvironmentSwitch.FromSetting(true).Enabled, Is.True);
            Assert.That(EnvironmentSwitch.FromSetting(false).Enabled, Is.False);
            await Task.CompletedTask;
        }

        [Test]
        public async Task AutoWithTheTableIsTrue() {
            var probe = new Probe { Answer = () => Found(2) }; var log = new Log();
            var environment = Make(AutoBool.Auto, probe, log);
            await environment.ResolveAsync();
            Assert.That(environment.Enabled);
            Assert.That(environment.Reason, Is.EqualTo("auto: region database has region_environment"));
            Assert.That(log.Info, Is.EqualTo(new[] { "[Environment] Enabled resolved to true (auto: region database has region_environment)." }));
            Assert.That(log.Warn, Is.Empty);
        }

        [Test]
        public async Task AutoWithoutTheTableIsFalseAndIsAskedAgainEveryTime() {
            var probe = new Probe { Answer = () => Absent(3) }; var log = new Log();
            var environment = Make(AutoBool.Auto, probe, log);
            await environment.ResolveAsync(); await environment.ResolveAsync();
            Assert.That(environment.Enabled, Is.False);
            Assert.That(probe.Calls, Is.EqualTo(2), "a grid upgraded while the server runs is noticed at the next refresh");
            Assert.That(log.Info, Is.EqualTo(new[] { "[Environment] Enabled resolved to false (auto: no EEP schema found)." }), "an unchanged finding is logged once");
            Assert.That(log.Warn, Is.Empty);
            probe.Answer = () => Found(3);
            await environment.ResolveAsync();
            Assert.That(environment.Enabled);
            Assert.That(log.Info, Has.Count.EqualTo(2));
            Assert.That(log.Info[1], Does.Contain("true").And.Contain("has region_environment"));
        }

        [Test]
        public async Task AutoWithAnErrorIsFalseWithOneWarningNamingTheCauseAndRecoversAtTheNextRefresh() {
            var probe = new Probe { Answer = () => Failed("MySQL operation failed (code 1045). Existing state is retained.") }; var log = new Log();
            var environment = Make(AutoBool.Auto, probe, log);
            await environment.ResolveAsync(); await environment.ResolveAsync();
            Assert.That(environment.Enabled, Is.False);
            Assert.That(log.Warn, Has.Count.EqualTo(1), "the same cause is not repeated on every refresh");
            Assert.That(log.Warn[0], Does.Contain("code 1045").And.Contain("next membership refresh"));
            Assert.That(log.Info.Single(), Does.Contain("false").And.Contain("could not probe"));
            probe.Answer = () => Failed("MySQL operation failed (code 2002). Existing state is retained.");
            await environment.ResolveAsync();
            Assert.That(log.Warn, Has.Count.EqualTo(2), "a different cause is reported");
            probe.Answer = () => Found();
            await environment.ResolveAsync();
            Assert.That(environment.Enabled);
        }

        [Test]
        public async Task AProbeThatThrowsIsAFailureNotACrash() {
            var log = new Log();
            foreach (Exception error in new Exception[] { new DatabaseException("MySQL operation failed (code 1042). Existing state is retained."), new InvalidOperationException("Server=secret;Password=hunter2") }) {
                var environment = new EnvironmentSwitch(AutoBool.Auto, _ => throw error, log.Info.Add, log.Warn.Add);
                await environment.ResolveAsync();
                Assert.That(environment.Enabled, Is.False);
            }
            Assert.That(log.Warn, Has.Count.EqualTo(2));
            Assert.That(string.Join("\n", log.Warn.Concat(log.Info)), Does.Not.Contain("hunter2").And.Not.Contain("Server="));
            Assert.That(log.Warn[1], Does.Contain("InvalidOperationException"));
        }

        [Test]
        public async Task NoRegionDatabaseIsNotAnErrorButIsNotEnabled() {
            var probe = new Probe { Answer = () => new EnvironmentSchemaResult(false, 0, Array.Empty<string>()) }; var log = new Log();
            var environment = Make(AutoBool.Auto, probe, log);
            await environment.ResolveAsync();
            Assert.That(environment.Enabled, Is.False);
            Assert.That(log.Warn, Is.Empty);
            Assert.That(log.Info.Single(), Does.Contain("no region database to probe"));
        }

        [Test]
        public async Task CancellationPropagatesAndLeavesTheValueAlone() {
            var probe = new Probe { Answer = () => Found() };
            var environment = Make(AutoBool.Auto, probe, new Log());
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await environment.ResolveAsync(cancelled.Token));
            Assert.That(environment.Enabled, Is.False);
            await environment.ResolveAsync();
            Assert.That(environment.Enabled);
        }

        // ---- the probe over distinct endpoints, with a fake per-database answer ----

        private static string Route(string server, int port = 3306, string database = "region", string password = "pw") =>
            $"Server={server};Port={port};Database={database};User ID=reader;Password={password}";

        private sealed class Tables {
            public readonly Dictionary<string, object> Answers = new(); // host -> bool, or Exception
            public readonly List<string> Asked = new();
            public Task<bool> Exists(string route, CancellationToken ct) {
                string host = route.Split(';')[0].Split('=')[1];
                lock (Asked) Asked.Add(host);
                ct.ThrowIfCancellationRequested();
                return Answers[host] switch { bool b => Task.FromResult(b), Exception e => throw e, _ => throw new InvalidOperationException() };
            }
        }

        [Test]
        public async Task OneDatabaseWithTheTableEnablesAMixedGridAndTheProbeStopsThere() {
            var tables = new Tables(); tables.Answers["a"] = false; tables.Answers["b"] = true; tables.Answers["c"] = false;
            var schema = new EnvironmentSchema(5, tables.Exists);
            var result = await schema.ProbeAsync(new[] { Route("c"), Route("a"), Route("b") });
            Assert.That(result.Present); Assert.That(result.Endpoints, Is.EqualTo(3)); Assert.That(result.Failures, Is.Empty);
            Assert.That(tables.Asked, Is.EqualTo(new[] { "a", "b" }), "a fixed order, and no question after the first yes");
        }

        [Test]
        public async Task EveryDatabaseWithoutTheTableIsAbsentNotAnError() {
            var tables = new Tables(); tables.Answers["a"] = false; tables.Answers["b"] = false;
            var result = await new EnvironmentSchema(5, tables.Exists).ProbeAsync(new[] { Route("a"), Route("b") });
            Assert.That(result.Present, Is.False); Assert.That(result.Endpoints, Is.EqualTo(2)); Assert.That(result.Failures, Is.Empty);
        }

        [Test]
        public async Task DistinctEndpointsAreAskedOnceWhateverTheCredentials() {
            var tables = new Tables(); tables.Answers["a"] = false; tables.Answers["b"] = false;
            var schema = new EnvironmentSchema(5, tables.Exists);
            var result = await schema.ProbeAsync(new[] { Route("a", password: "one"), Route("a", password: "two"), Route("b"), Route("b", password: "again") });
            Assert.That(result.Endpoints, Is.EqualTo(2));
            Assert.That(tables.Asked, Is.EqualTo(new[] { "a", "b" }));
            var sameHostOtherPortAndSchema = await new EnvironmentSchema(5, (route, ct) => Task.FromResult(false)).ProbeAsync(new[] { Route("a"), Route("a", 3307), Route("a", database: "other"), Route("a") });
            Assert.That(sameHostOtherPortAndSchema.Endpoints, Is.EqualTo(3), "server, port and schema together name an endpoint");
        }

        [Test]
        public async Task AnErrorAloneIsAFailureAndAFoundTableBeatsAnError() {
            var tables = new Tables();
            tables.Answers["a"] = new DatabaseException("MySQL operation failed (code 1045). Existing state is retained.");
            tables.Answers["b"] = new InvalidOperationException("Password=hunter2");
            var schema = new EnvironmentSchema(5, tables.Exists);
            var failed = await schema.ProbeAsync(new[] { Route("a"), Route("b") });
            Assert.That(failed.Present, Is.False);
            Assert.That(failed.Failures, Is.EquivalentTo(new[] { "MySQL operation failed (code 1045). Existing state is retained.", "unexpected InvalidOperationException" }));
            Assert.That(string.Join(" ", failed.Failures), Does.Not.Contain("hunter2"));
            tables.Answers["c"] = true;
            var mixed = await schema.ProbeAsync(new[] { Route("a"), Route("b"), Route("c") });
            Assert.That(mixed.Present);
        }

        [Test]
        public async Task AFoundTableIsRememberedAndAnAbsentOrFailedOneIsAskedAgain() {
            var tables = new Tables(); tables.Answers["a"] = false; tables.Answers["b"] = true;
            var schema = new EnvironmentSchema(5, tables.Exists);
            Assert.That((await schema.ProbeAsync(new[] { Route("a") })).Present, Is.False);
            Assert.That((await schema.ProbeAsync(new[] { Route("a") })).Present, Is.False);
            Assert.That(tables.Asked, Is.EqualTo(new[] { "a", "a" }));
            tables.Asked.Clear();
            Assert.That((await schema.ProbeAsync(new[] { Route("a"), Route("b") })).Present);
            tables.Asked.Clear();
            Assert.That((await schema.ProbeAsync(new[] { Route("b", password: "rotated") })).Present);
            Assert.That(tables.Asked, Is.Empty, "cached");
            Assert.That((await schema.ProbeAsync(new[] { Route("a"), Route("b") })).Present, Is.True);
            Assert.That(tables.Asked, Is.Empty);
            Assert.That((await schema.ProbeAsync(new[] { Route("a") })).Present, Is.False, "the cache is per endpoint: a member set without b does not borrow b's answer");
        }

        [Test]
        public async Task CallerCancellationPropagatesButAnEndpointDeadlineIsAFailure() {
            var tables = new Tables(); tables.Answers["a"] = false;
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await new EnvironmentSchema(5, tables.Exists).ProbeAsync(new[] { Route("a") }, cancelled.Token));
            var slow = new EnvironmentSchema(1, async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return true; });
            var result = await slow.ProbeAsync(new[] { Route("a") });
            Assert.That(result.Present, Is.False);
            Assert.That(result.Failures.Single(), Does.Contain("did not answer within 1 s"));
        }

        [Test]
        public async Task EmptyMembershipHasNothingToAsk() {
            var result = await new EnvironmentSchema(5, (_, _) => throw new InvalidOperationException()).ProbeAsync(Array.Empty<string>());
            Assert.That(result.Present, Is.False); Assert.That(result.Endpoints, Is.Zero); Assert.That(result.Failures, Is.Empty);
        }

        [Test]
        public void TheProbeValidatesItsTimeout() {
            Assert.Throws<ArgumentOutOfRangeException>(() => new EnvironmentSchema(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new EnvironmentSchema(3601));
        }

        // ---- consumers get the resolved value, and only it ----

        private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<InWorldz.Data.Assets.Stratus.StratusAsset>(null));

        [Test]
        public async Task TheRendererReadsTheResolvedValueNotTheConfiguredOne() {
            var probe = new Probe { Answer = () => Found() };
            var environment = Make(AutoBool.Auto, probe, new Log());
            var config = UnitTests.Rendering.Fixtures.Config("."); // configured auto
            int reads = 0;
            await using var cache = EmptyCache();
            var renderer = new OBBRenderer(config, cache, environment) { EnvironmentSource = (_, _) => { ++reads; return Task.FromResult(DataReader.EnvironmentRow.NoRow); } };
            var region = new Region(null) { Id = Guid.NewGuid() };
            Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None), Is.Null, "auto, not yet resolved");
            Assert.That(reads, Is.Zero);
            await environment.ResolveAsync();
            Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None), Is.Not.Null, "resolved to true after the renderer was built");
            Assert.That(reads, Is.EqualTo(1));
            Assert.That(probe.Calls, Is.EqualTo(1), "the renderer never probes");
            probe.Answer = () => Absent(); // a switch does not go back on its own; only a later resolution can change it
            Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None), Is.Not.Null);
            Assert.That(probe.Calls, Is.EqualTo(1));
        }

        [Test]
        public async Task TheRendererWithoutASwitchTakesTheExplicitConfiguredValueAndTreatsAutoAsOff() {
            await using var cache = EmptyCache();
            var region = new Region(null) { Id = Guid.NewGuid() };
            foreach (var (setting, expectFrame) in new[] { (AutoBool.Auto, false), (AutoBool.True, true), (AutoBool.False, false) }) {
                var config = UnitTests.Rendering.Fixtures.Config("."); config.Environment.Enabled = setting;
                var renderer = new OBBRenderer(config, cache) { EnvironmentSource = (_, _) => Task.FromResult(DataReader.EnvironmentRow.NoRow) };
                Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None) != null, Is.EqualTo(expectFrame), setting.ToString());
            }
        }

        [Test]
        public async Task TheSchedulerFollowsTheResolvedValueNotAValueFixedAtConstruction() {
            var probe = new Probe { Answer = () => Absent() };
            var environment = Make(AutoBool.Auto, probe, new Log());
            var region = Guid.NewGuid();
            var rendered = new List<Guid>();
            using var stop = new CancellationTokenSource();
            var clock = new ManualClock();
            await using var scheduler = new EnvironmentRenderScheduler(TimeSpan.FromSeconds(600), () => environment.Enabled, id => id == region,
                (id, _) => { lock (rendered) rendered.Add(id); return Task.CompletedTask; }, stop.Token, clock);
            var envOnly = new[] { ChangeCategory.Environment };
            await scheduler.NotifyAsync(region, envOnly, CancellationToken.None);
            Assert.That(scheduler.PendingRegions, Is.Zero, "auto, unresolved: accepted, nothing scheduled");
            probe.Answer = () => Found();
            await environment.ResolveAsync();
            await scheduler.NotifyAsync(region, envOnly, CancellationToken.None);
            Assert.That(scheduler.PendingRegions, Is.EqualTo(1), "resolved to true: a window opens");
            Assert.That(probe.Calls, Is.EqualTo(1), "only the explicit resolution probed; the scheduler never does");
            // The plain boolean constructor behaves as before.
            await using var fixedOff = new EnvironmentRenderScheduler(TimeSpan.FromSeconds(600), false, id => id == region, (_, _) => Task.CompletedTask, stop.Token, clock);
            await fixedOff.NotifyAsync(region, envOnly, CancellationToken.None);
            Assert.That(fixedOff.PendingRegions, Is.Zero);
            await using var fixedOn = new EnvironmentRenderScheduler(TimeSpan.FromSeconds(600), true, id => id == region, (_, _) => Task.CompletedTask, stop.Token, clock);
            await fixedOn.NotifyAsync(region, envOnly, CancellationToken.None);
            Assert.That(fixedOn.PendingRegions, Is.EqualTo(1));
            stop.Cancel();
        }
    }
}
