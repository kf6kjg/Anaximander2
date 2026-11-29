using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// The plant mask refinement of ADR 0030 and 0035 (Brief 05, ADR 0039): for a plant's forced alpha-mask faces the cutoff of 128 is applied to the alpha actually sampled at the
/// mip level in use, so a sampled alpha of 128 or more is fully opaque (it enters the depth test, the opaque pass and the E4 height field) and anything below is fully clear. Every other
/// face, including ordinary prims with alpha-mask materials, keeps the coverage-fraction alpha ADR 0030 describes.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantMaskCutoffTests {
    private static Texture Mips(byte level0Alpha) => new(ImmutableArray.Create(new TextureMip(1, 1, ImmutableArray.Create<byte>(200, 100, 40, level0Alpha))), 0.5);
    private static Primitive.TextureEntryFace Face() { var e = new Primitive.TextureEntry(new UUID(Guid.NewGuid())); e.DefaultTexture.RGBA = Color4.White; return e.DefaultTexture; }

    [TestCase((byte)0, (byte)0)] [TestCase((byte)1, (byte)0)] [TestCase((byte)64, (byte)0)] [TestCase((byte)127, (byte)0)]
    [TestCase((byte)128, (byte)255)] [TestCase((byte)129, (byte)255)] [TestCase((byte)254, (byte)255)] [TestCase((byte)255, (byte)255)]
    public void ASampledAlphaIsCutAt128ForAPlantFaceAndLeftAloneForEveryOtherFace(byte sampled, byte cut) {
        var texture = Mips(sampled);
        var plant = new FaceTextureSampler(texture, Face(), 128);
        var ordinary = new FaceTextureSampler(texture, Face());
        var level = texture.Levels[0];
        Assert.That(plant.Sample(level, 0.5, 0.5).Alpha, Is.EqualTo(cut), "equality passes, 127 does not");
        Assert.That(ordinary.Sample(level, 0.5, 0.5).Alpha, Is.EqualTo(sampled), "a face that is not a plant's mask keeps the sampled alpha");
        // The colour is the texel's own: the cut changes only alpha.
        Assert.That(plant.Sample(level, 0.5, 0.5), Is.EqualTo(new SKColor(200, 100, 40, cut)));
        Assert.That(plant.IsInvisible, Is.EqualTo(cut == 0), "a texture with nothing at the cutoff is invisible to a plant");
        Assert.That(ordinary.IsInvisible, Is.EqualTo(sampled <= SurfaceRasterizer.InvisibleAlpha));
    }

    [Test]
    public void TheCutIsAppliedToTheAlphaAfterTheFaceColoursAlphaIsMultipliedIn() {
        // A plant's synthesized entry is always alpha 1, so this only pins the order: the product (255 x 0.5 = 127) is what is cut, and 255 x 0.51 = 130 passes.
        Primitive.TextureEntryFace Tint(float a) { var e = new Primitive.TextureEntry(new UUID(Guid.NewGuid())); e.DefaultTexture.RGBA = new Color4(1, 1, 1, a); return e.DefaultTexture; }
        var texture = Mips(255);
        Assert.That(new FaceTextureSampler(texture, Tint(0.5f), 128).Sample(texture.Levels[0], 0, 0).Alpha, Is.EqualTo(0));
        Assert.That(new FaceTextureSampler(texture, Tint(0.51f), 128).Sample(texture.Levels[0], 0, 0).Alpha, Is.EqualTo(255));
    }

    [TestCase(127)] [TestCase(128)]
    public void AMaskMipAtExactlyHalfCoverageIsTheEdgeCaseThroughTheRealBuilder(int passing) {
        // 255 texels in a row, the first `passing` of them at alpha 255: the 1x1 level's alpha is exactly `passing`, so 127 is clear and 128 is opaque.
        var rgba = new byte[255 * 4];
        for (int i = 0; i < 255; ++i) { rgba[i * 4] = 10; rgba[i * 4 + 1] = 20; rgba[i * 4 + 2] = 30; rgba[i * 4 + 3] = (byte)(i < passing ? 255 : 0); }
        var variant = MaskVariantBuilder.Build(255, 1, rgba, 128);
        var coarsest = variant.Levels[0];
        Assert.That((coarsest.Width, coarsest.Height), Is.EqualTo((1, 1)));
        Assert.That(coarsest.Pixels[3], Is.EqualTo(passing));
        var texture = variant.ToTexture();
        var plant = new FaceTextureSampler(texture, Face(), 128);
        Assert.That(plant.Sample(coarsest, 0.5, 0.5), Is.EqualTo(new SKColor(10, 20, 30, (byte)(passing >= 128 ? 255 : 0))));
        // An ordinary mask face keeps the coverage: translucent at 127 and at 128 (ADR 0030).
        Assert.That(new FaceTextureSampler(texture, Face()).Sample(coarsest, 0.5, 0.5).Alpha, Is.EqualTo(passing));
    }

    // ---- through the renderer -------------------------------------------------------------------------------------------------


    private static async Task<(DirectBitmap On, DirectBitmap Off)> Pair(PlantFixtures.Textures textures, Terrain terrain, Prim[] prims, int size, double elevation, double azimuth, string name) {
        var frame = EnvironmentShadowTests.SunAt(elevation, azimuth);
        var on = await PlantFixtures.RenderAsync(textures, terrain, prims, size, frame);
        var off = await PlantFixtures.RenderAsync(textures, terrain, prims, size, frame, configure: r => r.CastShadows = false);
        Fixtures.Review($"plants-cutoff-{name}.png", on.Bitmap);
        Fixtures.Review($"plants-cutoff-{name}-noshadow.png", off.Bitmap);
        return (on, off);
    }

    private static int Darker(DirectBitmap on, DirectBitmap off) {
        int n = 0;
        for (int y = 0; y < on.Height; ++y) for (int x = 0; x < on.Width; ++x) {
            var a = on.Bitmap.GetPixel(x, y); var b = off.Bitmap.GetPixel(x, y);
            if (a.Red + a.Green + a.Blue + 15 < b.Red + b.Green + b.Blue) ++n;
        }
        return n;
    }

    [Test]
    public async Task SmallPlantsThatCastNothingBeforeNowCastAShadow() {
        var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
        var textures = PlantFixtures.Textures.For(1, 3);
        // A palm of scale 14 and an oak of scale 24 at 2 px per metre: their cards are a few pixels, sampled from a coarse mip with partial coverage.
        var (palmOn, palmOff) = await Pair(textures, terrain, new[] { PlantFixtures.Tree(128, 128, 30, 3, new Vector3(14, 14, 14)) }, 512, 28, 200, "palm14");
        var (oakOn, oakOff) = await Pair(textures, terrain, new[] { PlantFixtures.Tree(128, 128, 30, 1, new Vector3(24, 24, 24)) }, 512, 28, 200, "oak24");
        using (palmOn) using (palmOff) using (oakOn) using (oakOff) {
            Assert.That(Darker(palmOn, palmOff), Is.GreaterThan(30), "the palm's shadow");
            Assert.That(Darker(oakOn, oakOff), Is.GreaterThan(30), "the oak's shadow");
        }
    }

    [Test]
    public async Task APlantsPixelsAreOpaqueOrClearAtEveryScaleAndALargePlantStillShadesItsGround() {
        // One colour for leaf and bark, so any plant pixel that is not exactly that colour is a blend with the ground: what the coverage alpha used to make at small sizes.
        var red = new SKColor(200, 0, 0);
        var textures = new PlantFixtures.Textures(); textures.Add(1, PlantFixtures.Texture(red, flatBark: red));
        var flat = Fixtures.Terrain((_, _) => 30, water: 0);
        using var bare = await PlantFixtures.RenderAsync(textures, flat, Array.Empty<Prim>(), 512);
        foreach (float scale in new[] { 6f, 14f, 24f, 60f }) {
            using var image = await PlantFixtures.RenderAsync(textures, flat, new[] { PlantFixtures.Tree(128, 128, 30, 1, new Vector3(scale, scale, scale)) }, 512);
            int plant = 0, blended = 0;
            for (int y = 0; y < 512; ++y) for (int x = 0; x < 512; ++x) {
                var p = image.Bitmap.GetPixel(x, y);
                if (p == bare.Bitmap.GetPixel(x, y)) continue;
                ++plant;
                if (p != red) ++blended;
            }
            // The synthetic leaf covers about 40 percent of its quadrant, under the cutoff's half: at the smallest scale the coarse mip cells fall below 128 and almost nothing is drawn.
            if (scale >= 14) Assert.That(plant, Is.GreaterThan(50), $"scale {scale}");
            Assert.That(blended, Is.EqualTo(0), $"scale {scale}: every changed pixel is the texel colour, opaque");
        }
        // A large pine at 4 px per metre still shades the ground beyond its canopy.
        var (on, off) = await Pair(PlantFixtures.Textures.For(0), flat, new[] { PlantFixtures.Tree(128, 128, 30, 0, new Vector3(14, 14, 14)) }, 1024, 35, 200, "pine14");
        using (on) using (off) Assert.That(Darker(on, off), Is.GreaterThan(2000));
    }
}
