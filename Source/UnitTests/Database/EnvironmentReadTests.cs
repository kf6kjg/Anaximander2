using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database {
    public partial class DatabaseTests {
        private Task DropEnvironmentTables() => Execute(_local, "DROP TABLE IF EXISTS region_environment, parcel_environment");
        private static string EnvironmentFixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "environment-fixtures", name));

        [Test]
        public async Task EnvironmentReadToleratesUpgradesNotRunAndBoundsText() {
            await DropEnvironmentTables();
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            Assert.That((await region.GetEnvironmentAsync()).Status, Is.EqualTo(EnvironmentRowStatus.NoTable));
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            try {
                Assert.That((await region.GetEnvironmentAsync()).Status, Is.EqualTo(EnvironmentRowStatus.NoRow));
                string cycle = EnvironmentFixture("murky-water.llsd").Replace("Fixture Murk'", "Fixture Murk \U0001F47B'");
                string overrides = EnvironmentFixture("overrides-red-water.llsd");
                await Execute(_local, "INSERT INTO region_environment(region_id,env_version,day_cycle,day_name,script_overrides) VALUES(@id,3,@cycle,@name,@overrides)",
                    ("id", _localId.ToString()), ("cycle", cycle), ("name", "Murk \U0001F47B"), ("overrides", overrides));
                var row = await region.GetEnvironmentAsync();
                Assert.That(row.Status, Is.EqualTo(EnvironmentRowStatus.Present));
                Assert.That(row.DayCycle, Is.EqualTo(cycle)); // utf8mb4 text round-trips.
                Assert.That(row.ScriptOverrides, Is.EqualTo(overrides));
                Assert.That(row.EnvVersion, Is.EqualTo(3));
                Assert.That(row.AllowParcelOverride);
                Assert.That(row.DayAssetId, Is.EqualTo(Guid.Empty));

                var config = UnitTests.Rendering.Fixtures.Config(_output.FullName);
                config.Environment.Enabled = true;
                await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
                var frame = await new OBBRenderer(config, cache).ResolveEnvironmentAsync(region, CancellationToken.None);
                Assert.That(frame.IsDefault, Is.False);
                Assert.That(frame.WaterFogColor, Is.EqualTo(new Vec3(0.6, 0.1, 0.1)));

                await Execute(_local, "UPDATE region_environment SET day_cycle=REPEAT('x', 600000), script_overrides=NULL WHERE region_id=@id", ("id", _localId.ToString()));
                row = await region.GetEnvironmentAsync();
                Assert.That(row.DayCycle, Is.Null);
                Assert.That(row.DayCycleOversizeBytes, Is.EqualTo(600_000));
                Assert.That(row.ScriptOverrides, Is.Null);
                Assert.That(row.ScriptOverridesOversizeBytes, Is.Null);

                await Execute(_local, "UPDATE region_environment SET day_cycle=@cycle WHERE region_id=@id", ("id", _localId.ToString()), ("cycle", cycle));
                await Execute(_local, "ALTER TABLE region_environment DROP COLUMN script_overrides");
                // Halcyon d881bc44 selects the column unconditionally, so it serves the default day here: so does this reader.
                row = await region.GetEnvironmentAsync();
                Assert.That(row.Status, Is.EqualTo(EnvironmentRowStatus.NoOverridesColumn));
                Assert.That(row.DayCycle, Is.Null);
                var warnings = new System.Collections.Generic.List<string>();
                var noColumn = new OBBRenderer(config, cache) {
                    GridDefault = GridDefaultEnvironment.Fixed(DefaultEnvironment.BuiltIn), // The grid's default has its own tests (ADR 0066).
                    EnvironmentWarning = warnings.Add,
                };
                for (int i = 0; i < 3; ++i) Assert.That(await noColumn.ResolveEnvironmentAsync(region, CancellationToken.None), Is.SameAs(EnvironmentFrame.Default));
                Assert.That(warnings, Has.Count.EqualTo(1));
                Assert.That(warnings[0], Does.Contain("script_overrides"));

                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await region.GetEnvironmentAsync(cancelled.Token));
            } finally { await DropEnvironmentTables(); }
        }

        [Test]
        public async Task EnvironmentReadFailureIsADatabaseFailureNotADefault() {
            await DropEnvironmentTables();
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            try {
                var map = new RDBMap(_config);
                var region = map.GetRegionByUUID(_localId);
                await Execute(_local, "ALTER TABLE region_environment RENAME COLUMN day_cycle TO unavailable_day_cycle");
                await Assert.ThrowsAsync<DatabaseException>(async () => await region.GetEnvironmentAsync());
                Assert.That(map.CanAuthorizeCleanup, Is.False);
            } finally { await DropEnvironmentTables(); }
        }
    }
}
