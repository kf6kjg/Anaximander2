using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;

namespace Anaximander;

/// <summary>
/// Pure, versioned, bounded payload for the mask variants of ONE texture (all used cutoff thresholds in one value, never a
/// manufactured UUID per cutoff). Layout: magic "AXMK", version byte, variant count byte (1..16), then per variant, sorted
/// strictly ascending by threshold: threshold byte (1..255), level count byte (1..6), then per level width byte, height
/// byte and width*height*4 straight RGBA bytes, smallest (1x1) level first. The caller owns framing, checksum, key and
/// processor version, and chooses the persistent key kind (distinct from color summaries). This codec is not connected
/// to the processed region store.
/// Every count and extent is checked against the bytes actually present and the fixed maximum BEFORE anything is
/// allocated; structure (power-of-two extents, complete area-reduction chain) is the color chain's own validation, and
/// each parent's alpha must equal the mean of the cells it reduces (within byte rounding), so a payload cannot carry a
/// coverage that disagrees with its own finer levels.
/// </summary>
internal static class MaskVariantCodec {
    internal const byte Version = 1;
    internal const int MaximumVariants = 16;
    private const int HeaderBytes = 6, VariantHeaderBytes = 2;
    private const int MaximumLevelBytes = 1365 * 4 + 6 * 2; // 1x1 .. 32x32 plus extent bytes
    /// <summary>Largest encoded group; well under the processed store's per-value cap.</summary>
    internal const int MaximumBytes = HeaderBytes + MaximumVariants * (VariantHeaderBytes + MaximumLevelBytes);
    private static ReadOnlySpan<byte> Magic => "AXMK"u8;

    internal static byte[] Encode(IReadOnlyList<MaskVariant> variants) {
        ArgumentNullException.ThrowIfNull(variants);
        if (variants.Count < 1 || variants.Count > MaximumVariants) throw new ArgumentException("Variant count is outside 1..16.", nameof(variants));
        long size = HeaderBytes;
        for (int i = 0; i < variants.Count; ++i) {
            var variant = variants[i] ?? throw new ArgumentException("Null mask variant.", nameof(variants));
            if (variant.Threshold < 1 || (i > 0 && variant.Threshold <= variants[i - 1].Threshold))
                throw new ArgumentException("Variants must have strictly ascending thresholds of at least 1.", nameof(variants));
            Validate(variant.Levels);
            size += VariantHeaderBytes;
            foreach (var level in variant.Levels) size += 2 + level.Pixels.Length;
        }
        if (size > MaximumBytes) throw new ArgumentException("Encoded mask variants exceed the payload bound.", nameof(variants));
        for (int i = 1; i < variants.Count; ++i)
            if (!SameShape(variants[0].Levels, variants[i].Levels)) throw new ArgumentException("Variants of one texture must share one level chain.", nameof(variants));
        var bytes = new byte[size];
        Magic.CopyTo(bytes);
        bytes[4] = Version; bytes[5] = (byte)variants.Count;
        int cursor = HeaderBytes;
        foreach (var variant in variants) {
            bytes[cursor++] = variant.Threshold; bytes[cursor++] = (byte)variant.Levels.Length;
            foreach (var level in variant.Levels) {
                bytes[cursor++] = (byte)level.Width; bytes[cursor++] = (byte)level.Height;
                level.Pixels.AsSpan().CopyTo(bytes.AsSpan(cursor)); cursor += level.Pixels.Length;
            }
        }
        return bytes;
    }

    /// <summary>Decodes or throws <see cref="InvalidDataException"/>.</summary>
    internal static ImmutableArray<MaskVariant> Decode(ReadOnlySpan<byte> bytes) {
        Require(bytes.Length >= HeaderBytes + VariantHeaderBytes + 2 + 4 && bytes.Length <= MaximumBytes
            && bytes[..4].SequenceEqual(Magic), "Invalid mask payload header.");
        Require(bytes[4] == Version, "Unsupported mask payload version.");
        int count = bytes[5];
        Require(count >= 1 && count <= MaximumVariants, "Invalid mask variant count.");
        var variants = ImmutableArray.CreateBuilder<MaskVariant>(count);
        int cursor = HeaderBytes, previous = 0;
        for (int v = 0; v < count; ++v) {
            Require(bytes.Length - cursor >= VariantHeaderBytes, "Truncated mask variant header.");
            int threshold = bytes[cursor++], levelCount = bytes[cursor++];
            Require(threshold >= 1 && threshold > previous, "Mask thresholds are not strictly ascending from 1.");
            previous = threshold;
            Require(levelCount >= 1 && levelCount <= 6, "Invalid mask mip count.");
            var levels = ImmutableArray.CreateBuilder<TextureMip>(levelCount);
            for (int i = 0; i < levelCount; ++i) {
                Require(bytes.Length - cursor >= 2, "Truncated mask mip.");
                int width = bytes[cursor++], height = bytes[cursor++];
                Require(width >= 1 && height >= 1 && width <= TextureMipBuilder.MaximumAxis && height <= TextureMipBuilder.MaximumAxis,
                    "Invalid mask mip extent.");
                int length = width * height * 4;
                Require(length <= bytes.Length - cursor, "Truncated mask mip pixels.");
                levels.Add(new TextureMip(width, height, ImmutableArray.CreateRange(bytes.Slice(cursor, length).ToArray())));
                cursor += length;
            }
            var chain = levels.MoveToImmutable();
            Validate(chain);
            Require(variants.Count == 0 || SameShape(variants[0].Levels, chain), "Variants of one texture do not share one level chain.");
            variants.Add(new MaskVariant((byte)threshold, chain));
        }
        Require(cursor == bytes.Length, "Trailing mask payload bytes.");
        return variants.MoveToImmutable();
    }

    // Structure by the color chain's validation, then alpha reduction consistency and the mask's own invariant that a cell
    // with alpha 0 carries no RGB (rejected texels never contribute color; the builder zeroes RGB when coverage rounds to 0).
    private static void Validate(ImmutableArray<TextureMip> levels) {
        TextureMipBuilder.ValidateLevels(levels);
        foreach (var level in levels)
            for (int i = 0; i < level.Width * level.Height; ++i)
                if (level.Pixels[i * 4 + 3] == 0 && (level.Pixels[i * 4] | level.Pixels[i * 4 + 1] | level.Pixels[i * 4 + 2]) != 0)
                    throw new InvalidDataException("Mask cell with alpha 0 carries RGB.");
        for (int i = levels.Length - 1; i > 0; --i) {
            var fine = levels[i]; var coarse = levels[i - 1];
            int stepX = fine.Width / coarse.Width, stepY = fine.Height / coarse.Height;
            for (int y = 0; y < coarse.Height; ++y)
                for (int x = 0; x < coarse.Width; ++x) {
                    int sum = 0;
                    for (int dy = 0; dy < stepY; ++dy)
                        for (int dx = 0; dx < stepX; ++dx)
                            sum += fine.Pixels[((y * stepY + dy) * fine.Width + x * stepX + dx) * 4 + 3];
                    // Each of the children and the parent is rounded to a byte: the parent is the children's mean within 1.
                    int children = stepX * stepY, parent = coarse.Pixels[(y * coarse.Width + x) * 4 + 3];
                    // Both endpoints are exact: children that all round to 0 have each under half a byte of coverage, so the
                    // mean does too; children that all round to 255 give a mean that rounds to 255.
                    if (Math.Abs(parent * children - sum) > children || sum == 0 && parent != 0 || sum == 255 * children && parent != 255)
                        throw new InvalidDataException("Mask coverage disagrees with its finer levels.");
                }
        }
    }

    // All variants reduce the same source image, so their chains have identical level dimensions.
    private static bool SameShape(ImmutableArray<TextureMip> a, ImmutableArray<TextureMip> b) {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i) if (a[i].Width != b[i].Width || a[i].Height != b[i].Height) return false;
        return true;
    }

    private static void Require(bool condition, string message) {
        if (!condition) throw new InvalidDataException(message);
    }
}
