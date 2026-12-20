using System;
using Anaximander.Eep;

namespace Anaximander;

/// <summary>
/// One PBR face's effective material made ready to draw (ADR 0083): what the sampler needs (the base colour
/// texture, its <c>KHR_texture_transform</c>, the quantized base colour factor and the alpha mode's coverage rule) and what the light stage needs
/// (<see cref="Shading"/>). Built only by <see cref="TryCreate"/>, which refuses what this code cannot draw with certainty. Immutable.
/// <para>
/// From Firestorm <c>f73fec741f</c> (read, not copied):
/// </para>
/// <list type="bullet">
/// <item>The base colour factor travels as the vertex colour, an <c>LLColor4U</c> (<c>llface.cpp</c> 1459-1467), rounded as
/// <c>LLColor4::operator LLColor4U</c> rounds (<c>v4color.cpp</c> 128-134: <c>ll_round(f * 255)</c>, <c>floor(x + 0.5)</c> in single
/// precision, clamped), so all four channels are quantized to bytes; the metallic, roughness and emissive factors are uniforms and are not
/// (<c>llfetchedgltfmaterial.cpp</c> 137-143).</item>
/// <item>Alpha modes (<c>llfetchedgltfmaterial.cpp</c> 71-94; <c>class1/deferred/pbropaqueF.glsl</c> 72-80): <c>OPAQUE</c> sets the minimum
/// alpha to -1, so no texel is ever discarded; <c>MASK</c> discards where <c>texture.a * vertex.a &lt; cutoff</c>; <c>BLEND</c> goes to the
/// alpha pass, and a face whose factor alpha is 0 is not drawn at all (<c>llvovolume.cpp</c> 6334-6340).</item>
/// <item>A missing base colour texture binds white (<c>llfetchedgltfmaterial.cpp</c> 97-104), so the factor alone shows.</item>
/// </list>
/// </summary>
internal sealed class PbrFaceMaterial {
    /// <summary>The alpha mode as drawn.</summary>
    internal int AlphaMode { get; }
    /// <summary>The base colour texture, or <see cref="Guid.Empty"/> for none (white).</summary>
    internal Guid BaseTexture { get; }
    /// <summary>The base colour texture's transform.</summary>
    internal PbrTransform BaseTransform { get; }
    /// <summary>The metallic-roughness (red occlusion, green roughness, blue metallic), emissive and normal textures, or <see cref="Guid.Empty"/> for none.</summary>
    internal Guid MetallicRoughnessTexture { get; }
    internal Guid EmissiveTexture { get; }
    internal Guid NormalTexture { get; }
    internal PbrTransform MetallicRoughnessTransform { get; }
    internal PbrTransform EmissiveTransform { get; }
    internal PbrTransform NormalTransform { get; }
    /// <summary>The base colour factor as the vertex colour carries it: red, green, blue and alpha bytes (linear).</summary>
    internal byte FactorRed { get; }
    internal byte FactorGreen { get; }
    internal byte FactorBlue { get; }
    internal byte FactorAlpha { get; }
    /// <summary>For <c>MASK</c>: the smallest texel alpha byte that passes (see <see cref="MaskThreshold"/>); 0 for the other modes.</summary>
    internal byte Threshold { get; }
    /// <summary>What the light stage reads for every fragment of the face.</summary>
    internal PbrFaceShading Shading { get; }

    private PbrFaceMaterial(int mode, Guid baseTexture, PbrTransform transform, byte r, byte g, byte b, byte a, byte threshold, PbrFaceShading shading,
            PbrMaterialValues values) {
        AlphaMode = mode; BaseTexture = baseTexture; BaseTransform = transform;
        FactorRed = r; FactorGreen = g; FactorBlue = b; FactorAlpha = a; Threshold = threshold; Shading = shading;
        MetallicRoughnessTexture = values.TextureIds[PbrMaterialValues.MetallicRoughnessSlot];
        EmissiveTexture = values.TextureIds[PbrMaterialValues.EmissiveSlot];
        NormalTexture = values.TextureIds[PbrMaterialValues.NormalSlot];
        MetallicRoughnessTransform = values.Transforms[PbrMaterialValues.MetallicRoughnessSlot];
        EmissiveTransform = values.Transforms[PbrMaterialValues.EmissiveSlot];
        NormalTransform = values.Transforms[PbrMaterialValues.NormalSlot];
    }

    /// <summary>The viewer's <c>ll_round(value * 255)</c> clamped to a byte (single precision, as <c>LLColor4U</c> is built).</summary>
    internal static byte FactorByte(float value) {
        float scaled = value * 255f;
        if (float.IsNaN(scaled)) return 0;
        return (byte)Math.Clamp((int)MathF.Floor(scaled + 0.5f), 0, 255);
    }

    /// <summary>
    /// <c>MASK</c>'s coverage rule folded into one texel threshold: the smallest byte <c>t</c> from 1 with <c>(t / 255) * (aF / 255) &gt;= cutoff</c>
    /// in single precision (the shader's <c>basecolor.a &lt; minimum_alpha</c> discards), or null when no texel can pass (the face is not drawn).
    /// A texel alpha of 0 never counts as passing, as ADR 0030's mask variants never let it.
    /// </summary>
    internal static byte? MaskThreshold(byte factorAlpha, float cutoff) {
        float factor = factorAlpha / 255f;
        for (int t = 1; t <= 255; ++t)
            if (t / 255f * factor >= cutoff) return (byte)t;
        return null;
    }

    /// <summary>
    /// The effective material (document merged with its face's override) made drawable, or null with a fixed reason when this code cannot draw
    /// it with certainty: the override-to-none id left on any slot, an unknown alpha mode, a <c>MASK</c> nothing can pass, a <c>BLEND</c> whose factor
    /// alpha is 0 and a transform that is not finite. The data textures (normal, metallic-roughness, emissive) are named, not read, here.
    /// </summary>
    internal static PbrFaceMaterial TryCreate(PbrMaterialValues values, out string reason) {
        ArgumentNullException.ThrowIfNull(values);
        reason = null;
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot)
            if (values.TextureIds[slot] == PbrMaterialValues.OverrideToNoTexture) { reason = "a texture slot holds the override-to-none id"; return null; }
        int mode = values.AlphaMode;
        if (mode is not (PbrMaterialValues.AlphaOpaque or PbrMaterialValues.AlphaBlend or PbrMaterialValues.AlphaMask)) { reason = "the alpha mode is unknown"; return null; }
        byte r = FactorByte(values.BaseColor[0]), g = FactorByte(values.BaseColor[1]), b = FactorByte(values.BaseColor[2]), a = FactorByte(values.BaseColor[3]);
        byte threshold = 0;
        if (mode == PbrMaterialValues.AlphaMask) {
            if (MaskThreshold(a, values.AlphaCutoff) is not byte t) { reason = "no texel can pass the mask"; return null; }
            threshold = t;
        }
        if (mode == PbrMaterialValues.AlphaBlend && a == 0) { reason = "a blended face with factor alpha 0 is not drawn"; return null; }
        var transform = values.Transforms[PbrMaterialValues.BaseColorSlot];
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot) {
            var t = values.Transforms[slot];
            if (!float.IsFinite(t.OffsetX) || !float.IsFinite(t.OffsetY) || !float.IsFinite(t.ScaleX) || !float.IsFinite(t.ScaleY) || !float.IsFinite(t.Rotation)) {
                reason = "a texture transform is not finite"; return null;
            }
        }
        var shading = new PbrFaceShading(Clamp01(values.Metallic), Clamp01(values.Roughness),
            new Vec3(Floor(values.Emissive[0]), Floor(values.Emissive[1]), Floor(values.Emissive[2])),
            mode == PbrMaterialValues.AlphaBlend ? PbrLightPass.Forward : PbrLightPass.Deferred);
        return new PbrFaceMaterial(mode, values.TextureIds[PbrMaterialValues.BaseColorSlot], transform, r, g, b, a, threshold, shading, values);
    }

    private static double Clamp01(float value) => float.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
    private static double Floor(float value) => float.IsNaN(value) ? 0 : Math.Max(value, 0);
}

/// <summary>
/// The per-face part of a PBR fragment's material sample (the side table of ADR 0083): every fragment of a face shares it, and
/// the fragment adds its own base colour (its texel times the factor) and normal. Without data textures metallic, roughness, occlusion (1) and
/// emissive are the factors; with them (<see cref="Data"/>) the factors multiply each fragment's texels (<see cref="PbrTriangleFrame"/>).
/// <see cref="Pass"/> is the viewer pass that lights the face (<c>BLEND</c> is forward).
/// </summary>
internal sealed record PbrFaceShading(double Metallic, double Roughness, Vec3 Emissive, PbrLightPass Pass, PbrDataSampler Data = null) {
    /// <summary>The sample of one fragment: its linear base colour and shading normal with the face's factors.</summary>
    internal PbrSample Sample(Vec3 linearBase, Vec3 normal) => new(linearBase, Metallic, Roughness, 1, Emissive, normal);

    /// <summary>The sample of one fragment of a face with data textures: its linear base colour with the fragment's data terms.</summary>
    internal PbrSample Sample(Vec3 linearBase, in PbrFragmentData data) => new(linearBase, data.Metallic, data.Roughness, data.Occlusion, data.Emissive, data.Normal);
}
