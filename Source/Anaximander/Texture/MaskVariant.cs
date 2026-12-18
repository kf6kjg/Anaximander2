using System;
using System.Collections.Immutable;
using System.IO;
using System.Threading;

namespace Anaximander;

/// <summary>
/// An immutable alpha-mask view of one texture for one effective cutoff: an area-averaged RGBA mip chain over the original
/// decoded source texels in which every texel whose alpha is at least <see cref="Threshold"/> counts as fully opaque with
/// its own RGB and every other texel counts as fully transparent with no RGB. Alpha of a level cell is therefore the exact
/// (to a byte) fraction of source area passing the cutoff, never the averaged source alpha. Same level dimensions and limits
/// as the color chain (ADR 0027). Keyed by (asset id, threshold byte).
/// </summary>
internal sealed record MaskVariant(byte Threshold, ImmutableArray<TextureMip> Levels) {
    /// <summary>Fraction of source area at or above the threshold, as retained by the 1x1 level.</summary>
    internal double Coverage => Levels[0].Pixels[3] / 255d;

    /// <summary>Adapts the chain to the sampler's texture type. Its OpaqueShare is the pass fraction; nothing else reads it.</summary>
    internal Texture ToTexture() => new(Levels, Coverage);
}

/// <summary>Builds <see cref="MaskVariant"/> chains from full-resolution straight RGBA, with exact integer area weights.</summary>
internal static class MaskVariantBuilder {
    /// <summary>
    /// Reduces <paramref name="rgba"/> (rows from the top, straight RGBA, RGB under alpha 0 intact) once. Texels with
    /// alpha below <paramref name="threshold"/> contribute area and nothing else, so RGB under a rejected alpha never
    /// reaches a level; passing texels contribute their RGB equally by area (not weighted by their alpha). Cancellation
    /// is observed once per source row and per level; <paramref name="rowCheckpoint"/> is a test seam called before each check.
    /// <paramref name="maximumAxis"/> caps the finest level: <see cref="TextureMipBuilder.MaximumAxis"/> (32, every 2D chain) or
    /// <see cref="TextureMipBuilder.PlantPictureAxis"/> (a plant's 3D species picture, ADR 0080).
    /// </summary>
    internal static MaskVariant Build(int width, int height, ReadOnlySpan<byte> rgba, byte threshold,
            CancellationToken ct = default, Action<int> rowCheckpoint = null, int maximumAxis = TextureMipBuilder.MaximumAxis) {
        if (threshold < 1) throw new ArgumentOutOfRangeException(nameof(threshold), "Alpha 0 can never pass a mask.");
        ct.ThrowIfCancellationRequested();
        TextureMipBuilder.ValidateSource(width, height, rgba.Length);
        int largest = Math.Max(width, height);
        int cap = PowerOfTwoAtMost(Math.Min(maximumAxis, largest));
        int w = Math.Max(1, PowerOfTwoAtMost((int)((long)width * cap / largest)));
        int h = Math.Max(1, PowerOfTwoAtMost((int)((long)height * cap / largest)));
        // Per cell: sum(R*area), sum(G*area), sum(B*area) over passing texels, passing area, covered area.
        // Weights are integers (overlap lengths in a common grid), so every sum and ratio is exact.
        var sums = new long[checked(w * h * 5)];
        for (int y = 0; y < height; ++y) {
            rowCheckpoint?.Invoke(y);
            ct.ThrowIfCancellationRequested();
            int firstY = y * h / height, lastY = ((y + 1) * h - 1) / height;
            for (int x = 0; x < width; ++x) {
                int source = (y * width + x) * 4;
                bool pass = rgba[source + 3] >= threshold;
                int firstX = x * w / width, lastX = ((x + 1) * w - 1) / width;
                for (int cy = firstY; cy <= lastY; ++cy) {
                    int wy = Math.Min((y + 1) * h, (cy + 1) * height) - Math.Max(y * h, cy * height);
                    for (int cx = firstX; cx <= lastX; ++cx) {
                        int wx = Math.Min((x + 1) * w, (cx + 1) * width) - Math.Max(x * w, cx * width);
                        long weight = (long)wx * wy;
                        int cell = (cy * w + cx) * 5;
                        if (pass) {
                            sums[cell] += rgba[source] * weight;
                            sums[cell + 1] += rgba[source + 1] * weight;
                            sums[cell + 2] += rgba[source + 2] * weight;
                            sums[cell + 3] += weight;
                        }
                        sums[cell + 4] += weight;
                    }
                }
            }
        }

        var levels = ImmutableArray.CreateBuilder<TextureMip>(TextureMipBuilder.LevelsFor(maximumAxis));
        while (true) {
            ct.ThrowIfCancellationRequested();
            var bytes = new byte[w * h * 4];
            for (int i = 0; i < w * h; ++i) {
                int cell = i * 5, pixel = i * 4;
                long passed = sums[cell + 3], area = sums[cell + 4];
                if (area <= 0) throw new InvalidDataException("Uncovered mask mip cell.");
                if (passed > 0) {
                    // Coverage times 255, rounded half up; a fully passing cell is exactly 255.
                    byte alpha = (byte)((510L * passed + area) / (2L * area));
                    // A cell whose coverage rounds to alpha 0 is invisible: carry no RGB, so alpha 0 always means RGB 0.
                    if (alpha > 0) {
                        bytes[pixel] = Round(sums[cell], passed);
                        bytes[pixel + 1] = Round(sums[cell + 1], passed);
                        bytes[pixel + 2] = Round(sums[cell + 2], passed);
                        bytes[pixel + 3] = alpha;
                    }
                }
            }
            levels.Add(new TextureMip(w, h, ImmutableArray.CreateRange(bytes)));
            if (w == 1 && h == 1) break;
            int parentW = Math.Max(1, w / 2), parentH = Math.Max(1, h / 2);
            var parent = new long[parentW * parentH * 5];
            for (int y = 0; y < h; ++y)
                for (int x = 0; x < w; ++x) {
                    int source = (y * w + x) * 5;
                    int target = (Math.Min(y / 2, parentH - 1) * parentW + Math.Min(x / 2, parentW - 1)) * 5;
                    for (int c = 0; c < 5; ++c) parent[target + c] += sums[source + c];
                }
            sums = parent; w = parentW; h = parentH;
        }
        levels.Reverse();
        var chain = levels.ToImmutable();
        TextureMipBuilder.ValidateLevels(chain, maximumAxis);
        return new MaskVariant(threshold, chain);
    }

    private static byte Round(long sum, long divisor) => (byte)Math.Clamp((2 * sum + divisor) / (2 * divisor), 0, 255);

    private static int PowerOfTwoAtMost(int value) {
        if (value < 1) return 1;
        int power = 1;
        while (power <= value / 2) power *= 2;
        return power;
    }
}
