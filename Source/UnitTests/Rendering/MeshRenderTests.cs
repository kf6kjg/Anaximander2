using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using DataReader;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// Production-path mesh renders (OBBRenderer -> AssetGeometryCache -> TextureCache.GetMeshAsync -> MeshAssetParser ->
/// MeshSimplifier -> MeshGeometryBuilder -> SurfaceRasterizer). Pixel oracles are derived from the fixture's closed-form
/// geometry (see tests/fixtures/geometry/generate.py) and from the generator's asymmetric texture, never from the mesher.
/// Prim local (x, y) maps to pixel (cx + sx*x, cy - sy*y) in the 256-pixel north-up tile.
/// </summary>
[TestFixture, Category("Rendering")]
public class MeshRenderTests {
    private static readonly SKColor Terrain = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();

    internal static Prim MeshPrim(Guid asset, byte flags, Vector3 position, Vector3 scale, Quaternion? rotation = null, Primitive.TextureEntry entry = null) {
        var prim = ShapeRenderTests.Prim(PrimShape.Box, position, scale, rotation, entry);
        Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(asset, (byte)(5 | flags)));
        return prim;
    }

    internal static async Task<DirectBitmap> RenderAsync(SculptRenderTests.Assets assets, params Prim[] prims) {
        await using var cache = new TextureCache(assets.Read);
        var bitmap = new DirectBitmap(256, 256);
        try { await new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap); }
        catch { bitmap.Dispose(); throw; }
        return bitmap;
    }

    private static IEnumerable<(int X, int Y, SKColor Color)> AllPixels(DirectBitmap bitmap) {
        for (int y = 0; y < bitmap.Height; ++y) for (int x = 0; x < bitmap.Width; ++x) yield return (x, y, bitmap.Bitmap.GetPixel(x, y));
    }

    private static Primitive.TextureEntry Faces(Color4 face0, Color4 face1, Color4 face2) {
        var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = face0;
        entry.CreateFace(1).RGBA = face1;
        entry.CreateFace(2).RGBA = face2;
        return entry;
    }

    private static Primitive.TextureEntry Solid(Color4 color) => Faces(color, color, color);

    private static readonly Color4 Green = new(0f, 1f, 0f, 1f), Red = new(1f, 0f, 0f, 1f), Blue = new(0f, 0f, 1f, 1f);
    private static readonly Vector3 Center = new(128, 128, 60), Hundred = new(100, 100, 40);

    /// <summary>Pixel of prim-local (x, y) for a prim centred at (128, 128) of horizontal scale 100.</summary>
    private static SKColor At(DirectBitmap bitmap, double localX, double localY) =>
        bitmap.Bitmap.GetPixel((int)Math.Floor(128 + 100 * localX), (int)Math.Floor(128 - 100 * localY));

    private static SculptRenderTests.Assets FixtureAssets(string name, out StratusAsset asset) {
        var assets = new SculptRenderTests.Assets();
        asset = assets.Add(MeshTestAssets.FixtureBytes(name), MeshAssetType);
        return assets;
    }

    private const sbyte MeshAssetType = 49;

    // ---- Hole, face ordinals, LOD divergence ------------------------------------------------------------------

    [Test]
    public async Task HighRingKeepsItsHoleAndFaceOrdinalsMapToTextureEntryColorsWhileTheDivergentLowLodIsNeverDrawn() {
        var assets = FixtureAssets("high-ring-low-solid.llmesh", out var mesh);
        // Face 0 is an empty slot (green must never appear); face 1 is the ring, face 2 the separate triangle.
        var prim = MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(Green, Red, Blue));
        using var bitmap = await RenderAsync(assets, prim);
        Fixtures.Review("mesh-hole-faces.png", bitmap.Bitmap);

        Assert.That(At(bitmap, -0.2, 0), Is.EqualTo(Terrain), "the ring's hole (local -0.2,0) is open: the low LOD quad would fill it");
        Assert.That(At(bitmap, 0, 0), Is.EqualTo(SKColors.Red), "ring material");
        Assert.That(At(bitmap, -0.4, 0.3), Is.EqualTo(SKColors.Red));
        Assert.That(At(bitmap, 0.28, -0.42), Is.EqualTo(SKColors.Blue), "face 2 triangle");
        Assert.That(At(bitmap, 0.4, 0.4), Is.EqualTo(Terrain), "outside the high geometry: the low LOD's full square is not used");
        Assert.That(AllPixels(bitmap).Any(p => p.Color == SKColors.Lime), Is.False, "the empty face 0 slot never draws");
        Assert.That(At(bitmap, 0, 0), Is.Not.EqualTo(SKColors.Lime));
        // Analytic areas: ring = 0.6 x 1.0 outer minus the 0.2 x 0.3 hole; triangle = 0.5 x 0.3 x 0.3.
        Assert.That(AllPixels(bitmap).Count(p => p.Color == SKColors.Red), Is.EqualTo(5400).Within(120));
        Assert.That(AllPixels(bitmap).Count(p => p.Color == SKColors.Blue), Is.EqualTo(450).Within(40));
    }

    [Test]
    public async Task HighOnlyAndHighRingLowSolidRenderIdenticallyBecauseOnlyHighLodIsRead() {
        var entry = Faces(Green, Red, Blue);
        var withLow = FixtureAssets("high-ring-low-solid.llmesh", out var a); var highOnly = FixtureAssets("high-only.llmesh", out var b);
        using var first = await RenderAsync(withLow, MeshPrim(a.Id, 0, Center, Hundred, entry: entry));
        using var second = await RenderAsync(highOnly, MeshPrim(b.Id, 0, Center, Hundred, entry: entry));
        Assert.That(AllPixels(second).Select(p => p.Color), Is.EqualTo(AllPixels(first).Select(p => p.Color)));
    }

    [Test]
    public async Task Face1And2KeepDistinctTextureEntryColorsWhenFaceZeroIsEmptyAndTintedDifferentlyFromBoth() {
        var assets = FixtureAssets("high-only.llmesh", out var mesh);
        using var bitmap = await RenderAsync(assets, MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(new Color4(1f, 1f, 0f, 1f), new Color4(0f, 1f, 1f, 1f), new Color4(1f, 0f, 1f, 1f))));
        Assert.That(At(bitmap, 0, 0), Is.EqualTo(SKColors.Cyan));
        Assert.That(At(bitmap, 0.28, -0.42), Is.EqualTo(SKColors.Magenta));
        Assert.That(AllPixels(bitmap).Any(p => p.Color == SKColors.Yellow), Is.False);
        // Making only face 0 invisible must not hide the mesh (it is an empty slot); making faces 1 and 2 invisible omits it.
        using var hiddenZero = await RenderAsync(assets, MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(new Color4(1f, 1f, 1f, 0f), Red, Blue)));
        Assert.That(At(hiddenZero, 0, 0), Is.EqualTo(SKColors.Red));
        using var hiddenRest = await RenderAsync(assets, MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(Green, new Color4(1f, 0f, 0f, 0f), new Color4(0f, 0f, 1f, 0f))));
        Assert.That(AllPixels(hiddenRest).All(p => p.Color == Terrain), Is.True);
    }

    [Test]
    public async Task AMeshWhoseEveryFaceIsInvisibleIsOmittedBeforeItsAssetIsRead() {
        var assets = FixtureAssets("high-only.llmesh", out var mesh);
        var invisible = new Color4(1f, 1f, 1f, 0f);
        using var bitmap = await RenderAsync(assets, MeshPrim(mesh.Id, 0, Center, Hundred, entry: Solid(invisible)));
        Assert.That(assets.Reads, Is.Zero, "every face 0-7 is statically invisible: no asset read");
        Assert.That(AllPixels(bitmap).All(p => p.Color == Terrain), Is.True);
        // A malformed texture entry also omits before the read.
        var prim = MeshPrim(mesh.Id, 0, Center, Hundred);
        Fixtures.Set(prim, "Texture", new byte[] { 1, 2, 3 });
        using var malformed = await RenderAsync(assets, prim);
        Assert.That(assets.Reads, Is.Zero);
    }

    // ---- UV orientation ------------------------------------------------------------------------------------------

    private static readonly SKColor[] Palette = { new(230, 20, 40), new(30, 210, 60), new(40, 70, 240), new(245, 180, 25) };

    /// <summary>The generator's textures/asymmetric-repeat texel at 16x16 image coordinates (row 0 on top).</summary>
    private static SKColor TextureTexel(int x, int y) =>
        x % 4 < 3 && y % 4 < 2 ? Palette[(y / 8) * 2 + x / 8] : new SKColor((byte)(15 + 3 * x), (byte)(25 + 4 * y), 35);

    private static Func<double, double, (double, double)> Te(double ru, double rv, double ou, double ov, double rotation) => (u, v) => {
        double du = u - .5, dv = v - .5, c = Math.Cos(rotation), s = Math.Sin(rotation);
        return ((c * du - s * dv) * ru + ou + .5, (s * du + c * dv) * rv - ov + .5);
    };

    [TestCase("plain", 1f, 1f, 0f, 0f, 0f)]
    [TestCase("repeat-offset", 2f, 1f, .25f, .125f, 0f)]
    [TestCase("rotated", 1f, 1f, 0f, 0f, 1.57079632679f)]
    [TestCase("negative-repeat", -1f, 2f, 0f, 0f, 0f)]
    public async Task NativeBottomOriginV_IsConvertedOnceSoAnAsymmetricTextureIsUprightAndMatchesTheTeTransform(string name, float ru, float rv, float ou, float ov, float rotation) {
        // Quad with native UVs (0,0) at its bottom-left (-x,-y) corner and (1,1) at the top-right: the viewer shows the image upright.
        var assets = new SculptRenderTests.Assets();
        var texture = assets.Add("textures/asymmetric-repeat.jp2");
        var mesh = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType);
        var entry = new Primitive.TextureEntry(new UUID(texture.Id));
        var face = entry.DefaultTexture; face.RepeatU = ru; face.RepeatV = rv; face.OffsetU = ou; face.OffsetV = ov; face.Rotation = rotation;
        using var bitmap = await RenderAsync(assets, MeshPrim(mesh.Id, 0, new Vector3(128, 128, 60), new Vector3(64, 64, 10), entry: entry));
        Fixtures.Review($"mesh-uv-{name}.png", bitmap.Bitmap);
        var transform = Te(ru, rv, ou, ov, rotation);
        int checkedPixels = 0; var mismatches = new List<string>();
        foreach (var (px, py, actual) in AllPixels(bitmap)) {
            double localX = (px + .5 - 128) / 64, localY = (128 - (py + .5)) / 64;
            if (Math.Abs(localX) >= .5 + 2 / 64.0 || Math.Abs(localY) >= .5 + 2 / 64.0) { if (actual != Terrain) mismatches.Add($"outside ({px},{py})"); continue; }
            if (Math.Abs(localX) > .5 - 2 / 64.0 || Math.Abs(localY) > .5 - 2 / 64.0) continue;
            // Independent oracle: native (u, v) = (x + .5, y + .5) with v = 0 at the bottom; image-row V = 1 - v; then the TE transform.
            double nativeU = localX + .5, nativeV = localY + .5;
            var (u, v) = transform(nativeU, 1 - nativeV);
            double tu = (u - Math.Floor(u)) * 16, tv = (v - Math.Floor(v)) * 16;
            if (Math.Abs(tu - Math.Round(tu)) < 1e-3 || Math.Abs(tv - Math.Round(tv)) < 1e-3) continue;
            ++checkedPixels;
            var expected = TextureTexel(Math.Min(15, (int)tu), Math.Min(15, (int)tv));
            if (actual != expected) mismatches.Add($"({px},{py}) expected {expected} got {actual}");
        }
        Assert.That(checkedPixels, Is.GreaterThan(2500), name);
        Assert.That(mismatches, Is.Empty, string.Join("\n", mismatches.Take(10)));
        if (name == "plain") {
            // The top-left quadrant of the image (red palette entry) is at the top-left of the quad; a missing V conversion would show blue-ish quadrant 2 there.
            Assert.That(bitmap.Bitmap.GetPixel(102, 102), Is.EqualTo(Palette[0]), "image texel (1,1), top-left quadrant");
            Assert.That(bitmap.Bitmap.GetPixel(149, 149), Is.EqualTo(Palette[3]), "image texel (13,13), bottom-right quadrant");
        }
    }

    // ---- Transforms -----------------------------------------------------------------------------------------------

    [Test]
    public async Task RotatedScaledRootLinkedMeshPrimLandsWhereTheTransformChainPutsIt() {
        var assets = new SculptRenderTests.Assets();
        var mesh = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType);
        var prim = Fixtures.LinkedPrim(Guid.Parse(Texture.BLANK_TEXTURE_ID));
        Fixtures.Set(prim, "Scale", new Vector3(40, 20, 10));
        Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(mesh.Id, 5));
        using var bitmap = await RenderAsync(assets, prim);
        Fixtures.Review("mesh-linked-rotated.png", bitmap.Bitmap);
        // Root rotation 90 deg about Z moves the child offset (8,2,4) to (-2,8,4): centre (98,128); child 45 deg gives 135 deg in total.
        double cx = 98, cy = 128, angle = 135 * Math.PI / 180;
        int red = 0, inside = 0;
        foreach (var (px, py, actual) in AllPixels(bitmap)) {
            double dx = px + .5 - cx, dy = (256 - (py + .5)) - cy;
            double lx = dx * Math.Cos(angle) + dy * Math.Sin(angle), ly = -dx * Math.Sin(angle) + dy * Math.Cos(angle);
            double margin = Math.Min(Math.Abs(Math.Abs(lx) - 20), Math.Abs(Math.Abs(ly) - 10));
            if (margin < 1.2) continue;
            bool isInside = Math.Abs(lx) < 20 && Math.Abs(ly) < 10;
            Assert.That(actual, Is.EqualTo(isInside ? SKColors.Red : Terrain), $"({px},{py}) local ({lx:F1},{ly:F1})");
            if (isInside) ++inside;
            if (actual == SKColors.Red) ++red;
        }
        Assert.That(inside, Is.GreaterThan(600).And.LessThan(820), "40 x 20 rectangle");
        Assert.That(red, Is.EqualTo(inside));
    }

    // ---- Mirror / invert ------------------------------------------------------------------------------------------

    private static void AssertRing(DirectBitmap bitmap, double holeX, double ringX, double triangleX, double triangleY, string why) {
        Assert.That(At(bitmap, holeX, 0), Is.EqualTo(Terrain), why + ": hole");
        Assert.That(At(bitmap, ringX, 0), Is.EqualTo(SKColors.Red), why + ": ring");
        Assert.That(At(bitmap, triangleX, triangleY), Is.EqualTo(SKColors.Blue), why + ": face 2 triangle");
    }

    [Test]
    public async Task MirrorAndInvertFollowTheViewerPointReflectionAndWindingRules() {
        var assets = FixtureAssets("high-only.llmesh", out var mesh);
        var entry = Faces(Green, Red, Blue);
        var flipX = new Quaternion(1, 0, 0, 0); // 180 degrees about X: (x,y,z) -> (x,-y,-z)
        async Task<DirectBitmap> Render(byte flags, Quaternion? rotation) => await RenderAsync(assets, MeshPrim(mesh.Id, flags, Center, Hundred, rotation, entry));

        using (var plain = await Render(0, null)) AssertRing(plain, -0.2, 0, 0.28, -0.42, "no flags");
        // Mirror negates x, y AND z and swaps the winding: seen from above it faces down (culled) unless turned over.
        using (var culled = await Render(0x80, null)) Assert.That(AllPixels(culled).All(p => p.Color == Terrain), Is.True, "mirror alone is back-facing from above");
        using (var mirror = await Render(0x80, flipX)) { Fixtures.Review("mesh-mirror-turned.png", mirror.Bitmap); AssertRing(mirror, 0.2, 0.0, -0.28, -0.42, "mirror turned over: x -> -x"); }
        using (var invertCulled = await Render(0x40, null)) Assert.That(AllPixels(invertCulled).All(p => p.Color == Terrain), Is.True, "invert alone is back-facing from above");
        using (var invert = await Render(0x40, flipX)) { Fixtures.Review("mesh-invert-turned.png", invert.Bitmap); AssertRing(invert, -0.2, 0.0, 0.28, 0.42, "invert turned over: y -> -y"); }
        // Both: point reflection with unchanged winding stays visible from above, rotated half a turn about Z.
        using (var both = await Render(0xc0, null)) { Fixtures.Review("mesh-mirror-invert.png", both.Bitmap); AssertRing(both, 0.2, 0.0, -0.28, 0.42, "mirror+invert: (x,y) -> (-x,-y)"); }
        // The shared base mesh was never mutated: a later unflagged render is unchanged.
        using (var again = await Render(0, null)) AssertRing(again, -0.2, 0, 0.28, -0.42, "unflagged again");
    }

    // ---- Omissions: never a box, never cached, retried each render ---------------------------------------------

    private static byte[] RiggedWeights() {
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) };
        return MeshTestAssets.Asset([MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, 0], [0.5, 0.5, 0]).With("Weights", new byte[] { 1, 0xff, 0xff, 0xff })]);
    }

    public static IEnumerable<TestCaseData> OmittedMeshes() {
        foreach (var name in new[] { "invalid-index", "nan-domain", "huge-bounds-truncated-position", "oversized-descriptor", "negative-offset", "truncated-zlib", "unrecognized-encoding", "low-only", "decompression-bomb" })
            yield return new TestCaseData(name, MeshTestAssets.FixtureBytes(name + ".llmesh"), MeshAssetType).SetName("Omitted_" + name);
        yield return new TestCaseData("rigged-weights", RiggedWeights(), MeshAssetType).SetName("Omitted_rigged_weights");
        yield return new TestCaseData("rigged-skin-block", MeshTestAssets.Asset([MeshTestAssets.Quad()], new LlsdMap().With("skin", new LlsdMap().With("offset", 9).With("size", 9))), MeshAssetType).SetName("Omitted_rigged_skin");
        yield return new TestCaseData("future-version", MeshTestAssets.Asset([MeshTestAssets.Quad()], new LlsdMap().With("version", 1000)), MeshAssetType).SetName("Omitted_future_version");
        yield return new TestCaseData("wrong-asset-type-texture", MeshTestAssets.FixtureBytes("high-only.llmesh"), (sbyte)0).SetName("Omitted_wrong_asset_type_0");
        yield return new TestCaseData("wrong-asset-type-sculpt-number", MeshTestAssets.FixtureBytes("high-only.llmesh"), (sbyte)5).SetName("Omitted_wrong_asset_type_5");
        yield return new TestCaseData("missing", null, MeshAssetType).SetName("Omitted_missing");
    }

    [TestCaseSource(nameof(OmittedMeshes))]
    public async Task InvalidMissingOrUnsupportedMeshesAreOmittedWithoutBoxFallbackAndRetriedOnEveryRender(string reason, byte[] data, sbyte type) {
        var assets = new SculptRenderTests.Assets();
        var id = data == null ? Guid.NewGuid() : assets.Add(data, type).Id;
        var prim = MeshPrim(id, 0, Center, Hundred, entry: Solid(Red));
        await using var cache = new TextureCache(assets.Read);
        var renderer = new OBBRenderer(Fixtures.Config("."), cache);
        for (int round = 1; round <= 2; ++round) {
            using var bitmap = new DirectBitmap(256, 256);
            await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, bitmap);
            if (round == 1) Fixtures.Review("mesh-omitted-" + reason + ".png", bitmap.Bitmap);
            Assert.That(AllPixels(bitmap).Where(p => p.Color != Terrain).Take(3).ToArray(), Is.Empty, reason);
            Assert.That(bitmap.Bitmap.GetPixel(128, 128), Is.EqualTo(Terrain), "the prim's bounding box would have covered this pixel");
            Assert.That(assets.Reads, Is.EqualTo(round), "the failure is never remembered: every render reads and judges again");
            Assert.That(cache.PendingMeshCount, Is.Zero);
        }
    }

    [Test]
    public async Task HugeBoundsMalformedMeshDoesNotPaintTheMapEvenAtMegaprimScale() {
        var assets = FixtureAssets("huge-bounds-truncated-position.llmesh", out var mesh);
        using var bitmap = await RenderAsync(assets, MeshPrim(mesh.Id, 0, new Vector3(128, 128, 60), new Vector3(2048, 2048, 2048), entry: Solid(Red)));
        Assert.That(AllPixels(bitmap).All(p => p.Color == Terrain), Is.True);
    }

    [Test]
    public async Task TransportFailureFailsTheRenderInsteadOfOmittingTheMesh() {
        await using var cache = new TextureCache((_, _) => throw new IOException("whip down"));
        using var bitmap = new DirectBitmap(256, 256);
        var prim = MeshPrim(Guid.NewGuid(), 0, Center, Hundred, entry: Solid(Red));
        await Assert.ThrowsAsync<IOException>(() => new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, bitmap));
    }

    [Test]
    public async Task OffRegionAndNonPrimMeshesAreSkippedBeforeTheirAssetIsRead() {
        var assets = FixtureAssets("high-only.llmesh", out var mesh);
        using var bitmap = await RenderAsync(assets,
            MeshPrim(mesh.Id, 0, new Vector3(-100, 128, 60), new Vector3(40, 40, 10)), MeshPrim(mesh.Id, 0, new Vector3(128, 500, 60), new Vector3(40, 40, 10)));
        Assert.That(assets.Reads, Is.Zero);
        var notPrim = MeshPrim(mesh.Id, 0, Center, Hundred, entry: Solid(Red));
        Fixtures.Set(notPrim, "Shape", PrimShape.Box with { PCode = 255 });
        using var skipped = await RenderAsync(assets, notPrim);
        Assert.That(assets.Reads, Is.Zero);
        Assert.That(AllPixels(skipped).All(p => p.Color == Terrain), Is.True);
    }

    // ---- Materials blobs: unchanged in step 5a -----------------------------------------------------------------------

    [Test]
    public async Task MeshPrimsCarryingAMaterialsBlobRenderExactlyAsWithoutOneBecauseMaterialsAreNotReadYet() {
        var assets = FixtureAssets("high-only.llmesh", out var mesh);
        var plain = MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(Green, Red, Blue));
        var withBlob = MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(Green, Red, Blue));
        Fixtures.Set(withBlob, "Materials", File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", "materials", "mask128.pb")));
        using var first = await RenderAsync(assets, plain); using var second = await RenderAsync(assets, withBlob);
        Assert.That(AllPixels(second).Select(p => p.Color), Is.EqualTo(AllPixels(first).Select(p => p.Color)));
        Assert.That(At(second, 0, 0), Is.EqualTo(SKColors.Red));
    }

    // ---- Planar mapping needs a source normal ----------------------------------------------------------------------------

    [Test]
    public async Task PlanarMappedFacesWithoutReliableSourceNormalsAreOmittedWhileDefaultMappedFacesDraw() {
        var assets = new SculptRenderTests.Assets();
        var noNormals = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType);
        var entry = Solid(Red);
        using (var drawn = await RenderAsync(assets, MeshPrim(noNormals.Id, 0, Center, Hundred, entry: entry))) Assert.That(At(drawn, 0, 0), Is.EqualTo(SKColors.Red));
        var planar = Solid(Red); planar.DefaultTexture.TexMapType = MappingType.Planar;
        using (var omitted = await RenderAsync(assets, MeshPrim(noNormals.Id, 0, Center, Hundred, entry: planar)))
            Assert.That(AllPixels(omitted).All(p => p.Color == Terrain), Is.True, "no viewer-equivalent normal fallback is proven: omit, never guess");
        // With unit source normals the same planar face draws.
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (65535, 65535, 0), (0, 65535, 0) };
        var withNormals = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Face(points, [0, 1, 2, 0, 2, 3], [-0.5, -0.5, 0], [0.5, 0.5, 0], null, null, null,
            points.Select(_ => (32768, 32768, 65535)).ToList())]), MeshAssetType);
        using (var drawn = await RenderAsync(assets, MeshPrim(withNormals.Id, 0, Center, Hundred, entry: planar))) Assert.That(At(drawn, 0, 0), Is.EqualTo(SKColors.Red));
    }

    // ---- Budget ------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ThousandsOfSmallMeshPrimsCompleteUnderTheRasterBudgetWithTheControlMeshDrawn() {
        var assets = new SculptRenderTests.Assets();
        // 512 triangles per mesh (16 x 16 planar cells) is far above the budget for 3,249 prims; the footprint rule reduces it.
        var grid = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Grid(16, step: 4095)]), MeshAssetType);
        var blue = Solid(Blue); var red = Solid(Red);
        var prims = new List<Prim>();
        for (int i = 0; i < 57; ++i)
            for (int j = 0; j < 57; ++j)
                prims.Add(MeshPrim(grid.Id, 0, new Vector3(20 + 3.9f * i, 20 + 3.9f * j, 60), new Vector3(20, 20, 20), entry: blue));
        Assert.That(prims.Count, Is.GreaterThanOrEqualTo(3000));
        // The control comes first: the asset-derived prims of one render share half of the raster budget and
        // later ones are omitted in prim order (see MeshBudgetRenderTests), so a control placed last could be omitted.
        prims.Insert(0, MeshPrim(grid.Id, 0, new Vector3(10, 10, 100), new Vector3(12, 12, 12), entry: red));
        Assert.That(MeshSimplifier.DetailForFootprint(20), Is.EqualTo(0));
        await using var cache = new TextureCache(assets.Read);
        using var bitmap = new DirectBitmap(256, 256);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var renderer = new OBBRenderer(Fixtures.Config("."), cache);
        await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap);
        TestContext.Out.WriteLine($"{prims.Count} mesh prims rendered in {clock.ElapsedMilliseconds} ms; share {renderer.LastAssetShare}");
        Assert.That(assets.Reads, Is.EqualTo(1), "one shared read/parse/simplification serves every prim at this detail");
        Assert.That(bitmap.Bitmap.GetPixel(10, 245), Is.EqualTo(SKColors.Red), "the control mesh is drawn");
        Assert.That(AllPixels(bitmap).Count(p => p.Color == SKColors.Blue), Is.GreaterThan(3000));
        Fixtures.Review("mesh-thousands.png", bitmap.Bitmap);
    }

    [Test]
    public async Task ADenseMeshIsReducedToItsFootprintDetailAndAllDetailsDrawTheSameSilhouette() {
        // A 129 x 129 planar grid (32,768 triangles, 16,641 vertices) with a rectangular hole: small footprints get fewer
        // triangles, large ones the full simplified mesh; the hole and the outline are identical at every detail.
        var assets = new SculptRenderTests.Assets();
        var grid = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Grid(128, 0, (ix, iy) => ix >= 40 && ix < 60 && iy >= 30 && iy < 70)]), MeshAssetType);
        var images = new List<DirectBitmap>();
        try {
            foreach (var scale in new[] { 20f, 60f, 100f, 200f }) {
                images.Add(await RenderAsync(assets, MeshPrim(grid.Id, 0, new Vector3(128, 128, 60), new Vector3(scale, scale, 10), entry: Solid(Red))));
                Fixtures.Review($"mesh-dense-hole-{scale}.png", images[^1].Bitmap);
                var bitmap = images[^1];
                // Hole x in [40,60)/128 - .5 = [-.1875,-.03125], y in [30,70)/128 - .5 = [-.2656,.0469] of the prim.
                double hx = (-0.1875 + -0.03125) / 2 * scale, hy = (-0.2656 + 0.0469) / 2 * scale;
                Assert.That(bitmap.Bitmap.GetPixel((int)Math.Floor(128 + hx), (int)Math.Floor(128 - hy)), Is.EqualTo(Terrain), $"hole at scale {scale}");
                Assert.That(bitmap.Bitmap.GetPixel((int)Math.Floor(128 + 0.3 * scale), (int)Math.Floor(128 - 0.3 * scale)), Is.EqualTo(SKColors.Red), $"solid at scale {scale}");
                Assert.That(bitmap.Bitmap.GetPixel((int)Math.Floor(128 + 0.55 * scale), 128), Is.EqualTo(Terrain), $"outside at scale {scale}");
            }
        }
        finally { foreach (var image in images) image.Dispose(); }
    }

    [Test]
    public async Task CancelledRenderThrowsAndTheNextRenderSucceedsFromAFreshLoad() {
        var assets = FixtureAssets("high-only.llmesh", out var mesh);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        await using var cache = new TextureCache(async (id, ct) => {
            if (Interlocked.Increment(ref reads) == 1) { readStarted.SetResult(); await gate.Task.WaitAsync(ct); }
            return assets.Map[id];
        });
        var renderer = new OBBRenderer(Fixtures.Config("."), cache);
        var prim = MeshPrim(mesh.Id, 0, Center, Hundred, entry: Faces(Green, Red, Blue));
        using var cancel = new CancellationTokenSource();
        using var first = new DirectBitmap(256, 256);
        var pending = renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, first, cancel.Token);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(60));
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => pending);
        gate.SetResult();
        await cache.DrainMeshesAsync();
        using var second = new DirectBitmap(256, 256);
        await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, second);
        Assert.That(At(second, 0, 0), Is.EqualTo(SKColors.Red));
    }
}

/// <summary>Bounded mesh asset reads: retry, cancellation, persistence authority, shared decoder slots and disposal draining.</summary>
[TestFixture, Category("Rendering")]
public class MeshCacheTests {
    private const sbyte MeshAssetType = 49;
    private static StratusAsset Asset(string fixture = "high-only.llmesh", sbyte type = MeshAssetType) =>
        new() { Id = Guid.NewGuid(), Type = type, Data = MeshTestAssets.FixtureBytes(fixture) };

    private static async Task Eventually(Func<bool> condition) {
        for (int i = 0; i < 400 && !condition(); ++i) await Task.Delay(10);
        Assert.That(condition(), Is.True, "condition was not reached");
    }

    /// <summary>Limits whose checkpoint blocks the work (inside cleanup) until released: a deterministic stand-in for a long parse.</summary>
    private sealed class Gate {
        internal readonly ManualResetEventSlim Entered = new(false), Release = new(false);
        internal MeshLimits Limits => MeshLimits.Default with {
            Checkpoint = (stage, n) => { if (stage == MeshStage.Cleanup && n == 0 && !Entered.IsSet) { Entered.Set(); Release.Wait(TimeSpan.FromSeconds(60)); } }
        };
    }

    [Test]
    public async Task FailedLoadIsRetriedAndOnlyTheSuccessIsMemoized() {
        var asset = Asset(); int reads = 0;
        await using var textures = new TextureCache((id, _) => ++reads == 1 ? throw new IOException("transport") : Task.FromResult(asset));
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync);
        await Assert.ThrowsAsync<IOException>(() => cache.GetMeshAsync(asset.Id, 3));
        Assert.That(cache.CachedCount, Is.Zero); Assert.That(cache.PendingCount, Is.Zero); Assert.That(textures.PendingMeshCount, Is.Zero);
        var mesh = await cache.GetMeshAsync(asset.Id, 3);
        Assert.That(mesh, Is.Not.Null); Assert.That(reads, Is.EqualTo(2));
        Assert.That(await cache.GetMeshAsync(asset.Id, 3), Is.SameAs(mesh));
        Assert.That(reads, Is.EqualTo(2), "the success is served from memory");
        Assert.That(textures.CachedCount, Is.Zero, "geometry never enters the color cache");
    }

    [Test]
    public async Task MissingWrongTypeAndInvalidAssetsAreOmittedButRetriedAndNeverPersistedOrCachedAsSuccess() {
        var good = Asset(); var corrupt = new StratusAsset { Id = good.Id, Type = MeshAssetType, Data = MeshTestAssets.FixtureBytes("invalid-index.llmesh") };
        var wrongType = new StratusAsset { Id = good.Id, Type = 0, Data = good.Data };
        StratusAsset current = null; int reads = 0, persisted = 0;
        await using var textures = new TextureCache((_, _) => { ++reads; return Task.FromResult(current); }, persist: _ => ++persisted);
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync);
        Assert.That(await cache.GetMeshAsync(good.Id, 3), Is.Null);       // missing
        foreach (var bad in new[] { corrupt, wrongType, corrupt }) { current = bad; Assert.That(await cache.GetMeshAsync(good.Id, 3), Is.Null); }
        Assert.That(cache.CachedCount, Is.Zero); Assert.That(reads, Is.EqualTo(4)); Assert.That(persisted, Is.Zero, "unusable meshes are never persisted");
        current = good;
        Assert.That(await cache.GetMeshAsync(good.Id, 3), Is.Not.Null);
        Assert.That(reads, Is.EqualTo(5)); Assert.That(persisted, Is.EqualTo(1)); Assert.That(cache.CachedCount, Is.EqualTo(1));
    }

    [Test]
    public async Task SoleCallerCancellingMidWorkLeavesNothingMemoizedOrPersistedAndTheNextCallRetries() {
        var asset = Asset(); var gate = new Gate(); int reads = 0, persisted = 0;
        await using var textures = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); }, persist: _ => Interlocked.Increment(ref persisted)) { MeshLimits = gate.Limits };
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync);
        using var cancel = new CancellationTokenSource();
        var call = cache.GetMeshAsync(asset.Id, 3, cancel.Token);
        await Task.Run(() => gate.Entered.Wait(TimeSpan.FromSeconds(60)));
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => call);
        gate.Release.Set();
        await textures.DrainMeshesAsync();
        Assert.That(persisted, Is.Zero, "the late read had no live waiter: it has no persistence authority");
        Assert.That(cache.CachedCount, Is.Zero, "a load nobody waited for is not recorded as a success");
        textures.MeshLimits = MeshLimits.Default;
        Assert.That(await cache.GetMeshAsync(asset.Id, 3), Is.Not.Null);
        Assert.That(reads, Is.EqualTo(2)); Assert.That(persisted, Is.EqualTo(1));
    }

    [Test]
    public async Task SurvivingWaiterAuthorizesPersistenceWhenAnotherWaiterCancelsMidWork() {
        var asset = Asset(); var gate = new Gate(); int reads = 0, persisted = 0;
        await using var textures = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); }, persist: _ => Interlocked.Increment(ref persisted)) { MeshLimits = gate.Limits };
        using var cancel = new CancellationTokenSource();
        var leaving = textures.GetMeshAsync(asset.Id, 3, cancel.Token);
        await Task.Run(() => gate.Entered.Wait(TimeSpan.FromSeconds(60)));
        var surviving = textures.GetMeshAsync(asset.Id, 3);
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => leaving);
        Assert.That(surviving.IsCompleted, Is.False, "the shared work keeps serving the surviving waiter");
        gate.Release.Set();
        Assert.That(await surviving, Is.Not.Null);
        Assert.That(reads, Is.EqualTo(1), "one read for both callers"); Assert.That(persisted, Is.EqualTo(1));
    }

    [Test]
    public async Task ConcurrentCallersShareOneReadAndOneCancellationNeverStarvesTheOthers() {
        var asset = Asset(); var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, persisted = 0;
        await using var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; }, persist: _ => Interlocked.Increment(ref persisted));
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync);
        var sources = Enumerable.Range(0, 6).Select(_ => new CancellationTokenSource()).ToArray();
        var calls = sources.Select(source => cache.GetMeshAsync(asset.Id, 3, source.Token)).ToArray();
        await Eventually(() => textures.PendingMeshCount == 1 && reads == 1);
        for (int i = 0; i < 3; ++i) sources[i].Cancel();
        foreach (var call in calls.Take(3)) await Assert.CatchAsync<OperationCanceledException>(() => call);
        Assert.That(calls.Skip(3).All(call => !call.IsCompleted), Is.True);
        gate.SetResult();
        var meshes = await Task.WhenAll(calls.Skip(3));
        Assert.That(meshes.Distinct().Count(), Is.EqualTo(1)); Assert.That(meshes[0], Is.Not.Null);
        Assert.That(reads, Is.EqualTo(1)); Assert.That(persisted, Is.EqualTo(1)); Assert.That(cache.CachedCount, Is.EqualTo(1));
        foreach (var source in sources) source.Dispose();
    }

    [Test]
    public async Task CallerArrivingAfterEveryWaiterLeftStartsAFreshFlightBecauseTheAbandonedOneWasCancelled() {
        var asset = Asset(); var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, persisted = 0;
        await using var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; }, persist: _ => Interlocked.Increment(ref persisted));
        using var first = new CancellationTokenSource();
        var abandoned = textures.GetMeshAsync(asset.Id, 3, first.Token);
        await Eventually(() => reads == 1);
        first.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => abandoned);
        var late = textures.GetMeshAsync(asset.Id, 3);
        gate.SetResult();
        Assert.That(await late, Is.Not.Null);
        Assert.That(reads, Is.EqualTo(2), "the abandoned flight was cancelled, so the late caller's read is its own");
        Assert.That(persisted, Is.EqualTo(1), "only the live late caller authorized persistence");
    }

    [Test]
    public async Task WhenTheLastWaiterLeavesTheFlightIsCancelledAndFreesItsSlotWhileANewCallerStartsAFreshOneDeterministically() {
        var asset = new StratusAsset { Id = Guid.NewGuid(), Type = MeshAssetType, Data = MeshTestAssets.Asset([MeshTestAssets.Grid(16, step: 4095)]) };
        var gate = new Gate(); int reads = 0, persisted = 0, simplifyReached = 0; // 512 planar triangles: detail 0 must simplify
        var limits = gate.Limits with { Checkpoint = (stage, n) => {
            gate.Limits.Checkpoint(stage, n);                                    // blocks the first flight inside cleanup, once
            if (stage == MeshStage.Simplify && n == 0) Interlocked.Increment(ref simplifyReached);
        } };
        // One uninterrupted simplification of this asset hits the Simplify stage's first checks exactly this many times.
        int perFlight = 0;
        MeshSimplifier.Simplify(MeshAssetParser.Parse(asset.Data, MeshLimits.Default, CancellationToken.None).Mesh, 0,
            MeshLimits.Default with { Checkpoint = (stage, n) => { if (stage == MeshStage.Simplify && n == 0) ++perFlight; } }, CancellationToken.None, out _);
        Assert.That(perFlight, Is.GreaterThan(0));
        var secondRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var textures = new TextureCache((_, _) => { if (Interlocked.Increment(ref reads) == 2) secondRead.TrySetResult(); return Task.FromResult(asset); },
            maxDecoders: 1, persist: _ => Interlocked.Increment(ref persisted)) { MeshLimits = limits };
        using var cancel = new CancellationTokenSource();
        var first = textures.GetMeshAsync(asset.Id, 0, cancel.Token);
        await Task.Run(() => gate.Entered.Wait(TimeSpan.FromSeconds(60)));       // flight 1 holds the only decoder slot, blocked mid-work
        cancel.Cancel();                                                         // its last (sole) waiter leaves: flight 1 is cancelled
        await Assert.CatchAsync<OperationCanceledException>(() => first);
        // While flight 1 is still blocked, a new caller must get its own flight (its own read), never the cancelled one.
        var second = textures.GetMeshAsync(asset.Id, 0);
        await secondRead.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.That(second.IsCompleted, Is.False, "the fresh flight waits for the decoder slot, not for a cancellation");
        gate.Release.Set();                                                      // flight 1 resumes at its next check and must stop
        Assert.That(await second, Is.Not.Null);
        await textures.DrainMeshesAsync();
        Assert.That(textures.PendingMeshCount, Is.Zero);
        Assert.That(textures.DecoderSlotsAvailable, Is.EqualTo(1), "the abandoned flight released the shared decoder slot");
        Assert.That(reads, Is.EqualTo(2)); Assert.That(persisted, Is.EqualTo(1), "only the fresh flight's live waiter authorized persistence");
        Assert.That(simplifyReached, Is.EqualTo(perFlight), "only the fresh flight simplified: the cancelled one stopped at its next check, before simplification");
        // A surviving waiter keeps the flight alive when another leaves (covered by SurvivingWaiterAuthorizesPersistence...).
    }

    [Test]
    public async Task DetailIsPartOfTheCacheKeyDifferentDetailsAreDifferentMeshesAndFlagsNeverEnterTheKey() {
        var asset = new StratusAsset { Id = Guid.NewGuid(), Type = MeshAssetType, Data = MeshTestAssets.Asset([MeshTestAssets.Grid(40)]) };
        int reads = 0;
        await using var textures = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); });
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync);
        var coarse = await cache.GetMeshAsync(asset.Id, 0); var fine = await cache.GetMeshAsync(asset.Id, 3);
        Assert.That(coarse.Triangles.Length, Is.LessThan(fine.Triangles.Length), "detail 0 targets 64 triangles, detail 3 keeps the 3,200-triangle grid");
        Assert.That(fine.Triangles.Length, Is.EqualTo(3200)); Assert.That(cache.CachedCount, Is.EqualTo(2));
        Assert.That(await cache.GetMeshAsync(asset.Id, 0), Is.SameAs(coarse));
        Assert.That(reads, Is.EqualTo(2));
        // Detail 4 is the 3D structure bake's tier (ADR 0060); the first value past it is refused.
        Assert.That(MeshSimplifier.BakeDetail, Is.EqualTo(4));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cache.GetMeshAsync(asset.Id, MeshSimplifier.BakeDetail + 1));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cache.GetMeshAsync(asset.Id, -1));
        Assert.That(await cache.GetMeshAsync(Guid.Empty, 3), Is.Null);
        // Sculpt entry points never serve a mesh reference.
        Assert.That(await cache.GetSculptAsync(new SculptReference(asset.Id, 5, false, false)), Is.Null);
        Assert.That(reads, Is.EqualTo(2));
    }

    [Test]
    public async Task CapacityBoundsTheLruAcrossMeshKeys() {
        var asset = Asset(); int reads = 0;
        await using var textures = new TextureCache((_, _) => { ++reads; return Task.FromResult(asset); });
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync, capacity: 2);
        foreach (int detail in new[] { 0, 1, 2 }) Assert.That(await cache.GetMeshAsync(asset.Id, detail), Is.Not.Null);
        Assert.That(cache.CachedCount, Is.EqualTo(2)); Assert.That(reads, Is.EqualTo(3));
        await cache.GetMeshAsync(asset.Id, 2); await cache.GetMeshAsync(asset.Id, 1);
        Assert.That(reads, Is.EqualTo(3));
        await cache.GetMeshAsync(asset.Id, 0);
        Assert.That(reads, Is.EqualTo(4), "the least recently used key was evicted");
    }

    [Test]
    public async Task MeshDecodesUseTheSharedDecoderSemaphoreAndPersistRunsInsideTheSlot() {
        var asset = Asset(); int slotsWhilePersisting = -1; TextureCache textures = null;
        textures = new TextureCache((_, _) => Task.FromResult(asset), maxDecoders: 1, persist: _ => slotsWhilePersisting = textures.DecoderSlotsAvailable);
        await using var owner = textures;
        Assert.That(await textures.GetMeshAsync(asset.Id, 3), Is.Not.Null);
        Assert.That(slotsWhilePersisting, Is.Zero, "persistence runs inside the one shared decoder slot");
        Assert.That(textures.DecoderSlotsAvailable, Is.EqualTo(1), "the slot is released");
        // While a mesh holds the only slot a color/sculpt decode cannot start.
        var gate = new Gate(); textures.MeshLimits = gate.Limits;
        var blocked = textures.GetMeshAsync(asset.Id, 3);
        await Task.Run(() => gate.Entered.Wait(TimeSpan.FromSeconds(60)));
        Assert.That(textures.DecoderSlotsAvailable, Is.Zero);
        gate.Release.Set();
        await blocked;
    }

    [Test]
    public async Task ReadDeadlineSurfacesAsTimeoutAndIsNotMemoized() {
        var asset = Asset();
        await using var slow = new TextureCache(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return asset; }, readTimeout: TimeSpan.FromMilliseconds(50));
        await using var healthy = new TextureCache((_, _) => Task.FromResult(asset));
        var current = slow;
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), (id, detail, ct) => current.GetMeshAsync(id, detail, ct));
        await Assert.ThrowsAsync<TimeoutException>(() => cache.GetMeshAsync(asset.Id, 3));
        Assert.That(cache.CachedCount, Is.Zero); Assert.That(cache.PendingCount, Is.Zero);
        current = healthy;
        Assert.That(await cache.GetMeshAsync(asset.Id, 3), Is.Not.Null);
    }

    [Test]
    public async Task DisposalWaitsForAMeshLoadStillParsingAndRefusesNewOnesWithoutPersisting() {
        var asset = Asset(); var gate = new Gate(); int persisted = 0;
        var textures = new TextureCache((_, _) => Task.FromResult(asset), persist: _ => Interlocked.Increment(ref persisted)) { MeshLimits = gate.Limits };
        var load = textures.GetMeshAsync(asset.Id, 3);
        await Task.Run(() => gate.Entered.Wait(TimeSpan.FromSeconds(60)));
        var disposal = textures.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.That(disposal.IsCompleted, Is.False, "disposal must not finish (and dispose the semaphore) under a running mesh load");
        gate.Release.Set();
        await disposal;
        Assert.That(textures.PendingMeshCount, Is.Zero, "disposal completed only after the mesh flight finished");
        await Assert.CatchAsync<OperationCanceledException>(() => load);
        Assert.That(persisted, Is.Zero);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => textures.GetMeshAsync(asset.Id, 3));
    }

    [Test]
    public async Task DisposalRacingAMeshLoadNeverThrowsObjectDisposed() {
        var asset = Asset();
        for (int i = 0; i < 50; ++i) {
            var textures = new TextureCache((_, _) => Task.FromResult(asset));
            var load = textures.GetMeshAsync(asset.Id, 3);
            if (i % 2 == 1) await Task.Yield();
            await textures.DisposeAsync();
            Assert.That(textures.PendingMeshCount, Is.Zero);
            try { Assert.That(await load, Is.Not.Null); } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task JoinerBetweenLastLeaveAndCancelStartsAFreshFlightInsteadOfInheritingTheCancellation() {
        var mesh = await Pipeline();
        var release = new TaskCompletionSource<GeometryMesh>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0; var started = new SemaphoreSlim(0);
        var cache = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), async (_, _, ct) => { Interlocked.Increment(ref loads); started.Release(); return await release.Task.WaitAsync(ct); });
        var asset = Guid.NewGuid();
        Task<GeometryMesh> joiner = null;
        cache.AfterLastWaiterLeft = _ => joiner = cache.GetMeshAsync(asset, 3);
        using var cancel = new CancellationTokenSource();
        var first = cache.GetMeshAsync(asset, 3, cancel.Token);
        Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(60)), Is.True);
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => first);
        Assert.That(joiner, Is.Not.Null);
        Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(60)), Is.True, "the joiner started its own flight");
        release.SetResult(mesh);
        Assert.That(await joiner, Is.Not.Null);
        Assert.That(loads, Is.EqualTo(2)); Assert.That(cache.PendingCount, Is.Zero);
    }

    private static Task<GeometryMesh> Pipeline() {
        var parsed = MeshAssetParser.Parse(MeshTestAssets.FixtureBytes("high-only.llmesh"), MeshLimits.Default, CancellationToken.None);
        var simplified = MeshSimplifier.Simplify(parsed.Mesh, 3, MeshLimits.Default, CancellationToken.None, out _);
        return Task.FromResult(MeshGeometryBuilder.Build(simplified));
    }

    [Test]
    public async Task ParseAndSimplificationRunInsideTheWorkNotJustBeforeItAcancelledStopTokenCancelsAMidWorkLoad() {
        // Disposal cancels the stop token while the checkpoint holds the work inside cleanup; once released the work itself
        // observes the cancellation at its next check instead of running to completion.
        var asset = Asset("high-only.llmesh"); var gate = new Gate(); int persisted = 0; bool completedWork = false;
        var limits = gate.Limits with { Checkpoint = (stage, n) => { gate.Limits.Checkpoint(stage, n); if (stage == MeshStage.Simplify) completedWork = true; } };
        var textures = new TextureCache((_, _) => Task.FromResult(asset), persist: _ => Interlocked.Increment(ref persisted)) { MeshLimits = limits };
        var load = textures.GetMeshAsync(asset.Id, 3);
        await Task.Run(() => gate.Entered.Wait(TimeSpan.FromSeconds(60)));
        var disposal = textures.DisposeAsync().AsTask();
        gate.Release.Set();
        await disposal;
        await Assert.CatchAsync<OperationCanceledException>(() => load);
        Assert.That(completedWork, Is.False, "the cancelled work stopped at its next check, before simplification began");
        Assert.That(persisted, Is.Zero);
    }
}

/// <summary>
/// The per-render asset-triangle share (sculpts and meshes together), and the render-local negative set for
/// meshes already judged unusable. Regions here exceeded the 262,144-triangle raster budget before and aborted the tile.
/// </summary>
[TestFixture, Category("Rendering"), NonParallelizable]
public class MeshBudgetRenderTests {
    private const sbyte MeshAssetType = 49;
    private static readonly SKColor Terrain = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();

    private static Primitive.TextureEntry Solid(Color4 color) {
        var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = color;
        return entry;
    }

    private static readonly Color4 Red = new(1f, 0f, 0f, 1f), Blue = new(0f, 0f, 1f, 1f);

    private static IEnumerable<(int X, int Y, SKColor Color)> AllPixels(DirectBitmap bitmap) {
        for (int y = 0; y < bitmap.Height; ++y) for (int x = 0; x < bitmap.Width; ++x) yield return (x, y, bitmap.Bitmap.GetPixel(x, y));
    }

    /// <summary>Saddle z = 6 ix iy over the whole unit square: every cell is non-planar, so nothing can ever be collapsed.</summary>
    private static LlsdMap Saddle(int cells) {
        int n = cells + 1, step = 65535 / cells;
        var points = new List<(int, int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy < n; ++iy) for (int ix = 0; ix < n; ++ix) points.Add((ix * step, iy * step, 6 * ix * iy));
        for (int iy = 0; iy < cells; ++iy)
            for (int ix = 0; ix < cells; ++ix) { int a = iy * n + ix; indices.AddRange([a, a + 1, a + n + 1, a, a + n + 1, a + n]); }
        return MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
    }

    /// <summary>Row-major grid of prims on a pitch; prim i sits at column i%columns, row i/columns, centred in its cell.</summary>
    private static (float X, float Y) Cell(int index, int columns, float pitch, float origin = 0) =>
        (origin + pitch * (index % columns) + pitch / 2, origin + pitch * (index / columns) + pitch / 2);

    private static SKColor PixelAtWorld(DirectBitmap bitmap, float x, float y) => bitmap.Bitmap.GetPixel((int)Math.Floor(x), (int)Math.Floor(256 - y));

    private static Prim SculptPrim(Guid asset, Vector3 position, Vector3 scale) {
        var prim = ShapeRenderTests.Prim(PrimShape.Box, position, scale, entry: Solid(Red));
        Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(asset, 1));
        return prim;
    }

    private static Prim Control(float x, float y) =>
        ShapeRenderTests.Prim(PrimShape.Box, new Vector3(x, y, 100), new Vector3(6, 6, 6), entry: Solid(Red));

    [Test]
    public void TheShareIsHalfOfTheRasterizersOwnTriangleBudgetReadNotCopied() {
        int budget = SurfaceRasterizer.MaxTriangles;
        Assert.That(budget, Is.EqualTo(262_144));
        Assert.That(OBBRenderer.DefaultAssetTriangleShare, Is.EqualTo(budget / 2));
    }

    private static async Task<(DirectBitmap Bitmap, (long Triangles, int Omitted) Share)> Render(TextureCache cache, int share, IEnumerable<Prim> prims) {
        var renderer = new OBBRenderer(Fixtures.Config("."), cache) { AssetTriangleShare = share };
        var bitmap = new DirectBitmap(256, 256);
        try { await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap); }
        catch (Exception error) { bitmap.Dispose(); error.Data["counted"] = renderer.LastAssetShare.Triangles; throw; }
        return (bitmap, renderer.LastAssetShare);
    }

    private static async Task AssertAbortsWithoutTheShare(TextureCache cache, List<Prim> prims) {
        // Before the budget was shared the same region exceeded the rasterizer's triangle budget and failed the whole tile.
        try {
            var (bitmap, share) = await Render(cache, int.MaxValue, prims);
            bitmap.Dispose();
            Assert.Fail($"expected the unshared region to exceed the raster budget; counted {share.Triangles} asset triangles");
        }
        catch (InvalidOperationException error) {
            Assert.That(error.Message, Does.Contain("budget"));
            TestContext.Out.WriteLine($"unshared abort after {error.Data["counted"]} counted asset triangles");
        }
    }

    [Test]
    public async Task CurvedMeshesThatCannotBeCollapsedNoLongerAbortTheTileTheFirstDrawAndLaterOnesAreOmittedInPrimOrder() {
        var assets = new SculptRenderTests.Assets();
        var mesh = assets.Add(MeshTestAssets.Asset([Saddle(60)]), MeshAssetType);                         // 7,200 triangles, exact
        // Three stacked layers (blue, lime, then blue again, rising in z) of 6 x 6 prims of 40 px, in layer-major prim order:
        // about 108 x 3,100 counted triangles is above the 262,144 budget, while the share (131,072) lets only the first layer and
        // a few prims of the second through. Layer colors tell which prims were drawn.
        var layerColor = new[] { Blue, new Color4(0f, 1f, 0f, 1f), new Color4(1f, 1f, 0f, 1f) };
        var prims = Enumerable.Range(0, 108).Select(i => { var (x, y) = Cell(i % 36, 6, 40, 8); return MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(x, y, 60 + 5 * (i / 36)), new Vector3(40, 40, 10), entry: Solid(layerColor[i / 36])); }).ToList();
        prims.Add(Control(250, 250));
        await using var cache = new TextureCache(assets.Read);
        await AssertAbortsWithoutTheShare(cache, prims);
        var (bitmap, share) = await Render(cache, OBBRenderer.DefaultAssetTriangleShare, prims);
        using (bitmap) {
            Fixtures.Review("mesh-share-curved.png", bitmap.Bitmap);
            TestContext.Out.WriteLine($"counted {share.Triangles}, omitted {share.Omitted}");
            Assert.That(share.Triangles, Is.LessThanOrEqualTo(OBBRenderer.DefaultAssetTriangleShare));
            Assert.That(share.Omitted, Is.GreaterThan(0));
            SKColor At(int i) => PixelAtWorld(bitmap, Cell(i, 6, 40, 8).X, Cell(i, 6, 40, 8).Y);
            Assert.That(Enumerable.Range(0, 36).All(i => At(i) != Terrain), Is.True, "the whole first layer is drawn");
            // Deterministic prefix: of the second layer, prim k is drawn iff every earlier prim was; the third layer never fits.
            var second = Enumerable.Range(0, 36).Select(i => At(i) == SKColors.Lime).ToArray();
            int firstOmitted = Array.IndexOf(second, false);
            Assert.That(firstOmitted, Is.InRange(1, 35), "some of the second layer drew and then the share ran out");
            Assert.That(second.Skip(firstOmitted).Any(d => d), Is.False, "no later prim fits once the share is spent");
            Assert.That(Enumerable.Range(0, 36).Any(i => At(i) == SKColors.Yellow), Is.False, "the third layer was omitted entirely");
            Assert.That(PixelAtWorld(bitmap, 250, 250), Is.EqualTo(SKColors.Red), "a parametric control after them still draws");
        }
    }

    [Test]
    public async Task BoundaryHeavyPlanarMeshesAreOmittedInPrimOrderInsteadOfAbortingTheTile() {
        var assets = new SculptRenderTests.Assets();
        // 129 x 129 planar grid: all 512 boundary vertices stay locked, so even the smallest detail keeps about 536 triangles.
        var mesh = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Grid(128)]), MeshAssetType);
        var prims = Enumerable.Range(0, 1800).Select(i => { var (x, y) = Cell(i % 900, 30, 8); return MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(x, y, 60 + 5 * (i / 900)), new Vector3(8, 8, 8), entry: Solid(Blue)); }).ToList();
        prims.Add(Control(250, 250));
        await using var cache = new TextureCache(assets.Read);
        await AssertAbortsWithoutTheShare(cache, prims);
        var (bitmap, share) = await Render(cache, OBBRenderer.DefaultAssetTriangleShare, prims);
        using (bitmap) {
            Fixtures.Review("mesh-share-boundary-heavy.png", bitmap.Bitmap);
            Assert.That(share.Omitted, Is.GreaterThan(0)); Assert.That(share.Triangles, Is.LessThanOrEqualTo(OBBRenderer.DefaultAssetTriangleShare));
            Assert.That(PixelAtWorld(bitmap, Cell(0, 30, 8).X, Cell(0, 30, 8).Y), Is.EqualTo(SKColors.Blue));
            Assert.That(PixelAtWorld(bitmap, Cell(899, 30, 8).X, Cell(899, 30, 8).Y), Is.EqualTo(Terrain));
            Assert.That(PixelAtWorld(bitmap, 250, 250), Is.EqualTo(SKColors.Red));
        }
    }

    [Test]
    public async Task ARegionMixingSculptsAndMeshesCompletesAndPublishesWithTheLaterPrimsOmitted() {
        var assets = new SculptRenderTests.Assets();
        var sphere = assets.Add("sculpts/sphere-32.jp2");
        var mesh = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Grid(128)]), MeshAssetType);
        var prims = new List<Prim>();
        // 400 sculpts of 80 px stacked at the centre (16 sides each, a few hundred counted triangles apiece) ...
        for (int i = 0; i < 400; ++i)
            prims.Add(SculptPrim(sphere.Id, new Vector3(128 + (i % 5), 128 + (i % 7), 100), new Vector3(80, 80, 40)));
        // ... then 480 boundary-heavy meshes in a bottom and a top band, clear of the sculpts.
        for (int i = 0; i < 1440; ++i) {
            int layer = i / 480, slot = i % 480;
            float x = 8 + 8 * (slot % 30), y = (slot < 240 ? 8 : 184) + 8 * ((slot % 240) / 30);
            prims.Add(MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(x + 4, y + 4, 60 + 5 * layer), new Vector3(8, 8, 8), entry: Solid(Blue)));
        }
        prims.Add(Control(250, 128));
        await using var cache = new TextureCache(assets.Read);
        await AssertAbortsWithoutTheShare(cache, prims);
        var (bitmap, share) = await Render(cache, OBBRenderer.DefaultAssetTriangleShare, prims);
        using (bitmap) {
            Fixtures.Review("mesh-share-mixed.png", bitmap.Bitmap);
            TestContext.Out.WriteLine($"counted {share.Triangles}, omitted {share.Omitted}");
            Assert.That(share.Triangles, Is.LessThanOrEqualTo(OBBRenderer.DefaultAssetTriangleShare)); Assert.That(share.Omitted, Is.GreaterThan(0));
            Assert.That(PixelAtWorld(bitmap, 128, 128), Is.EqualTo(SKColors.Red), "the sculpts (first in prim order) are drawn");
            Assert.That(PixelAtWorld(bitmap, 12, 12), Is.EqualTo(SKColors.Blue), "the first mesh is drawn");
            Assert.That(PixelAtWorld(bitmap, 8 + 8 * 29 + 4, 184 + 8 * 7 + 4), Is.EqualTo(Terrain), "the last mesh of the first layer was omitted");
            Assert.That(PixelAtWorld(bitmap, 250, 128), Is.EqualTo(SKColors.Red), "the parametric control still draws");
            // Publication: the finished tile is written through the production writer and reads back.
            using var folder = new TextureDetailTests.TemporaryFolder();
            new TileImageWriter(Fixtures.Config(folder.Path)).WriteTile(0, 0, 1, Guid.NewGuid(), bitmap.Bitmap);
            string published = Directory.EnumerateFiles(folder.Path, "map-1-0-0-objects.png", SearchOption.AllDirectories).Single();
            using var readBack = SKBitmap.Decode(published);
            Assert.That(readBack.GetPixel(250, 128), Is.EqualTo(SKColors.Red));
        }
        // Same prims, same result: the omission is deterministic.
        var (again, shareAgain) = await Render(cache, OBBRenderer.DefaultAssetTriangleShare, prims);
        using (again) { Assert.That(shareAgain, Is.EqualTo(share)); }
    }

    [Test]
    public async Task ParametricPrimsAreNotCountedAgainstTheShareAndTheExistingGenuineBudgetStillApplies() {
        var assets = new SculptRenderTests.Assets();
        var prims = Enumerable.Range(0, 50).Select(i => ShapeRenderTests.Prim(PrimShape.Box, new Vector3(20 + 4 * i, 128, 60), new Vector3(3, 3, 3), entry: Solid(Red))).ToList();
        await using var cache = new TextureCache(assets.Read);
        var (bitmap, share) = await Render(cache, 0, prims);   // a zero share would omit every asset prim; parametric ones are untouched
        using (bitmap) {
            Assert.That(share, Is.EqualTo((0L, 0)));
            Assert.That(PixelAtWorld(bitmap, 20 + 4 * 25, 128), Is.EqualTo(SKColors.Red));
        }
    }

    // ---- F3: render-local negative set --------------------------------------------------------------------------------

    private static (string[] Messages, T Result) CaptureWarnings<T>(Func<T> action) {
        var repository = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository(typeof(TextureCache).Assembly);
        var appender = new log4net.Appender.MemoryAppender();
        var logger = (log4net.Repository.Hierarchy.Logger)log4net.LogManager.GetLogger(typeof(TextureCache).Assembly, typeof(TextureCache)).Logger;
        var level = logger.Level; var root = repository.Root; var rootLevel = root.Level; var configured = repository.Configured;
        logger.Level = log4net.Core.Level.Warn;
        appender.ActivateOptions(); root.AddAppender(appender); root.Level = log4net.Core.Level.Warn; repository.Configured = true; repository.RaiseConfigurationChanged(EventArgs.Empty);
        try { var result = action(); return (appender.GetEvents().Select(e => e.RenderedMessage).ToArray(), result); }
        finally { root.RemoveAppender(appender); root.Level = rootLevel; logger.Level = level; repository.Configured = configured; }
    }

    private static byte[] RiggedWeights() {
        var points = new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) };
        return MeshTestAssets.Asset([MeshTestAssets.Face(points, [0, 1, 2], [-0.5, -0.5, 0], [0.5, 0.5, 0]).With("Weights", new byte[] { 1, 0xff, 0xff, 0xff })]);
    }

    [TestCase("rigged", 1)]
    [TestCase("over-the-triangle-cap", 2)]
    [TestCase("unsupported-domain", 3)]
    public async Task FiftyIdenticalValidButOmittedMeshesCostOneReadOneParseAndOneWarningPerRenderAndNothingCarriesOver(string kind, int which) {
        var assets = new SculptRenderTests.Assets();
        byte[] data = which switch {
            1 => RiggedWeights(),
            2 => MeshTestAssets.Asset([Saddle(100)]),                                  // 20,000 triangles of curved geometry: cannot be bounded
            _ => MeshTestAssets.Asset([MeshTestAssets.Face(new (int, int, int)[] { (0, 0, 0), (65535, 0, 0), (0, 65535, 0) }, [0, 1, 2], [-0.9, -0.5, 0], [0.5, 0.5, 0])]),
        };
        var asset = assets.Add(data, MeshAssetType);
        var good = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Quad()]), MeshAssetType);
        var prims = Enumerable.Range(0, 50).Select(i => MeshRenderTests.MeshPrim(asset.Id, 0, new Vector3(20 + 4 * i, 40, 60), new Vector3(3, 3, 3), entry: Solid(Red))).ToList();
        prims.Add(MeshRenderTests.MeshPrim(good.Id, 0, new Vector3(128, 128, 60), new Vector3(20, 20, 10), entry: Solid(Blue)));
        await using var cache = new TextureCache(assets.Read);
        var renderer = new OBBRenderer(Fixtures.Config("."), cache);
        for (int round = 1; round <= 2; ++round) {
            var (messages, bitmap) = CaptureWarnings(() => {
                var b = new DirectBitmap(256, 256);
                renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, b).GetAwaiter().GetResult();
                return b;
            });
            using (bitmap) {
                Assert.That(assets.Reads, Is.EqualTo(round + 1), $"{kind}: the omitted asset is read once per render (not fifty times) and the valid mesh once in total, from memory afterwards ({round})");
                Assert.That(messages.Count(m => m.Contains(asset.Id.ToString())), Is.EqualTo(1), $"{kind}: exactly one warning per render");
                Assert.That(PixelAtWorld(bitmap, 128, 128), Is.EqualTo(SKColors.Blue), "the valid mesh still draws");
                Assert.That(PixelAtWorld(bitmap, 20, 40), Is.EqualTo(Terrain));
            }
        }
        // The negative set is render-local: a fresh render retried the asset (reads doubled above) and nothing was cached.
        Assert.That(cache.PendingMeshCount, Is.Zero);
    }
}

