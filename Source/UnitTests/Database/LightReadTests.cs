using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;
using UnitTests.Rendering;

namespace UnitTests.Database {
    /// <summary>
    /// The light-only prim query against real MySQL (Brief 04 E2, ADR 0034 amendment): lamps the geometry query excludes are read, nothing
    /// that cannot hold a light is, child positions use the root's rotation, neighbours are shifted, and the reads are bounded.
    /// </summary>
    public partial class DatabaseTests {
        private static readonly byte[] WhiteLamp = ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 10, 0, 0.5f);

        // Inserts a prim row and its shape without any of the geometry filters' requirements (no texture unless given).
        private async Task AddLamp(string route, Guid region, Guid id, Guid group, int link, double scale, byte[] extra, int flags = 0, int pcode = 9,
                int state = 0, double altitude = 30, bool child = false, byte[] texture = null, double gx = 100, double gy = 120) {
            await Execute(route, @"INSERT INTO prims(UUID,SceneGroupID,RegionUUID,Name,LinkNumber,ObjectFlags,PositionX,PositionY,PositionZ,
                GroupPositionX,GroupPositionY,GroupPositionZ,RotationX,RotationY,RotationZ,RotationW)
                VALUES(@id,@group,@region,'lamp',@link,@flags,@x,@y,@z,@gx,@gy,@altitude,0,0,@rz,@rw);
                INSERT INTO primshapes(UUID,ScaleX,ScaleY,ScaleZ,PCode,State,Texture,ExtraParams,
                PathCurve,PathBegin,PathEnd,PathScaleX,PathScaleY,PathShearX,PathShearY,PathSkew,PathRadiusOffset,
                PathRevolutions,PathTaperX,PathTaperY,PathTwist,PathTwistBegin,ProfileCurve,ProfileBegin,ProfileEnd,ProfileHollow)
                VALUES(@id,@scale,@scale,@scale,@pcode,@state,@texture,@extra,16,0,0,100,100,0,0,0,0,0,0,0,0,0,1,0,0,0)",
                ("id", id.ToString()), ("group", group.ToString()), ("region", region.ToString()), ("link", link), ("flags", flags),
                ("x", child ? 8 : 0), ("y", child ? 2 : 0), ("z", child ? 4 : 0), ("altitude", altitude), ("gx", gx), ("gy", gy), ("scale", scale),
                ("pcode", pcode), ("state", state), ("texture", texture), ("extra", extra),
                ("rz", Math.Sin(child ? Math.PI / 8 : Math.PI / 4)), ("rw", Math.Cos(child ? Math.PI / 8 : Math.PI / 4)));
        }

        private static Guid Lamp() => Guid.NewGuid();

        [Test]
        public async Task LightQueryReadsLampsTheGeometryQueryExcludesAndNothingThatCannotShine() {
            // Lamps that never reach the geometry pass, but still emit in-world: tiny, untextured, phantom, group-owned/transferable flags.
            Guid tiny = Lamp(), phantom = Lamp(), owned = Lamp(), transfer = Lamp(), flat = Lamp(), withTexture = Lamp(), laterParam = Lamp();
            await AddLamp(_local, _localId, tiny, tiny, 1, 0.5, WhiteLamp);
            await AddLamp(_local, _localId, phantom, phantom, 1, 0.3, WhiteLamp, flags: 0x400);
            await AddLamp(_local, _localId, owned, owned, 1, 0.3, WhiteLamp, flags: 0x40000);
            await AddLamp(_local, _localId, transfer, transfer, 1, 0.3, WhiteLamp, flags: 0x20000);
            await AddLamp(_local, _localId, flat, flat, 1, 0.01, WhiteLamp);
            await AddLamp(_local, _localId, withTexture, withTexture, 1, 4, WhiteLamp, texture: File.ReadAllBytes(Fixture("texture-entry-v1.bin")));
            // A light after a sculpt parameter, and one with the light type but the wrong length (never a light).
            await AddLamp(_local, _localId, laterParam, laterParam, 1, 0.5, ExtraParamsLightTests.Blob((0x30, ExtraParamsLightTests.SculptValue(3)), (0x20, ExtraParamsLightTests.LightValue(1, 2, 3, 4, 5, 0, 1))));

            // Not lights, or not lights the map should use: moving ones (ADR 0038), which would paint a fixed glow where nothing stays.
            Guid movingRoot = Lamp();
            await AddLamp(_local, _localId, movingRoot, movingRoot, 1, 0.5, WhiteLamp, flags: 0x1);                            // physical
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp, flags: 0x20000000);                       // temporary on rez
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp, flags: 0x40000000);                       // temporary
            await AddLamp(_local, _localId, Lamp(), movingRoot, 2, 0.5, WhiteLamp, child: true);                                  // a lamp on a physical linkset
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, null);                                              // no ExtraParams
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, ExtraParamsLightTests.Blob((0x30, ExtraParamsLightTests.SculptValue(3)))); // sculpt only
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, new byte[22]);                                       // too short for a light
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, ExtraParamsLightTests.Blob((0x10, new byte[16]), (0x11, new byte[6]))); // other parameters
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp.Concat(new byte[2000]).ToArray());       // oversized blob
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp, pcode: 255);                              // vegetation
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp, pcode: 95);
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp, state: 7);                                // a stale attachment
            await AddLamp(_local, _localId, Lamp(), Guid.NewGuid(), 1, 0.5, WhiteLamp, altitude: 766);                           // above the altitude bound
            await AddLamp(_remote, _remoteId, Lamp(), Guid.NewGuid(), 1, 0.5, null);                                             // another region's rows

            // Every case here is invisible to the geometry query: that is the point of the light query.
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            var primIds = (await region.GetPrimsAsync()).Select(p => p.Id).ToList();
            Assert.That(primIds, Does.Not.Contain(tiny).And.Not.Contain(phantom).And.Not.Contain(owned).And.Not.Contain(transfer));

            var lights = await region.GetLightPrimsAsync();
            Assert.That(lights.Truncated, Is.Zero);
            Assert.That(lights.Lights.Select(l => l.Id), Is.EquivalentTo(new[] { tiny, phantom, owned, transfer, flat, withTexture, laterParam }));
            // Ordered by UUID for determinism.
            Assert.That(lights.Lights.Select(l => l.Id), Is.EqualTo(lights.Lights.Select(l => l.Id).OrderBy(id => id.ToString())));
            var one = lights.Lights.Single(l => l.Id == tiny);
            Assert.That(one.ExtraParams, Is.EqualTo(WhiteLamp));
            Assert.That(one.RootRotation, Is.Null);
            Assert.That(one.ComputeWorldPosition(), Is.EqualTo(new Vector3(100, 120, 30)));
        }

        [Test]
        public async Task LightQueryPlacesAChildLightWithItsRootsRotationEvenWhenTheRootIsATinyUnlitPrim() {
            Guid root = Lamp(), child = Lamp();
            await AddLamp(_local, _localId, root, root, 1, 0.2, null);                       // a tiny root with no light
            await AddLamp(_local, _localId, child, root, 2, 0.2, WhiteLamp, child: true);    // a tiny lit child
            var lights = (await new RDBMap(_config).GetRegionByUUID(_localId).GetLightPrimsAsync()).Lights;
            var light = lights.Single();
            Assert.That(light.Id, Is.EqualTo(child));
            Assert.That(light.RootRotation.HasValue);
            // The same world position the geometry query computes for the identical child: group + offset rotated by the root (90 degrees about z).
            var position = light.ComputeWorldPosition();
            Assert.That(position.X, Is.EqualTo(98).Within(0.0001));
            Assert.That(position.Y, Is.EqualTo(128).Within(0.0001));
            Assert.That(position.Z, Is.EqualTo(34).Within(0.0001));
        }

        [Test]
        public async Task LightQueryShiftsAdjacentRegionsLightsAndLeavesTheirRowsAlone() {
            Guid own = Lamp(), east = Lamp();
            await AddLamp(_local, _localId, own, own, 1, 0.5, WhiteLamp, gx: 250, gy: 10);
            await AddLamp(_remote, _remoteId, east, east, 1, 0.5, WhiteLamp, gx: 4, gy: 10);
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            var lights = (await region.GetLightPrimsAsync()).Lights;
            Assert.That(lights.Select(l => l.Id), Is.EquivalentTo(new[] { own, east }));
            Assert.That(lights.Single(l => l.Id == own).ComputeWorldPosition().X, Is.EqualTo(250));
            Assert.That(lights.Single(l => l.Id == east).ComputeWorldPosition().X, Is.EqualTo(260).Within(0.0001)); // 256 m east of the neighbour's own frame.
            // A second read starts from the stored rows again: nothing was shifted twice.
            Assert.That((await region.GetLightPrimsAsync()).Lights.Single(l => l.Id == east).ComputeWorldPosition().X, Is.EqualTo(260).Within(0.0001));
        }

        [Test]
        public async Task LightQueryIsBoundedAndSaysSoWhenItIsCut() {
            // 4097 candidate rows with a bulk insert: the first 4096 in UUID order are kept and the cut is reported.
            await Execute(_local, @"SET SESSION cte_max_recursion_depth=100000;
                INSERT INTO prims(UUID,SceneGroupID,RegionUUID,Name,LinkNumber,ObjectFlags,PositionX,PositionY,PositionZ,GroupPositionX,GroupPositionY,GroupPositionZ,RotationX,RotationY,RotationZ,RotationW)
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < @count)
                SELECT CONCAT('00000000-0000-0000-0000-', LPAD(i, 12, '0')), CONCAT('00000000-0000-0000-0000-', LPAD(i, 12, '0')), @region, 'bulk', 1, 0, 0, 0, 0, 10, 10, 30, 0, 0, 0, 1 FROM n",
                ("count", Prim.MaxLightRows + 1), ("region", _localId.ToString()));
            await Execute(_local, @"INSERT INTO primshapes(UUID,ScaleX,ScaleY,ScaleZ,PCode,State,Texture,ExtraParams,PathCurve,PathBegin,PathEnd,PathScaleX,PathScaleY,PathShearX,PathShearY,PathSkew,PathRadiusOffset,PathRevolutions,PathTaperX,PathTaperY,PathTwist,PathTwistBegin,ProfileCurve,ProfileBegin,ProfileEnd,ProfileHollow)
                SELECT UUID,0.5,0.5,0.5,9,0,NULL,@extra,16,0,0,100,100,0,0,0,0,0,0,0,0,0,1,0,0,0 FROM prims WHERE Name='bulk'", ("extra", WhiteLamp));
            var region = new RDBMap(_config).GetRegionByUUID(_localId);
            var lights = await region.GetLightPrimsAsync();
            Assert.That(lights.Lights, Has.Count.EqualTo(Prim.MaxLightRows));
            Assert.That(lights.Truncated, Is.EqualTo(1));
            Assert.That(lights.Lights[^1].Id, Is.EqualTo(Guid.Parse("00000000-0000-0000-0000-" + Prim.MaxLightRows.ToString("D12"))));
        }

        [Test]
        public async Task LightQueryHonoursCancellationAndFailuresAndSkipsAnOrphanedChild() {
            Guid orphan = Lamp();
            await AddLamp(_local, _localId, orphan, Guid.NewGuid(), 2, 0.5, WhiteLamp, child: true);
            var map = new RDBMap(_config);
            var skipped = await map.GetRegionByUUID(_localId).GetLightPrimsAsync();
            Assert.That(skipped.Lights.Select(l => l.Id), Does.Not.Contain(orphan));
            Assert.That(map.CanAuthorizeCleanup, Is.True);

            map = new RDBMap(_config);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await map.GetRegionByUUID(_localId).GetLightPrimsAsync(cancelled.Token));
            Assert.That(map.CanAuthorizeCleanup, Is.False);

            map = new RDBMap(_config);
            await Execute(_local, "ALTER TABLE primshapes RENAME COLUMN ExtraParams TO unavailable_extra");
            try { await Assert.ThrowsAsync<DatabaseException>(async () => await map.GetRegionByUUID(_localId).GetLightPrimsAsync()); }
            finally { await Execute(_local, "ALTER TABLE primshapes RENAME COLUMN unavailable_extra TO ExtraParams"); }
            Assert.That(map.CanAuthorizeCleanup, Is.False);
        }

        [Test]
        public async Task LightQueryReadsAProjectorsOwnRotationAndScaleAndAChildKeepsItsRootsRotationApart() {
            // ADR 0047: a projector's blob holds the light parameter and the light image, so the byte pattern still finds it; its frustum needs
            // the prim's own rotation and scale, which are read for every row.
            byte[] projector = ExtraParamsLightImageTests.ProjectorBlob(ExtraParamsLightImageTests.Quadrants, 1.2f, 3f, 0.5f);
            Guid root = Lamp(), child = Lamp(), point = Lamp(), imageOnly = Lamp(), nullRotation = Lamp();
            await AddLamp(_local, _localId, root, root, 1, 2, projector);
            await AddLamp(_local, _localId, child, root, 2, 0.5, projector, child: true);
            await AddLamp(_local, _localId, point, point, 1, 0.5, WhiteLamp);
            // A light image without a light parameter is no light, and the query does not even return it.
            await AddLamp(_local, _localId, imageOnly, imageOnly, 1, 0.5,
                ExtraParamsLightTests.Blob((0x40, ExtraParamsLightImageTests.ImageValue(ExtraParamsLightImageTests.Quadrants, 1f, 0f, 0f))));
            // prims.Rotation* are nullable in the schema: a NULL leaves a point light readable and its rotation unknown.
            await AddLamp(_local, _localId, nullRotation, nullRotation, 1, 0.5, WhiteLamp);
            await Execute(_local, "UPDATE prims SET RotationX=NULL WHERE UUID=@id", ("id", nullRotation.ToString()));
            await Execute(_local, "UPDATE primshapes SET ScaleX=4, ScaleY=2, ScaleZ=0.25 WHERE UUID=@id", ("id", root.ToString()));

            var lights = (await new RDBMap(_config).GetRegionByUUID(_localId).GetLightPrimsAsync()).Lights;
            Assert.That(lights.Select(l => l.Id), Is.EquivalentTo(new[] { root, child, point, nullRotation }));
            var rootLight = lights.Single(l => l.Id == root);
            Assert.That(rootLight.ExtraParams, Is.EqualTo(projector));
            Assert.That(rootLight.Scale, Is.EqualTo(new Vector3(4, 2, 0.25f)));
            Assert.That(rootLight.Rotation.Value.Z, Is.EqualTo((float)Math.Sin(Math.PI / 4)).Within(1e-6));
            Assert.That(rootLight.Rotation.Value.W, Is.EqualTo((float)Math.Cos(Math.PI / 4)).Within(1e-6));
            Assert.That(rootLight.RootRotation, Is.Null);
            var childLight = lights.Single(l => l.Id == child);
            Assert.That(childLight.Scale, Is.EqualTo(new Vector3(0.5f, 0.5f, 0.5f)));
            Assert.That(childLight.Rotation.Value.Z, Is.EqualTo((float)Math.Sin(Math.PI / 8)).Within(1e-6), "the child's own rotation");
            Assert.That(childLight.RootRotation.Value.Z, Is.EqualTo((float)Math.Sin(Math.PI / 4)).Within(1e-6), "the root's, joined from its row");
            Assert.That(lights.Single(l => l.Id == nullRotation).Rotation, Is.Null);
            Assert.That(lights.Single(l => l.Id == point).Rotation, Is.Not.Null);

            // The renderer turns them into one point light each for the lamp and the NULL-rotation row, and two projectors: the root yawed 90
            // degrees and the child yawed 90 + 45 degrees about z, both pointing straight down.
            var scene = OBBRenderer.SceneLightsOf(lights, 10_000, default).ToArray();
            Assert.That(scene, Has.Length.EqualTo(4));
            Assert.That(scene.Count(l => l.Projector != null), Is.EqualTo(2));
            var rootFrustum = scene.Single(l => l.Projector != null && Math.Abs(l.X - 100) < 1e-3 && Math.Abs(l.Y - 120) < 1e-3).Projector;
            Assert.That(rootFrustum.Forward.Near(new Vec3(0, 0, -1), 1e-6));
            Assert.That(rootFrustum.Right.Near(new Vec3(0, 1, 0), 1e-6));
            Assert.That(rootFrustum.Aspect, Is.EqualTo(2).Within(1e-6));
            var childFrustum = scene.Single(l => l.Projector != null && l != scene.Single(s => s.Projector == rootFrustum)).Projector;
            double angle = 3 * Math.PI / 4;
            Assert.That(childFrustum.Right.Near(new Vec3(Math.Cos(angle), Math.Sin(angle), 0), 1e-6), $"{childFrustum.Right}");
        }

        [Test]
        public async Task ANightRenderOfARegionLitOnlyByATinyUntexturedPhantomLampLightsTheMapAndADisabledOneReadsNothingNew() {
            var flat = new byte[256 * 256 * 8];
            for (int i = 0; i < 256 * 256; ++i) BitConverter.TryWriteBytes(flat.AsSpan(i * 8), 30d);
            await SeedTerrain(_local, _localId, flat);
            Guid lamp = Lamp();
            // A 0.3 m, untextured, phantom lamp hovering at the centre: neither the geometry query nor the geometry pass can see it.
            await AddLamp(_local, _localId, lamp, lamp, 1, 0.3, ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 10, 0, 0.5f), flags: 0x400, gx: 128, gy: 128, altitude: 36);
            await Execute(_local, File.ReadAllText(Fixture("region-environment.sql")));
            try {
                await Execute(_local, "INSERT INTO region_environment(region_id,env_version,day_cycle,day_name,script_overrides) VALUES(@id,1,@cycle,'night',NULL)",
                    ("id", _localId.ToString()), ("cycle", Brief04("night-only.llsd")));
                var region = new RDBMap(_config).GetRegionByUUID(_localId);
                Assert.That(await region.GetPrimsAsync(), Is.Empty);

                await using var cache = new TextureCache((_, _) => Task.FromResult<InWorldz.Data.Assets.Stratus.StratusAsset>(null));
                var enabled = UnitTests.Rendering.Fixtures.Config(_output.FullName); enabled.Environment.Enabled = true;
                var disabled = UnitTests.Rendering.Fixtures.Config(_output.FullName);
                int enabledReads = 0, disabledReads = 0;
                var night = new OBBRenderer(enabled, cache) { LightSource = (r, ct) => { ++enabledReads; return r.GetLightPrimsAsync(ct); } };
                var off = new OBBRenderer(disabled, cache) { LightSource = (r, ct) => { ++disabledReads; return r.GetLightPrimsAsync(ct); } };
                using var withLight = new DirectBitmap(256, 256);
                using var plain = new DirectBitmap(256, 256);
                await night.RenderTileFromAsync(region, withLight);
                await off.RenderTileFromAsync(region, plain);
                Assert.That(enabledReads, Is.EqualTo(1));
                Assert.That(disabledReads, Is.Zero);

                // The same night with the lamp's row removed: only the lamp's light differs.
                await Execute(_local, "DELETE FROM primshapes WHERE UUID=@id; DELETE FROM prims WHERE UUID=@id", ("id", lamp.ToString()));
                using var dark = new DirectBitmap(256, 256);
                await night.RenderTileFromAsync(region, dark);
                Assert.That(enabledReads, Is.EqualTo(2));
                Assert.That(EnvironmentScene.Hash(withLight), Is.Not.EqualTo(EnvironmentScene.Hash(dark)));
                double Luma(SkiaSharp.SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
                Assert.That(Luma(withLight.Bitmap.GetPixel(128, 128)), Is.GreaterThan(Luma(dark.Bitmap.GetPixel(128, 128))));
            } finally { await DropEnvironmentTables(); }
        }
    }
}
