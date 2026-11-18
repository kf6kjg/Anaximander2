using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// Review 05b F9 gaps: a mask chain from a non-square, non power-of-two source through the sampler under TE rotation, negative
/// repeats, offsets and planar mapping; a malformed Materials blob beside unreferencing faces on parametric and sculpt prims;
/// and a read timeout surfacing as a render failure.
/// </summary>
[TestFixture, Category("Rendering")]
public class MaterialSamplerTests {
    private static readonly SKColor White = SKColors.White;

    private static byte[] NpotSource(out int width, out int height) {
        width = 12; height = 5;
        var random = new Random(77); var rgba = new byte[width * height * 4]; random.NextBytes(rgba);
        for (int i = 0; i < width * height; ++i) rgba[i * 4 + 3] = (byte)(random.Next(3) == 0 ? 255 : random.Next(3) == 0 ? 0 : random.Next(60, 200));
        return rgba;
    }

    private static SKColor Over(double[] rgb, double alpha) => new(
        (byte)Math.Round(rgb[0] * alpha / 255 + 255 * (1 - alpha / 255)), (byte)Math.Round(rgb[1] * alpha / 255 + 255 * (1 - alpha / 255)),
        (byte)Math.Round(rgb[2] * alpha / 255 + 255 * (1 - alpha / 255)));

    /// <summary>Viewer math: native bottom-origin UV, centered rotation, signed repeats, then offsets; converted once to image rows.</summary>
    private static (double U, double V) ViewerTe(double imageU, double imageV, double ru, double rv, double ou, double ov, double rotation) {
        double nativeU = imageU, nativeV = 1 - imageV;
        double du = nativeU - .5, dv = nativeV - .5, c = Math.Cos(rotation), s = Math.Sin(rotation);
        // Rotation is clockwise in native space (pinned by TextureSamplingTests: native (.25,.875) at one quarter turn is (.875,.75)).
        double u = (c * du + s * dv) * ru + .5 + ou, v = (-s * du + c * dv) * rv + .5 + ov;
        return (u, 1 - v);
    }

    private static (int Compared, int Distinct) CheckAgainstOracle(bool planar, double ru, double rv, double ou, double ov, double rotation) {
        var rgba = NpotSource(out int width, out int height);
        var variant = MaskVariantBuilder.Build(width, height, rgba, 128);
        var finest = variant.Levels[^1];
        Assert.That((finest.Width, finest.Height), Is.EqualTo((8, 2)), "12x5 reduces to an 8x2 finest level");
        var entry = new Primitive.TextureEntry(new UUID(Guid.NewGuid()));
        var face = entry.DefaultTexture; face.RGBA = Color4.White; face.RepeatU = (float)ru; face.RepeatV = (float)rv;
        face.OffsetU = (float)ou; face.OffsetV = (float)ov; face.Rotation = (float)rotation;
        if (planar) face.TexMapType = MappingType.Planar;
        var sampler = new FaceTextureSampler(variant.ToTexture(), face);
        // A 64x64 pixel quad centered at (128,128): local x,y in [-.5,.5]. Default mapping spans the image once;
        // planar mapping (unit prim scale, normal +Z) is u = .5 + 2x, v = .5 - 2y (pinned by TextureSamplingTests).
        MeshVertex Vertex(double x, double y) => new(new Vector3((float)x, (float)y, 0), Vector3.UnitZ, new Vector2((float)(x + .5), (float)(.5 - y)));
        var corners = new[] { (-.5, -.5), (.5, -.5), (.5, .5), (-.5, .5) };
        TextureCoordinate Uv((double X, double Y) p) => sampler.Transform(Vertex(p.X, p.Y), Vector3.One);
        var raster = new SurfaceRasterizer(256, 256);
        Vector3 World((double X, double Y) p) => new((float)(128 + 64 * p.X), (float)(128 + 64 * p.Y), 30);
        raster.AddTriangle(World(corners[0]), World(corners[1]), World(corners[2]), Uv(corners[0]), Uv(corners[1]), Uv(corners[2]), sampler);
        raster.AddTriangle(World(corners[2]), World(corners[3]), World(corners[0]), Uv(corners[2]), Uv(corners[3]), Uv(corners[0]), sampler);
        using var image = new DirectBitmap(256, 256); image.Bitmap.Erase(White);
        raster.Draw(Fixtures.Terrain(), image, default);
        int compared = 0; var distinct = new System.Collections.Generic.HashSet<SKColor>();
        for (int py = 98; py < 158; ++py)
            for (int px = 98; px < 158; ++px) {
                double x = (px + .5 - 128) / 64, y = (256 - (py + .5) - 128) / 64;
                double imageU = x + .5, imageV = .5 - y;
                double u, v;
                if (planar) {
                    // Viewer planar projection for normal +Z (see TextureSamplingTests): u = .5 + 2x, v = .5 - 2y, then the TE.
                    (u, v) = (.5 + 2 * x, .5 - 2 * y);
                    (u, v) = ViewerTe(u, v, ru, rv, ou, ov, rotation);
                }
                else (u, v) = ViewerTe(imageU, imageV, ru, rv, ou, ov, rotation);
                double fu = u - Math.Floor(u), fv = v - Math.Floor(v);
                // Stay clear of texel edges, where half-pixel and float rounding legitimately choose either neighbor.
                double edgeU = Math.Abs(fu * finest.Width - Math.Round(fu * finest.Width)), edgeV = Math.Abs(fv * finest.Height - Math.Round(fv * finest.Height));
                if (edgeU < .04 || edgeV < .04) continue;
                int cx = Math.Min((int)(fu * finest.Width), finest.Width - 1), cy = Math.Min((int)(fv * finest.Height), finest.Height - 1);
                var (area, passArea, color) = MaskVariantTests.CellOracle(width, height, rgba, 128, finest.Width, finest.Height, cx, cy);
                double alpha = Math.Round(255 * passArea / area, MidpointRounding.AwayFromZero);
                var actual = image.Bitmap.GetPixel(px, py);
                SKColor expected = alpha == 0 ? White : Over(color.Select(c => c / passArea).ToArray(), alpha);
                string where = $"pixel ({px},{py}) uv=({u:F3},{v:F3}) cell=({cx},{cy}) alpha={alpha}";
                Assert.That(actual.Red, Is.EqualTo(expected.Red).Within(3), where); Assert.That(actual.Green, Is.EqualTo(expected.Green).Within(3), where);
                Assert.That(actual.Blue, Is.EqualTo(expected.Blue).Within(3), where);
                distinct.Add(actual); ++compared;
            }
        return (compared, distinct.Count);
    }

    [TestCase(false, 1.0, 1.0, 0.0, 0.0, 0.0)]
    [TestCase(false, 1.0, 1.0, 0.0, 0.0, Math.PI / 2)]
    [TestCase(false, -1.0, 1.0, 0.0, 0.0, 0.0)]
    [TestCase(false, -2.0, 1.5, .125, -.25, Math.PI / 2)]
    [TestCase(false, 1.0, -1.0, .3, .1, Math.PI)]
    [TestCase(true, 1.0, 1.0, 0.0, 0.0, 0.0)]
    [TestCase(true, -1.0, 2.0, .125, .25, Math.PI / 2)]
    public void AMaskChainFromANonSquareNonPowerOfTwoSourceSamplesTheViewerTransformedTexelThroughTheRasterizer(bool planar, double ru, double rv, double ou, double ov, double rotation) {
        var (compared, distinct) = CheckAgainstOracle(planar, ru, rv, ou, ov, rotation);
        Assert.That(compared, Is.GreaterThan(1000), "enough pixels clear of texel edges were compared");
        Assert.That(distinct, Is.GreaterThanOrEqualTo(3), "transparent, partially covered and opaque cells all occur, so orientation errors change the result");
    }

    // ---- Malformed blob beside unreferencing faces on every kind ------------------------------------------------------------------------

    private static readonly Guid Legacy = MaterialBlobTests.Asymmetric;
    private static readonly byte[] Malformed = [0x0a, 0x7f, 1, 2];

    private static Primitive.TextureEntry Entry(Guid texture, Color4 color, Action<Primitive.TextureEntry> more = null) {
        var entry = new Primitive.TextureEntry(new UUID(texture)); entry.DefaultTexture.RGBA = color; more?.Invoke(entry); return entry;
    }

    [Test]
    public async Task AMalformedBlobOmitsOnlyReferencingFacesOnParametricAndSculptPrims() {
        var blank = Guid.Parse(Texture.BLANK_TEXTURE_ID);
        var assets = new SculptRenderTests.Assets(); var plane = assets.Add("sculpts/plane-16.jp2");
        // Parametric: face 0 is the box top. Faces 1-7 reference a material in a malformed blob, the top does not: it draws.
        var otherFaces = Entry(blank, new Color4(1f, 0f, 0f, 1f), e => { for (uint f = 1; f < 8; ++f) e.CreateFace(f).MaterialID = new UUID(Legacy); });
        var box = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 60), new Vector3(60, 60, 20), null, otherFaces); Fixtures.Set(box, "Materials", Malformed);
        using (var image = await MeshRenderTests.RenderAsync(assets, box)) {
            Fixtures.Review("material-malformed-parametric-unreferenced-top.png", image.Bitmap);
            Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(SKColors.Red), "the unreferencing top face is unaffected");
        }
        // The same prim with the top face referencing the malformed blob omits it.
        var topReferences = Entry(blank, new Color4(1f, 0f, 0f, 1f), e => e.DefaultTexture.MaterialID = new UUID(Legacy));
        var omitted = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 60), new Vector3(60, 60, 20), null, topReferences); Fixtures.Set(omitted, "Materials", Malformed);
        using (var image = await MeshRenderTests.RenderAsync(assets, omitted))
            Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
        // Sculpt: face 0 is the only face; other TE faces reference the malformed blob and are never drawn, so the sculpt draws.
        var sculptEntry = Entry(blank, new Color4(1f, 0f, 0f, 1f), e => { for (uint f = 1; f < 8; ++f) e.CreateFace(f).MaterialID = new UUID(Legacy); });
        var sculpt = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 60), new Vector3(60, 60, 20), null, sculptEntry);
        Fixtures.Set(sculpt, "ExtraParams", SculptRenderTests.BuildExtraParams(plane.Id, 3 | 0x40)); Fixtures.Set(sculpt, "Materials", Malformed);
        using (var image = await MeshRenderTests.RenderAsync(assets, sculpt)) Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(SKColors.Red));
        var sculptRef = Entry(blank, new Color4(1f, 0f, 0f, 1f), e => e.DefaultTexture.MaterialID = new UUID(Legacy));
        var sculptOmitted = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 60), new Vector3(60, 60, 20), null, sculptRef);
        Fixtures.Set(sculptOmitted, "ExtraParams", SculptRenderTests.BuildExtraParams(plane.Id, 3 | 0x40)); Fixtures.Set(sculptOmitted, "Materials", Malformed);
        var readsBefore = assets.Reads;
        using (var image = await MeshRenderTests.RenderAsync(assets, sculptOmitted)) Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
        Assert.That(assets.Reads, Is.EqualTo(readsBefore), "a sculpt whose face 0 is omitted by its material never reads its map");
    }

    // ---- A mask read that times out fails the render like any texture ------------------------------------------------------------------

    [Test]
    public async Task ATimedOutMaskReadFailsTheRenderInsteadOfOmittingTheFace() {
        var assets = new SculptRenderTests.Assets(); var texture = assets.Add("textures/alpha-mask.jp2");
        var entry = Entry(texture.Id, Color4.White, e => e.DefaultTexture.MaterialID = new UUID(Legacy));
        var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 30), new Vector3(60, 60, 2), null, entry);
        Fixtures.Set(prim, "Materials", MaterialBlobTests.Blob((Legacy, MaterialAlphaMode.Mask, 128)));
        await using var cache = new TextureCache(async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; }, readTimeout: TimeSpan.FromMilliseconds(100));
        using var bitmap = new DirectBitmap(256, 256);
        await Assert.ThrowsAsync<TimeoutException>(async () => await new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, [prim], bitmap));
        Assert.That(cache.PendingMaskCount, Is.Zero);
    }
}
