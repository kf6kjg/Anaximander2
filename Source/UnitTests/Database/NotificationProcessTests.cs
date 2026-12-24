using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Anaximander.Configuration;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using Tomlyn;

namespace UnitTests.Database;

public partial class DatabaseTests {
    [Test]
    public async Task NotificationsRefreshEveryCategoryMovesOfflineMembershipAndSafeCleanup() {
        await using var whip = await WhipService.Start();
        ConfigureWhip(whip);
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _offlineId.ToString()));
        byte[] heights = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, heights); await SeedTerrain(_remote, _remoteId, heights);
        Guid far = Guid.Parse("44444444-4444-4444-4444-444444444444"); await AddMembership(far, 1024, 1000); await SeedTerrain(_local, far, heights);
        _config.MapTileInfo.PixelScale = 32; _config.TileZooming.HighestZoomLevel = 3;
        _config.DefaultTiles.OfflineRegion = "color";
        _config.Server.ListenAddress = "127.0.0.1"; _config.Server.Port = 0; _config.Server.APIKeys = "never-print-fixture-key";
        var asset = WhipAsset(Guid.Parse("88888888-8888-8888-8888-888888888888"));
        await whip.Put(asset);
        string toml = Path.Combine(_output.FullName, "server.toml");
        File.WriteAllText(toml, TomlSerializer.Serialize(_config));
        string log = Path.Combine(_output.FullName, "console.xml");
        File.WriteAllText(log, "<log4net><appender name='Console' type='log4net.Appender.ConsoleAppender'><layout type='log4net.Layout.PatternLayout'><conversionPattern value='%message%newline'/></layout></appender><root><level value='INFO'/><appender-ref ref='Console'/></root></log4net>");
        string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
        string app = Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL") ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Anaximander", configuration, "Anaximander.dll"));
        await using var host = new ChildApplication(app, toml, log, _output.FullName, isolated: true);
        using var client = new HttpClient { BaseAddress = await host.Listening(), Timeout = ChildApplication.Patience };
        client.DefaultRequestHeaders.Add("Authorization", _config.Server.APIKeys);
        string Tile(int x, int y, int z = 1) => Path.Combine(_output.FullName, $"map-{z}-{x}-{y}-objects.png");
        byte[] Read(int x, int y, int z = 1) => File.ReadAllBytes(Tile(x, y, z));
        byte[] farTile = Read(1024, 1000), farParent = Read(1024, 1000, 3), neighbor = Read(1001, 1000);
        async Task Notify(Guid id, string category, HttpStatusCode expected = HttpStatusCode.NoContent) {
            using var response = await client.PostAsync("updateregion/" + id, new StringContent("{\"changes\":[\"" + category + "\"]}", Encoding.UTF8, "application/json"));
            Assert.That(response.StatusCode, Is.EqualTo(expected), host.Output);
            Assert.That(Read(1024, 1000), Is.EqualTo(farTile));
            Assert.That(Read(1024, 1000, 3), Is.EqualTo(farParent));
        }
        byte[] before = Read(1000, 1000), parent = Read(1000, 1000, 3);
        await Execute(_local, "UPDATE regionsettings SET water_height=1000 WHERE regionUUID=@id", ("id", _localId.ToString()));
        await Notify(_localId, "TerrainElevation");
        Assert.That(Read(1000, 1000), Is.Not.EqualTo(before)); Assert.That(Read(1000, 1000, 3), Is.Not.EqualTo(parent));
        before = Read(1000, 1000); parent = Read(1000, 1000, 3);
        await Execute(_local, "UPDATE regionsettings SET water_height=5, terrain_texture_1=@texture,terrain_texture_2=@texture,terrain_texture_3=@texture,terrain_texture_4=@texture WHERE regionUUID=@id", ("id", _localId.ToString()), ("texture", asset.Id.ToString()));
        await Notify(_localId, "TerrainTexture");
        Assert.That(Read(1000, 1000), Is.Not.EqualTo(before)); Assert.That(Read(1000, 1000, 3), Is.Not.EqualTo(parent));
        before = Read(1000, 1000); parent = Read(1000, 1000, 3);
        var visiblePrimTexture = new Primitive.TextureEntry(new UUID(asset.Id));
        visiblePrimTexture.DefaultTexture.RGBA = new Color4(1f, 0f, 0f, 1f);
        Guid prim = Guid.Parse("55555555-5555-5555-5555-555555555555");
        await AddPrim(prim, prim, 1, 96, altitude: 200, texture: visiblePrimTexture.GetBytes());
        await Notify(_localId, "Prim");
        Assert.That(Read(1000, 1000), Is.Not.EqualTo(before)); Assert.That(Read(1000, 1000, 3), Is.Not.EqualTo(parent));
        Assert.That(Read(1001, 1000), Is.EqualTo(neighbor));

        before = Read(1000, 1000); parent = Read(1000, 1000, 3);
        await Execute(_core, "DELETE FROM regions WHERE uuid=@id", ("id", _localId.ToString()));
        await Notify(_localId, "RegionStop");
        using (var offline = SKBitmap.Decode(Tile(1000, 1000))) Assert.That(offline.GetPixel(10, 10), Is.EqualTo(SKColors.Black));
        Assert.That(Read(1000, 1000, 3), Is.Not.EqualTo(parent));
        Assert.That(File.Exists(Path.Combine(_output.FullName, "by_uuid", _localId.ToString())), Is.True);

        // Restart at a new coordinate, updating both old and new ancestor chains.
        await Execute(_core, "INSERT INTO regions(uuid,regionHandle,regionName,locX,locY,serverIP,serverPort) VALUES(@id,0,'Moved',1004,1000,'127.0.0.1',9000)", ("id", _localId.ToString()));
        await Notify(_localId, "RegionStart");
        Assert.That(File.Exists(Tile(1000, 1000)), Is.False); Assert.That(File.Exists(Tile(1004, 1000)), Is.True);
        Assert.That(Read(1001, 1000), Is.EqualTo(neighbor));
        using (var raw = SKBitmap.Decode(Path.Combine(_output.FullName, "raw/png-v1/32/2-1000-1000.png"))) {
            Assert.That(raw.GetPixel(8, 40), Is.EqualTo(SKColors.Blue), "Vacated old quadrant is ocean.");
            using var sibling = SKBitmap.Decode(Tile(1001, 1000));
            Assert.That(raw.GetPixel(40, 40), Is.EqualTo(sibling.GetPixel(8, 8)), "Unchanged sibling survives.");
        }
        Guid added = Guid.Parse("66666666-6666-6666-6666-666666666666"); await AddMembership(added, 1006, 1000); await SeedTerrain(_local, added, heights);
        await Notify(added, "RegionStart"); Assert.That(File.Exists(Tile(1006, 1000)), Is.True);
        parent = Read(1004, 1000, 3);
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _localId.ToString()));
        await Notify(_localId, "RegionStop");
        Assert.That(File.Exists(Tile(1004, 1000)), Is.False); Assert.That(File.Exists(Tile(1004, 1000, 2)), Is.False);
        Assert.That(Read(1004, 1000, 3), Is.Not.EqualTo(parent));

        // A failed authoritative read cannot turn a pending removal into cleanup.
        string unrelated = Path.Combine(_output.FullName, "map-1-999-999-objects.jpg"); File.WriteAllText(unrelated, "other format");
        string notes = Path.Combine(_output.FullName, "operator-notes.txt"); File.WriteAllText(notes, "keep me");
        var files = Directory.GetFiles(_output.FullName, "*.png", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id; RENAME TABLE estate_map TO unavailable_estates", ("id", added.ToString()));
        try { await Notify(added, "RegionStop", HttpStatusCode.InternalServerError); }
        finally { await Execute(_core, "RENAME TABLE unavailable_estates TO estate_map"); }
        foreach (var file in files) Assert.That(File.ReadAllBytes(file.Key), Is.EqualTo(file.Value));
        await Notify(added, "RegionStop"); Assert.That(File.Exists(Tile(1006, 1000)), Is.False);
        await Notify(Guid.NewGuid(), "Prim", HttpStatusCode.InternalServerError);
        Assert.That(File.ReadAllText(unrelated), Is.EqualTo("other format")); Assert.That(File.ReadAllText(notes), Is.EqualTo("keep me"));
        Assert.That(host.Output, Does.Not.Contain(_config.Server.APIKeys).And.Not.Contain("anax-fixture-only"));
        await host.Signal("-TERM"); Assert.That(await host.Exit(), Is.EqualTo(130));

        // Authoritative empty startup is a successful batch, not divide-by-zero or failure.
        await Execute(_core, "DELETE FROM estate_map");
        _config.Startup.ServerMode = false; File.WriteAllText(toml, TomlSerializer.Serialize(_config));
        await using var empty = new ChildApplication(app, toml, null, _output.FullName, isolated: true);
        Assert.That(await empty.Exit(), Is.Zero, empty.Output);
        Assert.That(Directory.GetFiles(_output.FullName, "map-*.png"), Is.Empty);
        Assert.That(File.ReadAllText(notes), Is.EqualTo("keep me")); Assert.That(File.ReadAllText(unrelated), Is.EqualTo("other format"));
        Assert.That(empty.Output, Does.Not.Contain("NaN").And.Not.Contain("Infinity"));
        Assert.That(File.Exists(Path.Combine(_output.FullName, "Anaximander.log")), Is.True, "Default logging uses the published explicit log4net.config and writes relative to CWD.");
    }
}
