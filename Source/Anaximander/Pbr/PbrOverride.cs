using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace Anaximander;

/// <summary>
/// One texture's transform override (the viewer's <c>ti</c> entry): an optional offset pair, an optional scale pair and an optional rotation.
/// Absent is "not overridden"; an explicit zero is present.
/// </summary>
internal sealed record PbrTransformOverride(float[] Offset, float[] Scale, float? Rotation) {
    internal bool IsEmpty => Offset == null && Scale == null && Rotation == null;
}

/// <summary>
/// A face's PBR override, after Halcyon's normalisation (<c>GltfOverride.Normalise</c>): every field optional, absent meaning "not
/// overridden". The texture ids and transforms are in the viewer's slot order (<see cref="PbrMaterialValues.BaseColorSlot"/> and on).
/// A texture id of <see cref="PbrMaterialValues.OverrideToNoTexture"/> is "override to no texture" and is kept as itself.
/// </summary>
internal sealed class PbrOverride {
    internal int Face { get; init; }
    /// <summary>Per slot; null is not overridden (a null id is dropped by the normalisation).</summary>
    internal Guid?[] Textures { get; init; } = new Guid?[PbrMaterialValues.SlotCount];
    /// <summary>Red, green, blue, alpha, each 0..1; or null.</summary>
    internal float[] BaseColor { get; init; }
    /// <summary>Red, green, blue, each 0..1; or null.</summary>
    internal float[] Emissive { get; init; }
    internal float? Metallic { get; init; }
    internal float? Roughness { get; init; }
    /// <summary>0 opaque, 1 blend, 2 mask; or null.</summary>
    internal int? AlphaMode { get; init; }
    internal float? AlphaCutoff { get; init; }
    internal bool? DoubleSided { get; init; }
    /// <summary>Per slot; null is not overridden.</summary>
    internal PbrTransformOverride[] Transforms { get; init; } = new PbrTransformOverride[PbrMaterialValues.SlotCount];
}

internal enum PbrOverrideStatus {
    /// <summary>The overrides read, which can be none.</summary>
    Ok,
    /// <summary>The overrides do not read as Halcyon's record: the prim's PBR faces are uncertain and are omitted.</summary>
    Malformed,
    /// <summary>
    /// More faces carry an override than the nine Halcyon measured to fit the viewers' message. Halcyon loads such a set with no overrides at all,
    /// so what a viewer shows is not knowable here: the prim's PBR faces are uncertain and are omitted.
    /// </summary>
    TooManyFaces,
}

/// <summary>The overrides of one prim (or of a region's four terrain slots), by face.</summary>
internal sealed class PbrOverrideSet {
    internal static readonly PbrOverrideSet None = new(PbrOverrideStatus.Ok, null, ImmutableSortedDictionary<int, PbrOverride>.Empty);

    internal PbrOverrideSet(PbrOverrideStatus status, string reason, ImmutableSortedDictionary<int, PbrOverride> faces) {
        Status = status; Reason = reason; Faces = faces;
    }
    internal PbrOverrideStatus Status { get; }
    /// <summary>A fixed phrase naming the failure, for the log; null when <see cref="Status"/> is <see cref="PbrOverrideStatus.Ok"/>.</summary>
    internal string Reason { get; }
    internal ImmutableSortedDictionary<int, PbrOverride> Faces { get; }
    internal bool IsUsable => Status == PbrOverrideStatus.Ok;
    internal bool TryGet(int face, out PbrOverride value) => Faces.TryGetValue(face, out value);
}

/// <summary>
/// Bounded reader of Halcyon's per-face PBR overrides (ADR 0083): member 2 of the <c>RenderMaterials</c> record that
/// <c>primshapes.Materials</c> stores beside the legacy materials of member 1 (<see cref="Read"/>), and the list in field 1 of the terrain row's
/// <c>overrides</c> column (<see cref="ReadTerrain"/>). Each is a repeated <c>GltfOverride</c>: 1 the face, 2 to 5 the base colour, normal,
/// metallic-roughness and emissive texture ids (each a <c>bcl.Guid</c> message, as <see cref="MaterialBlob"/> reads them), 6 the base colour
/// (four floats), 7 the emissive colour (three floats), 8 and 9 metallic and roughness, 10 the alpha mode, 11 the alpha cutoff, 12 double sided and
/// 13 to 16 the four transforms (messages of an offset pair, a scale pair and a rotation). Float lists are read packed or unpacked.
/// <para>
/// Halcyon's <c>Normalise</c> is applied to each record exactly: a face of 45 or more or any non-finite number drops the record; factors and the
/// cutoff are clamped to 0..1, the alpha mode to 0..2 and transform components to 1e6; a null texture id is absent; a list of the wrong length is
/// absent; an empty transform is none. A record left empty, and a second record for a face (the first stays), are dropped.
/// </para>
/// <para>
/// Beyond Halcyon's own checks this reader is as strict as <see cref="MaterialBlob"/>: a structural fault, a wrong wire type, a repeated singular
/// field, a boolean other than 0 or 1, more than <see cref="MaterialLimits.MaxEntries"/> records or any limit passed makes the whole set
/// <see cref="PbrOverrideStatus.Malformed"/>. A set that keeps overrides on more than <see cref="MaxOverrideFaces"/> faces is
/// <see cref="PbrOverrideStatus.TooManyFaces"/>. Neither ever touches the prim's legacy faces: the legacy member is skipped by its length here and
/// read by <see cref="MaterialBlob"/> on its own.
/// </para>
/// </summary>
internal static class PbrOverrideBlob {
    /// <summary>The most faces with an override Halcyon measured to fit the viewers' 7168-byte message (nine, every field present).</summary>
    internal const int MaxOverrideFaces = 9;
    /// <summary>Halcyon's cap on a transform component's magnitude.</summary>
    internal const float MaxTransformMagnitude = 1e6f;
    private const int RenderMaterialsOverrideField = 2, TerrainOverrideField = 1, TerrainSlots = 4, MaxFloats = 16;

    /// <summary>The overrides in member 2 of a prim's <c>Materials</c> blob. A null or empty blob has none.</summary>
    internal static PbrOverrideSet Read(ReadOnlySpan<byte> blob, MaterialLimits limits = null, CancellationToken ct = default) =>
        Read(blob, RenderMaterialsOverrideField, PbrFaceSet.MaxFaces, limits, ct);

    /// <summary>The overrides of a region's four terrain slots (the slot is the face): field 1 of the row's <c>overrides</c> column; a slot of 4 or more is dropped.</summary>
    internal static PbrOverrideSet ReadTerrain(ReadOnlySpan<byte> blob, MaterialLimits limits = null, CancellationToken ct = default) =>
        Read(blob, TerrainOverrideField, TerrainSlots, limits, ct);

    private static PbrOverrideSet Read(ReadOnlySpan<byte> blob, int listField, int faceLimit, MaterialLimits limits, CancellationToken ct) {
        limits ??= MaterialLimits.Default;
        ct.ThrowIfCancellationRequested();
        if (blob.IsEmpty) return PbrOverrideSet.None;
        if (blob.Length > limits.MaxBlobBytes) return Fail("The materials blob exceeds the size limit.");
        var state = new MaterialBlob.State(limits, ct);
        var kept = new SortedDictionary<int, PbrOverride>();
        var rest = blob;
        int records = 0;
        while (!rest.IsEmpty) {
            if (!MaterialBlob.ReadTag(ref rest, state, out int field, out int wire, out var error)) return Fail(error);
            if (field != listField) {
                if (!MaterialBlob.SkipValue(ref rest, wire, state, out error)) return Fail(error);
                continue;
            }
            if (wire != MaterialBlob.WireLengthDelimited) return Fail("An override record has the wrong wire type.");
            if (!MaterialBlob.ReadLength(ref rest, state, out var body, out error)) return Fail(error);
            if (++records > limits.MaxEntries) return Fail("Too many override records.");
            if (!ReadRecord(body, state, out var record, out error)) return Fail(error);
            // Halcyon's order: a record that does not normalise, an empty one, or a second for a face that is already kept is dropped. A record
            // dropped for failing does not claim its face.
            if (record == null || record.Face >= faceLimit || kept.ContainsKey(record.Face)) continue;
            kept.Add(record.Face, record);
        }
        var faces = ImmutableSortedDictionary.CreateRange(kept);
        if (listField == RenderMaterialsOverrideField && faces.Count > MaxOverrideFaces)
            return new PbrOverrideSet(PbrOverrideStatus.TooManyFaces, "Overrides on more faces than Halcyon's message limit.", faces);
        return faces.IsEmpty ? PbrOverrideSet.None : new PbrOverrideSet(PbrOverrideStatus.Ok, null, faces);
    }

    private static PbrOverrideSet Fail(string reason) =>
        new(PbrOverrideStatus.Malformed, reason, ImmutableSortedDictionary<int, PbrOverride>.Empty);

    /// <summary>Reads and normalises one record. A null record with a true result is one Halcyon drops.</summary>
    private static bool ReadRecord(ReadOnlySpan<byte> message, MaterialBlob.State state, out PbrOverride record, out string error) {
        record = null;
        const int depth = 2;
        if (depth > state.Limits.MaxNesting) { error = "The materials blob nests too deeply."; return false; }
        ulong face = 0;
        var seen = new HashSet<int>();
        var textures = new Guid?[PbrMaterialValues.SlotCount];
        float[] baseColor = null, emissive = null;
        float? metallic = null, roughness = null, cutoff = null;
        int? alphaMode = null;
        bool? doubleSided = null;
        var transforms = new RawTransform[PbrMaterialValues.SlotCount];
        var rest = message;
        var baseColorList = new List<float>(); var emissiveList = new List<float>();
        while (!rest.IsEmpty) {
            if (!MaterialBlob.ReadTag(ref rest, state, out int field, out int wire, out error)) return false;
            switch (field) {
                case 1:
                    if (!Once(seen, field, out error) || !Varint(ref rest, wire, state, out face, out error)) return false;
                    // Halcyon declares the face a uint: a varint above its range fails the whole deserialization, so the blob is malformed.
                    if (face > uint.MaxValue) { error = "An override face is outside the range of a uint."; return false; }
                    break;
                case >= 2 and <= 5: {
                    if (!Once(seen, field, out error)) return false;
                    if (wire != MaterialBlob.WireLengthDelimited) { error = "An override texture has the wrong wire type."; return false; }
                    if (!MaterialBlob.ReadLength(ref rest, state, out var body, out error)) return false;
                    if (!MaterialBlob.ReadGuid(body, depth + 1, state, out var id, out error)) return false;
                    textures[field - 2] = id;
                    break;
                }
                case 6: if (!Floats(ref rest, wire, state, baseColorList, out error)) return false; baseColor = baseColorList.ToArray(); break;
                case 7: if (!Floats(ref rest, wire, state, emissiveList, out error)) return false; emissive = emissiveList.ToArray(); break;
                case 8: if (!Once(seen, field, out error) || !Single(ref rest, wire, out var m, out error)) return false; metallic = m; break;
                case 9: if (!Once(seen, field, out error) || !Single(ref rest, wire, out var r, out error)) return false; roughness = r; break;
                case 10:
                    if (!Once(seen, field, out error) || !Varint(ref rest, wire, state, out var mode, out error)) return false;
                    // protobuf-net's int32: a negative is a ten-byte varint (sign-extended); anything else outside the int32 range is no int32 and
                    // fails the whole deserialization on Halcyon's side, so the blob is malformed.
                    if (mode > int.MaxValue && mode < 0xFFFFFFFF80000000UL) { error = "An override alpha mode is outside the range of an int32."; return false; }
                    alphaMode = unchecked((int)(long)mode);
                    break;
                case 11: if (!Once(seen, field, out error) || !Single(ref rest, wire, out var c, out error)) return false; cutoff = c; break;
                case 12:
                    if (!Once(seen, field, out error) || !Varint(ref rest, wire, state, out var flag, out error)) return false;
                    if (flag > 1) { error = "An override boolean is neither 0 nor 1."; return false; }
                    doubleSided = flag == 1;
                    break;
                case >= 13 and <= 16: {
                    if (!Once(seen, field, out error)) return false;
                    if (wire != MaterialBlob.WireLengthDelimited) { error = "An override transform has the wrong wire type."; return false; }
                    if (!MaterialBlob.ReadLength(ref rest, state, out var body, out error)) return false;
                    if (!ReadTransform(body, depth + 1, state, out transforms[field - 13], out error)) return false;
                    break;
                }
                default:
                    if (!MaterialBlob.SkipValue(ref rest, wire, state, out error)) return false;
                    break;
            }
        }
        error = null;
        record = Normalise(face, textures, baseColor, emissive, metallic, roughness, alphaMode, cutoff, doubleSided, transforms);
        return true;
    }

    private struct RawTransform {
        internal List<float> Offset, Scale;
        internal float? Rotation;
        internal bool Present;
    }

    private static bool ReadTransform(ReadOnlySpan<byte> message, int depth, MaterialBlob.State state, out RawTransform transform, out string error) {
        transform = default;
        if (depth > state.Limits.MaxNesting) { error = "The materials blob nests too deeply."; return false; }
        var offset = new List<float>(); var scale = new List<float>();
        bool haveOffset = false, haveScale = false, haveRotation = false;
        float? rotation = null;
        var rest = message;
        while (!rest.IsEmpty) {
            if (!MaterialBlob.ReadTag(ref rest, state, out int field, out int wire, out error)) return false;
            switch (field) {
                case 1: if (!Floats(ref rest, wire, state, offset, out error)) return false; haveOffset = true; break;
                case 2: if (!Floats(ref rest, wire, state, scale, out error)) return false; haveScale = true; break;
                case 3:
                    if (haveRotation) { error = "A transform repeats its rotation."; return false; }
                    haveRotation = true;
                    if (!Single(ref rest, wire, out var r, out error)) return false;
                    rotation = r;
                    break;
                default:
                    if (!MaterialBlob.SkipValue(ref rest, wire, state, out error)) return false;
                    break;
            }
        }
        transform = new RawTransform { Offset = haveOffset ? offset : null, Scale = haveScale ? scale : null, Rotation = rotation, Present = true };
        error = null;
        return true;
    }

    // ---- Halcyon's Normalise, exactly ----

    private static PbrOverride Normalise(ulong face, Guid?[] textures, float[] baseColor, float[] emissive, float? metallic, float? roughness,
            int? alphaMode, float? cutoff, bool? doubleSided, RawTransform[] transforms) {
        if (face >= PbrFaceSet.MaxFaces) return null;
        var ids = new Guid?[PbrMaterialValues.SlotCount];
        for (int i = 0; i < ids.Length; ++i) ids[i] = textures[i] is { } t && t == Guid.Empty ? null : textures[i];
        if (!Numbers(ref baseColor, 4, 0f, 1f) || !Numbers(ref emissive, 3, 0f, 1f)
            || !Number(ref metallic, 0f, 1f) || !Number(ref roughness, 0f, 1f) || !Number(ref cutoff, 0f, 1f)) return null;
        if (alphaMode.HasValue) alphaMode = Math.Min(2, Math.Max(0, alphaMode.Value));
        var cleaned = new PbrTransformOverride[PbrMaterialValues.SlotCount];
        for (int i = 0; i < cleaned.Length; ++i) {
            var raw = transforms[i];
            if (!raw.Present) continue;
            float[] offset = raw.Offset?.ToArray(), scale = raw.Scale?.ToArray();
            float? rotation = raw.Rotation;
            if (!Numbers(ref offset, 2, -MaxTransformMagnitude, MaxTransformMagnitude) || !Numbers(ref scale, 2, -MaxTransformMagnitude, MaxTransformMagnitude)
                || !Number(ref rotation, -MaxTransformMagnitude, MaxTransformMagnitude)) return null;
            var transform = new PbrTransformOverride(offset, scale, rotation);
            cleaned[i] = transform.IsEmpty ? null : transform;
        }
        var result = new PbrOverride {
            Face = (int)face, Textures = ids, BaseColor = baseColor, Emissive = emissive, Metallic = metallic, Roughness = roughness,
            AlphaMode = alphaMode, AlphaCutoff = cutoff, DoubleSided = doubleSided, Transforms = cleaned,
        };
        return IsEmpty(result) ? null : result;
    }

    private static bool IsEmpty(PbrOverride o) {
        foreach (var t in o.Textures) if (t != null) return false;
        foreach (var t in o.Transforms) if (t != null) return false;
        return o.BaseColor == null && o.Emissive == null && o.Metallic == null && o.Roughness == null && o.AlphaMode == null
            && o.AlphaCutoff == null && o.DoubleSided == null;
    }

    private static bool Number(ref float? value, float min, float max) {
        if (!value.HasValue) return true;
        if (!float.IsFinite(value.Value)) return false;
        value = Math.Min(max, Math.Max(min, value.Value));
        return true;
    }

    private static bool Numbers(ref float[] values, int length, float min, float max) {
        if (values == null) return true;
        if (values.Length != length) { values = null; return true; }
        for (int i = 0; i < values.Length; ++i) {
            if (!float.IsFinite(values[i])) return false;
            values[i] = Math.Min(max, Math.Max(min, values[i]));
        }
        return true;
    }

    // ---- wire helpers ----

    private static bool Once(HashSet<int> seen, int field, out string error) {
        if (!seen.Add(field)) { error = "An override record repeats a field."; return false; }
        error = null;
        return true;
    }

    private static bool Varint(ref ReadOnlySpan<byte> rest, int wire, MaterialBlob.State state, out ulong value, out string error) {
        value = 0;
        if (wire != MaterialBlob.WireVarint) { error = "An override field has the wrong wire type."; return false; }
        if (!MaterialBlob.ReadVarint(ref rest, state.Limits.MaxVarintBytes, out value)) { error = "An override varint is invalid."; return false; }
        error = null;
        return true;
    }

    private static bool Single(ref ReadOnlySpan<byte> rest, int wire, out float value, out string error) {
        value = 0;
        if (wire != MaterialBlob.WireFixed32) { error = "An override float has the wrong wire type."; return false; }
        if (rest.Length < 4) { error = "A truncated override float."; return false; }
        value = System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(rest);
        rest = rest[4..];
        error = null;
        return true;
    }

    /// <summary>One element (unpacked) or a run of elements (packed) of a repeated float field. A list is kept only up to <see cref="MaxFloats"/> plus one element, which is longer than any field accepts.</summary>
    private static bool Floats(ref ReadOnlySpan<byte> rest, int wire, MaterialBlob.State state, List<float> into, out string error) {
        error = null;
        if (wire == MaterialBlob.WireFixed32) {
            if (!Single(ref rest, wire, out var one, out error)) return false;
            if (into.Count <= MaxFloats) into.Add(one);
            return true;
        }
        if (wire != MaterialBlob.WireLengthDelimited) { error = "An override float list has the wrong wire type."; return false; }
        if (!MaterialBlob.ReadLength(ref rest, state, out var body, out error)) return false;
        if (body.Length % 4 != 0) { error = "A packed override float list is not whole floats."; return false; }
        for (int i = 0; i + 4 <= body.Length && into.Count <= MaxFloats; i += 4)
            into.Add(System.Buffers.Binary.BinaryPrimitives.ReadSingleLittleEndian(body[i..]));
        return true;
    }
}
