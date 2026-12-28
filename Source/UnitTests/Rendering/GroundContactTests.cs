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
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// How the 3D tile's structures meet its ground where a surface goes through it: mounds and rocks set into the terrain. What the tile shows is compared with the prims' own triangles over the terrain as drawn.
/// </summary>
[TestFixture, Category("Rendering")]
public class GroundContactTests {
    private static readonly Guid RegionId = GroundPaintScenes.West;

    /// <summary>A round prim by its middle and its full sizes.</summary>
    private static Prim Round(double x, double y, double z, double sizeX, double sizeY, double sizeZ, Guid texture, Quaternion? rotation = null) {
        var prim = ShapeRenderTests.Prim(PbrScene.Sphere, new Vector3((float)x, (float)y, (float)z), new Vector3((float)sizeX, (float)sizeY, (float)sizeZ), rotation, GroundPaintScenes.Entry(texture, 6, 6));
        Fixtures.Set(prim, "RegionId", (Guid?)RegionId);
        return prim;
    }

    private static double Rolling(double x, double y) => 22 + 0.6 * Math.Sin(x / 9) * Math.Cos(y / 11);

    /// <summary>Name, middle, the radius to look within, and the prims.</summary>
    private static List<(string Name, double X, double Y, double Radius, Prim[] Prims)> Scenes(GroundPaintScenes.Pictures p) => [
        ("mound", 50, 50, 22, [Round(50, 50, Rolling(50, 50) - 2, 44, 40, 8, p.Render)]),
        ("low mound", 120, 50, 22, [Round(120, 50, Rolling(120, 50) - 1, 46, 40, 4, p.Render)]),
        ("rock", 50, 110, 5, [Round(50, 110, Rolling(50, 110) + 0.3, 7, 5, 3.6, p.Boards, Quaternion.CreateFromEulers(0.2f, 0.25f, 0.5f))]),
        ("flat rock", 80, 110, 7, [Round(80, 110, Rolling(80, 110) - 0.4, 12, 9, 3, p.Boards, Quaternion.CreateFromEulers(0.05f, 0.08f, 0.9f))]),
        ("ramp", 120, 110, 0, [GroundPaintScenes.Strip(new(106, 110, 22.1f), new(116, 110, 22.1f), 4, 0.2, p.Path), GroundPaintScenes.Strip(new(116, 110, 22.1f), new(130, 110, 25.1f), 4, 0.3, p.Path)]),
    ];

    private static double Land(double x, double y) => y > 90 && x > 100 ? 22 : Rolling(x, y);

    /// <summary>A baked scene with what is drawn of it and what its prims are.</summary>
    private sealed class Scene {
        internal StructureMesh Mesh;
        internal SKBitmap Drape;
        internal TriangleBvh Structure, Source, Ground;
        internal int[] Pages;

        private static double Top(TriangleBvh bvh, double x, double y) {
            if (bvh == null) return double.NegativeInfinity;
            var hits = new List<(double T, int, double, double, double)>();
            bvh.Hits(new Vec3(x, y, 200), new Vec3(0, 0, -1), 0, 400, hits);
            return hits.Count == 0 ? double.NegativeInfinity : 200 - hits.Min(h => h.T);
        }
        internal double Shown(double x, double y) => Top(Structure, x, y);
        internal double True(double x, double y) => Top(Source, x, y);
        internal double Terrain(double x, double y) => Top(Ground, x, y);
    }

    private static double[] Corners(double[] positions, IReadOnlyList<int> indices) => indices.SelectMany(v => new[] { positions[3 * v], positions[3 * v + 1], positions[3 * v + 2] }).ToArray();

    private static async Task<Scene> BakeAsync(GroundPaintScenes.Pictures pictures, List<Prim> prims, string cell = "0.25", Func<double, double, double> land = null) {
        var terrain = GroundPaintScenes.Land(land ?? Land, pictures);
        await using var cache = new TextureCache(pictures.Assets.Read);
        var config = EnvironmentScene.Config();
        config.MapTileInfo.DetailCellSize = cell;
        var renderer = new OBBRenderer(config, cache) { DrawWaterSurface = false };
        var bake = await new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(10)).BakeRegionAsync(RegionId, 0, 0, terrain, prims, StructureBake.AllNeighbours, new Vector2(0, 0),
            EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(42, 30)), [], _ => false, _ => false, CancellationToken.None);
        var sources = await StructureBake.EmitAsync(renderer, terrain, prims, 0.25, StructureLimits.Production, CancellationToken.None);
        var ground = TileMesh.ForRegion(terrain, 1024, 1024);
        var mesh = bake.Structure.Mesh;
        return new Scene {
            Mesh = mesh, Drape = (bake.Drape.Water?.Bed ?? bake.Drape.Bitmap).Copy(), Pages = mesh?.TrianglePages(),
            Structure = mesh == null ? null : new TriangleBvh(Corners(mesh.Positions, mesh.Indices), CancellationToken.None),
            Source = new TriangleBvh(sources.Triangles.SelectMany(t => new[] { t.Ax, t.Ay, t.Az, t.Bx, t.By, t.Bz, t.Cx, t.Cy, t.Cz }).ToArray(), CancellationToken.None),
            Ground = new TriangleBvh(Corners(ground.Vertices.SelectMany(v => new[] { v.East, v.North, v.Up }).ToArray(), ground.Terrain), CancellationToken.None),
        };
    }

    /// <summary>
    /// The contact of a scene, along 360 lines out from its middle. <b>Offset</b>: how much farther out than the prim's own the tile's structure ends, metres; <b>Ragged</b>: that offset's spread (standard deviation);
    /// <b>Step</b>: how high it stands over the ground 5 cm inside its end; <b>Hanging</b>: metres of open rim over the ground.
    /// </summary>
    private readonly record struct Contact(double Offset, double Ragged, double Step, double Hanging);

    private static Contact Measure(Scene scene, double x, double y, double radius) {
        var offsets = new List<double>(); var steps = new List<double>();
        for (int a = 0; a < 360; ++a) {
            double dx = Math.Cos(a * Math.PI / 180), dy = Math.Sin(a * Math.PI / 180);
            double End(Func<double, double, double> height) {
                for (double r = radius; r > 0; r -= 0.05) if (height(x + dx * r, y + dy * r) > scene.Terrain(x + dx * r, y + dy * r) + 0.005) return r;
                return 0;
            }
            double shown = End(scene.Shown), real = End(scene.True), at = Math.Max(0, shown - 0.05);
            offsets.Add(shown - real);
            steps.Add(scene.Shown(x + dx * at, y + dy * at) - scene.Terrain(x + dx * at, y + dy * at));
        }
        double mean = offsets.Average();
        return new Contact(mean, Math.Sqrt(offsets.Average(o => (o - mean) * (o - mean))), steps.Average(), Hanging(scene, x, y, radius));
    }

    private static double Hanging(Scene scene, double x, double y, double radius) {
        var p = scene.Mesh.Positions;
        (double, double, double) At(int v) => (p[3 * v], p[3 * v + 1], p[3 * v + 2]);
        var uses = new Dictionary<((double, double, double), (double, double, double)), int>();
        for (int t = 0; t < scene.Mesh.Indices.Length; t += 3)
            for (int k = 0; k < 3; ++k) {
                var a = At(scene.Mesh.Indices[t + k]); var b = At(scene.Mesh.Indices[t + (k + 1) % 3]);
                var edge = a.CompareTo(b) < 0 ? (a, b) : (b, a);
                uses[edge] = uses.GetValueOrDefault(edge) + 1;
            }
        double length = 0;
        foreach (var (((ax, ay, az), (bx, by, bz)), n) in uses) {
            if (n != 1 || Math.Abs(ax - x) > radius || Math.Abs(ay - y) > radius) continue;
            double l = Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by) + (az - bz) * (az - bz));
            if ((az + bz) / 2 > scene.Terrain((ax + bx) / 2, (ay + by) / 2) + 0.02) length += l;
        }
        return length;
    }

    /// <summary>What a page shows of a scene from a point: the ground with its drape, and the structures, as they are (both are lit in the bake).</summary>
    private static void Draw(Scene scene, (double X, double Y, double Z) eye, (double X, double Y, double Z) target, string file) {
        const int width = 900, height = 600;
        var from = new Vec3(eye.X, eye.Y, eye.Z);
        Vec3 Unit(Vec3 v) => v * (1 / v.Length);
        Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        var forward = Unit(new Vec3(target.X, target.Y, target.Z) - from);
        var right = Unit(Cross(forward, new Vec3(0, 0, 1))); var up = Cross(right, forward);
        var pixels = new SKColor[width * height];
        Parallel.For(0, height, py => {
            var hits = new List<(double T, int Index, double W0, double W1, double W2)>();
            for (int px = 0; px < width; ++px) {
                var ray = Unit(forward + right * ((px + 0.5 - width / 2d) / height * 0.8) + up * ((height / 2d - py - 0.5) / height * 0.8));
                hits.Clear(); scene.Ground.Hits(from, ray, 0, 300, hits);
                double nearest = double.PositiveInfinity;
                var colour = new SKColor(150, 180, 210);
                foreach (var hit in hits) if (hit.T < nearest) {
                    nearest = hit.T;
                    var at = from + ray * hit.T;
                    colour = scene.Drape.GetPixel((int)Math.Clamp(Math.Round(at.X * 1023 / 255), 0, 1023), 1023 - (int)Math.Clamp(Math.Round(at.Y * 1023 / 255), 0, 1023));
                }
                hits.Clear(); scene.Structure?.Hits(from, ray, 0, 300, hits);
                foreach (var hit in hits) if (hit.T < nearest) {
                    nearest = hit.T;
                    int rgb = scene.Mesh.ColourAt(hit.Index, scene.Pages[hit.Index], hit.W0, hit.W1, hit.W2);
                    colour = new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                }
                pixels[py * width + px] = colour.WithAlpha(255);
            }
        });
        using var bitmap = new SKBitmap(width, height) { Pixels = pixels };
        using var png = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(file, png.ToArray());
    }

    /// <summary>
    /// Mounds and rocks set into rolling ground come out of it: nothing of them ends over the ground, and no strip of them is painted flat with the rest standing over it as an edge. The limits lie between this build's figures and
    /// those of the build before (hanging 7.4 and 30.6 m for the rocks; the mounds' step 0.24 and 0.25 m, the low one's solid 1.7 m too small).
    /// </summary>
    [Test]
    public async Task WhatIsSetIntoTheGroundComesOutOfItWithoutAGapOrAnEdge() {
        var pictures = new GroundPaintScenes.Pictures();
        var scenes = Scenes(pictures).Where(s => s.Radius > 0).ToList();
        var scene = await BakeAsync(pictures, scenes.SelectMany(s => s.Prims).ToList());
        foreach (var (name, x, y, radius, _) in scenes) {
            var contact = Measure(scene, x, y, radius + 3);
            Assert.That(contact.Hanging, Is.Zero, $"{name}: open rim over the ground");
            Assert.That(contact.Offset, Is.InRange(-0.4, 0.9), $"{name}: where it comes out");
            if (name.EndsWith("mound")) Assert.That(contact.Step, Is.LessThan(0.16), $"{name}: the edge it comes out with");
        }
    }

    /// <summary>A hillside that rises eastwards, a little uneven.</summary>
    private static Func<double, double, double> Hillside(double slope) => (x, y) => 22 + slope * x + 0.4 * Math.Sin(x / 5) * Math.Cos(y / 7);

    /// <summary>What stands in a hillside: a rock, an outcrop that lies along the slope and comes out of it at a shallow angle, and a hut dug into it.</summary>
    private static List<(string Name, double X, double Y, double Radius, Prim[] Prims)> HillsideScenes(GroundPaintScenes.Pictures p, double slope) {
        var land = Hillside(slope);
        var along = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -(float)Math.Atan(slope));
        return [
            ("hill rock", 60, 50, 5, [Round(60, 50, land(60, 50) + 0.3, 7, 5, 3.6, p.Boards, Quaternion.CreateFromEulers(0.2f, 0.25f, 0.5f))]),
            ("hill outcrop", 60, 90, 9, [Round(60, 90, land(60, 90) - 0.5, 16, 14, 4, p.Render, along)]),
            ("hill hut", 60, 130, 5, [GroundPaintScenes.Box(60, 130, land(60, 130) + 1, 5, 6, 6, GroundPaintScenes.Entry(p.Paving, 2, 2))]),
        ];
    }

    /// <summary>On a steep hillside, 35 and 56 degrees, next to nothing ends over the ground either: up to 1.2 m of rim in all is left at one rock, where the build before had 0.5 to 38 m at each thing, and a leaking solid shows as tens of metres.</summary>
    [TestCase(0.7)]
    [TestCase(1.5)]
    public async Task WhatIsSetIntoASteepHillsideHasNoGapUnderIt(double slope) {
        var pictures = new GroundPaintScenes.Pictures();
        var scenes = HillsideScenes(pictures, slope);
        var scene = await BakeAsync(pictures, scenes.SelectMany(s => s.Prims).ToList(), land: Hillside(slope));
        string target = System.Environment.GetEnvironmentVariable("ANAX_CONTACT");
        var hanging = new List<string>();
        foreach (var (name, x, y, radius, _) in scenes) {
            var c = Measure(scene, x, y, radius + 3);
            TestContext.Out.WriteLine($"slope {slope} {name}: offset {c.Offset:0.00}, ragged {c.Ragged:0.00}, step {c.Step:0.000}, hanging {c.Hanging:0.0} m");
            if (c.Hanging > 1.5) hanging.Add($"{name} {c.Hanging:0.0} m");
            double z = Hillside(slope)(x, y), away = radius * 1.5 + 4;
            if (!string.IsNullOrEmpty(target)) {
                Directory.CreateDirectory(target);
                Draw(scene, (x - away, y - away * 0.6, z + away * 0.4), (x, y, z), Path.Combine(target, $"{name.Replace(' ', '-')}-{slope}.png"));
            }
        }
        Assert.That(hanging, Is.Empty, "open rims over the ground");
    }

    /// <summary>A roof of turf spans a pit 7 m deep and lies 4 cm over the land round it, as over a house dug into a hill: it is painted on the land and solid over the pit, and nowhere between the two is it missing.</summary>
    [Test]
    public async Task ARoofOverAPitHasNoHolesWhereItMeetsTheLand() {
        var pictures = new GroundPaintScenes.Pictures();
        static double Pit(double x, double y) => (x - 60) * (x - 60) + (y - 60) * (y - 60) < 49 ? 22 : 29;
        var scene = await BakeAsync(pictures, [GroundPaintScenes.Strip(new(45, 60, 29.04f), new(75, 60, 29.04f), 30, 0.2, pictures.Path)], land: Pit);
        int over = 0, holes = 0;
        for (double y = 48.06; y < 72; y += 0.125)
            for (double x = 48.06; x < 72; x += 0.125) {
                if (scene.True(x, y) - scene.Terrain(x, y) < 0.3) continue;
                ++over;
                if (scene.Shown(x, y) < scene.True(x, y) - 0.4) ++holes;
            }
        TestContext.Out.WriteLine($"roof over the pit: {holes} holes at {over} points");
        Assert.That(over, Is.GreaterThan(5000));
        Assert.That(holes, Is.Zero);
    }

    /// <summary>Prints the contact of every scene and, into the folder <c>ANAX_CONTACT</c> names, draws them.</summary>
    [Test, Explicit("writes pictures for a comparison")]
    public async Task WriteTheContacts() {
        string target = System.Environment.GetEnvironmentVariable("ANAX_CONTACT"), cell = System.Environment.GetEnvironmentVariable("ANAX_CONTACT_CELL") ?? "0.25";
        if (string.IsNullOrEmpty(target)) Assert.Ignore("ANAX_CONTACT names no folder.");
        Directory.CreateDirectory(target);
        var pictures = new GroundPaintScenes.Pictures();
        var scenes = Scenes(pictures);
        var scene = await BakeAsync(pictures, scenes.SelectMany(s => s.Prims).ToList(), cell);
        TestContext.Out.WriteLine($"{scene.Mesh.TriangleCount} triangles, {scene.Mesh.Pages.Sum(p => (long)p.Width * p.Height)} texels, {Glb.WriteStructure(scene.Mesh).Length} bytes");
        foreach (var (name, x, y, radius, _) in scenes) {
            if (radius > 0) {
                var c = Measure(scene, x, y, radius + 3);
                TestContext.Out.WriteLine($"{name}: offset {c.Offset:0.00}, ragged {c.Ragged:0.00}, step {c.Step:0.000}, hanging {c.Hanging:0.0} m");
            }
            double away = radius > 0 ? radius * 1.5 + 4 : 14;
            Draw(scene, (x - away * 0.5, y - away, 22 + away * 0.6), (x, y, 22), Path.Combine(target, name.Replace(' ', '-') + ".png"));
        }
    }
}
