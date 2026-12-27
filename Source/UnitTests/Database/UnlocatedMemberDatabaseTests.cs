using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Tiles3D;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;

namespace UnitTests.Database;

// ADR 0061: a member whose position is unknown (no regions row, no by_uuid file; offline and never drawn) is skipped. Every other region
// draws and publishes, one warning per run or refresh names the unknown members, and every removal is held back until none is left.
// The fixture's offline member (33333333-...) is that member once its by_uuid file is deleted. Container-free parts: UnlocatedMemberTests
// and OceanRingOutputTests.
public partial class DatabaseTests {
    private sealed class UnlocatedRun : IAsyncDisposable {
        public RDBMap Map; public TileImageWriter Writer; public MapUpdateCoordinator Update; public RegionTilesetOutput Tileset;
        public TextureCache Textures; public TileGenerator Generator;
        public readonly List<string> Warnings = new(); public readonly List<Guid> Rendered = new();
        public int ProcessedCleanups;
        public string Stale1, Stale2, StaleLookup;
        public async ValueTask DisposeAsync() { Generator?.Dispose(); if (Textures != null) await Textures.DisposeAsync(); }
    }

    // The located members are the local one at 1000,1000 and the remote one at 1001,1000; the offline one's position is unknown. A first update
    // draws and publishes both (their tiles, lookups and 3D tiles), then a stale base tile, a stale zoom tile and a stale lookup file are
    // planted: the files a cleanup would remove if it were authorized.
    private async Task<UnlocatedRun> StartWithAnUnknownMember() {
        byte[] terrain = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        foreach (var id in new[] { _localId, _offlineId }) await SeedTerrain(_local, id, terrain);
        await SeedTerrain(_remote, _remoteId, terrain);
        File.Delete(Path.Combine(_output.FullName, "by_uuid", _offlineId.ToString()));
        _config.MapTileInfo.PixelScale = 8;
        var run = new UnlocatedRun { Map = new RDBMap(_config), Writer = new TileImageWriter(_config) };
        Assert.That(run.Map.GetUnlocatedRegionIds(), Is.EqualTo(new[] { _offlineId }));
        Assert.That(run.Map.CanAuthorizeCleanup, Is.False);
        run.Textures = new TextureCache(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
        run.Generator = new TileGenerator(_config, run.Textures);
        run.Tileset = new RegionTilesetOutput(_config.Folders.MapTilePath, _config.TileZooming.HighestZoomLevel, _config.MapTileInfo.PixelScale);
        async Task Render(Guid id, CancellationToken ct) {
            run.Rendered.Add(id);
            var region = run.Map.GetRegionByUUID(id);
            int x = (int)region.Location.Value.X, y = (int)region.Location.Value.Y;
            using (var image = await run.Generator.RenderRegionTileAsync(region, ct)) run.Writer.WriteTile(x, y, 1, id, image.Bitmap, ct);
            await run.Tileset.StageRegionAsync(x, y, id.ToString(), token => run.Generator.RenderRegionDrapeAsync(region, token), ct);
        }
        run.Update = new MapUpdateCoordinator(_config, run.Map, run.Writer, Render, cleanupProcessed: _ => run.ProcessedCleanups++,
            tileset: run.Tileset, warn: run.Warnings.Add);
        await run.Update.UpdateAsync(_localId, default);
        run.Rendered.Clear(); run.Warnings.Clear(); run.ProcessedCleanups = 0;
        run.Stale1 = Path.Combine(_output.FullName, run.Writer.TileFileName(3000, 3000, 1));
        run.Stale2 = Path.Combine(_output.FullName, run.Writer.TileFileName(3000, 3000, 2));
        run.StaleLookup = Path.Combine(_output.FullName, "by_uuid", Guid.NewGuid().ToString());
        foreach (string stale in new[] { run.Stale1, run.Stale2, run.StaleLookup }) File.WriteAllText(stale, "stale");
        return run;
    }

    private string BaseTile(int x, int y) => Path.Combine(_output.FullName, new TileImageWriter(_config).TileFileName(x, y, 1));

    [Test]
    public async Task ARefreshWithAnUnknownMemberDrawsTheOthersWarnsOnceAndHoldsEveryRemovalBack() {
        await using var run = await StartWithAnUnknownMember();
        // The first update (inside the setup) drew and published both located members; the unknown one has nothing.
        Assert.That(File.Exists(BaseTile(1000, 1000)), Is.True); Assert.That(File.Exists(BaseTile(1001, 1000)), Is.True);
        Assert.That(File.Exists(Path.Combine(_output.FullName, "by_uuid", _offlineId.ToString())), Is.False);
        var published = new NodeKey(1, 1001, 1000);
        Assert.That(run.Tileset.Current.ContainsKey(published), Is.True);
        // The remote member leaves the estate; with a position unknown, nothing it owns may be removed.
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _remoteId.ToString()));
        byte[] before = File.ReadAllBytes(BaseTile(1000, 1000));
        await Execute(_local, "UPDATE regionsettings SET water_height=1000 WHERE regionUUID=@id", ("id", _localId.ToString()));
        await run.Update.UpdateAsync(_localId, default);
        Assert.That(run.Rendered, Does.Contain(_localId), "the located members still draw");
        Assert.That(File.ReadAllBytes(BaseTile(1000, 1000)), Is.Not.EqualTo(before));
        Assert.That(run.Warnings, Has.Count.EqualTo(1), "one warning per refresh");
        Assert.That(run.Warnings[0], Does.Contain(_offlineId.ToString("D")).And.Contain("by_uuid file is restored").And.Contain("comes online"));
        Assert.That(run.Map.CanAuthorizeCleanup, Is.False);
        Assert.That(File.Exists(BaseTile(1001, 1000)), Is.True, "the dead-tile sweep is held back");
        Assert.That(File.Exists(Path.Combine(_output.FullName, "by_uuid", _remoteId.ToString())), Is.True, "so is the lookup sweep");
        foreach (string stale in new[] { run.Stale1, run.Stale2, run.StaleLookup }) Assert.That(File.Exists(stale), Is.True, stale);
        Assert.That(run.ProcessedCleanups, Is.Zero, "and the processed-data sweep");
        Assert.That(run.Tileset.Current.ContainsKey(published), Is.True, "and the 3D tileset keeps what it published");
        Assert.That(run.Tileset.Current.Values.All(e => File.Exists(Path.Combine(_config.Folders.MapTilePath, "3d", e.Name))), Is.True);
        await run.Update.UpdateAsync(_localId, default);
        Assert.That(run.Warnings, Has.Count.EqualTo(2), "each refresh warns once");
    }

    [Test]
    public async Task AnUnknownMemberThatComesOnlineIsDrawnItsLookupIsWrittenAndCleanupResumes() {
        await using var run = await StartWithAnUnknownMember();
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _remoteId.ToString()));
        await run.Update.UpdateAsync(_localId, default);
        Assert.That(run.Warnings, Has.Count.EqualTo(1));
        Assert.That(File.Exists(BaseTile(1001, 1000)), Is.True); Assert.That(File.Exists(run.Stale1), Is.True);
        run.Rendered.Clear();
        // It registers at 1000,1001, next to the local member: a refresh draws it like a newly added member and redraws its neighbour.
        await Execute(_core, "INSERT INTO regions(uuid,regionHandle,regionName,locX,locY,serverIP,serverPort) VALUES(@id,0,'Late',1000,1001,'127.0.0.1',9001)",
            ("id", _offlineId.ToString()));
        await run.Update.UpdateAsync(_offlineId, default);
        Assert.That(run.Rendered, Is.EquivalentTo(new[] { _offlineId, _localId }));
        Assert.That(File.Exists(BaseTile(1000, 1001)), Is.True, "drawn");
        Assert.That(File.ReadAllText(Path.Combine(_output.FullName, "by_uuid", _offlineId.ToString())), Is.EqualTo("1000,1001"), "its lookup is written");
        Assert.That(run.Warnings, Has.Count.EqualTo(1), "no warning once every position is known");
        Assert.That(run.Map.GetUnlocatedRegionIds(), Is.Empty); Assert.That(run.Map.CanAuthorizeCleanup, Is.True);
        Assert.That(run.ProcessedCleanups, Is.EqualTo(1), "cleanup is allowed again");
        Assert.That(File.Exists(BaseTile(1001, 1000)), Is.False, "the removed member's tile is swept now");
        foreach (string stale in new[] { run.Stale1, run.Stale2, run.StaleLookup }) Assert.That(File.Exists(stale), Is.False, stale);
        Assert.That(File.Exists(Path.Combine(_output.FullName, "by_uuid", _remoteId.ToString())), Is.False);
        Assert.That(run.Tileset.Current.ContainsKey(new NodeKey(1, 1001, 1000)), Is.False);
        Assert.That(run.Tileset.Current.ContainsKey(new NodeKey(1, 1000, 1001)), Is.True);
        Assert.That(File.Exists(BaseTile(1000, 1000)), Is.True);
    }

    [Test]
    public async Task WhenEveryMemberIsUnknownNothingIsDrawnNothingIsRemovedAndTheUpdateSaysSo() {
        await SeedTerrain(_local, _localId, File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le")));
        _config.MapTileInfo.PixelScale = 8;
        var drawn = new List<Guid>(); var warnings = new List<string>(); int cleaned = 0;
        var map = new RDBMap(_config); var writer = new TileImageWriter(_config);
        await using var textures = new TextureCache(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
        using var generator = new TileGenerator(_config, textures);
        async Task Render(Guid id, CancellationToken ct) {
            drawn.Add(id);
            var region = map.GetRegionByUUID(id);
            using var image = await generator.RenderRegionTileAsync(region, ct);
            writer.WriteTile((int)region.Location.Value.X, (int)region.Location.Value.Y, 1, id, image.Bitmap, ct);
        }
        // The local member is drawn first, as an earlier run would have.
        await Render(_localId, default); drawn.Clear();
        // Now no member has a position: the estate holds only the offline member, and its lookup file is gone. A fresh reader has no memory.
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID<>@id", ("id", _offlineId.ToString()));
        File.Delete(Path.Combine(_output.FullName, "by_uuid", _offlineId.ToString()));
        map = new RDBMap(_config);
        string stale = Path.Combine(_output.FullName, writer.TileFileName(3000, 3000, 1)); File.WriteAllText(stale, "stale");
        string local = BaseTile(1000, 1000); byte[] localBytes = File.ReadAllBytes(local);
        var update = new MapUpdateCoordinator(_config, map, writer, Render, cleanupProcessed: _ => cleaned++, warn: warnings.Add);
        Assert.That(map.GetRegionCount(), Is.EqualTo(1)); Assert.That(map.GetUnlocatedRegionIds(), Is.EqualTo(new[] { _offlineId }));
        await update.UpdateAsync(_offlineId, default);
        Assert.That(drawn, Is.Empty);
        Assert.That(cleaned, Is.Zero);
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("Every one of the 1").And.Contain(_offlineId.ToString("D")).And.Contain("nothing is removed"));
        Assert.That(File.ReadAllBytes(local), Is.EqualTo(localBytes), "a former member's tile is not deleted");
        Assert.That(File.Exists(stale), Is.True);
        Assert.That(File.Exists(Path.Combine(_output.FullName, "by_uuid", _localId.ToString())), Is.True);
        Assert.That(map.CanAuthorizeCleanup, Is.False);
    }

    [Test]
    public async Task AMemberWhosePositionBecomesUnknownBetweenRefreshesKeepsItsCommittedCoordinate() {
        // Seeded without the offline member, so every position is known to begin with.
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _offlineId.ToString()));
        byte[] terrain = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, terrain); await SeedTerrain(_remote, _remoteId, terrain);
        _config.MapTileInfo.PixelScale = 8;
        var warnings = new List<string>(); int cleaned = 0;
        var map = new RDBMap(_config); var writer = new TileImageWriter(_config);
        await using var textures = new TextureCache(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
        using var generator = new TileGenerator(_config, textures);
        async Task Render(Guid id, CancellationToken ct) {
            var region = map.GetRegionByUUID(id);
            using var image = await generator.RenderRegionTileAsync(region, ct);
            writer.WriteTile((int)region.Location.Value.X, (int)region.Location.Value.Y, 1, id, image.Bitmap, ct);
        }
        var update = new MapUpdateCoordinator(_config, map, writer, Render, cleanupProcessed: _ => cleaned++, warn: warnings.Add);
        await update.UpdateAsync(_localId, default);
        Assert.That(cleaned, Is.EqualTo(1));
        // The remote region goes offline and its lookup file is lost: its row is gone and nothing on disk names its position.
        await Execute(_core, "DELETE FROM regions WHERE uuid=@id", ("id", _remoteId.ToString()));
        File.Delete(Path.Combine(_output.FullName, "by_uuid", _remoteId.ToString()));
        await update.UpdateAsync(_remoteId, default);
        Assert.That(map.GetRegionByUUID(_remoteId).Location, Is.EqualTo(new Vector2(1001, 1000)), "the last position is kept");
        Assert.That(map.GetUnlocatedRegionIds(), Is.Empty);
        Assert.That(warnings, Is.Empty, "it is offline, not unknown");
        Assert.That(File.Exists(BaseTile(1001, 1000)), Is.True, "not treated as removed");
        Assert.That(cleaned, Is.EqualTo(2), "cleanup stays authorized");
        // A process that starts in that state has no memory of the position: there it is unknown, and its tile stays.
        File.Delete(Path.Combine(_output.FullName, "by_uuid", _remoteId.ToString()));
        var cold = new RDBMap(_config);
        Assert.That(cold.GetUnlocatedRegionIds(), Is.EqualTo(new[] { _remoteId }));
        Assert.That(cold.CanAuthorizeCleanup, Is.False);
        Assert.That(File.Exists(BaseTile(1001, 1000)), Is.True);
    }

    // The executable's batch run: a grid with an offline member that has no regions row and no by_uuid file used to stop with an error.
    [Test]
    public async Task ExecutableBatchSkipsAnUnknownMemberWarnsOnceAndWithholdsCleanupUntilItsPositionIsKnown() {
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID NOT IN (@local, @offline)", ("local", _localId.ToString()), ("offline", _offlineId.ToString()));
        await SeedTerrain(_local, _localId, File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le")));
        string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
        string app = Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL") ??
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Anaximander", configuration, "Anaximander.dll"));
        Assert.That(File.Exists(app), Is.True, "Build the application or select ANAX_PROCESS_APP_DLL.");
        string maps = Path.Combine(_output.FullName, "maps"), lookups = Path.Combine(maps, "by_uuid");
        Directory.CreateDirectory(lookups);
        string ini = Path.Combine(_output.FullName, "unlocated.ini"), log = Path.Combine(_output.FullName, "console.config");
        File.WriteAllText(log, """
            <log4net><appender name="Console" type="log4net.Appender.ConsoleAppender">
            <layout type="log4net.Layout.PatternLayout"><conversionPattern value="%message%newline" /></layout>
            </appender><root><level value="INFO" /><appender-ref ref="Console" /></root></log4net>
            """);
        File.WriteAllText(ini, $$"""
            [Startup]
            ServerMode=false
            MaxParallelism=1
            [Database]
            MasterDatabaseConnectionString="{{_core}}"
            RDBConnectionStringPartial="Database=region_data;User ID=root;Password=anax-fixture-only;Pooling=false;"
            CommandTimeoutSeconds=5
            [Folders]
            MapTilePath="{{maps}}"
            [AssetsRead]
            DatabaseFolderPath=""
            Servers=""
            [MapTileInfo]
            PixelScale=8
            ImageFormat=PNG
            [TileZooming]
            HighestZoomLevel=2
            """);
        string stale = Path.Combine(maps, "map-1-2000-2000-objects.png"), staleZoom = Path.Combine(maps, "map-2-2000-2000-objects.png");
        string staleLookup = Path.Combine(lookups, Guid.NewGuid().ToString());
        foreach (string file in new[] { stale, staleZoom, staleLookup }) File.WriteAllText(file, "stale");
        async Task<string> Batch() {
            await using var batch = new ChildApplication(app, ini, log, _output.FullName);
            Assert.That(await batch.Exit(), Is.Zero, batch.Output);
            return batch.Output;
        }
        // Run 1: the offline member's position is unknown. The local member is drawn; nothing is removed; one warning names the unknown one.
        string first = await Batch();
        Assert.That(File.Exists(Path.Combine(maps, "map-1-1000-1000-objects.png")), Is.True);
        Assert.That(File.Exists(Path.Combine(lookups, _localId.ToString())), Is.True);
        Assert.That(File.Exists(Path.Combine(lookups, _offlineId.ToString())), Is.False, "nothing is drawn or written for the unknown member");
        foreach (string file in new[] { stale, staleZoom, staleLookup }) Assert.That(File.Exists(file), Is.True, file);
        var warnings = first.Split('\n').Where(line => line.Contains(_offlineId.ToString("D"))).ToArray();
        Assert.That(warnings, Has.Length.EqualTo(1), first);
        Assert.That(warnings[0], Does.Contain("by_uuid file is restored").And.Contain("comes online").And.Contain("1 of 2"));
        Assert.That(first, Does.Not.Contain("Application failed").And.Not.Contain("anax-fixture-only"));
        // Run 2: its lookup file is restored; no position is unknown, there is no warning, and the withheld cleanup runs.
        File.WriteAllText(Path.Combine(lookups, _offlineId.ToString()), "1000,1001");
        string second = await Batch();
        Assert.That(second, Does.Not.Contain("by_uuid file is restored").And.Not.Contain("nothing is removed"));
        Assert.That(File.Exists(Path.Combine(maps, "map-1-1000-1001-objects.png")), Is.True, "the offline member now has its place");
        foreach (string file in new[] { stale, staleZoom, staleLookup }) Assert.That(File.Exists(file), Is.False, file);
        Assert.That(File.Exists(Path.Combine(maps, "map-1-1000-1000-objects.png")), Is.True);
        // Run 3: every member is unknown (the estate holds only the offline member, its lookup file gone). Nothing is drawn, nothing is removed.
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID<>@offline", ("offline", _offlineId.ToString()));
        File.Delete(Path.Combine(lookups, _offlineId.ToString()));
        File.WriteAllText(stale, "stale again");
        string third = await Batch();
        Assert.That(third, Does.Contain("Every one of the 1").And.Contain(_offlineId.ToString("D")));
        Assert.That(File.Exists(stale), Is.True); Assert.That(File.Exists(Path.Combine(maps, "map-1-1000-1000-objects.png")), Is.True);
        Assert.That(File.Exists(Path.Combine(lookups, _localId.ToString())), Is.True);
    }
}
