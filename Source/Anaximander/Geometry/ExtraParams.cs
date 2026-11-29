using System;
using System.Buffers.Binary;

namespace Anaximander.Geometry;

internal readonly record struct SculptReference(Guid Asset, byte Type, bool Mirror, bool Invert);

/// <summary>
/// A prim's light parameter (kind 0x20), validated. Colour channels and intensity are the wire bytes divided by 255 and are
/// <b>linear</b> values: the viewer stores them with <c>setLinearColor</c> and multiplies the colour by the intensity as is
/// (Firestorm 26.5.0 <c>llprimitive.cpp</c> <c>LLLightParams::unpack</c>, <c>llvovolume.cpp</c> <c>getLightLinearColor</c>). Radius,
/// cutoff and falloff are clamped to the viewer's limits (0..20 m, 0..180, 0..2); non-finite values refuse the parameter.
/// </summary>
internal readonly record struct PrimLightParams(float Red, float Green, float Blue, float Intensity, float Radius, float Cutoff, float Falloff) {
    internal const float MaxRadius = 20f, MaxCutoff = 180f, MaxFalloff = 2f;
}

internal static class ExtraParams {
    internal const ushort SculptKind = 0x30, LightKind = 0x20;
    /// <summary>The light parameter is 16 bytes: R, G, B and intensity bytes, then little-endian float radius, cutoff and falloff.</summary>
    internal const int LightLength = 16;

    /// <summary>Reads the sculpt parameter only. Lights are ignored here, so a prim with an unusable light parameter still draws as before.</summary>
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out SculptReference? sculpt) => TryRead(bytes, out sculpt, out _);

    /// <summary>
    /// Reads the sculpt (0x30) and light (0x20) parameters from the bounded <c>ExtraParams</c> blob. The framing and the sculpt
    /// parameter are judged exactly as before (a malformed one refuses the blob). A light parameter that is malformed, truncated,
    /// of the wrong length, repeated or holds a non-finite float never refuses the blob: <paramref name="light"/> is simply null,
    /// so such a prim keeps rendering as it did when lights were not read.
    /// </summary>
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out SculptReference? sculpt, out PrimLightParams? light) {
        sculpt = null;
        light = null;
        if (bytes.IsEmpty) return true;
        if (bytes.Length > 65536) return false;
        int count = bytes[0]; bytes = bytes[1..];
        if (count > 64) return false;
        PrimLightParams? found = null;
        bool lightSpoiled = false;
        for (int i = 0; i < count; ++i) {
            if (bytes.Length < 6) return false;
            ushort kind = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(bytes[2..]);
            bytes = bytes[6..];
            if (length > bytes.Length) return false;
            var value = bytes[..(int)length]; bytes = bytes[(int)length..];
            if (kind == LightKind) {
                if (found.HasValue || lightSpoiled || !TryReadLight(value, out var parsed)) { lightSpoiled = true; found = null; }
                else found = parsed;
                continue;
            }
            if (kind != SculptKind) continue;
            if (sculpt.HasValue || value.Length != 17) return false;
            byte type = (byte)(value[16] & 0x3f);
            Guid asset = new(value[..16], bigEndian: true);
            if (type is < 1 or > 5 || asset == Guid.Empty) return false;
            sculpt = new SculptReference(asset, type, (value[16] & 0x80) != 0, (value[16] & 0x40) != 0);
        }
        if (!bytes.IsEmpty) return false;
        light = lightSpoiled ? null : found;
        return true;
    }

    private static bool TryReadLight(ReadOnlySpan<byte> value, out PrimLightParams light) {
        light = default;
        if (value.Length != LightLength) return false;
        float radius = BinaryPrimitives.ReadSingleLittleEndian(value[4..]);
        float cutoff = BinaryPrimitives.ReadSingleLittleEndian(value[8..]);
        float falloff = BinaryPrimitives.ReadSingleLittleEndian(value[12..]);
        if (!float.IsFinite(radius) || !float.IsFinite(cutoff) || !float.IsFinite(falloff)) return false;
        light = new PrimLightParams(value[0] / 255f, value[1] / 255f, value[2] / 255f, value[3] / 255f,
            Math.Clamp(radius, 0f, PrimLightParams.MaxRadius), Math.Clamp(cutoff, 0f, PrimLightParams.MaxCutoff),
            Math.Clamp(falloff, 0f, PrimLightParams.MaxFalloff));
        return true;
    }
}
