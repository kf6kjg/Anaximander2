using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using CoreJ2K.Skia;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;
using UnitTests.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0097: upward surfaces within 0.25 m of the ground are painted into the 3D tile's ground picture with their true opacity and left out of its structures; where a surface rises past the
/// limit it becomes structure, and what stands on paint still meets the ground. Expected colours and heights are worked out by hand from the scenes' own numbers, or are the 2D tile's.
/// </summary>
[TestFixture, Category("Rendering")]
public class GroundPaintTests {
    private const double Ground = 20;
    private static readonly Guid RegionId = GroundPaintScenes.West, OtherId = GroundPaintScenes.East;
    private static readonly Color4 Red = new(1f, 0f, 0f, 1f), Green = new(0f, 1f, 0f, 1f), Blue = new(0f, 0f, 1f, 1f);
    private static readonly SKColor Grass = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
    private static readonly Guid Blank = Guid.Parse(Texture.BLANK_TEXTURE_ID);

    private static Terrain Land(Func<int, int, double> height = null, double water = 0) => Fixtures.Terrain(height ?? ((_, _) => Ground), water);
    private static Prim Box(double x, double y, double top, double sizeX, double sizeY, double thickness, Color4? colour = null, Quaternion? rotation = null, Guid? region = null) =>
        GroundPaintScenes.Box(x, y, top - thickness / 2, sizeX, sizeY, thickness, StructureBakeTests.Solid(colour ?? Red), rotation, region);
    /// <summary>A plank whose top's middle line runs between two points.</summary>
    private static Prim Plank(Vector3 from, Vector3 to, double width, double thickness = 0.3, Color4? colour = null, Guid? region = null) {
        var prim = GroundPaintScenes.Strip(from, to, width, thickness, Blank, region: region);
        Fixtures.Set(prim, "Texture", StructureBakeTests.Solid(colour ?? Red).GetBytes());
        return prim;
    }

    /// <summary>A production bake with its drape; with <paramref name="twin"/>, the 2D tile of the same scene beside it.</summary>
    private sealed record Baked(StructureMesh Mesh, DirectBitmap Drape, DirectBitmap Tile, Terrain Terrain) : IDisposable {
        /// <summary>The drape's texel at a point: column c lies at 255 c / 1023 m.</summary>
        internal SKColor At(double x, double y) => Drape.Bitmap.GetPixel((int)Math.Round(x * 1023 / 255), 1023 - (int)Math.Round(y * 1023 / 255));
        internal SKColor Bed(double x, double y) => Drape.Water.Bed.GetPixel((int)Math.Round(x * 1023 / 255), 1023 - (int)Math.Round(y * 1023 / 255));
        /// <summary>The 2D tile's pixel over a point (1024 pixels).</summary>
        internal SKColor Seen(double x, double y) => Tile.Bitmap.GetPixel((int)(x * 4), 1023 - (int)(y * 4));
        internal IEnumerable<(double X, double Y, double Z)> Vertices => Mesh == null ? [] : Enumerable.Range(0, Mesh.VertexCount).Select(v => (Mesh.Positions[3 * v], Mesh.Positions[3 * v + 1], Mesh.Positions[3 * v + 2]));
        public void Dispose() { Drape?.Dispose(); Tile?.Dispose(); }
    }

    private static async Task<Baked> BakeAsync(Terrain terrain, IReadOnlyList<Prim> prims, EnvironmentFrame frame = null, string cell = "auto", SculptRenderTests.Assets assets = null, bool twin = false,
            int neighbours = StructureBake.AllNeighbours, Neighbourhood hood = null, IReadOnlyList<PrimLight> lights = null, Guid? region = null, int x = 0, StructureLimits limits = null) {
        await using var cache = new TextureCache((assets ?? new SculptRenderTests.Assets()).Read);
        var config = Fixtures.Config(".", 1024);
        config.MapTileInfo.DetailCellSize = cell;
        var renderer = new OBBRenderer(config, cache) { DrawWaterSurface = false };
        foreach (var prim in prims) if (prim.RegionId == null) Fixtures.Set(prim, "RegionId", (Guid?)RegionId);
        var field = frame == null ? null : EnvironmentField.Uniform(frame);
        var bake = await new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), limits).BakeRegionAsync(region ?? RegionId, x, 0, terrain, prims, neighbours, new Vector2(x, 0), field, lights ?? [],
            _ => false, _ => false, CancellationToken.None, hood: hood);
        DirectBitmap tile = null;
        if (twin) await renderer.RenderAsync(terrain, new Vector2(x, 0), prims, tile = new DirectBitmap(1024, 1024), CancellationToken.None, frame, lights);
        return new Baked(bake.Structure.Mesh, bake.Drape, tile, terrain);
    }

    private static int Off(SKColor a, SKColor b) => Math.Max(Math.Abs(a.Red - b.Red), Math.Max(Math.Abs(a.Green - b.Green), Math.Abs(a.Blue - b.Blue)));
    private static bool IsSolidAt(Baked bake, double x, double y, double z) => Hits(bake.Mesh, new Vec3(x, y, 200), new Vec3(0, 0, -1)).Any(h => h > z);
    /// <summary>The heights at which a line straight down meets the mesh.</summary>
    private static List<double> Hits(StructureMesh mesh, Vec3 from, Vec3 direction) {
        if (mesh == null) return [];
        var corners = mesh.Indices.SelectMany(v => new[] { mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2] }).ToArray();
        var hits = new List<(double T, int, double, double, double)>();
        new TriangleBvh(corners, CancellationToken.None).Hits(from, direction, 0, 1000, hits);
        return hits.Select(h => (from + direction * h.T).Z).OrderDescending().ToList();
    }

    // ---- paths -----------------------------------------------------------------------------------------------------------------------

    private static double Bumps(double x, double y) => Ground + 0.15 * Math.Sin(x * 1.1) * Math.Cos(y * 0.9 + x * 0.3);

    [TestCase("flat")]
    [TestCase("sloped")]
    [TestCase("bumpy")]
    public async Task ASoftEdgedPathIsPaintedWithItsOwnOpacityAndLeavesNoStructure(string land) {
        var pictures = new GroundPaintScenes.Pictures();
        var terrain = Land(land switch { "flat" => null, "sloped" => (x, _) => Ground + 0.2 * x, _ => (x, y) => Bumps(x, y) });
        float Top(double x) => (float)(land == "sloped" ? Ground + 0.2 * x + 0.1 : land == "flat" ? Ground + 0.1 : Ground + 0.17);
        var path = GroundPaintScenes.Strip(new(80, 100, Top(80)), new(130, 100, Top(130)), 6, 0.4, pictures.Path);
        Fixtures.Set(path, "Texture", GroundPaintScenes.Entry(pictures.Path, 8, 1, new Color4(0.2f, 0.4f, 1f, 1f)).GetBytes());
        using var bake = await BakeAsync(terrain, [path], assets: pictures.Assets, twin: true);
        Assert.That(bake.Mesh, Is.Null, "nothing stands");
        // Environments off: the drape and the 2D tile are the same plain colours, sampled up to a quarter of a metre apart, so the drape's lies between the tile's next pixels'.
        for (double y = 97.2; y < 103; y += 0.25) {
            var near = Enumerable.Range(0, 9).Select(i => (int)bake.Seen(104.75 + 0.25 * (i % 3), y - 0.25 + 0.25 * (i / 3)).Red).ToArray();
            Assert.That((int)bake.At(105, y).Red, Is.InRange(near.Min() - 6, near.Max() + 6), $"across at {y}");
        }
        Assert.That(Off(bake.At(105, 100), new SKColor(35, 58, 104)), Is.LessThan(12), "the path's own colour in its middle");
        Assert.That(bake.At(105, 90), Is.EqualTo(Grass), "beside it");
        // Fully opaque from a quarter of its width in, about half so 0.8 m from its side.
        Assert.That(bake.At(105, 97.8).Red, Is.InRange(60, Grass.Red - 25), $"half faded: {bake.At(105, 97.8)}");
    }

    [Test]
    public async Task ATexelIsPaintedWhereItsOwnPointOfTheGroundLies() {
        using var bake = await BakeAsync(Land(), [Box(55, 200, 20.1, 10, 8, 0.2)]);
        for (int c = 190; c < 250; ++c) {
            bool inside = 255d * c / 1023 is > 50 and < 60;
            Assert.That(bake.Drape.Bitmap.GetPixel(c, 1023 - 802), Is.EqualTo(inside ? new SKColor(255, 0, 0) : Grass), $"column {c}");
        }
        for (int r = 780; r < 830; ++r) Assert.That(bake.Drape.Bitmap.GetPixel(220, 1023 - r), Is.EqualTo(255d * r / 1023 is > 196 and < 204 ? new SKColor(255, 0, 0) : Grass), $"row {r}");
    }

    [Test]
    public async Task FaintFacesAreBlendedExactlyAndInvisibleOnesAreNothing() {
        // Alpha 0.3 is 77 of 255 (the texture entry stores 178 inverted): never in the structures, and so nowhere until now.
        using var bake = await BakeAsync(Land(), [Box(50, 50, 20.1, 10, 10, 0.2, new Color4(1f, 0f, 0f, 0.3f)), Box(80, 50, 20.1, 10, 10, 0.2, new Color4(1f, 0f, 0f, 0f)),
            Box(110, 50, 21, 10, 10, 0.2, new Color4(1f, 0f, 0f, 0.3f))], twin: true);
        Assert.That(bake.Mesh, Is.Null);
        byte Mix(int own, int under) => (byte)((own * 77 + under * 178 + 127) / 255);
        Assert.That(Off(bake.At(50, 50), new SKColor(Mix(255, Grass.Red), Mix(0, Grass.Green), Mix(0, Grass.Blue))), Is.LessThanOrEqualTo(1));
        Assert.That(bake.At(50, 50), Is.EqualTo(bake.Seen(50, 50)), "2D's own blend");
        Assert.That(bake.At(80, 50), Is.EqualTo(Grass), "invisible");
        Assert.That(bake.At(110, 50), Is.EqualTo(Grass), "faint, but 1 m up: as before, in neither");
        Assert.That(bake.Seen(110, 50), Is.Not.EqualTo(Grass), "2D draws it");
    }

    [TestCase(0.25f, 14)]
    [TestCase(0.05f, 10)]
    public async Task APathThatRisesTurnsSolidAtTheLimitWithNoGapAndNoCliff(float slope, double width) {
        // Flat at 2 cm up to x = 60, then rising: it passes 0.25 m at x = 60 + 0.23 / slope.
        float end = 60 + 3 / slope;
        using var bake = await BakeAsync(Land(), [Plank(new(30, 100, 20.02f), new(60, 100, 20.02f), width), Plank(new(60, 100, 20.02f), new(end, 100, 23.02f), width)]);
        double lifts = 60 + 0.23 / slope;
        double first = Enumerable.Range(0, 400).Select(i => 40 + i * 0.1).First(x => IsSolidAt(bake, x, 100, 20.05));
        // The vote takes the flat part in, so a gentle ramp is let go a little late.
        Assert.That(first, Is.EqualTo(lifts).Within(Math.Max(0.6, 0.08 / slope)), "where it passes the limit");
        for (double x = 32; x < first + 0.25; x += 0.25) Assert.That(bake.At(x, 100).Green, Is.LessThan(8), $"painted up to the solid and under its edge: {x}");
        for (double x = 32; x < first - 0.4; x += 0.25) Assert.That(IsSolidAt(bake, x, 100, 0), Is.False, $"no second layer over the paint: {x}");
        for (double x = first; x < end - 1; x += 0.25) {
            var hits = Hits(bake.Mesh, new Vec3(x, 100, 200), new Vec3(0, 0, -1));
            Assert.That(hits, Is.Not.Empty, $"no hole: {x}");
            Assert.That(hits[0], Is.EqualTo(20.02 + slope * (x - 60)).Within(0.45), $"the ramp's height: {x}");
        }
        Assert.That(Hits(bake.Mesh, new Vec3(first + 0.3, 100, 200), new Vec3(0, 0, -1))[0], Is.LessThan(20.56), "the edge it rises over");
        // The solid's first edge stands on the ground: a level line just over the grass meets it there, and leaves the ramp's thin sheet again farther on.
        var edge = new List<(double T, int, double, double, double)>();
        new TriangleBvh(bake.Mesh.Indices.SelectMany(v => new[] { bake.Mesh.Positions[3 * v], bake.Mesh.Positions[3 * v + 1], bake.Mesh.Positions[3 * v + 2] }).ToArray(), CancellationToken.None)
            .Hits(new Vec3(40, 100.1, 20.08), new Vec3(1, 0, 0), 0, 200, edge);
        Assert.That(40 + edge.Min(h => h.T), Is.EqualTo(first).Within(0.5), "it reaches the ground");
    }

    [Test]
    public async Task APathUnderABridgeIsPaintedAndABridgeStaysWhole() {
        using var bake = await BakeAsync(Land(), [Plank(new(100, 80, 20.05f), new(100, 120, 20.05f), 4, colour: Blue), Plank(new(80, 100, 24), new(120, 100, 24), 4)], EnvironmentShadowTests.SunAt(80, 0));
        Assert.That(bake.Vertices.Min(v => v.Z), Is.GreaterThan(23), "only the bridge is structure");
        foreach (double y in new[] { 85.0, 100, 115 }) Assert.That((bake.At(100, y).Blue > 40, bake.At(100, y).Red), Is.EqualTo((true, (byte)0)), $"the path at {y}");
        Assert.That(bake.At(100, 100).Blue, Is.LessThan(bake.At(100, 115).Blue - 20), "in the bridge's shadow");
    }

    [TestCase(0)]
    [TestCase(90)]
    public async Task WhatFloatsOverTheEdgeOfAPathCastsNoBeamDownToIt(double way) {
        // The path turns solid at x = 61 and that solid is filled down to the ground; a slab 40 m over the edge is not part of it.
        Prim[] path = [Plank(new(30, 100, 20.02f), new(60, 100, 20.02f), 10), Plank(new(60, 100, 20.02f), new(72, 100, 23.02f), 10)];
        var sun = EnvironmentShadowTests.SunAt(45, way);
        using var alone = await BakeAsync(Land(), path, sun);
        using var under = await BakeAsync(Land(), [.. path, Box(61, 100, 61, 16, 16, 1, Blue)], sun);
        // The slab's own shadow falls 40 m away; nearer than that the ground is as it was, on every side.
        int changed = 0;
        for (double y = 75; y <= 125; y += 0.25)
            for (double x = 36; x <= 86; x += 0.25)
                if (Math.Abs(x - 61) < 26 && Math.Abs(y - 100) < 26 && Off(alone.At(x, y), under.At(x, y)) > 2) ++changed;
        Assert.That(changed, Is.Zero, "no texel between the path and the slab's shadow is darker for the slab");
    }

    [Test]
    public async Task ARugOnASlabIsPaintedOverItAndAPostStandsOnTheGround() {
        using var bake = await BakeAsync(Land(), [Box(100, 100, 20.13, 4, 4, 0.03, Blue), Box(100, 100, 20.1, 12, 12, 0.2), Box(97, 97, 20.12, 3, 3, 0.02, new Color4(0f, 1f, 0f, 0.5f)), Box(104, 104, 22.1, 0.5, 0.5, 2, Green)], twin: true);
        Assert.That(bake.At(100, 101), Is.EqualTo(new SKColor(0, 0, 255)), "the rug, though it comes first in the list");
        Assert.That(bake.At(95, 105), Is.EqualTo(new SKColor(255, 0, 0)), "the slab");
        Assert.That(bake.At(96.5, 96.5), Is.EqualTo(bake.Seen(96.5, 96.5)), "a translucent mat over the slab, as 2D blends it");
        Assert.That(bake.Seen(96.5, 96.5).Green, Is.InRange(120, 136));
        var solid = bake.Vertices.ToList();
        Assert.That((solid.Min(v => v.X), solid.Max(v => v.X), solid.Min(v => v.Y), solid.Max(v => v.Y)), Is.EqualTo((103.75, 104.25, 103.75, 104.25)).Within(0.35), "only the post is structure");
        Assert.That(solid.Min(v => v.Z), Is.LessThan(20.13), "and it reaches the ground through the slab");
    }

    // ---- kerbs, steps, floors ----------------------------------------------------------------------------------------------------------

    [Test]
    public async Task LowKerbsAndTheBottomStepBecomePaintAndHigherOnesStay() {
        // Three kerbs on flat ground, 0.2, 0.25 and 0.3 m high, and four steps with risers of 0.2 m.
        var prims = new List<Prim> { Box(50, 50, 20.2, 10, 0.5, 0.4), Box(50, 60, 20.25, 10, 0.5, 0.4), Box(50, 70, 20.3, 10, 0.5, 0.4) };
        for (int i = 0; i < 4; ++i) prims.Add(Box(100, 50 + i, 20.2 + 0.2 * i, 6, 1, 0.2 * (i + 1), i == 0 ? Blue : Green));
        using var bake = await BakeAsync(Land(), prims);
        Assert.That(new[] { 50.0, 60, 70 }.Select(y => IsSolidAt(bake, 50, y, 0)), Is.EqualTo(new[] { false, false, true }), "the limit itself is still ground");
        Assert.That(new[] { 50.0, 60 }.Select(y => bake.At(50, y)), Has.All.EqualTo(new SKColor(255, 0, 0)));
        Assert.That(Enumerable.Range(0, 4).Select(i => IsSolidAt(bake, 100, 50 + i, 0)), Is.EqualTo(new[] { false, true, true, true }));
        Assert.That(bake.At(100, 50), Is.EqualTo(new SKColor(0, 0, 255)), "the bottom step is flat paint");
        Assert.That(bake.Vertices.Where(v => v.X > 90).Min(v => v.Z), Is.LessThan(20.13), "the second step's front reaches the ground");
    }

    [Test]
    public async Task TheFloorOfAClosedRoomIsNotPaintedAndTheRoomStaysClosed() {
        List<Prim> House(double x, bool floor, bool open) {
            var walls = new List<Prim> { Box(x, 96, 23, 8.4, 0.4, 2.85), Box(x - 4, 100, 23, 0.4, 7.6, 2.85), Box(x + 4, 100, 23, 0.4, 7.6, 2.85), Box(x, 100, 23.3, 9, 9, 0.3) };
            if (!open) walls.Add(Box(x, 104, 23, 8.4, 0.4, 2.85));
            // The walls end 0.15 m over the ground, on the floor.
            if (floor) walls.Add(Box(x, 100, 20.15, 8.4, 8.4, 0.3, Blue));
            return walls;
        }
        using var closed = await BakeAsync(Land(), House(100, true, false));
        using var bare = await BakeAsync(Land(), House(100, false, false).Append(Box(100, 200, 20.1, 4, 4, 0.2)).ToList());
        Assert.That(closed.At(100, 100), Is.EqualTo(Grass), "hidden, so not painted");
        // Nothing of the inside is made: every line down from above meets the roof alone, and a level one the outer walls alone.
        Assert.That(Hits(closed.Mesh, new Vec3(100, 100, 200), new Vec3(0, 0, -1)), Has.Count.EqualTo(1).And.All.GreaterThan(23));
        Assert.That(Hits(closed.Mesh, new Vec3(80, 100.1, 21.5), new Vec3(1, 0, 0)), Has.Count.EqualTo(2));
        Assert.That(closed.Vertices.Min(v => v.Z), Is.LessThan(20.13), "its walls meet the ground");
        Assert.That(Hits(bare.Mesh, new Vec3(80, 100.1, 21.5), new Vec3(1, 0, 0)), Has.Count.EqualTo(2), "the slab was not what closed it");
        using var open = await BakeAsync(Land(), House(100, true, true));
        Assert.That(open.At(100, 100), Is.EqualTo(new SKColor(0, 0, 255)), "seen through the open side");
        Assert.That(Hits(open.Mesh, new Vec3(80, 100.1, 21.5), new Vec3(1, 0, 0)), Has.Count.EqualTo(4), "its inner walls are there as before");
    }

    [Test]
    public async Task AChairsFootPlateIsPaintedAndItsLegStands() {
        using var bake = await BakeAsync(Land(), [Box(100, 100, 20.05, 1.2, 1.2, 0.05, Blue), Box(100, 100, 20.75, 0.3, 0.3, 0.7), Box(100, 100, 20.85, 1.2, 1.2, 0.1)]);
        Assert.That(bake.At(100.5, 100.5), Is.EqualTo(new SKColor(0, 0, 255)));
        Assert.That(IsSolidAt(bake, 100.45, 100.45, 20.6), Is.True, "the seat");
        Assert.That(bake.Vertices.Min(v => v.Z), Is.LessThan(20.13), "the leg");
        Assert.That(bake.Vertices.Where(v => v.Z < 20.4).Max(v => Math.Abs(v.X - 100)), Is.LessThan(0.5), "no plate round its foot");
    }

    // ---- the ground it lies on ---------------------------------------------------------------------------------------------------------

    /// <summary>Which of the region's columns are painted and which hold an upward surface that is not, for a scene.</summary>
    private static async Task<(GroundPaint Paint, Func<double, double, bool> Painted)> DecideAsync(Terrain terrain, params Prim[] prims) {
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var sources = await StructureBake.EmitAsync(new OBBRenderer(Fixtures.Config("."), cache), terrain, prims, CancellationToken.None);
        var paint = GroundPaint.Of(sources.Triangles, new DrawnGround(terrain.GetBlendedHeight, terrain.WaterHeight, StructureBake.AllNeighbours, null), 8, default, CancellationToken.None);
        return (paint, (x, y) => paint?.Covers(x, y, prims[0].GroupPosition.Value.Z + prims[0].Scale.Z / 2, true) == true);
    }

    [TestCase(1.5)]
    [TestCase(3)]
    [TestCase(6)]
    [TestCase(10)]
    public async Task AFlatSlabOverBumpsAtTheLimitIsAllOneThing(double wave) {
        // The slab's top lies 0.2 or 0.3 m over the ground's mean, and the ground goes 0.12 m up and down under it: a rule by the point alone changes at every bump.
        var terrain = Land((x, y) => Ground + 0.12 * Math.Sin(2 * Math.PI * x / wave) * Math.Cos(2 * Math.PI * y / wave));
        foreach (var (top, expected) in new[] { (20.2, 1.0), (20.3, 0.0) }) {
            // Swells wider than the vote's reach are ground of their own height: over 10 m of them a slab 0.3 m up is partly on the ground (ADR 0097, limits).
            if (wave > 6 && top > 20.25) continue;
            var (paint, painted) = await DecideAsync(terrain, Box(100, 100, top, 24, 24, 0.4));
            int inside = 0, byPoint = 0, all = 0;
            for (double x = 88.625; x < 111.5; x += 0.25)
                for (double y = 88.625; y < 111.5; y += 0.25) { ++all; if (painted(x, y)) ++inside; if (top - terrain.GetBlendedHeight(x, y) <= GroundPaint.Limit) ++byPoint; }
            Assert.That((double)inside / all, Is.EqualTo(expected).Within(0.02), $"{top}: painted share");
            Assert.That((double)byPoint / all, Is.InRange(0.03, 0.97), "the point alone would break it up");
        }
    }

    [Test]
    public async Task ADeepHoleUnderASlabAndAQuayStayStructures() {
        // Ground that drops 2 m under the slab's east half.
        var cliff = Land((x, _) => x < 100 ? Ground : 18);
        var (_, painted) = await DecideAsync(cliff, Box(100, 100, 20.05, 20, 10, 0.2));
        Assert.That((painted(92, 100), painted(98, 100), painted(101.5, 100), painted(108, 100)), Is.EqualTo((true, true, false, false)));
        // A quay 0.1 m out of the water over ground 0.1 m under it, and a path that goes down a beach into the water.
        var beach = Land((x, _) => x < 100 ? 19.9 : Math.Min(19.9 + (x - 100) * 0.1, 22), water: 20);
        var (_, quay) = await DecideAsync(beach, Box(60, 100, 20.1, 30, 10, 0.4));
        Assert.That(quay(60, 100), Is.False, "it stands out of the water");
        var (_, path) = await DecideAsync(Land((x, _) => 19 + Math.Clamp((x - 80) * 0.1, 0, 3), water: 20), Plank(new(80, 100, 19.05f), new(110, 100, 22.05f), 4));
        for (double x = 81; x < 109; x += 0.5) Assert.That(path(x, 100) || !(19.05 + (x - 80) * 0.1 > 20.5), Is.True);
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        using var shore = await BakeAsync(Land((x, _) => 19 + Math.Clamp((x - 80) * 0.1, 0, 3), water: 20), [Plank(new(80, 100, 19.05f), new(110, 100, 22.05f), 4)]);
        Assert.That(shore.Mesh, Is.Null, "no sliver where the path leaves the water");
    }

    [Test]
    public async Task ASurfaceUnderTheTerrainIsNotDrawnAndTheDrawnMeshCounts() {
        using var bake = await BakeAsync(Land((x, _) => x < 100 ? Ground : Ground + 1), [Box(100, 50, 20.1, 20, 6, 0.4)]);
        Assert.That((bake.At(95, 50), bake.At(105, 50)), Is.EqualTo((new SKColor(255, 0, 0), Grass)));
        // The mesh may lie up to 0.25 m over the terrain it stands for; between its vertices it is the mesh that is measured from.
        var terrain = Land((x, y) => Ground + 0.2 * Math.Sin(x * 0.7) * Math.Sin(y * 0.6) + x * 0.05);
        var mesh = TileMesh.ForRegion(terrain, 1024, 1024);
        var ground = new DrawnGround(terrain.GetBlendedHeight, 0, StructureBake.AllNeighbours, null);
        var corners = mesh.Terrain.SelectMany(i => new[] { mesh.Vertices[i].East, mesh.Vertices[i].North, mesh.Vertices[i].Up }).ToArray();
        var bvh = new TriangleBvh(corners, CancellationToken.None);
        var random = new Random(3);
        bool higher = false;
        for (int i = 0; i < 2000; ++i) {
            double x = random.NextDouble() * 255, y = random.NextDouble() * 255, height = terrain.GetBlendedHeight(x, y);
            var hits = new List<(double T, int, double, double, double)>();
            bvh.Hits(new Vec3(x, y, 100), new Vec3(0, 0, -1), 0, 200, hits);
            double shown = 100 - hits.Min(h => h.T);
            Assert.That(ground.Drawn(x, y, out double own, out _), Is.EqualTo(Math.Max(shown, height)).Within(1e-4));
            Assert.That(own, Is.EqualTo(height));
            higher |= shown > height + 0.05;
        }
        Assert.That(higher, Is.True, "the case is there");
    }

    // ---- light ---------------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task PaintIsLitAsThe2DTileLightsItAndCastsNothing() {
        var frame = EnvironmentShadowTests.SunAt(30, 0); // the sun in the east
        var bright = GroundPaintScenes.Entry(Blank, tint: new Color4(0.5f, 0.4f, 0.3f, 1f));
        bright.DefaultTexture.Fullbright = true;
        Prim[] prims = [Box(100, 100, 20.2, 12, 12, 0.4, new Color4(0.6f, 0.4f, 0.2f, 1f)), GroundPaintScenes.Box(130, 100, 20, 6, 6, 0.2, bright), Box(160, 100, 24, 2, 2, 4, Green), Box(157, 100, 20.1, 14, 8, 0.2, new Color4(0.6f, 0.4f, 0.2f, 1f))];
        using var bake = await BakeAsync(Land(), prims, frame);
        using var plain = await BakeAsync(Land(), [Box(20, 20, 40, 1, 1, 1)], frame);
        var look = new EnvironmentLook(frame, SceneLights.None);
        SKColor Lit(SKColor albedo, double shadow) => look.Display.Apply(look.Light.Shade(albedo, new SurfacePoint(100, 100, 20.2, SurfacePoint.Up, false, shadow)));
        Assert.That(bake.At(100, 100), Is.EqualTo(Lit(new SKColor(153, 102, 51), 0)));
        Assert.That(bake.At(130, 100), Is.EqualTo(look.Display.Apply(new SKColor(127, 102, 76))).Or.EqualTo(look.Display.Apply(new SKColor(128, 102, 77))), "full bright: its own colour");
        // West of the slab, where a 0.2 m edge under this sun would throw 0.35 m of shadow.
        for (double x = 93.2; x < 94; x += 0.25) Assert.That(bake.At(x, 100), Is.EqualTo(plain.At(x, 100)), $"no shadow of its own: {x}");
        // The post stands on a painted slab; its shadow falls west over it, as dark as the drape's shadows are.
        Assert.That(bake.At(156, 100), Is.EqualTo(Lit(new SKColor(153, 102, 51), 1)));
        Assert.That(bake.At(163, 100), Is.EqualTo(Lit(new SKColor(153, 102, 51), 0)));
    }

    [Test]
    public async Task APaintedSlabShadesNoProjectorsLightAndAWallStillDoes() {
        var frame = TestFrames.Moonlit(0.15);
        // A projector 6 m up looking straight down (a turned prim's -Z is down already).
        var assets = new SculptRenderTests.Assets();
        Guid image = PbrImage(assets);
        var lamp = Projector(new Vector3(100, 100, 26), image);
        using var none = await BakeAsync(Land(), [Box(20, 20, 40, 1, 1, 1)], frame, assets: assets, lights: [lamp]);
        // Faint, so that the ground under it shows: a shadow of the slab would take the light from both.
        using var slab = await BakeAsync(Land(), [Box(100, 100, 20.24, 6, 6, 0.4, new Color4(1f, 1f, 1f, 0.02f)), Box(20, 20, 40, 1, 1, 1)], frame, assets: assets, lights: [lamp]);
        using var roof = await BakeAsync(Land(), [Box(100, 100, 23, 6, 6, 0.4)], frame, assets: assets, lights: [lamp]);
        Assert.That(roof.At(100, 100).Red, Is.LessThan(none.At(100, 100).Red - 10), "the lamp lights this spot, and a roof stops it");
        Assert.That(Off(slab.At(100, 100), none.At(100, 100)), Is.LessThanOrEqualTo(8));
    }

    private static Guid PbrImage(SculptRenderTests.Assets assets) {
        using var white = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        white.Erase(SKColors.White);
        return assets.Add(PlantFixtures.Codestream(white.EncodeToJ2KLossless())).Id;
    }

    private static PrimLight Projector(Vector3 at, Guid image) => ProjectorTests.ProjectorPrim(at, Quaternion.Identity, new Vector3(1, 1, 1), ExtraParamsLightImageTests.ProjectorBlob(image, fov: 1.5f, focus: 0, ambiance: 0, radius: 20));

    [Test]
    public async Task APathUnderTheWaterIsPaintedIntoTheLitBedAndTheFoggedPicture() {
        var frame = EnvironmentShadowTests.SunAt(60, 0);
        var terrain = Land(water: 24);
        using var bake = await BakeAsync(terrain, [Box(100, 100, 20.1, 20, 4, 0.2, new Color4(0.8f, 0.7f, 0.5f, 1f)), Box(100, 120, 20.1, 20, 4, 0.2, new Color4(0.8f, 0.7f, 0.5f, 0.5f))], frame);
        using var plain = await BakeAsync(terrain, [Box(20, 20, 60, 1, 1, 1)], frame);
        Assert.That(bake.Mesh, Is.Null);
        var look = new EnvironmentLook(frame, SceneLights.None);
        // 4 m of water over the bed the path lies in: the bent sun and both legs through the water, no shadow, then for the drape itself the fog.
        var lit = look.Light.ShadeLinear(new SKColor(204, 178, 127), new SurfacePoint(100, 100, 20.1, SurfacePoint.Up, false, 0, 4));
        Assert.That(Off(bake.Bed(100, 100), look.Display.Apply(WaterFog.Encode(lit, 255))), Is.LessThanOrEqualTo(1));
        Assert.That(Off(bake.At(100, 100), look.Display.Apply(WaterFog.Encode(WaterFog.ShadeLinear(lit, 4, frame), 255))), Is.LessThanOrEqualTo(1));
        var (own, bed) = (bake.Bed(100, 100), plain.Bed(100, 120));
        Assert.That(bake.Bed(100, 120).Red, Is.EqualTo((own.Red + bed.Red) / 2).Within(2), "half and half, in displayed values");
        int index = (1023 - (int)Math.Round(100 * 1023 / 255d)) * 1024 + (int)Math.Round(100 * 1023 / 255d);
        Assert.That((bake.Drape.Water.Depth[index], bake.Drape.Water.Lit[index]), Is.EqualTo((plain.Drape.Water.Depth[index], plain.Drape.Water.Lit[index])), "the water over it is what it was");
        var dark = look.Light.ShadeLinear(new SKColor(204, 178, 127), new SurfacePoint(100, 100, 20.1, SurfacePoint.Up, false, 1, 4));
        Assert.That(bake.Drape.Water.Sun[index], Is.EqualTo(Underwater.SunShare(lit, dark)).Within(1), "the page's caustics move the path's own sunlight");
        Assert.That((bake.At(60, 60), bake.Bed(60, 60)), Is.EqualTo((plain.At(60, 60), plain.Bed(60, 60))));
    }

    [Test]
    public async Task APbrPanelOnTheGroundHasThe2DTilesColour() {
        var assets = new SculptRenderTests.Assets();
        var frame = EnvironmentShadowTests.SunAt(50, 0);
        var material = PbrScene.Material(assets, PbrScene.Json([0.9f, 0.6f, 0.2f, 1f], 0.2f, 0.6f));
        var panel = PbrScene.Panel(100, 100, material, z: 19.6f, scale: new Vector3(10, 10, 1));
        using var bake = await BakeAsync(Land(), [panel], frame, assets: assets, twin: true);
        Assert.That(bake.Mesh, Is.Null);
        Assert.That(bake.At(100, 100), Is.Not.EqualTo(bake.At(60, 60)));
        var look = new EnvironmentLook(frame, SceneLights.None);
        // 2D's pixel has the overhead haze as well; the drape's has only the display step, which this frame's is the identity.
        Assert.That(look.Display.IsIdentity, Is.True);
        Assert.That(Off(look.Haze.Apply(bake.At(100, 100)), bake.Seen(100, 100)), Is.LessThanOrEqualTo(1));
    }

    // ---- shapes, sizes, edges ------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task MeshAndSculptPathsArePaintedWhereTheyAreLowAndSolidWhereTheyRise() {
        var assets = new SculptRenderTests.Assets();
        // A sheet of 24 x 4 cells, flat for its west half and rising to its full height in the east.
        const int cells = 24;
        var points = new List<(int, int, int)>(); var indices = new List<int>();
        for (int iy = 0; iy <= 4; ++iy) for (int ix = 0; ix <= cells; ++ix) points.Add((ix * 65535 / cells, iy * 65535 / 4, Math.Max(0, ix - cells / 2) * 65535 / (cells / 2)));
        for (int iy = 0; iy < 4; ++iy)
            for (int ix = 0; ix < cells; ++ix) { int a = iy * (cells + 1) + ix; indices.AddRange([a, a + 1, a + cells + 2, a, a + cells + 2, a + cells + 1]); }
        var mesh = assets.Add(MeshTestAssets.Asset([MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5])]), 49);
        // 40 m long and 4 m high: 5 cm over the ground, then up 1 in 5.
        var path = MeshRenderTests.MeshPrim(mesh.Id, 0, new Vector3(100, 60, 22.05f), new Vector3(40, 6, 4), entry: StructureBakeTests.Solid(Red));
        // A sculpted plane: red is x, green is y, blue is its height, 0 in the south half and rising in the north one.
        using var map = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        for (int y = 0; y < 64; ++y) for (int x = 0; x < 64; ++x) map.SetPixel(x, y, new SKColor((byte)(x * 255 / 63), (byte)((63 - y) * 255 / 63), (byte)Math.Max(0, (31 - y) * 255 / 31)));
        var sculpt = assets.Add(PlantFixtures.Codestream(map.EncodeToJ2KLossless()));
        var sheet = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(180, 60, 22.05f), new Vector3(6, 40, 4), entry: StructureBakeTests.Solid(Red));
        Fixtures.Set(sheet, "ExtraParams", SculptRenderTests.BuildExtraParams(sculpt.Id, 3));
        using var bake = await BakeAsync(Land(), [path, sheet], cell: "0.25", assets: assets);
        for (double t = -18; t < -1; t += 1) {
            Assert.That((bake.At(100 + t, 60), IsSolidAt(bake, 100 + t, 60, 0)), Is.EqualTo((new SKColor(255, 0, 0), false)), $"the mesh {t}");
            Assert.That((bake.At(180, 60 + t), IsSolidAt(bake, 180, 60 + t, 0)), Is.EqualTo((new SKColor(255, 0, 0), false)), $"the sculpt {t}");
        }
        for (double t = 3; t < 19; t += 1) Assert.That((IsSolidAt(bake, 100 + t, 60, 20), IsSolidAt(bake, 180, 60 + t, 20)), Is.EqualTo((true, true)), $"risen {t}");
    }

    [TestCase("0.5")]
    [TestCase("1")]
    [TestCase("4")]
    public async Task ACoarserCellPaintsTheSameAndOnlyItsStructuresAreCoarser(string cell) {
        Prim[] Scene() => [Box(60, 60, 20.1, 30, 4, 0.2), Box(60, 90, 20.2, 12, 12, 0.4), Box(60, 90, 25, 3, 3, 5, Green), Box(150, 60, 20.4, 12, 12, 0.6, Green)];
        using var fine = await BakeAsync(Land(), Scene(), cell: "0.25");
        using var coarse = await BakeAsync(Land(), Scene(), cell: cell);
        for (double x = 46; x < 75; x += 1) Assert.That(coarse.At(x, 60), Is.EqualTo(new SKColor(255, 0, 0)));
        double size = double.Parse(cell, System.Globalization.CultureInfo.InvariantCulture);
        for (double x = 55; x < 58.4 - 2 * size; x += 0.25) Assert.That(coarse.At(x, 90), Is.EqualTo(fine.At(x, 90)));
        Assert.That(coarse.Vertices.Min(v => v.X), Is.GreaterThan(58.5 - 2 * size - 0.01), "no block of the paths or the slab");
        Assert.That(IsSolidAt(coarse, 150, 60, 20), Is.True, "0.4 m up is a structure at every size");
    }

    [Test]
    public async Task ARegionThatAutoCoarsensPaintsWhatItWouldHavePainted() {
        var limits = StructureLimits.Production with { SurfaceTriangles = 12_000 };
        Prim[] Scene() => [Box(60, 60, 20.1, 30, 4, 0.2), Box(150, 60, 28, 12, 12, 8, Green)];
        using var coarse = await BakeAsync(Land(), Scene(), limits: limits);
        using var fine = await BakeAsync(Land(), Scene());
        Assert.That((coarse.Mesh.Error > 0, fine.Mesh.Error), Is.EqualTo((true, 0d)));
        for (int y = 0; y < 1024; ++y)
            for (int x = 0; x < 512; ++x) if (coarse.Drape.Bitmap.GetPixel(x, y) != fine.Drape.Bitmap.GetPixel(x, y)) Assert.Fail($"{x},{y}");
    }

    /// <summary>The review of ADR 0097, L4: what the decision works with is under auto's budget; past it the region is baked with nothing painted, whatever its voxels.</summary>
    [Test]
    public async Task MoreSurfacesNearTheGroundThanTheBudgetHoldsAreStructuresAsBefore() {
        Assert.That(StructureLimits.Production.PaintNodes, Is.EqualTo(1 << 23));
        Assert.That((long)StructureLimits.Production.PaintNodes * GroundPaint.BytesPerNode + GroundPaint.MostColumnBytes + (long)StructureLimits.Production.EmittedTriangles * StructureLimits.BytesPerSourceTriangle,
            Is.LessThanOrEqualTo(StructureLimits.Production.BudgetBytes));
        // 40 x 16 columns of 0.25 m, one surface on them.
        Prim[] Scene() => [Box(60, 60, 20.1, 10, 4, 0.2)];
        using var fits = await BakeAsync(Land(), Scene(), limits: StructureLimits.Production with { PaintNodes = 640 });
        Assert.That((fits.Mesh, fits.At(60, 60)), Is.EqualTo(((StructureMesh)null, new SKColor(255, 0, 0))));
        using var past = await BakeAsync(Land(), Scene(), limits: StructureLimits.Production with { PaintNodes = 639 });
        Assert.That((past.At(60, 60), IsSolidAt(past, 60, 60, 20), past.Mesh.Error), Is.EqualTo((Grass, true, 0d)), "a slab again, no coarser");
    }

    /// <summary>One scene seen by the regions at (0, 0) and (1, 0), each baked with the other's terrain.</summary>
    private static async Task<(Baked West, Baked East)> PairAsync(Func<double, double, double> land, string cell, params Prim[] prims) {
        var west = Land((x, y) => land(x, y)); var east = Land((x, y) => land(x + 256, y));
        Neighbourhood Hood(Guid own, Terrain terrain, Guid other, Terrain next, int dx) =>
            new Neighbourhood(own, terrain.GetBlendedHeight, terrain.WaterHeight, terrain.TerrainHeightMin).Add(dx, 0, other, next.GetBlendedHeight, next.WaterHeight, next.TerrainHeightMin);
        var a = await BakeAsync(west, prims, cell: cell, neighbours: StructureBake.NeighbourBit(1, 0), hood: Hood(RegionId, west, OtherId, east, 1));
        var b = await BakeAsync(east, prims.Select(p => GroundPaintScenes.Seen(p, -256)).ToArray(), cell: cell, neighbours: StructureBake.NeighbourBit(-1, 0), hood: Hood(OtherId, east, RegionId, west, -1), region: OtherId, x: 1);
        return (a, b);
    }

    [TestCase("0.25")]
    [TestCase("0.5")]
    [TestCase("1")]
    public async Task TwoNeighboursDecideAlikeAndTheirStructuresAndParentsMeet(string cell) {
        // Over the edge: a path; a ramp along it that lifts off as it goes north; a slab on bumps close to the limit; a wall standing on the path.
        var (west, east) = await PairAsync((x, y) => Ground + (y > 140 ? 0.1 * Math.Sin(x * 1.3) * Math.Cos(y) : 0), cell,
            Box(256, 50, 20.1, 40, 6, 0.4), Plank(new(256, 80, 20.05f), new(256, 110, 23.05f), 6), Box(256, 160, 20.24, 20, 20, 0.6), Box(256, 50, 23, 12, 0.6, 3, Green));
        using var _ = west; using var __ = east;
        var rim = StructureTextureTests.RimVertices(west.Mesh, 256);
        Assert.That(rim, Is.Not.Empty);
        Assert.That(StructureTextureTests.RimVertices(east.Mesh, 0), Is.EqualTo(rim), "the same rim, bit for bit");
        Assert.That(rim.Where(v => v.Item1 is > 45 and < 55).Select(v => v.Item1), Has.All.InRange(49.0, 51.0), "of the path only the wall is left");
        var parentWest = StructureBake.BakeParent([new StructureBake.ParentPart(west.Mesh, 256, 0)], 2, CancellationToken.None);
        var parentEast = StructureBake.BakeParent([new StructureBake.ParentPart(east.Mesh, 0, 0)], 2, CancellationToken.None);
        Assert.That(StructureTextureTests.RimVertices(parentEast, 0), Is.EqualTo(StructureTextureTests.RimVertices(parentWest, 512)));
        for (double y = 40; y < 60; y += 0.25) Assert.That(west.At(254.9, y).Red > 200, Is.EqualTo(east.At(0.1, y).Red > 200), $"painted on both sides or neither: {y}");
        for (double y = 82; y < 86; y += 0.25) Assert.That(west.At(255, y).Red > 200, Is.EqualTo(east.At(0, y).Red > 200), $"the ramp: {y}");
    }

    [Test]
    public async Task TheLastMetreOfADrapeShowsTheMeanOfWhatLiesThere() {
        // The drape's last texel is shown from x = 255 to 256 (ADR 0058). A line 0.5 m wide along the edge covers two of the five samples it now stands for.
        var (west, east) = await PairAsync((_, _) => Ground, "0.25", Box(255.62, 100, 20.1, 0.5, 20, 0.2), Box(256, 150, 20.1, 30, 4, 0.2));
        using var _ = west; using var __ = east;
        Assert.That(west.At(255, 100).Red, Is.EqualTo((255 * 2 + Grass.Red * 3) / 5.0).Within(1));
        Assert.That(west.At(254, 100), Is.EqualTo(Grass));
        Assert.That((west.At(255, 150), east.At(0, 150)), Is.EqualTo((new SKColor(255, 0, 0), new SKColor(255, 0, 0))), "a path across the edge is whole on both sides");
    }

    [Test]
    public async Task OverTheVoidAPathGoesOnAsAStructure() {
        using var bake = await BakeAsync(Land(), [Box(256, 100, 20.1, 20, 6, 0.4)], neighbours: 0);
        Assert.That(bake.At(250, 100), Is.EqualTo(new SKColor(255, 0, 0)));
        Assert.That((bake.Vertices.Min(v => v.X), bake.Vertices.Max(v => v.X)), Is.EqualTo((256d, 266d)).Within(0.3), "there is no ground there to paint");
        Assert.That((IsSolidAt(bake, 260, 100, 20), IsSolidAt(bake, 254, 100, 0)), Is.EqualTo((true, false)));
    }

    [Test]
    public async Task APathUnderABridgeStaysOpenAtACoarseCell() {
        using var bake = await BakeAsync(Land(), [Plank(new(100, 60, 20.05f), new(100, 140, 20.05f), 6, colour: Blue), Plank(new(60, 100, 28), new(140, 100, 28), 8), Box(100, 120, 24, 2, 2, 4, Green)], cell: "4");
        Assert.That(Hits(bake.Mesh, new Vec3(100, 100, 200), new Vec3(0, 0, -1)).Min(), Is.GreaterThan(23), "the bridge does not stand on the path under it");
        Assert.That(bake.Vertices.Where(v => v.Y > 112).Min(v => v.Z), Is.LessThan(20.01), "the post does");
        Assert.That(bake.At(100, 85), Is.EqualTo(new SKColor(0, 0, 255)));
    }

    // ---- keys ------------------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task APaintedRegionIsReusedWholeAndBakedAgainWhenItsPathMoves() {
        var folder = Directory.CreateTempSubdirectory("anax-3d-"); var processed = Directory.CreateTempSubdirectory("anax-processed-");
        try {
            using var store = ProcessedRegionStore.TryOpen(processed.FullName, _ => { });
            await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
            var baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false }, store, TimeSpan.FromMinutes(5), drapeSize: 256);
            var output = new RegionTilesetOutput(folder.FullName, 2, 64);
            async Task<TileEntry> Update(params Prim[] prims) {
                output.BeginUpdate();
                var bake = await baker.BakeRegionAsync(RegionId, 0, 0, Land(), prims, StructureBake.AllNeighbours, Vector2.Zero, null, [], output.IsPublishedStructure, output.IsPublishedTerrain, CancellationToken.None);
                using (bake.Drape) output.StageRegion(0, 0, bake.Terrain, bake.Drape?.Bitmap, bake.Structure, CancellationToken.None);
                output.Commit(new HashSet<(int, int)> { (0, 0) }, true, true, null, CancellationToken.None);
                return output.Current[new NodeKey(1, 0, 0)];
            }
            var first = await Update(Box(100, 100, 20.1, 20, 4, 0.2));
            Assert.That(first.Structure, Is.Null, "a region of paths alone has no structure file");
            Assert.That((await Update(Box(100, 100, 20.1, 20, 4, 0.2)), baker.Baked), Is.EqualTo((first, 1)), "reused");
            var moved = await Update(Box(100, 104, 20.1, 20, 4, 0.2));
            Assert.That((moved.Name == first.Name, baker.Baked), Is.EqualTo((false, 2)));
            // Raised off the ground it is a structure over plain ground, both of the same bake.
            var raised = await Update(Box(100, 104, 21.1, 20, 4, 0.2));
            Assert.That((raised.Structure != null, raised.Name != moved.Name, baker.Baked), Is.EqualTo((true, true, 3)));
        }
        finally { folder.Delete(true); processed.Delete(true); }
    }

    [Test]
    public void OnlyARegionThatMayBePaintedGetsANewKey() {
        var terrain = Land();
        bool May(params Prim[] prims) => GroundPaint.May(prims, terrain.GetBlendedHeight, 0, StructureBake.AllNeighbours, null, StructureBake.RegionMargin);
        Assert.That(May(), Is.False);
        Assert.That(May(Box(100, 100, 28, 6, 6, 8)), Is.False, "a tower on the ground: its one upward face is 8 m up");
        Assert.That(May(Box(100, 100, 20.8, 6, 6, 0.8), Box(100, 100, 220, 40, 40, 8)), Is.False);
        Assert.That(May(Box(100, 100, 20.7, 6, 6, 0.7)), Is.True, "0.7 m over ground whose mesh may be drawn 0.25 m high, and paint can go on to 0.5 m");
        Assert.That(May(Box(100, 100, 28, 6, 6, 8, rotation: Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.2f))), Is.True, "a leaning wall's upper side comes down to the ground");
        var sphere = ShapeRenderTests.Prim(PbrScene.Sphere, new Vector3(100, 100, 24), new Vector3(6, 6, 6));
        Assert.That(May(sphere), Is.True, "a round prim's sides are not known from its row");
        var mesh = MeshRenderTests.MeshPrim(Guid.NewGuid(), 0, new Vector3(100, 100, 24), new Vector3(3, 3, 3));
        Assert.That(May(mesh), Is.True, "nor is a mesh");
        Assert.That(May(MeshRenderTests.MeshPrim(Guid.NewGuid(), 0, new Vector3(100, 100, 60), new Vector3(3, 3, 3))), Is.False, "but this one hangs too high whatever it is");
        // Only the low prim's region has the painting's term: any other has the key of its rows, its place and its neighbours alone.
        string Bare(Prim prim) => StructureInputKey.Compute(StructureInputKey.CodeVersion, 3, 4, (x, y) => terrain.GetBlendedHeight(x, y), terrain.WaterHeight, [prim], CancellationToken.None, own => own.RegionId != RegionId,
            w => { w.Int(StructureBake.AllNeighbours); w.Int(0); w.Int(0); });
        foreach (var (prim, painted) in new[] { (Box(100, 100, 28, 6, 6, 8), false), (Box(100, 100, 20.1, 6, 6, 8), true) })
            Assert.That(RegionStructureBaker.StructuresKey(RegionId, 3, 4, terrain, [prim]) == Bare(prim), Is.EqualTo(!painted));
    }
}
