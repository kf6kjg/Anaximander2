using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using DataReader;
using LibreMetaverse;

namespace Anaximander;

// The bounded HTTP scheduler owns this coordinator. Commit discovery only after
// rendering, zoom and cleanup complete, so retries retain the original coordinates.
internal sealed class MapUpdateCoordinator(AppConfiguration config, RDBMap map, TileImageWriter writer,
    Func<Guid, CancellationToken, Task> render, Action<CancellationToken> cleanupProcessed = null, Func<CancellationToken, Task> membershipRefreshed = null) {
    // Replaced wholesale and never mutated in place, so IsKnown may be read from any thread.
    private volatile Dictionary<Guid, (Vector2? Location, bool Online)> _committed = Capture(map);
    private readonly HashSet<Vector2> _pending = new();
    // Both the HTTP worker and delayed environment renders (ADR 0037) enter UpdateAsync; one runs at a time.
    private readonly SemaphoreSlim _serial = new(1, 1);

    /// <summary>True when the region was a member at the last committed update. Reads no database and takes no lock.</summary>
    public bool IsKnown(Guid id) => _committed.ContainsKey(id);

    private static Dictionary<Guid, (Vector2? Location, bool Online)> Capture(RDBMap map) => map.GetRegionUUIDs()
        .ToDictionary(id => id, id => (map.GetRegionByUUID(id).Location, map.GetRegionByUUID(id).IsListedAsOnline()));

    public async Task UpdateAsync(Guid id, CancellationToken ct) {
        await _serial.WaitAsync(ct).ConfigureAwait(false);
        try { await UpdateSerializedAsync(id, ct).ConfigureAwait(false); }
        finally { _serial.Release(); }
    }

    private async Task UpdateSerializedAsync(Guid id, CancellationToken ct) {
        await map.UpdateMapAsync(ct).ConfigureAwait(false);
        // The members' region databases may have changed: an [Environment] Enabled = auto that could not resolve asks again (ADR 0048).
        if (membershipRefreshed != null) await membershipRefreshed(ct).ConfigureAwait(false);
        var current = Capture(map);
        if (!current.ContainsKey(id) && !_committed.ContainsKey(id)) throw new InvalidOperationException("Unknown region notification.");
        // Incomplete coordinates must never erase a possibly still occupied quadrant.
        if (!map.CanAuthorizeCleanup) throw new DatabaseException("Incomplete member coordinates; retaining existing map output.");
        var changed = new HashSet<Guid> { id };
        foreach (var member in current.Keys.Union(_committed.Keys))
            if (!current.TryGetValue(member, out var now) || !_committed.TryGetValue(member, out var old) || now != old) changed.Add(member);
        foreach (var member in changed) {
            if (_committed.TryGetValue(member, out var old) && old.Location.HasValue) _pending.Add(old.Location.Value);
            if (current.TryGetValue(member, out var now) && now.Location.HasValue) _pending.Add(now.Location.Value);
        }
        // Adjacent prim bounds can cross region borders; redraw both old and new neighborhoods.
        var affected = current.Where(pair => pair.Value.Location is { } location && _pending.Any(p => Math.Abs(p.X - location.X) <= 1 && Math.Abs(p.Y - location.Y) <= 1))
            .Select(pair => pair.Key).ToArray();
        foreach (var member in affected) await render(member, ct).ConfigureAwait(false);
        var coordinates = _pending.Concat(affected.Select(member => current[member].Location.Value)).Distinct().ToArray();
        using var zoom = new SuperTileGenerator(config, map);
        zoom.RegenerateAncestors(coordinates, ct);
        ct.ThrowIfCancellationRequested();
        writer.RemoveDeadTiles(map, zoom.LiveNodeIds(), ct);
        cleanupProcessed?.Invoke(ct);
        _committed = current;
        _pending.Clear();
    }
}
