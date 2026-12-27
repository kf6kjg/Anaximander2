using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using Anaximander.Tiles3D.Structures;
using DataReader;

namespace Anaximander.Reuse;

/// <summary>What is to be done for a region.</summary>
internal enum RegionVerdict {
    /// <summary>Its position is unknown (ADR 0061): nothing.</summary>
    Unlocated,
    /// <summary>It cannot be drawn now; the <c>DefaultTiles</c> settings say what stands in for it.</summary>
    Placeholder,
    /// <summary>Nothing it is drawn from has changed.</summary>
    Unchanged,
    /// <summary>Only what scripts change has changed, and too little of it.</summary>
    Skipped,
    /// <summary>It has to be drawn.</summary>
    Draw,
}

/// <param name="Score">How much of the region changed, 0 to 1.</param>
/// <param name="Reason">Why, for the log.</param>
internal sealed record Assessment(Guid Region, int X, int Y, RegionVerdict Verdict, double Score, string Reason) {
    /// <summary>An asset may read otherwise than it did, which no key shows: the 3D tile is baked again with the 2D one.</summary>
    internal bool AssetsChanged { get; init; }
    internal bool NeedsWork => Verdict is RegionVerdict.Draw or RegionVerdict.Placeholder;
    public override string ToString() => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Region} at {X},{Y}: {Reason} ({Score * 100:0.###} %)");
}

/// <summary>
/// Decides whether a region's tiles have to be drawn again, draws them, and keeps the records that decide it the next time (ADR 0100). A batch run, a server's start and a
/// server's update notifications all come through here. The 2D tile and the 3D one follow one decision and are drawn from the same rows.
/// </summary>
internal sealed class RegionUpdater(AppConfiguration config, RDBMap map, TileImageWriter writer, TileGenerator generator, TextureCache textures, ProcessedRegionStore processed,
    Func<bool> environmentEnabled, OceanRingOutput ring, RegionTilesetOutput tileset, RegionStructureBaker structures, ReuseRecords records, Eep.LookSalt lookSalt) {
    private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(RegionUpdater));

    /// <summary>The smallest score, 0 to 1, at which changes that scripts can make are drawn by themselves; at 0 every one is, lights included.</summary>
    private readonly double _threshold = config.Startup.ScriptedRedrawThreshold / 100;
    private readonly TimeSpan _deadline = TimeSpan.FromSeconds(config.MapTileInfo.RenderTimeoutSeconds);
    // Each missing asset is tried once a run, and every region that misses it takes the answer.
    private volatile ConcurrentDictionary<AssetMiss, Lazy<Task<bool>>> _tried = new();
    private int _gridRemoved;

    /// <summary>Test seams: whether an online region answers, and which code draws.</summary>
    internal Func<Region, CancellationToken, Task<bool>> Accessible { get; init; } = (region, ct) => region.IsCurrentlyAccessibleAsync(ct);
    internal string Code { get; init; } = CodeIdentity.Current;

    /// <summary>A new run or update starts: the assets that were missing are tried again.</summary>
    internal void BeginRun() => _tried = new();

    // ---- Regions ----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// What a region needs. A region that needs nothing is left as published: its <c>by_uuid</c> file is there and its 3D tile is in the tileset or staged for it, when an earlier
    /// run stopped before it got that far.
    /// </summary>
    /// <param name="always">Ask for no comparison: the region is drawn if it can be.</param>
    internal async Task<Assessment> AssessAsync(Guid id, bool always, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        var region = map.GetRegionByUUID(id);
        if (region?.Location is not { } location) return new Assessment(id, 0, 0, RegionVerdict.Unlocated, 0, "its position is unknown");
        int x = (int)location.X, y = (int)location.Y;
        Assessment Result(RegionVerdict verdict, double score, string reason) => new(id, x, y, verdict, score, reason);
        if (!await CanDrawAsync(region, ct).ConfigureAwait(false)) return Result(RegionVerdict.Placeholder, 0, "it is offline or does not answer");
        if (always) return Result(RegionVerdict.Draw, 1, "asked for");
        if (records.LoadRegion(x, y) is not { } record) return Result(RegionVerdict.Draw, 1, "there is no record of what was drawn");
        if (writer.StampOf(x, y) != record.Tile) return Result(RegionVerdict.Draw, 1, "its tile is missing or not the one that was written");
        bool wants3D = tileset is { CanWrite: true };
        if (wants3D && record.Contents == null) return Result(RegionVerdict.Draw, 1, "it has no 3D tile");
        if (wants3D && !tileset.HasFiles(record.Contents)) return Result(RegionVerdict.Draw, 1, "a file of its 3D tile is missing or damaged");

        var rows = await generator.ReadRegionRowsAsync(region, adjacentTerrain: tileset != null, ct).ConfigureAwait(false);
        var state = StateOf(region, x, y, rows, ct);
        var change = Compare(record.State, state);
        if (change.Verdict == RegionVerdict.Draw) return Result(change.Verdict, change.Score, change.Reason);
        if (!await StillMissingAsync(record.Misses, ct).ConfigureAwait(false)) 
            return Result(RegionVerdict.Draw, 1, "an asset that was missing can be read now, or could not be checked") with { AssetsChanged = true };

        writer.WriteLookup(x, y, 1, id, ct);
        if (wants3D && !tileset.Holds(x, y, record.Contents, looks: rows.Environment != null)) {
            var kept = record.Contents;
            bool staged = await tileset.StageRegionAsync(x, y, id.ToString(), _ => Task.FromResult<(DirectBitmap, Terrain, RegionStructure, Eep.EnvironmentField)>(
                (null, rows.Terrain, new RegionStructure(null, true, kept.Structure, null) {
                    ReusedTerrain = kept.Terrain, ReusedBounds = kept.StructureBounds, ReusedError = kept.StructureError, ReusedPlants = kept.Plants, ReusedPlantsBounds = kept.PlantsBounds,
                }, rows.Environment)), ct).ConfigureAwait(false);
            if (!staged) return Result(RegionVerdict.Draw, 1, "its 3D tile cannot be published again");
        }
        return Result(change.Verdict, change.Score, change.Reason);
    }

    /// <summary>What a change from one state to another asks for.</summary>
    internal (RegionVerdict Verdict, double Score, string Reason) Compare(RegionState drawn, RegionState now) {
        if (!drawn.Look.AsSpan().SequenceEqual(now.Look)) return (RegionVerdict.Draw, 1, "the code, the settings, the environment or the ground's textures changed");
        if (!drawn.Main.AsSpan().SequenceEqual(now.Main)) return (RegionVerdict.Draw, drawn.MainSketch.Distance(now.MainSketch), "the ground or an object changed");
        if (drawn.Scripted.AsSpan().SequenceEqual(now.Scripted)) return (RegionVerdict.Unchanged, 0, "nothing changed");
        double score = drawn.ScriptedSketch.Distance(now.ScriptedSketch);
        return score >= _threshold ? (RegionVerdict.Draw, score, "scripted objects changed") : (RegionVerdict.Skipped, score, "scripted objects changed a little");
    }

    /// <summary>
    /// Draws a region, or what stands in for one that cannot be drawn, and records what it was drawn from. Whether its base tile was written, so that the tiles above it are out of date.
    /// </summary>
    /// <param name="found">What <see cref="AssessAsync"/> found: the region is not asked again whether it answers, since its rows are in the database either way.</param>
    /// <param name="fresh">Bake the 3D tile even if a published one could be taken again.</param>
    internal async Task<bool> DrawAsync(Assessment found, bool fresh, CancellationToken ct) {
        ct.ThrowIfCancellationRequested();
        if (!found.NeedsWork) return false;
        var id = found.Region;
        var region = map.GetRegionByUUID(id);
        if (region?.Location is not { } location) return false; // Unknown position (ADR 0061): skipped; membership is retained and cleanup withheld.
        int x = (int)location.X, y = (int)location.Y;
        // ADR 0085: the regions rendering at once share the bound; the last ones split their passes over every core.
        using var share = RenderParallelism.Share();
        if (found.Verdict == RegionVerdict.Placeholder) return await DrawPlaceholderAsync(region, x, y, ct).ConfigureAwait(false);

        BeginOutput();
        records.RemoveRegion(x, y);
        RegionRows rows;
        var missed = new AssetMisses(bake: false);
        // The processed-data scope covers the 2D render only; it ends before the 3D stage so the bake neither retains values for a
        // commit that already ran nor keeps the loaded scope while it waits for a bake slot (ADR 0060).
        using (var scope = textures?.BeginRegion(processed, id, ct)) {
            DirectBitmap tile;
            AssetMisses.Current = missed;
            try { (tile, rows) = await generator.RenderRegionAsync(region, adjacentTerrain: tileset != null, ct).ConfigureAwait(false); }
            finally { AssetMisses.Current = null; }
            ring.Disown(x, y, ct);
            using (tile) writer.WriteTile(x, y, 1, id, tile.Bitmap, ct);
            scope?.Commit(ct);
        }
        var stamp = writer.StampOf(x, y);
        // Before the bake, which poses the objects for itself.
        var state = StateOf(region, x, y, rows, ct);

        // ADR 0058: the region's 3D tile; written now, published when the update commits. Isolated from the 2D update: a failure other
        // than cancellation is a warning and keeps the published 3D tile; nothing is drawn when the 3D folder or index belongs to the operator.
        // ADR 0060, 0063: the structures and the drape with their traced shadows are one bake. A bake is reused whole only from the same state (ADR 0100), as when a
        // run stopped before it recorded the region or only the 2D file was lost: a change that draws the 2D tile bakes the 3D one.
        // structures are clipped only along edges with a member region (online, or offline with a known position).
        IReadOnlyList<AssetMiss> baked = [];
        RegionContents contents = null;
        bool complete = true;
        if (tileset != null) {
            bool staged = await tileset.StageRegionAsync(x, y, id.ToString(), async token => {
                var bake = await structures.BakeRegionAsync(region, x, y, Neighbours(x, y), rows, tileset.IsPublishedStructure, tileset.IsPublishedTerrain, token,
                    tileset.IsPublishedPlants, () => tileset.HasStructures(x, y), state.Whole(), fresh || found.AssetsChanged).ConfigureAwait(false);
                baked = bake.Misses;
                return (bake.Drape, bake.Terrain, bake.Structure, bake.Environment);
            }, ct).ConfigureAwait(false);
            contents = staged ? tileset.StagedContents(x, y) : null;
            // Without a 3D tile that should have been made, or with one that was given up, there is no record, and the region is drawn at the next chance.
            complete = !tileset.CanWrite || contents != null && baked != null;
        }
        if (complete && stamp is { } written && missed.Misses.Union(baked).ToArray() is { Length: <= AssetMisses.MaxRecorded } misses)
            records.SaveRegion(x, y, new RegionRecord(state, written, misses, contents), ct);
        return true;
    }

    /// <summary>One region of an update notification: assessed, then drawn if it needs it. Whether its base tile was written.</summary>
    internal async Task<bool> UpdateAsync(Guid id, bool force, CancellationToken ct) {
        var found = await AssessAsync(id, force, ct).ConfigureAwait(false);
        if (found.Verdict != RegionVerdict.Unlocated) LOG.Info($"{Describe(found.Verdict)} {found}.");
        return await DrawAsync(found, force, ct).ConfigureAwait(false);
    }

    internal static string Describe(RegionVerdict verdict) => verdict switch { RegionVerdict.Draw => "Drawing", RegionVerdict.Placeholder => "Standing in for", _ => "Keeping" };

    private async Task<bool> CanDrawAsync(Region region, CancellationToken ct) => region.IsListedAsOnline()
        && (config.DefaultTiles.CrashedRegion.Equals("ignore", StringComparison.OrdinalIgnoreCase) || await Accessible(region, ct).ConfigureAwait(false));

    private async Task<bool> DrawPlaceholderAsync(Region region, int x, int y, CancellationToken ct) {
        var defaults = config.DefaultTiles;
        bool online = region.IsListedAsOnline();
        string mode = online ? defaults.CrashedRegion : defaults.OfflineRegion;
        byte[] bytes;
        if (mode.Equals("image", StringComparison.OrdinalIgnoreCase)) bytes = File.ReadAllBytes(online ? defaults.CrashedRegionImage : defaults.OfflineRegionImage);
        else if (mode.Equals("color", StringComparison.OrdinalIgnoreCase)) {
            var color = online ? Color.FromArgb(defaults.CrashedRegionRed, defaults.CrashedRegionGreen, defaults.CrashedRegionBlue)
                : Color.FromArgb(defaults.OfflineRegionRed, defaults.OfflineRegionGreen, defaults.OfflineRegionBlue);
            using var tile = generator.GenerateConstantColorTile(color);
            bytes = writer.Encode(tile.Bitmap);
        }
        else if (writer.GetTileModDate(x, y, 1) == null || ring.IsOwnedTile(x, y)) {
            // No previous image exists for this offline member (an ocean ring tile of ours is not one, ADR 0051): keep its coordinate with an
            // ocean placeholder.
            bool enabled = environmentEnabled();
            using var tile = await generator.GenerateOceanTileAsync(enabled, ct).ConfigureAwait(false);
            bytes = writer.Encode(tile.Bitmap, fastPng: enabled);
        }
        else return false; // Its last tile stays, and so does the record of it.
        BeginOutput();
        bool written = writer.WritePlaceholder(x, y, region.Id, bytes, ct);
        ring.Disown(x, y, ct);
        if (written) records.RemoveRegion(x, y);
        return written;
    }

    private int Neighbours(int x, int y) => StructureBake.NeighbourMask((dx, dy) => map.GetRegionByLocation(x + dx, y + dy) != null);

    private RegionState StateOf(Region region, int x, int y, RegionRows rows, CancellationToken ct) =>
        RegionState.Of(region.Id, x, y, Neighbours(x, y), rows, Common(), ct);

    // By the settings that can change while the process runs: only the resolved [Environment] Enabled.
    private readonly ConcurrentDictionary<bool, byte[]> _common = new();
    private byte[] Common() => _common.GetOrAdd(environmentEnabled(), enabled =>
        RegionState.Common(Code, w => ConfigurationKey.Write(w, config, enabled, tileset?.Textures != null ? "ktx2" : "png"), lookSalt));

    /// <summary>
    /// Whether every read that gave nothing when the region was drawn still gives nothing, by the 3D bake's rule (ADR 0060): one that now gives something, that fails or that does
    /// not end in time asks for a new drawing.
    /// </summary>
    private async Task<bool> StillMissingAsync(IReadOnlyList<AssetMiss> misses, CancellationToken ct) {
        if (misses.Count == 0) return true;
        var tried = _tried;
        var answers = misses.Select(miss => tried.GetOrAdd(miss, one => new Lazy<Task<bool>>(() => TryAsync(one, ct))).Value);
        foreach (var answer in answers.ToArray()) if (!await answer.WaitAsync(ct).ConfigureAwait(false)) return false;
        return true;
    }

    private async Task<bool> TryAsync(AssetMiss miss, CancellationToken ct) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_deadline);
        try { return await generator.RegionRenderer.ReadsNothingAsync(miss, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is not OperationCanceledException) { LOG.Warn("A missing asset could not be checked; the regions that use it are drawn again.", error); return false; }
    }

    // ---- The grid ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A write that the tiles above it depend on is about to happen: until <see cref="Commit"/>, no record says that the zoom tiles match the base tiles, so a run that stops in
    /// between is followed by one that composes them all again.
    /// </summary>
    internal void BeginOutput() {
        if (Volatile.Read(ref _gridRemoved) != 0) return;
        records.RemoveGrid();
        Volatile.Write(ref _gridRemoved, 1);
    }

    /// <summary>The grid's record: null when the last run did not finish.</summary>
    internal GridRecord LoadGrid() => records.LoadGrid();

    /// <summary>Every tile is written: record what the zoom tiles were composed from.</summary>
    /// <param name="regions">Every region position.</param>
    /// <param name="ocean">Every ocean ring tile's position.</param>
    internal void Commit(IEnumerable<(int X, int Y)> regions, IEnumerable<(int X, int Y)> ocean, CancellationToken ct) {
        records.SaveGrid(new GridRecord(GridKey(), regions.Concat(ocean ?? []).ToHashSet()), ct);
        Volatile.Write(ref _gridRemoved, 0);
    }

    /// <summary>What the zoom tiles and the 3D ancestors depend on besides the tiles below them: the code, the settings, and the ocean tile, which fills their empty space.</summary>
    internal byte[] GridKey() => RegionState.Digest("grid", w => {
        w.Text(Code);
        w.Int(environmentEnabled() ? 1 : 0); w.Int(config.TileZooming.HighestZoomLevel); w.Int(config.MapTileInfo.PixelScale);
        w.Text(config.MapTileInfo.ImageFormat.ToUpperInvariant()); w.Text(config.MapTileInfo.TileNameFormat); w.Text(DetailCell.Of(config).Name);
        w.Int(config.MapTileInfo.OceanColorRed); w.Int(config.MapTileInfo.OceanColorGreen); w.Int(config.MapTileInfo.OceanColorBlue);
        w.Text(tileset?.Textures != null ? "ktx2" : "png");
        string ocean = Path.Combine(writer.TileFolder, writer.OceanTileFileName);
        w.Bytes(File.Exists(ocean) ? SHA256.HashData(File.ReadAllBytes(ocean)) : null);
    });

    /// <summary>Removes the records of positions that no longer hold a region, with their tiles and under the same authority.</summary>
    internal void RemoveStale(IReadOnlySet<(int X, int Y)> regions, CancellationToken ct) => records.RemoveExcept(regions, ct);
}
