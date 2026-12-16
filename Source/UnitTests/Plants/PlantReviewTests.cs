using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// Review scenes for Linden trees with and without cast shadows (ADR 0039): single species and a mixed grove on rolling ground, rendered
/// through the production path with synthetic textures (one leaf colour per species) when ANAX_RENDER_REVIEW_DIR is set. The pixel hashes are a tripwire
/// recorded only after the images were inspected, exact on the platform that recorded them (this Linux x64 host); they say nothing about a real grid's art.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantReviewTests {
    private const int Size = 1024;

    private static EnvironmentFrame Sun(double elevation, double azimuth) => EnvironmentShadowTests.SunAt(elevation, azimuth);

    private static Terrain Hills() {
        var terrain = Fixtures.Terrain((x, y) => 30 + 7 * Math.Sin(x / 31.0) * Math.Cos(y / 27.0) + 0.06 * x, water: 0);
        foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) { Fixtures.Set(terrain, "Elevation" + corner + "Low", 20d); Fixtures.Set(terrain, "Elevation" + corner + "High", 60d); }
        return terrain;
    }

    private static readonly int[] GroveSpecies = { 0, 1, 4, 7, 9, 10, 11, 12, 14 };

    /// <summary>A fixed, mixed grove: a deterministic generator (never a time or process-seeded one), each tree standing on the ground under it.</summary>
    internal static Prim[] Grove(Terrain terrain, int count = 44) {
        uint state = 0x9E3779B9;
        double Next() { state = state * 1664525u + 1013904223u; return (state >> 8) / (double)(1 << 24); }
        var prims = new List<Prim>();
        for (int i = 0; i < count; ++i) {
            double x = 18 + Next() * 220, y = 18 + Next() * 220;
            int species = GroveSpecies[(int)(Next() * GroveSpecies.Length)];
            float s = (float)(7 + Next() * 8);
            double ground = terrain.GetBlendedHeight(x, y);
            prims.Add(PlantFixtures.Tree((float)x, (float)y, (float)ground, species, new Vector3(s, s, s)));
        }
        return prims.ToArray();
    }

    private static string Hash(DirectBitmap image) => EnvironmentScene.Hash(image);

    private static double Luma(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;

    /// <summary>Pixel hashes of the review scenes, recorded after the images were inspected. Replace them with a new look at the images
    /// (last by ADR 0065: the scenes with an environment have the viewer's terrain composition under the plants).</summary>
    private static readonly Dictionary<string, string> ReviewGoldens = new() {
        ["pine1-shadow"] = "93CBDBF16962AFEDF91C33EBB156EC0D1939E68814C1F63C45E707E2ECF6531B",
        ["oak-shadow"] = "7921EFD25CFE7FEC63BD198BBCB919157B3BD6EABF1CDD3A285562B24040B7F3",
        ["palm1-shadow"] = "12C43E0859273538879AFDA7A4415EE171450FB7C593336CF324F7559CD03D28",
        ["cypress1-shadow"] = "F8AC356D26A9EBD3D4E35AAABF6A570E6FC66BB652E8D4A15D023523D7148660",
        ["grove-default"] = "DED7E64EBBFD91248E604D17DEC68809F9DF5B44D857B6D44D566BA7B2CED8E4",
        ["grove-noon"] = "72166B9DC100DCBF6B440F961B1AE74D7ACE96B08341CF25D42FC82760495311",
        ["grove-morning"] = "6FF2F95A1DA169E595B0AA40CD492914E1B08F68D3E990732EB21CEFBC2B064C",
    };

    [Test]
    public async Task ReviewImagesOfSingleSpeciesAndAMixedGroveWithShadows() {
        var hashes = new Dictionary<string, string>();
        var terrain = Hills();
        var noon = Sun(70, 140); var morning = Sun(28, 200);
        var textures = PlantFixtures.Textures.For();

        // Single species, each alone on the same ground at a morning sun: Pine 1, Oak, Palm 1, Cypress 1, Winter Aspen, Fern.
        // At 4 px per metre. The palm's three cards are scaled up so their texels magnify and stay opaque: a small plant's leaf texels are averaged by the
        // mip chain into partial coverage, which is translucent and so casts no shadow (docs/rendering.md).
        foreach (var (species, name, s) in new[] { (0, "pine1", 14f), (1, "oak", 14f), (3, "palm1", 40f), (7, "cypress1", 14f) }) {
            var tree = new[] { PlantFixtures.Tree(128, 128, (float)terrain.GetBlendedHeight(128, 128), species, new Vector3(s, s, s)) };
            using var lit = await PlantFixtures.RenderAsync(textures, terrain, tree, Size, morning);
            using var unlit = await PlantFixtures.RenderAsync(textures, terrain, tree, Size, morning, configure: r => r.CastShadows = false);
            Assert.That(Hash(lit), Is.Not.EqualTo(Hash(unlit)), $"{name} casts a shadow");
            Fixtures.Review($"plants-{name}-shadow.png", lit.Bitmap);
            hashes[$"{name}-shadow"] = Hash(lit);
        }

        var grove = Grove(terrain);
        using var plain = await PlantFixtures.RenderAsync(textures, terrain, grove, Size);
        Fixtures.Review("plants-grove-default.png", plain.Bitmap);
        hashes["grove-default"] = Hash(plain);
        using (var high = await PlantFixtures.RenderAsync(textures, terrain, grove, Size, noon)) {
            Fixtures.Review("plants-grove-noon.png", high.Bitmap);
            hashes["grove-noon"] = Hash(high);
        }
        using (var on = await PlantFixtures.RenderAsync(textures, terrain, grove, Size, morning))
        using (var off = await PlantFixtures.RenderAsync(textures, terrain, grove, Size, morning, configure: r => r.CastShadows = false)) {
            Assert.That(Hash(on), Is.Not.EqualTo(Hash(off)));
            Fixtures.Review("plants-grove-morning.png", on.Bitmap);
            Fixtures.Review("plants-grove-morning-noshadow.png", off.Bitmap);
            SaveStrip("plants-grove-morning-compare.png", off, on);
            hashes["grove-morning"] = Hash(on);
        }
        TestContext.WriteLine(string.Join(Environment.NewLine, hashes.Select(h => $"[\"{h.Key}\"] = \"{h.Value}\",")));
        foreach (var (name, golden) in ReviewGoldens)
            Assert.That(hashes[name], Is.EqualTo(golden), $"{name}; all hashes: {string.Join(' ', hashes.Select(h => h.Key + '=' + h.Value))}");
    }

    private static PlantFixtures.Textures AllTextures() {
        var textures = PlantFixtures.Textures.For();
        for (int i = 0; i < 6; ++i) textures.AddGrass(i);
        return textures;
    }

    /// <summary>Grass patches scattered by a fixed generator over the ground; <paramref name="scale"/> spreads each patch's 32 blades.</summary>
    internal static Prim[] Meadow(Terrain terrain, int count, float scale) {
        uint state = 0x2545F491;
        double Next() { state = state * 1664525u + 1013904223u; return (state >> 8) / (double)(1 << 24); }
        var prims = new List<Prim>();
        for (int i = 0; i < count; ++i) {
            double x = 12 + Next() * 232, y = 12 + Next() * 232;
            prims.Add(PlantFixtures.Grass((float)x, (float)y, (float)terrain.GetBlendedHeight(x, y), (int)(Next() * 6), new Vector3(scale, scale, 2)));
        }
        return prims.ToArray();
    }

    /// <summary>Pixel hashes of the grass review scenes, recorded after the images were inspected (exact on the recording platform only;
    /// grass-grove-morning re-recorded by ADR 0065 for the viewer's terrain composition).</summary>
    private static readonly Dictionary<string, string> GrassGoldens = new() {
        ["grass-flat"] = "BCD413261BDCCAB2376073F02C3F90608DEDD7F9F944840384931670A7EBB40F",
        ["grass-slope"] = "4F4EFC842DB56C1B8B614F16694E75F5F3F9688252E8C6365FCEF213DCA205B6",
        ["grass-grove-morning"] = "54291B40009CA1332889D09E6E2746300BA3C1BEDB8C5C4C827BCD77B6E2ECF9",
    };

    [Test]
    public async Task ReviewImagesOfGrassOnFlatAndSlopedGroundAndInAGroveWithShadows() {
        var hashes = new Dictionary<string, string>();
        var textures = AllTextures();
        var morning = Sun(28, 200);
        // Flat ground: one patch of every species in a row, at 8 px per metre (a blade is a few pixels at best).
        var flat = Fixtures.Terrain((_, _) => 30, water: 0);
        var row = Enumerable.Range(0, 6).Select(i => PlantFixtures.Grass(30 + 40 * i, 128, 30, i, new Vector3(30, 30, 2))).ToArray();
        using (var image = await PlantFixtures.RenderAsync(textures, flat, row, 2048, morning)) {
            Fixtures.Review("plants-grass-flat.png", image.Bitmap);
            hashes["grass-flat"] = Hash(image);
        }
        // A tilted plane (a steep one: 0.4 m per metre east, 0.15 north): every blade card sits at its own ground height; sun from the low side.
        var slope = Fixtures.Terrain((x, y) => 20 + 0.4 * x + 0.15 * y, water: 0);
        var onSlope = Enumerable.Range(0, 6).Select(i => PlantFixtures.Grass(30 + 40 * i, 128, (float)slope.GetBlendedHeight(30 + 40 * i, 128), 4, new Vector3(30, 30, 2))).ToArray();
        using (var image = await PlantFixtures.RenderAsync(textures, slope, onSlope, 2048, Sun(35, 90))) {
            Fixtures.Review("plants-grass-slope.png", image.Bitmap);
            hashes["grass-slope"] = Hash(image);
        }
        // A meadow under a grove, with and without shadows.
        var terrain = Hills();
        var scene = Grove(terrain, 30).Concat(Meadow(terrain, 220, 18)).ToArray();
        using (var on = await PlantFixtures.RenderAsync(textures, terrain, scene, Size, morning))
        using (var off = await PlantFixtures.RenderAsync(textures, terrain, scene, Size, morning, configure: r => r.CastShadows = false)) {
            Assert.That(Hash(on), Is.Not.EqualTo(Hash(off)));
            Fixtures.Review("plants-grass-grove-morning.png", on.Bitmap);
            Fixtures.Review("plants-grass-grove-morning-noshadow.png", off.Bitmap);
            hashes["grass-grove-morning"] = Hash(on);
        }
        TestContext.WriteLine(string.Join(Environment.NewLine, hashes.Select(h => $"[\"{h.Key}\"] = \"{h.Value}\",")));
        foreach (var (name, golden) in GrassGoldens)
            Assert.That(hashes[name], Is.EqualTo(golden), $"{name}; all hashes: {string.Join(' ', hashes.Select(h => h.Key + '=' + h.Value))}");
    }

    [Test]
    public async Task ATallTreesShadowFallsOnTheGroundAwayFromTheSunAndNowhereElse() {
        var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
        var textures = PlantFixtures.Textures.For(0);
        var frame = Sun(35, 200);                     // The sun toward west-southwest, so shadows fall toward 20 degrees (east-northeast).
        var tree = new[] { PlantFixtures.Tree(128, 128, 30, 0, new Vector3(14, 14, 14)) };
        using var on = await PlantFixtures.RenderAsync(textures, terrain, tree, 512, frame);
        using var off = await PlantFixtures.RenderAsync(textures, terrain, tree, 512, frame, configure: r => r.CastShadows = false);
        // 2 px per metre, image row 0 north. Pine 1's canopy reaches about 21 m from its base and its top is about 42 m up: the shadow runs about 60 m.
        double Dark(int dx, int dy) => Luma(off.Bitmap.GetPixel(256 + dx, 256 - dy)) - Luma(on.Bitmap.GetPixel(256 + dx, 256 - dy));
        Assert.That(Dark(2 * 30, 2 * 11), Is.GreaterThan(10), "ground 32 m away in the shadow's direction is darker with shadows");
        Assert.That(Dark(2 * 45, 2 * 16), Is.GreaterThan(10));
        Assert.That(Dark(-2 * 40, -2 * 14), Is.EqualTo(0), "the sunward side is lit exactly as without shadows");
        Assert.That(Dark(2 * 30, -2 * 40), Is.EqualTo(0).Within(1), "and so is the ground to the side of the shadow's path");
        Assert.That(Dark(2 * 100, 2 * 36), Is.EqualTo(0), "and beyond its reach");
    }

    [Test]
    public async Task PlantsAreNotLightSourcesAndTheGroveIsTheSameWhetherOrNotLightsAreRead() {
        var terrain = Hills();
        var grove = Grove(terrain, 12);
        var textures = PlantFixtures.Textures.For();
        using var withoutLights = await PlantFixtures.RenderAsync(textures, terrain, grove, 256, Sun(28, 200));
        await using var cache = new TextureCache(textures.Read);
        using var withLights = new DirectBitmap(256, 256);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        // The light query is PCode 9 only, so a plant never reaches it; an empty light set is the whole of what plants contribute.
        await renderer.RenderAsync(terrain, new Vector2(1000, 1000), grove, withLights, default, Sun(28, 200), Array.Empty<DataReader.PrimLight>());
        Assert.That(Hash(withLights), Is.EqualTo(Hash(withoutLights)));
    }

    private static void SaveStrip(string name, DirectBitmap left, DirectBitmap right) {
        using var strip = new SKBitmap(left.Width * 2 + 8, left.Height);
        using (var canvas = new SKCanvas(strip)) {
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(left.Bitmap, 0, 0);
            canvas.DrawBitmap(right.Bitmap, left.Width + 8, 0);
        }
        Fixtures.Review(name, strip);
    }
}
