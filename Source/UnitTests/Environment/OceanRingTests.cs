using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Eep;

/// <summary>
/// ADR 0051, pure: the far tile's periodic lattice and its seamless repetition, its mean against the void ocean's, the ring's membership and the
/// crossfade weights, and the ring tiles' seams (coast-side continuity is <c>OceanRingRenderTests</c>', with a real region render).
/// </summary>
[TestFixture]
public class OceanRingTests {
    private static readonly EnvironmentFrame Frame = EnvironmentFrame.Default;

    // ---- the periodic lattice

    [Test]
    public void ThePeriodicLatticeHasWholePeriodsPer256MetresAndStaysCloseToTheViewers() {
        var p = WaveLattice.Periodic;
        foreach (double scale in new[] { p.BigX, p.BigY, p.SmallX, p.SmallY, p.MediumX, p.MediumY }) {
            double periods = scale * 256;
            Assert.That(periods, Is.EqualTo(Math.Round(periods)).Within(1e-12));
        }
        Assert.That(p.SmallY / p.SmallX, Is.EqualTo(2)); Assert.That(p.MediumY / p.MediumX, Is.EqualTo(2));
        foreach (double omega in new[] { p.WarpX, p.WarpY }) {
            double cycles = omega * 256 / (2 * Math.PI);
            Assert.That(cycles, Is.EqualTo(Math.Round(cycles)).Within(1e-12));
        }
        // Each choice is the nearest whole number (the medium layer the nearest that keeps its 1 : 2 aspect).
        Assert.That(WaveLattice.BigPeriods, Is.EqualTo((int)Math.Round(0.04 * 256)));
        Assert.That(WaveLattice.SmallPeriodsX, Is.EqualTo((int)Math.Round(0.45 * 256)));
        Assert.That(WaveLattice.MediumPeriodsX, Is.EqualTo((int)Math.Round(0.1 * 256)));
        Assert.That(WaveLattice.WarpCyclesX, Is.EqualTo((int)Math.Round(0.08 * 256 / (2 * Math.PI))));
        Assert.That(WaveLattice.WarpCyclesY, Is.EqualTo((int)Math.Round(0.02 * 256 / (2 * Math.PI))));
        var v = WaveLattice.Viewer;
        double layers = new[] { (p.BigX, v.BigX), (p.SmallX, v.SmallX), (p.SmallY, v.SmallY), (p.MediumX, v.MediumX), (p.MediumY, v.MediumY) }
            .Max(pair => Math.Abs(pair.Item1 - pair.Item2) / pair.Item2);
        TestContext.Out.WriteLine($"largest layer scale error {layers:P2}; warp x {(p.WarpX - v.WarpX) / v.WarpX:P2}, warp y {(p.WarpY - v.WarpY) / v.WarpY:P2}");
        Assert.That(layers, Is.EqualTo(0.24 / 10.24).Within(1e-12), "the 25 m layer's 25.6 m is the largest layer error, 2.34 %");
        Assert.That(p.MaxRelativeDifference(v), Is.EqualTo((2 * Math.PI / 256 - 0.02) / 0.02).Within(1e-12), "the warp's north term, +22.7 %");
        // The viewer's lattice is the surface's default and unchanged.
        Assert.That(v.Warp(10, 3), Is.EqualTo(WaterSurface.WarpedPosition(10, 3)));
    }

    [Test]
    public void ThePeriodicSurfaceRepeatsEvery256MetresInBothAxes() {
        var surface = new WaterSurface(Frame, WaterTestMaps.Ripples(), null, WaveLattice.Periodic);
        var viewer = new WaterSurface(Frame, WaterTestMaps.Ripples());
        double worst = 0, viewerWorst = 0;
        var random = new Random(5);
        for (int k = 0; k < 400; ++k) {
            double x = random.NextDouble() * 256, y = random.NextDouble() * 256;
            foreach (var (dx, dy) in new[] { (256.0, 0.0), (0.0, 256.0), (-512.0, 768.0) }) {
                var a = surface.Normals(x, y); var b = surface.Normals(x + dx, y + dy);
                worst = Math.Max(worst, Math.Max((a.W1 - b.W1).Length, Math.Max((a.W2 - b.W2).Length, (a.W3 - b.W3).Length)));
                var c = viewer.Normals(x, y); var d = viewer.Normals(x + dx, y + dy);
                viewerWorst = Math.Max(viewerWorst, (c.W1 - d.W1).Length);
            }
        }
        Assert.That(worst, Is.LessThan(1e-6));
        Assert.That(viewerWorst, Is.GreaterThan(0.05), "the viewer's lattice does not repeat (the test can tell)");
    }

    // Mean absolute step (levels, summed over channels / 3) between two columns or rows of a P x P tile.
    private static double ColumnStep(SKColor[] a, SKColor[] b, int p, int columnA, int columnB) {
        double sum = 0;
        for (int y = 0; y < p; ++y) sum += Diff(a[y * p + columnA], b[y * p + columnB]);
        return sum / p;
    }
    private static double RowStep(SKColor[] a, SKColor[] b, int p, int rowA, int rowB) {
        double sum = 0;
        for (int x = 0; x < p; ++x) sum += Diff(a[rowA * p + x], b[rowB * p + x]);
        return sum / p;
    }
    private static double Diff(SKColor a, SKColor b) => (Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue)) / 3.0;

    // The correlation of the brightness of two columns: neighbouring columns of one continuous picture correlate (the waves are wider than a
    // pixel); columns of unrelated pictures do not. The glints make the plain step noisy, the correlation tells a seam from a continuation.
    private static double ColumnCorrelation(SKColor[] a, SKColor[] b, int p, int columnA, int columnB) {
        double Lum(SKColor c) => c.Red + c.Green + c.Blue;
        double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        for (int y = 0; y < p; ++y) {
            double u = Lum(a[y * p + columnA]), v = Lum(b[y * p + columnB]);
            sa += u; sb += v; saa += u * u; sbb += v * v; sab += u * v;
        }
        double cov = sab / p - sa / p * (sb / p), va = saa / p - sa * sa / p / p, vb = sbb / p - sb * sb / p / p;
        return cov / Math.Sqrt(Math.Max(va * vb, 1e-12));
    }
    private static (double Min, double Max) InteriorCorrelation(SKColor[] t, int p) {
        var values = Enumerable.Range(0, p - 1).Select(k => ColumnCorrelation(t, t, p, k, k + 1)).ToArray();
        return (values.Min(), values.Max());
    }
    private static SKColor[] Transpose(SKColor[] t, int p) {
        var r = new SKColor[t.Length];
        for (int y = 0; y < p; ++y) for (int x = 0; x < p; ++x) r[x * p + y] = t[y * p + x];
        return r;
    }

    // The range of the interior neighbours' steps of a tile, columns and rows.
    private static (double Min, double Max, double Mean) Interior(SKColor[] t, int p) {
        var steps = new List<double>();
        for (int k = 0; k + 1 < p; ++k) { steps.Add(ColumnStep(t, t, p, k, k + 1)); steps.Add(RowStep(t, t, p, k, k + 1)); }
        return (steps.Min(), steps.Max(), steps.Average());
    }

    [TestCase(512)]
    [TestCase(1024)]
    public void TheFarTileIsSeamlessWhenTiledInBothAxes(int p) {
        var far = OceanTiles.Far(Frame, WaterTestMaps.Ripples(), null, p);
        var interior = Interior(far, p);
        double east = ColumnStep(far, far, p, p - 1, 0), north = RowStep(far, far, p, p - 1, 0);
        TestContext.Out.WriteLine($"{p} px: interior steps {interior.Min:F3}..{interior.Max:F3} (mean {interior.Mean:F3}); wrap east {east:F3}, north {north:F3}");
        Assert.That(east, Is.InRange(interior.Min, interior.Max));
        Assert.That(north, Is.InRange(interior.Min, interior.Max));
        // The 2 x 2 tiling, assembled: its middle column and row pairs are interior pairs of the larger picture like any other.
        int q = 2 * p;
        var tiled = new SKColor[q * q];
        for (int y = 0; y < q; ++y) for (int x = 0; x < q; ++x) tiled[y * q + x] = far[(y % p) * p + x % p];
        var big = Interior(tiled, q);
        Assert.That(ColumnStep(tiled, tiled, q, p - 1, p), Is.InRange(big.Min, big.Max));
        Assert.That(RowStep(tiled, tiled, q, p - 1, p), Is.InRange(big.Min, big.Max));
        // The same water on the viewer's lattice would show a seam: its wrap steps are well above the interior mean.
        var surface = new WaterSurface(Frame, WaterTestMaps.Ripples());
        var haze = new Haze(Frame); var refracted = VoidOcean.Refracted(Frame);
        double size = 256.0 / p; int n = WaterSurfacePass.SamplesPerAxis(size);
        var plain = new SKColor[p * p];
        for (int y = 0; y < p; ++y)
            for (int x = 0; x < p; ++x) {
                var m = WaterSurfacePass.FootprintMean(surface, x * size, (p - 1 - y) * size, size, x, p - 1 - y, n, refracted, 1);
                plain[y * p + x] = haze.Apply(new SKColor(WaterSurface.Encode(m.X), WaterSurface.Encode(m.Y), WaterSurface.Encode(m.Z)));
            }
        // The seam test proper: the wrapped columns (and rows) correlate like interior neighbours; on the viewer's lattice they would not.
        var correlation = InteriorCorrelation(far, p);
        var transposed = Transpose(far, p);
        var rowCorrelation = InteriorCorrelation(transposed, p);
        double wrapEast = ColumnCorrelation(far, far, p, p - 1, 0), wrapNorth = ColumnCorrelation(transposed, transposed, p, p - 1, 0);
        double plainEast = ColumnCorrelation(plain, plain, p, p - 1, 0), plainNorth = ColumnCorrelation(Transpose(plain, p), Transpose(plain, p), p, p - 1, 0);
        TestContext.Out.WriteLine($"correlation: interior columns {correlation.Min:F3}..{correlation.Max:F3}, rows {rowCorrelation.Min:F3}..{rowCorrelation.Max:F3}; "
            + $"wrap east {wrapEast:F3}, north {wrapNorth:F3}; viewer lattice wrap east {plainEast:F3}, north {plainNorth:F3}");
        Assert.That(wrapEast, Is.InRange(correlation.Min, correlation.Max));
        Assert.That(wrapNorth, Is.InRange(rowCorrelation.Min, rowCorrelation.Max));
        Assert.That(plainNorth, Is.LessThan(rowCorrelation.Min), "the viewer's lattice would show a seam (north; east its scales nearly repeat)");
        // At one sample per pixel (1024 px per region and up) there is no jitter, so the tiling is exactly the continuous picture of the periodic
        // field: the pixels just east and north of the tile, computed at their own positions, are the tile's first column and row.
        if (n == 1) {
            var periodic = new WaterSurface(Frame, WaterTestMaps.Ripples(), null, WaveLattice.Periodic);
            int worst = 0;
            for (int k = 0; k < p; k += 7) {
                long row = p - 1 - k;
                var beyondEast = OceanTiles.Pixel(periodic, haze, refracted, size, n, p * size, row * size, p, row);
                var beyondNorth = OceanTiles.Pixel(periodic, haze, refracted, size, n, k * size, p * size, k, p);
                worst = Math.Max(worst, (int)Math.Max(Diff(beyondEast, far[k * p]) * 3, Diff(beyondNorth, far[(p - 1) * p + k]) * 3));
            }
            Assert.That(worst, Is.LessThanOrEqualTo(1), "the continuation equals the wrap within a level");
        }
    }

    [TestCase(512)]
    [TestCase(1024)]
    public void TheFarTilesMeanIsTheVoidOceansWithinALevel(int p) {
        foreach (var map in new[] { WaterTestMaps.Ripples(), WaterNormalMap.Grey }) {
            var far = OceanTiles.Far(Frame, map, null, p);
            var mean = OceanTiles.Mean(far);
            var (voidMean, error) = VoidOcean.MeanPixel(new WaterSurface(Frame, map), new Haze(Frame), VoidOcean.Refracted(Frame), p);
            var color = VoidOcean.Color(Frame, map, pixelScale: p);
            TestContext.Out.WriteLine($"{p} px {(map.IsGrey ? "grey" : "ripples")}: far tile mean {mean}, void ocean mean {voidMean} (+-{error}), colour {color}");
            Assert.That(Math.Abs(mean.X - voidMean.X), Is.LessThanOrEqualTo(1.0));
            Assert.That(Math.Abs(mean.Y - voidMean.Y), Is.LessThanOrEqualTo(1.0));
            Assert.That(Math.Abs(mean.Z - voidMean.Z), Is.LessThanOrEqualTo(1.0));
        }
        // Cached and deterministic.
        Assert.That(OceanTiles.Far(Frame, WaterTestMaps.Ripples(), null, p), Is.EqualTo(OceanTiles.Far(Frame, WaterTestMaps.Ripples(), null, p)));
    }

    // ---- membership

    [Test]
    public void TheRingIsTheEmptyPositionsNextToARegionDiagonalsIncluded() {
        Assert.That(OceanRing.Radius, Is.EqualTo(1));
        var one = OceanRing.Positions(new[] { (5, 5) });
        Assert.That(one, Is.EquivalentTo(new[] { (4, 4), (5, 4), (6, 4), (4, 5), (6, 5), (4, 6), (5, 6), (6, 6) }));
        // A 2 x 2 block: 12 around it, none inside.
        var block = new[] { (10, 10), (11, 10), (10, 11), (11, 11) };
        var ring = OceanRing.Positions(block);
        Assert.That(ring, Has.Count.EqualTo(12));
        Assert.That(ring.Intersect(block), Is.Empty);
        // A hole between regions is ring; a position two tiles from every region is not.
        var gap = OceanRing.Positions(new[] { (0, 5), (2, 5) });
        Assert.That(gap, Does.Contain((1, 5)));
        Assert.That(OceanRing.Positions(new[] { (0, 5), (3, 5) }), Does.Not.Contain((5, 5)));
        Assert.That(OceanRing.Positions(new[] { (20, 20) }), Does.Not.Contain((22, 20)));
        // The edges of the world: nothing below 0 or above the largest coordinate.
        Assert.That(OceanRing.Positions(new[] { (0, 0) }), Is.EquivalentTo(new[] { (1, 0), (0, 1), (1, 1) }));
        int max = OceanRing.MaxCoordinate;
        Assert.That(OceanRing.Positions(new[] { (max, max) }), Is.EquivalentTo(new[] { (max - 1, max), (max, max - 1), (max - 1, max - 1) }));
        Assert.That(OceanRing.Positions(new[] { (0, max) }), Has.Count.EqualTo(3));
        // The count is the positions within one tile of a region minus the regions, for any arrangement; never a region position.
        var random = new Random(11);
        var regions = Enumerable.Range(0, 40).Select(_ => (random.Next(0, 12), random.Next(0, 12))).ToHashSet();
        var all = OceanRing.Positions(regions);
        var expected = regions.SelectMany(OceanRing.Around).ToHashSet(); expected.ExceptWith(regions);
        Assert.That(all, Is.EquivalentTo(expected));
        Assert.That(all.Overlaps(regions), Is.False);
        // What a change of occupancy can touch: the position and its neighbours.
        Assert.That(OceanRing.Affected(new[] { (5, 5) }), Has.Count.EqualTo(9));
        Assert.That(OceanRing.Affected(new[] { (0, 0) }), Has.Count.EqualTo(4));
    }

    // ---- weights

    [Test]
    public void TheWeightIsASmoothMonotoneStepFromTheCoastToTheRingsOuterEdge() {
        Assert.That(OceanRing.Weight(0), Is.EqualTo(0));
        Assert.That(OceanRing.Weight(-3), Is.EqualTo(0));
        Assert.That(OceanRing.Weight(256), Is.EqualTo(1));
        Assert.That(OceanRing.Weight(1000), Is.EqualTo(1));
        Assert.That(OceanRing.Weight(128), Is.EqualTo(0.5).Within(1e-12));
        double last = -1;
        for (double d = 0; d <= 300; d += 0.25) { double w = OceanRing.Weight(d); Assert.That(w, Is.GreaterThanOrEqualTo(last)); last = w; }
        // Smooth at both ends: the slope vanishes.
        Assert.That(OceanRing.Weight(1) / 1, Is.LessThan(0.0001));
        Assert.That((1 - OceanRing.Weight(255)) / 1, Is.LessThan(0.0001));
    }

    [Test]
    public void RingWeightsFollowTheNearestRegionWhicheverTileComputesThem() {
        const int p = 64;
        var regions = new HashSet<(int, int)> { (10, 10), (13, 10), (12, 12) };
        // Only neighbours can be nearer than 256 m: the weights from the neighbours alone equal those from every region.
        foreach (var tile in OceanRing.Positions(regions)) {
            var near = OceanRing.Neighbours(tile, regions);
            Assert.That(OceanRing.Weights(p, tile, near), Is.EqualTo(OceanRing.Weights(p, tile, regions.ToArray())), tile.ToString());
            // Order-independent.
            Assert.That(OceanRing.Weights(p, tile, near.Reverse().ToArray()), Is.EqualTo(OceanRing.Weights(p, tile, near)));
        }
        // Symmetric: a region to the west and one to the east give mirrored weights; one to the south and one to the north likewise.
        var east = OceanRing.Weights(p, (11, 10), new[] { (10, 10) });
        var west = OceanRing.Weights(p, (9, 10), new[] { (10, 10) });
        var north = OceanRing.Weights(p, (10, 11), new[] { (10, 10) });
        var south = OceanRing.Weights(p, (10, 9), new[] { (10, 10) });
        for (int y = 0; y < p; ++y)
            for (int x = 0; x < p; ++x) {
                Assert.That(east[y * p + x], Is.EqualTo(west[y * p + (p - 1 - x)]).Within(1e-12));
                Assert.That(north[y * p + x], Is.EqualTo(south[(p - 1 - y) * p + x]).Within(1e-12));
            }
        // Near 0 at the coast, near 1 at the outer edge, rising across the tile.
        Assert.That(east[5 * p], Is.LessThan(0.001));
        Assert.That(east[5 * p + p - 1], Is.GreaterThan(0.999));
        // Two ring tiles that share an edge between two regions (11, 10 and 12, 10): continuous across it, 1 at the midline where both are 256 m.
        var a = OceanRing.Weights(p, (11, 10), OceanRing.Neighbours((11, 10), regions));
        var b = OceanRing.Weights(p, (12, 10), OceanRing.Neighbours((12, 10), regions));
        for (int y = 0; y < p; ++y) Assert.That(Math.Abs(a[y * p + p - 1] - b[y * p]), Is.LessThan(0.02));
        // A diagonal tile reaches 1 beyond 256 m of the region's corner.
        var corner = OceanRing.Weights(p, (11, 11), new[] { (10, 10) });
        Assert.That(corner[0 * p + p - 1], Is.EqualTo(1), "the far corner");
        Assert.That(corner[(p - 1) * p + 0], Is.LessThan(0.001), "the corner touching the region");
    }

    // ---- ring tiles

    [Test]
    public void ARingTileIsDeterministicAndMeetsTheFarTileAtItsOuterEdge() {
        const int p = 512;
        var map = WaterTestMaps.Ripples();
        var far = OceanTiles.Far(Frame, map, null, p);
        var regions = new HashSet<(int, int)> { (1000, 1000), (1003, 1000) };
        var tile = (1001, 1000);
        var near = OceanRing.Neighbours(tile, regions);
        var ring = OceanTiles.Ring(Frame, map, null, p, tile, near, far);
        Assert.That(OceanTiles.Ring(Frame, map, null, p, tile, near.Reverse().ToArray(), far), Is.EqualTo(ring), "the same in any order");
        var interior = Interior(ring, p);
        var farInterior = Interior(far, p);
        // North and south of the ring tile (1001, 1001 and 1001, 999) are ring tiles too; its outer edge here is shared with ring tile (1002, 1000),
        // whose outer side is the far tile. The clean check: a ring tile whose east neighbour is a far position.
        var lone = new HashSet<(int, int)> { (1000, 1000) };
        var eastRing = OceanTiles.Ring(Frame, map, null, p, (1001, 1000), OceanRing.Neighbours((1001, 1000), lone), far);
        double seam = ColumnStep(eastRing, far, p, p - 1, 0);
        var eastInterior = Interior(eastRing, p);
        TestContext.Out.WriteLine($"outer-edge seam {seam:F3}; ring interior {eastInterior.Min:F3}..{eastInterior.Max:F3}; far interior {farInterior.Min:F3}..{farInterior.Max:F3}");
        Assert.That(seam, Is.InRange(Math.Min(eastInterior.Min, farInterior.Min), Math.Max(eastInterior.Max, farInterior.Max)));
        // And it continues the far tile's picture, as interior neighbours do (the step alone is noisy with glints).
        var ringCorrelation = InteriorCorrelation(eastRing, p);
        var farCorrelation = InteriorCorrelation(far, p);
        double seamCorrelation = ColumnCorrelation(eastRing, far, p, p - 1, 0);
        TestContext.Out.WriteLine($"outer-edge correlation {seamCorrelation:F3}; ring {ringCorrelation.Min:F3}..{ringCorrelation.Max:F3}, far {farCorrelation.Min:F3}..{farCorrelation.Max:F3}");
        Assert.That(seamCorrelation, Is.InRange(Math.Min(ringCorrelation.Min, farCorrelation.Min), Math.Max(ringCorrelation.Max, farCorrelation.Max)));
        // The diagonal ring tile's far corner is exactly the far tile; north of it lies a far position.
        var diagonal = OceanTiles.Ring(Frame, map, null, p, (1001, 1001), OceanRing.Neighbours((1001, 1001), lone), far);
        Assert.That(diagonal[0 * p + p - 1], Is.EqualTo(far[0 * p + p - 1]));
        double top = RowStep(far, diagonal, p, p - 1, 0);
        var diagonalInterior = Interior(diagonal, p);
        Assert.That(top, Is.InRange(Math.Min(diagonalInterior.Min, farInterior.Min), Math.Max(diagonalInterior.Max, farInterior.Max)));
        // Between the two ring tiles of two regions three apart (1001 and 1002): continuous across their shared edge.
        var other = OceanTiles.Ring(Frame, map, null, p, (1002, 1000), OceanRing.Neighbours((1002, 1000), regions), far);
        double shared = ColumnStep(ring, other, p, p - 1, 0);
        TestContext.Out.WriteLine($"shared edge between ring tiles {shared:F3}; interior {interior.Min:F3}..{interior.Max:F3}");
        Assert.That(shared, Is.InRange(Math.Min(interior.Min, farInterior.Min), Math.Max(interior.Max, farInterior.Max)));
        double sharedCorrelation = ColumnCorrelation(ring, other, p, p - 1, 0);
        var ringPairCorrelation = InteriorCorrelation(ring, p);
        Assert.That(sharedCorrelation, Is.InRange(Math.Min(ringPairCorrelation.Min, farCorrelation.Min), Math.Max(ringPairCorrelation.Max, farCorrelation.Max)));
        // A ring tile is not the far tile near the coast (the real waves) but is a blend of the two elsewhere.
        Assert.That(ring.Take(p).SequenceEqual(far.Take(p)), Is.False);
    }

    // ---- golden vectors for the page's JavaScript mirror (ADR 0076): the coast fade the page computes per pixel

    private static string GoldenPath() {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("repository root"), "eng", "map-demo", "testdata", "ocean-golden.json");
    }

    /// <summary>
    /// The coast fade's vectors: the weight at distances from the coast, and the ripple strength the server shipped at the vertices of its ring tiles
    /// (<see cref="OceanMesh.Ring"/>: one minus the weight of the distance to the neighbouring regions) for a small grid of regions with a gap, a
    /// corner, a diagonal and an island; and the far tile's, which is 0. The page computes the same per pixel from an occupancy texture.
    /// </summary>
    internal static byte[] Golden() {
        var regions = new HashSet<(int X, int Y)> { (1000, 1000), (1001, 1000), (1000, 1001), (1003, 1003), (998, 1002), (1003, 1000) };
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false })) {
            w.WriteStartObject();
            w.WriteString("note", "Generated by UnitTests.Eep.OceanRingTests; checked by it and by eng/map-demo/view3d-ocean.test.js. Regenerate with ANAX_WRITE_GOLDEN=1.");
            w.WriteNumber("radius", OceanRing.RegionMetres * OceanRing.Radius);
            w.WriteNumber("farRipple", WaterView.FarRipple);
            w.WriteStartArray("weights");
            foreach (double metres in new[] { 0, 1, 16, 64, 100, 128, 192, 240, 255, 256, 300, 1000 }) {
                w.WriteStartArray(); w.WriteNumberValue(metres); w.WriteNumberValue(Math.Round(OceanRing.Weight(metres), 12)); w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteStartArray("regions");
            foreach (var (x, y) in regions.Order()) { w.WriteStartArray(); w.WriteNumberValue(x); w.WriteNumberValue(y); w.WriteEndArray(); }
            w.WriteEndArray();
            // [east, north, ripple] in the grid frame (metres): every fourth vertex of the 16 m grid of each ring tile (64 m apart, the tile's edges included).
            w.WriteStartArray("ring");
            foreach (var tile in OceanRing.Positions(regions).Order()) {
                var mesh = OceanMesh.Ring(tile, OceanRingOutput.Mask(tile, regions));
                int n = 256 / OceanMesh.RingStep;
                for (int j = 0; j <= n; j += 4)
                    for (int i = 0; i <= n; i += 4) {
                        var v = mesh.Vertices[j * (n + 1) + i];
                        w.WriteStartArray();
                        w.WriteNumberValue(mesh.OriginEast + v.East); w.WriteNumberValue(mesh.OriginNorth + v.North); w.WriteNumberValue(Math.Round(mesh.Ripple[j * (n + 1) + i], 9));
                        w.WriteEndArray();
                    }
            }
            w.WriteEndArray();
            // The far tile: ripple 0 everywhere, at cells two or more from a region.
            var far = OceanMesh.Far(regions.Concat(OceanRing.Positions(regions)).ToHashSet());
            w.WriteStartArray("far");
            foreach (var (x, y) in new[] { (1006.0, 1006.0), (990.5, 1000.25), (1000.0, 1010.0), (1010.0, 995.0) }) {
                w.WriteStartArray(); w.WriteNumberValue(x * 256); w.WriteNumberValue(y * 256); w.WriteNumberValue(far.Ripple[0]); w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    [Test]
    public void TheFarTilesRippleIsZeroAndTheRingsFallsFromOneAtTheCoastToZeroAt256Metres() {
        var regions = new HashSet<(int X, int Y)> { (1000, 1000) };
        var far = OceanMesh.Far(regions.Concat(OceanRing.Positions(regions)).ToHashSet());
        Assert.That(far.Ripple, Is.All.EqualTo(0f));
        var ring = OceanMesh.Ring((999, 1000), OceanRingOutput.Mask((999, 1000), regions));
        int n = 256 / OceanMesh.RingStep;
        Assert.That(ring.Ripple[8 * (n + 1) + n], Is.EqualTo(1f), "on the region's edge");
        Assert.That(ring.Ripple[8 * (n + 1) + 0], Is.EqualTo(0f), "256 m from it");
        Assert.That(ring.Ripple[8 * (n + 1) + n / 2], Is.EqualTo((float)(1 - OceanRing.Weight(128))).Within(1e-6), "128 m from it");
    }

    [Test]
    public void GoldenVectorsForThePageMirrorAreCurrent() {
        string path = GoldenPath();
        byte[] golden = Golden();
        if (Environment.GetEnvironmentVariable("ANAX_WRITE_GOLDEN") == "1") {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, golden);
        }
        Assert.That(File.Exists(path), Is.True, "eng/map-demo/testdata/ocean-golden.json is missing: run this test with ANAX_WRITE_GOLDEN=1");
        Assert.That(Encoding.UTF8.GetString(File.ReadAllBytes(path)).ReplaceLineEndings("\n"), Is.EqualTo(Encoding.UTF8.GetString(golden).ReplaceLineEndings("\n")),
            "the reference changed: review it, then regenerate with ANAX_WRITE_GOLDEN=1");
    }
}
