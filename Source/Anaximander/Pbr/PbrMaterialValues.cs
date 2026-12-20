using System;
using System.Linq;

namespace Anaximander;

/// <summary>One texture's <c>KHR_texture_transform</c> as the viewer reads it: offset, scale and rotation in radians. The defaults are the glTF defaults.</summary>
internal readonly record struct PbrTransform(float OffsetX, float OffsetY, float ScaleX, float ScaleY, float Rotation) {
    internal static readonly PbrTransform Default = new(0f, 0f, 1f, 1f, 0f);
    internal bool IsDefault => this == Default;
}

/// <summary>
/// A PBR material as the viewer holds it once it has read a material asset (<c>LLGLTFMaterial</c>), and the same shape after an override is
/// applied (<see cref="PbrMaterialMerge"/>): four texture ids and their transforms, the factors, the alpha mode and cutoff, double sidedness
/// and the two <c>extras</c> flags. The defaults are the glTF defaults (<c>LLGLTFMaterial::sDefault</c>). A null texture id
/// (<see cref="Guid.Empty"/>) is no texture. The occlusion texture is the metallic-roughness texture (its red channel), as Halcyon writes it.
/// </summary>
internal sealed class PbrMaterialValues {
    /// <summary>The texture slots, in the viewer's order (also the order of an override's fields).</summary>
    internal const int BaseColorSlot = 0, NormalSlot = 1, MetallicRoughnessSlot = 2, EmissiveSlot = 3, SlotCount = 4;
    internal const float DefaultAlphaCutoff = 0.5f;
    /// <summary>The texture id that means "override to no texture" (the viewer's <c>GLTF_OVERRIDE_NULL_UUID</c>).</summary>
    internal static readonly Guid OverrideToNoTexture = new("ffffffff-ffff-ffff-ffff-ffffffffffff");
    internal const int AlphaOpaque = 0, AlphaBlend = 1, AlphaMask = 2;

    internal Guid[] TextureIds { get; } = new Guid[SlotCount];
    internal PbrTransform[] Transforms { get; } = [PbrTransform.Default, PbrTransform.Default, PbrTransform.Default, PbrTransform.Default];
    /// <summary>Red, green, blue, alpha.</summary>
    internal float[] BaseColor { get; } = [1f, 1f, 1f, 1f];
    /// <summary>Red, green, blue.</summary>
    internal float[] Emissive { get; } = [0f, 0f, 0f];
    internal float Metallic { get; set; } = 1f;
    internal float Roughness { get; set; } = 1f;
    /// <summary>0 opaque, 1 blend, 2 mask.</summary>
    internal int AlphaMode { get; set; }
    internal float AlphaCutoff { get; set; } = DefaultAlphaCutoff;
    internal bool DoubleSided { get; set; }
    /// <summary>The <c>extras</c> flag <c>override_alpha_mode</c> (meaningful only in an override).</summary>
    internal bool OverrideAlphaMode { get; set; }
    /// <summary>The <c>extras</c> flag <c>override_double_sided</c>.</summary>
    internal bool OverrideDoubleSided { get; set; }

    internal PbrMaterialValues Copy() {
        var copy = new PbrMaterialValues {
            Metallic = Metallic, Roughness = Roughness, AlphaMode = AlphaMode, AlphaCutoff = AlphaCutoff, DoubleSided = DoubleSided,
            OverrideAlphaMode = OverrideAlphaMode, OverrideDoubleSided = OverrideDoubleSided,
        };
        Array.Copy(TextureIds, copy.TextureIds, SlotCount);
        Array.Copy(Transforms, copy.Transforms, SlotCount);
        Array.Copy(BaseColor, copy.BaseColor, BaseColor.Length);
        Array.Copy(Emissive, copy.Emissive, Emissive.Length);
        return copy;
    }

    internal bool ValueEquals(PbrMaterialValues other) =>
        other != null && TextureIds.SequenceEqual(other.TextureIds) && Transforms.SequenceEqual(other.Transforms)
        && BaseColor.SequenceEqual(other.BaseColor) && Emissive.SequenceEqual(other.Emissive)
        && Metallic == other.Metallic && Roughness == other.Roughness && AlphaMode == other.AlphaMode && AlphaCutoff == other.AlphaCutoff
        && DoubleSided == other.DoubleSided && OverrideAlphaMode == other.OverrideAlphaMode && OverrideDoubleSided == other.OverrideDoubleSided;
}

/// <summary>
/// A material document merged with its face's override, under the viewer's <c>applyOverride</c> rules (<c>llgltfmaterial.cpp</c>). The viewer
/// builds the override as a material of its own (a field present in the override message is set, and a value equal to the glTF default is
/// nudged by an epsilon so that "override to the default" still differs from it) and then applies each field that differs from the default:
/// <list type="bullet">
/// <item>a texture id replaces the material's own, the override-to-no-texture id removes it, and an absent id leaves it;</item>
/// <item>a base colour, emissive colour, metallic, roughness, alpha cutoff, alpha mode or double-sided value that is present replaces the
/// material's (an alpha mode or sidedness is always present as an override of its own);</item>
/// <item>a transform component replaces the material's only when it differs from the glTF default (offset 0, scale 1, rotation 0): the
/// viewer applies no nudge there, so an override to the default transform changes nothing.</item>
/// </list>
/// The epsilon nudge itself (about 1.2e-7) is not reproduced: it is far below the viewer's 8-bit factor quantization.
/// </summary>
internal static class PbrMaterialMerge {
    internal static PbrMaterialValues Apply(PbrMaterialValues material, PbrOverride over) {
        ArgumentNullException.ThrowIfNull(material);
        var result = material.Copy();
        result.OverrideAlphaMode = false; result.OverrideDoubleSided = false; // The flags describe an override, not an effective material.
        if (over == null) return result;
        for (int slot = 0; slot < PbrMaterialValues.SlotCount; ++slot) {
            if (over.Textures[slot] is { } id) {
                if (id == PbrMaterialValues.OverrideToNoTexture) result.TextureIds[slot] = Guid.Empty;
                else if (id != Guid.Empty) result.TextureIds[slot] = id;
            }
            if (over.Transforms[slot] is { } t) {
                var current = result.Transforms[slot];
                float ox = current.OffsetX, oy = current.OffsetY, sx = current.ScaleX, sy = current.ScaleY, r = current.Rotation;
                if (t.Offset is { } offset && (offset[0] != 0f || offset[1] != 0f)) { ox = offset[0]; oy = offset[1]; }
                if (t.Scale is { } scale && (scale[0] != 1f || scale[1] != 1f)) { sx = scale[0]; sy = scale[1]; }
                if (t.Rotation is { } rotation && rotation != 0f) r = rotation;
                result.Transforms[slot] = new PbrTransform(ox, oy, sx, sy, r);
            }
        }
        if (over.BaseColor != null) Array.Copy(over.BaseColor, result.BaseColor, 4);
        if (over.Emissive != null) Array.Copy(over.Emissive, result.Emissive, 3);
        if (over.Metallic is { } metallic) result.Metallic = metallic;
        if (over.Roughness is { } roughness) result.Roughness = roughness;
        if (over.AlphaMode is { } mode) result.AlphaMode = mode;
        if (over.AlphaCutoff is { } cutoff) result.AlphaCutoff = cutoff;
        if (over.DoubleSided is { } sided) result.DoubleSided = sided;
        return result;
    }
}
