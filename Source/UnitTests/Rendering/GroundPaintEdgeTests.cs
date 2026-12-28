using System;
using System.Collections.Generic;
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

namespace UnitTests.Rendering;

/// <summary>
/// The review of ADR 0097, S1: paving that ends where something stands (a kerb, a wall, a planter, the next step of a stair) meets it, whatever the place of the two on the lattices of the
/// voxels and of the drape's texels, and nothing is painted past the far side of what stands there.
/// </summary>
[TestFixture, Category("Rendering")]
public class GroundPaintEdgeTests {
    private static readonly SKColor Grass = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
    private static readonly Color4 Red = new(1f, 0f, 0f, 1f), Blue = new(0f, 0f, 1f, 1f);
    private static readonly string[] Kinds = ["kerb", "low block", "wall", "thin wall", "planter", "stair", "post", "wall on the edge"];

    /// <summary>One place where paving ends: along <see cref="At"/>'s first coordinate, which grows from the paving into what stands. <see cref="Far"/> is where that ends.</summary>
    private sealed record Site(string Kind, double X, double Y, double Yaw, double Far) {
        internal (double X, double Y) At(double along, double across) => (X + along * Math.Cos(Yaw) - across * Math.Sin(Yaw), Y + along * Math.Sin(Yaw) + across * Math.Cos(Yaw));
    }

    private static (List<Prim> Prims, List<Site> Sites) Scene(int seed, Func<double, double, double> ground, double slope) {
        var random = new Random(seed);
        double R(double a, double b) => a + (b - a) * random.NextDouble();
        var prims = new List<Prim>(); var sites = new List<Site>();
        var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -(float)Math.Atan(slope));
        for (int n = 0; n < 400; ++n) {
            string kind = Kinds[n % Kinds.Length];
            double x = 12 + 12.2 * (n % 20) + R(0, .25), y = 12 + 12.2 * (n / 20) + R(0, .25), paving = R(.05, .24);
            // Two in three along the lattices, the third at any angle.
            var site = new Site(kind, x, y, n % 3 == 0 ? R(0, 2 * Math.PI) : n / Kinds.Length % 4 * Math.PI / 2, 0);
            // A box from one place along to another, 4 m across, its top so high over the ground at its middle; what stands goes down into the ground.
            void Box(double from, double to, double top, Color4 colour, double width = 4, double across = 0, bool lies = false) {
                var (mx, my) = site.At((from + to) / 2, across);
                double thick = lies ? .3 : top + .6;
                if (!lies && kind != "stair") top += 2 * slope; // level, where the paving follows the ground: it stays over the paving to its ends
                var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, (float)site.Yaw);
                prims.Add(GroundPaintScenes.Box(mx, my, ground(mx, my) + top - thick / 2, to - from, width, thick, StructureBakeTests.Solid(colour), lies ? tilt * yaw : yaw));
            }
            double far;
            switch (kind) {
                case "kerb": Box(-3, 0, paving, Red, lies: true); Box(0, far = R(.12, .35), R(.3, .55), Blue); break;
                case "low block": Box(-3, 0, paving, Red, lies: true); Box(0, far = 2, R(.27, 1), Blue); break;
                case "wall": Box(-3, 0, paving, Red, lies: true); Box(0, far = R(.2, .4), 2.5, Blue); break;
                case "thin wall": Box(-3, 0, paving, Red, lies: true); Box(0, far = R(.03, .12), 2.5, Blue); break;
                case "planter":
                    far = 1.5;
                    Box(-3, 0, paving, Red, lies: true); Box(0, .15, .5, Blue); Box(1.35, 1.5, .5, Blue); Box(.15, 1.35, .5, Blue, .15, 1.925); Box(.15, 1.35, .5, Blue, .15, -1.925); Box(.15, 1.35, .4, Blue, 3.7);
                    break;
                case "stair":
                    double rise = R(.13, .24), tread = R(.3, .6);
                    Box(-tread, 0, rise, Red); for (int k = 0; k < 4; ++k) Box(k * tread, (k + 1) * tread, rise * (k + 2), Blue);
                    far = 4 * tread;
                    break;
                case "post": Box(-3, 1.5, paving, Red, lies: true); double side = R(.1, .4); Box(-side / 2, side / 2, 2, Blue, side); far = 1.5; break;
                default: double wall = R(.05, .3); Box(-3, wall, paving, Red, lies: true); Box(0, far = wall, 2.5, Blue); break;
            }
            sites.Add(site with { Far = far });
        }
        return (prims, sites);
    }

    /// <summary>For each kind of place: how many there are, at how many more than 5 cm of bare ground shows where the scene has none, the widest such strip, and the widest strip of paint past the far side.</summary>
    private static async Task<Dictionary<string, (int Places, int Bare, double Widest, double Beyond)>> MeasureAsync(string cell, double slope, int seed) {
        double G(double x, double y) => 22 + slope * x + 0.0625 * (seed % 4);
        var terrain = Fixtures.Terrain((x, y) => G(x, y), 0);
        var (prims, sites) = Scene(seed, G, slope);
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var config = Fixtures.Config(".", 1024);
        config.MapTileInfo.DetailCellSize = cell;
        var baker = new RegionStructureBaker(new OBBRenderer(config, cache) { DrawWaterSurface = false }, null, TimeSpan.FromMinutes(5));
        var bake = await baker.BakeRegionAsync(GroundPaintScenes.West, 0, 0, terrain, prims, StructureBake.AllNeighbours, Vector2.Zero, null, [], _ => false, _ => false, CancellationToken.None);
        using var drape = bake.Drape;
        var mesh = bake.Structure.Mesh;
        var tree = new TriangleBvh([.. mesh.Indices.SelectMany(v => new[] { mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2] })], CancellationToken.None);
        var hits = new List<(double T, int, double, double, double)>();
        bool Hidden(double x, double y) { hits.Clear(); tree.Hits(new Vec3(x, y, 200), new Vec3(0, 0, -1), 0, 200 - G(x, y) - 0.001, hits); return hits.Count > 0; }
        bool Bare(double x, double y) => drape.Bitmap.GetPixel((int)Math.Round(x * 1023 / 255), 1023 - (int)Math.Round(y * 1023 / 255)) == Grass;
        var result = new Dictionary<string, (int, int, double, double)>();
        const double step = 0.01;
        foreach (var site in sites) {
            double bare = 0, beyond = 0;
            foreach (double across in new[] { -.6, 0, .6 }) {
                int open = 0, painted = 0;
                // Up to the last place where the solid hides the ground: past it a wall that came out a little thin leaves the ground behind it bare, which is no strip between two things.
                int since = 0;
                bool met = false;
                for (double q = site.Kind == "stair" ? -.12 : -1; q < site.Far - (site.Kind == "post" ? .13 : 0); q += step) {
                    var (x, y) = site.At(q, across);
                    if (Hidden(x, y)) { open += since; since = 0; met = true; }
                    else if (Bare(x, y)) ++since;
                }
                if (!met) open = since;
                // A texel shows an eighth of a metre each way round its own point, 0.18 m to its corners.
                for (double q = site.Far + .18; q < site.Far + 1.2; q += step) { var (x, y) = site.At(q, across); if (!Bare(x, y) && !Hidden(x, y)) ++painted; }
                bare = Math.Max(bare, open * step); beyond = Math.Max(beyond, painted * step);
            }
            var (places, count, widest, most) = result.GetValueOrDefault(site.Kind);
            result[site.Kind] = (places + 1, count + (bare > 0.05 ? 1 : 0), Math.Max(widest, bare), Math.Max(most, beyond));
        }
        return result;
    }

    [TestCase("0.25", 0, 1)]
    [TestCase("0.25", 0.08, 2)]
    [TestCase("0.5", 0, 3)]
    [TestCase("0.5", 0.08, 4)]
    [TestCase("1", 0, 5)]
    [TestCase("1", 0.08, 6)]
    public async Task PavingMeetsWhatStandsAtItsEdgeAndNothingIsPaintedPastIt(string cell, double slope, int seed) {
        var found = await MeasureAsync(cell, slope, seed);
        foreach (var (kind, (places, bare, widest, beyond)) in found)
            TestContext.Out.WriteLine($"EDGE {cell} slope {slope} {kind,-16} {bare} of {places} bare ({100d * bare / places:0} %), widest {widest:0.00} m, paint past it {beyond:0.00} m");
        TestContext.Out.WriteLine($"EDGE {cell} slope {slope} all: {found.Values.Sum(f => f.Bare)} of {found.Values.Sum(f => f.Places)} bare, widest {found.Values.Max(f => f.Widest):0.00} m, paint past it {found.Values.Max(f => f.Beyond):0.00} m");
        // Of 400 places. The build before had 20 to 39 here.
        Assert.That(found.Values.Sum(f => f.Bare), Is.LessThanOrEqualTo(cell == "1" && slope > 0 ? 8 : 4), "one place in a hundred, two at a slope in voxels of 1 m");
        Assert.That(found.Values.Max(f => f.Beyond), Is.LessThan(0.05), "paint past what stands");
    }

    /// <summary>
    /// A wall thinner than the bake's samples lie apart has a whole top. It was open along most of its length where the top lay in a layer of voxels of its own: the points that make the solid
    /// lie half as far apart as the samples that keep its surface, and only they met the top.
    /// </summary>
    [TestCase("0.25")]
    [TestCase("0.5")]
    public async Task AThinWallsTopIsWholeWhereverItLiesOnTheLattice(string cell) {
        var walls = new List<(double X, double Y, double Top)>(); var prims = new List<Prim>();
        for (int i = 0; i < 200; ++i) {
            var (x, y, top) = (10 + 12 * (i % 20) + 0.013 * i, 12 + 24.0 * (i / 20), 24 + 0.0137 * i);
            walls.Add((x, y, top));
            prims.Add(GroundPaintScenes.Box(x, y, top - 2, 0.06, 6, 4, StructureBakeTests.Solid(Blue)));
        }
        await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
        var config = Fixtures.Config(".", 1024);
        config.MapTileInfo.DetailCellSize = cell;
        var baker = new RegionStructureBaker(new OBBRenderer(config, cache), null, TimeSpan.FromMinutes(5));
        var mesh = (await baker.BakeAsync(GroundPaintScenes.West, 0, 0, Fixtures.Terrain((_, _) => 22), prims, _ => false, CancellationToken.None)).Mesh;
        var tree = new TriangleBvh([.. mesh.Indices.SelectMany(v => new[] { mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2] })], CancellationToken.None);
        // A line steeply down through the top from either side meets a face turned towards it first; through a hole it meets the inside of a side. The two sides of a wall one voxel thick may cross by a few
        // centimetres when they are simplified, each within its tolerance: there the inside of one side lies just before the outside of the other, and nothing is open. The fault above had 1,500 lines with
        // nothing turned towards them within 10 cm.
        int open = 0;
        foreach (var (x, y, top) in walls)
            for (double along = -2.4; along < 2.5; along += 0.2)
                foreach (double lean in new[] { -0.3, 0.3 }) {
                    var down = new Vec3(lean, 0, -1) * (1 / Math.Sqrt(1 + lean * lean));
                    var hits = new List<(double T, int Index, double, double, double)>();
                    tree.Hits(new Vec3(x, y + along, top) - down * 3, down, 0, 6, hits);
                    if (hits.Count == 0) continue; // beside a wall that came out as thin as a sheet
                    double first = hits.Min(h => h.T);
                    if (!hits.Where(h => h.T < first + 0.05).Any(h => FaceOf(mesh, h.Index).Dot(down) < 0)) ++open;
                }
        static Vec3 FaceOf(StructureMesh mesh, int triangle) {
            Vec3 At(int k) { int v = 3 * mesh.Indices[3 * triangle + k]; return new Vec3(mesh.Positions[v], mesh.Positions[v + 1], mesh.Positions[v + 2]); }
            var (a, b) = (At(1) - At(0), At(2) - At(0));
            return new Vec3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }
        TestContext.Out.WriteLine($"TOPS {cell}: {open} of {2 * 200 * 25} lines go through a top");
        Assert.That(open, Is.Zero, "lines through a top");
    }
}
