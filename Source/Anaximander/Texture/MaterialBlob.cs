using System;
using System.Collections.Immutable;
using System.Threading;

namespace Anaximander;

/// <summary>Legacy material diffuse alpha mode, from Halcyon RenderMaterial field 19 (unsigned byte).</summary>
internal static class MaterialAlphaMode {
    internal const byte None = 0, Blend = 1, Mask = 2, Emissive = 3, Default = 4;
}

/// <summary>The two material scalars this renderer reads: diffuse alpha mode (field 19) and alpha cutoff (field 20).</summary>
internal readonly record struct MaterialAlpha(byte Mode, byte Cutoff);

/// <summary>
/// Limits for the bounded <c>primshapes.Materials</c> reader (brief-01-mesh-material-contract.md, "Proposed processing
/// limits"). Tests inject smaller values with <c>with</c>; <see cref="Validate"/> rejects anything above the defaults.
/// </summary>
internal sealed record MaterialLimits {
    public int MaxBlobBytes { get; init; } = 64 * 1024;
    public int MaxEntries { get; init; } = 256;
    public int MaxFields { get; init; } = 8192;
    public int MaxNesting { get; init; } = 4;
    public int MaxVarintBytes { get; init; } = 10;

    /// <summary>Test seam: called with the running field count at every cancellation check, before the check.</summary>
    internal Action<int> Checkpoint { get; init; }

    internal static readonly MaterialLimits Default = new();

    internal MaterialLimits Validate() {
        var max = Default;
        static void Check(string name, int value, int maximum) {
            if (value < 1 || value > maximum) throw new ArgumentOutOfRangeException(name, value, "Material limits must be positive and at most the contract maximum.");
        }
        Check(nameof(MaxBlobBytes), MaxBlobBytes, max.MaxBlobBytes);
        Check(nameof(MaxEntries), MaxEntries, max.MaxEntries);
        Check(nameof(MaxFields), MaxFields, max.MaxFields);
        Check(nameof(MaxNesting), MaxNesting, max.MaxNesting);
        Check(nameof(MaxVarintBytes), MaxVarintBytes, max.MaxVarintBytes);
        return this;
    }
}

/// <summary>
/// Bounded reader for Halcyon's persisted <c>primshapes.Materials</c> blob (protobuf-net, <c>RenderMaterials</c>):
/// root field 1 repeated dictionary entries; entry field 1 is a <c>bcl.Guid</c> message (fixed64 fields 1 and 2, the two
/// halves of <c>Guid.ToByteArray()</c>, not canonical UUID bytes) and field 2 a RenderMaterial whose varint fields 19
/// (diffuse alpha mode) and 20 (alpha cutoff) are the only ones read. This is a purpose-built span reader, so the
/// application takes no simulator or protobuf dependency. Every length, count and varint is checked before use; duplicates
/// of any known field, duplicate material keys, empty keys, wire types 3/4/6/7, field 0, truncation, overflowing varints
/// and mode/cutoff above 255 reject the whole blob. Unknown fields of wire types 0, 1, 2 and 5 are skipped, bounded.
/// </summary>
internal static class MaterialBlob {
    private const int WireVarint = 0, WireFixed64 = 1, WireLengthDelimited = 2, WireFixed32 = 5;

    /// <summary>
    /// Reads the blob. Returns false with a reason for malformed or over-limit data (the caller omits every face that
    /// references a material); cancellation throws <see cref="OperationCanceledException"/> and never returns a result.
    /// A null or empty blob is a valid, empty dictionary.
    /// </summary>
    internal static bool TryRead(ReadOnlySpan<byte> blob, MaterialLimits limits, CancellationToken ct,
            out ImmutableDictionary<Guid, MaterialAlpha> materials, out string error) {
        limits ??= MaterialLimits.Default;
        materials = ImmutableDictionary<Guid, MaterialAlpha>.Empty;
        ct.ThrowIfCancellationRequested();
        if (blob.Length > limits.MaxBlobBytes) { error = "Materials blob exceeds the size limit."; return false; }
        var state = new State(limits, ct);
        var result = ImmutableDictionary.CreateBuilder<Guid, MaterialAlpha>();
        var rest = blob;
        int entries = 0;
        while (!rest.IsEmpty) {
            if (!ReadTag(ref rest, state, out int field, out int wire, out error)) return false;
            if (field == 1) {
                if (wire != WireLengthDelimited) { error = "Material entry has the wrong wire type."; return false; }
                if (!ReadLength(ref rest, state, out var entry, out error)) return false;
                if (++entries > limits.MaxEntries) { error = "Too many material entries."; return false; }
                if (!ReadEntry(entry, 2, state, out var key, out var value, out error)) return false;
                if (result.ContainsKey(key)) { error = "Duplicate material key."; return false; }
                result.Add(key, value);
            }
            else if (!SkipValue(ref rest, wire, state, out error)) return false;
        }
        materials = result.ToImmutable();
        error = null;
        return true;
    }

    private sealed class State(MaterialLimits limits, CancellationToken ct) {
        internal readonly MaterialLimits Limits = limits;
        private readonly CancellationToken _ct = ct;
        private int _fields;
        internal bool Count(out string error) {
            // Cancellation is observed at every field, so a hostile blob cannot hold a render past its token.
            Limits.Checkpoint?.Invoke(_fields);
            _ct.ThrowIfCancellationRequested();
            if (++_fields > Limits.MaxFields) { error = "Too many protobuf fields in the materials blob."; return false; }
            error = null;
            return true;
        }
    }

    private static bool ReadEntry(ReadOnlySpan<byte> entry, int depth, State state, out Guid key, out MaterialAlpha value, out string error) {
        key = default; value = default;
        if (depth > state.Limits.MaxNesting) { error = "Materials blob nests too deeply."; return false; }
        bool haveKey = false, haveValue = false;
        var rest = entry;
        while (!rest.IsEmpty) {
            if (!ReadTag(ref rest, state, out int field, out int wire, out error)) return false;
            if (field == 1 || field == 2) {
                if (wire != WireLengthDelimited) { error = "Material entry field has the wrong wire type."; return false; }
                if (!ReadLength(ref rest, state, out var body, out error)) return false;
                if (field == 1) {
                    if (haveKey) { error = "Duplicate material key field."; return false; }
                    haveKey = true;
                    if (!ReadGuid(body, depth + 1, state, out key, out error)) return false;
                }
                else {
                    if (haveValue) { error = "Duplicate material value field."; return false; }
                    haveValue = true;
                    if (!ReadMaterial(body, depth + 1, state, out value, out error)) return false;
                }
            }
            else if (!SkipValue(ref rest, wire, state, out error)) return false;
        }
        if (!haveKey || !haveValue) { error = "Material entry lacks its key or value."; return false; }
        if (key == Guid.Empty) { error = "Material key is empty."; return false; }
        error = null;
        return true;
    }

    private static bool ReadGuid(ReadOnlySpan<byte> message, int depth, State state, out Guid guid, out string error) {
        guid = default;
        if (depth > state.Limits.MaxNesting) { error = "Materials blob nests too deeply."; return false; }
        Span<byte> bytes = stackalloc byte[16];
        bool low = false, high = false;
        var rest = message;
        while (!rest.IsEmpty) {
            if (!ReadTag(ref rest, state, out int field, out int wire, out error)) return false;
            if (field == 1 || field == 2) {
                if (wire != WireFixed64) { error = "Guid half has the wrong wire type."; return false; }
                if (rest.Length < 8) { error = "Truncated Guid half."; return false; }
                if (field == 1) {
                    if (low) { error = "Duplicate Guid half."; return false; }
                    low = true; rest[..8].CopyTo(bytes);
                }
                else {
                    if (high) { error = "Duplicate Guid half."; return false; }
                    high = true; rest[..8].CopyTo(bytes[8..]);
                }
                rest = rest[8..];
            }
            else if (!SkipValue(ref rest, wire, state, out error)) return false;
        }
        // Omitted halves are protobuf zero defaults. The bytes are exactly new Guid(bytes), not network order.
        guid = new Guid(bytes);
        error = null;
        return true;
    }

    private static bool ReadMaterial(ReadOnlySpan<byte> message, int depth, State state, out MaterialAlpha alpha, out string error) {
        alpha = default;
        if (depth > state.Limits.MaxNesting) { error = "Materials blob nests too deeply."; return false; }
        // Omitted scalars are protobuf zero (mode none, cutoff 0), not the application's separately constructed blend default.
        byte mode = 0, cutoff = 0;
        bool haveMode = false, haveCutoff = false;
        var rest = message;
        while (!rest.IsEmpty) {
            if (!ReadTag(ref rest, state, out int field, out int wire, out error)) return false;
            if (field == 19 || field == 20) {
                if (wire != WireVarint) { error = "Material scalar has the wrong wire type."; return false; }
                if (!ReadVarint(ref rest, state.Limits.MaxVarintBytes, out ulong number)) { error = "Invalid material varint."; return false; }
                if (number > 255) { error = "Material scalar exceeds an unsigned byte."; return false; }
                if (field == 19) {
                    if (haveMode) { error = "Duplicate material alpha mode."; return false; }
                    haveMode = true; mode = (byte)number;
                }
                else {
                    if (haveCutoff) { error = "Duplicate material alpha cutoff."; return false; }
                    haveCutoff = true; cutoff = (byte)number;
                }
            }
            else if (!SkipValue(ref rest, wire, state, out error)) return false;
        }
        alpha = new MaterialAlpha(mode, cutoff);
        error = null;
        return true;
    }

    private static bool ReadTag(ref ReadOnlySpan<byte> rest, State state, out int field, out int wire, out string error) {
        field = 0; wire = 0;
        if (!state.Count(out error)) return false;
        if (!ReadVarint(ref rest, state.Limits.MaxVarintBytes, out ulong tag) || tag > uint.MaxValue) { error = "Invalid protobuf tag."; return false; }
        field = (int)(tag >> 3); wire = (int)(tag & 7);
        if (field == 0) { error = "Protobuf field number zero."; return false; }
        if (wire != WireVarint && wire != WireFixed64 && wire != WireLengthDelimited && wire != WireFixed32) {
            error = "Unsupported protobuf wire type."; return false; // Groups (3/4) and 6/7.
        }
        error = null;
        return true;
    }

    private static bool ReadLength(ref ReadOnlySpan<byte> rest, State state, out ReadOnlySpan<byte> body, out string error) {
        body = default;
        if (!ReadVarint(ref rest, state.Limits.MaxVarintBytes, out ulong length) || length > (ulong)rest.Length) {
            error = "Invalid or truncated length-delimited protobuf field."; return false;
        }
        body = rest[..(int)length];
        rest = rest[(int)length..];
        error = null;
        return true;
    }

    private static bool SkipValue(ref ReadOnlySpan<byte> rest, int wire, State state, out string error) {
        error = null;
        switch (wire) {
            case WireVarint:
                if (!ReadVarint(ref rest, state.Limits.MaxVarintBytes, out _)) { error = "Invalid protobuf varint."; return false; }
                return true;
            case WireFixed64:
                if (rest.Length < 8) { error = "Truncated fixed64 field."; return false; }
                rest = rest[8..]; return true;
            case WireFixed32:
                if (rest.Length < 4) { error = "Truncated fixed32 field."; return false; }
                rest = rest[4..]; return true;
            default:
                return ReadLength(ref rest, state, out _, out error);
        }
    }

    private static bool ReadVarint(ref ReadOnlySpan<byte> rest, int maxBytes, out ulong value) {
        value = 0;
        for (int i = 0; i < maxBytes && i < 10; ++i) {
            if (rest.IsEmpty) return false;
            byte b = rest[0];
            rest = rest[1..];
            // The tenth byte may only carry the 64th bit.
            if (i == 9 && b > 1) return false;
            value |= (ulong)(b & 0x7f) << (7 * i);
            if ((b & 0x80) == 0) return true;
        }
        return false; // Continuation past the maximum length.
    }
}
