using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using NUnit.Framework;
using UnitTests.Rendering;

namespace UnitTests.Database {
    /// <summary>
    /// The parcel environment read against real MySQL (Brief 04 E5, ADR 0036): which parcels are returned, how the <c>land</c> bitmaps are read, the
    /// bounds on rows, text and bytes, a missing table or column, failures and cancellation, and the render-time gate.
    /// </summary>
    public partial class DatabaseTests {
        private static readonly Guid Parcel1 = Guid.Parse("a0000000-0000-0000-0000-000000000001");
        private static readonly Guid Parcel2 = Guid.Parse("a0000000-0000-0000-0000-000000000002");
        private static readonly Guid Parcel3 = Guid.Parse("a0000000-0000-0000-0000-000000000003");

        /// <summary>A bitmap the way Halcyon stores it: cell = y * 64 + x, least significant bit first, row 0 the southern row.</summary>
        private static byte[] CellsWhere(Func<int, int, bool> cell) {
            var bytes = new byte[512];
            for (int y = 0; y < 64; ++y)
                for (int x = 0; x < 64; ++x)
                    if (cell(x, y)) bytes[(y * 64 + x) / 8] |= (byte)(1 << ((y * 64 + x) % 8));
            return bytes;
        }

        private async Task AddParcel(Guid region, Guid parcel, byte[] bitmap, string dayCycle, string overrides = null, bool land = true, Guid? environmentRegion = null) {
            if (land)
                await Execute(_local, "INSERT INTO land(UUID,RegionUUID,LocalLandID,Bitmap) VALUES(@id,@region,@local,@bitmap)",
                    ("id", parcel.ToString()), ("region", region.ToString()), ("local", (int)(parcel.ToByteArray()[0] + 1)), ("bitmap", bitmap));
            await Execute(_local, "INSERT INTO parcel_environment(parcel_id,region_id,day_cycle,script_overrides) VALUES(@id,@region,@cycle,@overrides)",
                ("id", parcel.ToString()), ("region", (environmentRegion ?? region).ToString()), ("cycle", dayCycle), ("overrides", overrides));
        }

        private async Task DropLand() => await Execute(_local, "DROP TABLE IF EXISTS land");

        private async Task<T> WithParcelTables<T>(Func<Region, Task<T>> body) {
            await DropEnvironmentTables(); await DropLand();
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            await Execute(_local, File.ReadAllText(Fixture("land.sql")));
            try { return await body(new RDBMap(_config).GetRegionByUUID(_localId)); }
            finally { await DropEnvironmentTables(); await DropLand(); }
        }

        [Test]
        public async Task ParcelReadReturnsOnlyParcelsWithAnEnvironmentOfTheirOwnWithTheirBitmaps() {
            string cycle = Brief04("murky-water.llsd"), overrides = Brief04("overrides-red-water.llsd");
            var west = CellsWhere((x, _) => x < 32);
            await WithParcelTables(async region => {
                await AddParcel(_localId, Parcel1, west, cycle, overrides);
                await AddParcel(_localId, Parcel2, null, cycle);                                              // NULL bitmap: the whole region.
                await AddParcel(_localId, Parcel3, CellsWhere((x, _) => x >= 32), null, overrides);           // NULL day_cycle: no environment of its own; its overrides are discarded by Halcyon.
                var stray = Guid.Parse("a0000000-0000-0000-0000-000000000004");
                await AddParcel(_localId, stray, west, cycle, environmentRegion: _remoteId);                  // Another region's parcel row.
                var wrongLength = Guid.Parse("a0000000-0000-0000-0000-000000000005");
                await AddParcel(_localId, wrongLength, new byte[100], cycle);
                var noLand = Guid.Parse("a0000000-0000-0000-0000-000000000006");
                await AddParcel(_localId, noLand, null, cycle, land: false);

                var set = await region.GetParcelEnvironmentsAsync();
                Assert.That(set.Status, Is.EqualTo(ParcelEnvironmentStatus.Read));
                Assert.That(set.Truncated, Is.False); Assert.That(set.SkippedForBudget, Is.Zero);
                Assert.That(set.Parcels.Select(p => p.ParcelId), Is.EqualTo(new[] { Parcel1, Parcel2, wrongLength, noLand }), "parcel id order, only rows with a day cycle");
                var first = set.Parcels[0];
                Assert.That(first.DayCycle, Is.EqualTo(cycle)); Assert.That(first.ScriptOverrides, Is.EqualTo(overrides));
                Assert.That(first.Bitmap, Is.EqualTo(west));       // Same bytes, same bit order, row 0 south.
                Assert.That(first.WholeRegion, Is.False); Assert.That(first.NoLand, Is.False); Assert.That(first.BadBitmapBytes, Is.Null);
                Assert.That(set.Parcels[1].WholeRegion); Assert.That(set.Parcels[1].Bitmap, Is.Null); Assert.That(set.Parcels[1].ScriptOverrides, Is.Null);
                Assert.That(set.Parcels[2].BadBitmapBytes, Is.EqualTo(100)); Assert.That(set.Parcels[2].Bitmap, Is.Null); Assert.That(set.Parcels[2].WholeRegion, Is.False);
                Assert.That(set.Parcels[3].NoLand);
                return 0;
            });
        }

        [Test]
        public async Task AnOversizedParcelCycleIsMeasuredNotTransferred() {
            await WithParcelTables(async region => {
                await AddParcel(_localId, Parcel1, null, "x");
                await Execute(_local, "UPDATE parcel_environment SET day_cycle=REPEAT('x', 600000), script_overrides=REPEAT('y', 700000) WHERE parcel_id=@id", ("id", Parcel1.ToString()));
                await AddParcel(_localId, Parcel2, null, "{}", "{}");
                var set = await region.GetParcelEnvironmentsAsync();
                var big = set.Parcels.Single(p => p.ParcelId == Parcel1);
                Assert.That(big.DayCycle, Is.Null); Assert.That(big.DayCycleOversizeBytes, Is.EqualTo(600_000));
                Assert.That(big.ScriptOverrides, Is.Null); Assert.That(big.ScriptOverridesOversizeBytes, Is.EqualTo(700_000));
                var small = set.Parcels.Single(p => p.ParcelId == Parcel2);
                Assert.That(small.DayCycle, Is.EqualTo("{}")); Assert.That(small.DayCycleOversizeBytes, Is.Null);
                // A parcel whose text is only oversized costs no text transfer, and an empty (non-NULL) cycle is a row with no usable text.
                await Execute(_local, "UPDATE parcel_environment SET day_cycle='' WHERE parcel_id=@id", ("id", Parcel2.ToString()));
                Assert.That((await region.GetParcelEnvironmentsAsync()).Parcels.Single(p => p.ParcelId == Parcel2).DayCycle, Is.Null.Or.Empty);
                return 0;
            });
        }

        [Test]
        public async Task AMissingParcelTableOrColumnIsNoParcelEnvironmentsAndAnythingElseIsAFailure() {
            await DropEnvironmentTables(); await DropLand();
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            Assert.That((await region.GetParcelEnvironmentsAsync()).Status, Is.EqualTo(ParcelEnvironmentStatus.NoTable));
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            await Execute(_local, File.ReadAllText(Fixture("land.sql")));
            try {
                Assert.That((await region.GetParcelEnvironmentsAsync()).Status, Is.EqualTo(ParcelEnvironmentStatus.Read));
                await Execute(_local, "ALTER TABLE parcel_environment DROP COLUMN script_overrides");
                var noColumn = await region.GetParcelEnvironmentsAsync();
                Assert.That(noColumn.Status, Is.EqualTo(ParcelEnvironmentStatus.NoOverridesColumn)); Assert.That(noColumn.Parcels, Is.Empty);

                var map = new RDBMap(_config);
                await Execute(_local, "ALTER TABLE parcel_environment RENAME COLUMN day_cycle TO unavailable_day_cycle");
                await Assert.ThrowsAsync<DatabaseException>(async () => await map.GetRegionByUUID(_localId).GetParcelEnvironmentsAsync());
                Assert.That(map.CanAuthorizeCleanup, Is.False);
            } finally { await DropEnvironmentTables(); await DropLand(); }

            // A region database with no land table is broken, not "no parcel environments".
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            try {
                await AddParcel(_localId, Parcel1, null, "{}", land: false);
                var map = new RDBMap(_config);
                await Assert.ThrowsAsync<DatabaseException>(async () => await map.GetRegionByUUID(_localId).GetParcelEnvironmentsAsync());
                Assert.That(map.CanAuthorizeCleanup, Is.False);
            } finally { await DropEnvironmentTables(); }
        }

        [Test]
        public async Task TheParcelReadIsBoundedInRowsAndInTotalTextAndHonoursCancellation() {
            await WithParcelTables(async region => {
                // Thousands of rows: the first MaxParcels in parcel id order are read, the cut is reported, and nothing else is transferred.
                await Execute(_local, @"SET SESSION cte_max_recursion_depth=100000;
                    INSERT INTO parcel_environment(parcel_id,region_id,day_cycle)
                    WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < @count)
                    SELECT CONCAT('b0000000-0000-0000-0000-', LPAD(i, 12, '0')), @region, '{}' FROM n", ("count", 5000), ("region", _localId.ToString()));
                await Execute(_local, @"INSERT INTO land(UUID,RegionUUID,LocalLandID,Bitmap)
                    SELECT parcel_id, region_id, 1, NULL FROM parcel_environment WHERE parcel_id LIKE 'b0000000-%'");
                var started = System.Diagnostics.Stopwatch.StartNew();
                var set = await region.GetParcelEnvironmentsAsync();
                Assert.That(set.Parcels, Has.Count.EqualTo(ParcelEnvironmentSet.MaxParcels));
                Assert.That(set.Truncated);
                Assert.That(set.Parcels[^1].ParcelId, Is.EqualTo(Guid.Parse("b0000000-0000-0000-0000-" + ParcelEnvironmentSet.MaxParcels.ToString("D12"))));
                Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
                await Execute(_local, "DELETE FROM parcel_environment; DELETE FROM land");

                // Total text: nine parcels of 500 KiB each are over the 4 MiB budget; the ninth does not fit and is skipped, not trusted.
                for (int i = 1; i <= 9; ++i) {
                    var id = Guid.Parse($"c0000000-0000-0000-0000-{i:D12}");
                    await AddParcel(_localId, id, null, "x");
                    await Execute(_local, "UPDATE parcel_environment SET day_cycle=REPEAT('x', 500 * 1024) WHERE parcel_id=@id", ("id", id.ToString()));
                }
                set = await region.GetParcelEnvironmentsAsync();
                Assert.That(set.Parcels, Has.Count.EqualTo(8));
                Assert.That(set.SkippedForBudget, Is.EqualTo(1));
                Assert.That(set.Parcels.Sum(p => (long)p.DayCycle.Length), Is.LessThanOrEqualTo(ParcelEnvironmentSet.MaxTotalTextBytes));

                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                var map = new RDBMap(_config);
                await Assert.CatchAsync<OperationCanceledException>(async () => await map.GetRegionByUUID(_localId).GetParcelEnvironmentsAsync(cancelled.Token));
                Assert.That(map.CanAuthorizeCleanup, Is.False);
                return 0;
            });
        }

        [Test]
        public async Task TextThatGrowsBetweenTheSizeReadAndTheTextReadIsNotTransferredAndItsParcelIsLeftOut() {
            // L2 of review 02: the second read is bounded in SQL by the length the first one measured for that parcel and column, so a row that
            // grew in between cannot make the transfer larger than the 4 MiB the first read budgeted; its parcel is left out, the others are kept.
            await WithParcelTables(async region => {
                var ids = Enumerable.Range(1, 6).Select(i => Guid.Parse($"c0000000-0000-0000-0000-{i:D12}")).ToArray();
                foreach (var id in ids) await AddParcel(_localId, id, null, "{small}", "{over}");
                async Task Update(string sql, Guid id) => await Execute(_local, sql, ("id", id.ToString()));
                await Update("UPDATE parcel_environment SET day_cycle=REPEAT('x', 600 * 1024) WHERE parcel_id=@id", ids[4]);   // Oversized at the first read.
                var set = await ParcelEnvironmentSet.LoadAsync(_local, _localId, CancellationToken.None, 30, async () => {
                    await Update("UPDATE parcel_environment SET day_cycle=REPEAT('x', 400 * 1024) WHERE parcel_id=@id", ids[1]);       // Grew (still under the per-column limit).
                    await Update("UPDATE parcel_environment SET script_overrides=REPEAT('y', 500 * 1024) WHERE parcel_id=@id", ids[3]); // Grew.
                    await Update("UPDATE parcel_environment SET day_cycle='{tiny}' WHERE parcel_id=@id", ids[2]);                       // Shrank: fine.
                    await Update("UPDATE parcel_environment SET day_cycle='{now small}' WHERE parcel_id=@id", ids[4]);                  // Oversized at the first read, small now: still not transferred.
                });
                Assert.That(set.Parcels.Select(p => p.ParcelId), Is.EqualTo(new[] { ids[0], ids[2], ids[4], ids[5] }), "the grown parcels are left out, the others kept in order");
                Assert.That(set.SkippedForBudget, Is.EqualTo(2));
                Assert.That(set.Parcels[0].DayCycle, Is.EqualTo("{small}")); Assert.That(set.Parcels[0].ScriptOverrides, Is.EqualTo("{over}"));
                Assert.That(set.Parcels[1].DayCycle, Is.EqualTo("{tiny}"));
                Assert.That(set.Parcels[2].DayCycle, Is.Null); Assert.That(set.Parcels[2].DayCycleOversizeBytes, Is.EqualTo(600 * 1024));
                Assert.That(set.Parcels.Sum(p => (long)(p.DayCycle?.Length ?? 0) + (p.ScriptOverrides?.Length ?? 0)), Is.LessThan(1024));

                // Everything grows to the per-column limit: with the first read's budget nearly spent, the old per-column guard alone would have let
                // 9 x 512 KiB cross the wire; now nothing grown does.
                await Execute(_local, "DELETE FROM parcel_environment; DELETE FROM land");
                var many = Enumerable.Range(1, 9).Select(i => Guid.Parse($"d0000000-0000-0000-0000-{i:D12}")).ToArray();
                foreach (var id in many) {
                    await AddParcel(_localId, id, null, "x");
                    await Update("UPDATE parcel_environment SET day_cycle=REPEAT('x', 450 * 1024) WHERE parcel_id=@id", id);
                }
                set = await ParcelEnvironmentSet.LoadAsync(_local, _localId, CancellationToken.None, 30, async () => {
                    foreach (var id in many) await Update("UPDATE parcel_environment SET day_cycle=REPEAT('x', 512 * 1024) WHERE parcel_id=@id", id);
                });
                Assert.That(set.Parcels, Is.Empty);
                Assert.That(set.SkippedForBudget, Is.EqualTo(9));

                // Without any change in between the same rows are all read.
                await Execute(_local, "UPDATE parcel_environment SET day_cycle=REPEAT('x', 450 * 1024)");
                set = await ParcelEnvironmentSet.LoadAsync(_local, _localId, CancellationToken.None, 30);
                Assert.That(set.Parcels, Has.Count.EqualTo(9)); Assert.That(set.SkippedForBudget, Is.Zero);
                return 0;
            });
        }

        [Test]
        public async Task TheParcelGateThroughARealRenderReadsNoParcelRowWhileOverridesAreDisallowedOrEnvironmentsAreOff() {
            var flat = new byte[256 * 256 * 8];
            for (int i = 0; i < 256 * 256; ++i) BitConverter.TryWriteBytes(flat.AsSpan(i * 8), 30d);
            await SeedTerrain(_local, _localId, flat);
            await WithParcelTables(async region => {
                // Parcel 1 owns the west half and has a night of its own. The region row is absent: Halcyon allows parcel environments then.
                await AddParcel(_localId, Parcel1, CellsWhere((x, _) => x < 32), Brief04("night-only.llsd"));
                await using var cache = new TextureCache((_, _) => Task.FromResult<InWorldz.Data.Assets.Stratus.StratusAsset>(null));
                var enabled = Fixtures.Config(_output.FullName); enabled.Environment.Enabled = true;
                var disabled = Fixtures.Config(_output.FullName);
                int enabledReads = 0, disabledReads = 0;
                var on = new OBBRenderer(enabled, cache) { ParcelSource = (r, ct) => { ++enabledReads; return r.GetParcelEnvironmentsAsync(ct); } };
                var off = new OBBRenderer(disabled, cache) { ParcelSource = (r, ct) => { ++disabledReads; return r.GetParcelEnvironmentsAsync(ct); } };
                using var shown = new DirectBitmap(256, 256); using var plain = new DirectBitmap(256, 256); using var hidden = new DirectBitmap(256, 256);
                await on.RenderTileFromAsync(region, shown);
                await off.RenderTileFromAsync(region, plain);
                Assert.That(enabledReads, Is.EqualTo(1)); Assert.That(disabledReads, Is.Zero, "no parcel row is read with environments off");
                // The estate switch off: the row says so, no parcel row is read, and the picture is the region's own (the default environment's,
                // lit by its own values since ADR 0049: it is no longer equal to the environment-off picture).
                await Execute(_local, "INSERT INTO region_environment(region_id,env_version,day_cycle,allow_parcel_override) VALUES(@id,1,NULL,0)", ("id", _localId.ToString()));
                await on.RenderTileFromAsync(region, hidden);
                Assert.That(enabledReads, Is.EqualTo(1), "allow_parcel_override = 0: the parcel tables are not read");
                Assert.That(EnvironmentScene.Hash(hidden), Is.Not.EqualTo(EnvironmentScene.Hash(plain)), "environments on light the default; off draws the classic picture");
                // The east half is the region's default (the same as with parcel overrides disallowed), the west half is the parcel's night.
                Assert.That(shown.Bitmap.GetPixel(200, 100), Is.EqualTo(hidden.Bitmap.GetPixel(200, 100)));
                Assert.That(shown.Bitmap.GetPixel(50, 100), Is.Not.EqualTo(hidden.Bitmap.GetPixel(50, 100)));
                // Switched back on: the parcel's rows were kept and show again.
                await Execute(_local, "UPDATE region_environment SET allow_parcel_override=1 WHERE region_id=@id", ("id", _localId.ToString()));
                using var again = new DirectBitmap(256, 256);
                await on.RenderTileFromAsync(region, again);
                Assert.That(enabledReads, Is.EqualTo(2));
                Assert.That(EnvironmentScene.Hash(again), Is.EqualTo(EnvironmentScene.Hash(shown)));
                Fixtures.Review("environment-parcel-database-split.png", shown.Bitmap);
                return 0;
            });
        }
    }
}
