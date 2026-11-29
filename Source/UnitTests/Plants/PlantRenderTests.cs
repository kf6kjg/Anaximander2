using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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
/// Linden trees through the production renderer (Brief 05 T2, ADR 0039): species and texture, alpha-mask faces, the plant scale filter, omission
/// when the texture is unusable, the triangle budget, rotation, and the leaves of the default path left alone. Every texture is synthetic and is
/// served under the species' library UUID by a fake asset source; nothing here was compared with a viewer, a grid asset store or a live database.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantRenderTests {
    private static readonly SKColor Ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();

    private static Terrain Flat(double height = 30) => Fixtures.Terrain((_, _) => height, water: 0);
    private static string Hash(DirectBitmap image) => EnvironmentScene.Hash(image);
    private static IEnumerable<SKColor> Pixels(DirectBitmap image) {
        for (int y = 0; y < image.Height; ++y) for (int x = 0; x < image.Width; ++x) yield return image.Bitmap.GetPixel(x, y);
    }
    /// <summary>The pixels where a render differs from the same render without plants (the terrain is noisy, so "ground" is whatever the bare render shows).</summary>
    private static List<(int X, int Y)> Changed(DirectBitmap image, DirectBitmap bare) {
        var changed = new List<(int, int)>();
        for (int y = 0; y < image.Height; ++y) for (int x = 0; x < image.Width; ++x) if (image.Bitmap.GetPixel(x, y) != bare.Bitmap.GetPixel(x, y)) changed.Add((x, y));
        return changed;
    }

    private static Task<DirectBitmap> Render(PlantFixtures.Textures textures, IEnumerable<Prim> prims, int size = 256, OBBRenderer[] used = null,
            Action<OBBRenderer> configure = null) => PlantFixtures.RenderAsync(textures, Flat(), prims, size, null, used, configure);

    // ---- species, texture and faces -------------------------------------------------------------------------------------------

    [Test]
    public async Task ATreeIsDrawnFromItsSpeciesTextureAndTheTextureEntryOfThePrimIsIgnored() {
        var textures = PlantFixtures.Textures.For(1);
        // The prim carries a texture entry naming another, unserved texture: the viewer ignores it, so must the map.
        var foreign = new Primitive.TextureEntry(new UUID(Guid.NewGuid())).GetBytes();
        var prims = new[] { PlantFixtures.Tree(64, 64, 30, 1, new Vector3(40, 40, 40), texture: foreign), PlantFixtures.Tree(128, 128, 30, 1, new Vector3(40, 40, 40)),
            PlantFixtures.Tree(190, 60, 30, 1, new Vector3(40, 40, 40), texture: Array.Empty<byte>()) };
        var used = new OBBRenderer[1];
        using var image = await Render(textures, prims, 512, used);
        using var bare = await Render(textures, Array.Empty<Prim>(), 512);
        Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(3));
        Assert.That(textures.Requested.Distinct(), Is.EqualTo(new[] { LindenPlantTable.FindTree(1).Texture.Guid }));
        Assert.That(textures.Reads, Is.EqualTo(1), "one read for three trees of one species: the sampler is shared within the render");
        Assert.That(Changed(image, bare).Count, Is.GreaterThan(3000));
        Assert.That(Pixels(image).Count(c => c == PlantFixtures.Leaf(1)), Is.GreaterThan(100), "the species' own leaf colour, from its texture");
    }

    [Test]
    public async Task LeafFacesAreAlphaMasksAtCutoff128AlphaOf127IsAsAbsentAsZeroAndAlphaOf128IsDrawnWhole() {
        var prim = new[] { PlantFixtures.Tree(128, 128, 30, 1, new Vector3(100, 100, 100)) };
        async Task<DirectBitmap> With(byte barkAlpha, byte leafAlpha) {
            var textures = new PlantFixtures.Textures(); textures.Add(1, PlantFixtures.Texture(PlantFixtures.Leaf(1), barkAlpha, leafAlpha));
            return await Render(textures, prim, 512);
        }
        // Bark opaque throughout so the plant itself is never omitted; only the leaf art varies.
        using var none = await With(255, 0); using var under = await With(255, 127); using var at = await With(255, 128); using var full = await With(255, 255);
        Fixtures.Review("plants-mask-oak-leaf-255.png", full.Bitmap);
        Fixtures.Review("plants-mask-oak-leaf-128.png", at.Bitmap);
        Fixtures.Review("plants-mask-oak-leaf-127.png", under.Bitmap);
        Assert.That(Hash(under), Is.EqualTo(Hash(none)), "127 is below the cutoff: nothing is drawn, and nothing is blended at 50 percent");
        Assert.That(Hash(at), Is.Not.EqualTo(Hash(under)));
        Assert.That(Hash(at), Is.EqualTo(Hash(full)), "alpha 128 passes and draws fully opaque: the same picture as alpha 255");
        var leaf = PlantFixtures.Leaf(1);
        Assert.That(Pixels(none).Count(c => c == leaf), Is.EqualTo(0));
        Assert.That(Pixels(full).Count(c => c == leaf), Is.GreaterThan(500));
        // The canopy is ragged: ground shows through holes inside it.
        using var bare = await Render(PlantFixtures.Textures.For(1), Array.Empty<Prim>(), 512);
        var covered = Changed(full, bare);
        int holes = 0;
        for (int y = covered.Min(c => c.Y); y <= covered.Max(c => c.Y); y += 1)
            for (int x = covered.Min(c => c.X); x <= covered.Max(c => c.X); x += 1)
                if (full.Bitmap.GetPixel(x, y) == bare.Bitmap.GetPixel(x, y)) ++holes;
        Assert.That(holes, Is.GreaterThan(200), "ground shows between and inside the cards");
    }

    [Test]
    public async Task BarkFacesAreAlphaMasksToo() {
        var prim = new[] { PlantFixtures.Tree(128, 128, 30, 1, new Vector3(100, 100, 100)) };
        async Task<DirectBitmap> With(byte barkAlpha) {
            var textures = new PlantFixtures.Textures(); textures.Add(1, PlantFixtures.Texture(PlantFixtures.Leaf(1), barkAlpha));
            return await Render(textures, prim, 512);
        }
        using var none = await With(0); using var under = await With(127); using var at = await With(128); using var full = await With(255);
        Assert.That(Hash(under), Is.EqualTo(Hash(none)), "bark under the cutoff is not drawn, not blended either");
        Assert.That(Hash(at), Is.Not.EqualTo(Hash(under)), "bark at 128 draws");
        Assert.That(Hash(at), Is.EqualTo(Hash(full)));
        // The trunk and branches add pixels the leaves alone do not.
        Assert.That(Changed(full, none).Count, Is.GreaterThan(100));
    }

    // ---- texture trouble omits the plant ---------------------------------------------------------------------------------------

    [Test]
    public async Task AMissingUndecodableOrTransparentTextureOmitsTheTreeWithoutAColourFallbackAndTheNextRenderRecovers() {
        var prims = new[] { PlantFixtures.Tree(100, 128, 30, 1, new Vector3(60, 60, 60)), PlantFixtures.Tree(160, 128, 30, 1, new Vector3(60, 60, 60)) };
        using var bare = await Render(new PlantFixtures.Textures(), Array.Empty<Prim>());
        var id = LindenPlantTable.FindTree(1).Texture.Guid;
        var cases = new Dictionary<string, PlantFixtures.Textures>();
        cases["missing"] = new PlantFixtures.Textures();
        var broken = new PlantFixtures.Textures(); broken.Map[id] = new StratusAsset { Id = id, Type = 0, Data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 } };
        cases["undecodable"] = broken;
        var clear = new PlantFixtures.Textures(); clear.Add(1, PlantFixtures.Texture(PlantFixtures.Leaf(1), barkAlpha: 0, leafAlpha: 0));
        cases["fully transparent"] = clear;
        var faint = new PlantFixtures.Textures(); faint.Add(1, PlantFixtures.Texture(PlantFixtures.Leaf(1), barkAlpha: 100, leafAlpha: 127));
        cases["every texel under the cutoff"] = faint;
        foreach (var (name, textures) in cases) {
            var used = new OBBRenderer[1];
            using var image = await Render(textures, prims, 256, used);
            Assert.That(Hash(image), Is.EqualTo(Hash(bare)), name);
            Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(0), name);
            Assert.That(used[0].LastPlants.OmittedForTexture, Is.EqualTo(2), name);
            Assert.That(Pixels(image).Distinct().Count(), Is.EqualTo(Pixels(bare).Distinct().Count()), $"{name}: no colour of any fallback");
        }
        // A missing texture is not remembered: a render after it arrives draws the trees.
        using var later = await Render(PlantFixtures.Textures.For(1), prims);
        Assert.That(Hash(later), Is.Not.EqualTo(Hash(bare)));
    }

    [Test]
    public async Task AnUnusableSpeciesTextureCostsOneReadPerRenderAndLeavesOtherSpeciesDrawn() {
        var textures = PlantFixtures.Textures.For(0);       // species 1's texture is not served
        var prims = new[] { PlantFixtures.Tree(60, 60, 30, 1, new Vector3(40, 40, 40)), PlantFixtures.Tree(90, 60, 30, 1, new Vector3(40, 40, 40)),
            PlantFixtures.Tree(150, 150, 30, 0, new Vector3(40, 40, 40)) };
        var used = new OBBRenderer[1];
        using var image = await Render(textures, prims, 256, used);
        Assert.That(used[0].LastPlants, Has.Property("Drawn").EqualTo(1).And.Property("OmittedForTexture").EqualTo(2));
        Assert.That(textures.Requested.Count(r => r == LindenPlantTable.FindTree(1).Texture.Guid), Is.EqualTo(1));
        Assert.That(Pixels(image).Count(c => c == PlantFixtures.Leaf(0)), Is.GreaterThan(100));
    }

    // ---- species resolution -----------------------------------------------------------------------------------------------------

    [Test]
    public async Task AnUnknownOrMissingSpeciesDrawsTheLowestDefinedSpeciesAndNewTreeIsATree() {
        var textures = PlantFixtures.Textures.For(0);
        var lowest = LindenPlantTable.ResolveTree(99);
        Assert.That(lowest.Species, Is.EqualTo(LindenPlantTable.Trees.Min(t => t.Species)));
        using var reference = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30)) });
        Assert.That(Pixels(reference).Any(c => c == PlantFixtures.Leaf(0)));
        foreach (var variant in new[] { PlantFixtures.Tree(128, 128, 30, 99, new Vector3(30, 30, 30)), PlantFixtures.Tree(128, 128, 30, -3, new Vector3(30, 30, 30)),
                PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30), pcode: 111), PlantFixtures.Tree(128, 128, 30, 255, new Vector3(30, 30, 30), pcode: 111) }) {
            using var image = await Render(textures, new[] { variant });
            Assert.That(Hash(image), Is.EqualTo(Hash(reference)), $"State {variant.State} PCode {variant.PCode}");
        }
        // No State at all (a NULL column) is species 0 as well.
        var noState = PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30));
        Fixtures.Set(noState, "State", null);
        using var none = await Render(textures, new[] { noState });
        Assert.That(Hash(none), Is.EqualTo(Hash(reference)));
        // Different species differ.
        var other = PlantFixtures.Textures.For(0, 1);
        using var oak = await Render(other, new[] { PlantFixtures.Tree(128, 128, 30, 1, new Vector3(30, 30, 30)) });
        Assert.That(Hash(oak), Is.Not.EqualTo(Hash(reference)));
    }

    [Test]
    public async Task GrassIsReadAndSkippedUntilItsStageAndNeverReadsAnAssetOrBreaksAnything() {
        var textures = PlantFixtures.Textures.For(0);
        var grass = new[] { PlantFixtures.Tree(100, 100, 30, 0, new Vector3(3, 3, 3), pcode: 95), PlantFixtures.Tree(150, 100, 30, 99, new Vector3(0.5f, 0.5f, 0.5f), pcode: 95) };
        var used = new OBBRenderer[1];
        using var image = await Render(textures, grass, 256, used);
        using var bare = await Render(textures, Array.Empty<Prim>());
        Assert.That(Hash(image), Is.EqualTo(Hash(bare)));
        Assert.That(textures.Reads, Is.EqualTo(0));
        Assert.That(used[0].LastPlants, Has.Property("GrassSkipped").EqualTo(2).And.Property("Drawn").EqualTo(0));
        // A grass row whose shape did not parse is still grass (PCode is read on its own).
        var odd = PlantFixtures.Tree(100, 100, 30, 0, pcode: 95);
        Fixtures.Set(odd, "Shape", null);
        using var image2 = await Render(textures, new[] { odd });
        Assert.That(Hash(image2), Is.EqualTo(Hash(bare)));
        // And a tree whose shape did not parse is still a tree.
        var shapeless = PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30));
        Fixtures.Set(shapeless, "Shape", null);
        using var drawn = await Render(textures, new[] { shapeless });
        using var withShape = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 0, new Vector3(30, 30, 30)) });
        Assert.That(Hash(drawn), Is.EqualTo(Hash(withShape)));
        Assert.That(Hash(drawn), Is.Not.EqualTo(Hash(bare)));
    }

    // ---- the scale filter -------------------------------------------------------------------------------------------------------

    [TestCase(1f, 1f, 1f, 0.5f, 0.5f, 0.5f, false)]
    [TestCase(1.01f, 1.01f, 1.01f, 0f, 0f, 0f, true)]
    [TestCase(0.5f, 0.5f, 0.5f, 1.5f, 1.5f, 1.5f, true)]     // prim below 1 m, rendered plant larger: kept
    [TestCase(0.5f, 0.5f, 0.5f, 0.9f, 0.9f, 0.9f, false)]    // both small: omitted
    [TestCase(3f, 3f, 0.1f, 0.5f, 0.5f, 0.4f, false)]        // the Z axis fails on both
    [TestCase(3f, 3f, 0.1f, 0.5f, 0.5f, 1.2f, true)]         // the Z axis passes through the rendered size alone
    [TestCase(0.1f, 3f, 3f, 1.2f, 0.5f, 0.5f, true)]         // X through the rendered size
    [TestCase(3f, 0.1f, 3f, 0.5f, 1.0f, 0.5f, false)]        // Y at exactly 1 m fails: the test is strictly greater
    public void TheScaleFilterTakesTheLargerOfPrimScaleAndRenderedSizeOnEachAxis(float sx, float sy, float sz, float rx, float ry, float rz, bool kept) =>
        Assert.That(PlantPlacement.PassesScaleFilter(new Vector3(sx, sy, sz), new Vector3(rx, ry, rz)), Is.EqualTo(kept));

    [Test]
    public void ARenderedTreeSizeIsTheSpeciesBoundsTimesAbsoluteScaleTimesPointZeroFive() {
        var pine = LindenPlantTable.FindTree(0);
        var bounds = TreeTemplateBuilder.GetBounds(pine.Species).Value;
        var scale = new Vector3(4, 3, 12);
        float radius = PlantPlacement.Radius(scale);
        Assert.That(radius, Is.EqualTo(MathF.Sqrt(16 + 9 + 144) * 0.05f).Within(1e-6));
        var size = PlantPlacement.RenderedSize(bounds, radius);
        Assert.That(size.X, Is.EqualTo(bounds.Size.X * radius).Within(1e-5));
        Assert.That(size.Z, Is.EqualTo(bounds.Size.Z * radius).Within(1e-5));
        Assert.That(PlantPlacement.Radius(new Vector3(float.NaN, 1, 1)), Is.EqualTo(0));
    }

    [Test]
    public async Task ATreeSmallerThanOneMetreInScaleIsKeptWhenItsRenderedSizeIsLargerAndOmittedWhenBothAreSmallPerAxis() {
        var textures = PlantFixtures.Textures.For(0, 15);
        var used = new OBBRenderer[1];
        // Pine 1 at scale 0.6: |scale| 1.04, radius 0.052, a tree about 1.8 x 1.8 x 1.9 m: kept although every scale axis is below 1.
        using var kept = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 0, new Vector3(0.6f, 0.6f, 0.6f)) }, 256, used);
        Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(1));
        // A fern (3.8 x 3.9 x 1.6 at unit radius) at scale 0.3: about 0.1 m, and a scale of 0.3: omitted.
        using var both = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 15, new Vector3(0.3f, 0.3f, 0.3f)) }, 256, used);
        Assert.That(used[0].LastPlants, Has.Property("Drawn").EqualTo(0).And.Property("OmittedForScale").EqualTo(1));
        Assert.That(textures.Requested.Contains(LindenPlantTable.FindTree(15).Texture.Guid), Is.False, "an omitted tree reads no asset");
        // Per axis: the same fern at (3, 3, 0.1) is 0.57 x 0.58 x 0.24 rendered with Z scale 0.1, so its Z fails both; at (3, 3, 3) all three axes pass by scale.
        var thin = PlantFixtures.Tree(128, 128, 30, 15, new Vector3(3, 3, 0.1f));
        using var flat = await Render(textures, new[] { thin }, 256, used);
        Assert.That(used[0].LastPlants.OmittedForScale, Is.EqualTo(1), "the Z axis is below 1 m in scale and in rendered size");
        using var tall = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 15, new Vector3(3, 3, 3)) }, 256, used);
        Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(1));
        // A prim axis of zero does not make a tree unusable: the viewer sizes it from |scale| and the rendered size can still pass.
        using var degenerate = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 0, new Vector3(0, 12, 0)) }, 256, used);
        Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(1));
        // Rotating the prim does not change the decision: the filter is in the plant's own frame.
        var tilted = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);
        using var rotated = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 30, 15, new Vector3(3, 3, 0.1f), tilted) }, 256, used);
        Assert.That(used[0].LastPlants.OmittedForScale, Is.EqualTo(1));
    }

    // ---- placement, region and altitude ------------------------------------------------------------------------------------------

    [Test]
    public async Task ATreeWhollyOffTheRegionOrAboveTheAltitudeBoundIsOmittedWithoutReadingItsTexture() {
        var textures = PlantFixtures.Textures.For(0);
        var used = new OBBRenderer[1];
        var offside = new[] { PlantFixtures.Tree(-100, 128, 30, 0, new Vector3(30, 30, 30)), PlantFixtures.Tree(400, 128, 30, 0, new Vector3(30, 30, 30)),
            PlantFixtures.Tree(128, 128, 300, 0, new Vector3(30, 30, 30)) };
        using var image = await Render(textures, offside, 256, used);
        using var bare = await Render(textures, Array.Empty<Prim>());
        Assert.That(Hash(image), Is.EqualTo(Hash(bare)));
        Assert.That(textures.Reads, Is.EqualTo(0));
        Assert.That(used[0].LastPlants.OmittedOffTile, Is.EqualTo(2));
        // A neighbour's tree overhanging the edge (shifted like any prim) draws the part inside.
        using var edge = await Render(textures, new[] { PlantFixtures.Tree(-2, 128, 30, 0, new Vector3(60, 60, 60)) }, 256, used);
        Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(1));
        Assert.That(Enumerable.Range(0, 256).Any(y => edge.Bitmap.GetPixel(0, y) == PlantFixtures.Leaf(0)));
        Assert.That(Enumerable.Range(0, 256).All(y => edge.Bitmap.GetPixel(255, y) == Ground));
    }

    [Test]
    public async Task AChildTreeStandsWhereItsRootRotationPutsIt() {
        var textures = PlantFixtures.Textures.For(0);
        var root = new Quaternion(0, 0, MathF.Sin(MathF.PI / 4), MathF.Cos(MathF.PI / 4));   // 90 degrees about Z
        var child = PlantFixtures.Tree(100, 100, 30, 0, new Vector3(30, 30, 30));
        Fixtures.Set(child, "Position", new Vector3(40, 0, 0));
        Fixtures.Set(child, "RootRotation", root);
        var direct = PlantFixtures.Tree(100, 140, 30, 0, new Vector3(30, 30, 30), root);
        using var linked = await Render(textures, new[] { child });
        using var placed = await Render(textures, new[] { direct });
        // A child 40 m along the root's X, turned a quarter, stands at (100, 140) with the product rotation: the same picture.
        Assert.That(Hash(linked), Is.EqualTo(Hash(placed)));
    }

    // ---- rotation ----------------------------------------------------------------------------------------------------------------

    [TestCase(0f, 0f, 0f)]
    [TestCase(0f, 0f, 90f)]
    [TestCase(180f, 0f, 0f)]
    [TestCase(90f, 0f, 0f)]
    [TestCase(35f, 20f, 130f)]
    public void PlacementIsPositionPlusRotationTimesRadiusTimesTemplatePointMinusTheBaseOffset(float rollDegrees, float pitchDegrees, float yawDegrees) {
        var rotation = Quaternion.Normalize(Quaternion.CreateFromEulers(rollDegrees * MathF.PI / 180, pitchDegrees * MathF.PI / 180, yawDegrees * MathF.PI / 180));
        var template = TreeTemplateBuilder.Build(1, 5);
        var position = new Vector3(120, 80, 33);
        float radius = 0.37f;
        var placed = PlantPlacement.Place(template, rotation, radius, position);
        int bark = template.Mesh.Vertices.Length;
        Assert.That(placed.Vertices.Length, Is.EqualTo(bark + 4 * template.Cards.Length));
        for (int i = 0; i < bark; ++i) {
            var p = template.Mesh.Vertices[i].Position;
            var expected = position + p * radius * rotation + new Vector3(0, 0, -0.1f);
            Assert.That(Vector3.Distance(placed.Vertices[i].Position, expected), Is.LessThan(1e-4f), $"bark vertex {i}");
        }
        // The cards come from the template's own rule and are never face down, whatever the rotation.
        var cards = template.PlaceLeafCards(rotation, radius, position);
        for (int i = 0; i < cards.Vertices.Length; ++i) Assert.That(placed.Vertices[bark + i], Is.EqualTo(cards.Vertices[i]));
        foreach (var triangle in placed.Triangles.Where(t => t.Face == TreeTemplateBuilder.LeafFace)) {
            var a = placed.Vertices[triangle.A].Position; var b = placed.Vertices[triangle.B].Position; var c = placed.Vertices[triangle.C].Position;
            Assert.That(Vector3.Cross(b - a, c - a).Z, Is.GreaterThanOrEqualTo(-1e-6f), "no card faces down");
        }
        Assert.That(placed.Triangles.Count(t => t.Face == TreeTemplateBuilder.BarkFace), Is.EqualTo(template.Mesh.Triangles.Length));
        Assert.That(placed.Triangles.Count(t => t.Face == TreeTemplateBuilder.LeafFace), Is.EqualTo(2 * template.Cards.Length));
    }

    [Test]
    public async Task ATurnedTreeTurnsItsCanopyAboutItsBaseAndAnUpsideDownTreeHangsBelowItsPosition() {
        var textures = PlantFixtures.Textures.For(9);       // Pine 2: 22 x 22 x 32 at unit radius, a tall tree
        var scale = new Vector3(20, 20, 20);
        // The base floats 90 m over the flat ground, so an upside-down crown (54 m below the base) is still above it and nothing is buried.
        using var bare = await Render(textures, Array.Empty<Prim>(), 512);
        async Task<(double X, double Row, int MinX, int MaxX, int MinRow, int MaxRow)> Shape(Quaternion? rotation) {
            using var image = await Render(textures, new[] { PlantFixtures.Tree(128, 128, 120, 9, scale, rotation) }, 512);
            var hits = Changed(image, bare);
            Assert.That(hits.Count, Is.GreaterThan(100));
            return (hits.Average(h => h.X), hits.Average(h => h.Y), hits.Min(h => h.X), hits.Max(h => h.X), hits.Min(h => h.Y), hits.Max(h => h.Y));
        }
        var upright = await Shape(null);
        // Tipped 90 degrees about X (the tree's +Z goes to -Y: south): its crown, about 31 * 0.05 * |scale| = 54 m up, now stands that far south of the base.
        var tipped = await Shape(Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2));
        var inverted = await Shape(Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI));
        var yawed = await Shape(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2));
        const int baseX = 256, baseRow = 256;     // 2 px per metre, row grows southward
        Assert.That(upright.X, Is.EqualTo(baseX).Within(30));
        Assert.That(upright.Row, Is.EqualTo(baseRow).Within(60), "seen from above an upright tree is a canopy around its base");
        Assert.That(tipped.MaxRow, Is.GreaterThan(baseRow + 60), "the crown reaches south of the base");
        Assert.That(tipped.MinRow, Is.GreaterThanOrEqualTo(baseRow - 40), "and nothing lies north of the base but the trunk's own width");
        Assert.That(tipped.X, Is.EqualTo(baseX).Within(30));
        Assert.That(inverted.X, Is.EqualTo(baseX).Within(30));
        Assert.That(inverted.Row, Is.EqualTo(baseRow).Within(60), "a tree hanging below its position still shows its leaves about the base");
        // A quarter turn about Z turns a tree whose canopy is centred on its trunk in place: the same area, still about the base.
        Assert.That(yawed.X, Is.EqualTo(baseX).Within(30));
        Assert.That(yawed.Row, Is.EqualTo(baseRow).Within(60));
    }

    // ---- the triangle budget -----------------------------------------------------------------------------------------------------

    private static Prim[] Grove(int count, int species = 1, float scale = 30) => Enumerable.Range(0, count)
        .Select(i => PlantFixtures.Tree(20 + 25 * (i % 9), 30 + 30 * (i / 9 % 8), 30, species, new Vector3(scale, scale, scale))).ToArray();

    [Test]
    public async Task TreesAboveThePlantTriangleShareAreOmittedWholeInQueryOrderNeverSimplified() {
        var textures = PlantFixtures.Textures.For(1);
        var all = Grove(12);
        var used = new OBBRenderer[1];
        using var full = await Render(textures, all, 256, used);
        long perTree = used[0].LastPlants.Triangles / 12;
        Assert.That(used[0].LastPlants.Drawn, Is.EqualTo(12));
        Assert.That(used[0].LastPlants.Triangles, Is.GreaterThan(500));
        // A share of 5.5 trees: the first five draw, the rest are omitted whole, and the picture is exactly the first five trees' picture.
        int share = (int)(perTree * 5.5);
        using var limited = await Render(textures, all, 256, used, r => r.PlantTriangleShare = share);
        var stats = used[0].LastPlants;
        Assert.That(stats.Drawn, Is.InRange(4, 6));
        Assert.That(stats.OmittedForBudget, Is.EqualTo(12 - stats.Drawn));
        Assert.That(stats.Triangles, Is.LessThanOrEqualTo(share));
        using var firstOnes = await Render(textures, all.Take(stats.Drawn), 256);
        Assert.That(Hash(limited), Is.EqualTo(Hash(firstOnes)), "the drawn trees are the first ones, each whole");
        // Deterministic: the same inputs give the same omissions.
        using var again = await Render(textures, all, 256, used, r => r.PlantTriangleShare = share);
        Assert.That(Hash(again), Is.EqualTo(Hash(limited)));
        // A share of zero omits everything and reads no asset beyond what the first judged tree needs (none: the budget is judged before the read).
        var fresh = PlantFixtures.Textures.For(1);
        using var none = await Render(fresh, all, 256, used, r => r.PlantTriangleShare = 0);
        Assert.That(used[0].LastPlants, Has.Property("Drawn").EqualTo(0).And.Property("OmittedForBudget").EqualTo(12));
        Assert.That(fresh.Reads, Is.EqualTo(0));
    }

    [Test]
    public async Task ThePixelTestShareStopsATreeThatWouldOverrunTheRasterizersWorkBudget() {
        var textures = PlantFixtures.Textures.For(1);
        var used = new OBBRenderer[1];
        using var limited = await Render(textures, Grove(12), 256, used, r => r.PlantPixelShare = 20_000);
        Assert.That(used[0].LastPlants.Drawn, Is.InRange(1, 11));
        Assert.That(used[0].LastPlants.OmittedForBudget, Is.EqualTo(12 - used[0].LastPlants.Drawn));
    }

    [Test]
    public async Task ATemplateOverThePerPlantCapIsOmittedAndNeverASimplerTree() {
        var textures = PlantFixtures.Textures.For(1);
        var used = new OBBRenderer[1];
        using var image = await Render(textures, Grove(3), 256, used, r => r.PlantTemplateTriangleCap = 50);
        using var bare = await Render(textures, Array.Empty<Prim>());
        Assert.That(Hash(image), Is.EqualTo(Hash(bare)));
        Assert.That(used[0].LastPlants, Has.Property("Drawn").EqualTo(0).And.Property("OmittedForTemplate").EqualTo(3));
    }

    [Test]
    public async Task APathologicalForestRendersWithoutAbortingTheTileAndSpendsOnlyItsShare() {
        // 600 of the largest species (about 3500 triangles each at the smallest detail): far over any budget. The render must complete.
        var textures = PlantFixtures.Textures.For(8);
        var forest = Enumerable.Range(0, 600).Select(i => PlantFixtures.Tree(5 + i % 25 * 10, 5 + i / 25 * 10, 30, 8, new Vector3(60, 60, 60))).ToArray();
        var used = new OBBRenderer[1];
        using var image = await Render(textures, forest, 256, used);
        var stats = used[0].LastPlants;
        Assert.That(stats.Drawn + stats.OmittedForBudget + stats.OmittedForScale + stats.OmittedOffTile + stats.OmittedForTemplate + stats.OmittedForTexture, Is.EqualTo(600));
        Assert.That(stats.OmittedForBudget, Is.GreaterThan(0));
        Assert.That(stats.Triangles, Is.LessThanOrEqualTo(OBBRenderer.DefaultPlantTriangleShare));
        Assert.That(OBBRenderer.DefaultPlantTriangleShare + OBBRenderer.DefaultAssetTriangleShare, Is.LessThan(SurfaceRasterizer.MaxTriangles),
            "plants and assets together leave room for parametric prims");
        Assert.That(OBBRenderer.DefaultPlantTriangleShare, Is.EqualTo(65536));
        Assert.That(stats.TemplateBuilds, Is.LessThanOrEqualTo(3), "one template per (species, sides) for the whole render");
    }

    // ---- per-render state --------------------------------------------------------------------------------------------------------

    [Test]
    public async Task TemplatesAreBuiltOncePerSpeciesAndDetailPerRenderAndNothingSurvivesTheRender() {
        var textures = PlantFixtures.Textures.For(0, 1);
        var prims = Grove(20, 1).Concat(Grove(5, 0)).ToArray();
        var used = new OBBRenderer[1];
        using var first = await Render(textures, prims, 256, used);
        int builds = used[0].LastPlants.TemplateBuilds;
        Assert.That(builds, Is.InRange(2, 6), "20 oaks and 5 pines at one or two detail levels");
        using var second = await Render(textures, prims, 256, used);
        Assert.That(used[0].LastPlants.TemplateBuilds, Is.EqualTo(builds), "a second render builds its own templates again: nothing static is kept");
        Assert.That(Hash(second), Is.EqualTo(Hash(first)));
    }

    [Test]
    public void TheTemplateCacheIsThreadSafeBoundedAndPerInstance() {
        var cache = new TreeTemplateCache();
        var results = new TreeTemplate[64];
        Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => results[i] = cache.Get(i % 2, 3 + i % 3));
        Assert.That(cache.Builds, Is.EqualTo(6), "two species x three side counts, each built once however many threads asked");
        Assert.That(cache.Count, Is.EqualTo(6));
        for (int i = 0; i < 64; ++i) Assert.That(results[i], Is.SameAs(cache.Get(i % 2, 3 + i % 3)));
        Assert.That(new TreeTemplateCache().Builds, Is.EqualTo(0), "a new render's cache starts empty");
        Assert.That(new TreeTemplateCache(maximumTriangles: 5).Get(1, 3), Is.Null, "over the cap");
        // The bound: past it a template is built but not kept.
        var small = new TreeTemplateCache();
        foreach (var species in LindenPlantTable.Trees.Select(t => t.Species)) for (int sides = 3; sides <= 5; ++sides) small.Get(species, sides);
        Assert.That(small.Count, Is.LessThanOrEqualTo(TreeTemplateCache.MaximumEntries));
    }

    [Test]
    public async Task CancellationDuringARenderOfTreesPropagatesAndLeavesNoStateBehind() {
        using var cts = new CancellationTokenSource();
        var textures = PlantFixtures.Textures.For(1);
        await using var cache = new TextureCache(async (id, ct) => { cts.Cancel(); await Task.Delay(50, CancellationToken.None); return textures.Map[id]; });
        using var image = new DirectBitmap(256, 256);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        await AssertCancelled(() => renderer.RenderAsync(Flat(), new Vector2(1000, 1000), Grove(4), image, cts.Token));
        // The same renderer renders normally afterwards.
        await using var cache2 = new TextureCache(textures.Read);
        var renderer2 = new OBBRenderer(EnvironmentScene.Config(), cache2);
        await renderer2.RenderAsync(Flat(), new Vector2(1000, 1000), Grove(4), image, CancellationToken.None);
        Assert.That(renderer2.LastPlants.Drawn, Is.EqualTo(4));
    }

    private static async Task AssertCancelled(Func<Task> render) {
        try { await render(); }
        catch (OperationCanceledException) { return; }
        Assert.Fail("The render was not cancelled.");
    }

    // ---- scenes without plants are the earlier pictures --------------------------------------------------------------------------

    [Test]
    public async Task APlantlessSceneIsByteIdenticalWithAndWithoutThePlantPassAndAPrimWithoutPCodeStaysAnOrdinaryPrim() {
        var terrain = EnvironmentScene.Islands();
        await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
        using var plain = new DirectBitmap(256, 256);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        await renderer.RenderAsync(terrain, new Vector2(1000, 1000), EnvironmentScene.IslandPrims(), plain);
        Assert.That(renderer.LastPlants, Is.EqualTo(default(OBBRenderer.PlantRenderStats) with { }));
        // The hash is the one the Brief 04 water golden pins for this very scene (EnvironmentWaterTests.GoldenPlain).
        Assert.That(Hash(plain), Is.EqualTo("BA0FC6CE85D05E9871292C579BBDF410A0AA7FF779F105EA2F5A2905AA09A60A"));
    }
}
