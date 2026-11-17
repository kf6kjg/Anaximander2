using System;
using System.Buffers.Binary;
using System.Drawing;
using System.IO;

namespace Anaximander;

internal static class TextureSummaryCodec {
    internal static byte[] Encode(Texture texture) {
        var bytes = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, texture.AverageColor.ToArgb());
        BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(4), texture.OpaqueShare);
        return bytes;
    }

    internal static Texture Decode(ReadOnlySpan<byte> bytes) {
        if (bytes.Length != 12) throw new InvalidDataException("Invalid texture summary length.");
        double opaque = BinaryPrimitives.ReadDoubleLittleEndian(bytes[4..]);
        if (!double.IsFinite(opaque) || opaque < 0 || opaque > 1) throw new InvalidDataException("Invalid texture coverage.");
        return new Texture(Color.FromArgb(BinaryPrimitives.ReadInt32LittleEndian(bytes)), opaque);
    }
}
