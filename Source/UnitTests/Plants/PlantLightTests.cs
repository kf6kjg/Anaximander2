using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Plants;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Plants;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;
using UnitTests.Geometry;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// The plants' per-instance light (ADR 0082): each delivered tree's grid of sun visibility and local light over its model's box, a blade's
/// one sample, their packing into the plant content, the parents', and the plants as casters on the structures' texels.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantLightTests {
    private const float Ground = 30;
    private const int Species = 2;
    private static readonly Terrain Flat = Fixtures.Terrain((_, _) => Ground, water: 0);

    private static Prim Tree(float x, float y, double yawDegrees = 0, int species = Species) =>
        PlantInstanceTests.Own(PlantFixtures.Tree(x, y, Ground, species, new Vector3(8, 8, 12),
            Quaternion.CreateFromEulers(0, 0, (float)(yawDegrees * Math.PI / 180))));

    /// <summary>A production bake of the region with these rows; its plant content as read back from the glb.</summary>
    internal static async Task<PlantContent> BakeAsync(IReadOnlyList<Prim> prims, EnvironmentFrame frame, PrimLight[] lights = null,
            PlantFixtures.Textures textures = null) {
        textures ??= PlantFixtures.Textures.For(Species, 7, 13);
        await using var cache = new TextureCache(textures.Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
        var baker = new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: 64);
        var bake = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 1001, 1000, Flat, prims, StructureBake.AllNeighbours, new Vector2(1001, 1000),
            EnvironmentField.Uniform(frame), lights ?? [], _ => false, _ => false, CancellationToken.None);
        bake.Drape?.Dispose();
        return PlantContent.Read(bake.Structure.Plants);
    }

    private static PlantInstance OnlyTree(PlantContent content) => content.Groups.Single(g => g.Kind == PlantKind.Tree).Instances.Single();

    /// <summary>The placed box of a tree instance (metres east, north, up).</summary>
    private static (Vector3 Min, Vector3 Max) Placed(PlantInstance instance, int species = Species) {
        var (min, max) = PlantModels.Bounds(PlantModels.Get(PlantKind.Tree, species, 0));
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        for (int c = 0; c < 8; ++c) {
            var p = PlantContent.Place(new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z), instance);
            lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
        }
        return (lo, hi);
    }

    private static int Side => PlantLighting.GridSide;
    /// <summary>Byte <paramref name="channel"/> of cell (x, y, z) of a grid: glTF axes, x east, y up, z south (for an unturned tree).</summary>
    private static byte Cell(byte[] grid, int x, int y, int z, int channel) => grid[4 * ((z * Side + y) * Side + x) + channel];
    private static IEnumerable<(int X, int Y, int Z)> Cells() {
        for (int z = 0; z < Side; ++z) for (int y = 0; y < Side; ++y) for (int x = 0; x < Side; ++x) yield return (x, y, z);
    }

    // ---- the trace ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A building east of a tree under a sun 45 degrees up in the east, its top a metre under the crown's and its west face half a metre from it: the
    /// cells low and near it lose the sun, the top layer (whose rays clear the roof) keeps exactly what it had, and no cell gains.
    /// </summary>
    [Test]
    public async Task ABuildingShadesTheCrownCellsBehindItAndNoOthers() {
        var sun = EnvironmentShadowTests.SunAt(45, 0);
        var open = await BakeAsync([Tree(100, 128)], sun);
        var tree = OnlyTree(open);
        var (lo, hi) = Placed(tree);
        float height = hi.Z - Ground - 1;
        var building = ProjectorShadowRenderTests.Block(hi.X + 1.5f, 128, Ground + height / 2, new Vector3(2, 40, height));
        var shaded = await BakeAsync([Tree(100, 128), building], sun);
        byte[] before = tree.Light, after = OnlyTree(shaded).Light;
        Assert.That(before, Has.Length.EqualTo(PlantLighting.GridBytes));
        double lowBefore = 0, lowAfter = 0;
        foreach (var (x, y, z) in Cells()) {
            Assert.That(Cell(after, x, y, z, 3), Is.LessThanOrEqualTo(Cell(before, x, y, z, 3)), $"cell {x},{y},{z} gains sun");
            if (y == Side - 1) Assert.That(Cell(after, x, y, z, 3), Is.EqualTo(Cell(before, x, y, z, 3)), $"top cell {x},{y},{z}");
            else { lowBefore += Cell(before, x, y, z, 3) / 255.0; lowAfter += Cell(after, x, y, z, 3) / 255.0; }
        }
        int lower = (Side - 1) * Side * Side;
        for (int y = Side - 1; y >= 0; --y)
            TestContext.Out.WriteLine($"layer {y}, west to east, open > behind the building: " + string.Join(" ", Enumerable.Range(0, Side).Select(x =>
                $"{Enumerable.Range(0, Side).Average(z => Cell(before, x, y, z, 3)) / 255:F2}>{Enumerable.Range(0, Side).Average(z => Cell(after, x, y, z, 3)) / 255:F2}")));
        TestContext.Out.WriteLine($"tree box {lo} to {hi}; lower layers' mean visibility {lowBefore / lower:F2} in the open, {lowAfter / lower:F2} behind the building");
        Assert.That(lowAfter / lower, Is.LessThan(lowBefore / lower - 0.1), "the building shades the lower crown");
        // The two lowest layers' east column (nearest the building) is mostly in its shadow.
        double east = Enumerable.Range(0, 2).Sum(y => Enumerable.Range(0, Side).Sum(z => Cell(after, Side - 1, y, z, 3) / 255.0)) / (2 * Side);
        Assert.That(east, Is.LessThan(0.2), "the low east cells");
    }

    /// <summary>The tree's own crown shades its far side: with no other caster, cells on the side away from the sun see less of it.</summary>
    [Test]
    public async Task TheCrownShadesItsOwnFarSide() {
        var content = await BakeAsync([Tree(100, 128)], EnvironmentShadowTests.SunAt(30, 0));
        var grid = OnlyTree(content).Light;
        double east = 0, west = 0;
        for (int y = 1; y < Side - 1; ++y) for (int z = 0; z < Side; ++z) { east += Cell(grid, Side - 1, y, z, 3); west += Cell(grid, 0, y, z, 3); }
        TestContext.Out.WriteLine($"mid-crown visibility east {east / 8 / 255:F2}, west {west / 8 / 255:F2}");
        Assert.That(west, Is.LessThan(east));
    }

    /// <summary>
    /// At night a warm lamp west of the crown lights its west cells more than its east ones, warm (red over blue); a blue projector over the crown
    /// lights its top, and a roof between them takes its light from the cells under the roof.
    /// </summary>
    [Test]
    public async Task ALampAndAProjectorLightTheCellsNearThemAndARoofShadowsTheProjector() {
        var night = TestFrames.Moonlit(0.5);
        var dark = await BakeAsync([Tree(100, 128)], night);
        var tree = OnlyTree(dark);
        var (lo, hi) = Placed(tree);
        float mid = (lo.Z + hi.Z) / 2;
        Assert.That(tree.Light.Where((_, i) => i % 4 != 3), Is.All.EqualTo(0), "no local light without lights");

        var lamp = new PrimLight(Guid.NewGuid(), new Vector3(lo.X - 2, 128, mid), default, null, ExtraParamsLightTests.LightBlob(255, 170, 80, 255, 10, 0, 0.5f));
        var lit = OnlyTree(await BakeAsync([Tree(100, 128)], night, [lamp])).Light;
        double westR = 0, eastR = 0, westB = 0;
        for (int y = 0; y < Side; ++y) for (int z = 0; z < Side; ++z) { westR += Cell(lit, 0, y, z, 0); eastR += Cell(lit, Side - 1, y, z, 0); westB += Cell(lit, 0, y, z, 2); }
        TestContext.Out.WriteLine($"lamp: west red {westR / 16:F0}, east red {eastR / 16:F0}, west blue {westB / 16:F0}");
        Assert.That(westR, Is.GreaterThan(eastR * 1.2), "the lamp's side is lit more");
        Assert.That(westR, Is.GreaterThan(westB * 1.2), "warm");
        // Visibility is the moon's alone: a lamp does not change it.
        foreach (var (x, y, z) in Cells()) Assert.That(Cell(lit, x, y, z, 3), Is.EqualTo(Cell(tree.Light, x, y, z, 3)));

        float above = hi.Z + 6;
        var projector = new PrimLight(Guid.NewGuid(), new Vector3(100, 128, above), default, null,
            ExtraParamsLightImageTests.ProjectorBlob(Guid.Parse("00000000-0000-4000-8000-00000000beef"), 1.5f, 100, 0, 60, 120, 255, radius: 30),
            Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.1f));
        var under = OnlyTree(await BakeAsync([Tree(100, 128)], night, [projector])).Light;
        // A roof 2 m over the crown covering its east half.
        var roof = ProjectorShadowRenderTests.Block(hi.X + 1, 128, hi.Z + 2, new Vector3((hi.X - 100) * 2 + 2, 40, 0.3f));
        var roofed = OnlyTree(await BakeAsync([Tree(100, 128), roof], night, [projector])).Light;
        double topEast = 0, topWest = 0, roofEast = 0, roofWest = 0;
        for (int z = 0; z < Side; ++z) {
            topEast += Cell(under, Side - 1, Side - 1, z, 2); topWest += Cell(under, 0, Side - 1, z, 2);
            roofEast += Cell(roofed, Side - 1, Side - 1, z, 2); roofWest += Cell(roofed, 0, Side - 1, z, 2);
        }
        TestContext.Out.WriteLine($"projector blue at the crown's top: east {topEast / 4:F0} west {topWest / 4:F0}; under the roof east {roofEast / 4:F0} west {roofWest / 4:F0}");
        Assert.That(topEast, Is.GreaterThan(0));
        Assert.That(topWest, Is.GreaterThan(0));
        Assert.That(Cell(under, 0, Side - 1, 0, 2), Is.GreaterThan(Cell(under, 0, Side - 1, 0, 0)), "the projector's light is blue");
        Assert.That(roofEast, Is.LessThan(topEast / 4), "the roof shadows the projector's light on the east half");
        Assert.That(roofWest, Is.GreaterThan(topWest / 2), "the west half stays lit");
    }

    // ---- yaw invariance ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The grid is in the model's own frame: a tree turned by an angle under a sun turned by the same angle has the same grid (the vertex light is
    /// yaw-averaged; the trace turns with the plant), to within a ray of the eight at a few cells where float rounding moves a ray past a leaf's edge.
    /// </summary>
    [Test]
    public async Task ATurnedTreeUnderATurnedSunHasTheSameGrid() {
        var straight = OnlyTree(await BakeAsync([Tree(100, 128)], EnvironmentShadowTests.SunAt(40, 20))).Light;
        var turned = OnlyTree(await BakeAsync([Tree(100, 128, yawDegrees: 70)], EnvironmentShadowTests.SunAt(40, 90))).Light;
        int differing = 0, worst = 0;
        for (int i = 0; i < straight.Length; ++i) {
            int d = Math.Abs(straight[i] - turned[i]);
            if (d > 0) ++differing;
            worst = Math.Max(worst, d);
        }
        TestContext.Out.WriteLine($"{differing} of {straight.Length} bytes differ, by at most {worst}");
        Assert.That(worst, Is.LessThanOrEqualTo(32), "at most one ray of eight");
        Assert.That(differing, Is.LessThanOrEqualTo(straight.Length / 16));
        Assert.That(straight.Where((_, i) => i % 4 == 3).Distinct().Count(), Is.GreaterThan(1), "the crown shades itself: the grid is not uniform");
    }

    // ---- packing and parents -----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The glb holds the trees' grids in one 3D texture, each at its slot, the slot as each tree's <c>_LIGHTGRID</c>; the blades' samples as
    /// <c>_LIGHT</c>; the sky-only light as each mesh's <c>_AMBIENT</c>; it reads back as written, and a parent keeps its trees' grids.
    /// </summary>
    [Test]
    public async Task TheGridsPackIntoOneTextureReadBackAndRideIntoTheParents() {
        var textures = PlantFixtures.Textures.For(Species, 7, 13);
        textures.AddGrass(0);
        var prims = new List<Prim> { Tree(60, 60), Tree(90, 60, 30, 7), Tree(120, 60, 60, 13), Tree(150, 60, 90, 7), Tree(180, 60, 120) };
        prims.Add(PlantInstanceTests.Own(PlantFixtures.Grass(60, 120, Ground, 0)));
        var content = await BakeAsync(prims, EnvironmentShadowTests.SunAt(45, 0), textures: textures);
        var trees = content.Groups.Where(g => g.Kind == PlantKind.Tree).SelectMany(g => g.Instances).ToList();
        var blades = content.Groups.Where(g => g.Kind == PlantKind.Grass).SelectMany(g => g.Instances).ToList();
        Assert.That(trees, Has.Count.EqualTo(5));
        Assert.That(blades, Is.Not.Empty);
        Assert.That(trees.All(t => t.Light?.Length == PlantLighting.GridBytes) && blades.All(b => b.Light?.Length == 4));

        byte[] glb = content.Write();
        Assert.That(PlantContent.Read(glb).Groups.SelectMany(g => g.Instances).Select(i => Convert.ToHexString(i.Light)),
            Is.EqualTo(content.Groups.SelectMany(g => g.Instances).Select(i => Convert.ToHexString(i.Light))), "the light reads back as written");
        var (root, bin, document) = Glb.Chunks(glb);
        using (document) {
            Assert.That(root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()), Does.Contain(PlantContent.LightExtension));
            Assert.That(root.GetProperty("extensionsRequired").EnumerateArray().Select(e => e.GetString()), Does.Not.Contain(PlantContent.LightExtension));
            var light = root.GetProperty("extensions").GetProperty(PlantContent.LightExtension);
            var grid = light.GetProperty("grid");
            int columns = grid.GetProperty("columns").GetInt32(), rows = grid.GetProperty("rows").GetInt32();
            Assert.That((columns, rows, grid.GetProperty("count").GetInt32(), grid.GetProperty("side").GetInt32()), Is.EqualTo((3, 2, 5, Side)));
            var view = root.GetProperty("bufferViews")[grid.GetProperty("bufferView").GetInt32()];
            int offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0, width = columns * Side, height = rows * Side;
            Assert.That(view.GetProperty("byteLength").GetInt32(), Is.EqualTo(width * height * Side * 4));
            var accessors = root.GetProperty("accessors");
            int slot = 0;
            foreach (var node in root.GetProperty("nodes").EnumerateArray()) {
                var attributes = node.GetProperty("extensions").GetProperty("EXT_mesh_gpu_instancing").GetProperty("attributes");
                bool isTree = node.GetProperty("extras").GetProperty("anaximander").GetProperty("plant").GetProperty("kind").GetString() == "tree";
                Assert.That(attributes.TryGetProperty(isTree ? "_LIGHTGRID" : "_LIGHT", out var accessor), Is.True);
                Assert.That(node.GetProperty("extensions").GetProperty(PlantContent.LightExtension).GetProperty("mode").GetString(), Is.EqualTo(isTree ? "grid" : "instance"));
                var mesh = root.GetProperty("meshes")[node.GetProperty("mesh").GetInt32()];
                foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
                    Assert.That(primitive.GetProperty("attributes").TryGetProperty("_AMBIENT", out _), Is.True);
                if (!isTree) continue;
                var a = accessors[accessor.GetInt32()];
                var av = root.GetProperty("bufferViews")[a.GetProperty("bufferView").GetInt32()];
                int at = av.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
                for (int i = 0; i < a.GetProperty("count").GetInt32(); ++i, ++slot) {
                    Assert.That(BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(at + 4 * i)), Is.EqualTo(slot));
                    byte[] own = trees[slot].Light;
                    int x0 = slot % columns * Side, y0 = slot / columns * Side;
                    foreach (var (x, y, z) in Cells())
                        for (int c = 0; c < 4; ++c)
                            Assert.That(bin[offset + 4 * ((z * height + y0 + y) * width + x0 + x) + c], Is.EqualTo(Cell(own, x, y, z, c)), $"slot {slot} cell {x},{y},{z}");
                }
            }
            Assert.That(slot, Is.EqualTo(5));
        }

        var parent = PlantContent.Compose([(PlantContent.Read(glb), 0, 0)], 2);
        Assert.That(parent, Is.Not.Null);
        var kept = parent.Groups.SelectMany(g => g.Instances).ToList();
        Assert.That(kept, Has.Count.EqualTo(5), "the trees (the blades are too small for a parent)");
        Assert.That(kept.Select(k => Convert.ToHexString(k.Light)), Is.EquivalentTo(trees.Select(t => Convert.ToHexString(t.Light))));
        var parentGlb = parent.Write();
        Assert.That(PlantContent.Read(parentGlb).Groups.SelectMany(g => g.Instances).All(i => i.Light?.Length == PlantLighting.GridBytes));
        TestContext.Out.WriteLine($"content {glb.Length} bytes for 5 trees and {blades.Count} blades; parent {parentGlb.Length} bytes");
    }

    /// <summary>An unlit bake (no environment) carries no light: no extension, no light attributes, as ADR 0080 wrote it.</summary>
    [Test]
    public async Task AnUnlitContentCarriesNoLight() {
        await using var cache = new TextureCache(PlantFixtures.Textures.For(Species).Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, Flat, [Tree(100, 128)], null, 256, CancellationToken.None);
        PlantLighting.Bake(plants, null, new ShadowTracer(null, (_, _) => Ground, 0.25), null, SceneLights.None, true, true, CancellationToken.None);
        var glb = plants.Content.Write();
        var (root, _, document) = Glb.Chunks(glb);
        using (document) {
            Assert.That(root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()), Does.Not.Contain(PlantContent.LightExtension));
            Assert.That(root.TryGetProperty("extensions", out _), Is.False);
        }
        Assert.That(PlantContent.Read(glb).Groups.SelectMany(g => g.Instances).All(i => i.Light == null));
    }

    // ---- plants as casters on the structures ------------------------------------------------------------------------------------------

    /// <summary>
    /// A structure texel whose ray to the sun passes through a crown is shaded by it (through the leaves' masks): some texels behind the crown go
    /// darker, none goes lighter, and texels away from it are unchanged.
    /// </summary>
    [Test]
    public async Task ACrownShadesTheStructureTexelsBehindIt() {
        await using var cache = new TextureCache(PlantFixtures.Textures.For(Species).Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(45, 0));
        var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, Flat, [Tree(100, 128)], field, 256, CancellationToken.None);
        var occluder = new PlantOccluder(plants.Casters, CancellationToken.None);
        var (lo, hi) = Placed(plants.Content.Groups[0].Instances[0]);
        var tracer = new ShadowTracer(null, (_, _) => Ground, 0.25);
        var lighting = new StructureLighting(field, SceneLights.None);
        TexelShade bare = lighting.Bind(tracer), shaded = lighting.Bind(tracer, occluder);
        var up = new Vec3(0, 0, 1);
        const int grey = 0xB0B0B0;
        int darker = 0;
        // Texels facing up just over the ground at the crown's west edge: their rays to the sun (45 degrees up in the east) pass through the crown.
        double centreZ = (lo.Z + hi.Z) / 2;
        int count = 0;
        for (double dy = -2; dy <= 2; dy += 0.25)
            for (double dx = -1; dx <= 2; dx += 0.25, ++count) {
                var p = new Vec3(lo.X + dx, 128 + dy, Ground + 0.2);
                int a = bare(grey, false, p, up), b = shaded(grey, false, p, up);
                Assert.That(b & 0xFF, Is.LessThanOrEqualTo(a & 0xFF), $"{p}");
                if (b != a) ++darker;
            }
        TestContext.Out.WriteLine($"{darker} of {count} texels behind the crown are shaded by it");
        Assert.That(darker, Is.GreaterThan(count / 10));
        foreach (var far in new[] { new Vec3(30, 30, 31), new Vec3(200, 200, 31), new Vec3(100, 128 + 40, centreZ) })
            Assert.That(shaded(grey, false, far, up), Is.EqualTo(bare(grey, false, far, up)), $"{far}");
    }

    // ---- the grid's size ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The measurement of the grid's side (run by hand): grids of 2, 4 and 8 samples a side, read trilinearly as the page reads them, against
    /// a 16-sample grid of the same trees, over a lab grove of 24 trees under a low sun with a lamp among them.
    /// </summary>
    [Test, Explicit("measurement")]
    public async Task MeasureTheGridSide() {
        var random = new Random(80);
        var prims = new List<Prim>();
        int[] species = [2, 7, 13];
        for (int i = 0; i < 24; ++i) {
            float x = 24 + (float)random.NextDouble() * 48, y = 72 + (float)random.NextDouble() * 112, size = 6 + (float)random.NextDouble() * 4;
            prims.Add(PlantInstanceTests.Own(PlantFixtures.Tree(x, y, Ground, species[i % 3], new Vector3(size, size, size * 1.5f),
                Quaternion.CreateFromEulers(0, 0, (float)(random.NextDouble() * 2 * Math.PI)))));
        }
        await using var cache = new TextureCache(PlantFixtures.Textures.For(species).Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(30, 20));
        var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, Flat, prims, field, 256, CancellationToken.None);
        var occluder = new PlantOccluder(plants.Casters, CancellationToken.None);
        var lights = SceneLights.Create([new SceneLight(48, 128, 36, new Vec3(1, 0.7, 0.4), 14, 0.5)]);
        var sampler = new PlantLighting.Sampler(field, new ShadowTracer(null, (_, _) => Ground, 0.25), occluder, lights, true, true);
        byte[][] Grids(int side) => plants.Delivered.Select(d => PlantLighting.Light(sampler, d.Group.Kind, d.Group.Species, d.Group.Look,
            d.Group.Instances[d.Index], d.Frame, side, CancellationToken.None)).ToArray();
        const int reference = 16;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var truth = Grids(reference);
        TestContext.Out.WriteLine($"16^3: {clock.ElapsedMilliseconds} ms for {truth.Length} trees");
        foreach (int side in new[] { 2, 4, 8 }) {
            clock.Restart();
            var grids = Grids(side);
            long ms = clock.ElapsedMilliseconds;
            var visErrors = new List<double>(); var localErrors = new List<double>();
            double localScale = 0;
            for (int t = 0; t < grids.Length; ++t)
                for (int z = 0; z < reference; ++z) for (int y = 0; y < reference; ++y) for (int x = 0; x < reference; ++x) {
                    double Read(int channel) {
                        // The page's read: the reference cell's centre in the coarse grid's texel units, clamped half a texel in, trilinear.
                        double Coord(int i) => Math.Clamp((i + 0.5) / reference * side, 0.5, side - 0.5) - 0.5;
                        double fx = Coord(x), fy = Coord(y), fz = Coord(z);
                        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy), z0 = (int)Math.Floor(fz);
                        double sum = 0;
                        for (int c = 0; c < 8; ++c) {
                            int xi = Math.Min(x0 + (c & 1), side - 1), yi = Math.Min(y0 + ((c >> 1) & 1), side - 1), zi = Math.Min(z0 + ((c >> 2) & 1), side - 1);
                            double w = ((c & 1) == 1 ? fx - x0 : 1 - (fx - x0)) * (((c >> 1) & 1) == 1 ? fy - y0 : 1 - (fy - y0)) * (((c >> 2) & 1) == 1 ? fz - z0 : 1 - (fz - z0));
                            sum += w * grids[t][4 * ((zi * side + yi) * side + xi) + channel] / 255.0;
                        }
                        return sum;
                    }
                    double Truth(int channel) => truth[t][4 * ((z * reference + y) * reference + x) + channel] / 255.0;
                    visErrors.Add(Math.Abs(Read(3) - Truth(3)));
                    double local = PlantLighting.LocalRange * Read(0) * Read(0), localTruth = PlantLighting.LocalRange * Truth(0) * Truth(0);
                    localScale = Math.Max(localScale, localTruth);
                    localErrors.Add(Math.Abs(local - localTruth));
                }
            visErrors.Sort(); localErrors.Sort();
            double P(List<double> e, double q) => e[(int)Math.Min(e.Count - 1, q * e.Count)];
            TestContext.Out.WriteLine($"{side}^3 ({4 * side * side * side} bytes a tree, {ms} ms): visibility error mean {visErrors.Average():F3} p95 {P(visErrors, 0.95):F3}; "
                + $"lamp (red) share error mean {localErrors.Average():F4} p95 {P(localErrors, 0.95):F4} of a largest share {localScale:F3}");
        }
    }

    /// <summary>
    /// A measurement (run by hand): do the grid's samples, at cell centres inside the crown, see less sun than the leaves the page
    /// lights with them? For a lone tree of each fixture species under a sun 30 and 60 degrees up, each opaque leaf point (four per leaf triangle)
    /// is traced toward the sun from the leaf itself (its own leaf skipped by <see cref="PlantLighting.PlantNear"/>) and compared with the grid read
    /// at that point as the page reads it, on the crown's sun side and its far side.
    /// </summary>
    [Test, Explicit("measurement")]
    public async Task MeasureLeafVisibilityAgainstTheGrid() {
        int[] species = [2, 7, 13];
        await using var cache = new TextureCache(PlantFixtures.Textures.For(species).Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        foreach (double elevation in new[] { 30.0, 60.0 })
            foreach (int s in species) {
                var prims = new List<Prim> { PlantInstanceTests.Own(PlantFixtures.Tree(100, 128, Ground, s, new Vector3(8, 8, 12), Quaternion.Identity)) };
                var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(elevation, 0));
                var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, Flat, prims, field, 256, CancellationToken.None);
                var occluder = new PlantOccluder(plants.Casters, CancellationToken.None);
                var tracer = new ShadowTracer(null, (_, _) => Ground, 0.25);
                var sampler = new PlantLighting.Sampler(field, tracer, occluder, SceneLights.None, true, true);
                var (group, index, frame) = plants.Delivered.Single();
                var instance = group.Instances[index];
                var grid = PlantLighting.Light(sampler, group.Kind, group.Species, group.Look, instance, frame, Side, CancellationToken.None);
                var toLight = field.ShadowDirections[field.ShadowGroupOf(0)];
                var model = PlantModels.Get(PlantKind.Tree, group.Species, 0);
                var (min, max) = PlantLighting.GltfBox(PlantKind.Tree, group.Species);
                double sunTruth = 0, sunGrid = 0, farTruth = 0, farGrid = 0;
                int sunCount = 0, farCount = 0;
                for (int i = 0; i < model.Leaves.Length; i += 3)
                    for (int k = 0; k < 4; ++k) {
                        double w0 = k == 0 ? 1 / 3.0 : k == 1 ? 0.6 : 0.2, w1 = k == 0 ? 1 / 3.0 : k == 2 ? 0.6 : 0.2, w2 = 1 - w0 - w1;
                        int a = model.Leaves[i], b = model.Leaves[i + 1], c = model.Leaves[i + 2];
                        double P(int axis) => w0 * model.Positions[3 * a + axis] + w1 * model.Positions[3 * b + axis] + w2 * model.Positions[3 * c + axis];
                        double U(int axis) => w0 * model.Uvs[2 * a + axis] + w1 * model.Uvs[2 * b + axis] + w2 * model.Uvs[2 * c + axis];
                        if (!group.Look.Opaque(U(0), U(1))) continue;
                        var local = new Vector3((float)P(0), (float)P(1), (float)P(2));
                        var placed = PlantContent.Place(local, instance);
                        var at = new Vec3(placed.X, placed.Y, placed.Z);
                        double truth = tracer.SunBlocked(at, toLight) || occluder.SunBlocks(at, toLight, PlantLighting.PlantNear) ? 0 : 1;
                        double read = GridRead(grid, [local.X, local.Z, -local.Y], min, max);
                        if ((placed.X - 100) * toLight.X + (placed.Y - 128) * toLight.Y > 0) { sunTruth += truth; sunGrid += read; ++sunCount; }
                        else { farTruth += truth; farGrid += read; ++farCount; }
                    }
                TestContext.Out.WriteLine($"sun {elevation} species {s}: sun side leaves see {sunTruth / sunCount:F2}, the grid gives them {sunGrid / sunCount:F2} ({sunCount}); "
                    + $"far side {farTruth / farCount:F2} against {farGrid / farCount:F2} ({farCount}); grid mean {grid.Where((_, i) => i % 4 == 3).Average(v => v / 255.0):F2}");
            }
    }

    /// <summary>The page's read of a grid's visibility at a model-frame (glTF) point: clamped half a cell in, trilinear.</summary>
    private static double GridRead(byte[] grid, float[] local, Vector3 min, Vector3 max) {
        float[] lo = [min.X, min.Y, min.Z], hi = [max.X, max.Y, max.Z];
        double[] f = new double[3];
        for (int k = 0; k < 3; ++k) f[k] = Math.Clamp((local[k] - lo[k]) / Math.Max(hi[k] - lo[k], 1e-4) * Side, 0.5, Side - 0.5) - 0.5;
        int x0 = (int)Math.Floor(f[0]), y0 = (int)Math.Floor(f[1]), z0 = (int)Math.Floor(f[2]);
        double sum = 0;
        for (int c = 0; c < 8; ++c) {
            int xi = Math.Min(x0 + (c & 1), Side - 1), yi = Math.Min(y0 + ((c >> 1) & 1), Side - 1), zi = Math.Min(z0 + ((c >> 2) & 1), Side - 1);
            double w = ((c & 1) == 1 ? f[0] - x0 : 1 - (f[0] - x0)) * (((c >> 1) & 1) == 1 ? f[1] - y0 : 1 - (f[1] - y0)) * (((c >> 2) & 1) == 1 ? f[2] - z0 : 1 - (f[2] - z0));
            sum += w * Cell(grid, xi, yi, zi, 3) / 255.0;
        }
        return sum;
    }
}
