using System;
using System.Collections.Immutable;
using System.Threading;
using LibreMetaverse;

namespace Anaximander;

/// <summary>How a texture-entry face is drawn once its legacy material (if any) is resolved.</summary>
internal enum FaceMaterialKind {
    /// <summary>No material, or none/blend/emissive: ordinary texture-entry alpha times texture alpha (step 3 behavior).</summary>
    Ordinary,
    /// <summary>Alpha-mask material: coverage is the fraction of source texels whose alpha reaches <see cref="FaceMaterial.Cutoff"/>.</summary>
    Mask,
    /// <summary>The face cannot be drawn with certainty and is omitted (ADR 0024).</summary>
    Omit,
}

/// <summary>Why a face resolved to <see cref="FaceMaterialKind.Omit"/>.</summary>
internal enum MaterialOmission {
    None,
    /// <summary>The face names a PBR/glTF material; its state is not in the legacy Materials blob.</summary>
    Pbr,
    /// <summary>The face references a legacy material but the Materials blob is malformed or over a limit.</summary>
    MalformedBlob,
    /// <summary>The face's legacy material id has no entry in the Materials blob (or the prim has no blob).</summary>
    UnknownMaterial,
    /// <summary>Diffuse alpha mode 4 (default) is a viewer sentinel, not a standalone serialized mode.</summary>
    DefaultMode,
    /// <summary>Diffuse alpha mode above 4.</summary>
    UnknownMode,
}

internal readonly record struct FaceMaterial(FaceMaterialKind Kind, byte Cutoff, MaterialOmission Reason) {
    internal static readonly FaceMaterial Plain = new(FaceMaterialKind.Ordinary, 0, MaterialOmission.None);
    internal static FaceMaterial Omitted(MaterialOmission reason) => new(FaceMaterialKind.Omit, 0, reason);
}

/// <summary>
/// Resolves each face of one prim to its drawing rule. The blob is parsed at most once, only if some face references a
/// legacy material; a malformed blob omits faces that reference a material and never faces that reference none. Only the
/// legacy <c>MaterialID</c> (with default-face inheritance, as LibreMetaverse resolves it) selects an entry of the
/// dictionary. A nonzero PBR <c>RenderMaterialID</c> omits the face. Single-threaded per prim.
/// </summary>
internal sealed class PrimMaterials {
    /// <summary>The viewer's own opaque threshold for a face color (llvovolume.cpp 6776, 6820).</summary>
    internal const float OpaqueFaceAlpha = 0.999f;

    private readonly byte[] _blob;
    private readonly MaterialLimits _limits;
    private readonly CancellationToken _ct;
    private bool _parsed;
    private ImmutableDictionary<Guid, MaterialAlpha> _materials = ImmutableDictionary<Guid, MaterialAlpha>.Empty;

    internal PrimMaterials(byte[] blob, MaterialLimits limits = null, CancellationToken ct = default) {
        _blob = blob; _limits = limits ?? MaterialLimits.Default; _ct = ct;
    }

    /// <summary>True once the blob was parsed and rejected. Set only when some face referenced a material.</summary>
    internal bool Malformed { get; private set; }
    /// <summary>The parse failure, for logging.</summary>
    internal string MalformedReason { get; private set; }
    /// <summary>How many times the blob has been parsed (at most one).</summary>
    internal int ParseCount { get; private set; }

    internal FaceMaterial Resolve(Primitive.TextureEntryFace face) {
        ArgumentNullException.ThrowIfNull(face);
        if (face.RenderMaterialID.Guid != Guid.Empty) return FaceMaterial.Omitted(MaterialOmission.Pbr);
        var id = face.MaterialID.Guid;
        if (id == Guid.Empty) return FaceMaterial.Plain;
        if (!_parsed) {
            _parsed = true; ParseCount = 1;
            if (!MaterialBlob.TryRead(_blob, _limits, _ct, out _materials, out var error)) {
                Malformed = true; MalformedReason = error; _materials = ImmutableDictionary<Guid, MaterialAlpha>.Empty;
            }
        }
        if (Malformed) return FaceMaterial.Omitted(MaterialOmission.MalformedBlob);
        if (!_materials.TryGetValue(id, out var material)) return FaceMaterial.Omitted(MaterialOmission.UnknownMaterial);
        switch (material.Mode) {
            case MaterialAlphaMode.None:
            case MaterialAlphaMode.Blend:
            case MaterialAlphaMode.Emissive:
                // Emission lighting and diffuse-alpha-ignored (none) are shading effects outside this map's model:
                // keep the ordinary combined alpha, never promote source alpha 0 to opaque.
                return FaceMaterial.Plain;
            case MaterialAlphaMode.Mask:
                // Pinned viewer (llvovolume.cpp 6820, 6866-6870, 5316-5320; materialF.glsl 540-543, 768): a face whose color
                // alpha is below 0.999 is registered PASS_ALPHA in the deferred path, and the forward path forces the mode to
                // BLEND first; PASS_ALPHA batches use the BLEND shader variant. So such a face is an ordinary alpha-blended
                // face (texture alpha x face alpha) with NO cutoff, which is exactly the ordinary combined alpha. Only a
                // face at or above 0.999 reaches the mask pass.
                if (face.RGBA.A < OpaqueFaceAlpha) return FaceMaterial.Plain;
                return new FaceMaterial(FaceMaterialKind.Mask, material.Cutoff, MaterialOmission.None);
            case MaterialAlphaMode.Default:
                return FaceMaterial.Omitted(MaterialOmission.DefaultMode);
            default:
                return FaceMaterial.Omitted(MaterialOmission.UnknownMode);
        }
    }

    /// <summary>
    /// The smallest source alpha byte that passes a mask of the given cutoff on a fully opaque face: alpha &gt;= cutoff
    /// (equality passes), and alpha 0 never passes, even at cutoff 0. Mask faces are only ever drawn at face alpha
    /// &gt;= 0.999 (see <see cref="Resolve"/>), where the face-alpha product test is the same comparison.
    /// </summary>
    internal static byte EffectiveThreshold(byte cutoff) => Math.Max((byte)1, cutoff);

    /// <summary>
    /// True exactly once per prim, the first time it is asked after the blob was found malformed, so a prim whose
    /// every face references a bad blob is reported with one warning rather than one per face.
    /// </summary>
    internal bool TryTakeMalformedNotice() {
        if (!Malformed || _noticeTaken) return false;
        _noticeTaken = true;
        return true;
    }
    private bool _noticeTaken;
}
