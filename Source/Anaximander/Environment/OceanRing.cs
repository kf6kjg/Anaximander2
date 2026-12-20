using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// Where the wave layers are read and how the sweep warps them (<c>waterV.glsl</c> 91, 101-104; ADR 0050, 0051). <see cref="Viewer"/> is the
/// viewer's; <see cref="Periodic"/> is the far ocean tile's: every scale is moved to the nearest whole number of periods per 256 m region (the
/// small and medium layers keep their 1 : 2 aspect), and the warp's two terms to the nearest whole number of cycles per 256 m, so that a
/// 256 m tile of it repeats seamlessly in both axes. Immutable.
/// </summary>
internal sealed class WaveLattice {
    internal double BigX { get; }
    internal double BigY { get; }
    internal double SmallX { get; }
    internal double SmallY { get; }
    internal double MediumX { get; }
    internal double MediumY { get; }
    internal double WarpX { get; }
    internal double WarpY { get; }
    internal double WarpAmplitude { get; }

    internal WaveLattice(double bigX, double bigY, double smallX, double smallY, double mediumX, double mediumY, double warpX, double warpY, double warpAmplitude) {
        BigX = bigX; BigY = bigY; SmallX = smallX; SmallY = smallY; MediumX = mediumX; MediumY = mediumY;
        WarpX = warpX; WarpY = warpY; WarpAmplitude = warpAmplitude;
    }

    /// <summary>The viewer's: <c>v * 0.04</c>, <c>v * (0.45, 0.9)</c>, <c>v * (0.1, 0.2)</c> and <c>v.x += (cos(0.08 v.x) + sin(0.02 v.y)) * 6</c>.</summary>
    internal static readonly WaveLattice Viewer = new(WaterSurface.BigScale, WaterSurface.BigScale, WaterSurface.SmallScaleX, WaterSurface.SmallScaleY,
        WaterSurface.MediumScaleX, WaterSurface.MediumScaleY, WaterSurface.WarpX, WaterSurface.WarpY, WaterSurface.WarpAmplitude);

    /// <summary>The period of the far tile in metres: one region.</summary>
    internal const double Period = 256;
    /// <summary>Whole periods per <see cref="Period"/> of each layer: 25 m becomes 25.6 m (10, -2.3 % in scale), 2.22 x 1.11 m becomes
    /// 2.226 x 1.113 m (115 x 230, -0.17 %), 10 x 5 m becomes 9.85 x 4.92 m (26 x 52, +1.6 %; the nearest per axis, 26 x 51, would break the 1 : 2
    /// aspect for 0.4 % less error on one axis).</summary>
    internal const int BigPeriods = 10, SmallPeriodsX = 115, SmallPeriodsY = 230, MediumPeriodsX = 26, MediumPeriodsY = 52;
    /// <summary>Whole cycles of the warp per <see cref="Period"/>: <c>cos(0.08 x)</c> has 3.26 (3: 0.0736 rad/m, -8.0 %), <c>sin(0.02 y)</c> has
    /// 0.81 (1: 0.0245 rad/m, +22.7 %; 0 would drop the term).</summary>
    internal const int WarpCyclesX = 3, WarpCyclesY = 1;

    internal static readonly WaveLattice Periodic = new(BigPeriods / Period, BigPeriods / Period, SmallPeriodsX / Period, SmallPeriodsY / Period,
        MediumPeriodsX / Period, MediumPeriodsY / Period, WarpCyclesX * 2 * Math.PI / Period, WarpCyclesY * 2 * Math.PI / Period, WaterSurface.WarpAmplitude);

    /// <summary>The wave position after the sweep warp.</summary>
    internal (double X, double Y) Warp(double x, double y) => (x + (Math.Cos(x * WarpX) + Math.Sin(y * WarpY)) * WarpAmplitude, y);

    /// <summary>The largest relative difference of any scale or warp frequency from <paramref name="other"/>'s.</summary>
    internal double MaxRelativeDifference(WaveLattice other) {
        double Rel(double a, double b) => Math.Abs(a - b) / Math.Abs(b);
        return new[] { Rel(BigX, other.BigX), Rel(BigY, other.BigY), Rel(SmallX, other.SmallX), Rel(SmallY, other.SmallY), Rel(MediumX, other.MediumX),
            Rel(MediumY, other.MediumY), Rel(WarpX, other.WarpX), Rel(WarpY, other.WarpY) }.Max();
    }
}

/// <summary>
/// The ocean around the grid (ADR 0051, owner design 2026-11-30: "a ripple on the perimeter that settles into a repeating tile for all ocean").
/// <list type="bullet">
/// <item><b>The ring</b> is every grid position that is not a region and lies within <see cref="Radius"/> (Chebyshev, in tiles) of one: one layer of
/// tiles, the empty positions next to a region, diagonals included. Each is a real tile: bottomless default water drawn by the region code's
/// surface arithmetic at its global grid coordinates (so the waves carry on out of every neighbouring region's water), crossfaded toward the far
/// tile by distance from the nearest region.</item>
/// <item><b>The far tile</b> is the one ocean tile: the same water on the <see cref="WaveLattice.Periodic"/> lattice, so it repeats seamlessly.</item>
/// <item><b>The crossfade</b> weight of the far tile at a pixel is <see cref="Weight"/> of the Euclidean distance in metres from the pixel's centre to
/// the nearest region's square: <c>smoothstep(0, 256, d)</c> = <c>t^2 (3 - 2 t)</c>, <c>t = clamp(d / 256, 0, 1)</c>. It is 0 at the coast and 1
/// at 256 m, smooth (no kink at either end) and monotone; it depends only on the position and the set of regions, so it is the same whichever tile
/// or order computes it. A far position is at least two tiles from every region, so every point of it is at least 256 m away: the ring's outer
/// edge meets the far tile at weight 1. Only regions within one tile can be nearer than 256 m, so a ring tile needs only its neighbours.</item>
/// </list>
/// </summary>
internal static class OceanRing {
    /// <summary>The ring's width in tiles (owner, 2026-11-30: one layer). Deliberately not a configuration key.</summary>
    internal const int Radius = 1;
    /// <summary>The largest grid coordinate a region can have (<c>RDBMap</c>: 0..16777215).</summary>
    internal const int MaxCoordinate = 16777215;
    internal const double RegionMetres = 256;

    /// <summary>The positions within <see cref="Radius"/> of <paramref name="position"/>, itself included, inside the grid's coordinate range.</summary>
    internal static IEnumerable<(int X, int Y)> Around((int X, int Y) position) {
        for (int dy = -Radius; dy <= Radius; ++dy)
            for (int dx = -Radius; dx <= Radius; ++dx) {
                long x = (long)position.X + dx, y = (long)position.Y + dy;
                if (x >= 0 && y >= 0 && x <= MaxCoordinate && y <= MaxCoordinate) yield return ((int)x, (int)y);
            }
    }

    /// <summary>Every ring position for these region positions: within <see cref="Radius"/> of one, not one, inside the grid.</summary>
    internal static HashSet<(int X, int Y)> Positions(IEnumerable<(int X, int Y)> regions) {
        var occupied = regions as ISet<(int X, int Y)> ?? regions.ToHashSet();
        var ring = new HashSet<(int X, int Y)>();
        foreach (var region in occupied)
            foreach (var p in Around(region))
                if (!occupied.Contains(p)) ring.Add(p);
        return ring;
    }

    /// <summary>The positions whose ring tile can change when the occupancy of <paramref name="changed"/> changes: each and its neighbours.</summary>
    internal static HashSet<(int X, int Y)> Affected(IEnumerable<(int X, int Y)> changed) => changed.SelectMany(Around).ToHashSet();

    /// <summary>The regions that can shape the ring tile at <paramref name="tile"/>: those within <see cref="Radius"/>, sorted.</summary>
    internal static (int X, int Y)[] Neighbours((int X, int Y) tile, IReadOnlySet<(int X, int Y)> regions) =>
        Around(tile).Where(p => p != tile && regions.Contains(p)).Order().ToArray();

    /// <summary>The distance in metres from global (<paramref name="x"/>, <paramref name="y"/>) to the nearest region square (0 inside one);
    /// <see cref="double.PositiveInfinity"/> without regions.</summary>
    internal static double Distance(double x, double y, IEnumerable<(int X, int Y)> regions) {
        double best = double.PositiveInfinity;
        foreach (var (rx, ry) in regions) {
            double west = rx * RegionMetres, south = ry * RegionMetres;
            double dx = Math.Max(Math.Max(west - x, 0), x - (west + RegionMetres));
            double dy = Math.Max(Math.Max(south - y, 0), y - (south + RegionMetres));
            best = Math.Min(best, Math.Sqrt(dx * dx + dy * dy));
        }
        return best;
    }

    /// <summary>The far tile's weight at <paramref name="metres"/> from the nearest region: smoothstep from 0 at the coast to 1 at 256 m.</summary>
    internal static double Weight(double metres) {
        double t = Math.Clamp(metres / (Radius * RegionMetres), 0, 1);
        return t * t * (3 - 2 * t);
    }

    /// <summary>The far tile's weight of every pixel of the ring tile at <paramref name="tile"/> (row 0 north), at the pixel centres.</summary>
    internal static double[] Weights(int pixelScale, (int X, int Y) tile, IReadOnlyCollection<(int X, int Y)> regions) {
        double size = RegionMetres / pixelScale;
        var weights = new double[pixelScale * pixelScale];
        for (int y = 0; y < pixelScale; ++y)
            for (int x = 0; x < pixelScale; ++x)
                weights[y * pixelScale + x] = Weight(Distance(tile.X * RegionMetres + (x + 0.5) * size, tile.Y * RegionMetres + (pixelScale - y - 0.5) * size, regions));
        return weights;
    }
}

/// <summary>
/// The ocean tiles of ADR 0051: the far tile (one, repeating) and the ring tiles, as displayed pixels (row 0 north). Every pixel is computed as
/// <see cref="VoidOcean"/> computes one: the footprint of bottomless water under the frame (<see cref="WaterSurfacePass.FootprintMean"/>, the same
/// sample count, jitter and arithmetic as a region's water), the sun unshadowed (open ocean), stored as bytes, hazed and displayed. A ring pixel
/// uses the viewer's lattice at its global position and global pixel index, as a region pixel there would; a far pixel uses the periodic lattice at
/// its position and index inside the tile, so the tile is the same at every position. The crossfade mixes the two displayed colours by
/// <see cref="OceanRing.Weight"/> and rounds (away from zero); a weight of 1 is exactly the far pixel.
/// </summary>
internal static class OceanTiles {
    private static readonly ConcurrentDictionary<string, SKColor[]> FarCache = new();
    private const int MaxCached = 4;

    /// <summary>One displayed pixel of bottomless water: its footprint's mean stored as bytes, hazed.</summary>
    internal static SKColor Pixel(WaterSurface surface, Haze haze, Vec3 refracted, double size, int n, double west, double south, long px, long py) {
        var mean = WaterSurfacePass.FootprintMean(surface, west, south, size, px, py, n, refracted, 1);
        return haze.Apply(new SKColor(WaterSurface.Encode(mean.X), WaterSurface.Encode(mean.Y), WaterSurface.Encode(mean.Z), 255));
    }

    /// <summary>The far tile's pixels under <paramref name="frame"/> with its map(s) at <paramref name="pixelScale"/>. Cached per frame values,
    /// map texels and scale (the last few). The returned array is shared: callers must not change it.</summary>
    internal static SKColor[] Far(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next, int pixelScale, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(map);
        if (pixelScale < 1) throw new ArgumentOutOfRangeException(nameof(pixelScale));
        next ??= map;
        string key = VoidOcean.Key(frame, map, next) + "/" + pixelScale;
        if (FarCache.TryGetValue(key, out var known)) return known;
        var pixels = FarPixels(frame, map, next, pixelScale, cancellationToken);
        if (FarCache.Count >= MaxCached) FarCache.Clear();
        FarCache[key] = pixels;
        return pixels;
    }

    /// <summary>The far tile's pixels, computed (not cached): <see cref="Far"/>'s work.</summary>
    internal static SKColor[] FarPixels(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next, int pixelScale, CancellationToken cancellationToken = default) {
        var surface = new WaterSurface(frame, map, next ?? map, WaveLattice.Periodic);
        var haze = new Haze(frame);
        var refracted = VoidOcean.Refracted(frame);
        double size = OceanRing.RegionMetres / pixelScale;
        int n = WaterSurfacePass.SamplesPerAxis(size);
        var pixels = new SKColor[pixelScale * pixelScale];
        // Bands of rows in parallel (ADR 0085): every pixel is a pure function of its position. The row loop is a method of its own, entered once per
        // band (one call for the whole tile when the ring's tiles already fill the bound).
        RenderParallelism.Bands(0, pixelScale, cancellationToken, () => 0, (start, end, _) => {
            for (int y = start; y < end; ++y) {
                cancellationToken.ThrowIfCancellationRequested();
                FarRow(pixels, surface, haze, refracted, size, n, pixelScale, y);
            }
        });
        return pixels;
    }

    private static void FarRow(SKColor[] pixels, WaterSurface surface, Haze haze, Vec3 refracted, double size, int n, int pixelScale, int y) {
        long py = pixelScale - 1 - y;
        for (int x = 0; x < pixelScale; ++x)
            pixels[y * pixelScale + x] = Pixel(surface, haze, refracted, size, n, x * size, py * size, x, py);
    }

    /// <summary>The ring tile at grid <paramref name="tile"/> next to <paramref name="regions"/> (its neighbours, <see cref="OceanRing.Neighbours"/>),
    /// crossfaded toward <paramref name="far"/>.</summary>
    internal static SKColor[] Ring(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next, int pixelScale, (int X, int Y) tile,
            IReadOnlyCollection<(int X, int Y)> regions, SKColor[] far, CancellationToken cancellationToken = default) {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(far);
        if (pixelScale < 1 || far.Length != pixelScale * pixelScale) throw new ArgumentException("Mismatched far tile.");
        var surface = new WaterSurface(frame, map, next ?? map);
        var haze = new Haze(frame);
        var refracted = VoidOcean.Refracted(frame);
        double size = OceanRing.RegionMetres / pixelScale;
        int n = WaterSurfacePass.SamplesPerAxis(size);
        var weights = OceanRing.Weights(pixelScale, tile, regions);
        long column = (long)tile.X * pixelScale, row = (long)tile.Y * pixelScale;
        double west = tile.X * OceanRing.RegionMetres, south = tile.Y * OceanRing.RegionMetres;
        var pixels = new SKColor[pixelScale * pixelScale];
        // Bands of rows in parallel (ADR 0085): every pixel is a pure function of its position, its weight and the far tile's pixel (the row loop a
        // method of its own, as in FarPixels).
        RenderParallelism.Bands(0, pixelScale, cancellationToken, () => 0, (start, end, _) =>
            RingRows(pixels, weights, far, surface, haze, refracted, size, n, pixelScale, west, south, column, row, start, end, cancellationToken));
        return pixels;
    }

    private static void RingRows(SKColor[] pixels, double[] weights, SKColor[] far, WaterSurface surface, Haze haze, Vec3 refracted, double size, int n,
            int pixelScale, double west, double south, long column, long row, int start, int end, CancellationToken cancellationToken) {
        for (int y = start; y < end; ++y) {
            cancellationToken.ThrowIfCancellationRequested();
            long localRow = pixelScale - 1 - y;
            for (int x = 0; x < pixelScale; ++x) {
                int index = y * pixelScale + x;
                double w = weights[index];
                var farPixel = far[index];
                if (w >= 1) { pixels[index] = farPixel; continue; }
                var real = Pixel(surface, haze, refracted, size, n, west + x * size, south + localRow * size, column + x, row + localRow);
                pixels[index] = w <= 0 ? real : Mix(real, farPixel, w);
            }
        }
    }

    /// <summary>The content key of ring tiles (ADR 0051 amendment): what a ring tile depends on besides its position and neighbours, the frame's
    /// values, its normal maps' texels, the pixel scale and the image format, and this arithmetic's version.</summary>
    internal static string RingKey(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next, int pixelScale, string imageFormat) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"ocean-ring-1/{VoidOcean.Key(frame, map, next ?? map)}/{pixelScale}/{imageFormat}")));

    /// <summary>The crossfade of two displayed colours, per channel, <c>a + (b - a) w</c> rounded away from zero: 0 is <paramref name="near"/>, 1 is
    /// exactly <paramref name="far"/>. A plain mix of two unrelated wave pictures lowers the glints' contrast where the weight is near one half (a
    /// fainter band mid-ring, ADR 0051); a variance-preserving mix was tried and darkens the band instead (the glints are sparse and bright, so most
    /// pixels lie below the mean), so the plain mix is kept.</summary>
    internal static SKColor Mix(SKColor near, SKColor far, double w) {
        static byte Channel(byte a, byte b, double w) => (byte)Math.Clamp(Math.Round(a + (b - a) * w, MidpointRounding.AwayFromZero), 0, 255);
        return new SKColor(Channel(near.Red, far.Red, w), Channel(near.Green, far.Green, w), Channel(near.Blue, far.Blue, w), 255);
    }

    /// <summary>The mean displayed pixel (bytes as doubles) of a tile's pixels.</summary>
    internal static Vec3 Mean(SKColor[] pixels) {
        double r = 0, g = 0, b = 0;
        foreach (var c in pixels) { r += c.Red; g += c.Green; b += c.Blue; }
        return new Vec3(r / pixels.Length, g / pixels.Length, b / pixels.Length);
    }

    /// <summary>Copies opaque pixels (row 0 north) into a BGRA tile of the same size.</summary>
    internal static void CopyTo(SKColor[] pixels, SKBitmap bitmap) {
        if (pixels.Length != bitmap.Width * bitmap.Height) throw new ArgumentException("Mismatched tile.");
        if (bitmap.ColorType == SKColorType.Bgra8888 && bitmap.RowBytes == bitmap.Width * 4) {
            var span = bitmap.GetPixelSpan();
            for (int i = 0; i < pixels.Length; ++i) {
                var c = pixels[i];
                span[i * 4] = c.Blue; span[i * 4 + 1] = c.Green; span[i * 4 + 2] = c.Red; span[i * 4 + 3] = 255;
            }
            bitmap.NotifyPixelsChanged();
            return;
        }
        var target = new PixelAccess(bitmap, write: true);
        for (int y = 0; y < target.Height; ++y) {
            var row = target.Row(y);
            for (int x = 0; x < row.Length; ++x) row[x] = target.Write(pixels[y * target.Width + x]);
        }
        target.Changed();
    }
}
