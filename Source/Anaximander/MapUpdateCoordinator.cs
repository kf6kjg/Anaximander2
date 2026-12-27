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
//
// Members with an unknown position (ADR 0061) are skipped, never a reason to stop: every located member renders and publishes as usual, one
// warning per update names the unknown ones, and every removal is held back while any exists (the dead-tile sweep, the processed-data sweep, the
// ring's removals and overwrites, the 3D tileset's drops and retention cleanup). A member whose position was known keeps it (RDBMap carries the
// last snapshot's position over), so it still equals its committed entry and is not treated as removed.
//
// Partial updates (ADR 0100): the regions around a notification are compared, not drawn: render says whether it wrote the region's base tile, and only the ancestors of tiles that were
// written, or whose region moved, came or left, are composed again. Both sets last until an update commits, because a retry finds the tiles a failed attempt wrote to be up to date.
// A forced notification draws its neighbourhood without comparing, and so does every retry until one succeeds. beginOutput runs before the first write outside render, committed after
// the last one, with the region positions and the ring's.
internal sealed class MapUpdateCoordinator(AppConfiguration config, RDBMap map, TileImageWriter writer,
    Func<Guid, bool, CancellationToken, Task<bool>> render, Action<CancellationToken> cleanupProcessed = null, Func<CancellationToken, Task> membershipRefreshed = null,
    EnvironmentSwitch environment = null, Func<bool, CancellationToken, Task> environmentChanged = null,
    Func<CancellationToken, Task<SkiaSharp.SKColor>> voidOcean = null, OceanRingOutput ring = null,
    Func<CancellationToken, Task<DirectBitmap>> farOcean = null, RegionTilesetOutput tileset = null, Action<string> warn = null,
    Action rendersDone = null, Action beginUpdate = null, Action beginOutput = null,
    Action<IReadOnlySet<(int X, int Y)>, IReadOnlySet<(int X, int Y)>, CancellationToken> committed = null) {
    /// <summary>As the primary constructor, with a render that always draws.</summary>
    internal MapUpdateCoordinator(AppConfiguration config, RDBMap map, TileImageWriter writer, Func<Guid, CancellationToken, Task> render, Action<CancellationToken> cleanupProcessed = null,
        Func<CancellationToken, Task> membershipRefreshed = null, EnvironmentSwitch environment = null, Func<bool, CancellationToken, Task> environmentChanged = null,
        Func<CancellationToken, Task<SkiaSharp.SKColor>> voidOcean = null, OceanRingOutput ring = null, Func<CancellationToken, Task<DirectBitmap>> farOcean = null,
        RegionTilesetOutput tileset = null, Action<string> warn = null, Action rendersDone = null)
        : this(config, map, writer, async (id, _, ct) => { await render(id, ct).ConfigureAwait(false); return true; }, cleanupProcessed, membershipRefreshed, environment, environmentChanged,
            voidOcean, ring, farOcean, tileset, warn, rendersDone) { }

    private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(MapUpdateCoordinator));
    private readonly Action<string> _warn = warn ?? LOG.Warn;
    // Replaced wholesale and never mutated in place, so IsKnown may be read from any thread.
    private volatile Dictionary<Guid, (Vector2? Location, bool Online)> _committed = Capture(map);
    private readonly HashSet<Vector2> _pending = new();
    // Of the pending positions, those whose neighbourhood is drawn without comparing.
    private readonly HashSet<Vector2> _forced = new();
    // Regions notified, and whether drawing was asked for, until their positions are pending: the membership read in between can fail.
    private readonly Dictionary<Guid, bool> _asked = new();
    // Where a base tile was written, and where a region came, left or changed, since the last commit: what the ancestors have to be composed from again.
    private readonly HashSet<Vector2> _written = new();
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
    /// The one warning of a run or refresh that has members of unknown position (ADR 0061): which they are, that they are skipped, when they
    /// will be drawn, and that removal waits.
    /// </summary>
    internal static string UnlocatedWarning(IReadOnlyCollection<Guid> unlocated, int members) {
        string ids = string.Join(", ", unlocated.Select(id => id.ToString("D")));
        string scope = unlocated.Count == members
            ? $"Every one of the {members} estate member(s) has an unknown position, so no region is drawn and nothing is removed"
            : $"{unlocated.Count} of {members} estate member(s) have an unknown position and are skipped; the others are drawn as usual";
        return $"{scope}. Unknown: {ids}. Each will be drawn once it comes online or its by_uuid file is restored. "
            + "Tile cleanup is withheld until every member's position is known.";
    }

    /// <summary>
    /// Whether the void ocean must be redrawn because the resolved environment value differs from the one the output was drawn with (ADR 0049),
    /// and then the coordinates whose zoom ancestors are regenerated: every member with a location, so that every live ancestor at every level
    /// is rebuilt bottom-up with the new empty-space colour. Without a switch (null) nothing flips.
    /// </summary>
    internal static (bool Flipped, Vector2[] Redraw) VoidOceanRedraw(bool? drawn, bool? now, IEnumerable<Vector2?> locations) {
        if (now == drawn) return (false, Array.Empty<Vector2>());
        return (true, locations.Where(location => location.HasValue).Select(location => location.Value).Distinct().ToArray());
    }

    public Task UpdateAsync(Guid id, CancellationToken ct) => UpdateAsync(id, force: false, ct);

    /// <param name="force">Draw the region and its neighbours without looking whether they changed.</param>
    public async Task UpdateAsync(Guid id, bool force, CancellationToken ct) {
        Interlocked.Increment(ref _tileWork);
        try {
            await _serial.WaitAsync(ct).ConfigureAwait(false);
            try { await UpdateSerializedAsync(id, force, ct).ConfigureAwait(false); }
            finally { _serial.Release(); }
        } finally { Interlocked.Decrement(ref _tileWork); }
    }

    private async Task UpdateSerializedAsync(Guid id, bool force, CancellationToken ct) {
        // Region 3D tiles staged by an earlier update that did not commit are not published by this one (ADR 0058).
        tileset?.BeginUpdate();
        beginUpdate?.Invoke();
        _asked[id] = force || _asked.GetValueOrDefault(id);
        await map.UpdateMapAsync(ct).ConfigureAwait(false);
        // The members' region databases may have changed: an [Environment] Enabled = auto that could not resolve asks again (ADR 0048).
        if (membershipRefreshed != null) await membershipRefreshed(ct).ConfigureAwait(false);
        var current = Capture(map);
        foreach (var unknown in _asked.Keys.Where(asked => !current.ContainsKey(asked) && !_committed.ContainsKey(asked)).ToArray()) _asked.Remove(unknown);
        if (!_asked.ContainsKey(id)) throw new InvalidOperationException("Unknown region notification.");
        // A member with no known position is skipped, not a reason to stop (ADR 0061). One that was located keeps its position: RDBMap carries
        // the last snapshot's location over when its row disappears, so it still compares equal to its committed entry and is not treated as removed.
        var unlocated = map.GetUnlocatedRegionIds();
        if (unlocated.Count > 0) _warn(UnlocatedWarning(unlocated, current.Count));
        // Incomplete coordinates must never erase a possibly still occupied quadrant: every removal below waits for a complete snapshot.
        bool cleanup = unlocated.Count == 0;
        if (cleanup && !map.CanAuthorizeCleanup) throw new DatabaseException("Incomplete member coordinates; retaining existing map output.");
        var changed = new HashSet<Guid>(_asked.Keys);
        foreach (var member in current.Keys.Union(_committed.Keys))
            if (!current.TryGetValue(member, out var now) || !_committed.TryGetValue(member, out var old) || now != old) changed.Add(member);
        foreach (var member in changed) {
            bool was = _committed.TryGetValue(member, out var old), isNow = current.TryGetValue(member, out var now);
            foreach (var location in new[] { was ? old.Location : null, isNow ? now.Location : null }) {
                if (location is not { } position) continue;
                _pending.Add(position);
                if (!was || !isNow || old != now) _written.Add(position);
                if (_asked.GetValueOrDefault(member)) _forced.Add(position);
            }
        }
        _asked.Clear();
        // Adjacent prim bounds can cross region borders; look at both old and new neighborhoods.
        static bool Near(HashSet<Vector2> positions, Vector2 location) => positions.Any(p => Math.Abs(p.X - location.X) <= 1 && Math.Abs(p.Y - location.Y) <= 1);
        var affected = current.Where(pair => pair.Value.Location is { } location && Near(_pending, location)).OrderBy(pair => pair.Value.Location.Value.X).ThenBy(pair => pair.Value.Location.Value.Y).Select(pair => pair.Key).ToArray();
        // Read after the notification, so what it told of is in them; the drawing takes the rows the comparison read.
        await using (var rows = map.ShareRows(affected, ct))
        foreach (var member in affected) {
            var location = current[member].Location.Value;
            bool written = true; // A render that fails may have written its tile already.
            try { written = await render(member, Near(_forced, location), ct).ConfigureAwait(false); }
            finally { if (written) _written.Add(location); rows.Done(member); }
        }
        beginOutput?.Invoke();
        bool? enabled = environment?.Enabled;
        // A flip redraws the void ocean: the ocean tile now, and every live ancestor bottom-up (each level is rebuilt before the next reads it).
        var redrawn = await _ocean.PrepareAsync(enabled, current.Values.Select(value => value.Location), ct).ConfigureAwait(false);
        OceanRingOutput.Result ocean = null;
        if (ring != null) ocean = await ring.UpdateAsync(enabled == true, RegionPositions(current.Values.Select(v => v.Location)), ct, cleanup).ConfigureAwait(false);
        var coordinates = _written.Concat(redrawn)
            .Concat(ocean?.Changed.Select(p => new Vector2(p.X, p.Y)) ?? Array.Empty<Vector2>()).Distinct().ToArray();
        bool compose = coordinates.Length > 0; // Otherwise the generator only says which tiles are live.
        SkiaSharp.SKColor? fill = compose && enabled == true && voidOcean != null ? await voidOcean(ct).ConfigureAwait(false) : null;
        using var far = compose && enabled == true && farOcean != null ? await farOcean(ct).ConfigureAwait(false) : null;
        rendersDone?.Invoke(); // The renderer's one summary of what this batch of renders could not draw as intended.
        using var zoom = new SuperTileGenerator(config, map, enabled, fill, far?.Bitmap, ocean?.Live);
        zoom.RegenerateAncestors(coordinates, ct);
        ct.ThrowIfCancellationRequested();
        if (cleanup) writer.RemoveDeadTiles(map, zoom.LiveNodeIds(), ct, ocean?.Ring);
        // The 3D tileset (ADR 0058): the regions rendered above, their changed ancestors, the index last, then the superseded files past retention.
        // A failed 3D commit is a warning and is retried by the next update; it never fails this 2D update.
        var positions = RegionPositions(current.Values.Select(v => v.Location));
        var tiles = tileset?.CommitOrDefer(positions, authoritative: cleanup, rebuildAll: false, map.AcquireCleanupLease, ct);
        if (cleanup) cleanupProcessed?.Invoke(ct);
        _committed = current;
        _ocean.Commit(enabled);
        _pending.Clear();
        _forced.Clear();
        _written.Clear();
        ring?.Commit();
        // A 3D commit that failed is owed: a process that starts before it is made has to look at every ancestor.
        if (tiles is not { Failed: true }) committed?.Invoke(positions, ocean?.Live, ct);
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
