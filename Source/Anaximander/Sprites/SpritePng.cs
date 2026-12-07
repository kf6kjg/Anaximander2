using System;
using System.Buffers.Binary;
using System.IO;

namespace Anaximander.Sprites;

/// <summary>
/// What a viewer needs to shadow a live sprite (ADR 0057), carried in the sprite's own PNG as a private ancillary chunk <c>anXs</c>,
/// so the image, its light and its cache entry stay one object and every PNG reader still decodes the picture. Big-endian layout:
/// version (1 byte, 1); the direction toward the light, east, north and up, each a signed 16-bit fraction of 32767; the shadow's
/// opacity over sRGB (1 byte); the tallest height above the object's base in centimeters (16 bits); then one byte per image pixel,
/// rows north first, the height of the pixel's top surface as a fraction of 255 of that tallest height.
/// </summary>
internal static class SpritePng {
    internal const byte Version = 1;
    internal const int HeaderBytes = 10;
    private static ReadOnlySpan<byte> ChunkType => "anXs"u8;
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] CrcTable = BuildCrcTable();

    internal sealed record Light(double SunEast, double SunNorth, double SunUp, byte ShadowAlpha, double HeightM, byte[] Heights);

    /// <summary>The PNG with the light chunk inserted before its final IEND chunk.</summary>
    internal static byte[] WithLight(byte[] png, double sunEast, double sunNorth, double sunUp, byte shadowAlpha, double heightM, byte[] heights) {
        if (png.Length < Signature.Length + 12 || !png.AsSpan(0, Signature.Length).SequenceEqual(Signature)
            || !png.AsSpan(png.Length - 8, 4).SequenceEqual("IEND"u8)) throw new InvalidDataException("Not a complete PNG.");
        static short Unit(double value) => (short)Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, -1, 1) * short.MaxValue);
        var data = new byte[HeaderBytes + heights.Length];
        data[0] = Version;
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(1), Unit(sunEast));
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(3), Unit(sunNorth));
        BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(5), Unit(sunUp));
        data[7] = shadowAlpha;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8), (ushort)Math.Clamp(Math.Round(heightM * 100), 0, ushort.MaxValue));
        heights.CopyTo(data, HeaderBytes);

        var result = new byte[png.Length + 12 + data.Length];
        int end = png.Length - 12;
        png.AsSpan(0, end).CopyTo(result);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(end), (uint)data.Length);
        ChunkType.CopyTo(result.AsSpan(end + 4));
        data.CopyTo(result, end + 8);
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(end + 8 + data.Length), Crc(result.AsSpan(end + 4, 4 + data.Length)));
        png.AsSpan(end).CopyTo(result.AsSpan(end + 12 + data.Length));
        return result;
    }

    /// <summary>The light chunk of a sprite PNG, or null when it has none.</summary>
    internal static Light ReadLight(byte[] png) {
        int at = Signature.Length;
        while (at + 12 <= png.Length) {
            int length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at)));
            if (at + 12 + length > png.Length) return null;
            if (png.AsSpan(at + 4, 4).SequenceEqual(ChunkType)) {
                var data = png.AsSpan(at + 8, length).ToArray();
                if (length < HeaderBytes || data[0] != Version) return null;
                double Unit(int offset) => BinaryPrimitives.ReadInt16BigEndian(data.AsSpan(offset)) / (double)short.MaxValue;
                return new Light(Unit(1), Unit(3), Unit(5), data[7], BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8)) / 100d, data[HeaderBytes..]);
            }
            at += 12 + length;
        }
        return null;
    }

    private static uint Crc(ReadOnlySpan<byte> bytes) {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in bytes) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }

    private static uint[] BuildCrcTable() {
        var table = new uint[256];
        for (uint n = 0; n < 256; ++n) {
            uint c = n;
            for (int k = 0; k < 8; ++k) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
