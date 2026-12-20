using System;
using System.Collections.Generic;
using Anaximander.Geometry;

namespace Anaximander;

/// <summary>
/// The faces of one prim that name a PBR material: the render-material extra parameter (<c>0x80</c>, the viewers'
/// <c>PARAMS_RENDER_MATERIAL</c>), read as Halcyon reads it (ADR 0083). Halcyon carries a face's material only here, never in the
/// texture entry. The layout is a count byte <c>n</c> (1 to 14), then <c>n</c> entries of a face byte and the material asset's 16
/// id bytes in network order, and the parameter's size is exactly <c>1 + 17n</c>. An entry whose face is 45 or more or whose id is
/// null is dropped, and the first entry for a face wins. A parameter of any other size or count is ignored as a whole.
/// </summary>
internal sealed class PbrFaceSet {
    /// <summary>The viewers index per-face data by a face below this (Halcyon's <c>GltfOverride.MaxFaces</c>).</summary>
    internal const int MaxFaces = 45;
    /// <summary>The viewer's own cap on entries in one parameter.</summary>
    internal const int MaxEntries = 14;
    private const int EntrySize = 17;

    internal static readonly PbrFaceSet Empty = new(new SortedList<int, Guid>());

    private readonly SortedList<int, Guid> _faces;
    private PbrFaceSet(SortedList<int, Guid> faces) => _faces = faces;

    /// <summary>How many faces name a material.</summary>
    internal int Count => _faces.Count;
    /// <summary>The face ordinals that name a material, ascending.</summary>
    internal IList<int> Faces => _faces.Keys;

    /// <summary>The material asset the face names, or false when the face names none.</summary>
    internal bool TryGet(int face, out Guid material) => _faces.TryGetValue(face, out material);
    internal bool Contains(int face) => _faces.ContainsKey(face);

    /// <summary>
    /// Reads the value of one render-material parameter (the bytes after its type and size). False when it is not the size its count
    /// byte says or its count is 0 or above 14: Halcyon would never have written it and ignores it. True with the faces that
    /// survive Halcyon's per-entry rules, which can be none.
    /// </summary>
    internal static bool TryRead(ReadOnlySpan<byte> value, out PbrFaceSet faces) {
        faces = Empty;
        if (value.Length < 1 + EntrySize) return false;
        int count = value[0];
        if (count < 1 || count > MaxEntries || value.Length != 1 + EntrySize * count) return false;
        var kept = new SortedList<int, Guid>(count);
        for (int i = 0; i < count; ++i) {
            var entry = value.Slice(1 + EntrySize * i, EntrySize);
            int face = entry[0];
            var id = new Guid(entry.Slice(1, 16), bigEndian: true);
            if (face >= MaxFaces || id == Guid.Empty || kept.ContainsKey(face)) continue;
            kept.Add(face, id);
        }
        faces = kept.Count == 0 ? Empty : new PbrFaceSet(kept);
        return true;
    }

    /// <summary>
    /// Whether the prim's extra parameters hold at least one PBR face. A blob that does not parse as extra parameters has none (the prim is
    /// not drawn at all then). Used by the structure key, so it reads only what <see cref="ExtraParams"/> reads.
    /// </summary>
    internal static bool HasAny(byte[] extraParams) =>
        extraParams is { Length: > 1 } && ExtraParams.TryRead(extraParams, out _, out _, out _, out var faces) && faces.Count > 0;
}
