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
//
// The resolved [Environment] Enabled can change at a membership refresh (auto, ADR 0048). The void ocean (the ocean tile and the empty
// space of zoom ancestors) follows it (ADR 0049): when the value differs from the one the current output was drawn with, this update also
// redraws the ocean tile (environmentChanged) and every live zoom ancestor, inside the same serialized section as every other write.
internal sealed class MapUpdateCoordinator(AppConfiguration config, RDBMap map, TileImageWriter writer,
    Func<Guid, CancellationToken, Task> render, Action<CancellationToken> cleanupProcessed = null, Func<CancellationToken, Task> membershipRefreshed = null,
    EnvironmentSwitch environment = null, Action<bool, CancellationToken> environmentChanged = null) {
    // Replaced wholesale and never mutated in place, so IsKnown may be read from any thread.
    private volatile Dictionary<Guid, (Vector2? Location, bool Online)> _committed = Capture(map);
    private readonly HashSet<Vector2> _pending = new();
    // Both the HTTP worker and delayed environment renders (ADR 0037) enter UpdateAsync; one runs at a time.
    private readonly SemaphoreSlim _serial = new(1, 1);
    // The environment value the published ocean tile and zoom ancestors were drawn with; null without a switch (the configured value).
    private bool? _drawnEnvironment = environment?.Enabled;

    /// <summary>True when the region was a member at the last committed update. Reads no database and takes no lock.</summary>
    public bool IsKnown(Guid id) => _committed.ContainsKey(id);

    private static Dictionary<Guid, (Vector2? Location, bool Online)> Capture(RDBMap map) => map.GetRegionUUIDs()
        .ToDictionary(id => id, id => (map.GetRegionByUUID(id).Location, map.GetRegionByUUID(id).IsListedAsOnline()));

    /// <summary>
    /// Whether the void ocean must be redrawn because the resolved environment value differs from the one the output was drawn with (ADR 0049),
    /// and then the coordinates whose zoom ancestors are regenerated: every member with a location, so that every live ancestor at every level
    /// is rebuilt bottom-up with the new empty-space colour. Without a switch (null) nothing flips.
    /// </summary>
    internal static (bool Flipped, Vector2[] Redraw) VoidOceanRedraw(bool? drawn, bool? now, IEnumerable<Vector2?> locations) {
        if (now == drawn) return (false, Array.Empty<Vector2>());
        return (true, locations.Where(location => location.HasValue).Select(location => location.Value).Distinct().ToArray());
    }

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
        bool? enabled = environment?.Enabled;
        var (flipped, redrawn) = VoidOceanRedraw(_drawnEnvironment, enabled, current.Values.Select(value => value.Location));
        var coordinates = _pending.Concat(affected.Select(member => current[member].Location.Value)).Concat(redrawn).Distinct().ToArray();
        // A flip redraws the void ocean: the ocean tile, and every live ancestor bottom-up (each level is rebuilt before the next reads it).
        if (flipped && enabled is bool resolved) environmentChanged?.Invoke(resolved, ct);
        using var zoom = new SuperTileGenerator(config, map, enabled);
        zoom.RegenerateAncestors(coordinates, ct);
        ct.ThrowIfCancellationRequested();
        writer.RemoveDeadTiles(map, zoom.LiveNodeIds(), ct);
        cleanupProcessed?.Invoke(ct);
        _committed = current;
        _drawnEnvironment = enabled;
        _pending.Clear();
    }
}
