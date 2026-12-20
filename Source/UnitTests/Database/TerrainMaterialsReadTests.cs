using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database {
    public partial class DatabaseTests {
        private Task DropTerrainMaterialsTable() => Execute(_local, "DROP TABLE IF EXISTS region_terrain_materials");

        private static readonly Guid[] TerrainIds = {
            Guid.Parse("11111111-0000-4000-8000-000000000001"), Guid.Parse("11111111-0000-4000-8000-000000000002"),
            Guid.Parse("11111111-0000-4000-8000-000000000003"), Guid.Parse("11111111-0000-4000-8000-000000000004"),
        };

        [Test]
        public async Task TerrainMaterialsReadToleratesUpgradesNotRunAndBoundsTheOverrides() {
            await DropTerrainMaterialsTable();
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            Assert.That((await region.GetTerrainMaterialsAsync()).Status, Is.EqualTo(TerrainMaterialsStatus.NoTable));
            await Execute(_local, File.ReadAllText(Fixture("region-terrain-materials.sql")));
            try {
                var none = await region.GetTerrainMaterialsAsync();
                Assert.That(none.Status, Is.EqualTo(TerrainMaterialsStatus.NoRow));
                Assert.That(none.HasSet, Is.False);

                // Four ids, no overrides.
                await Execute(_local, "INSERT INTO region_terrain_materials(region_id,material_1,material_2,material_3,material_4,updated) VALUES(@id,@a,@b,@c,@d,7)",
                    ("id", _localId.ToString()), ("a", TerrainIds[0].ToString()), ("b", TerrainIds[1].ToString()), ("c", TerrainIds[2].ToString()), ("d", TerrainIds[3].ToString()));
                var row = await region.GetTerrainMaterialsAsync();
                Assert.That(row.Status, Is.EqualTo(TerrainMaterialsStatus.Present));
                Assert.That(row.HasSet);
                Assert.That(row.MaterialIds, Is.EqualTo(TerrainIds));
                Assert.That(row.Overrides, Is.Null);
                Assert.That(row.OverridesOversizeBytes, Is.Null);
                Assert.That(row.Updated, Is.EqualTo(7));

                // Overrides come back byte for byte.
                byte[] blob = { 0x0A, 0x03, 0x08, 0x01, 0x00 };
                await Execute(_local, "UPDATE region_terrain_materials SET overrides=@blob WHERE region_id=@id", ("id", _localId.ToString()), ("blob", blob));
                row = await region.GetTerrainMaterialsAsync();
                Assert.That(row.Overrides, Is.EqualTo(blob));
                Assert.That(row.HasSet);

                // A null id (the column default) is no set, and the overrides are kept.
                await Execute(_local, "UPDATE region_terrain_materials SET material_3='00000000-0000-0000-0000-000000000000' WHERE region_id=@id", ("id", _localId.ToString()));
                row = await region.GetTerrainMaterialsAsync();
                Assert.That(row.HasSet, Is.False);
                Assert.That(row.Overrides, Is.EqualTo(blob));

                // An unreadable id is no id.
                await Execute(_local, "UPDATE region_terrain_materials SET material_3=@c, material_2='not a uuid' WHERE region_id=@id", ("id", _localId.ToString()), ("c", TerrainIds[2].ToString()));
                row = await region.GetTerrainMaterialsAsync();
                Assert.That(row.HasSet, Is.False);
                Assert.That(row.MaterialIds[1], Is.EqualTo(Guid.Empty));
                Assert.That(row.MaterialIds[2], Is.EqualTo(TerrainIds[2]));

                // The stock column is a blob (at most 65,535 bytes, under the reader's 64 KiB limit); a hand-widened column can hold more, and an
                // oversized blob is then measured in the database and not transferred.
                await Execute(_local, "UPDATE region_terrain_materials SET overrides=REPEAT('x', 65535) WHERE region_id=@id", ("id", _localId.ToString()));
                Assert.That((await region.GetTerrainMaterialsAsync()).Overrides, Has.Length.EqualTo(65535));
                await Execute(_local, "ALTER TABLE region_terrain_materials MODIFY overrides longblob NULL");
                await Execute(_local, "UPDATE region_terrain_materials SET material_2=@b, overrides=REPEAT('x', 200000) WHERE region_id=@id", ("id", _localId.ToString()), ("b", TerrainIds[1].ToString()));
                row = await region.GetTerrainMaterialsAsync();
                Assert.That(row.HasSet);
                Assert.That(row.Overrides, Is.Null);
                Assert.That(row.OverridesOversizeBytes, Is.EqualTo(200_000));

                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await region.GetTerrainMaterialsAsync(cancelled.Token));
            } finally { await DropTerrainMaterialsTable(); }
        }

        [Test]
        public async Task TerrainMaterialsReadFailureIsADatabaseFailureNotLegacyTerrain() {
            await DropTerrainMaterialsTable();
            await Execute(_local, File.ReadAllText(Fixture("region-terrain-materials.sql")));
            try {
                var region = new RDBMap(_config).GetRegionByUUID(_localId);
                await Execute(_local, "ALTER TABLE region_terrain_materials RENAME COLUMN material_2 TO unavailable_material_2");
                await Assert.ThrowsAsync<DatabaseException>(async () => await region.GetTerrainMaterialsAsync());
            } finally { await DropTerrainMaterialsTable(); }
        }
    }
}
