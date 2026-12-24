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
/// ADR 0091 and 0093: what a cell size lifts and what it keeps, that auto is unchanged, that a size is exact and its neighbours meet, what round prims and textures
/// take from it, and which regions a change of the setting bakes again. The standard stop lines are lowered where a real region would need minutes to reach
/// them; a bake at a size never reads them as lines.
/// </summary>
[TestFixture, Category("Rendering")]
public class DetailCellTests {
    private const sbyte MeshAssetType = 49;
    private static readonly Guid RegionId = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f"), EastId = Guid.Parse("0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f");
    private static readonly Color4 Green = new(0f, 1f, 0f, 1f);
    private static readonly SKColor Ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
    /// <summary>Standard lines but for one, which a 16 m box passes at 0.25 m voxels (about 41,000 marching-cubes triangles) and not at 0.5 m.</summary>
    private static readonly StructureLimits Low = StructureLimits.Production with { SurfaceTriangles = 20_000 };
    /// <summary>A store's warnings but the one for a region it has never seen.</summary>
    private static bool IsProblem(string warning) => !warning.Contains("Could not find file");

    private static OBBRenderer Renderer(TextureCache cache, string cell, int pixels = 256) {
        var config = Fixtures.Config(".", pixels);
        config.MapTileInfo.DetailCellSize = cell;
        return new OBBRenderer(config, cache);
    }
    private static OBBRenderer Renderer(TextureCache cache, bool lifted, int pixels = 256) => Renderer(cache, lifted ? "0.25" : "auto", pixels);
    private static DetailCell Cell(string text) => DetailCell.TryParse(text, out var cell) ? cell : throw new ArgumentException(text);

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
        var folder = Directory.CreateTempSubdirectory("anax-detail-cell-");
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
        Assert.That((coarse.DependsOnCell, fine.DependsOnCell), Is.EqualTo((true, true)));
        Assert.That((SculptMesher.SidesForCell(new Vector3(6, 2, 2), 4), SculptMesher.SidesForCell(new Vector3(6, 2, 2), 8)), Is.EqualTo((32, 8)), "a sculpt within one cell needs no more");
        var folder = Directory.CreateTempSubdirectory("anax-detail-cell-");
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
        // Pinned since the build before ADR 0091 (8675a24e), at BakeVersion 14 since the amendment of ADR 0097 of 2026-12-23 and LightingVersion 3 since ADR 0099: a region is not baked again for having been given a mode.
        var prims = new[] { StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)) };
        Assert.That(RegionStructureBaker.StructuresKey(RegionId, 3, 4, Fixtures.Terrain((_, _) => 20), prims), Is.EqualTo(PinnedKey));
    }
    private const string PinnedKey = "3a5d16b697b027b12297fe4effa4e43eeb4569e29065582ec0638ddf3b049111";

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

        var folder = Directory.CreateTempSubdirectory("anax-detail-cell-");
        try {
            int baked = 0;
            var gate = new MemoryGate(() => 1L << 40);
            void Publish(bool unlimited, bool staged = false) {
                var output = new RegionTilesetOutput(folder.FullName, 2, 16) {
                    ParentLimits = unlimited ? StructureLimits.Unlimited : low, Detail = Cell(unlimited ? "0.25" : "auto"), Memory = unlimited ? gate : null, BeforeParentBake = (_, _) => ++baked };
                if (staged) {
                    using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
                    output.StageRegion(0, 0, Fixtures.Terrain((_, _) => 20), drape, region, CancellationToken.None);
                }
                output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
                Assert.That(output.Current[new NodeKey(2, 0, 0)].StructureError, unlimited ? Is.Zero : Is.GreaterThan(0));
                string index = File.ReadAllText(Path.Combine(folder.FullName, "3d", "tileset.json"));
                Assert.That(index.Contains(Tileset.VersionFor(Cell("0.25"))), Is.EqualTo(unlimited));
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
    public async Task ChangingBetweenAutoAndAQuarterMetreBakesOnlyWhatDiffers() {
        var folder = Directory.CreateTempSubdirectory("anax-detail-cell-");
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
            // One box in one colour, which no limit touches: one record serves auto and 0.25, whichever wrote it.
            Prim[] small = [StructureBakeTests.Box(new Vector3(100, 100, 22), new Vector3(3, 3, 3))];
            Assert.That(await Run(standard, RegionId, small), Is.True);
            string key = store.LoadStructureRecord(RegionId).Key;
            Assert.That(store.LoadStructureRecord(RegionId).Cells, Is.EqualTo("auto,0.25"));
            Assert.That((await Run(unlimited, RegionId, small), await Run(standard, RegionId, small)), Is.EqualTo((false, false)));
            var fresh = Guid.NewGuid();
            Assert.That(await Run(unlimited, fresh, small), Is.True);
            Assert.That((await Run(standard, fresh, small), await Run(unlimited, fresh, small)), Is.EqualTo((false, false)));
            // A region standard coarsens is baked again by each mode after the other, and reused within one.
            Prim[] large = [StructureBakeTests.Box(new Vector3(100, 100, 28), new Vector3(16, 16, 16))];
            Assert.That((await Run(standard, EastId, large), await Run(standard, EastId, large)), Is.EqualTo((true, false)));
            Assert.That(store.LoadStructureRecord(EastId).Cells, Is.EqualTo("auto"));
            Assert.That((await Run(unlimited, EastId, large), await Run(unlimited, EastId, large)), Is.EqualTo((true, false)));
            Assert.That(store.LoadStructureRecord(EastId).Key, Is.EqualTo(RegionStructureBaker.CellKey(RegionStructureBaker.StructuresKey(EastId, 0, 0, Fixtures.Terrain((_, _) => 20), large), Cell("0.25"))));
            Assert.That(store.LoadStructureRecord(EastId).Cells, Is.EqualTo("0.25"), "the record names the size it was baked at");
            Assert.That(await Run(standard, EastId, large), Is.True);
            // A sculpt's grid depends on the mode, so its region does.
            var sculpt = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(100, 100, 24), new Vector3(3, 3, 3), null, StructureBakeTests.Solid(Green));
            Fixtures.Set(sculpt, "ExtraParams", SculptRenderTests.BuildExtraParams(map.Id, SculptMesher.Sphere));
            var third = Guid.NewGuid();
            Assert.That((await Run(standard, third, [sculpt]), await Run(unlimited, third, [sculpt]), await Run(standard, third, [sculpt])), Is.EqualTo((true, true, true)));
            // An earlier build's record, with or without the mark the unreleased "unlimited" wrote, holds for auto alone: a size bakes its region once.
            string file = Path.Combine(folder.FullName, $"{RegionId:D}.structure3d"), text = File.ReadAllText(file);
            Assert.That(text, Does.StartWith("anaximander-structure3d 4 cells auto,0.25\n"));
            foreach (string mark in new[] { "", " limit-free" }) {
                File.WriteAllText(file, text.Replace(" cells auto,0.25", mark));
                Assert.That((store.LoadStructureRecord(RegionId).Key, store.LoadStructureRecord(RegionId).Cells), Is.EqualTo((key, "auto")));
                Assert.That(await Run(standard, RegionId, small), Is.False);
                Assert.That((await Run(unlimited, RegionId, small), await Run(standard, RegionId, small)), Is.EqualTo((true, false)));
            }
            // What "unlimited" baked past a limit has a key no size computes.
            store.CommitStructureRecord(RegionId, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("anaximander-unlimited-detail 1\n" + key))), null);
            Assert.That(await Run(unlimited, RegionId, small), Is.True);
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public async Task EachSizeHasItsOwnBakeAndARegionWithoutPrimsServesThemAll() {
        var folder = Directory.CreateTempSubdirectory("anax-detail-cell-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, message => Assert.Fail(message));
            var assets = new SculptRenderTests.Assets();
            var picture = assets.Add(Squares(64, 64), 19).Id;
            await using var cache = new TextureCache(assets.Read);
            var published = new HashSet<string>();
            async Task<bool> Run(string cell, Guid region, IReadOnlyList<Prim> prims) {
                var structure = await Bake(new RegionStructureBaker(Renderer(cache, cell), store, TimeSpan.FromMinutes(5)), prims, region, published: published.Contains);
                if (structure.Reused) return false;
                string name = structure.Mesh == null ? null : Tileset.StructureNameFor(new NodeKey(1, 0, 0), Glb.WriteStructure(structure.Mesh));
                if (name != null) published.Add(name);
                structure.Record(null, name, CancellationToken.None);
                return true;
            }
            Prim[] box = [StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(9, 9, 8))];
            var baked = new List<bool>();
            foreach (string cell in new[] { "auto", "0.25", "0.5", "0.5", "1", "0.5", "auto" }) baked.Add(await Run(cell, RegionId, box));
            Assert.That(baked, Is.EqualTo(new[] { true, false, true, false, true, true, true }));
            // Nothing to bake: any size's record is everyone's.
            Assert.That((await Run("8", EastId, []), await Run("auto", EastId, []), await Run("0.5", EastId, []), await Run("8", EastId, [])), Is.EqualTo((true, false, false, false)));
            Assert.That(store.LoadStructureRecord(EastId).Cells, Is.EqualTo("any"));
            // A neighbour's prim 20 m off is an input of the largest sizes only, whose bands reach that far.
            Prim[] far = [Of(StructureBakeTests.Box(new Vector3(280, 100, 24), new Vector3(2, 2, 2)), EastId)];
            var third = Guid.NewGuid();
            Assert.That((await Run("auto", third, far), await Run("1", third, far), await Run("8", third, far)), Is.EqualTo((true, false, true)));
            // A round prim whose 12 sides show, and a face with a picture, are drawn for the size, so 0.25 m is not auto's.
            foreach (var prim in new[] { Cylinder(20, 10), ShapeRenderTests.Prim(PrimShape.Box, new Vector3(100, 100, 24), new Vector3(9, 9, 8), entry: StructureBakeTests.Solid(Green, picture)) }) {
                var region = Guid.NewGuid();
                Assert.That((await Run("auto", region, [prim]), await Run("0.25", region, [prim]), await Run("auto", region, [prim])), Is.EqualTo((true, true, true)));
            }
            var thin = Guid.NewGuid();
            Assert.That((await Run("auto", thin, [Cylinder(5, 10)]), await Run("0.25", thin, [Cylinder(5, 10)])), Is.EqualTo((true, false)), "12 sides are within an eighth of a metre there");
        }
        finally { folder.Delete(true); }
    }

    // ---- A size is exact, and neighbours meet at it ------------------------------------------------------------------------------------

    [Test]
    public async Task ARegionIsBakedAtExactlyTheSizeAskedForHoweverHeavyOrLightItIs() {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        Prim[] heavy = [.. Enumerable.Range(0, 4).Select(i => StructureBakeTests.Box(new Vector3(40 + 50 * i, 100, 28), new Vector3(16, 16, 16), null, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.4f)))];
        Prim[] light = [StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8))];
        var auto = await Bake(new RegionStructureBaker(Renderer(cache, "auto"), null, TimeSpan.FromMinutes(5), Low), heavy);
        Assert.That(auto.Mesh.Error, Is.GreaterThan(0), "auto coarsens it");
        long last = long.MaxValue;
        foreach (string size in new[] { "0.25", "0.5", "1", "2", "4", "8" }) {
            double metres = Cell(size).Metres;
            var phases = new List<string>();
            foreach (var prims in new[] { heavy, light }) {
                phases.Clear();
                var bake = await new RegionStructureBaker(Renderer(cache, size), null, TimeSpan.FromMinutes(5), Low, drapeSize: 16).BakeRegionAsync(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), prims,
                    StructureBake.AllNeighbours, Vector2.Zero, null, [], _ => false, _ => false, CancellationToken.None, new BakeMeasurement { Phase = (name, _) => phases.Add(name) });
                bake.Drape.Dispose();
                Assert.That(phases.Count(p => p.StartsWith("surface")), Is.EqualTo(1), $"{size} m: one bake, never another size's");
                Assert.That(phases.Single(p => p.StartsWith("texture (")), Does.StartWith(FormattableString.Invariant($"texture ({metres} m texels")));
                Assert.That(bake.Structure.Mesh.Error, Is.EqualTo(metres == 0.25 ? 0 : 3 * metres), "three voxels where they are not the zoom's own");
                if (prims == heavy) {
                    Assert.That((long)bake.Structure.Mesh.Pages.Sum(p => (long)p.Width * p.Height), Is.LessThanOrEqualTo(last));
                    last = bake.Structure.Mesh.Pages.Sum(p => (long)p.Width * p.Height);
                }
            }
        }
    }

    [Test]
    public async Task ABakeThatCannotBeMadeAtTheSizeIsLeftOutNotMadeCoarser() {
        // No array can be too short in a test, so the lines of the size are lowered instead.
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var limits = StructureLimits.Unlimited with { SurfaceTriangles = 100 };
        var emitted = await StructureBake.EmitAsync(Renderer(cache, "1"), Fixtures.Terrain((_, _) => 20), [StructureBakeTests.Box(new Vector3(100, 100, 28), new Vector3(16, 16, 16))], 1, limits, CancellationToken.None);
        Assert.Throws<StructureLimitException>(() => StructureBake.BakeRegion(emitted.Triangles, (_, _) => 20, 0, 2, limits, CancellationToken.None));
        var baker = new RegionStructureBaker(Renderer(cache, "1"), null, TimeSpan.FromMinutes(5)) { Working = limits };
        var structure = await Bake(baker, [StructureBakeTests.Box(new Vector3(100, 100, 28), new Vector3(16, 16, 16))]);
        Assert.That((structure.Mesh, baker.Baked), Is.EqualTo(((StructureMesh)null, 1)));
    }

    [Test]
    public async Task NeighboursMeetAtTheirEdgeAtEverySize([Values("0.25", "0.5", "1", "2", "4", "8")] string size) {
        var assets = new SculptRenderTests.Assets();
        var picture = assets.Add(Squares(256, 256), 19).Id;
        await using var cache = new TextureCache(assets.Read);
        // Walls, a slab and a cylinder over the edge, and prims of each region 10 to 60 m from it, which only a wide band sees.
        Prim[] Prims(float offset) {
            var entry = StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), picture);
            return [
                Of(ShapeRenderTests.Prim(PrimShape.Box, new Vector3(256 + offset, 60, 30), new Vector3(60, 5.3f, 30), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f), entry), RegionId),
                Of(ShapeRenderTests.Prim(PrimShape.Box, new Vector3(250 + offset, 130, 40), new Vector3(50, 40, 6), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f), entry), EastId),
                Of(ShapeRenderTests.Prim(CylinderShape, new Vector3(262 + offset, 200, 32), new Vector3(30, 30, 24), null, entry), EastId),
                Of(StructureBakeTests.Box(new Vector3(275 + offset, 90, 26), new Vector3(3, 30, 14)), EastId), Of(StructureBakeTests.Box(new Vector3(300 + offset, 60, 26), new Vector3(20, 20, 14)), EastId),
                Of(StructureBakeTests.Box(new Vector3(238 + offset, 90, 26), new Vector3(3, 30, 14)), RegionId), Of(StructureBakeTests.Box(new Vector3(205 + offset, 130, 26), new Vector3(20, 20, 14)), RegionId),
            ];
        }
        var baker = new RegionStructureBaker(Renderer(cache, size), null, TimeSpan.FromMinutes(5));
        var west = await Bake(baker, Prims(0)); var east = await Bake(baker, Prims(-256), EastId, 1);
        var rim = StructureTextureTests.OpenRim(west.Mesh, 256);
        Assert.That(rim, Is.Not.Empty);
        Assert.That(StructureTextureTests.OpenRim(east.Mesh, 0), Is.EqualTo(rim), "bit for bit");
        // And so do their parents, at this size doubled per zoom.
        double leaf = Cell(size).Metres;
        var parentWest = StructureBake.BakeParent([new StructureBake.ParentPart(west.Mesh, 256, 0)], 2, StructureLimits.Unlimited, CancellationToken.None, leaf: leaf);
        var parentEast = StructureBake.BakeParent([new StructureBake.ParentPart(east.Mesh, 0, 0)], 2, StructureLimits.Unlimited, CancellationToken.None, leaf: leaf);
        Assert.That((parentWest.Cell, parentEast.Cell, parentWest.Passed), Is.EqualTo((2 * leaf, 2 * leaf, (string)null)));
        Assert.That(StructureTextureTests.OpenRim(parentWest.Mesh, 512), Is.EqualTo(StructureTextureTests.OpenRim(parentEast.Mesh, 0)).And.Not.Empty);
        Assert.That(parentWest.Mesh.Error, Is.EqualTo(leaf == 0.25 ? 0 : 6 * leaf), "never below its children's");
    }

    [Test]
    public async Task WhatStandsInTheBandNeighboursShareIsThereAtTheLargestSizes([Values("2", "4", "8")] string size, [Values(12f, 20f, 28f)] float inside) {
        // Four voxels on each side of an edge are 32 m at 8 m, past the 8 m a budgeted bake reads round a region: near an east or north edge nothing stood there.
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var baker = new RegionStructureBaker(Renderer(cache, size), null, TimeSpan.FromMinutes(5));
        foreach (var (x, y) in new[] { (256 - inside, 128f), (inside, 128f), (128f, 256 - inside), (128f, inside) }) {
            var mesh = (await Bake(baker, [Of(StructureBakeTests.Box(new Vector3(x, y, 30), y == 128 ? new Vector3(3, 40, 24) : new Vector3(40, 3, 24)), RegionId)])).Mesh;
            Assert.That(mesh, Is.Not.Null, $"at {x}, {y}");
            var bounds = mesh.Bounds();
            double metres = Cell(size).Metres;
            Assert.That(((bounds.Reach.MinX + bounds.Reach.MaxX) / 2, (bounds.Reach.MinY + bounds.Reach.MaxY) / 2), Is.EqualTo(((double)x, (double)y)).Using<(double X, double Y)>((a, b) => Math.Abs(a.X - b.X) <= metres && Math.Abs(a.Y - b.Y) <= metres));
        }
    }

    // ---- Round prims -----------------------------------------------------------------------------------------------------------------

    private static readonly PrimShape CylinderShape = PrimShape.Box with { ProfileCurve = 0 };
    private static Prim Cylinder(float diameter, float height, Primitive.TextureEntry entry = null) =>
        ShapeRenderTests.Prim(CylinderShape, new Vector3(100, 100, 24), new Vector3(diameter, diameter, height), entry: entry ?? StructureBakeTests.Solid(Green));

    /// <summary>How far the triangles of a pass lie inside the surface <paramref name="distance"/> measures (negative inside), at worst over points on them.</summary>
    private static double Sag(IEnumerable<SourceTriangle> triangles, Func<double, double, double, double> distance) {
        double worst = 0;
        foreach (var t in triangles)
            for (int i = 0; i <= 8; ++i)
                for (int j = 0; j <= 8 - i; ++j) {
                    double a = i / 8d, b = j / 8d, c = 1 - a - b;
                    worst = Math.Max(worst, -distance(a * t.Ax + b * t.Bx + c * t.Cx, a * t.Ay + b * t.By + c * t.Cy, a * t.Az + b * t.Bz + c * t.Cz));
                }
        return worst;
    }

    private static async Task<List<SourceTriangle>> Emit(string size, params Prim[] prims) {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var cell = Cell(size);
        return (await StructureBake.EmitAsync(Renderer(cache, size), Fixtures.Terrain((_, _) => 0), prims, cell.Metres, cell.IsAuto ? StructureLimits.Production : StructureLimits.Unlimited,
            CancellationToken.None)).Triangles;
    }

    [Test]
    public async Task ACylinderStaysWithinHalfACellOfRound() {
        async Task<double> Off(string size) => Sag((await Emit(size, Cylinder(20, 10))).Where(t => Math.Abs(t.Az - t.Bz) + Math.Abs(t.Az - t.Cz) > 1),
            (x, y, _) => Math.Sqrt((x - 100) * (x - 100) + (y - 100) * (y - 100)) - 10);
        Assert.That(await Off("auto"), Is.EqualTo(0.34).Within(0.01), "12 sides");
        Assert.That(await Off("0.25"), Is.EqualTo(0.086).Within(0.001), "24 sides, under 0.125");
        foreach (string size in new[] { "0.5", "1", "2" }) Assert.That(await Off(size), Is.LessThanOrEqualTo(Cell(size).Metres / 2));
        Assert.That((await Emit("0.25", Cylinder(20, 10))).Count, Is.EqualTo(2 * (await Emit("1", Cylinder(20, 10))).Count), "only as many sides as the size needs");
    }

    [Test]
    public async Task ALargeTorusASphereAndATwistedRingAreTheViewersFinest() {
        // A 26 m ring of a tube 6.5 m across, standing in the y-z plane as the viewer builds it.
        var torus = ShapeRenderTests.Prim(PrimShape.Box with { ProfileCurve = 0, PathCurve = 32, PathScaleX = 175, PathScaleY = 175 }, new Vector3(100, 100, 40), new Vector3(26, 26, 26), entry: StructureBakeTests.Solid(Green));
        double Ring(double x, double y, double z) { double r = Math.Sqrt((y - 100) * (y - 100) + (z - 40) * (z - 40)) - 9.75; return Math.Sqrt(r * r + (x - 100) * (x - 100)) - 3.25; }
        Assert.That(Sag(await Emit("auto", torus), Ring), Is.GreaterThan(0.3));
        Assert.That(Sag(await Emit("0.25", torus), Ring), Is.LessThanOrEqualTo(0.14), "the ring's and the tube's 24 sides together, 0.111 and 0.028 at worst");
        Assert.That(Sag(await Emit("1", torus), Ring), Is.LessThanOrEqualTo(0.5));
        // The viewer's own counts at its highest detail: 24 x 24 for a ring, 24 x 12 for a ball, 24 + floor(12.25 x turns) steps round a twisted path.
        var mesher = new ParametricMesher();
        int Triangles(PrimShape shape) => mesher.GetMesh(shape, true, default).Triangles.Length;
        Assert.That(Triangles(PrimShape.Box with { ProfileCurve = 0, PathCurve = 32, PathScaleY = 175 }), Is.EqualTo(2 * 24 * 24));
        Assert.That(Triangles(PrimShape.Box with { ProfileCurve = 5, PathCurve = 32 }), Is.EqualTo(2 * 24 * 12 - 2 * 24), "a triangle a step at each pole");
        var twisted = PrimShape.Box with { ProfileCurve = 1, PathCurve = 32, PathScaleY = 150, PathTwist = 100, PathTwistBegin = -100 };
        Assert.That(mesher.GetMesh(twisted, true, default).Triangles.Count(t => t.Face != 0 && t.Face != 5), Is.EqualTo(2 * 4 * 48));
    }

    [Test]
    public void EveryShapeTheCoarseMesherDrawsHasAFinestMeshWithTheSameFaces() {
        var random = new Random(11); var mesher = new ParametricMesher(); int curved = 0, alsoDrawn = 0; var missing = new List<PrimShape>();
        for (int i = 0; i < 3000; ++i) {
            int profile = new[] { 0, 0, 1, 2, 5 }[random.Next(5)], hole = 16 * random.Next(4); bool circular = profile == 5 || random.Next(3) > 0;
            ushort Cut() => (ushort)(random.Next(3) == 0 ? random.Next(24000) : 0);
            var shape = PrimShape.Box with {
                ProfileCurve = (byte)(profile | hole), PathCurve = (byte)(circular ? 32 : 16), ProfileBegin = Cut(), ProfileEnd = Cut(), PathBegin = Cut(), PathEnd = Cut(),
                ProfileHollow = (ushort)(random.Next(2) == 0 ? random.Next(47500) : 0), PathScaleX = (byte)random.Next(201), PathScaleY = (byte)random.Next(circular ? 100 : 0, 201),
                PathTwist = (sbyte)(random.Next(2) == 0 ? random.Next(-100, 101) : 0), PathTwistBegin = (sbyte)(random.Next(2) == 0 ? random.Next(-100, 101) : 0),
                PathRevolutions = (byte)(circular && random.Next(3) == 0 ? random.Next(201) : 0),
            };
            var coarse = mesher.GetMesh(shape, default);
            var finest = mesher.GetMesh(shape, true, default);
            if (coarse == null) { alsoDrawn += finest == null ? 0 : 1; continue; }
            if (finest == null) { missing.Add(shape); continue; }
            Assert.That(finest.Triangles.Length, Is.LessThanOrEqualTo(ParametricMesher.FinestMaximumTriangles));
            Assert.That(finest.Triangles.Select(t => t.Face).Distinct().Order(), Is.SupersetOf(coarse.Triangles.Select(t => t.Face).Distinct()), shape.ToString());
            if (ParametricMesher.NeedsFinest(shape, new Vector3(60, 60, 60), 0.25)) ++curved;
        }
        TestContext.Out.WriteLine($"{curved} curved, {alsoDrawn} drawn only at the finest");
        Assert.That(missing, Is.Empty);
        Assert.That(curved, Is.GreaterThan(1000));
        Assert.That(ParametricMesher.NeedsFinest(PrimShape.Box, new Vector3(256, 256, 256), 0.25), Is.False, "a box has no curve");
        Assert.That(ParametricMesher.NeedsFinest(CylinderShape, new Vector3(3, 3, 200), 0.25), Is.False, "a pole's height is no curve");
    }

    // ---- Textures --------------------------------------------------------------------------------------------------------------------

    /// <summary>A JPEG of black and white squares, <paramref name="square"/> texels a side.</summary>
    private static byte[] Squares(int width, int height, int square = 16) {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
        for (int y = 0; y < height; ++y) for (int x = 0; x < width; ++x) bitmap.SetPixel(x, y, (x / square + y / square) % 2 == 0 ? SKColors.White : SKColors.Black);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    [Test]
    public async Task ALargeFaceShowsItsPictureAtTheCellIn3DAndAtThePixelIn2D() {
        var assets = new SculptRenderTests.Assets();
        var picture = assets.Add(Squares(512, 512), 19).Id; // squares of 4 m on a 128 m floor
        var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 25), new Vector3(128, 128, 2), entry: StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), picture));
        await using var cache = new TextureCache(assets.Read);
        // The share of near-black and near-white texels: 32 texels over 128 m are the squares themselves blurred to grey between.
        double Sharp(IEnumerable<byte> reds) { var all = reds.ToArray(); return all.Count(r => r is < 30 or > 225) / (double)all.Length; }
        async Task<double> Tile(string size, int pixels) {
            using var bitmap = new DirectBitmap(pixels, pixels);
            await Renderer(cache, size, pixels).RenderAsync(Fixtures.Terrain(), Vector2.Zero, [prim], bitmap);
            return Sharp(from y in Enumerable.Range(pixels * 3 / 8, pixels / 4) from x in Enumerable.Range(pixels * 3 / 8, pixels / 4) select bitmap.Bitmap.GetPixel(x, y).Red);
        }
        async Task<double> Structure(string size) {
            var cell = Cell(size);
            var limits = cell.IsAuto ? StructureLimits.Production : StructureLimits.Unlimited;
            var sources = await StructureBake.EmitAsync(Renderer(cache, size), Fixtures.Terrain(), [prim], cell.Metres, limits, CancellationToken.None);
            var top = sources.Triangles.Where(t => t.Normal(out _, out _, out double nz, out _) && nz > 0.9).ToList();
            var reds = new List<byte>();
            foreach (var t in top) {
                var mip = SurfaceLattice.Level(t, cell.Metres);
                Assert.That(128.0 / mip.Width, cell.IsAuto ? Is.EqualTo(4) : Is.LessThanOrEqualTo(cell.Metres), "a texel on the face, metres");
                SurfaceLattice.Sample(t, cell.Metres, (_, _, _, w0, w1, w2) => { Assert.That(SurfaceLattice.Colour(t, mip, w0, w1, w2, out int rgb), Is.True); reds.Add((byte)(rgb >> 16)); }, CancellationToken.None);
            }
            return Sharp(reds);
        }
        Assert.That(await Structure("0.25"), Is.GreaterThan(0.85));
        Assert.That(await Structure("1"), Is.GreaterThan(0.85));
        Assert.That(await Tile("auto", 1024), Is.GreaterThan(0.85), "texels exactly the squares' size are as sharp");
        Assert.That(await Tile("8", 1024), Is.GreaterThan(0.85), "the 2D tile's cell is its pixel, whatever the 3D size");

        // Squares that ADR 0027's 32 texels cannot hold: 64 a side, 2 m on the floor.
        prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 25), new Vector3(128, 128, 2), entry: StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), assets.Add(Squares(512, 512, 8), 19).Id));
        Assert.That((await Tile("auto", 1024), await Structure("auto")), Is.EqualTo((0d, 0d)), "grey");
        Assert.That(await Tile("0.25", 1024), Is.GreaterThan(0.85));
        Assert.That(await Tile("0.25", 256), Is.GreaterThan(0.85), "at a metre a pixel too");
        Assert.That(await Structure("0.25"), Is.GreaterThan(0.85));
        Assert.That(await Structure("8"), Is.Zero, "a cell of 8 m holds sixteen squares: their mean, never one of them");
    }

    [Test]
    public void ACellTakesTheMeanOfThePictureOverItAndAStretchedPictureKeepsItsLongAxis() {
        // One repeat over 40 m x 1 m: at 0.25 m ADR 0027 reads the 4 x 4 level (10 m texels along the wall); a cell reads 160 texels of 256 along it.
        var pixels = new byte[256 * 256 * 4];
        for (int i = 0; i < 256 * 256; ++i) { byte value = (byte)(i % 256); pixels[4 * i] = value; pixels[4 * i + 3] = 255; }
        var texture = Texture.FromRgba(256, 256, pixels, default, 256);
        var ordinary = new FaceTextureSampler(texture, StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f)).DefaultTexture);
        var sharp = ordinary.Sharpened(texture, null);
        Assert.That(ordinary.SelectLevel(0.25 / 40, 0, 0, 0.25).Width, Is.EqualTo(4));
        var level = sharp.SelectLevel(0.25 / 40, 0, 0, 0.25);
        Assert.That((level.Width, level.Footprint.CountX, level.Footprint.CountY), Is.EqualTo((256, 2, 64)));
        // The same turned half a quarter on the face is read along its stretch, not at the finer density both ways.
        double slant = Math.Sqrt(0.5), u = 1.5 / 256, v = 30.0 / 256;
        var turned = sharp.SelectLevel(u * slant, u * slant, -v * slant, v * slant);
        Assert.That((turned.Width, turned.Footprint.CountX * turned.Footprint.CountY), Is.EqualTo((256, 60)));
        Assert.That(sharp.Sample(turned, 100.5 / 256, 0.5).Red, Is.EqualTo(100).Within(1));
        // An isotropic cell of one and a half texels: the mean of 2 x 2 samples, exact for a flat picture.
        var mip = sharp.SelectLevel(1.5 / 256, 0, 0, 1.5 / 256);
        Assert.That((mip.Width, mip.Footprint.CountX * mip.Footprint.CountY), Is.EqualTo((256, 4)));
        Assert.That(sharp.Sample(mip, 100.5 / 256, 0.5).Red, Is.EqualTo(100).Within(1));
        Assert.That(sharp.SelectLevel(1d / 256, 0, 0, 1d / 256).Footprint, Is.Null, "a texel a cell is read as it is");
        Assert.That(sharp.Sample(sharp.SelectLevel(1, 0, 0, 1), 0.5, 0.5).Red, Is.EqualTo(127).Within(1), "a whole repeat a cell: the picture's mean");
        // Clear texels give no colour, as in the chains.
        byte[] half = [250, 0, 0, 255, 0, 250, 0, 0];
        var cut = new FaceTextureSampler(Texture.FromRgba(2, 1, half), StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f)).DefaultTexture);
        cut = cut.Sharpened(cut.Texture, null);
        var both = cut.Sample(cut.Texture.Levels[^1] with { Footprint = new TextureFootprint(2, 1, 1, 0, 0, 1) }, 0.5, 0.5);
        Assert.That((both.Red, both.Green, both.Alpha), Is.EqualTo(((byte)250, (byte)0, (byte)128)));
    }

    [Test]
    public async Task APbrFacesPicturesAreReadAtTheCellToo() {
        // A 128 m panel: 512 texels of 0.25 m for the base colour, the normal map and the emissive picture; the kind 5 chains hold 64.
        var assets = new SculptRenderTests.Assets();
        Guid colour = assets.Add(Squares(512, 512), 19).Id, normal = assets.Add(Squares(512, 512, 8), 19).Id, emissive = assets.Add(Squares(512, 256), 19).Id;
        var material = PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 1, baseTexture: colour, normalTexture: normal, emissive: [1, 1, 1], emissiveTexture: emissive));
        var prim = PbrScene.Panel(128, 128, material, scale: new Vector3(128, 128, 1));
        await using var cache = new TextureCache(assets.Read);
        async Task<FaceTextureSampler> Top(string size) {
            var cell = Cell(size);
            var sources = await StructureBake.EmitAsync(Renderer(cache, size), Fixtures.Terrain((_, _) => 20), [prim], cell.Metres, cell.IsAuto ? StructureLimits.Production : StructureLimits.Unlimited, CancellationToken.None);
            Assert.That((sources.DependsOnCell, sources.TextureBytes > 0), Is.EqualTo((true, !cell.IsAuto)));
            return sources.Triangles.First(t => t.Normal(out _, out _, out double nz, out _) && nz > 0.9).Sampler;
        }
        static (int, int, int) Widths(FaceTextureSampler s) => (s.Texture.Levels[^1].Width, s.Pbr.Data.TextureOf(PbrDataKind.Normal).Levels[^1].Width, s.Pbr.Data.TextureOf(PbrDataKind.Emissive).Levels[^1].Width);
        var auto = await Top("auto"); var sized = await Top("0.25"); var metre = await Top("1");
        Assert.That((Widths(auto), Widths(sized), Widths(metre)), Is.EqualTo(((64, 64, 64), (512, 512, 512), (128, 128, 256))), "the emissive picture is half as high, so 128 rows take 256 columns");
        double perCell = 0.25 / 128;
        Assert.That(sized.Pbr.Data.SelectLevel(PbrDataKind.Normal, perCell, 0, 0, perCell).Width, Is.EqualTo(512));
        Assert.That(auto.Pbr.Data.SelectLevel(PbrDataKind.Normal, perCell, 0, 0, perCell).Width, Is.EqualTo(64));
        // And the bake lights them.
        var bake = await new RegionStructureBaker(Renderer(cache, "1"), null, TimeSpan.FromMinutes(5), drapeSize: 16).BakeRegionAsync(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20), [prim],
            StructureBake.AllNeighbours, Vector2.Zero, EnvironmentField.Uniform(EnvironmentFrame.Default), [], _ => false, _ => false, CancellationToken.None);
        bake.Drape.Dispose();
        Assert.That(bake.Structure.Mesh.Pages[0].Rgb.Distinct().Count(), Is.GreaterThan(16));
    }

    [Test]
    public void AFaceAsksForTheTexelsItShows() {
        static TextureFootprint.Stretch Of(double width, double height) => TextureFootprint.StretchOf(new Vec3(0, 0, 0), new Vec3(width, 0, 0), new Vec3(0, 0, height), new(0, 0), new(1, 0), new(0, 1)).Value;
        Assert.That(TextureFootprint.TexelsFor([Of(64, 64)], 0.25), Is.EqualTo((256, 256)));
        Assert.That(TextureFootprint.TexelsFor([Of(48, 3)], 0.25), Is.EqualTo((256, 16)));
        Assert.That(TextureFootprint.TexelsFor([Of(48, 3)], 8), Is.EqualTo((8, 1)));
        Assert.That(TextureFootprint.TexelsFor([Of(10, 10), Of(5000, 0.00001)], 0.25), Is.EqualTo((64, 64)), "a sliver smaller than a cell asks for nothing");
        Assert.That(TextureFootprint.TexelsFor([Of(100_000, 100_000)], 0.25), Is.EqualTo((4096, 4096)), "never more than a picture can have");
        Assert.That(TextureFootprint.TexelsFor([], 0.25), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task ManyLargePicturesAreKeptOnlyAsLargeAsTheirFacesNeed() {
        var assets = new SculptRenderTests.Assets();
        // 60 pictures of 512 x 512 (1.4 MB each with its levels): 58 on 10 m boxes, which need 64 texels, two on 100 m floors, which need all.
        var prims = Enumerable.Range(0, 60).Select(i => ShapeRenderTests.Prim(PrimShape.Box, new Vector3(10 + 24 * (i % 10), 10 + 24 * (i / 10), 30), i < 58 ? new Vector3(10, 10, 10) : new Vector3(100, 100, 1),
            entry: StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), assets.Add(Squares(512, 512, 8 + i % 8), 19).Id))).ToArray();
        await using var cache = new TextureCache(assets.Read) { SharpByteLimit = 2 << 20 };
        var sources = await StructureBake.EmitAsync(Renderer(cache, "0.25"), Fixtures.Terrain((_, _) => 20), prims, 0.25, StructureLimits.Unlimited, CancellationToken.None);
        const long small = 128 * 128 * 4 * 4 / 3, whole = 512 * 512 * 4 * 4 / 3; // a chain is read to 128 texels at least
        Assert.That(sources.TextureBytes, Is.InRange(58 * (small - 100) + 2 * (whole - 100), 58 * (small + 100) + 2 * (whole + 100)));
        Assert.That(cache.SharpCached.Bytes, Is.InRange(1, 2 << 20), "the cache keeps to its bound");
        Assert.That(cache.SharpCached.Decoded, Is.EqualTo(60), "and nothing is read twice in one pass");
        var held = sources.Triangles.Select(t => t.Sampler.Texture).Distinct().ToList();
        Assert.That(held.Count(t => t.Levels[^1].Width == 64), Is.EqualTo(58 * 6).Or.EqualTo(58));
        Assert.That(held.SelectMany(t => t.Levels).Distinct(ReferenceEqualityComparer.Instance).Sum(l => (long)((TextureMip)l).Pixels.Length), Is.LessThan(60 * whole / 4), "far less than every picture in full");
        // The bake's estimate and its lease count them.
        var without = BakeCounts.Estimate(sources.Triangles.Count, sources.OccupancyPoints, 1 << 20); var with = BakeCounts.Estimate(sources.Triangles.Count, sources.OccupancyPoints, 1 << 20, 1L << 32);
        Assert.That(with.PeakBytes() - without.PeakBytes(), Is.GreaterThan(1L << 31));
        // Auto reads none of them, and keeps nothing.
        var before = cache.SharpCached.Decoded;
        var auto = await StructureBake.EmitAsync(Renderer(cache, "auto"), Fixtures.Terrain((_, _) => 20), prims, CancellationToken.None);
        Assert.That((auto.TextureBytes, cache.SharpCached.Decoded, auto.DependsOnCell), Is.EqualTo((0L, before, true)));
    }

    [Test]
    public async Task AFinerChainHasTheNumbersOfTheOrdinaryOneWhateverIsInMemory() {
        var assets = new SculptRenderTests.Assets();
        var id = assets.Add("textures/fence-cutout.jp2").Id; var wide = assets.Add(Squares(600, 150, 11), 19).Id;
        await using var cache = new TextureCache(assets.Read);
        foreach (var source in new[] { new TextureSource(id, TextureChain.Color), new TextureSource(id, TextureChain.Mask, 128), new TextureSource(wide, TextureChain.Color), new TextureSource(wide, TextureChain.Opaque) }) {
            var ordinary = source.Chain switch {
                TextureChain.Mask => (await cache.GetMaskAsync(source.Id, source.Threshold)).Levels,
                TextureChain.Opaque => (await cache.GetTerrainDetailIfPresentAsync(source.Id, default)).Levels,
                _ => (await cache.GetIfPresentAsync(source.Id)).Levels,
            };
            var full = await cache.GetSharpAsync(source, 4096, 4096, default);
            Assert.That(full.Whole, Is.True);
            foreach (var level in ordinary) {
                var same = full.Texture.Levels.Single(l => l.Width == level.Width && l.Height == level.Height);
                Assert.That(same.Pixels.AsSpan().SequenceEqual(level.Pixels.AsSpan()), Is.True, $"{source.Chain} {level.Width} x {level.Height}");
            }
            var part = full.For(3, 3).Levels[^1];
            Assert.That((part.Width >= 3, part.Height >= 3, part.Width < full.Texture.Levels[^1].Width || full.Texture.Levels[^1].Width <= 4), Is.EqualTo((true, true, true)));
        }
        Assert.That(await cache.GetSharpAsync(new TextureSource(Guid.NewGuid(), TextureChain.Color), 64, 64, default), Is.Null);
    }
}
