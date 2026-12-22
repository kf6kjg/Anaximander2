using System;

namespace Anaximander;

/// <summary>
/// A region's 3D structure bake at a cell size needs more memory than this machine or container could ever give it (ADR 0091 as amended 2026-12-22), by what the bake
/// has counted, not by an estimate. It stops before it takes that memory.
/// </summary>
/// <param name="need">What it needs at least, bytes: it counts no further than the phase that passes the limit.</param>
/// <param name="limit"><see cref="MemoryGate.Limit"/>.</param>
internal sealed class BakeMemoryException(long need, long limit) : Exception($"it needs at least {MemoryGate.Text(need)} of memory, and a bake may use at most "
        + $"{MemoryGate.Text(limit)} here, {(int)(100 * MemoryGate.Share)} percent of what this machine or container gives") {
    internal long Need { get; } = need;
    internal long Limit { get; } = limit;
}
