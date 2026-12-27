using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using DataReader;

namespace Anaximander.Reuse;

/// <summary>
/// The first render of a process, batch or server (ADR 0100): it brings the whole map up to date, drawing only what changed since the tiles in the folder were drawn. The order is what
/// makes a stopped run safe: each region's tile, then its record; the ocean ring; the zoom tiles; the removals; the 3D index; and the grid's record last, which was removed before
/// the first of them. The caller holds the output lease.
/// </summary>
internal sealed class MapPass(AppConfiguration config, RDBMap map, TileImageWriter writer, TileGenerator generator, OceanRingOutput ocean, RegionTilesetOutput tileset, RegionUpdater regions,
    Func<bool> environmentEnabled, Action<CancellationToken> cleanupRecords) {
    private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(MapPass));

    /// <summary>What a pass did.</summary>
    /// <param name="Regions">What was found for each region.</param>
    /// <param name="Written">The positions of the regions whose base tile was written.</param>
    /// <param name="ZoomRebuilt">Every zoom tile was composed; else only those above a change.</param>
    internal sealed record Result(IReadOnlyList<Assessment> Regions, IReadOnlySet<(int X, int Y)> Written, OceanRingOutput.Result Ring, bool ZoomRebuilt, RegionTilesetOutput.Result Tiles3D);

    /// <summary>Test seam: called with the name of each step before it.</summary>
    internal Action<string> Step { get; init; }

    /// <param name="full">Draw and bake everything, whatever the records say.</param>
    internal async Task<Result> RunAsync(bool full, CancellationToken ct) {
        var watch = Stopwatch.StartNew();
        long Lap() { long ms = watch.ElapsedMilliseconds; watch.Restart(); return ms; }
        bool enabled = environmentEnabled();
        var options = new ParallelOptions { MaxDegreeOfParallelism = config.Startup.MaxParallelism, CancellationToken = ct }; // -1 means full parallel.  1 means non-parallel.

        Step?.Invoke("ocean tile");
        LOG.Debug("Writing ocean tile.");
        using (var tile = await generator.GenerateOceanTileAsync(ct).ConfigureAwait(false)) writer.WriteOceanTile(tile.Bitmap, ct, fastPng: enabled);
        // What the zoom tiles were composed from, compared with the ocean tile that is there now.
        var grid = regions.LoadGrid();
        bool rebuildAll = full || grid == null || !grid.Key.AsSpan().SequenceEqual(regions.GridKey());

        Step?.Invoke("regions");
        regions.BeginRun();
        var found = new ConcurrentBag<Assessment>();
        // In order of place, so that few regions' rows are kept for their neighbours at any time.
        var members = map.GetRegionUUIDs().OrderBy(id => map.GetRegionByUUID(id)?.Location?.X).ThenBy(id => map.GetRegionByUUID(id)?.Location?.Y).ToArray();
        await using (var rows = map.ShareRows(members, ct))
            await Parallel.ForEachAsync(members, options, async (id, token) => {
                found.Add(await regions.AssessAsync(id, full, token).ConfigureAwait(false));
                rows.Done(id);
            }).ConfigureAwait(false);
        int Count(RegionVerdict verdict) => found.Count(region => region.Verdict == verdict);
        LOG.Info($"{Count(RegionVerdict.Draw)} region(s) to draw, {Count(RegionVerdict.Placeholder)} offline or not answering, {Count(RegionVerdict.Unchanged)} unchanged, "
            + $"{Count(RegionVerdict.Skipped)} with only small changes by scripts; looked at in {Lap()} ms.");
        foreach (var region in found.Where(region => region.Verdict == RegionVerdict.Skipped).OrderByDescending(region => region.Score)) LOG.Info($"Keeping {region}.");
        // The largest changes first, so that a run that is stopped has done the most useful work.
        var written = new ConcurrentBag<(int X, int Y)>();
        var work = found.Where(region => region.NeedsWork).OrderByDescending(region => region.Score).ThenBy(region => region.X).ThenBy(region => region.Y).ToArray();
        await using (var rows = map.ShareRows(work.Where(region => region.Verdict == RegionVerdict.Draw).Select(region => region.Region), ct))
            await Parallel.ForEachAsync(work, options, async (region, token) => {
                if (!full) LOG.Info($"{RegionUpdater.Describe(region.Verdict)} {region}.");
                Step?.Invoke("region");
                if (await regions.DrawAsync(region, fresh: full, token).ConfigureAwait(false)) written.Add((region.X, region.Y));
                rows.Done(region.Region);
            }).ConfigureAwait(false);
        LOG.Info($"Wrote {written.Count} full res map tile(s) of {found.Count} region(s) in {Lap()} ms.");

        // The ocean ring (ADR 0051): with environments enabled, the empty positions next to a region; the whole ring at startup.
        Step?.Invoke("ring");
        regions.BeginOutput();
        var positions = MapUpdateCoordinator.RegionPositions(map.GetRegionUUIDs().Select(id => map.GetRegionByUUID(id)?.Location));
        var ring = await ocean.UpdateAsync(enabled, positions, ct, cleanup: map.GetUnlocatedRegionIds().Count == 0, redraw: full).ConfigureAwait(false);
        LOG.Info($"Ocean ring: {ring.Ring.Count} position(s), {ring.Drawn} tile(s) drawn, {ring.Changed.Count} written or removed, in {Lap()} ms.");

        Step?.Invoke("zoom");
        SkiaSharp.SKColor? empty = enabled ? await generator.VoidOceanColorAsync(ct).ConfigureAwait(false) : null;
        using var far = enabled ? await generator.GenerateOceanTileAsync(true, ct).ConfigureAwait(false) : null;
        generator.RegionRenderer.SummarizeWaterFallbacks(); // Which regions, if any, lost their wavelets.
        using var zoom = new SuperTileGenerator(config, map, enabled, empty, far?.Bitmap, ring.Live);
        // Taken now: the generation disposes the tree it builds.
        var live = zoom.LiveNodeIds().ToArray();
        bool rebuildZoom = rebuildAll || !zoom.HasEveryZoomTile();
        if (rebuildZoom) {
            zoom.PreloadTileTrees(map.GetRegionUUIDs(), rebuildAll: true);
            zoom.GeneratePreloadedTree(ct);
        }
        else {
            // Where a tile was written, and where one came or left since the zoom tiles were composed.
            var changed = positions.Concat(ring.Live).ToHashSet();
            changed.SymmetricExceptWith(grid.Leaves);
            changed.UnionWith(written);
            changed.UnionWith(ring.Changed);
            zoom.RegenerateAncestors(changed.Select(p => new LibreMetaverse.Vector2(p.X, p.Y)), ct);
        }
        LOG.Info($"{(rebuildZoom ? "Composed every zoom tile" : "Composed the zoom tiles above the changes")} in {Lap()} ms.");

        Step?.Invoke("cleanup");
        if (map.CanAuthorizeCleanup) {
            writer.RemoveDeadTiles(map, live, ct, ring.Ring);
            cleanupRecords(ct);
        }
        // Members of unknown position were named in the startup warning (ADR 0061).
        else if (map.GetUnlocatedRegionIds().Count == 0) LOG.Warn("Tile cleanup withheld: the database snapshot is incomplete.");

        Step?.Invoke("3D");
        RegionTilesetOutput.Result tiles = null;
        if (tileset != null) {
            // Every 3D ancestor is recomposed when the zoom tiles may be out of date as a whole; else those above a changed region, and what is missing or damaged.
            // A failure is a warning, not a failed startup; the first update retries it, with the same checks.
            tiles = tileset.CommitOrDefer(positions, map.CanAuthorizeCleanup, rebuildAll, map.AcquireCleanupLease, ct, verify: true);
            if (!tiles.Failed) LOG.Info(tiles.Skipped ? "3D tiles skipped." : $"3D tiles: {tiles.Nodes} node(s), {tiles.Written} region tile(s) written, " +
                $"{tiles.Composed} ancestor(s) composed, {tiles.Removed} superseded file(s) removed, {tiles.Retained} kept for {config.Tiles3D.RetainHours} h, in {Lap()} ms.");
        }
        Step?.Invoke("grid record");
        ocean.Commit();
        if (tiles is not { Failed: true }) regions.Commit(positions, ring.Live, ct);
        return new Result(found.ToArray(), written.ToHashSet(), ring, rebuildZoom, tiles);
    }
}
