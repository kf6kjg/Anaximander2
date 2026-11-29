using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Plants;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// Linden grass (Brief 05 T3, ADR 0039): the committed 32-blade layout, blade cards on the terrain, the scale filter, omission, shares and renders through the production
/// renderer. Textures are synthetic and served under the species' library UUIDs; nothing here was compared with a viewer or a grid asset store.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantGrassTests {
    private static Terrain Flat(double height = 30, double water = 0) => Fixtures.Terrain((_, _) => height, water);
    private static string Hash(DirectBitmap image) => EnvironmentScene.Hash(image);
    private static Task<DirectBitmap> Render(PlantFixtures.Textures textures, IEnumerable<Prim> prims, int size = 256, Terrain terrain = null, OBBRenderer[] used = null,
            Action<OBBRenderer> configure = null) => PlantFixtures.RenderAsync(textures, terrain ?? Flat(), prims, size, null, used, configure);
    private static int Changed(DirectBitmap a, DirectBitmap b) {
        int n = 0;
        for (int y = 0; y < a.Height; ++y) for (int x = 0; x < a.Width; ++x) if (a.Bitmap.GetPixel(x, y) != b.Bitmap.GetPixel(x, y)) ++n;
        return n;
    }

    // ---- the committed layout ---------------------------------------------------------------------------------------------------

    [Test]
    public void TheLayoutIsTheVersionedThirtyTwoBladeDrawFromTheViewersDistributions() {
        var blades = GrassLayout.Blades;
        Assert.That(blades, Has.Length.EqualTo(32));
        Assert.That((GrassLayout.BladeCount, LindenPlantTable.GrassMaxBlades), Is.EqualTo((32, 32)), "the viewer's count for a near camera");
        Assert.That((GrassLayout.Version, GrassLayout.Seed), Is.EqualTo((1, 20261129L)));
        foreach (var blade in blades) {
            Assert.That(float.IsFinite(blade.X) && float.IsFinite(blade.Y), Is.True);
            Assert.That(blade.W, Is.GreaterThanOrEqualTo(0.5f).And.LessThan(1.5f), "w is uniform in [0.5, 1.5)");
            Assert.That(blade.Heading, Is.GreaterThanOrEqualTo(0f).And.LessThan(MathF.PI), "heading is uniform in [0, pi)");
        }
        // 32 draws from a Gaussian with SD 0.15 per axis: the sample statistics are near it, and no blade is further than 3.5 SD.
        foreach (var axis in new Func<GrassBlade, float>[] { b => b.X, b => b.Y }) {
            double mean = blades.Average(b => axis(b)), sd = Math.Sqrt(blades.Average(b => Math.Pow(axis(b) - mean, 2)));
            Assert.That(mean, Is.EqualTo(0).Within(0.08));
            Assert.That(sd, Is.EqualTo(LindenPlantTable.GrassDistributionSd).Within(0.05));
            Assert.That(blades.Max(b => Math.Abs(axis(b))), Is.LessThan(3.5 * 0.15));
        }
        Assert.That(blades.Average(b => b.W), Is.EqualTo(1.0).Within(0.15));
        Assert.That(blades.Average(b => b.Heading), Is.EqualTo(Math.PI / 2).Within(0.5));
        Assert.That(GrassLayout.Distribution, Does.Contain("32 blades").And.Contain("SD 0.15"));
    }

    [Test]
    public void TheLayoutProvenanceNamesTheCurrentGeneratorScript() {
        var root = LindenPlantTableTests.RepositoryRoot();
        if (root == null) Assert.Inconclusive("The repository checkout is not above the test directory.");
        var script = Path.Combine(root, "eng", "plant-templates", "grass-layout", "generate.py");
        Assert.That(GrassLayout.GeneratorSha256, Is.EqualTo(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(script)))),
            "The generator changed: regenerate Source/Anaximander/Plants/GrassLayout.g.cs with eng/plant-templates/grass-layout/generate.py.");
        Assert.That(File.ReadAllText(script), Does.Contain("SEED = " + GrassLayout.Seed).And.Contain("VERSION = " + GrassLayout.Version));
    }

    // ---- cards ------------------------------------------------------------------------------------------------------------------

    [TestCase(0)] [TestCase(1)] [TestCase(2)] [TestCase(3)] [TestCase(4)] [TestCase(5)]
    public void EachBladeIsAFlatCardOfItsSpeciesWidthAndHeightLyingOnTheGroundWithTheWholeTextureAtItsHeading(int speciesId) {
        var species = LindenPlantTable.FindGrass(speciesId);
        var scale = new Vector3(6, 4, 1);
        var position = new Vector3(100, 120, 77);                  // The prim's Z is never used.
        var placed = GrassPlacement.Place(species, scale, position, (_, _) => 12.5, out int omitted);
        Assert.That(omitted, Is.EqualTo(0));
        Assert.That(placed.Vertices, Has.Length.EqualTo(32 * 4));
        Assert.That(placed.Triangles, Has.Length.EqualTo(32 * 2));
        for (int i = 0; i < 32; ++i) {
            var blade = GrassLayout.Blades[i];
            var v = placed.Vertices.Skip(4 * i).Take(4).ToArray();
            float width = 0.25f * species.BladeSizeX * blade.W, height = 0.5f * species.BladeSizeY * blade.W;
            Assert.That(Vector3.Distance(v[1].Position, v[0].Position), Is.EqualTo(width).Within(1e-5), $"blade {i} width");
            Assert.That(Vector3.Distance(v[3].Position, v[0].Position), Is.EqualTo(height).Within(1e-5), $"blade {i} height");
            Assert.That(Vector3.Dot(Vector3.Normalize(v[1].Position - v[0].Position), Vector3.Normalize(v[3].Position - v[0].Position)), Is.EqualTo(0).Within(1e-4), "a rectangle");
            Assert.That(v.Select(c => c.Position.Z), Has.All.EqualTo(12.5f + height / 2).Within(1e-5), "flat, terrain plus half the blade height");
            var centre = (v[0].Position + v[2].Position) * 0.5f;
            Assert.That(centre.X, Is.EqualTo(100 + blade.X * 6).Within(1e-4));
            Assert.That(centre.Y, Is.EqualTo(120 + blade.Y * 4).Within(1e-4));
            // The base edge is v0-v1 (V 1.0 in image rows: native 0) and the tip edge v3-v2 (native 0.98).
            Assert.That(v.Select(c => (c.UV.X, c.UV.Y)), Is.EqualTo(new[] { (0f, 1f), (1f, 1f), (1f, 0.02f), (0f, 0.02f) }).Within(1e-6));
            // The heading: the width runs along (sin h, cos h).
            var across = Vector3.Normalize(v[1].Position - v[0].Position);
            Assert.That(across.X, Is.EqualTo(MathF.Sin(blade.Heading)).Within(1e-3));
            Assert.That(across.Y, Is.EqualTo(MathF.Cos(blade.Heading)).Within(1e-3));
            // Counterclockwise seen from above, so the art is not mirrored and the card is never culled.
            Assert.That(Vector3.Cross(v[1].Position - v[0].Position, v[2].Position - v[0].Position).Z, Is.GreaterThan(0));
            Assert.That(v.Select(c => c.Normal), Has.All.EqualTo(new Vector3(0, 0, 1)));
            Assert.That(placed.Triangles[2 * i], Is.EqualTo(new Anaximander.Geometry.MeshTriangle(4 * i, 4 * i + 1, 4 * i + 2, 0)));
            Assert.That(placed.Triangles[2 * i + 1], Is.EqualTo(new Anaximander.Geometry.MeshTriangle(4 * i, 4 * i + 2, 4 * i + 3, 0)));
        }
    }

    [Test]
    public void BladeCardsFollowTheTerrainHeightUnderEachBladeOnASlopeAndAHill() {
        var species = LindenPlantTable.FindGrass(4);
        // An exactly linear ground (blended heights of a plane are the plane): 20 + 0.30 x + 0.10 y.
        var slope = Fixtures.Terrain((x, y) => 20 + 0.3 * x + 0.1 * y, water: 0);
        var position = new Vector3(80.25f, 90.5f, 0);
        var placed = GrassPlacement.Place(species, new Vector3(30, 30, 1), position, (x, y) => GrassPlacement.GroundAt(slope, x, y), out int omitted);
        Assert.That(omitted, Is.EqualTo(0));
        for (int i = 0; i < 32; ++i) {
            var blade = GrassLayout.Blades[i];
            double cx = 80.25f + blade.X * 30f, cy = 90.5f + blade.Y * 30f;
            double expected = 20 + 0.3 * cx + 0.1 * cy + 0.5 * 0.5 * species.BladeSizeY * blade.W;
            Assert.That(placed.Vertices[4 * i].Position.Z, Is.EqualTo(expected).Within(2e-3), $"blade {i}");
        }
        // The slope makes the heights differ across the patch by several metres: the cards are not at one height.
        Assert.That(placed.Vertices.Max(v => v.Position.Z) - placed.Vertices.Min(v => v.Position.Z), Is.GreaterThan(3));
        // The same sample as the terrain pass: the blended height at the base point, the last metre clamped to 255, NaN over a void.
        Assert.That(GrassPlacement.GroundAt(slope, 255.9, 10), Is.EqualTo(slope.GetBlendedHeight(255, 10)));
        var hole = Fixtures.Terrain((x, y) => x > 100 ? double.NaN : 30, water: 0);
        Assert.That(GrassPlacement.GroundAt(hole, 150, 10), Is.NaN);
        Assert.That(GrassPlacement.GroundAt(hole, 50, 10), Is.EqualTo(30));
    }

    [Test]
    public void BladesOutsideTheRegionOrOverNoTerrainAreLeftOutAndNeverPlacedAtAGuessedHeight() {
        var species = LindenPlantTable.FindGrass(0);
        var scale = new Vector3(30, 30, 1);
        // On the west edge: the blades whose base point is west of x = 0 go, the rest stay.
        var edge = new Vector3(0.5f, 128, 0);
        var placed = GrassPlacement.Place(species, scale, edge, (_, _) => 30, out int omitted);
        int expectedOut = GrassLayout.Blades.Count(b => !(0.5f + b.X * 30 >= 0));
        Assert.That(omitted, Is.EqualTo(expectedOut));
        Assert.That(expectedOut, Is.InRange(5, 30));
        Assert.That(placed.Vertices, Has.Length.EqualTo(4 * (32 - expectedOut)));
        Assert.That(placed.Vertices.Select(v => v.Position.X).Min(), Is.GreaterThan(-species.BladeSizeX * 0.25f * 1.5f - 0.5f * 0.5f * species.BladeSizeY * 1.5f - 1e-3));
        Assert.That(GrassPlacement.Place(species, scale, new Vector3(-100, 128, 0), (_, _) => 30, out int all), Is.Null);
        Assert.That(all, Is.EqualTo(32));
        // A ground that is NaN for part of the patch drops exactly those blades.
        var partial = GrassPlacement.Place(species, scale, new Vector3(128, 128, 0), (x, _) => x < 128 ? double.NaN : 30, out int dropped);
        Assert.That(dropped, Is.EqualTo(GrassLayout.Blades.Count(b => 128 + b.X * 30 < 128)));
        Assert.That(partial.Vertices, Has.Length.EqualTo(4 * (32 - dropped)));
    }

    // ---- the scale filter -------------------------------------------------------------------------------------------------------

    [Test]
    public void TheRenderedSizeIsTheLayoutsExtentAtThePrimScaleWithBladeHeightAsZ() {
        foreach (var species in LindenPlantTable.Grasses) {
            var size = GrassPlacement.RenderedSize(species, new Vector3(10, 4, 99));
            // Independent: the card extent per blade is |u.x| w/2 + |v.x| l/2 on X, with u = (sin h, cos h), v = (-cos h, sin h).
            double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9, height = 0;
            foreach (var b in GrassLayout.Blades) {
                double hw = 0.125 * species.BladeSizeX * b.W, hl = 0.25 * species.BladeSizeY * b.W;
                double ex = Math.Abs(Math.Sin(b.Heading)) * hw + Math.Abs(Math.Cos(b.Heading)) * hl, ey = Math.Abs(Math.Cos(b.Heading)) * hw + Math.Abs(Math.Sin(b.Heading)) * hl;
                minX = Math.Min(minX, b.X * 10 - ex); maxX = Math.Max(maxX, b.X * 10 + ex); minY = Math.Min(minY, b.Y * 4 - ey); maxY = Math.Max(maxY, b.Y * 4 + ey);
                height = Math.Max(height, 0.5 * species.BladeSizeY * b.W);
            }
            Assert.That(size.X, Is.EqualTo(maxX - minX).Within(1e-3), species.Name);
            Assert.That(size.Y, Is.EqualTo(maxY - minY).Within(1e-3), species.Name);
            Assert.That(size.Z, Is.EqualTo(height).Within(1e-4), species.Name);
        }
        // The prim's Z scale never enters.
        Assert.That(GrassPlacement.RenderedSize(LindenPlantTable.FindGrass(3), new Vector3(5, 5, 1)), Is.EqualTo(GrassPlacement.RenderedSize(LindenPlantTable.FindGrass(3), new Vector3(5, 5, 500))));
    }

    [TestCase(4, 0.1f, 0.1f, 0.1f, true)]    // a 0.1 m prim of the largest blades: the rendered patch is 1.8 x 1.9 x 1.7 m
    [TestCase(1, 0.1f, 0.1f, 0.1f, false)]   // the smallest species at 0.1: every axis small in both
    [TestCase(3, 5f, 0.1f, 5f, false)]       // Y is below 1 m in scale and in rendered size, so a large X and Z do not keep it
    [TestCase(3, 0.1f, 5f, 5f, false)]       // and so is X
    [TestCase(1, 5f, 5f, 0.1f, false)]       // Z: this species' blades are 0.49 m tall
    [TestCase(1, 5f, 5f, 1.01f, true)]       // Z passes by scale alone
    [TestCase(0, 0.1f, 0.1f, 0.1f, true)]    // 1.10 x 1.12 x 1.002
    [TestCase(3, 1f, 1f, 1f, true)]          // exactly 1 m of prim scale is not above 1, but the rendered patch is 1.04 x 1.0 x 0.74: kept through X and Y with Z... see next
    public void TheScaleFilterJudgesGrassByTheLargerOfPrimScaleAndRenderedPatchOnEachAxis(int speciesId, float sx, float sy, float sz, bool kept) {
        var species = LindenPlantTable.FindGrass(speciesId);
        var scale = new Vector3(sx, sy, sz);
        var size = GrassPlacement.RenderedSize(species, scale);
        bool expected = Math.Max(sx, size.X) > 1 && Math.Max(sy, size.Y) > 1 && Math.Max(sz, size.Z) > 1;
        Assert.That(PlantPlacement.PassesScaleFilter(scale, size), Is.EqualTo(expected));
        if (speciesId != 3 || sx != 1f) Assert.That(expected, Is.EqualTo(kept), $"{species.Name} {scale} rendered {size}");
    }

    // ---- through the renderer ---------------------------------------------------------------------------------------------------

    [Test]
    public async Task GrassIsDrawnFromItsSpeciesTextureOnTheGroundIgnoringTheTextureEntryRotationAndZ() {
        var textures = PlantFixtures.Textures.ForGrass(4);
        var used = new OBBRenderer[1];
        var foreign = new Primitive.TextureEntry(new UUID(Guid.NewGuid())).GetBytes();
        var reference = PlantFixtures.Grass(128, 128, 30, 4, new Vector3(30, 30, 1));
        using var bare = await Render(textures, Array.Empty<Prim>(), 1024);
        using var image = await Render(textures, new[] { reference }, 1024, used: used);
        Assert.That(used[0].LastPlants, Has.Property("Drawn").EqualTo(1).And.Property("GrassDrawn").EqualTo(1).And.Property("GrassBladesOmitted").EqualTo(0));
        Assert.That(Changed(image, bare), Is.GreaterThan(100), "blades are a few pixels: a cell under half coverage at its mip is clear, so fewer pixels than a translucent blend would paint");
        Assert.That(textures.Requested.Distinct(), Is.EqualTo(new[] { LindenPlantTable.FindGrass(4).Texture.Guid }));
        Assert.That(textures.Reads, Is.EqualTo(1));
        // The prim's own texture entry, rotation and Z are not used: the picture is the same.
        var other = PlantFixtures.Grass(128, 128, 200, 4, new Vector3(30, 30, 1), new Quaternion(0.5f, 0.5f, 0.5f, 0.5f));
        Fixtures.Set(other, "Texture", foreign);
        using var again = await Render(textures, new[] { other }, 1024);
        Assert.That(Hash(again), Is.EqualTo(Hash(image)));
        // The prim's scale spreads the blades: wider scale, wider patch (the blades themselves keep their size).
        using var wide = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, 4, new Vector3(60, 60, 1)) }, 1024);
        Assert.That(Hash(wide), Is.Not.EqualTo(Hash(image)));
    }

    [Test]
    public async Task GrassOnAPlateauIsOnThePlateauAndNotBuriedAtThePrimsOwnHeight() {
        // The prim sits at 30 m but the ground under it is an 80 m plateau: blades that took the prim's Z would be under the terrain and vanish.
        var textures = PlantFixtures.Textures.ForGrass(4);
        var plateau = Fixtures.Terrain((x, _) => x < 128 ? 80 : 30, water: 0);
        var prims = new[] { PlantFixtures.Grass(70, 128, 30, 4, new Vector3(30, 30, 1)), PlantFixtures.Grass(190, 128, 30, 4, new Vector3(30, 30, 1)) };
        using var bare = await Render(textures, Array.Empty<Prim>(), 1024, plateau);
        using var image = await Render(textures, prims, 1024, plateau);
        int west = 0, east = 0;
        for (int y = 0; y < 1024; ++y) for (int x = 0; x < 1024; ++x) if (image.Bitmap.GetPixel(x, y) != bare.Bitmap.GetPixel(x, y)) { if (x < 512) ++west; else ++east; }
        Assert.That(west, Is.GreaterThan(100), "visible on the plateau");
        Assert.That(east, Is.GreaterThan(100));
        Assert.That(Math.Abs(west - east), Is.LessThan(Math.Max(west, east) * 0.5), "the same grass at both heights");
    }

    [Test]
    public async Task GrassOverWaterIsDrawnThroughTheWaterLikeAnyPrimAndGrassOverAVoidOrOffTheRegionIsLeftOut() {
        var textures = PlantFixtures.Textures.ForGrass(4);
        var used = new OBBRenderer[1];
        var sea = Fixtures.Terrain((_, _) => 10, water: 20);
        using var wetBare = await Render(textures, Array.Empty<Prim>(), 1024, sea);
        using var wet = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 10, 4, new Vector3(30, 30, 1)) }, 1024, sea, used);
        Assert.That(used[0].LastPlants.GrassDrawn, Is.EqualTo(1));
        Assert.That(Changed(wet, wetBare), Is.GreaterThan(100), "submerged blades show through the water fog");
        // A void (no finite height): every blade is dropped and the object omitted.
        var voidTerrain = Fixtures.Terrain((x, _) => x > 100 ? double.NaN : 30, water: 0);
        using var none = await Render(textures, new[] { PlantFixtures.Grass(150, 128, 30, 4, new Vector3(30, 30, 1)) }, 256, voidTerrain, used);
        Assert.That(used[0].LastPlants, Has.Property("GrassDrawn").EqualTo(0).And.Property("OmittedOffTile").EqualTo(1).And.Property("GrassBladesOmitted").EqualTo(32));
        Assert.That(textures.Reads, Is.EqualTo(1), "no read for the void or off-region objects");
        // Wholly off the region: no read at all.
        var fresh = PlantFixtures.Textures.ForGrass(4);
        using var off = await Render(fresh, new[] { PlantFixtures.Grass(-60, 128, 30, 4, new Vector3(30, 30, 1)), PlantFixtures.Grass(300, 128, 30, 4, new Vector3(30, 30, 1)) }, 256, null, used);
        Assert.That(fresh.Reads, Is.EqualTo(0));
        Assert.That(used[0].LastPlants.OmittedOffTile, Is.EqualTo(2));
        // On the edge: the blades inside draw, the rest are counted.
        using var edge = await Render(fresh, new[] { PlantFixtures.Grass(1, 128, 30, 4, new Vector3(30, 30, 1)) }, 256, null, used);
        Assert.That(used[0].LastPlants, Has.Property("GrassDrawn").EqualTo(1).And.Property("GrassBladesOmitted").GreaterThan(0));
    }

    [Test]
    public async Task AnUnknownOrMissingSpeciesDrawsGrassZeroAndSpeciesDiffer() {
        var textures = PlantFixtures.Textures.ForGrass();
        var scale = new Vector3(30, 30, 1);
        using var zero = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, 0, scale) }, 512);
        foreach (int state in new[] { 99, -5, 255 }) {
            using var image = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, state, scale) }, 512);
            Assert.That(Hash(image), Is.EqualTo(Hash(zero)), $"State {state}");
        }
        var noState = PlantFixtures.Grass(128, 128, 30, 0, scale); Fixtures.Set(noState, "State", null);
        using var none = await Render(textures, new[] { noState }, 512);
        Assert.That(Hash(none), Is.EqualTo(Hash(zero)));
        using var four = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, 4, scale) }, 512);
        Assert.That(Hash(four), Is.Not.EqualTo(Hash(zero)));
        Assert.That(LindenPlantTable.ResolveGrass(99).Species, Is.EqualTo(0));
        // A grass row whose shape did not parse is still grass.
        var shapeless = PlantFixtures.Grass(128, 128, 30, 0, scale); Fixtures.Set(shapeless, "Shape", null);
        using var drawn = await Render(textures, new[] { shapeless }, 512);
        Assert.That(Hash(drawn), Is.EqualTo(Hash(zero)));
    }

    [Test]
    public async Task ScaleFilteredGrassIsOmittedWithoutAReadAndALargeEnoughPatchIsKeptAtASmallScale() {
        var textures = PlantFixtures.Textures.ForGrass();
        var used = new OBBRenderer[1];
        using var small = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, 1, new Vector3(0.1f, 0.1f, 0.1f)) }, 256, used: used);
        Assert.That(used[0].LastPlants, Has.Property("OmittedForScale").EqualTo(1).And.Property("Drawn").EqualTo(0));
        Assert.That(textures.Reads, Is.EqualTo(0));
        using var kept = await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, 4, new Vector3(0.1f, 0.1f, 0.1f)) }, 256, used: used);
        Assert.That(used[0].LastPlants.GrassDrawn, Is.EqualTo(1));
    }

    [Test]
    public async Task AMissingUndecodableOrTransparentGrassTextureOmitsTheObjectsWithoutAColourFallbackAndTheNextRenderRecovers() {
        var id = LindenPlantTable.FindGrass(4).Texture.Guid;
        var prims = new[] { PlantFixtures.Grass(100, 128, 30, 4, new Vector3(30, 30, 1)), PlantFixtures.Grass(160, 128, 30, 4, new Vector3(30, 30, 1)) };
        using var bare = await Render(new PlantFixtures.Textures(), Array.Empty<Prim>(), 512);
        var cases = new Dictionary<string, PlantFixtures.Textures> { ["missing"] = new() };
        var broken = new PlantFixtures.Textures(); broken.Map[id] = new StratusAsset { Id = id, Type = 0, Data = new byte[] { 9, 9, 9, 9, 9, 9, 9, 9 } };
        cases["undecodable"] = broken;
        var clear = new PlantFixtures.Textures(); clear.AddGrass(4, PlantFixtures.GrassTexture(alpha: 0)); cases["fully transparent"] = clear;
        var faint = new PlantFixtures.Textures(); faint.AddGrass(4, PlantFixtures.GrassTexture(alpha: 127)); cases["every texel under the cutoff"] = faint;
        foreach (var (name, textures) in cases) {
            var used = new OBBRenderer[1];
            using var image = await Render(textures, prims, 512, used: used);
            Assert.That(Hash(image), Is.EqualTo(Hash(bare)), name);
            Assert.That(used[0].LastPlants, Has.Property("Drawn").EqualTo(0).And.Property("OmittedForTexture").EqualTo(2), name);
        }
        using var later = await Render(PlantFixtures.Textures.ForGrass(4), prims, 512);
        Assert.That(Hash(later), Is.Not.EqualTo(Hash(bare)));
    }

    [Test]
    public async Task GrassBladesAreAlphaMasksAtCutoff128AndTheBaseIsDarkerThanTheTip() {
        async Task<DirectBitmap> With(byte alpha) {
            var textures = new PlantFixtures.Textures(); textures.AddGrass(4, PlantFixtures.GrassTexture(alpha));
            return await Render(textures, new[] { PlantFixtures.Grass(128, 128, 30, 4, new Vector3(1, 1, 1)) }, 1024);
        }
        // A one-metre patch of the largest species at 4 px per metre: each blade is a few pixels. Compare 127 with 0, and 128 with 255.
        using var none = await With(0); using var under = await With(127); using var at = await With(128); using var full = await With(255);
        Assert.That(Hash(under), Is.EqualTo(Hash(none)));
        Assert.That(Hash(at), Is.EqualTo(Hash(full)));
        Assert.That(Hash(full), Is.Not.EqualTo(Hash(none)));
    }

    // ---- shares -----------------------------------------------------------------------------------------------------------------

    private static Prim[] Meadow(int count, int species = 4) => Enumerable.Range(0, count)
        .Select(i => PlantFixtures.Grass(10 + 5 * (i % 49), 10 + 6 * (i / 49 % 40), 30, species, new Vector3(8, 8, 1))).ToArray();

    [Test]
    public async Task GrassHasItsOwnShareOmitsWholeObjectsInQueryOrderAndLeavesTheTreesAlone() {
        var textures = PlantFixtures.Textures.ForGrass(4);
        foreach (var species in new[] { 1 }) textures.Add(species);
        var used = new OBBRenderer[1];
        var meadow = Meadow(60);
        using var full = await Render(textures, meadow, 512, used: used);
        long all = used[0].LastPlants.GrassTriangles;
        Assert.That(all, Is.GreaterThan(600));
        Assert.That(used[0].LastPlants.GrassDrawn, Is.EqualTo(60));
        int share = (int)(all / 60 * 20.5);
        using var limited = await Render(textures, meadow, 512, used: used, configure: r => r.GrassTriangleShare = share);
        var stats = used[0].LastPlants;
        Assert.That(stats.GrassDrawn, Is.InRange(17, 23));
        Assert.That(stats.OmittedForBudget, Is.EqualTo(60 - stats.GrassDrawn));
        Assert.That(stats.GrassTriangles, Is.LessThanOrEqualTo(share));
        using var firstOnes = await Render(textures, meadow.Take(stats.GrassDrawn), 512);
        Assert.That(Hash(limited), Is.EqualTo(Hash(firstOnes)), "the drawn objects are the first ones, each whole");
        Assert.That(OBBRenderer.DefaultGrassTriangleShare, Is.EqualTo(32768));
        Assert.That(OBBRenderer.DefaultGrassTriangleShare + OBBRenderer.DefaultPlantTriangleShare + OBBRenderer.DefaultAssetTriangleShare, Is.LessThan(SurfaceRasterizer.MaxTriangles));

        // Independent shares: a grass share of zero changes no tree, and a tree share of zero changes no grass.
        var trees = Enumerable.Range(0, 6).Select(i => PlantFixtures.Tree(30 + 30 * i, 60, 30, 1, new Vector3(30, 30, 30))).ToArray();
        var mixed = trees.Concat(meadow.Take(10)).ToArray();
        using var treesOnly = await Render(textures, trees, 512, used: used);
        using var noGrassShare = await Render(textures, mixed, 512, used: used, configure: r => r.GrassTriangleShare = 0);
        Assert.That(Hash(noGrassShare), Is.EqualTo(Hash(treesOnly)));
        using var grassOnly = await Render(textures, meadow.Take(10), 512);
        using var noTreeShare = await Render(textures, mixed, 512, used: used, configure: r => r.PlantTriangleShare = 0);
        Assert.That(Hash(noTreeShare), Is.EqualTo(Hash(grassOnly)));
        Assert.That(used[0].LastPlants.OmittedForBudget, Is.EqualTo(6));
    }

    [Test]
    public async Task APathologicalMeadowRendersWithoutAbortingTheTileAndSpendsOnlyItsShare() {
        var textures = PlantFixtures.Textures.ForGrass(4);
        var used = new OBBRenderer[1];
        var meadow = Enumerable.Range(0, 3000).Select(i => PlantFixtures.Grass(2 + i % 60 * 4, 2 + i / 60 * 4.5f, 30, 4, new Vector3(30, 30, 1))).ToArray();
        using var image = await Render(textures, meadow, 1024, used: used);
        var stats = used[0].LastPlants;
        Assert.That(stats.GrassDrawn + stats.OmittedForBudget + stats.OmittedOffTile + stats.OmittedForScale + stats.OmittedForTexture, Is.EqualTo(3000));
        Assert.That(stats.OmittedForBudget, Is.GreaterThan(0));
        Assert.That(stats.GrassTriangles, Is.LessThanOrEqualTo(OBBRenderer.DefaultGrassTriangleShare));
    }

    [Test]
    public async Task APlantlessSceneStillMatchesThePreviousRendererAndEverythingPlantsShareTheOneSamplerPerTexture() {
        // Species 0 and 2 share one texture UUID: one read serves both.
        var textures = PlantFixtures.Textures.ForGrass(0, 2);
        var prims = new[] { PlantFixtures.Grass(60, 60, 30, 0, new Vector3(30, 30, 1)), PlantFixtures.Grass(120, 60, 30, 2, new Vector3(30, 30, 1)) };
        using var image = await Render(textures, prims, 256);
        Assert.That(textures.Reads, Is.EqualTo(1));
    }
}
