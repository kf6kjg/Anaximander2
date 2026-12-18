using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Plants;
using Anaximander.Tiles3D.Plants;
using CoreJ2K.Skia;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// The species pictures the 3D plant content ships (ADR 0080; fixed by ADR 0082): read through the production path (the 2D plant pass's decisions,
/// the texture cache's reads, <see cref="RegionPlants.BuildAsync"/>), a picture is the species texture at its own resolution up to
/// <see cref="PlantLook.MaxSide"/>, never the 2D chain's 1 x 1 mean (ADR 0080 shipped exactly that: its picks took the first level of a chain whose
/// level 0 is the coarsest) nor its 32-texel finest level. The 2D tile is unchanged (pinned by <see cref="PlantInstanceTests"/>).
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantPictureTests {
    private static readonly Terrain Ground = Fixtures.Terrain((x, y) => 30, water: 0);

    private static SKColor[] Decode(byte[] png, out int width, out int height) {
        using var bitmap = SKBitmap.Decode(png);
        width = bitmap.Width; height = bitmap.Height;
        return bitmap.Pixels;
    }

    private static async Task<RegionPlants> BuildAsync(PlantFixtures.Textures textures, IReadOnlyList<Prim> prims, EnvironmentField field) {
        await using var cache = new TextureCache(textures.Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        return await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, Ground, prims, field, 256, CancellationToken.None);
    }

    /// <summary>A 128-texel species texture ships at 128 texels, its leaf texels the source's own colour (unlit, so shipped as they are).</summary>
    [Test]
    public async Task ASpeciesTextureShipsAtItsOwnResolution() {
        int[] species = [0, 5];
        var textures = PlantFixtures.Textures.For(species);
        var prims = species.Select((s, i) => PlantInstanceTests.Own(PlantFixtures.Tree(60 + 80 * i, 128, 30, s, new Vector3(8, 8, 12)))).ToList();
        var plants = await BuildAsync(textures, prims, null);
        Assert.That(plants.Content.Groups, Has.Count.EqualTo(2));
        foreach (var group in plants.Content.Groups) {
            var pixels = Decode(group.Look.Png, out int width, out int height);
            Assert.That((width, height), Is.EqualTo((PlantFixtures.TextureSize, PlantFixtures.TextureSize)), $"species {group.Species}: the source's own size, not 1 x 1");
            Assert.That((group.Look.Width, group.Look.Height), Is.EqualTo((width, height)));
            var leaf = PlantFixtures.Leaf(group.Species);
            int leaves = pixels.Count(p => p.Alpha == 255 && p.Red == leaf.Red && p.Green == leaf.Green && p.Blue == leaf.Blue);
            int bark = pixels.Count(p => p.Alpha == 255 && (p == PlantFixtures.Bark || p == PlantFixtures.BarkDark));
            Assert.That(leaves, Is.GreaterThan(500), "the leaf's own texels");
            Assert.That(bark, Is.GreaterThan(5000), "the bark's own stripes");
        }
        // Lit, the picture keeps its size: only its colours are lit.
        var lit = await BuildAsync(textures, prims, EnvironmentField.Uniform(EnvironmentFrame.Default));
        foreach (var group in lit.Content.Groups) {
            Decode(group.Look.Png, out int width, out int height);
            Assert.That((width, height), Is.EqualTo((PlantFixtures.TextureSize, PlantFixtures.TextureSize)));
        }
    }

    /// <summary>A 512-texel species texture ships at 256 (<see cref="PlantLook.MaxSide"/>), area-reduced with the mask's exact coverage.</summary>
    [Test]
    public async Task ALargerTextureShipsAtTheCap() {
        const int size = 512;
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        bitmap.Erase(new SKColor(0, 0, 0, 0));
        var colour = new SKColor(40, 160, 60);
        // The leaf quadrant (upper right) checkered in 2 x 2 blocks of opaque and clear: at 256 each block is one texel, opaque or clear.
        for (int y = 0; y < size / 2; ++y)
            for (int x = size / 2; x < size; ++x)
                if ((x / 2 + y / 2) % 2 == 0) bitmap.SetPixel(x, y, colour);
        for (int y = 0; y < size; ++y) for (int x = 0; x < size / 2 - 8; ++x) bitmap.SetPixel(x, y, PlantFixtures.Bark);
        var textures = new PlantFixtures.Textures();
        textures.Add(3, PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless()));
        var plants = await BuildAsync(textures, [PlantInstanceTests.Own(PlantFixtures.Tree(128, 128, 30, 3, new Vector3(8, 8, 12)))], null);
        var look = plants.Content.Groups.Single().Look;
        var pixels = Decode(look.Png, out int width, out int height);
        Assert.That((width, height), Is.EqualTo((PlantLook.MaxSide, PlantLook.MaxSide)));
        int opaque = 0, clear = 0;
        for (int y = 0; y < 128; ++y)
            for (int x = 128; x < 256; ++x) {
                var p = pixels[y * width + x];
                bool expected = (x + y) % 2 == 0;
                if (expected && p.Alpha == 255 && p.Red == colour.Red && p.Green == colour.Green && p.Blue == colour.Blue) ++opaque;
                if (!expected && p.Alpha == 0) ++clear;
            }
        Assert.That((opaque, clear), Is.EqualTo((128 * 64, 128 * 64)), "every 2 x 2 block one texel, opaque or clear as the source");
    }

    /// <summary>The whole production bake: the published plant content's pictures are the species textures' size, not one texel.</summary>
    [Test]
    public async Task TheBakesPlantContentShipsFullPictures() {
        var textures = PlantFixtures.Textures.For(2, 7);
        var prims = new List<Prim> {
            PlantInstanceTests.Own(PlantFixtures.Tree(100, 100, 30, 2, new Vector3(8, 8, 12))),
            PlantInstanceTests.Own(PlantFixtures.Tree(140, 120, 30, 7, new Vector3(8, 8, 12))),
        };
        await using var cache = new TextureCache(textures.Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
        var baker = new Anaximander.Tiles3D.Structures.RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: 64);
        var bake = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 3, 4, Ground, prims, Anaximander.Tiles3D.Structures.StructureBake.AllNeighbours,
            new Vector2(3, 4), EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(45, 0)), [], _ => false, _ => false, CancellationToken.None);
        using (bake.Drape) {
            var content = PlantContent.Read(bake.Structure.Plants);
            Assert.That(content.Groups, Is.Not.Empty);
            foreach (var group in content.Groups) Assert.That((group.Look.Width, group.Look.Height), Is.EqualTo((PlantFixtures.TextureSize, PlantFixtures.TextureSize)));
        }
    }

    /// <summary>
    /// The colour comparison (printed, for the record): a tree's leaves as 2D draws them (the tile's pixels the leaves change, bark hidden, the
    /// sun near the zenith so their shadow stays under them) against the 3D content's (the shipped leaf texels times the leaves' vertex colour, as
    /// the page multiplies them before its haze), under the same frame. Asserts only that the two are within a factor of two of each other.
    /// </summary>
    [TestCase(80)]
    [TestCase(45)]
    public async Task TheLeavesColourAgainstTwoDimensions(double elevation) {
        var frame = EnvironmentShadowTests.SunAt(elevation, 0);
        var textures = new PlantFixtures.Textures();
        textures.Add(0, PlantFixtures.Texture(PlantFixtures.Leaf(0), barkAlpha: 0));
        var tree = PlantInstanceTests.Own(PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30)));
        using var bare = await PlantFixtures.RenderAsync(textures, Ground, Array.Empty<Prim>(), 256, frame);
        using var drawn = await PlantFixtures.RenderAsync(textures, Ground, [tree], 256, frame);
        double r2 = 0, g2 = 0, b2 = 0; int n2 = 0;
        for (int y = 0; y < 256; ++y)
            for (int x = 0; x < 256; ++x) {
                var a = bare.Bitmap.GetPixel(x, y); var b = drawn.Bitmap.GetPixel(x, y);
                // A leaf pixel: changed, and the leaf's red (neither the ground nor its shadow is).
                if (a == b || !(b.Red > b.Green + 40)) continue;
                r2 += b.Red; g2 += b.Green; b2 += b.Blue; ++n2;
            }
        var plants = await BuildAsync(textures, [tree], EnvironmentField.Uniform(frame));
        var group = plants.Content.Groups.Single();
        var pixels = Decode(group.Look.Png, out int width, out _);
        double r3 = 0, g3 = 0, b3 = 0; int n3 = 0;
        foreach (var p in pixels) if (p.Alpha == 255) { r3 += p.Red; g3 += p.Green; b3 += p.Blue; ++n3; }
        var model = PlantModels.Get(PlantKind.Tree, 0, 0);
        double cr = 0, cg = 0, cb = 0;
        foreach (int v in model.Leaves) {
            double up = model.Normals[3 * v + 2];
            var c = group.Look.Colour(up); var back = group.Look.Colour(-up);
            cr += (c.R + back.R) / 2; cg += (c.G + back.G) / 2; cb += (c.B + back.B) / 2;
        }
        int leaves = model.Leaves.Length;
        (double R, double G, double B) twoD = (r2 / n2, g2 / n2, b2 / n2), texel = (r3 / n3, g3 / n3, b3 / n3), colour = (cr / leaves, cg / leaves, cb / leaves);
        (double R, double G, double B) threeD = (texel.R * colour.R, texel.G * colour.G, texel.B * colour.B);
        TestContext.Out.WriteLine($"sun {elevation} deg: 2D leaves {twoD.R:0.0} {twoD.G:0.0} {twoD.B:0.0} ({n2} px); 3D texels {texel.R:0.0} {texel.G:0.0} {texel.B:0.0} "
            + $"x leaf vertex colour {colour.R:0.000} {colour.G:0.000} {colour.B:0.000} = {threeD.R:0.0} {threeD.G:0.0} {threeD.B:0.0}; "
            + $"3D/2D {threeD.R / twoD.R:0.00} {threeD.G / twoD.G:0.00} {threeD.B / twoD.B:0.00}; texels/2D {texel.R / twoD.R:0.00} {texel.G / twoD.G:0.00} {texel.B / twoD.B:0.00}");
        Assert.That(n2, Is.GreaterThan(100));
        Assert.That(threeD.G / twoD.G, Is.InRange(0.5, 2));
    }

    /// <summary>The level choice itself: a chain is coarsest first, and the finest level that fits ships.</summary>
    [Test]
    public void TheShippedLevelIsTheFinestThatFits() {
        var rgba = new byte[512 * 512 * 4];
        Array.Fill(rgba, (byte)200);
        var chain = MaskVariantBuilder.Build(512, 512, rgba, 128, maximumAxis: TextureMipBuilder.PlantPictureAxis).Levels;
        Assert.That(chain[0].Width, Is.EqualTo(1), "level 0 is the 1 x 1 mean");
        Assert.That(PlantLook.ShippedLevel(chain).Width, Is.EqualTo(256));
        var twoD = MaskVariantBuilder.Build(512, 512, rgba, 128).Levels;
        Assert.That(twoD[^1].Width, Is.EqualTo(TextureMipBuilder.MaximumAxis), "the 2D chain is unchanged: 32 at most");
        Assert.That(PlantLook.ShippedLevel(twoD).Width, Is.EqualTo(32));
    }
}
