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

/// <summary>
/// A prim's light-image parameter (kind 0x40), read the way the viewer reads it (Firestorm 26.5.0 <c>LLLightImageParams</c>; ADR 0047):
/// a texture UUID, then FOV (radians), focus and ambiance as little-endian floats, each field kept at its default when the entry is too
/// short for it. Nothing is range-checked or required to be finite here; <see cref="ExtraParams.TryReadLight"/> applies the map's rule.
/// </summary>
internal readonly record struct LightImageParams(Guid Texture, float Fov, float Focus, float Ambiance) {
    /// <summary>The viewer's defaults (<c>LLLightImageParams</c> constructor): a null texture, FOV pi/2, focus 0 and ambiance 0.</summary>
    internal static readonly LightImageParams Default = new(Guid.Empty, MathF.PI * 0.5f, 0f, 0f);
    /// <summary>The viewer treats a light as a projector exactly when the texture is not null (<c>isLightSpotlight</c>).</summary>
    internal bool IsProjector => Texture != Guid.Empty;
    internal bool IsFinite => float.IsFinite(Fov) && float.IsFinite(Focus) && float.IsFinite(Ambiance);
}

internal static class ExtraParams {
    internal const ushort SculptKind = 0x30, LightKind = 0x20, LightImageKind = 0x40;
    /// <summary>The render-material parameter (the viewers' <c>PARAMS_RENDER_MATERIAL</c>): where Halcyon carries a face's PBR material (ADR 0083).</summary>
    internal const ushort RenderMaterialKind = 0x80;
    /// <summary>The light-image parameter: a 16-byte texture UUID then three little-endian floats (FOV, focus, ambiance).</summary>
    internal const int LightImageTextureLength = 16, LightImageLength = 28;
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
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out SculptReference? sculpt, out PrimLightParams? light) =>
        TryRead(bytes, out sculpt, out light, out _);

    /// <summary>
    /// As <see cref="TryRead(ReadOnlySpan{byte}, out SculptReference?, out PrimLightParams?)"/>, and also the light-image parameter (0x40),
    /// or null when the blob has none. It is read as the viewer reads it (<c>LLViewerObject::unpackParameterEntry</c> unpacks every entry
    /// into the object's one parameter block, ignoring <c>unpack</c>'s result; <c>LLLightImageParams::unpack</c> reads the UUID and then the
    /// three floats, and <c>LLDataPackerBinaryBuffer</c> skips a field the remaining bytes cannot hold): starting from
    /// <see cref="LightImageParams.Default"/>, each entry overwrites the texture when it has at least 16 bytes and then the three floats when
    /// 12 more bytes follow; an entry of 12 to 15 bytes, too short for the UUID, overwrites the floats from its first 12 bytes, because the
    /// skipped UUID does not move the viewer's cursor. Extra bytes are ignored. So a repeated entry is laid over the earlier ones and the
    /// last entry long enough for a field wins it. No value is validated. A light-image parameter never refuses the blob.
    /// </summary>
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out SculptReference? sculpt, out PrimLightParams? light, out LightImageParams? lightImage) =>
        TryRead(bytes, out sculpt, out light, out lightImage, out _);

    /// <summary>
    /// As the four-value overload, and also the render-material parameter (0x80), read as Halcyon reads it (ADR 0083, <see cref="PbrFaceSet.TryRead"/>):
    /// <paramref name="pbr"/> is the faces that name a PBR material, or <see cref="PbrFaceSet.Empty"/>. A render-material parameter that is not the
    /// size its count byte says, or whose count is 0 or above 14, is ignored (Halcyon would never have written it), and a later valid one replaces an
    /// earlier. It never refuses the blob.
    /// </summary>
    internal static bool TryRead(ReadOnlySpan<byte> bytes, out SculptReference? sculpt, out PrimLightParams? light, out LightImageParams? lightImage, out PbrFaceSet pbr) {
        sculpt = null;
        light = null;
        lightImage = null;
        pbr = PbrFaceSet.Empty;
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
            if (kind == RenderMaterialKind) {
                if (PbrFaceSet.TryRead(value, out var faces)) pbr = faces;
                continue;
            }
            if (kind == LightKind) {
                if (found.HasValue || lightSpoiled || !TryReadLight(value, out var parsed)) { lightSpoiled = true; found = null; }
                else found = parsed;
                continue;
            }
            if (kind == LightImageKind) {
                // The viewer's packer reads the UUID only when 16 bytes remain and then the vector only when 12 remain after its cursor,
                // which a skipped UUID did not move: an entry of 12 to 15 bytes sets the three floats from its first 12 bytes.
                var image = lightImage ?? LightImageParams.Default;
                int cursor = 0;
                if (value.Length >= LightImageTextureLength) {
                    image = image with { Texture = new Guid(value[..LightImageTextureLength], bigEndian: true) };
                    cursor = LightImageTextureLength;
                }
                if (value.Length - cursor >= LightImageLength - LightImageTextureLength)
                    image = image with {
                        Fov = BinaryPrimitives.ReadSingleLittleEndian(value[cursor..]),
                        Focus = BinaryPrimitives.ReadSingleLittleEndian(value[(cursor + 4)..]),
                        Ambiance = BinaryPrimitives.ReadSingleLittleEndian(value[(cursor + 8)..]),
                    };
                lightImage = image;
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

    /// <summary>
    /// Whether a prim shines on the map, and how (ADR 0047). False, no light: the blob is refused, it has no usable light parameter (0x20; a
    /// light-image parameter alone is no light, as the viewer's <c>getIsLight</c> reads only the light parameter), or it is a projector with a
    /// non-finite FOV, focus or ambiance (the viewer's output is then undefined or empty; the map gives no light). True with a null
    /// <paramref name="projector"/>: an ordinary point light, also when a light-image parameter is present with a null texture (its other
    /// values are then never used, so they are not judged). True with a <paramref name="projector"/>: a textured frustum light.
    /// </summary>
    internal static bool TryReadLight(ReadOnlySpan<byte> bytes, out PrimLightParams light, out LightImageParams? projector) {
        light = default;
        projector = null;
        if (!TryRead(bytes, out _, out var found, out var image) || found is not PrimLightParams parsed) return false;
        if (image is LightImageParams candidate && candidate.IsProjector) {
            if (!candidate.IsFinite) return false;
            projector = candidate;
        }
        light = parsed;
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
