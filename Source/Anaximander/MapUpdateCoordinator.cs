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
// redraws the ocean tile (environmentChanged) and every live zoom ancestor, inside the same serialized section as every other write. The
// bookkeeping is VoidOceanFollower's. With environments enabled the zoom fill is the void ocean colour (voidOcean, the wave field's mean,
// ADR 0050 amendment), the same colour as the ocean tile; with the far ocean tile (farOcean, ADR 0051) the zoom fill is that tile repeated.
//
// The ocean ring (ADR 0051 and its amendment, ring): with environments enabled, the empty positions next to a region hold ring tiles. A ring
// tile depends only on its neighbour mask and the content key, which its manifest records, so every update brings the whole ring up to date and
// redraws only the tiles whose mask, key or file changed; a flip adds or removes the ring with the ocean tile. Ring writes happen after the renders
// and before the zoom, in this serialized section; their positions are zoom leaves and are kept from base-tile cleanup. The ring reports the
// positions it wrote or removed until this update commits (ring.Commit), so a retry still regenerates a failed attempt's ancestors.
//
// The 3D tileset (ADR 0058, tileset): the render callback writes and stages each rendered region's 3D tile; after the 2D zoom and cleanup this
// update recomposes the changed 3D ancestors and replaces the tileset index last, then removes superseded 3D files past their retention, inside
// this serialized section.
internal sealed class MapUpdateCoordinator(AppConfiguration config, RDBMap map, TileImageWriter writer,
    Func<Guid, CancellationToken, Task> render, Action<CancellationToken> cleanupProcessed = null, Func<CancellationToken, Task> membershipRefreshed = null,
    EnvironmentSwitch environment = null, Func<bool, CancellationToken, Task> environmentChanged = null,
    Func<CancellationToken, Task<SkiaSharp.SKColor>> voidOcean = null, OceanRingOutput ring = null,
    Func<CancellationToken, Task<DirectBitmap>> farOcean = null, RegionTilesetOutput tileset = null) {
    // Replaced wholesale and never mutated in place, so IsKnown may be read from any thread.
    private volatile Dictionary<Guid, (Vector2? Location, bool Online)> _committed = Capture(map);
    private readonly HashSet<Vector2> _pending = new();
    // Both the HTTP worker and delayed environment renders (ADR 0037) enter UpdateAsync; one runs at a time.
    private int _tileWork;
    internal bool HasTileWork => Volatile.Read(ref _tileWork) != 0;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly VoidOceanFollower _ocean = new(environment?.Enabled, environmentChanged);
    private static (int X, int Y) Position(Vector2 location) => ((int)location.X, (int)location.Y);

    /// <summary>The region positions of a membership snapshot (every member with a known location, offline ones too).</summary>
    internal static HashSet<(int X, int Y)> RegionPositions(IEnumerable<Vector2?> locations) =>
        locations.Where(l => l.HasValue).Select(l => Position(l.Value)).ToHashSet();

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
        Interlocked.Increment(ref _tileWork);
        try {
            await _serial.WaitAsync(ct).ConfigureAwait(false);
            try { await UpdateSerializedAsync(id, ct).ConfigureAwait(false); }
            finally { _serial.Release(); }
        } finally { Interlocked.Decrement(ref _tileWork); }
    }

    private async Task UpdateSerializedAsync(Guid id, CancellationToken ct) {
        // Region 3D tiles staged by an earlier update that did not commit are not published by this one (ADR 0058).
        tileset?.BeginUpdate();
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
        // A flip redraws the void ocean: the ocean tile now, and every live ancestor bottom-up (each level is rebuilt before the next reads it).
        var redrawn = await _ocean.PrepareAsync(enabled, current.Values.Select(value => value.Location), ct).ConfigureAwait(false);
        OceanRingOutput.Result ocean = null;
        if (ring != null) ocean = await ring.UpdateAsync(enabled == true, RegionPositions(current.Values.Select(v => v.Location)), ct).ConfigureAwait(false);
        var coordinates = _pending.Concat(affected.Select(member => current[member].Location.Value)).Concat(redrawn)
            .Concat(ocean?.Changed.Select(p => new Vector2(p.X, p.Y)) ?? Array.Empty<Vector2>()).Distinct().ToArray();
        SkiaSharp.SKColor? fill = enabled == true && voidOcean != null ? await voidOcean(ct).ConfigureAwait(false) : null;
        using var far = enabled == true && farOcean != null ? await farOcean(ct).ConfigureAwait(false) : null;
        using var zoom = new SuperTileGenerator(config, map, enabled, fill, far?.Bitmap, ocean?.Live);
        zoom.RegenerateAncestors(coordinates, ct);
        ct.ThrowIfCancellationRequested();
        writer.RemoveDeadTiles(map, zoom.LiveNodeIds(), ct, ocean?.Ring);
        // The 3D tileset (ADR 0058): the regions rendered above, their changed ancestors, the index last, then the superseded files past retention.
        // A failed 3D commit is a warning and is retried by the next update; it never fails this 2D update.
        tileset?.CommitOrDefer(RegionPositions(current.Values.Select(v => v.Location)), authoritative: true, rebuildAll: false, map.AcquireCleanupLease, ct);
        cleanupProcessed?.Invoke(ct);
        _committed = current;
        _ocean.Commit(enabled);
        _pending.Clear();
        ring?.Commit();
    }
}

/// <summary>
/// Which environment value the published void ocean (the ocean tile and the zoom fill) was drawn with, and what a change of it requires (ADR 0049).
/// An update calls <see cref="PrepareAsync"/> after its membership refresh and its renders and before any zoom output, then
/// <see cref="Commit"/> after every write succeeded. On a change the drawn value becomes unknown <i>before</i> the ocean tile is redrawn, so an
/// update that fails anywhere after that leaves the next update to redraw everything again, whichever value it then sees.
/// </summary>
internal sealed class VoidOceanFollower(bool? drawn, Func<bool, CancellationToken, Task> redrawOceanTile) {
    private bool? _drawn = drawn;
    private bool _unknown;

    /// <summary>The value the published output was drawn with; null without a switch or while a redraw is unfinished (see <see cref="Unknown"/>).</summary>
    internal bool? Drawn => _unknown ? null : _drawn;
    /// <summary>A redraw began and has not been committed.</summary>
    internal bool Unknown => _unknown;

    /// <summary>
    /// The coordinates whose zoom ancestors must be regenerated because of the environment value (every located member when it changed or an
    /// earlier redraw did not finish; none otherwise), after redrawing the ocean tile with <paramref name="now"/>.
    /// </summary>
    internal async Task<Vector2[]> PrepareAsync(bool? now, IEnumerable<Vector2?> locations, CancellationToken ct) {
        var (flipped, redraw) = MapUpdateCoordinator.VoidOceanRedraw(_unknown ? null : _drawn, now, locations);
        if (_unknown && now != null) (flipped, redraw) = (true, locations.Where(l => l.HasValue).Select(l => l.Value).Distinct().ToArray());
        if (!flipped) return Array.Empty<Vector2>();
        _unknown = true;
        if (now is bool value && redrawOceanTile != null) await redrawOceanTile(value, ct).ConfigureAwait(false);
        return redraw;
    }

    /// <summary>Every write of the update succeeded: the output now shows <paramref name="now"/>.</summary>
    internal void Commit(bool? now) { _drawn = now; _unknown = false; }
}
