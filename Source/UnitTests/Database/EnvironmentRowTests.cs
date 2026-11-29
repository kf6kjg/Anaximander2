using System;
using System.Data;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database {
    // Container-free mapping of the region_environment columns; DatabaseTests.Environment* run the same SQL against MySQL.
    [TestFixture]
    public class EnvironmentRowTests {
        private static EnvironmentRow Map(object dayCycle, object dayBytes, object overrides, object overrideBytes, bool withOverrides = true,
                object assetId = null, object allow = null) {
            var table = new DataTable();
            table.Columns.Add("env_version", typeof(int));
            table.Columns.Add("day_asset_id", typeof(string));
            table.Columns.Add("allow_parcel_override", typeof(sbyte));
            table.Columns.Add("day_cycle_bytes", typeof(long));
            table.Columns.Add("day_cycle", typeof(string));
            if (withOverrides) {
                table.Columns.Add("script_overrides_bytes", typeof(long));
                table.Columns.Add("script_overrides", typeof(string));
                table.Rows.Add(7, assetId ?? "44928d3b-c6de-5c5f-8d76-7c349e8cf782", allow ?? (sbyte)1, dayBytes, dayCycle, overrideBytes, overrides);
            } else table.Rows.Add(7, assetId ?? "00000000-0000-0000-0000-000000000000", allow ?? (sbyte)0, dayBytes, dayCycle);
            using var reader = table.CreateDataReader();
            Assert.That(reader.Read());
            return EnvironmentRow.FromRecord(reader, withOverrides);
        }

        [Test]
        public void MapsAPresentRow() {
            var row = Map("{'a':r1}", 8L, "{}", 2L);
            Assert.That(row.Status, Is.EqualTo(EnvironmentRowStatus.Present));
            Assert.That(row.DayCycle, Is.EqualTo("{'a':r1}"));
            Assert.That(row.ScriptOverrides, Is.EqualTo("{}"));
            Assert.That(row.DayCycleOversizeBytes, Is.Null);
            Assert.That(row.EnvVersion, Is.EqualTo(7));
            Assert.That(row.DayAssetId, Is.EqualTo(Guid.Parse("44928d3b-c6de-5c5f-8d76-7c349e8cf782")));
            Assert.That(row.AllowParcelOverride);
        }

        [Test]
        public void NullColumnsAreAbsentAndOversizedOnesReportTheirLength() {
            var empty = Map(DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
            Assert.That(empty.DayCycle, Is.Null);
            Assert.That(empty.DayCycleOversizeBytes, Is.Null);
            Assert.That(empty.ScriptOverrides, Is.Null);
            var oversize = Map(DBNull.Value, 600_000L, DBNull.Value, (long)EnvironmentRow.MaxTextBytes + 1);
            Assert.That(oversize.DayCycle, Is.Null);
            Assert.That(oversize.DayCycleOversizeBytes, Is.EqualTo(600_000));
            Assert.That(oversize.ScriptOverridesOversizeBytes, Is.EqualTo(EnvironmentRow.MaxTextBytes + 1));
        }

        [Test]
        public void TheProbeForADatabaseWithoutTheOverridesColumnMapsTheDayCycleOnly() {
            var row = Map("{'a':r1}", 8L, null, null, withOverrides: false);
            Assert.That(row.DayCycle, Is.EqualTo("{'a':r1}"));
            Assert.That(row.ScriptOverrides, Is.Null);
            Assert.That(row.AllowParcelOverride, Is.False);
        }

        [Test]
        public void AnUnparsableProvenanceIdDoesNotFailTheRead() {
            Assert.That(Map(DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value, assetId: "not-a-uuid").DayAssetId, Is.EqualTo(Guid.Empty));
        }
    }
}
