using System;
using System.Collections.Generic;
using System.Threading;

namespace Anaximander;

/// <summary>What kind of read an <see cref="AssetMiss"/> was, so the same read can be repeated.</summary>
internal enum AssetMissKind {
    Texture = 1, Mask = 2, Sculpt = 3, Mesh = 4,
    /// <summary>A PBR material asset (ADR 0083) that is missing or is not Halcyon's canonical document.</summary>
    Material = 5,
}

/// <summary>
/// One asset read of the 3D structure bake that came back with nothing (ADR 0060). <see cref="Arg"/> is what the read needs
/// besides the id: the mask threshold, the sculpt reference's type, flags and grid sides, or the mesh detail.
/// </summary>
internal readonly record struct AssetMiss(AssetMissKind Kind, Guid Id, int Arg) {
    internal static int SculptArg(byte type, bool mirror, bool invert, int sides) => sides | type << 16 | (mirror ? 1 << 24 : 0) | (invert ? 1 << 25 : 0);
    internal static (byte Type, bool Mirror, bool Invert, int Sides) SplitSculptArg(int arg) =>
        ((byte)(arg >> 16), (arg & 1 << 24) != 0, (arg & 1 << 25) != 0, arg & 0xFFFF);
}

/// <summary>
/// The reads of one 3D structure bake (ADR 0060) or one 2D region render (ADR 0100), for the asynchronous flow that set <see cref="Current"/>: every asset read that came back with
/// nothing (a missing texture, mask, sculpt map or mesh, or one that was there but unusable). Absent and rejected look the same here; the
/// reuse record lists these reads and a later reuse repeats them: a read that still gives nothing (a known-missing, over-limit or invalid asset)
/// does not block reuse, one that now gives something (an asset that appeared) does. While a bake's is set, the flow's own new asset
/// reads also take the bake's share of the decoder slots. Outside such a flow <see cref="Note"/> does nothing.
/// </summary>
internal sealed class AssetMisses {
    /// <summary>The most distinct missed reads a reuse record lists; a bake that met more writes none.</summary>
    internal const int MaxRecorded = 128;
    private static readonly AsyncLocal<AssetMisses> _current = new();
    private static readonly AsyncLocal<bool> _bakeRead = new();
    private readonly object _gate = new();
    private readonly bool _bake;

    /// <param name="bake">The flow is a 3D bake, whose reads take the bake's share of the decoder slots. A 2D render only records what it misses (ADR 0100).</param>
    internal AssetMisses(bool bake = true) => _bake = bake;
    private readonly HashSet<AssetMiss> _misses = new();
    private readonly List<AssetMiss> _ordered = new();

    /// <summary>The calling flow's record of missed reads: a 3D structure bake's or a 2D render's; null for any other.</summary>
    internal static AssetMisses Current { get => _current.Value; set => _current.Value = value; }

    /// <summary>Whether the calling flow is a 3D structure bake, or shared work one started (<see cref="MarkBakeRead"/>).</summary>
    internal static bool InBake => _current.Value is { _bake: true } || _bakeRead.Value;

    /// <summary>
    /// Marks the calling shared work (a flight that runs without the bake's flow) as started by a bake, so the reads it makes take the bake's
    /// share of the decoder slots too. It records no misses.
    /// </summary>
    internal static void MarkBakeRead() => _bakeRead.Value = true;

    internal int Count { get { lock (_gate) return _ordered.Count; } }

    /// <summary>The distinct missed reads in the order they were met.</summary>
    internal IReadOnlyList<AssetMiss> Misses { get { lock (_gate) return _ordered.ToArray(); } }

    /// <summary>Counts one missed read against the calling flow's bake or render, if it is one. An empty id is no read and is not counted.</summary>
    internal static void Note(AssetMissKind kind, Guid id, int arg = 0) {
        if (id == Guid.Empty || _current.Value is not AssetMisses misses) return;
        var miss = new AssetMiss(kind, id, arg);
        lock (misses._gate) if (misses._misses.Add(miss)) misses._ordered.Add(miss);
    }
}
