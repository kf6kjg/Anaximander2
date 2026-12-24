using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using CoreJ2K.Skia;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;
using UnitTests.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// The review of ADR 0097, S2: regions that share an edge or a corner decide alike what is paint and bake the same solid there, whatever the prims, because every prim's
/// vertices are worked out in the frame of the region that owns it. Four regions meet in each scene, so each has all kinds of edges between them and the corner.
/// </summary>
[TestFixture, Category("Rendering")]
public class GroundPaintSeamTests {
    private static readonly Color4[] Hues = [new(1f, 0f, 0f, 1f), new(0f, 0f, 1f, 1f), new(1f, 1f, 1f, 1f)];
    private static readonly (int X, int Y)[] Places = [(0, 0), (1, 0), (0, 1), (1, 1)];
    private static readonly Guid[] Ids = [.. Places.Select(p => new Guid(0x7e61, (short)p.X, (short)p.Y, new byte[8]))];
    /// <summary>Where the four regions lie in the grid.</summary>
    private const int GridX = 1000, GridY = 1001;

    /// <summary>The scenes' sculpt, mesh and creature.</summary>
    private sealed class Shapes {
        internal readonly SculptRenderTests.Assets Assets = new();
        internal readonly Guid Rock, Slab, Creature;
        internal Shapes() {
            using var map = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Unpremul));
            for (int y = 0; y < 64; ++y)
                for (int x = 0; x < 64; ++x) {
                    double u = x / 63d * 2 * Math.PI, v = y / 63d * Math.PI;
                    map.SetPixel(x, y, new SKColor((byte)(127 + 120 * Math.Cos(u) * Math.Sin(v)), (byte)(127 + 120 * Math.Sin(u) * Math.Sin(v)), (byte)(127 + 120 * Math.Cos(v))));
                }
            Rock = Assets.Add(PlantFixtures.Codestream(map.EncodeToJ2KLossless())).Id;
            // A mesh slab of 8 x 8 cells with an uneven top.
            const int n = 8;
            var points = new List<(int, int, int)>(); var indices = new List<int>();
            for (int iy = 0; iy <= n; ++iy) for (int ix = 0; ix <= n; ++ix) points.Add((ix * 65535 / n, iy * 65535 / n, 40000 + (ix * 7919 + iy * 104729) % 25000));
            for (int iy = 0; iy < n; ++iy) for (int ix = 0; ix < n; ++ix) { int a = iy * (n + 1) + ix; indices.AddRange([a, a + 1, a + n + 2, a, a + n + 2, a + n + 1]); }
            Slab = Assets.Add(MeshTestAssets.Asset([MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5])]), 49).Id;
            Creature = Assets.Add(AnimeshFixtures.CreatureAsset(), 49).Id;
        }
    }

    private sealed record Scene(Terrain[] Lands, List<(int Owner, Prim Prim)> Prims) {
        /// <summary>The prims as a region reads them: its own, then every other owner's, shifted as the reader shifts them.</summary>
        internal List<Prim> SeenBy(int region) => [.. Prims.OrderBy(p => p.Owner == region ? 0 : 1).Select(p => {
            var copy = Copy(p.Prim);
            if (p.Owner != region) copy.Offset(new Vector2(256 * (Places[p.Owner].X - Places[region].X), 256 * (Places[p.Owner].Y - Places[region].Y)));
            return copy;
        })];
        internal int Neighbours(int region) => StructureBake.NeighbourMask((dx, dy) => Array.IndexOf(Places, (Places[region].X + dx, Places[region].Y + dy)) >= 0);
        internal Neighbourhood Hood(int region) {
            var hood = new Neighbourhood(Ids[region], Lands[region].GetBlendedHeight, Lands[region].WaterHeight, Lands[region].TerrainHeightMin);
            for (int i = 0; i < 4; ++i)
                if (i != region) hood.Add(Places[i].X - Places[region].X, Places[i].Y - Places[region].Y, Ids[i], Lands[i].GetBlendedHeight, Lands[i].WaterHeight, Lands[i].TerrainHeightMin);
            return hood;
        }
    }

    private static Prim Copy(Prim prim) {
        var copy = ShapeRenderTests.Prim(prim.Shape, prim.GroupPosition.Value, prim.Scale, prim.Rotation, new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length));
        foreach (string name in new[] { "Id", "RegionId", "ExtraParams", "RootExtraParams", "LinksetId" }) Fixtures.Set(copy, name, typeof(Prim).GetProperty(name).GetValue(prim));
        return copy;
    }

    /// <summary>Crowded surfaces near the ground along the two lines where the four regions meet, a tenth of them round the corner itself.</summary>
    private static Scene Crowded(int seed, Shapes shapes) {
        var random = new Random(seed);
        double R(double a, double b) => a + (b - a) * random.NextDouble();
        double amp = R(0, .3), wave = R(.2, 1.5), tilt = R(-.05, .05);
        double H(double x, double y) => 40 + amp * Math.Sin(x * wave) * Math.Cos(y * wave * .8) + tilt * (x - 256) + tilt / 2 * (y - 256);
        var lands = Places.Select((p, i) => Fixtures.Terrain((x, y) => H(x + 256 * p.X, y + 256 * p.Y), seed % 3 == 0 ? 40 - 0.05 * i : 0)).ToArray();
        var prims = new List<(int, Prim)>();
        for (int n = 0; n < 264; ++n) {
            double along = n % 11 == 0 ? 256 + R(-14, 14) : R(14, 498), off = 256 + R(-14, 14);
            var (x, y) = n % 2 == 0 ? (off, along) : (along, off);
            double g = H(x, y);
            float sx = (float)R(.5, n % 3 == 0 ? 30 : 8), sy = (float)R(.5, 8);
            double top = n % 5 == 0 ? R(.5, 3) : R(-.05, .6), thick = R(.1, 1);
            var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)R(0, 3)) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, n % 4 == 0 ? (float)R(-.15, .15) : 0);
            int owner = (y >= 256 ? 2 : 0) + (x >= 256 ? 1 : 0);
            Vector3 At(double z) => new((float)(x - 256 * Places[owner].X), (float)(y - 256 * Places[owner].Y), (float)z);
            var skin = StructureBakeTests.Solid(Hues[n % 3]);
            Prim prim;
            switch (n % 12) {
                case 5: prim = MeshRenderTests.MeshPrim(shapes.Slab, 0, At(g + top - thick / 2), new Vector3(sx, sy, (float)thick), turn, skin); break;
                case 7:
                    prim = ShapeRenderTests.Prim(PrimShape.Box, At(g), new Vector3(sy, sy * 0.8f, (float)R(.3, 1.2)), turn, skin);
                    Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(shapes.Rock, 1));
                    break;
                case 9: prim = AnimeshRenderTests.Row(shapes.Creature, At(g + R(-.3, .4)), new Vector3(1.5f, 1.5f, 1.5f), rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)R(0, 6))); break;
                case 11: prim = ShapeRenderTests.Prim(PbrScene.Sphere, At(g + R(-1, .2)), new Vector3(3, 3, 2), turn, skin); break;
                default: prim = ShapeRenderTests.Prim(PrimShape.Box, At(g + top - thick / 2), new Vector3(sx, sy, (float)thick), turn, skin); break;
            }
            Fixtures.Set(prim, "Id", new Guid(seed, (short)n, 0, new byte[8])); Fixtures.Set(prim, "RegionId", (Guid?)Ids[owner]); Fixtures.Set(prim, "LinksetId", prim.Id);
            prims.Add((owner, prim));
        }
        return new Scene(lands, prims);
    }

    /// <summary>
    /// The open edges a mesh ends in at a line along x (axis 0) or y: those that an odd number of its triangles use. Where four faces meet in one edge of the line, one region may
    /// have all four and the other none, and neither is open there.
    /// </summary>
    private static List<((double, double), (double, double))> Rim(StructureMesh mesh, int axis, double line) {
        var open = new HashSet<((double, double), (double, double))>();
        for (int i = 0; i < (mesh?.Indices.Length ?? 0); ++i) {
            int a = mesh.Indices[i], b = mesh.Indices[i % 3 == 2 ? i - 2 : i + 1];
            if (mesh.Positions[3 * a + axis] != line || mesh.Positions[3 * b + axis] != line) continue;
            var p = (mesh.Positions[3 * a + 1 - axis], mesh.Positions[3 * a + 2]); var q = (mesh.Positions[3 * b + 1 - axis], mesh.Positions[3 * b + 2]);
            var edge = p.CompareTo(q) < 0 ? (p, q) : (q, p);
            if (!open.Add(edge)) open.Remove(edge);
        }
        return [.. open.Order()];
    }

    /// <summary>Bakes a scene's four regions; for each of the four edges between them, how many edges of its rim only one side has.</summary>
    private static async Task<(string Pair, int Differ, int Rim)[]> PairsAsync(Scene scene, Shapes shapes, string cell) {
        var meshes = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(async () => {
            await using var cache = new TextureCache(shapes.Assets.Read);
            var config = Fixtures.Config(".", 1024);
            config.MapTileInfo.DetailCellSize = cell;
            var baker = new RegionStructureBaker(new OBBRenderer(config, cache), null, TimeSpan.FromMinutes(10));
            return (await baker.BakeAsync(Ids[i], GridX + Places[i].X, GridY + Places[i].Y, scene.Lands[i], scene.SeenBy(i), _ => false, CancellationToken.None, scene.Neighbours(i), scene.Hood(i))).Mesh;
        })));
        return [.. new[] { (0, 1, 0), (2, 3, 0), (0, 2, 1), (1, 3, 1) }.Select(e => {
            var a = Rim(meshes[e.Item1], e.Item3, 256); var b = Rim(meshes[e.Item2], e.Item3, 0);
            return ($"{e.Item1}|{e.Item2}", a.Except(b).Count() + b.Except(a).Count(), a.Count);
        })];
    }

    [TestCase("0.25", 0)]
    [TestCase("0.5", 1)]
    [TestCase("1", 2)]
    public async Task FourCrowdedRegionsMeetBitForBitAlongEveryEdge(string cell, int first) {
        var shapes = new Shapes();
        int scenes = cell == "0.25" ? 5 : 10; // of four pairs each; ADR 0097's figure is of ten at every size
        var bad = new List<string>();
        int rims = 0;
        for (int seed = first; seed < first + scenes; ++seed)
            foreach (var (pair, differ, rim) in await PairsAsync(Crowded(seed, shapes), shapes, cell)) { rims += rim; if (differ > 0) bad.Add($"scene {seed} {pair}: {differ} of {rim}"); }
        TestContext.Out.WriteLine($"SEAMS {cell}: {bad.Count} of {4 * scenes} pairs differ, {rims} rim edges; {string.Join("; ", bad)}");
        Assert.That(rims, Is.GreaterThan(50 * scenes));
        Assert.That(bad, Is.Empty);
    }

    /// <summary>
    /// What a region reads past its edge is enough to decide the whole band there as its neighbour does, at every voxel (<see cref="StructureLimits.ReadMarginFor"/>); the 8 m it
    /// meshes is not at 1 m, where the band is 4 m wide and the low edge of what turns solid is found up to 7 m from its cause.
    /// </summary>
    [TestCase(0.25)]
    [TestCase(0.5)]
    [TestCase(1)]
    public async Task ThePaintInTheBandAlongAnEdgeIsDecidedAlike(double voxel) {
        var shapes = new Shapes();
        double band = StructureBake.SeamBandVoxels * voxel;
        async Task<int> Differing(Scene scene, double margin) {
            var paints = new GroundPaint[2];
            for (int i = 0; i < 2; ++i) {
                await using var cache = new TextureCache(shapes.Assets.Read);
                var config = Fixtures.Config(".", 1024);
                config.MapTileInfo.DetailCellSize = "1";
                var renderer = new OBBRenderer(config, cache);
                var seen = scene.SeenBy(i);
                await renderer.PoseAnimeshAsync(seen, CancellationToken.None, whole: Ids[i]);
                var (land, hood) = (scene.Lands[i], scene.Hood(i));
                var inputs = StructureBake.Inputs(seen, StructureBake.MaxPrimHeight(land), Ids[i], hood, margin);
                var sources = await StructureBake.EmitAsync(renderer, land, inputs, 1, StructureLimits.Unlimited, CancellationToken.None, Ids[i], true, hood);
                paints[i] = GroundPaint.Of(sources.Triangles, new DrawnGround(land.GetBlendedHeight, land.WaterHeight, scene.Neighbours(i), hood), margin, ((GridX + i) * 256d, GridY * 256d), CancellationToken.None);
            }
            int differ = 0;
            for (double y = 0.125; y < 256; y += 0.25)
                for (double d = -band + 0.125; d < band; d += 0.25) {
                    double ground = d < 0 ? scene.Lands[0].GetBlendedHeight(Math.Min(255, 256 + d), Math.Min(255, y)) : scene.Lands[1].GetBlendedHeight(d, Math.Min(255, y));
                    bool alike = true;
                    for (double z = 0; z < 0.8; z += 0.02)
                        alike &= paints[0].Covers(256 + d, y, ground + z, true) == paints[1].Covers(d, y, ground + z, true) && paints[0].IsLip(256 + d, y, ground + z) == paints[1].IsLip(d, y, ground + z)
                            && paints[0].IsFoot(256 + d, y, ground + z) == paints[1].IsFoot(d, y, ground + z);
                    if (!alike) ++differ;
                }
            return differ;
        }
        int read = 0, meshed = 0;
        for (int seed = 20; seed < 26; ++seed) {
            var scene = Crowded(seed, shapes);
            read += await Differing(scene, StructureLimits.Unlimited.ReadMarginFor(voxel));
            if (voxel == 1) meshed += await Differing(scene, StructureLimits.Unlimited.MarginFor(voxel));
        }
        Assert.That(read, Is.Zero, "columns");
        if (voxel == 1) Assert.That(meshed, Is.GreaterThan(0), "the case is there");
    }
}
