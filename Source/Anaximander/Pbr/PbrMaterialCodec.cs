using System;
using System.Buffers.Binary;
using System.IO;

namespace Anaximander;

/// <summary>
/// The processed store's value for a checked PBR material (kind <see cref="ProcessedKinds.PbrMaterial"/>, ADR 0083): the values
/// <see cref="PbrMaterialDocument.TryRead"/> produced, keyed by the material's asset id, never the document itself. A material with factors
/// only is 44 bytes; each texture adds 16 and each transform other than the default 20.
/// <para>
/// Layout, little-endian: a format byte (1); flags (bit 0 double-sided, 1 and 2 the two <c>extras</c> flags, bits 4 to 7 the slots that name a
/// texture); the alpha mode; the slots whose transform is not the default (bits 0 to 3); ten singles (base colour RGBA, emissive RGB, metallic,
/// roughness, alpha cutoff); then a 16-byte id per named texture and five singles (offset, scale, rotation) per transform, in slot order.
/// </para>
/// Decoding checks everything the reader guarantees (finite numbers, factors and cutoff within 0 to 1, transform components within the reader's
/// bound, a known alpha mode, the exact length) and throws <see cref="InvalidDataException"/> otherwise, which discards the region file.
/// </summary>
internal static class PbrMaterialCodec {
    private const byte Format = 1;
    private const int HeaderBytes = 4, FactorCount = 10;

    internal static byte[] Encode(PbrMaterialValues values) {
        ArgumentNullException.ThrowIfNull(values);
        int textures = 0, transforms = 0, textureCount = 0, transformCount = 0;
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot) {
            if (values.TextureIds[slot] != Guid.Empty) { textures |= 1 << slot; ++textureCount; }
            if (!values.Transforms[slot].IsDefault) { transforms |= 1 << slot; ++transformCount; }
        }
        var bytes = new byte[HeaderBytes + 4 * FactorCount + 16 * textureCount + 20 * transformCount];
        bytes[0] = Format;
        bytes[1] = (byte)((values.DoubleSided ? 1 : 0) | (values.OverrideAlphaMode ? 2 : 0) | (values.OverrideDoubleSided ? 4 : 0) | textures << 4);
        bytes[2] = checked((byte)values.AlphaMode);
        bytes[3] = (byte)transforms;
        int at = HeaderBytes;
        void Single(float value) { BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(at), value); at += 4; }
        foreach (float value in values.BaseColor) Single(value);
        foreach (float value in values.Emissive) Single(value);
        Single(values.Metallic); Single(values.Roughness); Single(values.AlphaCutoff);
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot)
            if ((textures & 1 << slot) != 0) { values.TextureIds[slot].TryWriteBytes(bytes.AsSpan(at)); at += 16; }
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot)
            if ((transforms & 1 << slot) != 0) {
                var t = values.Transforms[slot];
                Single(t.OffsetX); Single(t.OffsetY); Single(t.ScaleX); Single(t.ScaleY); Single(t.Rotation);
            }
        // What is written must read back: a value the decoder would refuse is never stored.
        Decode(bytes);
        return bytes;
    }

    internal static PbrMaterialValues Decode(ReadOnlySpan<byte> bytes) {
        if (bytes.Length < HeaderBytes + 4 * FactorCount || bytes[0] != Format) throw new InvalidDataException("Invalid stored PBR material.");
        int flags = bytes[1], textures = flags >> 4, transforms = bytes[3];
        if ((flags & 0x08) != 0 || transforms > 0x0F || bytes[2] > PbrMaterialValues.AlphaMask) throw new InvalidDataException("Invalid stored PBR material.");
        int expected = HeaderBytes + 4 * FactorCount + 16 * System.Numerics.BitOperations.PopCount((uint)textures) + 20 * System.Numerics.BitOperations.PopCount((uint)transforms);
        if (bytes.Length != expected) throw new InvalidDataException("Invalid stored PBR material length.");
        var values = new PbrMaterialValues {
            DoubleSided = (flags & 1) != 0, OverrideAlphaMode = (flags & 2) != 0, OverrideDoubleSided = (flags & 4) != 0, AlphaMode = bytes[2],
        };
        int at = HeaderBytes;
        float Single(ReadOnlySpan<byte> source, float limit) {
            float value = BinaryPrimitives.ReadSingleLittleEndian(source[at..]); at += 4;
            if (!float.IsFinite(value) || value < -limit || value > limit) throw new InvalidDataException("Invalid stored PBR material number.");
            return value;
        }
        float Unit(ReadOnlySpan<byte> source) {
            float value = Single(source, 1f);
            if (value < 0) throw new InvalidDataException("Invalid stored PBR material factor.");
            return value;
        }
        for (int i = 0; i < 4; ++i) values.BaseColor[i] = Unit(bytes);
        for (int i = 0; i < 3; ++i) values.Emissive[i] = Unit(bytes);
        values.Metallic = Unit(bytes); values.Roughness = Unit(bytes); values.AlphaCutoff = Unit(bytes);
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot)
            if ((textures & 1 << slot) != 0) {
                var id = new Guid(bytes.Slice(at, 16)); at += 16;
                if (id == Guid.Empty) throw new InvalidDataException("Invalid stored PBR material texture.");
                values.TextureIds[slot] = id;
            }
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot)
            if ((transforms & 1 << slot) != 0) {
                float limit = PbrOverrideBlob.MaxTransformMagnitude;
                var t = new PbrTransform(Single(bytes, limit), Single(bytes, limit), Single(bytes, limit), Single(bytes, limit), Single(bytes, limit));
                if (t.IsDefault) throw new InvalidDataException("Invalid stored PBR material transform.");
                values.Transforms[slot] = t;
            }
        return values;
    }
}
