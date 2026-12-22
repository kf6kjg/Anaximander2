using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Threading;

namespace Anaximander;

internal static class TextureMipBuilder {
    internal const int MaximumAxis = 32;
    /// <summary>The cap per axis of a Linden plant's species picture for the 3D plant content (ADR 0080): a mask chain only
    /// (<see cref="MaskVariantBuilder"/>), never a 2D chain.</summary>
    internal const int PlantPictureAxis = 256;
    internal const int MaximumSourceAxis = 4096;
    internal const int MaximumSourcePixels = 4 * 1024 * 1024;
    private const byte OpaqueAlpha = 250;

    /// <param name="maximumAxis">The largest level's cap per axis: <see cref="MaximumAxis"/> (32, ADR 0027), or 64 for the terrain slots
    /// (<see cref="ViewerTerrain.TerrainDetail.MaximumAxis"/>, ADR 0065).</param>
    /// <param name="ignoreAlpha">Treat every source texel as opaque: plain area averages of the stored colour, alpha 255 in every cell. The
    /// terrain slots' detail chains (ADR 0065), because the viewer ignores terrain alpha; every other chain is alpha-weighted (ADR 0027).</param>
    internal static (ImmutableArray<TextureMip> Levels, double OpaqueShare) Build(
        int width, int height, ReadOnlySpan<byte> rgba, CancellationToken ct = default, int maximumAxis = MaximumAxis, bool ignoreAlpha = false) {
        ct.ThrowIfCancellationRequested();
        ValidateCap(maximumAxis);
        ValidateSource(width, height, rgba.Length);
        var (w, h) = FinestLevel(width, height, maximumAxis);
        // Per-cell sums: R*A, G*A, B*A, A and covered source area.
        var sums = new double[w * h * 5];
        long opaque = 0;
        for (int y = 0; y < height; ++y) {
            ct.ThrowIfCancellationRequested();
            int firstY = y * h / height, lastY = ((y + 1) * h - 1) / height;
            for (int x = 0; x < width; ++x) {
                int source = (y * width + x) * 4;
                int a = ignoreAlpha ? 255 : rgba[source + 3];
                if (a >= OpaqueAlpha) ++opaque;
                int firstX = x * w / width, lastX = ((x + 1) * w - 1) / width;
                for (int cy = firstY; cy <= lastY; ++cy) {
                    int wy = Math.Min((y + 1) * h, (cy + 1) * height) - Math.Max(y * h, cy * height);
                    for (int cx = firstX; cx <= lastX; ++cx) {
                        int wx = Math.Min((x + 1) * w, (cx + 1) * width) - Math.Max(x * w, cx * width);
                        double weight = (double)wx * wy / (w * h);
                        int cell = (cy * w + cx) * 5;
                        double alphaWeight = a * weight;
                        sums[cell] += rgba[source] * alphaWeight;
                        sums[cell + 1] += rgba[source + 1] * alphaWeight;
                        sums[cell + 2] += rgba[source + 2] * alphaWeight;
                        sums[cell + 3] += alphaWeight;
                        sums[cell + 4] += weight;
                    }
                }
            }
        }

        var levels = new List<TextureMip>(LevelsFor(maximumAxis));
        while (true) {
            ct.ThrowIfCancellationRequested();
            var bytes = new byte[w * h * 4];
            for (int i = 0; i < w * h; ++i) {
                int cell = i * 5, pixel = i * 4;
                double alpha = sums[cell + 3], area = sums[cell + 4];
                if (area <= 0) throw new InvalidDataException("Uncovered texture mip cell.");
                if (alpha > 0) {
                    bytes[pixel] = Quantize(sums[cell] / alpha);
                    bytes[pixel + 1] = Quantize(sums[cell + 1] / alpha);
                    bytes[pixel + 2] = Quantize(sums[cell + 2] / alpha);
                }
                bytes[pixel + 3] = Quantize(alpha / area);
            }
            levels.Add(new TextureMip(w, h, ImmutableArray.CreateRange(bytes)));
            if (w == 1 && h == 1) break;
            int parentW = Math.Max(1, w / 2), parentH = Math.Max(1, h / 2);
            var parent = new double[parentW * parentH * 5];
            for (int y = 0; y < h; ++y)
                for (int x = 0; x < w; ++x) {
                    int source = (y * w + x) * 5;
                    int target = (Math.Min(y / 2, parentH - 1) * parentW + Math.Min(x / 2, parentW - 1)) * 5;
                    for (int c = 0; c < 5; ++c) parent[target + c] += sums[source + c];
                }
            sums = parent; w = parentW; h = parentH;
        }
        levels.Reverse();
        return (levels.ToImmutableArray(), (double)opaque / ((long)width * height));
    }

    /// <summary>The size of the finest level of a chain capped at <paramref name="maximumAxis"/>: powers of two, never more than the source.</summary>
    internal static (int Width, int Height) FinestLevel(int width, int height, int maximumAxis) {
        int largest = Math.Max(width, height);
        int cap = PowerOfTwoAtMost(Math.Min(maximumAxis, largest));
        return (Math.Max(1, PowerOfTwoAtMost((int)((long)width * cap / largest))), Math.Max(1, PowerOfTwoAtMost((int)((long)height * cap / largest))));
    }

    internal static void ValidateSource(int width, int height, int byteLength) {
        if (width < 1 || height < 1 || width > MaximumSourceAxis || height > MaximumSourceAxis
            || (long)width * height > MaximumSourcePixels || (long)width * height * 4 != byteLength)
            throw new InvalidDataException("Texture dimensions or RGBA byte length exceed supported bounds.");
    }

    /// <summary>The most levels a chain capped at <paramref name="maximumAxis"/> can have: 6 at 32, 7 at 64.</summary>
    internal static int LevelsFor(int maximumAxis) => System.Numerics.BitOperations.Log2((uint)maximumAxis) + 1;

    // 32, 64 for the terrain slots, 256 for a plant's picture; any power of two up to the largest source for a cell size (TextureCache.Sharp.cs, ADR 0093).
    private static void ValidateCap(int maximumAxis) {
        if (maximumAxis is < MaximumAxis or > MaximumSourceAxis || !System.Numerics.BitOperations.IsPow2(maximumAxis))
            throw new ArgumentOutOfRangeException(nameof(maximumAxis));
    }

    internal static void ValidateLevels(ImmutableArray<TextureMip> levels, int maximumAxis = MaximumAxis) {
        ValidateCap(maximumAxis);
        if (levels.IsDefaultOrEmpty || levels.Length > LevelsFor(maximumAxis)) throw new InvalidDataException("Invalid texture mip count.");
        for (int i = levels.Length - 1; i >= 0; --i) {
            var level = levels[i];
            if (level == null || level.Width < 1 || level.Height < 1 || level.Width > maximumAxis || level.Height > maximumAxis
                || (level.Width & (level.Width - 1)) != 0 || (level.Height & (level.Height - 1)) != 0
                || level.Pixels.IsDefault || level.Pixels.Length != level.Width * level.Height * 4)
                throw new InvalidDataException("Invalid texture mip dimensions or bytes.");
            if (i == 0 ? level.Width != 1 || level.Height != 1 :
                levels[i - 1] == null || levels[i - 1].Width != Math.Max(1, level.Width / 2)
                    || levels[i - 1].Height != Math.Max(1, level.Height / 2))
                throw new InvalidDataException("Texture mips do not form a complete area-reduction chain.");
            if (i > 0 && level.Width == 1 && level.Height == 1)
                throw new InvalidDataException("Duplicate texture mip level.");
        }
    }

    private static int PowerOfTwoAtMost(int value) {
        if (value < 1) return 1;
        int power = 1;
        while (power <= value / 2) power *= 2;
        return power;
    }
    private static byte Quantize(double value) => (byte)Math.Clamp((int)Math.Floor(value), 0, 255);
}
