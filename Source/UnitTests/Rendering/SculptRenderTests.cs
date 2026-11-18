using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// Production-path sculpt renders (OBBRenderer -> AssetGeometryCache -> TextureCache -> CoreJ2K decode ->
/// SculptMesher -> SurfaceRasterizer) with pixel oracles that do not call the mesher: closed-form
/// coordinate maps from the fixture generator, hand-derived facing parity, analytic ellipses/annuli, and
/// the generator's own asymmetric texture formula. See SculptMeshTests for the orientation derivation.
/// </summary>
[TestFixture, Category("Rendering")]
public class SculptRenderTests {
    private static readonly SKColor Terrain = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();

    /// <summary>Count byte, little-endian type 0x30, little-endian length 17, canonical UUID bytes, type/flags.</summary>
    internal static byte[] BuildExtraParams(Guid asset, byte typeAndFlags) {
        var bytes = new byte[1 + 6 + 17];
        bytes[0] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(1), 0x30);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(3), 17);
        Assert.That(asset.TryWriteBytes(bytes.AsSpan(7), bigEndian: true, out _), Is.True);
        bytes[23] = typeAndFlags;
        return bytes;
    }

    public sealed class Assets {
        public readonly Dictionary<Guid, StratusAsset> Map = new();
        public int Reads;
        public Task<StratusAsset> Read(Guid id, CancellationToken _) {
            Interlocked.Increment(ref Reads);
            return Task.FromResult(Map.TryGetValue(id, out var asset) ? asset : null);
        }
        public StratusAsset Add(string fixture, sbyte type = 0) {
            var asset = TextureDecodeTests.Asset(fixture); asset.Type = type; Map[asset.Id] = asset; return asset;
        }
        public StratusAsset Add(byte[] data, sbyte type = 0) {
            var asset = new StratusAsset { Id = Guid.NewGuid(), Type = type, Data = data }; Map[asset.Id] = asset; return asset;
        }
    }

    private static Prim SculptPrim(Guid asset, byte typeAndFlags, Vector3 position, Vector3 scale, Quaternion? rotation = null,
            Primitive.TextureEntry entry = null, PrimShape shape = null) {
        var prim = ShapeRenderTests.Prim(shape ?? PrimShape.Box, position, scale, rotation, entry);
        Fixtures.Set(prim, "ExtraParams", BuildExtraParams(asset, typeAndFlags));
        return prim;
    }

    private static async Task<DirectBitmap> RenderAsync(Assets assets, params Prim[] prims) {
        await using var cache = new TextureCache(assets.Read);
        var bitmap = new DirectBitmap(256, 256);
        try { await new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap); }
        catch { bitmap.Dispose(); throw; }
        return bitmap;
    }

    private static Primitive.TextureEntry Solid(Color4 color, Guid? texture = null) {
        var entry = new Primitive.TextureEntry(new UUID(texture ?? Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = color;
        return entry;
    }

    // ---- Asymmetric plane: orientation, UV, mirror and invert --------------------------------------------

    private static readonly SKColor[] Palette = { new(230, 20, 40), new(30, 210, 60), new(40, 70, 240), new(245, 180, 25) };

    /// <summary>The generator's textures/asymmetric-repeat texel at 16x16 image coordinates (row 0 on top).</summary>
    private static SKColor TextureTexel(int x, int y) =>
        x % 4 < 3 && y % 4 < 2 ? Palette[(y / 8) * 2 + x / 8] : new SKColor((byte)(15 + 3 * x), (byte)(25 + 4 * y), 35);

    private static (double P, double Q)[] AxisColumns(bool mirror, bool reverse) =>
        Enumerable.Range(0, 9).Select(c => {
            int source = Math.Min(2 * (reverse ? 8 - c : c), 15);      // x = t*16/8, x=16 clamps for a plane
            double x = source / 15.0 - .5;                              // R = 17x -> R/255 - .5
            return (P: mirror ? -x : x, Q: reverse ? 1 - c / 8.0 : c / 8.0);
        }).OrderBy(s => s.P).ToArray();

    private static (double P, double Q)[] AxisRows() =>
        Enumerable.Range(0, 9).Select(r => {
            int fromBottom = Math.Min(2 * r, 15);                       // viewer rows count from the bottom image row
            return (P: (15 - fromBottom) / 15.0 - .5, Q: 1 - r / 8.0);  // G = 17*(15 - y)
        }).OrderBy(s => s.P).ToArray();

    private static double Interpolate(double p, (double P, double Q)[] samples) {
        for (int k = 0; k + 1 < samples.Length; ++k)
            if (p >= samples[k].P && p <= samples[k + 1].P)
                return samples[k].Q + (p - samples[k].P) / (samples[k + 1].P - samples[k].P) * (samples[k + 1].Q - samples[k].Q);
        return double.NaN;
    }

    // By hand: the fixture plane has G increasing with image rows, so grid rows (bottom image row first) run
    // toward -Y. Viewer front face = col x row = (+X) x (-Y) = -Z for default and mirror (reflection and column
    // reversal cancel); invert and mirror+invert reverse the parity and face +Z. The renderer draws only faces
    // looking up, so the first two are turned over (180 degrees about X) to be visible.
    [TestCase(false, false, "default")]
    [TestCase(true, false, "mirror")]
    [TestCase(false, true, "invert")]
    [TestCase(true, true, "mirror-invert")]
    public async Task AsymmetricPlaneRendersEveryTexelAtTheIndependentlyDerivedPixel(bool mirror, bool invert, string name) {
        bool facesUp = invert, reverse = mirror != invert;
        byte flags = (byte)(3 | (mirror ? 0x80 : 0) | (invert ? 0x40 : 0));
        var columns = AxisColumns(mirror, reverse); var rows = AxisRows();
        var assets = new Assets(); var sculpt = assets.Add("sculpts/plane-16.jp2"); var texture = assets.Add("textures/asymmetric-repeat.jp2");
        var entry = Solid(Color4.White, texture.Id);

        using (var hidden = await RenderAsync(assets, SculptPrim(sculpt.Id, flags, new Vector3(128, 128, 60), new Vector3(64, 64, 20),
                facesUp ? new Quaternion(1, 0, 0, 0) : null, entry)))
            Assert.That(AllPixels(hidden).All(p => p.Color == Terrain), Is.True, $"{name}: the back face is culled, never replaced by a box.");

        using var bitmap = await RenderAsync(assets, SculptPrim(sculpt.Id, flags, new Vector3(128, 128, 60), new Vector3(64, 64, 20),
            facesUp ? null : new Quaternion(1, 0, 0, 0), entry));
        Fixtures.Review($"sculpt-plane-{name}.png", bitmap.Bitmap);
        int checkedInside = 0; var mismatches = new List<string>();
        foreach (var (px, py, actual) in AllPixels(bitmap)) {
            double localX = (px + .5 - 128) / 64, worldY = 256 - (py + .5);
            double localY = facesUp ? (worldY - 128) / 64 : (128 - worldY) / 64;
            bool inside = Math.Abs(localX) <= .5 - 2 / 64.0 && Math.Abs(localY) <= .5 - 2 / 64.0;
            bool outside = Math.Abs(localX) >= .5 + 2 / 64.0 || Math.Abs(localY) >= .5 + 2 / 64.0;
            if (outside) { if (actual != Terrain) mismatches.Add($"outside ({px},{py}) {actual}"); continue; }
            if (!inside) continue;
            double u = Interpolate(localX, columns), v = Interpolate(localY, rows);
            double tu = u * 16, tv = v * 16;
            if (Math.Abs(tu - Math.Round(tu)) < 1e-4 || Math.Abs(tv - Math.Round(tv)) < 1e-4) continue;
            var expected = TextureTexel(Math.Min(15, (int)tu), Math.Min(15, (int)tv));
            ++checkedInside;
            if (actual != expected) mismatches.Add($"({px},{py}) u={u:F4} v={v:F4} expected {expected} got {actual}");
        }
        Assert.That(checkedInside, Is.GreaterThan(3000));
        Assert.That(mismatches, Is.Empty, string.Join("\n", mismatches.Take(10)));
    }

    [Test]
    public async Task AlphaZeroSculptMapStillDrivesGeometryIdenticallyToTheOpaqueMap() {
        var assets = new Assets();
        var opaque = assets.Add("sculpts/plane-16.jp2"); var invisible = assets.Add("sculpts/plane-alpha-zero-16.jp2");
        Prim Make(Guid id) => SculptPrim(id, 3, new Vector3(128, 128, 60), new Vector3(64, 64, 20), new Quaternion(1, 0, 0, 0));
        using var first = await RenderAsync(assets, Make(opaque.Id)); using var second = await RenderAsync(assets, Make(invisible.Id));
        Fixtures.Review("sculpt-plane-alpha-zero.png", second.Bitmap);
        int drawn = AllPixels(first).Count(p => p.Color != Terrain);
        Assert.That(drawn, Is.InRange(3900, 4096));
        Assert.That(AllPixels(second).Select(p => p.Color), Is.EqualTo(AllPixels(first).Select(p => p.Color)));
    }

    private static IEnumerable<(int X, int Y, SKColor Color)> AllPixels(DirectBitmap bitmap) {
        for (int y = 0; y < bitmap.Height; ++y) for (int x = 0; x < bitmap.Width; ++x) yield return (x, y, bitmap.Bitmap.GetPixel(x, y));
    }

    // ---- Sphere, torus, cylinder silhouettes ------------------------------------------------------------

    private static double Ellipse(int px, int py, double cx, double cy, double rx, double ry) =>
        Math.Sqrt(Math.Pow((px + .5 - cx) / rx, 2) + Math.Pow((256 - (py + .5) - cy) / ry, 2));

    [Test]
    public async Task SphereRendersItsGeneratingEllipseAndSharesDepthWithParametricPrims() {
        var assets = new Assets(); var sphere = assets.Add("sculpts/sphere-32.jp2");
        // Fixture sphere radii (.4,.3,.45); the prim is 60x60x40 centered at z100, so the dome tops out at z118.
        var sculpt = SculptPrim(sphere.Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40), entry: Solid(new Color4(1f, 0f, 0f, 1f)));
        // A parametric slab above the dome hides the middle; one below it is covered by the dome.
        var above = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 140), new Vector3(20, 20, 2), entry: Solid(new Color4(0f, 0f, 1f, 1f)));
        var below = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(200, 128, 90), new Vector3(20, 20, 2), entry: Solid(new Color4(0f, 1f, 0f, 1f)));
        var sphereOnLowSlab = SculptPrim(sphere.Id, 1, new Vector3(200, 128, 100), new Vector3(60, 60, 40), entry: Solid(new Color4(1f, 0f, 0f, 1f)));
        using var bitmap = await RenderAsync(assets, sculpt, above, below, sphereOnLowSlab);
        Fixtures.Review("sculpt-sphere-depth.png", bitmap.Bitmap);
        foreach (int center in new[] { 128, 200 })
            foreach (var (px, py, color) in AllPixels(bitmap)) {
                if (center == 200 && px < 164 || center == 128 && px >= 164) continue;
                double rho = Ellipse(px, py, center, 128, 24, 18);
                if (rho < .88 && !(center == 128 && Math.Abs(px + .5 - 128) < 11 && Math.Abs(py + .5 - 128) < 11))
                    Assert.That(color, Is.EqualTo(SKColors.Red), $"center {center} ({px},{py}) inside the ellipse");
                else if (rho > 1.12 && !(center == 200 && Math.Abs(px + .5 - 200) < 12 && Math.Abs(py + .5 - 128) < 12))
                    Assert.That(color, Is.EqualTo(Terrain), $"center {center} ({px},{py}) outside the ellipse");
            }
        Assert.That(bitmap.Bitmap.GetPixel(128, 128), Is.EqualTo(SKColors.Blue), "The slab above the dome occludes it.");
        Assert.That(bitmap.Bitmap.GetPixel(200, 128), Is.EqualTo(SKColors.Red), "The dome occludes the slab beneath it.");
    }

    [TestCase(false, "default")]
    [TestCase(true, "invert")]
    public async Task TorusRendersAnAnnulusWithAnOpenCenterForBothFrontFaces(bool invert, string name) {
        var assets = new Assets(); var torus = assets.Add("sculpts/torus-32.jp2");
        using var bitmap = await RenderAsync(assets, SculptPrim(torus.Id, (byte)(2 | (invert ? 0x40 : 0)),
            new Vector3(128, 128, 100), new Vector3(80, 80, 40), entry: Solid(new Color4(1f, 0f, 0f, 1f))));
        Fixtures.Review($"sculpt-torus-{name}.png", bitmap.Bitmap);
        // Fixture: radius .28+.12cos, Y scaled .8; tube Z +-.18. Outer ellipse (32 x 25.6), inner (12.8 x 10.24).
        int ring = 0, hole = 0;
        foreach (var (px, py, color) in AllPixels(bitmap)) {
            double outer = Ellipse(px, py, 128, 128, 32, 25.6), inner = Ellipse(px, py, 128, 128, 12.8, 10.24);
            if (inner > 1.25 && outer < .85) { Assert.That(color, Is.EqualTo(SKColors.Red), $"ring ({px},{py})"); ++ring; }
            else if (inner < .75 || outer > 1.15) { Assert.That(color, Is.EqualTo(Terrain), $"hole/outside ({px},{py})"); ++hole; }
        }
        Assert.That(ring, Is.GreaterThan(900)); Assert.That(hole, Is.GreaterThan(60000));
    }

    // By hand: the fixture cylinder's radius grows with the image row (z too), grid rows run bottom image row
    // first, so the viewer front face looks inward and up: the flared inner wall is seen from above by default
    // and the outside-facing invert variant is culled completely.
    [Test]
    public async Task CylinderDefaultShowsItsInwardFacingFlareAndInvertIsCulled() {
        var assets = new Assets(); var cylinder = assets.Add("sculpts/cylinder-32.jp2");
        Prim Make(byte flags) => SculptPrim(cylinder.Id, flags, new Vector3(128, 128, 100), new Vector3(100, 100, 40), entry: Solid(new Color4(1f, 0f, 0f, 1f)));
        using (var inverted = await RenderAsync(assets, Make(4 | 0x40)))
            Assert.That(AllPixels(inverted).All(p => p.Color == Terrain), Is.True);
        using var bitmap = await RenderAsync(assets, Make(4));
        Fixtures.Review("sculpt-cylinder-default.png", bitmap.Bitmap);
        int wall = 0;
        foreach (var (px, py, color) in AllPixels(bitmap)) {
            double radius = Ellipse(px, py, 128, 128, 100, 100); // fraction of the 100 m scale
            if (radius > .28 && radius < .34) { Assert.That(color, Is.EqualTo(SKColors.Red), $"wall ({px},{py})"); ++wall; }
            else if (radius < .20 || radius > .42) Assert.That(color, Is.EqualTo(Terrain), $"open ({px},{py})");
        }
        Assert.That(wall, Is.GreaterThan(900));
    }

    // Facing under the viewer rules (derived by hand, see SculptMeshTests): the fixture plane faces down (culled
    // from above by default and mirror, visible when inverted or turned over); the cylinder and torus are
    // inside-out, so the cylinder is visible from above only by default (its invert is culled) while the closed
    // torus shows upward faces either way; the sphere faces outward. One visible render per type follows.
    [TestCase("plane", 3, 0x40, false, "invert, no rotation: faces +Z")]
    [TestCase("plane", 3, 0, true, "default turned over 180 degrees about X")]
    [TestCase("cylinder", 4, 0, false, "default: inward flare faces up")]
    [TestCase("cylinder", 4, 0x40, true, "invert turned over: its outward flare faces up")]
    [TestCase("torus", 2, 0x40, false, "invert: outward top of the tube")]
    [TestCase("sphere", 1, 0, false, "default: outward dome")]
    public async Task EachFixtureTypeHasAVisibleFaceUpVariant(string kind, int type, int flags, bool turnedOver, string why) {
        var assets = new Assets(); var map = assets.Add($"sculpts/{kind}-32.jp2");
        using var bitmap = await RenderAsync(assets, SculptPrim(map.Id, (byte)(type | flags), new Vector3(128, 128, 100),
            new Vector3(kind == "cylinder" ? 100 : kind == "plane" ? 64 : 80, kind == "cylinder" ? 100 : kind == "plane" ? 64 : 80, 40),
            turnedOver ? new Quaternion(1, 0, 0, 0) : null, Solid(new Color4(1f, 0f, 0f, 1f))));
        Fixtures.Review($"sculpt-faceup-{kind}-{flags:x2}{(turnedOver ? "-turned" : "")}.png", bitmap.Bitmap);
        int drawn = AllPixels(bitmap).Count(p => p.Color == SKColors.Red);
        Assert.That(drawn, Is.GreaterThan(500), why);
        Assert.That(AllPixels(bitmap).All(p => p.Color == SKColors.Red || p.Color == Terrain), Is.True);
        // The centre of the plane/sphere is covered; the cylinder and torus keep an open centre.
        bool covered = bitmap.Bitmap.GetPixel(128, 128) == SKColors.Red;
        Assert.That(covered, Is.EqualTo(kind is "plane" or "sphere"), why);
    }

    // ---- Texture-entry variants on face 0 ------------------------------------------------------------------

    private static (int Checked, List<string> Mismatches) CheckPlane(DirectBitmap bitmap, bool mirror, bool invert, bool facesUp,
            Func<double, double, (double U, double V)> entryTransform, Func<SKColor, SKColor> shade) {
        bool reverse = mirror != invert;
        var columns = AxisColumns(mirror, reverse); var rows = AxisRows();
        int checkedInside = 0; var mismatches = new List<string>();
        foreach (var (px, py, actual) in AllPixels(bitmap)) {
            double localX = (px + .5 - 128) / 64, worldY = 256 - (py + .5);
            double localY = facesUp ? (worldY - 128) / 64 : (128 - worldY) / 64;
            bool inside = Math.Abs(localX) <= .5 - 2 / 64.0 && Math.Abs(localY) <= .5 - 2 / 64.0;
            bool outside = Math.Abs(localX) >= .5 + 2 / 64.0 || Math.Abs(localY) >= .5 + 2 / 64.0;
            if (outside) { if (actual != Terrain) mismatches.Add($"outside ({px},{py}) {actual}"); continue; }
            if (!inside) continue;
            var (u, v) = entryTransform(Interpolate(localX, columns), Interpolate(localY, rows));
            double tu = (u - Math.Floor(u)) * 16, tv = (v - Math.Floor(v)) * 16;
            if (Math.Abs(tu - Math.Round(tu)) < 1e-3 || Math.Abs(tv - Math.Round(tv)) < 1e-3) continue;
            var expected = shade(TextureTexel(Math.Min(15, (int)tu), Math.Min(15, (int)tv)));
            ++checkedInside;
            if (actual != expected) mismatches.Add($"({px},{py}) expected {expected} got {actual}");
        }
        return (checkedInside, mismatches);
    }

    // Viewer transform restated in image rows (FaceTextureSampler documents the same conjugation): rotate about
    // the centre, scale by the signed repeats, then offset; V offset is subtracted because rows run downward.
    private static Func<double, double, (double, double)> Te(double ru, double rv, double ou, double ov, double rotation) => (u, v) => {
        double du = u - .5, dv = v - .5, c = Math.Cos(rotation), s = Math.Sin(rotation);
        return ((c * du - s * dv) * ru + ou + .5, (s * du + c * dv) * rv - ov + .5);
    };

    private static SKColor Blend(SKColor source, byte alpha, SKColor destination) => new(
        (byte)((source.Red * alpha + destination.Red * (255 - alpha) + 127) / 255),
        (byte)((source.Green * alpha + destination.Green * (255 - alpha) + 127) / 255),
        (byte)((source.Blue * alpha + destination.Blue * (255 - alpha) + 127) / 255));

    public static IEnumerable<TestCaseData> EntryVariants() {
        yield return new TestCaseData("repeat-offset", 2f, 1f, .25f, .125f, 0f, 255, 255, 255, 255).SetName("TeVariant_RepeatAndOffset");
        yield return new TestCaseData("negative-repeat", -1f, 2f, 0f, 0f, 0f, 255, 255, 255, 255).SetName("TeVariant_NegativeRepeat");
        yield return new TestCaseData("rotated", 1f, 1f, 0f, 0f, 1.57079632679f, 255, 255, 255, 255).SetName("TeVariant_QuarterTurn");
        yield return new TestCaseData("tint", 1f, 1f, 0f, 0f, 0f, 255, 0, 255, 255).SetName("TeVariant_MagentaTint");
        yield return new TestCaseData("alpha", 1f, 1f, 0f, 0f, 0f, 255, 255, 255, 128).SetName("TeVariant_HalfAlpha");
    }

    [TestCaseSource(nameof(EntryVariants))]
    public async Task SculptFaceZeroHonoursRepeatOffsetRotationTintAndAlpha(string name, float ru, float rv, float ou, float ov,
            float rotation, int r, int g, int b, int a) {
        var assets = new Assets(); var sculpt = assets.Add("sculpts/plane-16.jp2"); var texture = assets.Add("textures/asymmetric-repeat.jp2");
        var entry = new Primitive.TextureEntry(new UUID(texture.Id));
        var face = entry.DefaultTexture; face.RepeatU = ru; face.RepeatV = rv; face.OffsetU = ou; face.OffsetV = ov; face.Rotation = rotation;
        face.RGBA = new Color4((byte)r, (byte)g, (byte)b, (byte)a);
        // Invert faces up with no rotation, so grid rows run toward -Y and world pixels need no extra turn.
        using var bitmap = await RenderAsync(assets, SculptPrim(sculpt.Id, 3 | 0x40, new Vector3(128, 128, 60), new Vector3(64, 64, 20), entry: entry));
        Fixtures.Review($"sculpt-te-{name}.png", bitmap.Bitmap);
        // The sampler's own float arithmetic for tint bytes and alpha (see TextureSamplingTests).
        var tint = face.RGBA; byte alpha = (byte)(tint.A * 255);
        Func<SKColor, SKColor> shade = texel => {
            var tinted = new SKColor((byte)((int)(tint.R * 255f) * texel.Red / 255), (byte)((int)(tint.G * 255f) * texel.Green / 255),
                (byte)((int)(tint.B * 255f) * texel.Blue / 255));
            return alpha == 255 ? tinted : Blend(tinted, alpha, Terrain);
        };
        var (checkedInside, mismatches) = CheckPlane(bitmap, false, true, true, Te(ru, rv, ou, ov, rotation), shade);
        Assert.That(checkedInside, Is.GreaterThan(2500), name);
        Assert.That(mismatches, Is.Empty, string.Join("\n", mismatches.Take(10)));
    }

    // ---- Budget: thousands of small sculpts ------------------------------------------------------------------

    [Test]
    public async Task ThousandsOfSmallSculptsCompleteAndPublishWithTheControlSculptDrawn() {
        var assets = new Assets(); var sphere = assets.Add("sculpts/sphere-32.jp2");
        var blue = Solid(new Color4(0f, 0f, 1f, 1f)); var red = Solid(new Color4(1f, 0f, 0f, 1f));
        var prims = new List<Prim>();
        for (int i = 0; i < 57; ++i)
            for (int j = 0; j < 57; ++j)
                prims.Add(SculptPrim(sphere.Id, 1, new Vector3(20 + 3.9f * i, 20 + 3.9f * j, 60), new Vector3(20, 20, 20), entry: blue));
        Assert.That(prims.Count, Is.GreaterThanOrEqualTo(3000));
        prims.Add(SculptPrim(sphere.Id, 1, new Vector3(10, 10, 100), new Vector3(12, 12, 12), entry: red));
        // These 20 m (20 px) sculpts are large enough for most triangles to cover pixel centers. At the full 16 sides
        // each adds roughly 200 up-facing triangles, so 3,249 of them exceed the 262,144-triangle budget and abort
        // the tile; the footprint rule keeps them at 4 sides (about 16 up-facing each).
        Assert.That(SculptMesher.SidesForFootprint(20), Is.EqualTo(4));
        using var folder = new TextureDetailTests.TemporaryFolder();
        using var bitmap = await RenderAsync(assets, prims.ToArray());
        Assert.That(bitmap.Bitmap.GetPixel(10, 245), Is.EqualTo(SKColors.Red), "the control sculpt is drawn");
        Assert.That(AllPixels(bitmap).Count(p => p.Color == SKColors.Blue), Is.GreaterThan(3000));
        Fixtures.Review("sculpt-thousands.png", bitmap.Bitmap);
        // Publication: the finished tile is written through the production writer and reads back with the control.
        var config = Fixtures.Config(folder.Path);
        new TileImageWriter(config).WriteTile(0, 0, 1, Guid.NewGuid(), bitmap.Bitmap);
        string published = Directory.EnumerateFiles(folder.Path, "map-1-0-0-objects.png", SearchOption.AllDirectories).Single();
        using var readBack = SKBitmap.Decode(published);
        Assert.That(readBack.GetPixel(10, 245), Is.EqualTo(SKColors.Red));
    }

    [Test]
    public void FootprintDetailQuantizesToFourEightAndSixteenSidesAndNeverExceedsTheMapGrid() {
        foreach (var (pixels, sides) in new[] { (0d, 4), (31.99, 4), (32d, 8), (63.99, 8), (64d, 16), (1e9, 16), (double.NaN, 4), (-5d, 4), (double.PositiveInfinity, 16) })
            Assert.That(SculptMesher.SidesForFootprint(pixels), Is.EqualTo(sides), pixels.ToString());
        foreach (var (w, h) in new[] { (16, 16), (8, 8), (32, 32), (64, 32), (4096, 8), (8, 1024) }) {
            var g4 = SculptMesher.GridSize(w, h, 4).Value; var g8 = SculptMesher.GridSize(w, h, 8).Value; var g16 = SculptMesher.GridSize(w, h).Value;
            Assert.That(g4.Rows * g4.Columns, Is.LessThanOrEqualTo(g8.Rows * g8.Columns));
            Assert.That(g8.Rows * g8.Columns, Is.LessThanOrEqualTo(g16.Rows * g16.Columns));
        }
    }

    // ---- Production-shaped map storage: bare codestream, RGB, lossy, cut ------------------------------------

    private static async Task<DecodedTexture> LoadMapAsync(byte[] data) {
        var asset = new StratusAsset { Id = Guid.NewGuid(), Type = 0, Data = data };
        await using var cache = new TextureCache((_, _) => Task.FromResult(asset));
        return await cache.GetSculptMapAsync(asset.Id);
    }

    [TestCase("sculpts/plane-rgb-16.jp2")]
    [TestCase("sculpts/plane-bare-16.j2k")]
    public async Task ThreeComponentLosslessMapsGiveExactlyTheClosedFormPlane(string name) {
        var map = await LoadMapAsync(Fixture(name));
        Assert.That(map, Is.Not.Null, name);
        Assert.That(map.Rgba, Is.EqualTo(SculptMeshTests.PlaneRgba()), "RGB maps decode with alpha 255 and exact coordinates");
        var mesh = SculptMesher.Build(new SculptReference(Guid.NewGuid(), 3, false, false), map);
        Assert.That(mesh.Vertices, Is.EqualTo(SculptMesher.Build(3, false, false, 16, 16, SculptMeshTests.PlaneRgba()).Vertices));
    }

    [Test]
    public async Task LossyMapGeometryStaysWithinTheRecordedDecoderTolerance() {
        using var expected = System.Text.Json.JsonDocument.Parse(Fixture("expected.json"));
        int recorded = expected.RootElement.GetProperty("sculpts/plane-lossy-16.jp2").GetProperty("lossy_max_abs_error_bytes").GetInt32();
        var map = await LoadMapAsync(Fixture("sculpts/plane-lossy-16.jp2"));
        Assert.That(map, Is.Not.Null);
        // Tolerance: the error Pillow/OpenJPEG showed, plus two byte steps for a different decoder's rounding.
        double tolerance = (recorded + 2) / 255.0 + 1e-6;
        var exact = SculptMesher.Build(3, false, false, 16, 16, SculptMeshTests.PlaneRgba());
        var lossy = SculptMesher.Build(new SculptReference(Guid.NewGuid(), 3, false, false), map);
        Assert.That(lossy, Is.Not.Null); Assert.That(lossy.Vertices.Length, Is.EqualTo(exact.Vertices.Length));
        for (int i = 0; i < exact.Vertices.Length; ++i) {
            var d = lossy.Vertices[i].Position - exact.Vertices[i].Position;
            Assert.That(Math.Max(Math.Abs(d.X), Math.Max(Math.Abs(d.Y), Math.Abs(d.Z))), Is.LessThanOrEqualTo(tolerance), $"vertex {i}");
        }
        Assert.That(recorded, Is.GreaterThan(0), "the fixture really is lossy");
    }

    [TestCase("sculpts/plane-rgb-16.jp2")]
    [TestCase("sculpts/plane-bare-16.j2k")]
    public async Task ThreeComponentAndBareCodestreamSculptsRenderIdenticallyToTheFourComponentPlane(string name) {
        var assets = new Assets(); var reference = assets.Add("sculpts/plane-16.jp2"); var variant = assets.Add(Fixture(name));
        Prim Make(Guid id) => SculptPrim(id, 3, new Vector3(128, 128, 60), new Vector3(64, 64, 20), new Quaternion(1, 0, 0, 0));
        using var first = await RenderAsync(assets, Make(reference.Id)); using var second = await RenderAsync(assets, Make(variant.Id));
        Fixtures.Review("sculpt-storage-" + Path.GetFileNameWithoutExtension(name) + ".png", second.Bitmap);
        Assert.That(AllPixels(first).Count(p => p.Color != Terrain), Is.GreaterThan(3900));
        Assert.That(AllPixels(second).Select(p => p.Color), Is.EqualTo(AllPixels(first).Select(p => p.Color)));
    }

    // ADR 0028: a partial or damaged codestream now DECODES (missing data conceals to mid-gray). A cut sculpt map
    // is therefore a usable, if distorted, sculpt: it renders as a sculpt and is never omitted or boxed.
    [TestCase("sculpts/plane-bare-16.j2k", .75)]
    [TestCase("sculpts/plane-rgb-16.jp2", .75)]
    public async Task CutSculptMapDecodesAsASuccessAndRendersAsASculpt(string name, double keep) {
        var bytes = Fixture(name); var cut = bytes[..(int)(bytes.Length * keep)];
        var map = await LoadMapAsync(cut);
        Assert.That(map, Is.Not.Null, "a cut map decodes to a success rather than being omitted");
        Assert.That((map.Width, map.Height), Is.EqualTo((16, 16)));
        var assets = new Assets(); var sculpt = assets.Add(cut);
        // Cut codestreams conceal missing samples as mid-gray, so the surface need not be a clean plane; draw the
        // sculpt both ways up and require one of them to show it, with a sculpt-sized footprint, not a box.
        int drawn = 0;
        foreach (var rotation in new Quaternion?[] { null, new Quaternion(1, 0, 0, 0) }) {
            using var bitmap = await RenderAsync(assets, SculptPrim(sculpt.Id, 3, new Vector3(128, 128, 60), new Vector3(64, 64, 20), rotation));
            Fixtures.Review($"sculpt-cut-{Path.GetFileNameWithoutExtension(name)}-{(rotation.HasValue ? "turned" : "plain")}.png", bitmap.Bitmap);
            drawn += AllPixels(bitmap).Count(p => p.Color != Terrain);
        }
        Assert.That(drawn, Is.GreaterThan(100));
    }

    // Cheap omissions never load the map: a face-0 that is invisible, or a malformed texture entry.
    [Test]
    public async Task InvisibleFaceZeroAndMalformedTextureEntryOmitBeforeTheAssetIsRead() {
        var assets = new Assets(); var sphere = assets.Add("sculpts/sphere-32.jp2");
        var transparent = Solid(new Color4(1f, 0f, 0f, 0f));
        var invisiprim = Solid(Color4.White, Guid.Parse("e97cf410-8e61-7005-ec06-629eba4cd1fb"));
        var malformed = SculptPrim(sphere.Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40));
        Fixtures.Set(malformed, "Texture", new byte[] { 1, 2, 3 });
        using var bitmap = await RenderAsync(assets, SculptPrim(sphere.Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40), entry: transparent),
            SculptPrim(sphere.Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40), entry: invisiprim), malformed);
        Assert.That(assets.Reads, Is.Zero, "no sculpt map was read");
        Assert.That(AllPixels(bitmap).All(p => p.Color == Terrain), Is.True);
    }

    // ---- Omission: every invalid, missing or unsupported sculpt leaves only terrain ----------------------

    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "brief01-fixtures", name));

    private static byte[] Patched(string name, Action<byte[], int, int> patch) {
        var bytes = Fixture(name);
        int ihdr = bytes.AsSpan().IndexOf("ihdr"u8) - 0;
        int siz = bytes.AsSpan().IndexOf(new byte[] { 0xff, 0x4f, 0xff, 0x51 }) + 2;
        Assert.That(ihdr, Is.GreaterThan(0)); Assert.That(siz, Is.GreaterThan(1));
        patch(bytes, ihdr + 4, siz);
        return bytes;
    }

    public static IEnumerable<TestCaseData> OmittedSculpts() {
        yield return new TestCaseData("missing asset", (Func<Assets, byte, Prim>)((assets, _) =>
            SculptPrim(Guid.NewGuid(), 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40)))).SetName("Omitted_MissingAsset");
        yield return new TestCaseData("garbage", (Func<Assets, byte, Prim>)((assets, _) =>
            SculptPrim(assets.Add(new Random(7).GetItems(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(), 4096)).Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40)))).SetName("Omitted_Garbage");
        yield return new TestCaseData("corrupt signature", (Func<Assets, byte, Prim>)((assets, _) => {
            var bytes = Fixture("sculpts/sphere-32.jp2"); bytes[4] ^= 0xff;
            return SculptPrim(assets.Add(bytes).Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40));
        })).SetName("Omitted_CorruptSignature");
        yield return new TestCaseData("oversized dimensions", (Func<Assets, byte, Prim>)((assets, _) => {
            var bytes = Patched("sculpts/sphere-32.jp2", (b, ihdr, siz) => {
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(ihdr), 5000); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(ihdr + 4), 5000);
                BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(siz + 6), 5000); BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(siz + 10), 5000);
            });
            return SculptPrim(assets.Add(bytes).Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40));
        })).SetName("Omitted_OversizedDimensions");
        foreach (int components in new[] { 1, 2, 5 })
            yield return new TestCaseData($"{components} components", (Func<Assets, byte, Prim>)((assets, _) => {
                var bytes = Patched("sculpts/sphere-32.jp2", (b, ihdr, siz) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(siz + 38), (ushort)components));
                return SculptPrim(assets.Add(bytes).Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40));
            })).SetName($"Omitted_{components}Components");
        foreach (sbyte type in new sbyte[] { 19, 49, 1 })
            yield return new TestCaseData($"asset type {type}", (Func<Assets, byte, Prim>)((assets, _) =>
                SculptPrim(assets.Add("sculpts/sphere-32.jp2", type).Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40)))).SetName($"Omitted_AssetType{type}");
        yield return new TestCaseData("constant map has no surface", (Func<Assets, byte, Prim>)((assets, _) =>
            SculptPrim(assets.Add("textures/solid-gray84.jp2").Id, 3, new Vector3(128, 128, 100), new Vector3(60, 60, 40), new Quaternion(1, 0, 0, 0)))).SetName("Omitted_ConstantMap");
        yield return new TestCaseData("shape is not a volume", (Func<Assets, byte, Prim>)((assets, _) =>
            SculptPrim(assets.Add("sculpts/sphere-32.jp2").Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40), shape: PrimShape.Box with { PCode = 95 }))).SetName("Omitted_NotVolume");
    }

    [TestCaseSource(nameof(OmittedSculpts))]
    public async Task InvalidMissingOrUnsupportedSculptsAreOmittedWithoutBoxFallback(string reason, Func<Assets, byte, Prim> make) {
        var assets = new Assets();
        var prim = make(assets, 0);
        using var bitmap = await RenderAsync(assets, prim);
        Fixtures.Review("sculpt-omitted-" + reason.Replace(' ', '-') + ".png", bitmap.Bitmap);
        Assert.That(AllPixels(bitmap).Where(p => p.Color != Terrain).Take(3).ToArray(), Is.Empty, reason);
        // The prim's own bounding box would have covered this pixel.
        Assert.That(bitmap.Bitmap.GetPixel(128, 128), Is.EqualTo(Terrain));
    }

    // Type 5 (mesh) reads the asset to learn its type; its omissions are asserted in MeshRenderTests.
    [TestCase((byte)0, 0, Description = "type zero is malformed")]
    [TestCase((byte)6, 0)]
    [TestCase((byte)7, 0)]
    [TestCase((byte)0x3f, 0)]
    public async Task MeshAndUnknownSculptTypesAreOmittedWithoutReadingTheAsset(byte typeAndFlags, int expectedReads) {
        var assets = new Assets(); var sphere = assets.Add("sculpts/sphere-32.jp2");
        using var bitmap = await RenderAsync(assets, SculptPrim(sphere.Id, typeAndFlags, new Vector3(128, 128, 100), new Vector3(60, 60, 40)));
        Assert.That(AllPixels(bitmap).All(p => p.Color == Terrain), Is.True);
        Assert.That(assets.Reads, Is.EqualTo(expectedReads));
    }

    [Test]
    public async Task OffRegionSculptsAreSkippedBeforeTheirAssetIsRead() {
        var assets = new Assets(); var sphere = assets.Add("sculpts/sphere-32.jp2");
        using var bitmap = await RenderAsync(assets,
            SculptPrim(sphere.Id, 1, new Vector3(-100, 128, 100), new Vector3(60, 60, 40)),
            SculptPrim(sphere.Id, 1, new Vector3(128, 400, 100), new Vector3(60, 60, 40)));
        Assert.That(assets.Reads, Is.Zero);
        Assert.That(AllPixels(bitmap).All(p => p.Color == Terrain), Is.True);
    }

    [Test]
    public async Task TransportFailureFailsTheRenderInsteadOfOmittingTheSculpt() {
        var sphere = TextureDecodeTests.Asset("sculpts/sphere-32.jp2");
        await using var cache = new TextureCache((_, _) => throw new IOException("whip down"));
        using var bitmap = new DirectBitmap(256, 256);
        var prim = SculptPrim(sphere.Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40));
        await Assert.ThrowsAsync<IOException>(() => new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, bitmap));
        await Task.CompletedTask;
    }

    [Test]
    public async Task CancelledRenderThrowsAndTheNextRenderSucceedsFromAFreshLoad() {
        var assets = new Assets(); var sphere = assets.Add("sculpts/sphere-32.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cache = new TextureCache(async (id, ct) => {
            if (Interlocked.Increment(ref reads) == 1) { readStarted.SetResult(); await gate.Task.WaitAsync(ct); }
            return assets.Map[id];
        });
        var renderer = new OBBRenderer(Fixtures.Config("."), cache);
        var prim = SculptPrim(sphere.Id, 1, new Vector3(128, 128, 100), new Vector3(60, 60, 40), entry: Solid(new Color4(1f, 0f, 0f, 1f)));
        using var cancel = new CancellationTokenSource();
        using var first = new DirectBitmap(256, 256);
        var pending = renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, first, cancel.Token);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(60));
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => pending);
        gate.SetResult();
        await cache.DrainSculptsAsync();
        using var second = new DirectBitmap(256, 256);
        await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, second);
        Assert.That(second.Bitmap.GetPixel(128, 128), Is.EqualTo(SKColors.Red));
    }
}

/// <summary>Bounded sculpt-geometry cache and sculpt-map reads: retry, cancellation and persistence authority.</summary>
[TestFixture, Category("Rendering")]
public class SculptCacheTests {
    private static SculptReference Reference(Guid id, byte type = 3, bool mirror = false, bool invert = false) => new(id, type, mirror, invert);

    private static async Task Eventually(Func<bool> condition) {
        for (int i = 0; i < 400 && !condition(); ++i) await Task.Delay(10);
        Assert.That(condition(), Is.True, "condition was not reached");
    }

    [Test]
    public async Task FailedLoadIsRetriedAndOnlyTheSuccessIsMemoized() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2"); int reads = 0;
        await using var textures = new TextureCache((id, _) => ++reads == 1 ? throw new IOException("transport") : Task.FromResult(asset));
        var cache = new AssetGeometryCache(textures.GetSculptMapAsync);
        var reference = Reference(asset.Id);
        await Assert.ThrowsAsync<IOException>(() => cache.GetSculptAsync(reference));
        Assert.That(cache.CachedCount, Is.Zero); Assert.That(cache.PendingCount, Is.Zero); Assert.That(textures.PendingSculptCount, Is.Zero);
        var mesh = await cache.GetSculptAsync(reference);
        Assert.That(mesh, Is.Not.Null); Assert.That(reads, Is.EqualTo(2));
        Assert.That(await cache.GetSculptAsync(reference), Is.SameAs(mesh));
        Assert.That(reads, Is.EqualTo(2), "The success is served from memory.");
        Assert.That(textures.CachedCount, Is.Zero, "Coordinate maps never enter the color cache.");
    }

    [Test]
    public async Task MissingAndUndecodableAssetsAreOmittedButRetriedEveryTime() {
        var good = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var corrupt = new InWorldz.Data.Assets.Stratus.StratusAsset { Id = good.Id, Type = 0, Data = good.Data.Select(b => (byte)(b ^ 0x5a)).ToArray() }; // no signature: undecodable
        var current = (InWorldz.Data.Assets.Stratus.StratusAsset)null; int reads = 0; int persisted = 0;
        await using var textures = new TextureCache((_, _) => { ++reads; return Task.FromResult(current); }, persist: _ => ++persisted);
        var cache = new AssetGeometryCache(textures.GetSculptMapAsync);
        var reference = Reference(good.Id);
        Assert.That(await cache.GetSculptAsync(reference), Is.Null);       // missing
        current = corrupt;
        Assert.That(await cache.GetSculptAsync(reference), Is.Null);       // undecodable (a cut stream now decodes)
        Assert.That(await cache.GetSculptAsync(reference), Is.Null);       // still retried, never negative-cached
        Assert.That(cache.CachedCount, Is.Zero); Assert.That(reads, Is.EqualTo(3)); Assert.That(persisted, Is.Zero, "Unusable maps are never persisted.");
        current = good;
        Assert.That(await cache.GetSculptAsync(reference), Is.Not.Null);
        Assert.That(reads, Is.EqualTo(4)); Assert.That(persisted, Is.EqualTo(1));
    }

    [Test]
    public async Task CancelledCallerLeavesNothingMemoizedAndTheNextCallRetries() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, persisted = 0;
        await using var textures = new TextureCache(async (_, ct) => {
            if (Interlocked.Increment(ref reads) == 1) await gate.Task.WaitAsync(ct);
            return asset;
        }, persist: _ => Interlocked.Increment(ref persisted));
        var cache = new AssetGeometryCache(textures.GetSculptMapAsync);
        using var cancel = new CancellationTokenSource();
        var cancelled = cache.GetSculptAsync(Reference(asset.Id), cancel.Token);
        await Eventually(() => textures.PendingSculptCount == 1);
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => cancelled);
        gate.SetResult();
        await textures.DrainSculptsAsync();
        Assert.That(cache.CachedCount, Is.Zero, "A load nobody waited for is not recorded as a success.");
        Assert.That(persisted, Is.Zero, "No live waiter authorized raw persistence.");
        Assert.That(await cache.GetSculptAsync(Reference(asset.Id)), Is.Not.Null);
        Assert.That(reads, Is.EqualTo(2)); Assert.That(persisted, Is.EqualTo(1)); Assert.That(cache.CachedCount, Is.EqualTo(1));
    }

    [Test]
    public async Task ConcurrentCallersShareOneReadAndOneCancellationNeverStarvesTheOthers() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, persisted = 0;
        await using var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; },
            persist: _ => Interlocked.Increment(ref persisted));
        var cache = new AssetGeometryCache(textures.GetSculptMapAsync);
        var sources = Enumerable.Range(0, 6).Select(_ => new CancellationTokenSource()).ToArray();
        var calls = sources.Select(source => cache.GetSculptAsync(Reference(asset.Id), source.Token)).ToArray();
        await Eventually(() => textures.PendingSculptCount == 1 && reads == 1);
        for (int i = 0; i < 3; ++i) sources[i].Cancel();
        foreach (var call in calls.Take(3)) await Assert.CatchAsync<OperationCanceledException>(() => call);
        Assert.That(calls.Skip(3).All(call => !call.IsCompleted), Is.True, "The shared read keeps serving surviving callers.");
        gate.SetResult();
        var meshes = await Task.WhenAll(calls.Skip(3));
        Assert.That(meshes.All(mesh => mesh != null), Is.True);
        Assert.That(meshes.Distinct().Count(), Is.EqualTo(1), "Every survivor sees the same immutable mesh.");
        Assert.That(reads, Is.EqualTo(1)); Assert.That(persisted, Is.EqualTo(1)); Assert.That(cache.CachedCount, Is.EqualTo(1));
        foreach (var source in sources) source.Dispose();
    }

    [Test]
    public async Task CallerArrivingAfterEveryWaiterLeftStillGetsTheSharedReadWithPersistenceAuthority() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, persisted = 0;
        await using var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; },
            persist: _ => Interlocked.Increment(ref persisted));
        // Geometry flights call the map loader from the thread pool. The gate may open only after every
        // flight has registered with the shared read, or a flight that starts late would read again.
        int requested = 0;
        var cache = new AssetGeometryCache((id, ct) => { var read = textures.GetSculptMapAsync(id, ct); Interlocked.Increment(ref requested); return read; });
        using var first = new CancellationTokenSource();
        var abandoned = cache.GetSculptAsync(Reference(asset.Id), first.Token);
        await Eventually(() => reads == 1 && Volatile.Read(ref requested) == 1);
        first.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(() => abandoned);
        var late = cache.GetSculptAsync(Reference(asset.Id));
        await Eventually(() => Volatile.Read(ref requested) == 2);
        gate.SetResult();
        Assert.That(await late, Is.Not.Null);
        Assert.That(reads, Is.EqualTo(1), "The late caller joins the read that is already in flight.");
        Assert.That(persisted, Is.EqualTo(1));
    }

    [Test]
    public async Task DifferentFlagsOfOneAssetShareTheMapReadButNotTheGeometry() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int reads = 0;
        await using var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; });
        int requested = 0;
        var cache = new AssetGeometryCache((id, ct) => { var read = textures.GetSculptMapAsync(id, ct); Interlocked.Increment(ref requested); return read; });
        var calls = new[] { Reference(asset.Id), Reference(asset.Id, mirror: true), Reference(asset.Id, invert: true), Reference(asset.Id, type: 1) }
            .Select(r => cache.GetSculptAsync(r)).ToArray();
        await Eventually(() => reads == 1 && textures.PendingSculptCount == 1 && Volatile.Read(ref requested) == 4);
        gate.SetResult();
        var meshes = await Task.WhenAll(calls);
        Assert.That(reads, Is.EqualTo(1)); Assert.That(meshes.Distinct().Count(), Is.EqualTo(4)); Assert.That(cache.CachedCount, Is.EqualTo(4));
    }

    [Test]
    public async Task CapacityBoundsTheLruAndUnsupportedTypesNeverReadAnything() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2"); int reads = 0;
        await using var textures = new TextureCache((_, _) => { ++reads; return Task.FromResult(asset); });
        var cache = new AssetGeometryCache(textures.GetSculptMapAsync, capacity: 2);
        foreach (byte type in new byte[] { 0, 5, 6, 255 }) Assert.That(await cache.GetSculptAsync(Reference(asset.Id, type)), Is.Null);
        Assert.That(await cache.GetSculptAsync(Reference(Guid.Empty)), Is.Null);
        Assert.That(reads, Is.Zero);
        foreach (byte type in new byte[] { 1, 2, 3 }) Assert.That(await cache.GetSculptAsync(Reference(asset.Id, type)), Is.Not.Null);
        Assert.That(cache.CachedCount, Is.EqualTo(2)); Assert.That(reads, Is.EqualTo(3));
        await cache.GetSculptAsync(Reference(asset.Id, 3)); await cache.GetSculptAsync(Reference(asset.Id, 2));
        Assert.That(reads, Is.EqualTo(3), "The two most recent keys are retained.");
        await cache.GetSculptAsync(Reference(asset.Id, 1));
        Assert.That(reads, Is.EqualTo(4), "The least recently used key was evicted.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new AssetGeometryCache(textures.GetSculptMapAsync, 0));
    }

    [Test]
    public async Task DisposalCancelsPendingSculptLoadsWithoutPersistenceAndRefusesNewOnes() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, persisted = 0;
        var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; },
            persist: _ => Interlocked.Increment(ref persisted));
        var pending = textures.GetSculptMapAsync(asset.Id);
        await Eventually(() => reads == 1);
        var disposal = textures.DisposeAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => pending);
        gate.TrySetResult();
        await disposal;
        Assert.That(textures.PendingSculptCount, Is.Zero, "Disposal completed only after the sculpt load finished.");
        Assert.That(persisted, Is.Zero);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => textures.GetSculptMapAsync(asset.Id));
    }

    [Test]
    public async Task ReadDeadlineSurfacesAsTimeoutAndIsNotMemoized() {
        // The deadline only needs to fire on a reader that never answers; the success leg runs against a second,
        // generously configured cache behind the same geometry cache, so cold decode time cannot race a deadline.
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        await using var slow = new TextureCache(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return asset; },
            readTimeout: TimeSpan.FromMilliseconds(50));
        await using var healthy = new TextureCache((_, _) => Task.FromResult(asset));
        var current = slow;
        var cache = new AssetGeometryCache((id, ct) => current.GetSculptMapAsync(id, ct));
        await Assert.ThrowsAsync<TimeoutException>(() => cache.GetSculptAsync(Reference(asset.Id)));
        Assert.That(cache.CachedCount, Is.Zero); Assert.That(cache.PendingCount, Is.Zero);
        current = healthy;
        Assert.That(await cache.GetSculptAsync(Reference(asset.Id)), Is.Not.Null);
    }

    [Test]
    public async Task DisposalRacingASculptLoadWaitsForItAndNeverThrowsObjectDisposed() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        for (int i = 0; i < 100; ++i) {
            var textures = new TextureCache((_, _) => Task.FromResult(asset));
            var load = textures.GetSculptMapAsync(asset.Id);
            if (i % 2 == 1) await Task.Yield();
            await textures.DisposeAsync(); // returns only after the in-flight sculpt load has finished
            Assert.That(textures.PendingSculptCount, Is.Zero);
            // The load either won the race (a map) or was cancelled by the stop token; never ObjectDisposedException.
            try { Assert.That(await load, Is.Not.Null); } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task DisposalWaitsForALoadStillDecodingBehindABlockedReaderWithoutPersisting() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int persisted = 0;
        var textures = new TextureCache(async (_, _) => { started.SetResult(); await release.Task; readerFinished.SetResult(); return asset; },
            persist: _ => Interlocked.Increment(ref persisted));
        var load = textures.GetSculptMapAsync(asset.Id);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var disposal = textures.DisposeAsync().AsTask();
        // The stop token abandons the uncancellable reader; the load finishes cancelled and disposal completes.
        await disposal;
        await Assert.CatchAsync<OperationCanceledException>(() => load);
        release.SetResult();
        await readerFinished.Task.WaitAsync(TimeSpan.FromSeconds(60)); // the abandoned reader has now returned
        // Persistence can only happen inside the (finished) flight, so nothing is pending that could persist later.
        Assert.That(persisted, Is.Zero);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => textures.GetSculptMapAsync(asset.Id));
    }

    // F1: a caller joining after the last waiter left but before that flight's cancellation is issued must get
    // a fresh flight. The hook runs inside exactly that window, deterministically: no timing involved.
    [Test]
    public async Task JoinerBetweenLastLeaveAndCancelStartsAFreshFlightInsteadOfInheritingTheCancellation() {
        var map = new DecodedTexture(16, 16, SculptMeshTests.PlaneRgba());
        var release = new TaskCompletionSource<DecodedTexture>(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0; var started = new SemaphoreSlim(0);
        var cache = new AssetGeometryCache(async (_, ct) => { Interlocked.Increment(ref loads); started.Release(); return await release.Task.WaitAsync(ct); });
        var reference = Reference(Guid.NewGuid());
        Task<GeometryMesh> joiner = null;
        cache.AfterLastWaiterLeft = _ => joiner = cache.GetSculptAsync(reference);
        using var cancel = new CancellationTokenSource();
        var first = cache.GetSculptAsync(reference, cancel.Token);
        Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(60)), Is.True);
        cancel.Cancel(); // the registration callback runs inline: Leave -> abandon -> hook -> Cancel
        await Assert.CatchAsync<OperationCanceledException>(() => first);
        Assert.That(joiner, Is.Not.Null, "the hook ran in the window");
        Assert.That(await started.WaitAsync(TimeSpan.FromSeconds(60)), Is.True, "the joiner started its own flight");
        release.SetResult(map);
        Assert.That(await joiner, Is.Not.Null, "its own token was never cancelled, so it never sees a cancellation");
        Assert.That(loads, Is.EqualTo(2));
        Assert.That(cache.PendingCount, Is.Zero);
    }

    // F1 (stress form): joiners with live tokens never see cancellation however leaves interleave.
    [Test]
    public async Task LiveCallersNeverSeeCancellationWhileOthersJoinAndLeaveTheSameFlight() {
        var map = new DecodedTexture(16, 16, SculptMeshTests.PlaneRgba());
        var release = new TaskCompletionSource<DecodedTexture>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new AssetGeometryCache(async (_, ct) => await release.Task.WaitAsync(ct));
        var reference = Reference(Guid.NewGuid());
        var live = new List<Task<GeometryMesh>>();
        for (int i = 0; i < 200; ++i) {
            using var cancel = new CancellationTokenSource();
            var leaving = cache.GetSculptAsync(reference, cancel.Token);
            live.Add(cache.GetSculptAsync(reference));
            cancel.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(() => leaving);
        }
        release.SetResult(map);
        foreach (var task in live) Assert.That(await task, Is.Not.Null);
    }

    // F3: sculpt decodes occupy the same decoder slots as color decodes (the operator's decoder limit).
    [Test]
    public async Task SculptDecodesUseTheSharedDecoderSemaphore() {
        var asset = TextureDecodeTests.Asset("sculpts/plane-16.jp2");
        int slotsWhilePersisting = -1; TextureCache textures = null;
        textures = new TextureCache((_, _) => Task.FromResult(asset), maxDecoders: 1,
            persist: _ => slotsWhilePersisting = textures.DecoderSlotsAvailable);
        await using var owner = textures;
        Assert.That(textures.DecoderSlotsAvailable, Is.EqualTo(1));
        Assert.That(await textures.GetSculptMapAsync(asset.Id), Is.Not.Null);
        Assert.That(slotsWhilePersisting, Is.Zero, "persistence runs inside the decode slot, which is the only shared one");
        Assert.That(textures.DecoderSlotsAvailable, Is.EqualTo(1), "the slot is released");
    }

    [Test]
    public async Task GridDetailIsPartOfTheCacheKeyAndDetailsShareOneMapRead() {
        var asset = TextureDecodeTests.Asset("sculpts/sphere-32.jp2");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int reads = 0;
        await using var textures = new TextureCache(async (_, ct) => { Interlocked.Increment(ref reads); await gate.Task.WaitAsync(ct); return asset; });
        int requested = 0;
        var cache = new AssetGeometryCache((id, ct) => { var read = textures.GetSculptMapAsync(id, ct); Interlocked.Increment(ref requested); return read; });
        var reference = Reference(asset.Id, 1);
        var calls = SculptMesher.DetailSides.Select(sides => cache.GetSculptAsync(reference, sides, default)).ToArray();
        await Eventually(() => Volatile.Read(ref requested) == SculptMesher.DetailSides.Length);
        gate.SetResult();
        var meshes = await Task.WhenAll(calls);
        Assert.That(meshes.Select(m => m.Vertices.Length), Is.EqualTo(new[] { 25, 81, 289 }));
        Assert.That(meshes.Select(m => m.Triangles.Length).Max(), Is.LessThanOrEqualTo(512));
        Assert.That(cache.CachedCount, Is.EqualTo(3));
        Assert.That(reads, Is.EqualTo(1), "concurrent details share the in-flight map read");
        var again = await cache.GetSculptAsync(reference, 8, default);
        Assert.That(again, Is.SameAs(meshes[1]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => cache.GetSculptAsync(reference, 5, default));
    }
}
