using System;
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO;

namespace Anaximander;

internal static class TextureSummaryCodec {
    private const int HeaderBytes = 13;
    internal const int MaximumBytes = HeaderBytes + 6 * 2 + 5460;
    private static ReadOnlySpan<byte> Magic => "TXM2"u8;

    internal static byte[] Encode(Texture texture) {
        TextureMipBuilder.ValidateLevels(texture.Levels);
        int size = HeaderBytes;
        foreach (var level in texture.Levels) size += 2 + level.Pixels.Length;
        var bytes = new byte[size];
        Magic.CopyTo(bytes);
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(4), texture.OpaqueShare);
        bytes[12] = (byte)texture.Levels.Length;
        int cursor = HeaderBytes;
        foreach (var level in texture.Levels) {
            bytes[cursor++] = (byte)level.Width; bytes[cursor++] = (byte)level.Height;
            level.Pixels.AsSpan().CopyTo(bytes.AsSpan(cursor)); cursor += level.Pixels.Length;
        }
        return bytes;
    }

    internal static Texture Decode(ReadOnlySpan<byte> bytes) {
        if (bytes.Length < HeaderBytes + 6 || bytes.Length > MaximumBytes || !bytes[..4].SequenceEqual(Magic))
            throw new InvalidDataException("Invalid texture mip payload.");
        double opaque = BinaryPrimitives.ReadDoubleLittleEndian(bytes[4..]);
        if (!double.IsFinite(opaque) || opaque < 0 || opaque > 1) throw new InvalidDataException("Invalid texture coverage.");
        int count = bytes[12];
        if (count < 1 || count > 6) throw new InvalidDataException("Invalid texture mip count.");
        var levels = ImmutableArray.CreateBuilder<TextureMip>(count);
        int cursor = HeaderBytes;
        for (int i = 0; i < count; ++i) {
            if (bytes.Length - cursor < 2) throw new InvalidDataException("Truncated texture mip.");
            int width = bytes[cursor++], height = bytes[cursor++];
            if (width < 1 || height < 1 || width > 32 || height > 32) throw new InvalidDataException("Invalid texture mip extent.");
            int length = width * height * 4;
            if (length > bytes.Length - cursor) throw new InvalidDataException("Truncated texture mip pixels.");
            levels.Add(new TextureMip(width, height, ImmutableArray.CreateRange(bytes.Slice(cursor, length).ToArray())));
            cursor += length;
        }
        if (cursor != bytes.Length) throw new InvalidDataException("Trailing texture mip bytes.");
        return new Texture(levels.MoveToImmutable(), opaque);
    }
}
