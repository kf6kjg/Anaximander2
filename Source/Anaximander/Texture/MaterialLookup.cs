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
    /// <summary>
    /// The face names a PBR material in the prim's render-material parameter (<c>0x80</c>) and its override can be relied on (ADR 0083):
    /// it is drawn from its material, and nothing of its texture entry but the texture generation is read. Whether the material itself
    /// can be drawn is decided when it is read (<see cref="PbrFaceMaterial.TryCreate"/>).
    /// </summary>
    Pbr,
}

/// <summary>Why a face resolved to <see cref="FaceMaterialKind.Omit"/>.</summary>
internal enum MaterialOmission {
    None,
    /// <summary>
    /// The face names a PBR/glTF material that cannot be drawn with certainty (ADR 0083): its texture entry carries a nonzero render-material id
    /// (Halcyon never writes one, so its material is unknown), or Halcyon's render-material extra parameter (<c>0x80</c>) lists it but the
    /// prim's overrides are unreadable or name more than nine faces.
    /// </summary>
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

/// <summary>A face's PBR state: the material asset it names, its override if it has one, and whether both can be relied on (ADR 0083).</summary>
internal readonly record struct PbrFace(Guid Material, PbrOverride Override, bool Certain, string UncertainReason);

internal readonly record struct FaceMaterial(FaceMaterialKind Kind, byte Cutoff, MaterialOmission Reason) {
    internal static readonly FaceMaterial Plain = new(FaceMaterialKind.Ordinary, 0, MaterialOmission.None);
    /// <summary>A PBR face that can be drawn from its material (ADR 0083).</summary>
    internal static readonly FaceMaterial DrawnPbr = new(FaceMaterialKind.Pbr, 0, MaterialOmission.None);
    internal static FaceMaterial Omitted(MaterialOmission reason) => new(FaceMaterialKind.Omit, 0, reason);
}

/// <summary>
/// Resolves each face of one prim to its drawing rule. The blob is parsed at most once, only if some face references a
/// legacy material; a malformed blob omits faces that reference a material and never faces that reference none. Only the
/// legacy <c>MaterialID</c> (with default-face inheritance, as LibreMetaverse resolves it) selects an entry of the
/// dictionary. A face listed in the prim's render-material extra parameter (<c>0x80</c>, the only place Halcyon carries it, read by
/// <see cref="PbrFaceSet"/>) is a PBR face (ADR 0083): <see cref="FaceMaterialKind.Pbr"/> when its override can be relied on, omitted otherwise;
/// its legacy material is never looked at. A face whose texture entry holds a nonzero <c>RenderMaterialID</c> is omitted (a second, harmless
/// trigger: Halcyon never writes that field, so no material can be read for it). Single-threaded per prim.
/// </summary>
internal sealed class PrimMaterials {
    /// <summary>The viewer's own opaque threshold for a face color (llvovolume.cpp 6776, 6820).</summary>
    internal const float OpaqueFaceAlpha = 0.999f;

    private readonly byte[] _blob;
    private readonly MaterialLimits _limits;
    private readonly CancellationToken _ct;
    private readonly PbrFaceSet _pbr;
    private bool _parsed;
    private ImmutableDictionary<Guid, MaterialAlpha> _materials = ImmutableDictionary<Guid, MaterialAlpha>.Empty;
    private PbrOverrideSet _overrides;

    /// <param name="pbr">The prim's faces that name a PBR material (<see cref="ExtraParams"/>), or null for none.</param>
    internal PrimMaterials(byte[] blob, MaterialLimits limits = null, CancellationToken ct = default, PbrFaceSet pbr = null) {
        _blob = blob; _limits = limits ?? MaterialLimits.Default; _ct = ct; _pbr = pbr ?? PbrFaceSet.Empty;
    }

    /// <summary>The faces of the prim that name a PBR material.</summary>
    internal PbrFaceSet PbrFaces => _pbr;

    /// <summary>
    /// What a PBR face needs beyond its material id: the prim's overrides (member 2 of the Materials blob), read once and only when asked. The
    /// overrides are independent of the legacy member, so a malformed or oversized set here never changes how a legacy face resolves.
    /// </summary>
    internal PbrOverrideSet PbrOverrides => _overrides ??= PbrOverrideBlob.Read(_blob, _limits, _ct);

    /// <summary>
    /// The PBR state of one face: the material asset it names and its override, and whether a renderer may rely on them. Null when the face is
    /// not a PBR face. A malformed override member, or overrides on more faces than Halcyon's message limit, leave the prim's PBR faces uncertain
    /// (<see cref="PbrFace.Certain"/> false) so they are omitted; they never touch its legacy faces.
    /// </summary>
    internal PbrFace? PbrFaceAt(int face) {
        if (!_pbr.TryGet(face, out var material)) return null;
        var overrides = PbrOverrides;
        if (!overrides.IsUsable) return new PbrFace(material, null, false, overrides.Reason);
        overrides.TryGet(face, out var over);
        return new PbrFace(material, over, true, null);
    }

    /// <summary>True once the blob was parsed and rejected. Set only when some face referenced a material.</summary>
    internal bool Malformed { get; private set; }
    /// <summary>The parse failure, for logging.</summary>
    internal string MalformedReason { get; private set; }
    /// <summary>How many times the blob has been parsed (at most one).</summary>
    internal int ParseCount { get; private set; }

    /// <summary>
    /// Resolves a face by its texture entry alone: only the texture-entry PBR trigger applies. The renderer uses <see cref="Resolve(Primitive.TextureEntryFace, int)"/>,
    /// which also knows the face's ordinal.
    /// </summary>
    internal FaceMaterial Resolve(Primitive.TextureEntryFace face) => Resolve(face, -1);

    /// <param name="ordinal">The face's ordinal (the texture-entry face index), or -1 when not known: a face named by the render-material parameter cannot then be found.</param>
    internal FaceMaterial Resolve(Primitive.TextureEntryFace face, int ordinal) {
        ArgumentNullException.ThrowIfNull(face);
        // Halcyon's real source (ADR 0083): a PBR face is drawn from its material whatever its texture entry says, when its override
        // can be relied on. The texture-entry field stays as a second trigger, which omits.
        if (ordinal >= 0 && _pbr.Contains(ordinal))
            return PbrFaceAt(ordinal) is { Certain: true } ? FaceMaterial.DrawnPbr : FaceMaterial.Omitted(MaterialOmission.Pbr);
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
