using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
using SkiaSharp;
using UnitTests.Rendering;

namespace UnitTests.Plants;

/// <summary>
/// The 3D side of Linden plants as instanced species models (ADR 0080): the species models and their cheaper level, the glTF instancing, the
/// yaw-invariant lighting, the ground shadow in the drape, the parents' bound, the index's plant contents and their reuse.
/// </summary>
[TestFixture, Category("Rendering")]
public class PlantInstanceBakeTests {
    private static readonly Terrain GroveTerrain = Fixtures.Terrain((x, y) => 30 + 0.01 * x, water: 0);

    private static async Task<RegionPlants> BuildAsync(IReadOnlyList<Prim> prims, EnvironmentField field, PlantFixtures.Textures textures = null) {
        textures ??= PlantInstanceTests.GroveTextures();
        await using var cache = new TextureCache(textures.Read);
        var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
        return await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, GroveTerrain, prims, field, 256, CancellationToken.None);
    }

    // ---- the species models ------------------------------------------------------------------------------------------------------------

    [Test]
    public void EverySpeciesHasAModelAndACheaperOne() {
        foreach (var species in LindenPlantTable.Trees) {
            var near = PlantModels.Get(PlantKind.Tree, species.Species, 0);
            var far = PlantModels.Get(PlantKind.Tree, species.Species, 1);
            Assert.That(near.Leaves, Is.Not.Empty, $"tree {species.Species} has leaves");
            Assert.That(far.Leaves.Length, Is.EqualTo(near.Leaves.Length), $"tree {species.Species}'s distant model keeps its leaves");
            // A species without bark (a leaf-only plant) is crossed quads already: its distant model is the same.
            if (near.Bark.Length > 0) Assert.That(far.TriangleCount, Is.LessThan(near.TriangleCount), $"tree {species.Species}'s distant model is cheaper");
            else Assert.That(far.TriangleCount, Is.EqualTo(near.TriangleCount));
        }
        foreach (var species in LindenPlantTable.Grasses) {
            var blade = PlantModels.Get(PlantKind.Grass, species.Species, 0);
            Assert.That(blade.TriangleCount, Is.EqualTo(2), "a blade is one quad");
            Assert.That(PlantModels.Get(PlantKind.Grass, species.Species, 1).TriangleCount, Is.LessThanOrEqualTo(2));
        }
    }

    // ---- the plant set is 2D's --------------------------------------------------------------------------------------------------------

    [Test]
    public async Task TheGrovesInstancesAreTheTreesTheTwoDimensionalTileDraws() {
        var grove = PlantInstanceTests.Grove();
        var textures = PlantInstanceTests.GroveTextures();
        var used = new OBBRenderer[1];
        using (await PlantFixtures.RenderAsync(textures, GroveTerrain, grove, 256, EnvironmentFrame.Default, used)) { }
        var plants = await BuildAsync(grove, EnvironmentField.Uniform(EnvironmentFrame.Default), textures);
        int trees = plants.Content.Groups.Where(g => g.Kind == PlantKind.Tree).Sum(g => g.Instances.Count);
        int blades = plants.Content.Groups.Where(g => g.Kind == PlantKind.Grass).Sum(g => g.Instances.Count);
        int drawnTrees = used[0].LastPlants.Drawn - used[0].LastPlants.GrassDrawn;
        TestContext.Out.WriteLine($"2D drew {drawnTrees} trees and {used[0].LastPlants.GrassDrawn} grass patches; 3D has {trees} trees, {blades} blades in "
            + $"{plants.Content.Groups.Count} groups");
        Assert.That(trees, Is.EqualTo(drawnTrees));
        Assert.That(plants.Stats.Drawn, Is.EqualTo(used[0].LastPlants.Drawn));
        Assert.That(plants.Stats.GrassDrawn, Is.EqualTo(used[0].LastPlants.GrassDrawn));
        Assert.That(blades, Is.GreaterThan(used[0].LastPlants.GrassDrawn));
        Assert.That(plants.Casters.Count, Is.EqualTo(trees + blades), "every kept plant casts");
    }

    [Test]
    public async Task ANeighboursTreeIsCastButNotDelivered() {
        var neighbour = Guid.Parse("0e9f2a63-7d1b-4c58-9b44-5a3e2d1c0f7b");
        var prims = new List<Prim> {
            PlantInstanceTests.Own(PlantFixtures.Tree(250, 128, 30, 3, new Vector3(6, 6, 9))),
            PlantInstanceTests.Own(PlantFixtures.Tree(257, 128, 30, 3, new Vector3(20, 20, 30)), neighbour),
        };
        // The neighbour's row comes as the region's query gives it: offset into the region's frame.
        var plants = await BuildAsync(prims, null);
        Assert.That(plants.Content.InstanceCount, Is.EqualTo(1));
        Assert.That(plants.Casters.Count, Is.EqualTo(2));
    }

    // ---- glTF instancing ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The plant content's instances, applied as glTF says (each node's TRS from <c>EXT_mesh_gpu_instancing</c> applied to its mesh, all in y up),
    /// put every model vertex where <see cref="PlantContent.Place"/> puts it in the grid frame: the axis turn of positions, rotations and scales agrees.
    /// </summary>
    [Test]
    public async Task InstancesPlacedAsGltfSaysMatchTheGridFrame() {
        var plants = await BuildAsync(PlantInstanceTests.Grove(), EnvironmentField.Uniform(EnvironmentFrame.Default));
        byte[] glb = plants.Content.Write();
        var (root, bin, document) = Glb.Chunks(glb);
        using var owned = document;
        Assert.That(root.GetProperty("extensionsRequired").EnumerateArray().Select(e => e.GetString()), Does.Contain("EXT_mesh_gpu_instancing"));
        var accessors = root.GetProperty("accessors");
        var views = root.GetProperty("bufferViews");
        float[] Floats(int index) {
            var a = accessors[index];
            int size = a.GetProperty("type").GetString() switch { "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, _ => 1 };
            var view = views[a.GetProperty("bufferView").GetInt32()];
            int offset = (view.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0) + (a.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0);
            var values = new float[a.GetProperty("count").GetInt32() * size];
            for (int i = 0; i < values.Length; ++i) values[i] = BinaryPrimitives.ReadSingleLittleEndian(bin.AsSpan(offset + 4 * i));
            return values;
        }
        int nodes = 0;
        foreach (var node in root.GetProperty("nodes").EnumerateArray()) {
            var plant = node.GetProperty("extras").GetProperty("anaximander").GetProperty("plant");
            var kind = plant.GetProperty("kind").GetString() == "tree" ? PlantKind.Tree : PlantKind.Grass;
            int species = plant.GetProperty("species").GetInt32();
            var group = plants.Content.Groups[nodes++];
            Assert.That((group.Kind, group.Species), Is.EqualTo((kind, species)), "one node per group, in order");
            var attributes = node.GetProperty("extensions").GetProperty("EXT_mesh_gpu_instancing").GetProperty("attributes");
            float[] t = Floats(attributes.GetProperty("TRANSLATION").GetInt32()), r = Floats(attributes.GetProperty("ROTATION").GetInt32()),
                s = Floats(attributes.GetProperty("SCALE").GetInt32());
            Assert.That(t.Length / 3, Is.EqualTo(group.Instances.Count));
            var primitive = root.GetProperty("meshes")[node.GetProperty("mesh").GetInt32()].GetProperty("primitives")[0];
            float[] positions = Floats(primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32());
            var model = PlantModels.Get(kind, species, 0);
            Assert.That(positions.Length, Is.EqualTo(model.Positions.Length));
            foreach (int i in new[] { 0, group.Instances.Count - 1 }) {
                var q = new System.Numerics.Quaternion(r[4 * i], r[4 * i + 1], r[4 * i + 2], r[4 * i + 3]);
                for (int v = 0; v < model.VertexCount; v += Math.Max(1, model.VertexCount / 17)) {
                    var p = new System.Numerics.Vector3(positions[3 * v] * s[3 * i], positions[3 * v + 1] * s[3 * i + 1], positions[3 * v + 2] * s[3 * i + 2]);
                    var y = System.Numerics.Vector3.Transform(p, q) + new System.Numerics.Vector3(t[3 * i], t[3 * i + 1], t[3 * i + 2]);
                    var expected = PlantContent.Place(new Vector3(model.Positions[3 * v], model.Positions[3 * v + 1], model.Positions[3 * v + 2]), group.Instances[i]);
                    Assert.That(y.X, Is.EqualTo(expected.X).Within(1e-3), "east");
                    Assert.That(-y.Z, Is.EqualTo(expected.Y).Within(1e-3), "north");
                    Assert.That(y.Y, Is.EqualTo(expected.Z).Within(1e-3), "up");
                }
            }
        }
        Assert.That(nodes, Is.EqualTo(plants.Content.Groups.Count));
        // Read back, the content is the same (to the float: its rotations are normalised as they are written).
        var read = PlantContent.Read(glb);
        Assert.That(read.Groups.Select(g => (g.Kind, g.Species, g.Instances.Count)), Is.EqualTo(plants.Content.Groups.Select(g => (g.Kind, g.Species, g.Instances.Count))));
        for (int g = 0; g < read.Groups.Count; ++g)
            for (int i = 0; i < read.Groups[g].Instances.Count; ++i) {
                PlantInstance a = read.Groups[g].Instances[i], b = plants.Content.Groups[g].Instances[i];
                Assert.That((a.Translation - b.Translation).Length(), Is.LessThan(1e-4));
                Assert.That((a.Scale - b.Scale).Length(), Is.LessThan(1e-4));
                Assert.That(Math.Abs(Quaternion.Dot(a.Rotation, Quaternion.Normalize(b.Rotation))), Is.GreaterThan(1 - 1e-5));
            }
    }

    // ---- lighting ----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The plants are lit by the region's frame, yaw-averaged (ADR 0057): the sun's azimuth changes nothing (the frame is turned to put the sun in
    /// the east first, as the grade averages 32 headings), its elevation does.
    /// </summary>
    [Test]
    public async Task ThePlantsLightIsYawInvariant() {
        var grove = PlantInstanceTests.Grove().Take(40).ToList();
        var east = (await BuildAsync(grove, EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(40, 0)))).Content;
        var south = (await BuildAsync(grove, EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(40, 130)))).Content;
        var low = (await BuildAsync(grove, EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(8, 0)))).Content;
        int Largest(PlantContent a, PlantContent b) {
            Assert.That(a.Groups.Count, Is.EqualTo(b.Groups.Count));
            int largest = 0;
            for (int g = 0; g < a.Groups.Count; ++g) {
                PlantLook x = a.Groups[g].Look, y = b.Groups[g].Look;
                for (int i = 0; i < x.Ratios.Length; ++i) largest = Math.Max(largest, Math.Abs(x.Ratios[i] - y.Ratios[i]));
                using var p = SKBitmap.Decode(x.Png);
                using var q = SKBitmap.Decode(y.Png);
                for (int v = 0; v < p.Height; ++v)
                    for (int u = 0; u < p.Width; ++u) {
                        SKColor c = p.GetPixel(u, v), d = q.GetPixel(u, v);
                        largest = Math.Max(largest, Math.Max(Math.Abs(c.Red - d.Red), Math.Max(Math.Abs(c.Green - d.Green), Math.Abs(c.Blue - d.Blue))));
                    }
            }
            return largest;
        }
        Assert.That(Largest(east, south), Is.Zero, "yaw-invariant");
        Assert.That(Largest(east, low), Is.GreaterThan(5), "lit by the sun's height");
    }

    // ---- parents -----------------------------------------------------------------------------------------------------------------------

    [Test]
    public void AParentKeepsTheTallestPlantsItsErrorShowsUpToItsBound() {
        var look = new PlantLook([0], null, 1, 1, [true]);
        var child = new PlantContent { Lod = 0 };
        var trees = child.GroupFor(PlantKind.Tree, 3, look);
        var grass = child.GroupFor(PlantKind.Grass, 1, look);
        double unit = PlantContent.SizeOf(PlantKind.Tree, 3, new PlantInstance(default, Quaternion.Identity, Vector3.One));
        for (int i = 0; i < 5000; ++i) {
            float height = 1.5f + i % 20; // 1.5 to 20.5 m
            float scale = (float)(height / unit);
            trees.Instances.Add(new PlantInstance(new Vector3(i % 256, i / 256, 30), Quaternion.Identity, new Vector3(scale, scale, scale)));
        }
        for (int i = 0; i < 100; ++i) grass.Instances.Add(new PlantInstance(new Vector3(i, 5, 30), Quaternion.Identity, new Vector3(0.3f, 1, 1.5f)));
        var zoom2 = PlantContent.Compose([(child, 0, 0)], 2);
        Assert.That(zoom2.Lod, Is.EqualTo(1));
        Assert.That(zoom2.InstanceCount, Is.EqualTo(PlantContent.MaxParentInstances), "bounded");
        Assert.That(zoom2.Groups.Any(g => g.Kind == PlantKind.Grass), Is.False, "grass is too small for any parent");
        double shortest = zoom2.Groups.SelectMany(g => g.Instances).Min(i => PlantContent.SizeOf(PlantKind.Tree, 3, i));
        Assert.That(shortest, Is.GreaterThanOrEqualTo(PlantContent.MinimumSize(2)));
        // 4,250 trees reach 4 m; the bound keeps the tallest: every tree from 5.5 m (4,000) and 96 of the 4.5 m ones.
        Assert.That(zoom2.Groups.SelectMany(g => g.Instances).Count(i => PlantContent.SizeOf(PlantKind.Tree, 3, i) > 5), Is.EqualTo(4000));
        Assert.That(shortest, Is.EqualTo(4.5).Within(1e-3));
        var zoom4 = PlantContent.Compose([(child, 256, 512)], 4);
        Assert.That(zoom4.InstanceCount, Is.EqualTo(5000 / 20 * 5), "zoom 4 keeps 16 m and taller");
        Assert.That(zoom4.Groups[0].Instances[0].Translation.X, Is.GreaterThanOrEqualTo(256), "placed in the parent's frame");
        Assert.That(PlantContent.Compose([(child, 0, 0)], 8), Is.Null, "nothing is tall enough for a far parent");
    }

    // ---- the production bake ----------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The grove's production bake: a plant content of its own beside the terrain (no structures here), the drape darker under the trees, the
    /// parent with the cheaper models; reused as a whole when nothing changed, and baked again when a tree moves. Prints the sizes for the bytes
    /// estimate.
    /// </summary>
    [Test]
    public async Task TheGrovesBakePublishesItsPlantsAndShadowsAndIsReused() {
        var grove = PlantInstanceTests.Grove();
        var textures = PlantInstanceTests.GroveTextures();
        var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(45, 0));
        var folder = Directory.CreateTempSubdirectory("anax-plants-");
        var processed = Directory.CreateTempSubdirectory("anax-plants-processed-");
        try {
            using var store = ProcessedRegionStore.TryOpen(processed.FullName, _ => { });
            await using var cache = new TextureCache(textures.Read);
            var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
            const int drapeSize = 256;
            var baker = new RegionStructureBaker(renderer, store, TimeSpan.FromMinutes(5), drapeSize: drapeSize);
            var output = new RegionTilesetOutput(folder.FullName, 2, drapeSize) { LookSalt = LookSalt.FromConfiguration("seed plants", "rdb plants") };
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var bake = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 0, 0, GroveTerrain, grove, StructureBake.AllNeighbours, new Vector2(0, 0), field, [],
                output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None, publishedPlants: output.IsPublishedPlants);
            long bakeMs = clock.ElapsedMilliseconds;
            Assert.That(bake.Structure.Mesh, Is.Null, "the trees are not structures");
            Assert.That(bake.Structure.Plants, Is.Not.Null);
            var content = PlantContent.Read(bake.Structure.Plants);
            Assert.That(content.InstanceCount, Is.GreaterThan(150));

            // The drape: darker under the grove than without its shadows, the same far from it.
            SKColor At(DirectBitmap drape, double x, double y) => drape.Bitmap.GetPixel((int)Math.Round(x * (drapeSize - 1) / 255), drapeSize - 1 - (int)Math.Round(y * (drapeSize - 1) / 255));
            using (var plain = new DirectBitmap(drapeSize, drapeSize)) {
                await renderer.RenderDrapeAsync(GroveTerrain, new Vector2(0, 0), plain, CancellationToken.None, field, []);
                double Mean(DirectBitmap d) {
                    double sum = 0;
                    for (int y = 80; y < 176; y += 2) for (int x = 80; x < 176; x += 2) sum += At(d, x, y).Red + At(d, x, y).Green + At(d, x, y).Blue;
                    return sum / (48 * 48 * 3);
                }
                double shaded = Mean(bake.Drape), open = Mean(plain);
                TestContext.Out.WriteLine($"grove mean {shaded:0.0} vs {open:0.0} unshadowed");
                Assert.That(shaded, Is.LessThan(open - 5), "the grove's shadows are in the drape");
                Assert.That(At(bake.Drape, 20, 20), Is.EqualTo(At(plain, 20, 20)), "the ground away from it is as before");
                byte[] withShadow = RegionTilesetOutput.EncodeDrape(bake.Drape.Bitmap), without = RegionTilesetOutput.EncodeDrape(plain.Bitmap);
                TestContext.Out.WriteLine($"drape at {drapeSize} px: {withShadow.Length} bytes with the shadows, {without.Length} without");
            }
            using (bake.Drape) output.StageRegion(0, 0, bake.Terrain, bake.Drape.Bitmap, bake.Structure, CancellationToken.None, field, bake.Drape.Water);
            output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
            var first = output.Current[new NodeKey(1, 0, 0)];
            Assert.That(first.Plants, Is.Not.Null);
            Assert.That(first.Structure, Is.Null);
            Assert.That(first.MaxUp, Is.GreaterThan(GroveTerrain.TerrainHeightMin + 5), "the trees are in the tile's box");

            // The index: the terrain first, the plants last; read back the same.
            byte[] index = File.ReadAllBytes(Path.Combine(output.Folder, Tileset.IndexName));
            using (var json = JsonDocument.Parse(index)) {
                var leaf = json.RootElement.GetProperty("root").GetProperty("children")[0].GetProperty("children")[0];
                var uris = leaf.GetProperty("contents").EnumerateArray().Select(c => c.GetProperty("uri").GetString()).ToList();
                Assert.That(uris, Is.EqualTo(new[] { first.Name, first.Plants }));
            }
            Assert.That(Tileset.Read(index)[new NodeKey(1, 0, 0)].Plants, Is.EqualTo(first.Plants));

            // The parent: the cheaper models, the plants tall enough for zoom 2.
            var parent = output.Current[new NodeKey(2, 0, 0)];
            Assert.That(parent.Plants, Is.Not.Null);
            var parentPlants = PlantContent.Read(File.ReadAllBytes(Path.Combine(output.Folder, parent.Plants)));
            Assert.That(parentPlants.Lod, Is.EqualTo(1));
            Assert.That(parentPlants.InstanceCount, Is.InRange(1, content.InstanceCount));
            Assert.That(parentPlants.Groups.Any(g => g.Kind == PlantKind.Grass), Is.False);

            long plantBytes = new FileInfo(Path.Combine(output.Folder, first.Plants)).Length;
            long parentBytes = new FileInfo(Path.Combine(output.Folder, parent.Plants)).Length;
            long images = content.Groups.Select(g => g.Look).Distinct().Sum(l => (long)l.Png.Length);
            TestContext.Out.WriteLine($"grove of {grove.Count} plants: {content.InstanceCount} instances in {content.Groups.Count} groups; plant content {plantBytes} bytes "
                + $"({images} in textures, {plantBytes - images} models and instances); parent {parentPlants.InstanceCount} instances, {parentBytes} bytes; bake {bakeMs} ms");
            // The light grids (ADR 0082): one texture of the trees' grids per content.
            var (gltf, _, gltfDocument) = Glb.Chunks(bake.Structure.Plants);
            using (gltfDocument) {
                var grid = gltf.GetProperty("extensions").GetProperty(PlantContent.LightExtension).GetProperty("grid");
                int gridBytes = gltf.GetProperty("bufferViews")[grid.GetProperty("bufferView").GetInt32()].GetProperty("byteLength").GetInt32();
                int trees = content.Groups.Where(g => g.Kind == PlantKind.Tree).Sum(g => g.Instances.Count);
                Assert.That(grid.GetProperty("count").GetInt32(), Is.EqualTo(trees));
                TestContext.Out.WriteLine($"light grids: {trees} trees in a {grid.GetProperty("columns").GetInt32() * PlantLighting.GridSide} x "
                    + $"{grid.GetProperty("rows").GetInt32() * PlantLighting.GridSide} x {PlantLighting.GridSide} texture, {gridBytes} bytes");
            }

            // Reused as a whole: no drape, the same plant content.
            var again = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 0, 0, GroveTerrain, grove, StructureBake.AllNeighbours, new Vector2(0, 0), field, [],
                output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None, publishedPlants: output.IsPublishedPlants);
            Assert.That(again.Drape, Is.Null, "reused");
            Assert.That((again.Structure.ReusedTerrain, again.Structure.ReusedPlants), Is.EqualTo((first.Name, first.Plants)));
            Assert.That(baker.Baked, Is.EqualTo(1));
            output.BeginUpdate();
            output.StageRegion(0, 0, again.Terrain, null, again.Structure, CancellationToken.None, field);
            output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
            Assert.That(output.Current[new NodeKey(1, 0, 0)] with { Aerial = null }, Is.EqualTo(first with { Aerial = null }), "the same contents and heights");

            // Without the plant content published, the region is baked again.
            var unpublished = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 0, 0, GroveTerrain, grove, StructureBake.AllNeighbours, new Vector2(0, 0), field, [],
                output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None);
            using (unpublished.Drape) Assert.That(unpublished.Structure.Reused, Is.False);

            // A tree moved: baked again.
            var moved = grove.ToList();
            moved[0] = PlantInstanceTests.Own(PlantFixtures.Tree(moved[0].GroupPosition.Value.X + 1, moved[0].GroupPosition.Value.Y, 30, 0, moved[0].Scale, moved[0].Rotation));
            var changed = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 0, 0, GroveTerrain, moved, StructureBake.AllNeighbours, new Vector2(0, 0), field, [],
                output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None, publishedPlants: output.IsPublishedPlants);
            using (changed.Drape) Assert.That(changed.Structure.Reused, Is.False);
        }
        finally { folder.Delete(true); processed.Delete(true); }
    }

    /// <summary>A record of format 5 (ADR 0080) reads back with its plant content; format 4 is what a region without plants still writes.</summary>
    [Test]
    public void TheReuseRecordCarriesThePlantContentOnlyWhenThereIsOne() {
        var processed = Directory.CreateTempSubdirectory("anax-plants-record-");
        try {
            using var store = ProcessedRegionStore.TryOpen(processed.FullName, _ => { });
            var region = PlantInstanceTests.GroveRegion;
            string key = new string('a', 64);
            var plantBounds = new StructureBounds(new Extent(10, 20, 200, 210), 25, 48.5);
            store.CommitStructureRecord(region, key, null, null, CancellationToken.None, "1-0-0-0123456789abcdef.glb", null, 0, "1-0-0-plants-0123456789abcdef.glb", plantBounds);
            var record = store.LoadStructureRecord(region);
            Assert.That((record.Plants, record.PlantsBounds, record.Terrain, record.Name), Is.EqualTo(("1-0-0-plants-0123456789abcdef.glb", plantBounds, "1-0-0-0123456789abcdef.glb", (string)null)));
            string text = File.ReadAllText(Directory.EnumerateFiles(processed.FullName, "*.structure3d", SearchOption.AllDirectories).Single());
            Assert.That(text, Does.StartWith("anaximander-structure3d 5\n"));
            store.CommitStructureRecord(region, key, null, null, CancellationToken.None, "1-0-0-0123456789abcdef.glb");
            Assert.That(store.LoadStructureRecord(region).Plants, Is.Null);
            text = File.ReadAllText(Directory.EnumerateFiles(processed.FullName, "*.structure3d", SearchOption.AllDirectories).Single());
            Assert.That(text, Does.StartWith("anaximander-structure3d 4\n"));
        }
        finally { processed.Delete(true); }
    }

    // ---- the page's fixture ------------------------------------------------------------------------------------------------------------

    private static string TestData(string name) {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("repository root"), "eng", "map-demo", "testdata", name);
    }

    /// <summary>
    /// The browser check's grove (eng/test-demo-browser.mjs, ADR 0080): a production bake of 24 trees of three species on flat ground 30 m up, near the
    /// region's west edge, under a sun 45 degrees up in the east. Its terrain content (the drape with the trees' shadows) and its plant content, and
    /// probes: ground points in a tree's shadow and not under any tree, an open ground point, and each tree's crown top.
    /// </summary>
    private static async Task<(byte[] Terrain, byte[] Plants, byte[] Probes)> BrowserGroveAsync() {
        var random = new Random(80);
        var prims = new List<Prim>();
        int[] species = [2, 7, 13];
        for (int i = 0; i < 24; ++i) {
            float x = 24 + (float)random.NextDouble() * 48, y = 72 + (float)random.NextDouble() * 112, size = 6 + (float)random.NextDouble() * 4;
            prims.Add(PlantInstanceTests.Own(PlantFixtures.Tree(x, y, 30, species[i % 3], new Vector3(size, size, size * 1.5f),
                Quaternion.CreateFromEulers(0, 0, (float)(random.NextDouble() * 2 * Math.PI)))));
        }
        var textures = PlantFixtures.Textures.For(species);
        var terrain = Fixtures.Terrain((_, _) => 30, water: 0);
        var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(45, 0));
        var folder = Directory.CreateTempSubdirectory("anax-plants-fixture-");
        try {
            await using var cache = new TextureCache(textures.Read);
            var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
            const int drapeSize = 256;
            var baker = new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: drapeSize);
            var output = new RegionTilesetOutput(folder.FullName, 1, drapeSize) { LookSalt = LookSalt.FromConfiguration("seed plants", "rdb plants") };
            var bake = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 1001, 1000, terrain, prims, StructureBake.AllNeighbours, new Vector2(1001, 1000), field, [],
                _ => false, _ => false, CancellationToken.None);
            using var plain = new DirectBitmap(drapeSize, drapeSize);
            await renderer.RenderDrapeAsync(terrain, new Vector2(1001, 1000), plain, CancellationToken.None, field, []);
            var content = PlantContent.Read(bake.Structure.Plants);
            // Each tree's footprint from above (its placed model's box) and its crown's top.
            var model = new Dictionary<int, (Vector3 Min, Vector3 Max)>();
            var trees = new List<(float X0, float Y0, float X1, float Y1, Vector3 Top)>();
            foreach (var group in content.Groups) {
                var (min, max) = PlantModels.Bounds(PlantModels.Get(group.Kind, group.Species, 0));
                foreach (var instance in group.Instances) {
                    float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
                    for (int c = 0; c < 8; ++c) {
                        var p = PlantContent.Place(new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z), instance);
                        x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y); x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
                    }
                    var top = PlantContent.Place(new Vector3(0, 0, max.Z * 0.8f), instance);
                    trees.Add((x0, y0, x1, y1, top));
                }
            }
            SKColor At(DirectBitmap d, int x, int y) => d.Bitmap.GetPixel(x * (drapeSize - 1) / 255, drapeSize - 1 - y * (drapeSize - 1) / 255);
            int Sum(SKColor c) => c.Red + c.Green + c.Blue;
            var shadows = new List<(int X, int Y)>();
            for (int y = 60; y < 200 && shadows.Count < 8; y += 3)
                for (int x = 0; x < 90 && shadows.Count < 8; x += 3) {
                    bool covered = trees.Any(t => x >= t.X0 - 2 && x <= t.X1 + 2 && y >= t.Y0 - 2 && y <= t.Y1 + 2);
                    if (!covered && Sum(At(bake.Drape, x, y)) < Sum(At(plain, x, y)) - 60) shadows.Add((x, y));
                }
            Assert.That(shadows.Count, Is.EqualTo(8), "ground in the trees' shadows, not under any tree");
            Assert.That(At(bake.Drape, 200, 40), Is.EqualTo(At(plain, 200, 40)), "open ground");
            using (bake.Drape) output.StageRegion(1001, 1000, bake.Terrain, bake.Drape.Bitmap, bake.Structure, CancellationToken.None, field, bake.Drape.Water);
            output.Commit(new HashSet<(int, int)> { (1001, 1000) }, true, true, null, CancellationToken.None);
            var entry = output.Current[new NodeKey(1, 1001, 1000)];
            using var probes = new MemoryStream();
            using (var w = new Utf8JsonWriter(probes, new JsonWriterOptions { Indented = true })) {
                w.WriteStartObject();
                w.WriteNumber("ground", 30);
                w.WriteNumber("instances", content.InstanceCount);
                w.WriteNumber("species", content.Groups.Count);
                w.WriteStartArray("shadow"); foreach (var (x, y) in shadows) { w.WriteStartArray(); w.WriteNumberValue(x); w.WriteNumberValue(y); w.WriteEndArray(); } w.WriteEndArray();
                w.WriteStartArray("open"); w.WriteNumberValue(200); w.WriteNumberValue(40); w.WriteEndArray();
                w.WriteStartArray("tops");
                foreach (var t in trees) {
                    w.WriteStartArray(); w.WriteNumberValue(Math.Round(t.Top.X, 2)); w.WriteNumberValue(Math.Round(t.Top.Y, 2)); w.WriteNumberValue(Math.Round(t.Top.Z, 2)); w.WriteEndArray();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return (File.ReadAllBytes(Path.Combine(output.Folder, entry.Name)), File.ReadAllBytes(Path.Combine(output.Folder, entry.Plants)), probes.ToArray());
        }
        finally { folder.Delete(true); }
    }

    /// <summary>
    /// The browser check's night grove (ADR 0082): four trees of one species in a row on flat ground 30 m up, under a moon 35 degrees up in
    /// the west: a control in the open; one with a building on its west 3 m taller than the crown, a metre off it, which puts all but the crown's
    /// east top in its shadow; one with a warm lamp on its east at mid-crown; one under a blue projector pointing down. Its terrain, structure (the building) and plant contents, and
    /// probes: each tree's placed box (metres, region frame) and role.
    /// </summary>
    private static async Task<(byte[] Terrain, byte[] Structure, byte[] Plants, byte[] Probes)> BrowserNightGroveAsync() {
        const float ground = 30, x = 40;
        string[] roles = ["control", "shaded", "lamp", "projector"];
        float[] ys = [60, 100, 140, 180];
        var prims = ys.Select(y => PlantInstanceTests.Own(PlantFixtures.Tree(x, y, ground, 2, new Vector3(16, 16, 24)))).ToList();
        var textures = PlantFixtures.Textures.For(2);
        var terrain = Fixtures.Terrain((_, _) => ground, water: 0);
        var moon = UnitTests.Eep.TestFrames.Fixed(sky => sky with {
            SunRotation = UnitTests.Eep.TestFrames.Sun(-40), MoonRotation = UnitTests.Eep.TestFrames.Body(35, 180), SunlightColor = new Vec3(0.4, 0.45, 0.7), Ambient = new Vec3(0.02, 0.025, 0.05),
            MoonBrightness = 1, CloudShadow = 0,
        });
        var field = EnvironmentField.Uniform(moon);
        var folder = Directory.CreateTempSubdirectory("anax-plants-night-");
        try {
            // The trees' placed boxes come from a first bake without the lights and the building (their placement does not depend on them).
            async Task<(RegionBake Bake, RegionTilesetOutput Output)> Bake(IReadOnlyList<Prim> rows, PrimLight[] lights, string name) {
                await using var cache = new TextureCache(textures.Read);
                var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
                var baker = new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: 256);
                var output = new RegionTilesetOutput(Path.Combine(folder.FullName, name), 1, 256) { LookSalt = LookSalt.FromConfiguration("seed plants", "rdb plants") };
                var bake = await baker.BakeRegionAsync(PlantInstanceTests.GroveRegion, 1001, 1000, terrain, rows, StructureBake.AllNeighbours, new Vector2(1001, 1000),
                    field, lights, _ => false, _ => false, CancellationToken.None);
                return (bake, output);
            }
            var (first, _) = await Bake(prims, [], "plain");
            first.Drape.Dispose();
            var placed = PlantContent.Read(first.Structure.Plants).Groups.SelectMany(g => g.Instances).ToList();
            Assert.That(placed, Has.Count.EqualTo(4));
            var (min, max) = PlantModels.Bounds(PlantModels.Get(PlantKind.Tree, 2, 0));
            var boxes = placed.Select(instance => {
                var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
                for (int c = 0; c < 8; ++c) {
                    var p = PlantContent.Place(new Vector3((c & 1) == 0 ? min.X : max.X, (c & 2) == 0 ? min.Y : max.Y, (c & 4) == 0 ? min.Z : max.Z), instance);
                    lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
                }
                return (Lo: lo, Hi: hi);
            }).OrderBy(b => b.Lo.Y).ToArray();
            var shaded = boxes[1];
            var building = ProjectorShadowRenderTests.Block(shaded.Lo.X - 2, 100, (ground + shaded.Hi.Z + 3) / 2, new Vector3(2, 24, shaded.Hi.Z + 3 - ground));
            var lamp = boxes[2];
            var lampLight = new PrimLight(Guid.NewGuid(), new Vector3(lamp.Hi.X + 2, 140, (lamp.Lo.Z + lamp.Hi.Z) / 2), default, null,
                UnitTests.Geometry.ExtraParamsLightTests.LightBlob(255, 150, 60, 255, 12, 0, 0.5f));
            var projected = boxes[3];
            var projector = new PrimLight(Guid.NewGuid(), new Vector3(x, 180, projected.Hi.Z + 4), default, null,
                UnitTests.Geometry.ExtraParamsLightImageTests.ProjectorBlob(Guid.Parse("00000000-0000-4000-8000-00000000beef"), 1.6f, 100, 0, 20, 60, 255, radius: 20),
                Quaternion.Identity, new Vector3(0.5f, 0.5f, 0.1f));
            var (bake, output) = await Bake([.. prims, building], [lampLight, projector], "lit");
            var content = PlantContent.Read(bake.Structure.Plants);
            var grids = content.Groups.SelectMany(g => g.Instances).OrderBy(i => i.Translation.Y).Select(i => i.Light).ToArray();
            int side = PlantLighting.GridSide;
            double Mean(byte[] grid, int channel) => Enumerable.Range(0, side * side * side).Average(i => grid[4 * i + channel] / 255.0);
            // What the browser check relies on: the shaded tree sees much less of the moon than the control, the lamp's tree and the projector's carry
            // their light (warm and blue), and the control none.
            Assert.That(Mean(grids[1], 3), Is.LessThan(Mean(grids[0], 3) - 0.3), "the building shades most of the crown");
            Assert.That(Mean(grids[2], 0), Is.GreaterThan(Mean(grids[2], 2) * 1.5), "the lamp is warm");
            Assert.That(Mean(grids[3], 2), Is.GreaterThan(Mean(grids[3], 0) * 1.5), "the projector is blue");
            Assert.That(Mean(grids[0], 0) + Mean(grids[0], 2), Is.Zero, "no local light on the control");
            using (bake.Drape) output.StageRegion(1001, 1000, bake.Terrain, bake.Drape.Bitmap, bake.Structure, CancellationToken.None, field, bake.Drape.Water);
            output.Commit(new HashSet<(int, int)> { (1001, 1000) }, true, true, null, CancellationToken.None);
            var entry = output.Current[new NodeKey(1, 1001, 1000)];
            using var probes = new MemoryStream();
            using (var w = new Utf8JsonWriter(probes, new JsonWriterOptions { Indented = true })) {
                w.WriteStartObject();
                w.WriteNumber("ground", ground);
                w.WriteStartArray("trees");
                for (int i = 0; i < boxes.Length; ++i) {
                    w.WriteStartObject();
                    w.WriteString("role", roles[i]);
                    w.WriteStartArray("box");
                    foreach (float v in (float[])[boxes[i].Lo.X, boxes[i].Lo.Y, boxes[i].Lo.Z, boxes[i].Hi.X, boxes[i].Hi.Y, boxes[i].Hi.Z]) w.WriteNumberValue(Math.Round(v, 2));
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }
            Assert.That(entry.Structure, Is.Not.Null, "the building");
            return (File.ReadAllBytes(Path.Combine(output.Folder, entry.Name)), File.ReadAllBytes(Path.Combine(output.Folder, entry.Structure)),
                File.ReadAllBytes(Path.Combine(output.Folder, entry.Plants)), probes.ToArray());
        }
        finally { folder.Delete(true); }
    }

    /// <summary>The browser check's night grove fixture is this bake's.</summary>
    [Test]
    public async Task TheBrowserNightGroveFixtureIsCurrent() {
        var (terrain, structure, plants, probes) = await BrowserNightGroveAsync();
        if (System.Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1") {
            File.WriteAllBytes(TestData("night-grove-terrain.glb"), terrain);
            File.WriteAllBytes(TestData("night-grove-structure.glb"), structure);
            File.WriteAllBytes(TestData("night-grove-plants.glb"), plants);
            File.WriteAllBytes(TestData("night-grove-probes.json"), probes);
        }
        TestContext.Out.WriteLine($"night grove fixture: terrain {terrain.Length} bytes, structure {structure.Length} bytes, plants {plants.Length} bytes");
        Assert.That(File.ReadAllBytes(TestData("night-grove-structure.glb")), Is.EqualTo(structure), "the night grove's building changed: regenerate with ANAX_WRITE_GOLDEN=1");
        Assert.That(File.Exists(TestData("night-grove-terrain.glb")), Is.True, "eng/map-demo/testdata/night-grove-terrain.glb is missing: run this test with ANAX_WRITE_GOLDEN=1");
        Assert.That(File.ReadAllBytes(TestData("night-grove-plants.glb")), Is.EqualTo(plants), "the night grove's plant content changed: review it, then regenerate with ANAX_WRITE_GOLDEN=1");
        Assert.That(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(TestData("night-grove-probes.json"))).ReplaceLineEndings("\n"),
            Is.EqualTo(System.Text.Encoding.UTF8.GetString(probes).ReplaceLineEndings("\n")), "the night grove's probes changed: regenerate with ANAX_WRITE_GOLDEN=1");
    }

    /// <summary>The browser check's grove fixture is this bake's (the plant content and probes exactly; the terrain is regenerated with them).</summary>
    [Test]
    public async Task TheBrowserGroveFixtureIsCurrent() {
        var (terrain, plants, probes) = await BrowserGroveAsync();
        if (System.Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(TestData("grove-plants.glb")));
            File.WriteAllBytes(TestData("grove-terrain.glb"), terrain);
            File.WriteAllBytes(TestData("grove-plants.glb"), plants);
            File.WriteAllBytes(TestData("grove-probes.json"), probes);
        }
        TestContext.Out.WriteLine($"grove fixture: terrain {terrain.Length} bytes, plants {plants.Length} bytes");
        Assert.That(File.Exists(TestData("grove-terrain.glb")), Is.True, "eng/map-demo/testdata/grove-terrain.glb is missing: run this test with ANAX_WRITE_GOLDEN=1");
        Assert.That(File.ReadAllBytes(TestData("grove-plants.glb")), Is.EqualTo(plants), "the grove's plant content changed: review it, then regenerate with ANAX_WRITE_GOLDEN=1");
        Assert.That(System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(TestData("grove-probes.json"))).ReplaceLineEndings("\n"),
            Is.EqualTo(System.Text.Encoding.UTF8.GetString(probes).ReplaceLineEndings("\n")), "the grove's probes changed: regenerate with ANAX_WRITE_GOLDEN=1");
    }
}
