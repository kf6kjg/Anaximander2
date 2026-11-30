using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using DataReader;
using MySqlConnector;
using NUnit.Framework;

namespace UnitTests.Database {
    // [Environment] Enabled = auto against the two disposable MySQL servers: the probe asks each distinct region database for Halcyon's
    // region_environment table (the real rdb upgrade script, region-environment.sql), read-only and without information_schema (ADR 0048).
    public partial class DatabaseTests {
        private string Reader(string user, string route) => new MySqlConnectionStringBuilder(route) { UserID = user, Password = "reader-fixture-only" }.ConnectionString;

        [Test]
        public async Task EnvironmentSchemaProbeFindsTheTableInAnyDistinctRegionDatabase() {
            await DropEnvironmentTables(); await Execute(_remote, "DROP TABLE IF EXISTS region_environment, parcel_environment");
            try {
                var map = new RDBMap(_config);
                var schema = new EnvironmentSchema(5);
                var none = await map.ProbeEnvironmentSchemaAsync(schema);
                Assert.That(none.Present, Is.False); Assert.That(none.Failures, Is.Empty);
                Assert.That(none.Endpoints, Is.EqualTo(2), "the local and the remote region database; the offline member shares the local one");

                await Execute(_remote, File.ReadAllText(Fixture("region-environment.sql")));
                Assert.That((await map.ProbeEnvironmentSchemaAsync(schema)).Present, Is.True, "a mixed grid is EEP when any region database has the table");
                await Execute(_remote, "DROP TABLE region_environment, parcel_environment");
                Assert.That((await map.ProbeEnvironmentSchemaAsync(new EnvironmentSchema(5))).Present, Is.False);
                await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
                Assert.That((await map.ProbeEnvironmentSchemaAsync(new EnvironmentSchema(5))).Present, Is.True);
                Assert.That((await map.ProbeEnvironmentSchemaAsync(schema)).Present, Is.True);
            } finally { await DropEnvironmentTables(); await Execute(_remote, "DROP TABLE IF EXISTS region_environment, parcel_environment"); }
        }

        [Test]
        public async Task EnvironmentSwitchResolvesAutoFromTheRealSchemaAndExplicitValuesNeverProbe() {
            await DropEnvironmentTables(); await Execute(_remote, "DROP TABLE IF EXISTS region_environment, parcel_environment");
            try {
                var map = new RDBMap(_config);
                var schema = new EnvironmentSchema(5);
                var info = new System.Collections.Generic.List<string>();
                var auto = new EnvironmentSwitch(AutoBool.Auto, ct => map.ProbeEnvironmentSchemaAsync(schema, ct), info.Add);
                await auto.ResolveAsync();
                Assert.That(auto.Enabled, Is.False);
                Assert.That(info.Last(), Is.EqualTo("[Environment] Enabled resolved to false (auto: no EEP schema found)."));
                await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
                await auto.ResolveAsync();
                Assert.That(auto.Enabled, Is.True);
                Assert.That(info.Last(), Is.EqualTo("[Environment] Enabled resolved to true (auto: region database has region_environment)."));

                var explicitOff = new EnvironmentSwitch(false, _ => throw new InvalidOperationException("probed"));
                await explicitOff.ResolveAsync();
                Assert.That(explicitOff.Enabled, Is.False, "the table is there, and an explicit false still wins");
            } finally { await DropEnvironmentTables(); }
        }

        [Test]
        public async Task EnvironmentSchemaProbeNeedsOnlySelectOnTheTableAndNeverReadsInformationSchema() {
            await DropEnvironmentTables();
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            await Execute(_core, "DROP USER IF EXISTS 'envreader'@'%'; DROP USER IF EXISTS 'envblind'@'%'; CREATE USER 'envreader'@'%' IDENTIFIED BY 'reader-fixture-only'; CREATE USER 'envblind'@'%' IDENTIFIED BY 'reader-fixture-only';"
                + "GRANT SELECT ON region_data.region_environment TO 'envreader'@'%'; GRANT SELECT ON region_data.prims TO 'envblind'@'%';");
            try {
                var schema = new EnvironmentSchema(5);
                var reader = await schema.ProbeAsync(new[] { Reader("envreader", _local) });
                Assert.That(reader.Present, Is.True, "SELECT on the table is the privilege the environment read needs anyway");
                // An account that cannot read the table is not "no EEP": it is a failure, which resolves to false with a warning instead.
                var blindRoute = Reader("envblind", _local);
                var blind = await new EnvironmentSchema(5).ProbeAsync(new[] { blindRoute });
                Assert.That(blind.Present, Is.False);
                Assert.That(blind.Failures.Single(), Does.Contain("code 1142"));
                Assert.That(blind.Failures.Single(), Does.Not.Contain("envblind").And.Not.Contain("fixture-only").And.Not.Contain("Server="));
                // The alternative this probe avoids: information_schema hides the table from that account, so it would have read as absent.
                await using var connection = new MySqlConnection(blindRoute); await connection.OpenAsync();
                await using var command = new MySqlCommand("SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA='region_data' AND TABLE_NAME='region_environment'", connection);
                Assert.That(Convert.ToInt32(await command.ExecuteScalarAsync()), Is.Zero);
            } finally {
                await Execute(_core, "DROP USER IF EXISTS 'envreader'@'%'; DROP USER IF EXISTS 'envblind'@'%'");
                await DropEnvironmentTables();
            }
        }

        [Test]
        public async Task EnvironmentSchemaProbeReportsAnUnreachableDatabaseAsASanitizedFailureAndHonoursCancellation() {
            var dead = new MySqlConnectionStringBuilder(_local) { Server = "127.0.0.1", Port = 1, Password = "hunter2-fixture-only", Pooling = false, ConnectionTimeout = 2 }.ConnectionString;
            var result = await new EnvironmentSchema(5).ProbeAsync(new[] { dead });
            Assert.That(result.Present, Is.False);
            Assert.That(result.Failures, Has.Count.EqualTo(1));
            Assert.That(result.Failures[0], Does.Contain("MySQL operation failed").And.Not.Contain("hunter2").And.Not.Contain("127.0.0.1").And.Not.Contain("Server="));

            await DropEnvironmentTables();
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await new RDBMap(_config).ProbeEnvironmentSchemaAsync(new EnvironmentSchema(5), cancelled.Token));
        }

        [Test]
        public async Task EnvironmentSchemaProbeWritesNothing() {
            await DropEnvironmentTables();
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            try {
                string Tables() { using var c = new MySqlConnection(_local); c.Open(); using var m = new MySqlCommand("SELECT GROUP_CONCAT(table_name ORDER BY table_name) FROM information_schema.TABLES WHERE table_schema='region_data'", c); return (string)m.ExecuteScalar(); }
                string before = Tables();
                Assert.That((await new RDBMap(_config).ProbeEnvironmentSchemaAsync(new EnvironmentSchema(5))).Present);
                Assert.That(Tables(), Is.EqualTo(before));
            } finally { await DropEnvironmentTables(); }
        }

        // The real executable on a disposable grid, with the default (absent) [Environment] key: the log says what it resolved and why.
        [Test]
        public async Task ExecutableResolvesAnAbsentEnvironmentSettingFromTheRegionSchema() {
            await Execute(_core, "DELETE FROM estate_map WHERE RegionID<>@id", ("id", _localId.ToString()));
            await SeedTerrain(_local, _localId, File.ReadAllBytes(UnitTests.Rendering.Fixtures.Input("terrain.f64le")));
            await DropEnvironmentTables();
            string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
            string app = Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL") ??
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Anaximander", configuration, "Anaximander.dll"));
            Assert.That(File.Exists(app), Is.True, "Build the application or select ANAX_PROCESS_APP_DLL.");
            string log = Path.Combine(_output.FullName, "console.config");
            File.WriteAllText(log, """
                <log4net><appender name="Console" type="log4net.Appender.ConsoleAppender">
                <layout type="log4net.Layout.PatternLayout"><conversionPattern value="%message%newline" /></layout>
                </appender><root><level value="INFO" /><appender-ref ref="Console" /></root></log4net>
                """);
            void Write(string name, string environment, out string output) {
                string maps = Path.Combine(_output.FullName, name);
                string file = Path.Combine(_output.FullName, name + ".toml");
                File.WriteAllText(file, $$"""
                    [Startup]
                    MaxParallelism = 1
                    [Database]
                    MasterDatabaseConnectionString = '{{_core}}'
                    RDBConnectionStringPartial = "Database=region_data;User ID=root;Password=anax-fixture-only;Pooling=false;"
                    CommandTimeoutSeconds = 5
                    [Folders]
                    MapTilePath = '{{maps}}'
                    [MapTileInfo]
                    PixelScale = 8
                    ImageFormat = "PNG"
                    [TileZooming]
                    HighestZoomLevel = 2
                    {{environment}}
                    """);
                output = file;
            }
            async Task<string> Batch(string name, string environment) {
                Write(name, environment, out string file);
                await using var child = new ChildApplication(app, file, log, _output.FullName);
                Assert.That(await child.Exit(), Is.Zero, child.Output);
                return child.Output;
            }
            try {
                StringAssert.Contains("[Environment] Enabled resolved to false (auto: no EEP schema found).", await Batch("absent-key", ""));
                StringAssert.Contains("[Environment] Enabled resolved to false (auto: no EEP schema found).", await Batch("auto-string", "[Environment]\nEnabled = \"auto\""));
                StringAssert.Contains("resolved to false (explicit)", await Batch("explicit-false", "[Environment]\nEnabled = false"));
                await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
                StringAssert.Contains("[Environment] Enabled resolved to true (auto: region database has region_environment).", await Batch("present-key", ""));
                StringAssert.Contains("resolved to false (explicit)", await Batch("present-explicit-false", "[Environment]\nEnabled = false"));
                StringAssert.Contains("resolved to true (explicit)", await Batch("present-explicit-true", "[Environment]\nEnabled = true"));
            } finally { await DropEnvironmentTables(); }
        }
    }
}
