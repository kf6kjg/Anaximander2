using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using NUnit.Framework;

namespace UnitTests.Database;

public partial class DatabaseTests {
    [Test]
    public async Task FailedMoveRetainsCommittedCoordinatesForRetryAndCleanupEscapesLiterals() {
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _offlineId.ToString()));
        byte[] terrain = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, terrain); await SeedTerrain(_remote, _remoteId, terrain);
        _config.MapTileInfo.PixelScale = 8;
        _config.MapTileInfo.TileNameFormat = "map.{Z}+{X}({Y})";
        var map = new RDBMap(_config); var writer = new TileImageWriter(_config);
        await using var textures = new TextureCache(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
        using var generator = new TileGenerator(_config, textures);
        async Task Render(Guid id, CancellationToken ct) {
            var region = map.GetRegionByUUID(id);
            using var image = await generator.RenderRegionTileAsync(region, ct);
            writer.WriteTile((int)region.Location.Value.X, (int)region.Location.Value.Y, 1, id, image.Bitmap, ct);
        }
        foreach (var id in map.GetRegionUUIDs()) await Render(id, default);
        using (var zoom = new SuperTileGenerator(_config, map)) { zoom.PreloadTileTrees(map.GetRegionUUIDs(), true); zoom.GeneratePreloadedTree(); }
        var update = new MapUpdateCoordinator(_config, map, writer, Render);
        var files = Directory.GetFiles(_output.FullName, "*.png", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        await Execute(_core, "UPDATE regions SET locX=1004 WHERE uuid=@id", ("id", _localId.ToString()));
        await Execute(_local, "UPDATE terrain SET Heightfield=@bad WHERE RegionUUID=@id", ("id", _localId.ToString()), ("bad", new byte[] { 1, 2 }));
        await Assert.ThrowsAsync<InvalidDataException>(async () => await update.UpdateAsync(_localId, default));
        Assert.That(map.CanAuthorizeCleanup, Is.False);
        foreach (var file in files) Assert.That(File.ReadAllBytes(file.Key), Is.EqualTo(file.Value));
        await Execute(_local, "UPDATE terrain SET Heightfield=@bytes WHERE RegionUUID=@id", ("id", _localId.ToString()), ("bytes", terrain));
        await Execute(_core, "UPDATE regions SET locX=1006 WHERE uuid=@id", ("id", _localId.ToString()));
        string similar = Path.Combine(_output.FullName, "mapX1+999(999).png"); File.WriteAllText(similar, "not our literal pattern");
        string stale = Path.Combine(_output.FullName, "map.1+999(999).png"); File.WriteAllText(stale, "owned stale tile");
        string legacy = Path.Combine(_output.FullName, "raw", "2-999-999.tiff"); File.WriteAllText(legacy, "legacy cache");
        string foreign = Path.Combine(_output.FullName, "raw/png-v1/8/notes.png"); File.WriteAllText(foreign, "not a tile");
        await update.UpdateAsync(_localId, default);
        Assert.That(File.Exists(Path.Combine(_output.FullName, "map.1+1000(1000).png")), Is.False, "Retry cleans the original committed coordinate, not only the failed staged move.");
        Assert.That(File.Exists(Path.Combine(_output.FullName, "map.1+1006(1000).png")), Is.True);
        Assert.That(File.Exists(Path.Combine(_output.FullName, "map.1+1004(1000).png")), Is.False);
        Assert.That(File.ReadAllBytes(Path.Combine(_output.FullName, "map.1+1001(1000).png")), Is.EqualTo(files[Path.Combine(_output.FullName, "map.1+1001(1000).png")]));
        Assert.That(File.Exists(stale), Is.False); Assert.That(File.ReadAllText(similar), Is.EqualTo("not our literal pattern"));
        Assert.That(File.ReadAllText(legacy), Is.EqualTo("legacy cache")); Assert.That(File.ReadAllText(foreign), Is.EqualTo("not a tile"));
    }

    // ADR 0058: a failed 3D commit is a warning; the 2D update completes, and the next update publishes the 3D tiles.
    [Test]
    public async Task AFailed3DCommitDoesNotFailThe2DUpdateAndTheNextUpdateRetriesIt() {
        // The fixture's offline member has no terrain row; only the two rendered members take part.
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _offlineId.ToString()));
        byte[] terrain = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, terrain); await SeedTerrain(_remote, _remoteId, terrain);
        _config.MapTileInfo.PixelScale = 8;
        var map = new RDBMap(_config); var writer = new TileImageWriter(_config);
        await using var textures = new TextureCache(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
        using var generator = new TileGenerator(_config, textures);
        var tileset = new RegionTilesetOutput(_config.Folders.MapTilePath, _config.TileZooming.HighestZoomLevel, _config.MapTileInfo.PixelScale);
        async Task Render(Guid id, CancellationToken ct) {
            var region = map.GetRegionByUUID(id);
            int x = (int)region.Location.Value.X, y = (int)region.Location.Value.Y;
            using (var image = await generator.RenderRegionTileAsync(region, ct)) writer.WriteTile(x, y, 1, id, image.Bitmap, ct);
            await tileset.StageRegionAsync(x, y, id.ToString(), token => generator.RenderRegionDrapeAsync(region, token), ct);
        }
        foreach (var id in map.GetRegionUUIDs()) await Render(id, default);
        using (var zoom = new SuperTileGenerator(_config, map)) { zoom.PreloadTileTrees(map.GetRegionUUIDs(), true); zoom.GeneratePreloadedTree(); }
        int cleaned = 0;
        var update = new MapUpdateCoordinator(_config, map, writer, Render, cleanupProcessed: _ => cleaned++, tileset: tileset);
        string index = Path.Combine(_config.Folders.MapTilePath, "3d", "tileset.json");

        tileset.BeforeIndexReplaced = _ => throw new IOException("index write failed");
        await update.UpdateAsync(_localId, default);
        Assert.That(cleaned, Is.EqualTo(1), "the 2D update ran to its end past the failed 3D commit");
        Assert.That(File.Exists(index), Is.False, "a failed commit never replaces the index");

        tileset.BeforeIndexReplaced = null;
        await update.UpdateAsync(_localId, default);
        Assert.That(cleaned, Is.EqualTo(2));
        var local = map.GetRegionByUUID(_localId).Location.Value;
        Assert.That(tileset.Current.ContainsKey(new Anaximander.Tiles3D.NodeKey(1, (int)local.X, (int)local.Y)), Is.True);
        Assert.That(File.Exists(index), Is.True);
        Assert.That(tileset.Current.Values.All(e => File.Exists(Path.Combine(_config.Folders.MapTilePath, "3d", e.Name))), Is.True);
    }
}
