using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Plants;
using Anaximander.Tiles3D.Structures;
using Chattel.Stratus;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;
using UnitTests.Plants;
using Anaximander.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0091: what unlimited detail lifts and what it keeps, that standard detail is unchanged, and which regions a change of mode bakes again. The
/// standard stop lines are lowered where a real region would need minutes to reach them; unlimited detail never reads them as lines.
/// </summary>
[TestFixture, Category("Rendering")]
public class UnlimitedDetailTests {
    private const sbyte MeshAssetType = 49;
    private static readonly Guid RegionId = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f"), EastId = Guid.Parse("0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f");
    private static readonly Color4 Green = new(0f, 1f, 0f, 1f);
    private static readonly SKColor Ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
    /// <summary>Standard lines but for one, which a 16 m box passes at 0.25 m voxels (about 41,000 marching-cubes triangles) and not at 0.5 m.</summary>
    private static readonly StructureLimits Low = StructureLimits.Production with { SurfaceTriangles = 20_000 };
    /// <summary>A store's warnings but the one for a region it has never seen.</summary>
    private static bool IsProblem(string warning) => !warning.Contains("Could not find file");

    private static OBBRenderer Renderer(TextureCache cache, bool unlimited, int pixels = 256) {
        var config = Fixtures.Config(".", pixels);
        config.MapTileInfo.DetailLimits = unlimited ? "unlimited" : "standard";
        return new OBBRenderer(config, cache);
    }

    private static Prim Of(Prim prim, Guid region) { Fixtures.Set(prim, "RegionId", (Guid?)region); return prim; }

    /// <summary>Saddle z = 6 ix iy: every cell is non-planar, so exact collapse cannot reduce its 2 x cells² triangles.</summary>
    private static byte[] Saddle(int cells, int faces = 1) {
        int n = cells + 1, step = 65535 / cells;
        var points = new List<(int, int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy < n; ++iy) for (int ix = 0; ix < n; ++ix) points.Add((ix * step, iy * step, ix * iy % 60000));
        for (int iy = 0; iy < cells; ++iy)
            for (int ix = 0; ix < cells; ++ix) { int a = iy * n + ix; indices.AddRange([a, a + 1, a + n + 1, a, a + n + 1, a + n]); }
        return MeshTestAssets.Asset(Enumerable.Range(0, faces).Select(_ => (object)MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5])));
    }

    // ---- The 2D tile ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PrimsPastTheTriangleShareAndTheRasterBudgetAreDrawn() {
        var assets = new SculptRenderTests.Assets();
        var mesh = assets.Add(Saddle(64), MeshAssetType); // 8,192 triangles, the most the output budget allows
        // 36 of them, 294,912 triangles: over the assets' share of 131,072 and the rasterizer's whole budget of 262,144.
        var prims = Enumerable.Range(0, 36).Select(i => MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(22 + 42 * (i % 6), 22 + 42 * (i / 6), 40), new Vector3(40, 40, 4),
            entry: StructureBakeTests.Solid(Green))).ToArray();
        async Task<(int Drawn, long Triangles, int Omitted)> Render(bool unlimited) {
            await using var cache = new TextureCache(assets.Read);
            var renderer = Renderer(cache, unlimited, 1024);
            using var bitmap = new DirectBitmap(1024, 1024);
            await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap);
            int drawn = prims.Count(p => bitmap.Bitmap.GetPixel((int)(p.GroupPosition.Value.X * 4), 1024 - (int)(p.GroupPosition.Value.Y * 4)) == SKColors.Lime);
            return (drawn, renderer.LastAssetShare.Triangles, renderer.LastAssetShare.Omitted);
        }
        var standard = await Render(false);
        Assert.That((standard.Drawn, standard.Omitted), Is.EqualTo((16, 20)), "16 x 8,192 is the whole share");
        var unlimitedTile = await Render(true);
        Assert.That((unlimitedTile.Drawn, unlimitedTile.Omitted), Is.EqualTo((36, 0)));
        Assert.That(unlimitedTile.Triangles, Is.GreaterThan(SurfaceRasterizer.MaxTriangles));
    }

    [Test]
    public void TheRasterizersBudgetsStopNothing() {
        var standard = new SurfaceRasterizer(256, 256); var unlimited = new SurfaceRasterizer(256, 256, unlimited: true);
        var a = new Vector3(0, 0, 30); var b = new Vector3(256, 0, 30); var c = new Vector3(0, 256, 30);
        for (int i = 0; i < 4096; ++i) { standard.AddTriangle(a, b, c, SKColors.Red); unlimited.AddTriangle(a, b, c, SKColors.Red); }
        Assert.Throws<InvalidOperationException>(() => standard.AddTriangle(a, b, c, SKColors.Red), "the pixel-test budget");
        Assert.DoesNotThrow(() => unlimited.AddTriangle(a, b, c, SKColors.Red));
        Assert.That(unlimited.MemoryBytes, Is.GreaterThan(4096 * 100));
    }

    [Test]
    public void EveryTranslucentLayerIsCompositedWhateverTheirOrder() {
        SKColor Pixel(bool unlimited, IEnumerable<int> order) {
            var raster = new SurfaceRasterizer(16, 16, unlimited);
            foreach (int i in order) {
                var color = new SKColor((byte)(10 * i), (byte)(250 - 9 * i), 90, 60);
                float z = 30 + i;
                raster.AddTriangle(new Vector3(0, 0, z), new Vector3(256, 0, z), new Vector3(256, 256, z), color);
                raster.AddTriangle(new Vector3(0, 0, z), new Vector3(256, 256, z), new Vector3(0, 256, z), color);
            }
            using var bitmap = new DirectBitmap(16, 16);
            bitmap.Bitmap.Erase(SKColors.White);
            raster.Draw(Fixtures.Terrain(), bitmap, CancellationToken.None);
            return bitmap.Bitmap.GetPixel(5, 5);
        }
        // Within the 16 layers the two modes are the same picture; past them standard keeps the ground and unlimited goes on from it, bottom up.
        Assert.That(Pixel(true, Enumerable.Range(0, 16)), Is.EqualTo(Pixel(false, Enumerable.Range(0, 16))));
        Assert.That(Pixel(false, Enumerable.Range(0, 25)), Is.EqualTo(SKColors.White));
        int[] expected = [255, 255, 255];
        for (int i = 0; i < 25; ++i) {
            int[] layer = [10 * i, 250 - 9 * i, 90];
            for (int k = 0; k < 3; ++k) expected[k] = (layer[k] * 60 + expected[k] * 195 + 127) / 255;
        }
        var all = Pixel(true, Enumerable.Range(0, 25));
        Assert.That((all.Red, all.Green, all.Blue), Is.EqualTo(((byte)expected[0], (byte)expected[1], (byte)expected[2])));
        Assert.That(Pixel(true, Enumerable.Range(0, 25).OrderBy(i => i * 7 % 25)), Is.EqualTo(all));
    }

    // ---- Assets -----------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task AMeshOverTheOutputBudgetIsDrawnAndNeverStored() {
        var assets = new SculptRenderTests.Assets();
        var mesh = assets.Add(Saddle(90), MeshAssetType); // 16,200 triangles
        var prim = MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(128, 128, 40), new Vector3(60, 60, 4), entry: StructureBakeTests.Solid(Green));
        var folder = Directory.CreateTempSubdirectory("anax-unlimited-");
        try {
            var warnings = new List<string>();
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, warnings.Add);
            async Task<SKColor> Centre(bool unlimited) {
                await using var cache = new TextureCache(assets.Read) { MeshLimits = unlimited ? MeshLimits.Unlimited : MeshLimits.Default };
                using var scope = cache.BeginRegion(store, RegionId);
                using var bitmap = new DirectBitmap(256, 256);
                await Renderer(cache, unlimited).RenderAsync(Fixtures.Terrain(), Vector2.Zero, [prim], bitmap);
                scope.Commit();
                return bitmap.Bitmap.GetPixel(128, 128);
            }
            Assert.That(await Centre(false), Is.EqualTo(Ground), "standard omits it whole");
            Assert.That(await Centre(true), Is.EqualTo(SKColors.Lime));
            Assert.That(store.Load(RegionId, TextureCache.ProcessorVersion).Keys.Select(k => k.Kind), Has.None.EqualTo(ProcessedKinds.MeshGroup));
            Assert.That(await Centre(false), Is.EqualTo(Ground), "nothing the other mode kept reaches a standard tile");
            Assert.That(warnings.Where(IsProblem), Is.Empty);
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public async Task HostileAndMalformedMeshesAreStillRefused() {
        Assert.That(MeshLimits.Unlimited with { MaxOutputVertices = MeshLimits.Default.MaxOutputVertices, MaxOutputTriangles = MeshLimits.Default.MaxOutputTriangles },
            Is.EqualTo(MeshLimits.Default), "only the output budget differs");
        Assert.DoesNotThrow(() => MeshLimits.Unlimited.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (MeshLimits.Unlimited with { MaxOutputTriangles = MeshLimits.Default.MaxTotalTriangles + 1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (MeshLimits.Unlimited with { MaxInflatedBytes = MeshLimits.Default.MaxInflatedBytes + 1 }).Validate());
        var assets = new SculptRenderTests.Assets();
        var refused = new[] { "decompression-bomb", "huge-bounds-truncated-position", "invalid-index", "nan-domain", "negative-offset", "oversized-descriptor", "truncated-zlib", "unrecognized-encoding" }
            .Select(name => (name, assets.Add(MeshTestAssets.FixtureBytes(name + ".llmesh"), MeshAssetType).Id)).ToList();
        refused.Add(("nine faces", assets.Add(MeshTestAssets.Asset(Enumerable.Range(0, 9).Select(_ => (object)MeshTestAssets.Quad())), MeshAssetType).Id));
        refused.Add(("more triangles than the parser takes", assets.Add(Saddle(150, faces: 3), MeshAssetType).Id)); // 135,000 of at most 131,072
        await using var cache = new TextureCache(assets.Read) { MeshLimits = MeshLimits.Unlimited };
        foreach (var (name, id) in refused)
            foreach (int detail in new[] { 0, 3, MeshSimplifier.BakeDetail })
                Assert.That(await cache.GetMeshAsync(id, detail), Is.Null, $"{name} at detail {detail}");
        Assert.That(await cache.GetMeshAsync(assets.Add(Saddle(150, faces: 2), MeshAssetType).Id, 0), Is.Not.Null, "90,000 triangles are within the parser's bound");
    }

    [Test]
    public async Task ASculptIsBuiltOnTheViewersFinestGridAndNotStored() {
        var assets = new SculptRenderTests.Assets();
        var map = assets.Add("sculpts/sphere-32.jp2");
        await using var cache = new TextureCache(assets.Read);
        var geometry = new AssetGeometryCache((id, ct) => cache.GetSculptMapAsync(id, ct));
        var reference = new SculptReference(map.Id, SculptMesher.Sphere, false, false);
        var finest = await geometry.GetSculptAsync(reference, SculptMesher.FinestSides, CancellationToken.None);
        var stored = await geometry.GetSculptAsync(reference, SculptMesher.MaximumSides, CancellationToken.None);
        // A 32 x 32 map has 32 x 32 / 4 = 256 grid cells whatever the detail asks (the viewer's own rule), so both are 16 x 16 cells.
        Assert.That(finest.Triangles.Length, Is.EqualTo(stored.Triangles.Length));
        Assert.That(SculptMesher.GridSize(64, 64, SculptMesher.FinestSides), Is.EqualTo((33, 33)), "a full-size map takes all 32 sides");
        Assert.That(SculptMesher.GridSize(64, 64), Is.EqualTo((17, 17)));
        // A 6 m sculpt: 4 sides at its footprint in standard, every cell of its map in unlimited, and the region says it depends on the mode.
        var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(100, 100, 40), new Vector3(6, 6, 6), null, StructureBakeTests.Solid(Green));
        Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(map.Id, SculptMesher.Sphere));
        async Task<StructureSources> Emit(StructureLimits limits) =>
            await StructureBake.EmitAsync(Renderer(cache, limits.IsUnlimited), Fixtures.Terrain(), [prim], StructureBake.RegionVoxel, limits, CancellationToken.None);
        var coarse = await Emit(StructureLimits.Production); var fine = await Emit(StructureLimits.Unlimited);
        Assert.That(coarse.Triangles, Has.Count.LessThanOrEqualTo(32));
        Assert.That(fine.Triangles, Has.Count.EqualTo(finest.Triangles.Length));
        Assert.That((coarse.AnySculpt, fine.AnySculpt), Is.EqualTo((true, true)));
        var folder = Directory.CreateTempSubdirectory("anax-unlimited-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, message => { if (IsProblem(message)) Assert.Fail(message); });
            using (var scope = cache.BeginRegion(store, RegionId)) {
                using var bitmap = new DirectBitmap(256, 256);
                await Renderer(cache, true).RenderAsync(Fixtures.Terrain(), Vector2.Zero, [prim], bitmap);
                scope.Commit();
            }
            Assert.That(store.Load(RegionId, TextureCache.ProcessorVersion).Keys.Select(k => k.Kind), Has.None.EqualTo(ProcessedKinds.SculptGroup));
        }
        finally { folder.Delete(true); }
    }

    // ---- Lights, parcels and plants -----------------------------------------------------------------------------------------------

    [Test]
    public void EveryLightFrameAndShadowDirectionIsKept() {
        var offered = Enumerable.Range(0, 300).Select(i => new SceneLight(10 + i % 200, 20 + i * 7 % 200, 30, new Vec3(1, 1, 1), 1 + i % 20 * 0.95, 0.5)).ToList();
        var capped = SceneLights.Create(offered); var all = SceneLights.Create(offered, unlimited: true);
        Assert.That((capped.Count, all.Count, all.Dropped), Is.EqualTo((SceneLights.MaxLights, 300, 0)));
        Assert.That((capped.PassedCap, all.PassedCap), Is.EqualTo((true, true)));
        Assert.That(SceneLights.Create(offered.Take(128)).PassedCap, Is.False);
        Assert.That(all.WithProjectorTextures(_ => null).PassedCap, Is.True);

        var claims = Enumerable.Range(0, 40).Select(i => new ParcelClaim(new Guid(i + 1, 0, 0, new byte[8]), ParcelFieldTests.Bitmap((x, _) => x == i),
            () => TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(10 + i, 0) }))).ToArray();
        var warnings = new List<string>();
        var field = EnvironmentField.Build(EnvironmentFrame.Default, claims, warnings.Add, unlimited: true);
        Assert.That((field.Frames.Count, field.PassedCap), Is.EqualTo((41, true)));
        Assert.That(field.ShadowDirections, Has.Count.GreaterThan(EnvironmentField.MaxShadowDirections));
        Assert.That(Enumerable.Range(0, 41).Select(field.ShadowGroupOf), Has.All.GreaterThanOrEqualTo(0));
        Assert.That(warnings, Is.Empty);
        Assert.That(EnvironmentField.Build(EnvironmentFrame.Default, claims, null).PassedCap, Is.True);
        Assert.That(EnvironmentField.Build(EnvironmentFrame.Default, claims[..3], null).PassedCap, Is.False);
    }

    [Test]
    public void PlantsHaveNoShareAndTheirRegionsKeepTheirKey() {
        var standard = Renderer(null, false); var unlimited = Renderer(null, true);
        Assert.That((standard.PlantTriangleShare, standard.GrassTriangleShare, standard.PlantPixelShare, standard.GrassPixelShare, standard.AssetTriangleShare),
            Is.EqualTo((65_536, 32_768, 67_108_864L, 33_554_432L, 131_072)), "the standard budgets");
        Assert.That((unlimited.PlantTriangleShare, unlimited.GrassTriangleShare, unlimited.PlantPixelShare, unlimited.GrassPixelShare, unlimited.ProjectorShadowTriangles),
            Is.EqualTo((int.MaxValue, int.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue)));
        var prims = new[] { Of(PlantFixtures.Tree(100, 100, 20), RegionId) };
        string Key(OBBRenderer renderer) => new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(1)).DrapeKey(RegionId, 3, 4, Fixtures.Terrain(), prims, new Vector2(3, 4), null, []);
        Assert.That(Key(unlimited), Is.EqualTo(Key(standard)));
        // A parent keeps every plant tall enough for its zoom, not the tallest 4,096 (here 5).
        var content = new PlantContent { Lod = 0 };
        var group = content.GroupFor(PlantKind.Tree, 3, PlantLook.Of([new TextureMip(1, 1, [90, 120, 60, 255])], null, 128));
        for (int i = 0; i < 9; ++i) group.Instances.Add(new PlantInstance(new Vector3(20 * i, 50, 20), Quaternion.Identity, new Vector3(1, 1, 1) * (4 + i)));
        Assert.That(PlantContent.Compose([(content, 0, 0)], 2, 5).InstanceCount, Is.EqualTo(5));
        Assert.That(PlantContent.Compose([(content, 0, 0)], 2, int.MaxValue).InstanceCount, Is.EqualTo(9));
    }

    // ---- The 3D bake --------------------------------------------------------------------------------------------------------------

    private static Task<RegionStructure> Bake(RegionStructureBaker baker, IReadOnlyList<Prim> prims, Guid? region = null, int x = 0, Func<string, bool> published = null) =>
        baker.BakeAsync(region ?? RegionId, x, 0, Fixtures.Terrain((_, _) => 20), prims, published ?? (_ => false), CancellationToken.None);

    [Test]
    public async Task ARegionThatStandardCoarsensIsBakedAtAQuarterMetreAndMeetsItsNeighbour() {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        // A 16 m tower, which passes the lowered lines, and a wall across the edge into the eastern neighbour, which sees both 256 m further west.
        Prim[] Prims(float offset) => [
            Of(StructureBakeTests.Box(new Vector3(100 + offset, 100, 28), new Vector3(16, 16, 16)), RegionId),
            Of(StructureBakeTests.Box(new Vector3(256 + offset, 150, 25), new Vector3(20, 5.3f, 9.7f), Green, Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f)), RegionId)];
        var standard = await Bake(new RegionStructureBaker(Renderer(cache, false), null, TimeSpan.FromMinutes(5), Low), Prims(0));
        Assert.That(standard.Mesh.Error, Is.GreaterThan(0), "coarsened");
        var unlimited = new RegionStructureBaker(Renderer(cache, true), null, TimeSpan.FromMinutes(5), Low);
        var west = await Bake(unlimited, Prims(0));
        Assert.That(west.Mesh.Error, Is.Zero, "its own voxel");
        var expected = await Bake(new RegionStructureBaker(Renderer(cache, false), null, TimeSpan.FromMinutes(5)), Prims(0));
        Assert.That(Glb.WriteStructure(west.Mesh), Is.EqualTo(Glb.WriteStructure(expected.Mesh)), "the bytes of the standard bake where its lines are out of reach");
        var east = await Bake(unlimited, Prims(-256), EastId, 1);
        var rim = StructureTextureTests.RimVertices(west.Mesh, 256);
        Assert.That(rim, Is.Not.Empty);
        Assert.That(StructureTextureTests.RimVertices(east.Mesh, 0), Is.EqualTo(rim), "the two regions share their edge bit for bit");
        Assert.That(StructureTextureTests.RimVertices(standard.Mesh, 256), Is.Not.EqualTo(rim));
    }

    [Test]
    public void StandardLinesAndKeysAreWhatTheyWere() {
        var p = StructureLimits.Production;
        Assert.That((p.EmittedTriangles, p.MixedBricks, p.FloodStack, p.KeptSamples, p.SurfaceTriangles, p.GridBytes, p.AtlasTexels),
            Is.EqualTo((2_097_152, 131_072, 134_217_728, 4_194_304, 3_019_898, 67_108_864L, 8_388_608L)));
        Assert.That((p.OccupancyPoints, p.HeightAboveGround, p.ParentClusters, p.IsUnlimited), Is.EqualTo((67_108_864d, 1024d, 2_097_152, false)));
        var u = StructureLimits.Unlimited;
        Assert.That((u.GridBytes, u.AtlasTexels, u.BudgetBytes, u.OccupancyPoints), Is.EqualTo((long.MaxValue, long.MaxValue, long.MaxValue, double.PositiveInfinity)));
        // Pinned from the build before ADR 0091 (aaaf59e): a region is not baked again for having been given a mode.
        var prims = new[] { StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)) };
        Assert.That(RegionStructureBaker.StructuresKey(RegionId, 3, 4, Fixtures.Terrain((_, _) => 20), prims), Is.EqualTo(PinnedKey));
    }
    private const string PinnedKey = "c507fabfda0f6d293401c0497dbaea6fce44d968027371acb20f2346bb90b66c";

    [Test]
    public async Task AParentKeepsItsOwnCellAndEachModeMakesItsParentsAgain() {
        // 16 m of wall triangles at 0.25 m: the lowered budget clusters them coarser than the zoom's 0.5 m.
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var region = await Bake(new RegionStructureBaker(Renderer(cache, true), null, TimeSpan.FromMinutes(5)),
            Enumerable.Range(0, 5).Select(i => StructureBakeTests.Box(new Vector3(40 + 30 * i, 100, 28), new Vector3(9, 9, 16), null, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f))).ToArray());
        var part = new StructureBake.ParentPart(region.Mesh, 0, 0);
        var low = StructureLimits.For(region.Mesh.Bytes() + (1 << 20));
        Assert.That(StructureBake.BakeParent([part], 2, low, CancellationToken.None).Cell, Is.GreaterThan(0.5));
        var fine = StructureBake.BakeParent([part], 2, StructureLimits.Unlimited, CancellationToken.None);
        Assert.That((fine.Cell, fine.Passed, fine.Mesh.Error), Is.EqualTo((0.5, (string)null, 0d)));
        byte[] bytes = Glb.WriteStructure(fine.Mesh);
        Assert.That(bytes, Is.EqualTo(Glb.WriteStructure(StructureBake.BakeParent([part], 2, CancellationToken.None))));
        Assert.That(Glb.WriteStructure(StructureBake.BakeParent([part], 2, StructureLimits.Unlimited with { PackedClusters = 64 }, CancellationToken.None).Mesh), Is.EqualTo(bytes),
            "triangles keyed apart give the same mesh");

        var folder = Directory.CreateTempSubdirectory("anax-unlimited-");
        try {
            int baked = 0;
            var gate = new MemoryGate(() => 1L << 40);
            void Publish(bool unlimited, bool staged = false) {
                var output = new RegionTilesetOutput(folder.FullName, 2, 16) {
                    ParentLimits = unlimited ? StructureLimits.Unlimited : low, Memory = unlimited ? gate : null, BeforeParentBake = (_, _) => ++baked };
                if (staged) {
                    using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
                    output.StageRegion(0, 0, Fixtures.Terrain((_, _) => 20), drape, region, CancellationToken.None);
                }
                output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
                Assert.That(output.Current[new NodeKey(2, 0, 0)].StructureError, unlimited ? Is.Zero : Is.GreaterThan(0));
                string index = File.ReadAllText(Path.Combine(folder.FullName, "3d", "tileset.json"));
                Assert.That(index.Contains(Tileset.UnlimitedVersion), Is.EqualTo(unlimited));
                Assert.That(index, Does.Contain(Tileset.Version));
            }
            Publish(false, staged: true); Assert.That(baked, Is.EqualTo(1));
            Publish(false); Assert.That(baked, Is.EqualTo(1), "unchanged");
            Publish(true); Assert.That(baked, Is.EqualTo(2), "the coarsened parent is made again");
            Publish(true); Assert.That(baked, Is.EqualTo(2));
            Publish(false); Assert.That(baked, Is.EqualTo(3), "and again on the way back");
            Assert.That(gate.State, Is.EqualTo((0L, 0)));
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public void TheFloodIsTheSameWhenItKeepsBrickAndPlaceApart() {
        VoxelGrid Grid(int packed) {
            var random = new Random(3);
            var grid = new VoxelGrid(1, 0, 0, 48, 48, 0, 48, Enumerable.Repeat(3.0, 48 * 48).ToArray(), 1000, CancellationToken.None) { PackedSlots = packed };
            for (int i = 0; i < 20_000; ++i) grid.MarkOccupied(random.Next(2, 46), random.Next(2, 46), random.Next(2, 46));
            grid.Flood(CancellationToken.None);
            return grid;
        }
        var packed = Grid(1 << 19); var apart = Grid(0);
        Assert.That(apart.PeakFloodStack, Is.EqualTo(packed.PeakFloodStack).And.GreaterThan(4096), "past the first growth of both arrays");
        for (int z = 0; z < 48; ++z) for (int y = 0; y < 48; ++y) for (int x = 0; x < 48; ++x)
            if (packed.IsExterior(x, y, z) != apart.IsExterior(x, y, z)) Assert.Fail($"({x},{y},{z}) differs");
    }

    // ---- Time and memory ----------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ABakeHasNoDeadlineButStopsWhenItIsCancelled() {
        var texture = Guid.NewGuid();
        var prims = new[] { ShapeRenderTests.Prim(PrimShape.Box, new Vector3(100, 100, 24), new Vector3(6, 6, 8), entry: StructureBakeTests.Solid(Green, texture)) };
        var asset = TextureDecodeTests.Asset("textures/solid-gray84.jp2");
        await using var cache = new TextureCache(async (id, ct) => { await Task.Delay(400, ct); return id == texture ? asset : null; });
        var deadline = TimeSpan.FromMilliseconds(50);
        await Assert.ThrowsAsync<TimeoutException>(() => Bake(new RegionStructureBaker(Renderer(cache, false), null, deadline), prims));
        var baker = new RegionStructureBaker(Renderer(cache, true), null, deadline);
        using (var cancel = new CancellationTokenSource(50))
            await Assert.CatchAsync<OperationCanceledException>(() => baker.BakeAsync(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), prims, _ => false, cancel.Token));
        Assert.That((await Bake(baker, prims)).Mesh, Is.Not.Null);
    }

    [Test]
    public async Task ABakeWaitsForMemoryOthersHoldAndRunsAloneWhateverItNeeds() {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var warnings = new List<string>();
        var gate = new MemoryGate(() => 64L << 20, warn: warnings.Add); // 64 MiB: less than any bake's estimate
        var baker = new RegionStructureBaker(Renderer(cache, true), null, TimeSpan.FromMinutes(5)) { Memory = gate };
        Prim[] prims = [StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8))];
        var other = gate.Open("another render");
        await other.ReserveAsync(48L << 20, CancellationToken.None);
        var bake = Task.Run(() => Bake(baker, prims));
        for (int i = 0; i < 1000 && gate.State.Waiting == 0; ++i) await Task.Delay(10);
        Assert.That(gate.State.Waiting, Is.EqualTo(1), "it waits beside the other render");
        Assert.That(bake.IsCompleted, Is.False);
        other.Dispose();
        var structure = await bake.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.That(structure.Mesh.Error, Is.Zero, "alone, and at full detail");
        Assert.That(warnings, Has.Count.EqualTo(1).And.Some.Contains(RegionId.ToString()));
        Assert.That(gate.State, Is.EqualTo((0L, 0)), "the memory is given back");
        // A cancelled bake gives it back too.
        using var cancel = new CancellationTokenSource();
        var holding = gate.Open("another render");
        await holding.ReserveAsync(48L << 20, CancellationToken.None);
        var stopped = Task.Run(() => baker.BakeAsync(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), prims, _ => false, cancel.Token));
        for (int i = 0; i < 1000 && gate.State.Waiting == 0; ++i) await Task.Delay(10);
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await stopped.WaitAsync(TimeSpan.FromSeconds(60)));
        holding.Dispose();
        Assert.That(gate.State, Is.EqualTo((0L, 0)));
    }

    [Test]
    public async Task TheEstimateCoversWhatABakeCountsAndTheCountsTellWhichLinesItPassed() {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        Prim[] prims = [.. Enumerable.Range(0, 8).Select(i => StructureBakeTests.Box(new Vector3(20 + 7 * i, 100, 40), new Vector3(0.02f, 20, 20), null,
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.6f)))]; // thin sheets on a slope: the most surface a source gives
        var limits = StructureLimits.Unlimited;
        var sources = await StructureBake.EmitAsync(Renderer(cache, true), Fixtures.Terrain((_, _) => 20), prims, StructureBake.RegionVoxel, limits, CancellationToken.None);
        var estimate = BakeCounts.Estimate(sources.Triangles.Count, sources.OccupancyPoints, BakeCounts.EstimateGridBytes(sources.Triangles, 20, StructureBake.RegionVoxel, limits));
        var counts = new BakeCounts { Sources = sources.Triangles.Count, OccupancyPoints = sources.OccupancyPoints };
        var geometry = StructureBake.Geometry(sources.Triangles, (_, _) => 20, 0, 0, StructureBake.AllNeighbours, limits, CancellationToken.None, counts: counts);
        Assert.That(geometry, Is.Not.Null);
        Assert.That((counts.GridBytes > 0, counts.MixedBricks > 0, counts.FloodStack > 0, counts.KeptSamples > 0, counts.SurfaceTriangles > 0), Is.EqualTo((true, true, true, true, true)));
        Assert.That(estimate.GridBytes, Is.GreaterThanOrEqualTo(counts.GridBytes));
        Assert.That(estimate.SurfaceTriangles, Is.GreaterThanOrEqualTo(counts.SurfaceTriangles));
        Assert.That(estimate.PeakBytes(), Is.GreaterThanOrEqualTo(counts.PeakBytes()));
        Assert.That(counts.HeightReach, Is.EqualTo(28.25).Within(0.1), "the sheets' tops over the ground");
        Assert.That((counts.Passes(StructureLimits.Production), counts.Passes(Low), counts.Passes(limits)), Is.EqualTo((false, true, false)));
    }

    // ---- Reuse when the setting changes ----------------------------------------------------------------------------------------------

    [Test]
    public async Task ChangingTheModeBakesOnlyTheRegionsALimitTouches() {
        var folder = Directory.CreateTempSubdirectory("anax-unlimited-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, message => Assert.Fail(message));
            var assets = new SculptRenderTests.Assets();
            var map = assets.Add("sculpts/sphere-32.jp2");
            await using var cache = new TextureCache(assets.Read);
            var standard = new RegionStructureBaker(Renderer(cache, false), store, TimeSpan.FromMinutes(5), Low);
            var unlimited = new RegionStructureBaker(Renderer(cache, true), store, TimeSpan.FromMinutes(5), Low);
            var published = new HashSet<string>();
            // Bakes or reuses as a run in that mode does; whether it baked.
            async Task<bool> Run(RegionStructureBaker baker, Guid region, IReadOnlyList<Prim> prims) {
                var structure = await Bake(baker, prims, region, published: published.Contains);
                if (structure.Reused) return false;
                string name = Tileset.StructureNameFor(new NodeKey(1, 0, 0), Glb.WriteStructure(structure.Mesh));
                published.Add(name);
                structure.Record(null, name, CancellationToken.None);
                return true;
            }
            // A region no limit touches: one record serves both modes, whichever wrote it.
            Prim[] small = [StructureBakeTests.Box(new Vector3(100, 100, 22), new Vector3(3, 3, 3))];
            Assert.That(await Run(standard, RegionId, small), Is.True);
            string key = store.LoadStructureRecord(RegionId).Key;
            Assert.That(store.LoadStructureRecord(RegionId).LimitFree, Is.True);
            Assert.That((await Run(unlimited, RegionId, small), await Run(standard, RegionId, small)), Is.EqualTo((false, false)));
            var fresh = Guid.NewGuid();
            Assert.That(await Run(unlimited, fresh, small), Is.True);
            Assert.That((await Run(standard, fresh, small), await Run(unlimited, fresh, small)), Is.EqualTo((false, false)));
            // A region standard coarsens is baked again by each mode after the other, and reused within one.
            Prim[] large = [StructureBakeTests.Box(new Vector3(100, 100, 28), new Vector3(16, 16, 16))];
            Assert.That((await Run(standard, EastId, large), await Run(standard, EastId, large)), Is.EqualTo((true, false)));
            Assert.That(store.LoadStructureRecord(EastId).LimitFree, Is.False);
            Assert.That((await Run(unlimited, EastId, large), await Run(unlimited, EastId, large)), Is.EqualTo((true, false)));
            Assert.That(store.LoadStructureRecord(EastId).Key, Is.EqualTo(RegionStructureBaker.UnlimitedKey(RegionStructureBaker.StructuresKey(EastId, 0, 0, Fixtures.Terrain((_, _) => 20), large))));
            Assert.That(await Run(standard, EastId, large), Is.True);
            // A sculpt's grid depends on the mode, so its region does.
            var sculpt = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(100, 100, 24), new Vector3(3, 3, 3), null, StructureBakeTests.Solid(Green));
            Fixtures.Set(sculpt, "ExtraParams", SculptRenderTests.BuildExtraParams(map.Id, SculptMesher.Sphere));
            var third = Guid.NewGuid();
            Assert.That((await Run(standard, third, [sculpt]), await Run(unlimited, third, [sculpt]), await Run(standard, third, [sculpt])), Is.EqualTo((true, true, true)));
            // A record of an earlier build does not say whether a limit touched its region: standard reuses it, unlimited bakes once.
            string file = Path.Combine(folder.FullName, $"{RegionId:D}.structure3d"), text = File.ReadAllText(file);
            Assert.That(text, Does.StartWith("anaximander-structure3d 4 limit-free\n"));
            File.WriteAllText(file, text.Replace(" limit-free", ""));
            Assert.That((store.LoadStructureRecord(RegionId).Key, store.LoadStructureRecord(RegionId).LimitFree), Is.EqualTo((key, false)));
            Assert.That(await Run(standard, RegionId, small), Is.False);
            Assert.That((await Run(unlimited, RegionId, small), await Run(standard, RegionId, small)), Is.EqualTo((true, false)));
        }
        finally { folder.Delete(true); }
    }
}
