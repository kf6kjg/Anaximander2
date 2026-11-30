using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using SkiaSharp;

namespace Anaximander.Eep;

/// <summary>
/// The void ocean's one colour (ADR 0050 amendment): the mean of what bottomless water under a frame shows with its wavelets, so that the flat
/// void tile matches what bottomless water inside a region averages to (no coast step from the glints' mean). It is the average of the
/// <b>displayed pixels</b> of a large deterministic set of virtual pixels at the tile's pixel scale, each one computed exactly as the surface pass
/// computes a pixel of bottomless water: its footprint's samples (<see cref="WaterSurfacePass.FootprintMean"/>, the same count, jitter and global
/// pixel index), each the surface's own arithmetic for a refracted colour that is the same everywhere (E1's bottomless fog,
/// <see cref="WaterFog.Deep"/>, as the bytes a region pixel holds), the sun unshadowed, the footprint's linear mean stored as bytes, then hazed and
/// displayed. The pixels are averaged as bytes, which is how a region tile's pixels are averaged into its zoom ancestors (the tile resampling works
/// on the stored values), so the zoom fill and the zoomed-out water agree. This average depends on the pixel scale: glints are sparse and bright,
/// so at fine scales the byte average lies below the linear one (Halcyon's default with the tests' map: (42, 54, 68) at 1024 px, (45, 56, 70) at
/// 512 px, against (67, 70, 76) for the linear mean); the colour is therefore computed for the configured scale.
/// <para>
/// <b>The lattice.</b> <see cref="Pixels"/> x <see cref="Pixels"/> virtual pixels spread evenly over a square of <see cref="Span"/> metres, each
/// snapped to its scale's pixel grid (so its global index is a real one). The span is four periods of the warp's north term (<c>sin(0.02 y)</c>,
/// 314.16 m) and sixteen of its east term (<c>cos(0.08 x)</c>, 78.54 m), and holds about 50 periods of the largest layer (25 m) and hundreds of the
/// others, so the mean covers every phase of every layer. The sampling error is measured, not assumed: <see cref="MeanPixel"/> returns the
/// standard error of the mean per channel (0.11 to 0.18 levels at 512 px with the tests' map, less at coarser scales), and the tests compare it
/// with a brute-force contiguous block.
/// </para>
/// Results are cached per frame values, normal maps (a fingerprint of their texels) and pixel scale, so a changed default water or map is recomputed.
/// </summary>
internal static class VoidOcean {
    /// <summary>Four periods of <c>sin(0.02 y)</c>, which is also sixteen of <c>cos(0.08 x)</c>: 8 pi / 0.02 metres.</summary>
    internal const double Span = 8 * Math.PI / 0.02;
    internal const int Samples = 1024;
    /// <summary>Virtual pixels per axis of <see cref="MeanPixel"/>.</summary>
    internal const int Pixels = 256;
    /// <summary>The lattice's place in the grid: far from the origin, so no special symmetry of the warp at 0 is favoured.</summary>
    internal const double OriginX = 1000 * 256, OriginY = 1000 * 256;

    private static readonly ConcurrentDictionary<string, SKColor> Cache = new();
    private const int MaxCached = 64;

    /// <summary>The mean (linear, each sample clamped as the shader's output is) and its standard error per channel.</summary>
    internal static (Vec3 Mean, Vec3 StandardError) Mean(WaterSurface surface, Vec3 refracted, int samples = Samples, double span = Span,
            double originX = OriginX, double originY = OriginY) {
        if (samples < 1) throw new ArgumentOutOfRangeException(nameof(samples));
        double cell = span / samples;
        double sumX = 0, sumY = 0, sumZ = 0, squareX = 0, squareY = 0, squareZ = 0;
        for (int j = 0; j < samples; ++j)
            for (int i = 0; i < samples; ++i) {
                double x = originX + (i + WaterSurfacePass.Jitter(i, j, 0, 0)) * cell, y = originY + (j + WaterSurfacePass.Jitter(i, j, 0, 1)) * cell;
                var (w1, w2, w3) = surface.Normals(x, y);
                var c = surface.Shade(refracted, w1, w2, w3, WaterSurface.Combine(w1, w2, w3), 1);
                sumX += c.X; sumY += c.Y; sumZ += c.Z; squareX += c.X * c.X; squareY += c.Y * c.Y; squareZ += c.Z * c.Z;
            }
        double n = (double)samples * samples;
        var mean = new Vec3(sumX / n, sumY / n, sumZ / n);
        double Error(double square, double m) => Math.Sqrt(Math.Max(square / n - m * m, 0) / Math.Max(n - 1, 1));
        return (mean, new Vec3(Error(squareX, mean.X), Error(squareY, mean.Y), Error(squareZ, mean.Z)));
    }

    /// <summary>
    /// The mean displayed pixel (bytes as doubles) of bottomless water at <paramref name="pixelScale"/> pixels per region, and its standard error:
    /// <paramref name="pixels"/> squared virtual pixels over a square of <paramref name="span"/> metres from (<paramref name="originX"/>,
    /// <paramref name="originY"/>), each as the surface pass computes it.
    /// </summary>
    internal static (Vec3 Mean, Vec3 StandardError) MeanPixel(WaterSurface surface, Haze haze, Vec3 refracted, int pixelScale, int pixels = Pixels,
            double span = Span, double originX = OriginX, double originY = OriginY) {
        if (pixelScale < 1 || pixels < 1) throw new ArgumentOutOfRangeException(nameof(pixelScale));
        double size = 256d / pixelScale;
        int n = WaterSurfacePass.SamplesPerAxis(size);
        double step = span / pixels;
        double sumX = 0, sumY = 0, sumZ = 0, squareX = 0, squareY = 0, squareZ = 0;
        for (int j = 0; j < pixels; ++j)
            for (int i = 0; i < pixels; ++i) {
                long px = (long)Math.Floor((originX + i * step) / size), py = (long)Math.Floor((originY + j * step) / size);
                var mean = WaterSurfacePass.FootprintMean(surface, px * size, py * size, size, px, py, n, refracted, 1);
                var shown = haze.Apply(new SKColor(WaterSurface.Encode(mean.X), WaterSurface.Encode(mean.Y), WaterSurface.Encode(mean.Z), 255));
                sumX += shown.Red; sumY += shown.Green; sumZ += shown.Blue;
                squareX += shown.Red * (double)shown.Red; squareY += shown.Green * (double)shown.Green; squareZ += shown.Blue * (double)shown.Blue;
            }
        double count = (double)pixels * pixels;
        var average = new Vec3(sumX / count, sumY / count, sumZ / count);
        double Error(double square, double m) => Math.Sqrt(Math.Max(square / count - m * m, 0) / Math.Max(count - 1, 1));
        return (average, new Vec3(Error(squareX, average.X), Error(squareY, average.Y), Error(squareZ, average.Z)));
    }

    /// <summary>The refracted colour of bottomless water: E1's fog with nothing beneath it, as the bytes a region pixel stores.</summary>
    internal static Vec3 Refracted(EnvironmentFrame frame) {
        var deep = WaterFog.Deep(frame);
        return new Vec3(WaterFog.SrgbToLinear(deep.Red / 255d), WaterFog.SrgbToLinear(deep.Green / 255d), WaterFog.SrgbToLinear(deep.Blue / 255d));
    }

    /// <summary>
    /// The void ocean colour under <paramref name="frame"/> with its normal map(s) (<see cref="WaterNormalMap.Grey"/> when the viewer would bind
    /// its default image) at <paramref name="pixelScale"/> pixels per region: the mean displayed pixel of bottomless water, rounded. Cached.
    /// </summary>
    internal static SKColor Color(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next = null, int pixelScale = 256) {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(map);
        next ??= map;
        string key = Key(frame, map, next) + "/" + pixelScale;
        if (Cache.TryGetValue(key, out var known)) return known;
        var surface = new WaterSurface(frame, map, next);
        var (mean, _) = MeanPixel(surface, new Haze(frame), Refracted(frame), pixelScale);
        static byte Round(double v) => (byte)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), 0, 255);
        var color = new SKColor(Round(mean.X), Round(mean.Y), Round(mean.Z), 255);
        if (Cache.Count >= MaxCached) Cache.Clear();
        Cache[key] = color;
        return color;
    }

    internal static string Key(EnvironmentFrame frame, WaterNormalMap map, WaterNormalMap next) {
        // The frame's resolved values (the codec holds every one) and the maps' texels: a changed default water or map is a new key.
        var encoded = EnvironmentFrameCodec.Encode(frame);
        var builder = new StringBuilder(Convert.ToHexString(SHA256.HashData(encoded.AsSpan(0, encoded.Length - 32))));
        builder.Append('/').Append(map.Fingerprint).Append('/').Append(ReferenceEquals(map, next) ? "-" : next.Fingerprint);
        return builder.ToString();
    }
}
