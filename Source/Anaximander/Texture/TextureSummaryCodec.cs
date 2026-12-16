using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;

namespace Anaximander;

/// <summary>
/// Stored form of a texture's mip chain: the colour summary (processed kind 1, magic <c>TXM2</c>, at most 32 per axis, ADR 0027) and the
/// terrain slots' detail chain (kind 5, magic <c>TXD1</c>, at most 64 per axis, ADR 0065), in one layout: magic, opaque share, level count,
/// then each level's width, height and RGBA bytes.
/// </summary>
internal static class TextureSummaryCodec {
    private const int HeaderBytes = 13;
    internal const int MaximumBytes = HeaderBytes + 6 * 2 + 5460;
    /// <summary>The largest terrain detail payload: 7 levels, 64 x 64 down to 1 x 1.</summary>
    internal const int MaximumDetailBytes = HeaderBytes + 7 * 2 + 21844;
    private static ReadOnlySpan<byte> Magic => "TXM2"u8;
    private static ReadOnlySpan<byte> DetailMagic => "TXD1"u8;

    internal static byte[] Encode(Texture texture) => Encode(texture, Magic, TextureMipBuilder.MaximumAxis);

    internal static Texture Decode(ReadOnlySpan<byte> bytes) => Decode(bytes, Magic, TextureMipBuilder.MaximumAxis, MaximumBytes);

    /// <summary>A terrain slot's detail chain (processed kind 5).</summary>
    internal static byte[] EncodeDetail(Texture texture) => Encode(texture, DetailMagic, ViewerTerrain.TerrainDetail.MaximumAxis);

    internal static Texture DecodeDetail(ReadOnlySpan<byte> bytes) => Decode(bytes, DetailMagic, ViewerTerrain.TerrainDetail.MaximumAxis, MaximumDetailBytes);

    private static byte[] Encode(Texture texture, ReadOnlySpan<byte> magic, int maximumAxis) {
        TextureMipBuilder.ValidateLevels(texture.Levels, maximumAxis);
        int size = HeaderBytes;
        foreach (var level in texture.Levels) size += 2 + level.Pixels.Length;
        var bytes = new byte[size];
        magic.CopyTo(bytes);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(4), texture.OpaqueShare);
        bytes[12] = (byte)texture.Levels.Length;
        int cursor = HeaderBytes;
        foreach (var level in texture.Levels) {
            bytes[cursor++] = (byte)level.Width; bytes[cursor++] = (byte)level.Height;
            level.Pixels.AsSpan().CopyTo(bytes.AsSpan(cursor)); cursor += level.Pixels.Length;
        }
        return bytes;
    }

    private static Texture Decode(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> magic, int maximumAxis, int maximumBytes) {
        if (bytes.Length < HeaderBytes + 6 || bytes.Length > maximumBytes || !bytes[..4].SequenceEqual(magic))
            throw new InvalidDataException("Invalid texture mip payload.");
        double opaque = BinaryPrimitives.ReadDoubleLittleEndian(bytes[4..]);
        if (!double.IsFinite(opaque) || opaque < 0 || opaque > 1) throw new InvalidDataException("Invalid texture coverage.");
        int count = bytes[12];
        if (count < 1 || count > TextureMipBuilder.LevelsFor(maximumAxis)) throw new InvalidDataException("Invalid texture mip count.");
        var levels = ImmutableArray.CreateBuilder<TextureMip>(count);
        int cursor = HeaderBytes;
        for (int i = 0; i < count; ++i) {
            if (bytes.Length - cursor < 2) throw new InvalidDataException("Truncated texture mip.");
            int width = bytes[cursor++], height = bytes[cursor++];
            if (width < 1 || height < 1 || width > maximumAxis || height > maximumAxis) throw new InvalidDataException("Invalid texture mip extent.");
            int length = width * height * 4;
            if (length > bytes.Length - cursor) throw new InvalidDataException("Truncated texture mip pixels.");
            levels.Add(new TextureMip(width, height, ImmutableArray.CreateRange(bytes.Slice(cursor, length).ToArray())));
            cursor += length;
        }
        if (cursor != bytes.Length) throw new InvalidDataException("Trailing texture mip bytes.");
        return new Texture(levels.MoveToImmutable(), opaque, maximumAxis);
    }
}
