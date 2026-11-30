using System;
using System.Diagnostics;
using System.Linq;
using Anaximander.Eep;
using NUnit.Framework;

namespace UnitTests.Eep;

/// <summary>The pure E4 shadow function of ADR 0035: geometry, bounds, determinism and cost.</summary>
[TestFixture]
public class HeightShadowTests {
    // ---- fixtures: fields are row-major, row 0 north, 1 m pixels unless a test says otherwise

    private static float[] Flat(int width, int height, float value = 10) => Enumerable.Repeat(value, width * height).ToArray();

    private static void Block(float[] field, int width, int x0, int y0, int w, int h, float top) {
        for (int y = y0; y < y0 + h; ++y)
            for (int x = x0; x < x0 + w; ++x) field[y * width + x] = top;
    }

    private static Vec3 Toward(double elevation, double azimuth) => TestFrames.Toward(elevation, azimuth);

    private static float[] Mask(float[] field, int size, double elevation, double azimuth, double reach = HeightShadow.DefaultMaxReachMetres, double region = 256) =>
        HeightShadow.Mask(field, size, size, Toward(elevation, azimuth), reach, region);

    // ---- flat, vertical, below the horizon, bad input

    [Test]
    public void AFlatFieldCastsNoShadowForAnyLight() {
        var field = Flat(96, 96, 33);
        foreach (double elevation in new[] { 1, 10, 45, 80 })
            foreach (double azimuth in new[] { 0, 37, 90, 133, 180, 270, 301 }) {
                var mask = Mask(field, 96, elevation, azimuth);
                Assert.That(mask.Max(), Is.Zero, $"{elevation} {azimuth}");
            }
    }

    [Test]
    public void ALightAtOrBelowTheHorizonOrStraightUpOrBrokenCastsNothing() {
        var field = Flat(64, 64, 0);
        Block(field, 64, 30, 30, 4, 4, 50);
        foreach (var light in new[] { new Vec3(1, 0, 0), new Vec3(0.6, 0.2, -0.3), new Vec3(0, 0, -1), new Vec3(0, 0, 1), new Vec3(0, 0, 0),
                new Vec3(double.NaN, 0, 0.5), new Vec3(0.5, 0.5, double.PositiveInfinity), Toward(89.99999, 40) }) {
            var shadow = HeightShadow.Cast(field, 64, 64, light);
            Assert.That(shadow.IsNone, Is.True, light.ToString());
            Assert.That(shadow.Occlusion(10, 10, -1000), Is.Zero);
            Assert.That(shadow.Occlusion(-5, 3, 0), Is.Zero);
        }
        Assert.That(HeightShadow.Cast(field, 64, 64, Toward(30, 10), 0).IsNone, Is.True, "no reach, no shadow");
        Assert.That(HeightShadow.Cast(field, 64, 64, Toward(30, 10), double.NaN).IsNone, Is.True);
    }

    [Test]
    public void ABadFieldSizeIsRefused() {
        Assert.Throws<ArgumentException>(() => HeightShadow.Cast(new float[10], 4, 4, Toward(30, 0)));
        Assert.Throws<ArgumentException>(() => HeightShadow.Cast(new float[16], 0, 16, Toward(30, 0)));
        Assert.Throws<ArgumentNullException>(() => HeightShadow.Cast(null, 4, 4, Toward(30, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => HeightShadow.Cast(new float[16], 4, 4, Toward(30, 0), regionMetres: 0));
    }

    [Test]
    public void TheSmoothstepEdgeIsMonotoneAndBounded() {
        Assert.That(HeightShadow.Occlusion(10, 10), Is.Zero);
        Assert.That(HeightShadow.Occlusion(9, 10), Is.Zero);
        Assert.That(HeightShadow.Occlusion(10 + HeightShadow.EdgeSoftnessMetres, 10), Is.EqualTo(1));
        Assert.That(HeightShadow.Occlusion(500, 10), Is.EqualTo(1));
        Assert.That(HeightShadow.Occlusion(10 + HeightShadow.EdgeSoftnessMetres / 2, 10), Is.EqualTo(0.5).Within(1e-12));
        double previous = 0;
        for (int i = 0; i <= 100; ++i) {
            double value = HeightShadow.Occlusion(10 + i * 0.01, 10);
            Assert.That(value, Is.InRange(0, 1));
            Assert.That(value, Is.GreaterThanOrEqualTo(previous));
            previous = value;
        }
        Assert.That(HeightShadow.Occlusion(double.NaN, 1), Is.Zero);
        Assert.That(HeightShadow.Occlusion(1, double.NaN), Is.Zero);
        Assert.That(HeightShadow.Occlusion(double.NegativeInfinity, 1), Is.Zero);
    }

    // ---- a column: direction and length

    // A 4 x 4 m column of the given height in a 256 m field, light from `azimuth`. The shadow must lie on the side away from the light.
    [TestCase(0)]     // The light in the east: the shadow runs west.
    [TestCase(90)]    // The light in the north: the shadow runs south (rows increase southward).
    [TestCase(180)]
    [TestCase(270)]
    public void ASingleColumnCastsAShadowAwayFromTheLightOfAnalyticLength(double azimuth) {
        // The direction toward the light in pixel steps (column, row): east +x, north -row.
        int towardColumn = (int)Math.Round(Math.Cos(azimuth * Math.PI / 180)), towardRow = -(int)Math.Round(Math.Sin(azimuth * Math.PI / 180));
        foreach (double elevation in new[] { 15, 30, 45, 60, 75 })
            foreach (float top in new float[] { 6, 20 }) {
                var field = Flat(256, 256, 0);
                Block(field, 256, 126, 126, 4, 4, top);
                var mask = Mask(field, 256, elevation, azimuth);
                double tangent = Math.Tan(elevation * Math.PI / 180);
                // Walk away from the light from the column's edge: pixel k is k metres from the nearest column pixel centre.
                int centreX = towardColumn > 0 ? 126 : towardColumn < 0 ? 129 : 127, centreY = towardRow > 0 ? 126 : towardRow < 0 ? 129 : 127;
                int shadowed = 0;
                for (int k = 1; k < 250; ++k) {
                    int x = centreX - towardColumn * k, y = centreY - towardRow * k;
                    if (x < 0 || x >= 256 || y < 0 || y >= 256) break;
                    double expected = HeightShadow.Occlusion(top - k * tangent, 0);
                    Assert.That(mask[y * 256 + x], Is.EqualTo(expected).Within(1e-4), $"{azimuth} {elevation} {top} k={k}");
                    if (mask[y * 256 + x] >= 0.5) ++shadowed;
                }
                // Shadow length = height / tan(elevation), within a pixel.
                // (The 0.15 m: a pixel counts as shadowed once the plane is half the edge softness above it.)
                Assert.That(shadowed, Is.EqualTo(top / tangent).Within(1.01 + 0.15 / tangent), $"{azimuth} {elevation} {top}");
                // Nothing on the light's side, and nothing at the column's own top.
                int lightSideX = centreX + towardColumn * 6, lightSideY = centreY + towardRow * 6;
                Assert.That(mask[lightSideY * 256 + lightSideX], Is.Zero);
                Assert.That(mask[128 * 256 + 128], Is.Zero);
                // The shadow is as wide as the column: a pixel two columns off to the side of the shadow is lit.
                int sideX = centreX - towardColumn * 3 + (towardColumn == 0 ? 6 : 0), sideY = centreY - towardRow * 3 + (towardRow == 0 ? 6 : 0);
                Assert.That(mask[sideY * 256 + sideX], Is.Zero, $"{azimuth} side");
            }
    }

    // Any azimuth and elevation, against the geometry: the ground point is shadowed when the ray toward the light enters the column's box
    // below its top. Pixels within a margin of the boundary (the digital rays and the pixel centres are accurate to about a pixel) are skipped.
    [TestCase(30), TestCase(75), TestCase(135), TestCase(160), TestCase(210), TestCase(250), TestCase(300), TestCase(345), TestCase(45), TestCase(225)]
    public void ObliqueLightsShadowTheGroundWhereTheRayHitsTheBox(double azimuth) {
        foreach (double elevation in new[] { 22.0, 35.0, 50.0, 65.0 }) {
            const int size = 256;
            const float top = 18;
            double x0 = 120, y0 = 117, x1 = 134, y1 = 126;   // The column's footprint in pixels (columns x0..x1, rows y0..y1).
            var field = Flat(size, size, 0);
            Block(field, size, (int)x0, (int)y0, (int)(x1 - x0), (int)(y1 - y0), top);
            var mask = Mask(field, size, elevation, azimuth);
            double tangent = Math.Tan(elevation * Math.PI / 180);
            double dx = Math.Cos(azimuth * Math.PI / 180), dy = -Math.Sin(azimuth * Math.PI / 180);  // Toward the light in pixel axes.

            // Does the ray from (px, py) toward the light enter the box (grown by `grow`, with its top lifted by `lift`) before it rises over the top?
            bool Hits(double px, double py, double grow, double lift) {
                double tMin = 0, tMax = double.PositiveInfinity;
                foreach (var (p, d, lo, hi) in new[] { (px, dx, x0 - grow, x1 + grow), (py, dy, y0 - grow, y1 + grow) }) {
                    if (Math.Abs(d) < 1e-12) { if (p < lo || p > hi) return false; continue; }
                    double a = (lo - p) / d, b = (hi - p) / d;
                    tMin = Math.Max(tMin, Math.Min(a, b)); tMax = Math.Min(tMax, Math.Max(a, b));
                }
                return tMin <= tMax && tMax > 0 && Math.Max(tMin, 0) * tangent < top + lift;
            }

            int sure = 0, clear = 0;
            for (int y = 0; y < size; ++y)
                for (int x = 0; x < size; ++x) {
                    if (x >= x0 && x < x1 && y >= y0 && y < y1) continue;
                    double px = x + 0.5, py = y + 0.5;
                    bool certainlyShadowed = Hits(px, py, -2, -2 * tangent - 0.6);
                    bool certainlyLit = !Hits(px, py, 2, 2 * tangent + 0.6);
                    if (certainlyShadowed) { ++sure; Assert.That(mask[y * size + x], Is.GreaterThan(0.9), $"az {azimuth} el {elevation} at {x},{y}"); }
                    else if (certainlyLit) { ++clear; Assert.That(mask[y * size + x], Is.LessThan(0.1), $"az {azimuth} el {elevation} at {x},{y}"); }
                }
            Assert.That(sure, Is.GreaterThan(20), $"az {azimuth} el {elevation}");
            Assert.That(clear, Is.GreaterThan(size * size / 2));
        }
    }

    [Test]
    public void ShadowLengthIsTheSameInMetresAtEveryPixelScale() {
        foreach (int scale in new[] { 64, 128, 256, 512, 1024 }) {
            double pitch = 256.0 / scale;
            var field = Flat(scale, scale, 0);
            int footprint = (int)Math.Round(8 / pitch), start = scale / 2 - footprint / 2;
            Block(field, scale, start, start, footprint, footprint, 10);
            var mask = HeightShadow.Mask(field, scale, scale, Toward(30, 0));
            // Light from the east: the shadow runs west along the column's middle row.
            int row = start + footprint / 2, count = 0;
            for (int x = start; x >= 0; --x) if (mask[row * scale + x] >= 0.5 && field[row * scale + x] == 0) ++count;
            Assert.That(count * pitch, Is.EqualTo(10 / Math.Tan(30 * Math.PI / 180)).Within(2 * pitch + 0.3), $"scale {scale}");
        }
    }

    // ---- terrain relief

    [Test]
    public void ARidgeShadesItsFarSideAndOnlyWhereTheTerrainFallsAwayFasterThanTheLightRises() {
        const int size = 256;
        var field = new float[size * size];
        for (int y = 0; y < size; ++y)
            for (int x = 0; x < size; ++x) field[y * size + x] = (float)(60 * Math.Exp(-Math.Pow((x - 100) / 14.0, 2)));
        // Light low in the west: the lee side (east) of the ridge is shaded, the near side (west) is lit.
        var mask = Mask(field, size, 25, 180);
        double tangent = Math.Tan(25 * Math.PI / 180);
        // Brute-force reference along the row: max over the pixels upstream (west) of height - distance * tan.
        for (int x = 0; x < size; ++x) {
            double plane = double.NegativeInfinity;
            for (int k = 1; k <= x; ++k) plane = Math.Max(plane, field[x - k] - k * tangent);
            double expected = HeightShadow.Occlusion(plane, field[x]);
            Assert.That(mask[128 * size + x], Is.EqualTo(expected).Within(1e-4), $"x={x}");
        }
        Assert.That(mask[128 * size + 60], Is.Zero, "the near side is lit");
        Assert.That(mask[128 * size + 100], Is.Zero, "the crest is lit");
        Assert.That(mask[128 * size + 125], Is.EqualTo(1).Within(1e-6), "the lee side is shaded");
        Assert.That(mask[128 * size + 250], Is.Zero, "beyond the shadow of the crest, over the flat ground");
        // The shadow ends where the line from the crest meets the ground again: 60 / tan(25 degrees) = 129 m past the crest.
        int last = Enumerable.Range(100, 156).Last(x => mask[128 * size + x] >= 0.5);
        Assert.That(last, Is.EqualTo(100 + 60 / tangent).Within(2));
        // A hillside facing the light is never shaded by itself, whatever its slope: the Gaussian's west flank.
        Assert.That(Enumerable.Range(0, 100).Max(x => mask[128 * size + x]), Is.Zero);
    }

    // ---- the O(pixels) sweep against the definition (a march along the digital ray per pixel)

    [TestCase(0), TestCase(90), TestCase(180), TestCase(270), TestCase(20), TestCase(60), TestCase(110), TestCase(160), TestCase(200), TestCase(250), TestCase(290), TestCase(340), TestCase(45), TestCase(135)]
    public void TheSweepEqualsTheDefinitionedMarchPerPixel(double azimuth) {
        const int width = 61, height = 47;
        var rng = new Random(17);
        var field = new float[width * height];
        for (int i = 0; i < field.Length; ++i) field[i] = (float)(rng.NextDouble() * 12) + (rng.Next(25) == 0 ? 30 : 0);
        foreach (double elevation in new[] { 8.0, 30.0, 70.0 })
            foreach (double reach in new[] { HeightShadow.DefaultMaxReachMetres, 17.0 }) {
                var light = Toward(elevation, azimuth);
                var shadow = HeightShadow.Cast(field, width, height, light, reach, regionMetres: 94);
                double pitchX = 94.0 / width, pitchY = 94.0 / height;
                Assert.That(HeightShadow.TryGetLightGeometry(light, out double east, out double north, out double tangent), Is.True);
                double px = east / pitchX, py = -north / pitchY;
                bool alongColumns = Math.Abs(px) >= Math.Abs(py);
                double major = alongColumns ? px : py, minor = alongColumns ? py : px;
                int toward = major > 0 ? 1 : -1, steps = alongColumns ? width : height;
                double slope = minor / Math.Abs(major);
                double pitchMajor = alongColumns ? pitchX : pitchY, pitchMinor = alongColumns ? pitchY : pitchX;
                double stepLength = Math.Sqrt(pitchMajor * pitchMajor + slope * pitchMinor * slope * pitchMinor);
                int R(int n) => (int)Math.Floor(slope * n + 0.5);
                int lines = alongColumns ? height : width;
                // The definition: the highest of height - distance * tan over the pixels of the same digital ray on the light's side, within the reach.
                double Raw(int major0, int minor0) {
                    int n = toward > 0 ? steps - 1 - major0 : major0;
                    double best = HeightShadow.NoCaster;
                    for (int m = 1; m <= n; ++m) {
                        double distance = m * stepLength;
                        if (distance > reach) break;
                        int upMajor = major0 + toward * m;
                        int upMinor = minor0 + R(n) - R(n - m);
                        int ux = alongColumns ? upMajor : upMinor, uy = alongColumns ? upMinor : upMajor;
                        if (ux < 0 || ux >= width || uy < 0 || uy >= height) continue;
                        best = Math.Max(best, field[uy * width + ux] - distance * tangent);
                    }
                    return best;
                }
                for (int y = 0; y < height; ++y)
                    for (int x = 0; x < width; ++x) {
                        int major0 = alongColumns ? x : y, minor0 = alongColumns ? y : x;
                        int n = toward > 0 ? steps - 1 - major0 : major0;
                        double best = Raw(major0, minor0);
                        // The sub-pixel correction toward the neighbouring ray, as documented, unless either has no caster.
                        double offCentre = slope * n - R(n);
                        int other = minor0 + (offCentre > 0 ? 1 : -1);
                        if (offCentre != 0 && best > HeightShadow.NoCaster / 2 && other >= 0 && other < lines) {
                            double neighbour = Raw(major0, other);
                            if (neighbour > HeightShadow.NoCaster / 2) best += Math.Abs(offCentre) * (neighbour - best);
                        }
                        float actual = shadow.PlaneAt(x, y);
                        // Uncapped, the recurrence is the definition exactly. With a cap it follows one running maximum per ray, so it can
                        // forget a lower, younger source once the dominant older one has passed the reach: it never shades more than the definition
                        // (or, after the sub-pixel blend, no more than the larger of the two rays' definitions).
                        if (reach > 100) Assert.That(actual, Is.EqualTo((float)best).Within(2e-3), $"az {azimuth} el {elevation} at {x},{y}");
                        else Assert.That(actual, Is.LessThanOrEqualTo((float)Math.Max(Raw(major0, minor0), other >= 0 && other < lines ? Raw(major0, other) : double.NegativeInfinity) + 1e-3f), $"capped az {azimuth} el {elevation} at {x},{y}");
                    }
            }
    }

    // ---- reach

    [Test]
    public void TheReachCapsAShadowAlongTheRay() {
        var field = Flat(256, 256, 0);
        Block(field, 256, 220, 126, 4, 4, 30);   // Light in the east at 10 degrees: a 170 m shadow without a cap.
        var free = Mask(field, 256, 10, 0);
        var capped = Mask(field, 256, 10, 0, reach: 40);
        int RunLength(float[] m) => Enumerable.Range(0, 220).Count(x => m[128 * 256 + x] >= 0.5);
        Assert.That(RunLength(free), Is.EqualTo(30 / Math.Tan(10 * Math.PI / 180)).Within(2));
        Assert.That(RunLength(capped), Is.EqualTo(40).Within(2));
        // Diagonally the reach is along the ray, in metres, not in pixels along an axis.
        var diagonal = Flat(256, 256, 0);
        Block(diagonal, 256, 200, 54, 4, 4, 40);
        var cappedDiagonal = Mask(diagonal, 256, 5, 45, reach: 60);
        var freeDiagonal = Mask(diagonal, 256, 5, 45);
        double farthest = 0; int cappedCount = 0, freeCount = 0;
        for (int i = 0; i < 256 * 256; ++i) {
            if (freeDiagonal[i] >= 0.5) ++freeCount;
            if (cappedDiagonal[i] < 0.5) continue;
            ++cappedCount;
            farthest = Math.Max(farthest, Math.Sqrt(Math.Pow(i % 256 - 201.5, 2) + Math.Pow(i / 256 - 55.5, 2)));
        }
        Assert.That(farthest, Is.InRange(58, 60 + 5));
        Assert.That(cappedCount * 3, Is.LessThan(freeCount));
        // The default reach is the region's width: a shadow cannot be longer than a tile can show.
        Assert.That(HeightShadow.DefaultMaxReachMetres, Is.EqualTo(256));
    }

    [Test]
    public void ALightGrazingTheHorizonGivesLongButBoundedShadowsAndNoNaN() {
        var field = Flat(256, 256, 0);
        Block(field, 256, 240, 126, 6, 6, 10);
        foreach (double elevation in new[] { 0.0001, 0.01, 0.06, 0.3, 1, 3, 6 }) {
            var shadow = HeightShadow.Cast(field, 256, 256, Toward(elevation, 0));
            Assert.That(shadow.IsNone, Is.False);
            int run = 0;
            for (int x = 0; x < 240; ++x) {
                float plane = shadow.PlaneAt(x, 128);
                Assert.That(float.IsFinite(plane), Is.True, $"{elevation} {x}");
                Assert.That(shadow.Occlusion(x, 128, 0), Is.InRange(0, 1));
                if (shadow.Occlusion(x, 128, 0) >= 0.5) ++run;
            }
            double tangent = Math.Max(Math.Tan(elevation * Math.PI / 180), HeightShadow.MinTangent);
            Assert.That(run, Is.EqualTo(Math.Min(10 / tangent, 239)).Within(2 + 0.15 / tangent), $"{elevation}");
        }
        // Exactly on the horizon the body gives no light, so there is nothing to cast.
        Assert.That(HeightShadow.Cast(field, 256, 256, Toward(0, 0)).IsNone, Is.True);
    }

    [Test]
    public void ANearlyVerticalLightCastsNoLongShadowAndNoNaN() {
        var field = Flat(128, 128, 0);
        Block(field, 128, 60, 60, 4, 4, 50);
        foreach (double elevation in new[] { 85, 89, 89.9, 89.999 }) {
            var mask = Mask(field, 128, elevation, 123, region: 128);
            int shadowed = mask.Count(v => v >= 0.5);
            Assert.That(mask.All(v => float.IsFinite(v) && v >= 0 && v <= 1), Is.True);
            double length = 50 / Math.Tan(elevation * Math.PI / 180);
            // The column's own 16 pixels are lit (they stand at the top); the shadow is the length of its projection, tiny beside the column.
            Assert.That(shadowed, Is.LessThanOrEqualTo(4 * Math.Ceiling(length + 2)), $"{elevation}");
        }
    }

    // ---- bad data, determinism, storage

    [Test]
    public void NonFiniteAndHugeHeightsCastNothingAndNeverProduceNaN() {
        var field = Flat(80, 80, 5);
        field[10 * 80 + 40] = float.NaN;
        field[20 * 80 + 40] = float.PositiveInfinity;
        field[30 * 80 + 40] = float.NegativeInfinity;
        field[40 * 80 + 40] = float.MaxValue;
        field[50 * 80 + 40] = float.MinValue;
        var shadow = HeightShadow.Cast(field, 80, 80, Toward(20, 200));
        for (int y = 0; y < 80; ++y)
            for (int x = 0; x < 80; ++x) {
                Assert.That(float.IsNaN(shadow.PlaneAt(x, y)), Is.False);
                Assert.That(float.IsFinite(shadow.PlaneAt(x, y)), Is.True);
                Assert.That(shadow.Occlusion(x, y, 5), Is.InRange(0, 1));
            }
        // A huge height is clamped to 1e6 m: it still casts (a very long shadow), but only a finite one.
        Assert.That(shadow.PlaneAt(60, 40), Is.LessThanOrEqualTo(1e6f));
        // Infinite or NaN receivers are never shadowed.
        Assert.That(shadow.Occlusion(60, 40, double.NaN), Is.Zero);
        Assert.That(shadow.Occlusion(60, 40, double.PositiveInfinity), Is.Zero);
    }

    [Test]
    public void TheResultIsDeterministicAndTheInputIsKeptUnlessConsumed() {
        var rng = new Random(3);
        var field = new float[200 * 150];
        for (int i = 0; i < field.Length; ++i) field[i] = (float)(rng.NextDouble() * 40);
        var original = (float[])field.Clone();
        var light = Toward(17, 211);
        var a = HeightShadow.Cast(field, 200, 150, light);
        var b = HeightShadow.Cast(field, 200, 150, light);
        Assert.That(field, Is.EqualTo(original), "not consumed: unchanged");
        for (int y = 0; y < 150; ++y)
            for (int x = 0; x < 200; ++x) Assert.That(a.PlaneAt(x, y), Is.EqualTo(b.PlaneAt(x, y)));
        var consumed = (float[])field.Clone();
        var c = HeightShadow.Cast(consumed, 200, 150, light, consume: true);
        Assert.That(consumed, Is.Not.EqualTo(original), "consumed: the array became the shadow plane");
        for (int y = 0; y < 150; ++y)
            for (int x = 0; x < 200; ++x) Assert.That(c.PlaneAt(x, y), Is.EqualTo(a.PlaneAt(x, y)));
        // Parallel use of one result is a read-only act.
        var sums = Enumerable.Range(0, 8).AsParallel().Select(_ => Enumerable.Range(0, 150).Sum(y => Enumerable.Range(0, 200).Sum(x => a.Occlusion(x, y, 20)))).ToArray();
        Assert.That(sums.Distinct().Count(), Is.EqualTo(1));
    }

    // M1 (ADR 0035): several directions are swept one at a time into ONE plane array, the height field only read.
    [Test]
    public void DirectionsSweptIntoOnePlaneArrayGiveEachOwnedPixelItsOwnDirectionsPlaneAndLeaveTheFieldAlone() {
        const int width = 120, height = 90;
        var rng = new Random(11);
        var field = new float[width * height];
        for (int i = 0; i < field.Length; ++i) field[i] = (float)(rng.NextDouble() * 40);
        var original = (float[])field.Clone();
        var lights = new[] { Toward(15, 20), Toward(35, 140), Toward(9, 255), Toward(50, 330) };
        // Three of the four directions own pixels in a pattern; the fourth casts nothing (a light at the horizon).
        var group = new Func<int, int, int>((x, y) => (x / 7 + y / 5) % 3);
        var planes = HeightShadow.NewPlanes(width, height);
        Assert.That(planes, Has.All.EqualTo(HeightShadow.NoCaster), "unwritten pixels cast nothing");
        var composite = HeightShadow.Wrap(planes, width, height);
        for (int g = 0; g < 3; ++g) {
            int owned = g;
            Assert.That(HeightShadow.CastInto(field, planes, width, height, lights[g], (x, y) => group(x, y) == owned), Is.True);
        }
        Assert.That(HeightShadow.CastInto(field, planes, width, height, Toward(0, 0), (_, _) => true), Is.False, "no shadow: nothing written");
        Assert.That(field, Is.EqualTo(original), "the field is only read");
        for (int g = 0; g < 3; ++g) {
            var alone = HeightShadow.Cast(field, width, height, lights[g]);
            for (int y = 0; y < height; ++y)
                for (int x = 0; x < width; ++x)
                    if (group(x, y) == g) Assert.That(composite.PlaneAt(x, y), Is.EqualTo(alone.PlaneAt(x, y)), $"direction {g} pixel {x},{y}");
        }
    }

    [Test]
    public void SweepingADirectionIntoAnotherArrayAllocatesNoPerPixelMemory() {
        const int size = 512;
        var field = Flat(size, size, 5);
        Block(field, size, 100, 100, 40, 40, 60);
        var planes = HeightShadow.NewPlanes(size, size);
        HeightShadow.CastInto(field, planes, size, size, Toward(20, 30), (_, _) => true); // Warm up (JIT).
        long before = GC.GetAllocatedBytesForCurrentThread();
        HeightShadow.CastInto(field, planes, size, size, Toward(25, 200), (x, y) => (x + y) % 2 == 0);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // The field is 1 MiB: a clone or a plane per sweep would show here. The sweep's own state is a few arrays of a line's length.
        Assert.That(allocated, Is.LessThan(256 * 1024), $"{allocated} bytes allocated");
    }

    // L6: the sweep is cancellable inside a pass.
    [Test]
    public void ASweepStopsAtTheNextStepWhenCancelledAndThrows() {
        const int size = 400;
        var field = Flat(size, size, 5);
        Block(field, size, 100, 100, 40, 40, 60);
        using var cancelled = new System.Threading.CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => HeightShadow.Cast(field, size, size, Toward(20, 30), cancellationToken: cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => HeightShadow.CastInto(field, new float[size * size], size, size, Toward(20, 30), (_, _) => true, cancellationToken: cancelled.Token));

        // Cancelled from inside the sweep, after a few steps: it stops within a step, not at the end of the pass.
        using var source = new System.Threading.CancellationTokenSource();
        long visited = 0;
        var planes = new float[size * size];
        Assert.Throws<OperationCanceledException>(() => HeightShadow.CastInto(field, planes, size, size, Toward(20, 30), (_, _) => {
            if (++visited == 3 * size) source.Cancel();
            return true;
        }, cancellationToken: source.Token));
        Assert.That(visited, Is.LessThanOrEqualTo(4L * size), "at most one more step ran after the cancellation");
        // An uncancelled token changes nothing.
        using var live = new System.Threading.CancellationTokenSource();
        var a = HeightShadow.Cast(field, size, size, Toward(20, 30));
        var b = HeightShadow.Cast(field, size, size, Toward(20, 30), cancellationToken: live.Token);
        for (int y = 0; y < size; y += 7) for (int x = 0; x < size; x += 5) Assert.That(b.PlaneAt(x, y), Is.EqualTo(a.PlaneAt(x, y)));
    }

    // N5: a finite but huge vector must not overflow into a NaN plane.
    [Test]
    public void AHugeFiniteLightVectorIsTreatedAsNoLight() {
        Assert.That(HeightShadow.TryGetLightGeometry(new Vec3(1e200, 1e200, 1e200), out _, out _, out _), Is.False);
        Assert.That(HeightShadow.Cast(Flat(8, 8), 8, 8, new Vec3(1e200, 1e200, 1e200)).IsNone, Is.True);
    }

    [Test]
    public void TheSunIsPreferredToTheMoonAndNoLightIsNoShadow() {
        // Sun up in the east, moon up in the north: the lighting body is the sun, so the shadow runs west, not south.
        var both = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(25, 0), MoonRotation = TestFrames.Body(40, 90) });
        Assert.That(both.SunUp && both.MoonUp, Is.True);
        Assert.That(both.LightDirection.Near(Toward(25, 0), 1e-9), Is.True);
        // Sun down, moon up in the north: the moon casts, the shadow runs south.
        var night = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(-20, 0), MoonRotation = TestFrames.Body(35, 90), MoonBrightness = 0.6 });
        Assert.That(night.SunUp, Is.False);
        Assert.That(night.LightDirection.Near(Toward(35, 90), 1e-9), Is.True);
        var field = Flat(128, 128, 0);
        Block(field, 128, 60, 60, 4, 4, 14);
        var bySun = HeightShadow.Cast(field, 128, 128, both.LightDirection, regionMetres: 128);
        var byMoon = HeightShadow.Cast(field, 128, 128, night.LightDirection, regionMetres: 128);
        Assert.That(bySun.Occlusion(40, 62, 0), Is.EqualTo(1), "west of the column");
        Assert.That(bySun.Occlusion(62, 80, 0), Is.Zero, "south of it");
        Assert.That(byMoon.Occlusion(62, 70, 0), Is.EqualTo(1), "south of the column");
        Assert.That(byMoon.Occlusion(50, 62, 0), Is.Zero, "west of it");
        // Neither up: no lighting body, no shadow, and the grade does not ask for one.
        var dark = TestFrames.PitchBlack();
        Assert.That(new LightGrade(dark, null).CastsShadows, Is.False);
        Assert.That(HeightShadow.Cast(field, 128, 128, dark.LightDirection).IsNone, Is.True);
        Assert.That(new LightGrade(night, null).CastsShadows, Is.True);
        // A body above the horizon with no colour casts nothing the grade could use.
        var colourless = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(30, 0), SunlightColor = default });
        Assert.That(new LightGrade(colourless, null).CastsShadows, Is.False);
    }

    [Test]
    public void TheBodyHelperPointsWhereItSays() {
        foreach (var (elevation, azimuth) in new[] { (30.0, 0.0), (45.0, 90.0), (10.0, 213.0), (70.0, 300.0) }) {
            var direction = TestFrames.Body(elevation, azimuth).RotatedXAxis();
            Assert.That(direction.Near(Toward(elevation, azimuth), 1e-9), Is.True, $"{elevation} {azimuth}: {direction}");
        }
    }

    // ---- the grade: what a shadow takes away

    [Test]
    public void AShadowRemovesTheDirectTermAndNothingElse() {
        var frame = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(35, 20) });
        var sky = new SkyLight(frame);
        var up = new Vec3(0, 0, 1);
        var lit = sky.Irradiance(up, 0);
        var shadowed = sky.Irradiance(up, 1);
        Assert.That(lit, Is.EqualTo(sky.Irradiance(up)), "no shadow is today's irradiance, bit for bit");
        double ambient = sky.AmbientIrradiance(up);
        Assert.That(shadowed, Is.EqualTo(new Vec3(ambient, ambient, ambient)), "a full shadow leaves the ambient and only the ambient");
        // The viewer's min(n . L, 1 - shadow) (ADR 0049): a half shadow caps the direct term at a half; the sun is 35 degrees up, n . L about 0.57.
        var half = sky.Irradiance(up, 0.5);
        Assert.That(half.X, Is.EqualTo(ambient + sky.Direct.X * Math.Min(up.Dot(sky.Direction), 0.5)).Within(1e-12));
        Assert.That(half.X, Is.GreaterThan(shadowed.X).And.LessThan(lit.X));
        // Out of range or broken shadows are clamped, never propagated.
        Assert.That(sky.Irradiance(up, 7), Is.EqualTo(shadowed));
        Assert.That(sky.Irradiance(up, -3), Is.EqualTo(lit));
        Assert.That(sky.Irradiance(up, double.NaN), Is.EqualTo(lit));
        // A face turned from the light has no direct term to lose.
        var away = new Vec3(-sky.Direction.X, -sky.Direction.Y, 0.1).Normalized();
        Assert.That(sky.Irradiance(away, 1), Is.EqualTo(sky.Irradiance(away, 0)));

        var grade = new LightGrade(frame, SceneLights.Create(new[] { new SceneLight(50, 50, 40, new Vec3(2, 1, 0.5), 20, 0.3) }));
        var flat = new SurfacePoint(50, 50.5, 30, up, false);
        var asLit = grade.Shade(new SkiaSharp.SKColor(120, 160, 90), flat);
        var inShadow = grade.Shade(new SkiaSharp.SKColor(120, 160, 90), flat with { Shadow = 1 });
        Assert.That(inShadow.Red + inShadow.Green + inShadow.Blue, Is.LessThan(asLit.Red + asLit.Green + asLit.Blue));
        // A lamp's light is not a shadowed light: the shadowed pixel with the lamp is brighter than without it.
        var noLamp = new LightGrade(frame, null).Shade(new SkiaSharp.SKColor(120, 160, 90), flat with { Shadow = 1 });
        Assert.That(inShadow.Red + inShadow.Green + inShadow.Blue, Is.GreaterThan(noLamp.Red + noLamp.Green + noLamp.Blue));
        // Emissive surfaces never change, shadowed or not. The default frame is not exempt from shadows (ADR 0043): flat ground in its sun is
        // lit by its own values (ADR 0049: it no longer keeps its colour), and the same ground in shadow loses the direct term.
        var bright = new SurfacePoint(50, 50, 30, up, true, 1);
        Assert.That(grade.Shade(new SkiaSharp.SKColor(120, 160, 90), bright), Is.EqualTo(new SkiaSharp.SKColor(120, 160, 90)));
        var standard = new LightGrade(EnvironmentFrame.Default, null);
        Assert.That(standard.CastsShadows, Is.True);
        var sunlit = standard.Shade(new SkiaSharp.SKColor(120, 160, 90), flat);
        Assert.That(sunlit, Is.Not.EqualTo(new SkiaSharp.SKColor(120, 160, 90)));
        var shaded = standard.Shade(new SkiaSharp.SKColor(120, 160, 90), flat with { Shadow = 1 });
        Assert.That(shaded.Red + shaded.Green + shaded.Blue, Is.LessThan(sunlit.Red + sunlit.Green + sunlit.Blue));
    }

    [Test]
    public void TheReferenceChainTakesTheShadowBeforeWaterFogAndHazeAfterIt() {
        var frame = TestFrames.Fixed(sky => sky with { SunRotation = TestFrames.Body(30, 0), HazeDensity = 1.2, DensityMultiplier = 0.0015, HazeHorizon = 0.5 },
            w => WaterSettings.Create(new Vec3(0.1, 0.3, 0.3), 2));
        var look = new EnvironmentLook(frame, SceneLights.None);
        var ground = new SkiaSharp.SKColor(150, 140, 110);
        var point = new SurfacePoint(40, 40, 12, new Vec3(0, 0, 1), false, 0.75);
        Assert.That(look.Compose(ground, 4, point), Is.EqualTo(look.Haze.Apply(WaterFog.Shade(look.Light.Shade(ground, point), 4, frame))));
        Assert.That(look.Compose(ground, null, point), Is.EqualTo(look.Haze.Apply(look.Light.Shade(ground, point))));
    }

    // ---- cost

    [Test]
    public void TheCostIsLinearInPixelsAtTheLargestScaleAndDoesNotDependOnTheSunsElevation() {
        var rng = new Random(9);
        foreach (int size in new[] { 512, 1024, 2048, 4096 }) {
            var field = new float[size * size];
            // Terrain-like rolling relief with a few hundred tall structures.
            for (int y = 0; y < size; ++y)
                for (int x = 0; x < size; ++x) field[y * size + x] = (float)(30 + 10 * Math.Sin(x * 0.01) + 8 * Math.Cos(y * 0.013));
            for (int i = 0; i < 400; ++i) Block(field, size, rng.Next(size - 40), rng.Next(size - 40), 8 + rng.Next(30), 8 + rng.Next(30), 40 + rng.Next(40));
            var times = new System.Collections.Generic.List<string>();
            foreach (var (elevation, azimuth) in new[] { (60.0, 10.0), (12.0, 135.0), (1.0, 247.0), (0.05, 300.0) }) {
                var watch = Stopwatch.StartNew();
                var shadow = HeightShadow.Cast(field, size, size, Toward(elevation, azimuth), consume: false);
                watch.Stop();
                Assert.That(shadow.IsNone, Is.False);
                times.Add($"el {elevation}: {watch.ElapsedMilliseconds} ms");
                // Loose bound: 4096 x 4096 is 16.8 M pixels; one pass with a few operations each, on any machine, is far below this.
                Assert.That(watch.Elapsed.TotalSeconds, Is.LessThan(size == 4096 ? 15 : 5), $"{size} {elevation}");
            }
            TestContext.WriteLine($"{size} x {size}: {string.Join("; ", times)}");
        }
    }
}
