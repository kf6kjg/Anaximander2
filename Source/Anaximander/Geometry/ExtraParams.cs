using System;
using System.Buffers.Binary;

namespace Anaximander.Geometry;

internal readonly record struct SculptReference(Guid Asset, byte Type, bool Mirror, bool Invert);

internal static class ExtraParams {
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out SculptReference? sculpt) {
        sculpt = null;
        if (bytes.IsEmpty) return true;
        if (bytes.Length > 65536) return false;
        int count = bytes[0]; bytes = bytes[1..];
        if (count > 64) return false;
        for (int i = 0; i < count; ++i) {
            if (bytes.Length < 6) return false;
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]);
            bytes = bytes[6..];
            if (length > bytes.Length) return false;
            var value = bytes[..(int)length]; bytes = bytes[(int)length..];
            if (kind != 0x30) continue;
            if (sculpt.HasValue || value.Length != 17) return false;
            byte type = (byte)(value[16] & 0x3f);
            Guid asset = new(value[..16], bigEndian: true);
            if (type is < 1 or > 5 || asset == Guid.Empty) return false;
            sculpt = new SculptReference(asset, type, (value[16] & 0x80) != 0, (value[16] & 0x40) != 0);
        }
        return bytes.IsEmpty;
    }
}
