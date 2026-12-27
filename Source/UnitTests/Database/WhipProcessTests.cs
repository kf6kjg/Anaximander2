using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Configuration;
using LibreMetaverse;
using MySqlConnector;
using NUnit.Framework;
using SkiaSharp;
using Tomlyn;

namespace UnitTests.Database;

public partial class DatabaseTests {
    private static readonly Guid TextureId = Guid.Parse("88888888-8888-8888-8888-888888888888");
    private static Chattel.Stratus.StratusAsset WhipAsset(Guid id) {
        var asset = Rendering.Fixtures.Asset(id);
        asset.Data = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "geometry-fixtures", "textures", "solid-gray84.jp2"));
        return asset;
    }
    private string PublishedApp => Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL")
        ?? throw new InvalidOperationException("Run mise run test:integration; these tests require a fresh published application.");
    private string Tile(int x = 1000, int y = 1000, int zoom = 1) => Path.Combine(_output.FullName, $"map-{zoom}-{x}-{y}-objects.png");

    private void ConfigureWhip(WhipService whip) {
        _config.AssetsRead.DatabaseFolderPath = ""; // No local asset cache can satisfy the read.
        _config.AssetsRead.Servers = "fixture";
        _config.AssetsRead.ReadTimeoutSeconds = 5;
        _config.AssetsRead.ReadGroupTimeoutSeconds = 3;
        _config.Upstreams["fixture"] = new UpstreamOptions { Host = whip.Host, Port = whip.Port, Password = WhipService.Password };
        _config.Server.ListenAddress = "127.0.0.1"; _config.Server.Port = 0;
        _config.Server.APIKeys = "never-print-fixture-key";
        _config.DefaultTiles.OfflineRegion = "color";
        // Use one known water color so quadrant assertions are independent of beach-depth shading.
        _config.MapTileInfo.BeachColorGreen = 0; _config.MapTileInfo.BeachColorBlue = 255;
    }

    private (string Config, string Log) ProcessConfig(bool server) {
        _config.Startup.ServerMode = server;
        string toml = Path.Combine(_output.FullName, "process.toml"), log = Path.Combine(_output.FullName, "console.xml");
        File.WriteAllText(toml, TomlSerializer.Serialize(_config));
        File.WriteAllText(log, "<log4net><appender name='Console' type='log4net.Appender.ConsoleAppender'><layout type='log4net.Layout.PatternLayout'><conversionPattern value='%message%newline'/></layout></appender><root><level value='INFO'/><appender-ref ref='Console'/></root></log4net>");
        return (toml, log);
    }

    private async Task TerrainTexture(Guid texture) => await Execute(_local,
        "UPDATE regionsettings SET terrain_texture_1=@t,terrain_texture_2=@t,terrain_texture_3=@t,terrain_texture_4=@t WHERE regionUUID=@id",
        ("t", texture.ToString()), ("id", _localId.ToString()));

    private async Task SeedProcessTerrain() {
        byte[] heights = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, heights); await SeedTerrain(_remote, _remoteId, heights);
    }

    private static async Task Notify(HttpClient client, Guid id, string category, HttpStatusCode expected = HttpStatusCode.NoContent) {
        using var body = new StringContent("{\"changes\":[\"" + category + "\"]}", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("updateregion/" + id, body);
        Assert.That(response.StatusCode, Is.EqualTo(expected), await response.Content.ReadAsStringAsync());
    }

    private Dictionary<string, byte[]> Images() => Directory.GetFiles(_output.FullName, "*.png", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
    private static void Unchanged(Dictionary<string, byte[]> images) {
        foreach (var (path, bytes) in images) Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes), path);
    }

    [Test]
    public async Task IsolatedPublishedBatchUsesWhipPixelsLinkedGeometryAndNorthUpAncestors() {
        await using var whip = await WhipService.Start(); ConfigureWhip(whip);
        await SeedProcessTerrain(); await whip.Put(WhipAsset(TextureId));
        await TerrainTexture(TextureId);
        await Execute(_local, "UPDATE regionsettings SET water_height=40");
        await Execute(_remote, "UPDATE regionsettings SET water_height=1000");
        Guid root = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), child = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
        var entry = new Primitive.TextureEntry(new UUID(TextureId));
        entry.DefaultTexture.RGBA = new Color4(1f, 0f, 0f, 1f);
        await AddPrim(root, root, 1, .5, altitude: 100);
        await AddPrim(child, root, 2, 8, altitude: 100, child: true, texture: entry.GetBytes());
        await Execute(_local, "UPDATE primshapes SET ScaleX=32,ScaleY=8,ScaleZ=6 WHERE UUID=@id", ("id", child.ToString()));
        var config = ProcessConfig(false);
        await using (var batch = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true))
            Assert.That(await batch.Exit(), Is.Zero, batch.Output);
        Assert.That(File.ReadAllText(Path.Combine(_output.FullName, "by_uuid", _localId.ToString())), Is.EqualTo("1000,1000"));
        foreach (string path in Directory.GetFiles(_output.FullName, "*.png")) {
            Assert.That(File.ReadAllBytes(path).Take(8), Is.EqualTo(new byte[] { 137,80,78,71,13,10,26,10 }));
            using var image = SKBitmap.Decode(path);
            Assert.That(image, Is.Not.Null, path); Assert.That((image.Width, image.Height), Is.EqualTo((256,256)), path);
        }
        using var local = SKBitmap.Decode(Tile());
        Assert.That(local.GetPixel(10, 10), Is.EqualTo(new SKColor(84,84,84)), "WHIP JP2 average, above water in the north.");
        Assert.That(local.GetPixel(10, 240), Is.EqualTo(SKColors.Blue), "Asymmetric terrain is water in the southwest.");
        Assert.That(local.GetPixel(98, 128), Is.EqualTo(new SKColor(84,0,0)), "Rotated child center includes the rotated root offset and WHIP texture tint.");
        Assert.That(local.GetPixel(88, 118), Is.EqualTo(new SKColor(84,0,0)), "Long diagonal follows the combined 135 degree rotation, with image Y inverted.");
        Assert.That(local.GetPixel(108, 118), Is.EqualTo(new SKColor(84,84,84)), "Outside the narrow rotated bounds.");
        using var ocean = SKBitmap.Decode(Path.Combine(_output.FullName, "ocean.png"));
        Assert.That(ocean.GetPixel(0,0), Is.EqualTo(SKColors.Blue));
        using var parent = SKBitmap.Decode(Tile(1000,1000,2));
        Assert.That(parent.GetPixel(64,64), Is.EqualTo(SKColors.Black), "Northwest offline estate.");
        Assert.That(parent.GetPixel(192,64), Is.EqualTo(SKColors.Blue), "Northeast ocean.");
        Assert.That(parent.GetPixel(64,192), Is.EqualTo(new SKColor(84,84,84)), "Southwest online region.");
        Assert.That(parent.GetPixel(192,192), Is.EqualTo(SKColors.Blue), "Southeast remote-schema region.");
        using var ancestor = SKBitmap.Decode(Tile(1000,1000,3));
        Assert.That(ancestor.GetPixel(32,160), Is.EqualTo(SKColors.Black));
        Assert.That(ancestor.GetPixel(32,224), Is.EqualTo(new SKColor(84,84,84)));
        Rendering.Fixtures.Review("whip-batch-region.png", local);
        Rendering.Fixtures.Review("whip-batch-map.png", parent);

        // Identical source data, now with no upstream: what was drawn stays (ADR 0100), and drawn anew the gray/red pixels must change.
        _config.AssetsRead.Servers = ""; _config.Upstreams.Clear(); config = ProcessConfig(false);
        byte[] drawn = File.ReadAllBytes(Tile());
        await using (var partial = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true))
            Assert.That(await partial.Exit(), Is.Zero, partial.Output);
        Assert.That(File.ReadAllBytes(Tile()), Is.EqualTo(drawn));
        _config.Startup.Update = "full"; config = ProcessConfig(false);
        await using (var fallback = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true))
            Assert.That(await fallback.Exit(), Is.Zero, fallback.Output);
        using var withoutWhip = SKBitmap.Decode(Tile());
        Assert.That(withoutWhip.GetPixel(98,128), Is.Not.EqualTo(SKColors.Red), "An unknown prim texture is omitted rather than painted as opaque white.");
        Assert.That(withoutWhip.GetPixel(10,10), Is.Not.EqualTo(local.GetPixel(10,10)));
    }

    [Test]
    public async Task IsolatedWhipMissCorruptionOutagesAndDelayedReadRecoverWithoutDamagingGoodImages() {
        await using var whip = await WhipService.Start(); ConfigureWhip(whip);
        _config.MapTileInfo.PixelScale = 32;
        await SeedProcessTerrain();
        var config = ProcessConfig(true);
        await using var host = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true);
        using var client = new HttpClient { BaseAddress = await host.Listening(), Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("Authorization", _config.Server.APIKeys);
        byte[] neighbor = File.ReadAllBytes(Tile(1001,1000));

        // Miss is a successful fallback, and must be retried under the same ID once it exists.
        await TerrainTexture(TextureId); await Notify(client, _localId, "TerrainTexture");
        byte[] missing = File.ReadAllBytes(Tile());
        await whip.Put(WhipAsset(TextureId)); await Notify(client, _localId, "TerrainTexture");
        Assert.That(File.ReadAllBytes(Tile()), Is.Not.EqualTo(missing));
        using (var image = SKBitmap.Decode(Tile())) Assert.That(image.GetPixel(10,10), Is.EqualTo(new SKColor(84,84,84)));

        Guid corruptId = Guid.Parse("99999999-0000-0000-0000-000000000001");
        var corrupt = WhipAsset(corruptId); corrupt.Data = new byte[] { 1,2,3 };
        await whip.Put(corrupt); await TerrainTexture(corruptId); await Notify(client, _localId, "TerrainTexture");
        Assert.That(File.ReadAllBytes(Tile()), Is.EqualTo(missing), "Corrupt asset uses the documented noncached fallback.");
        await TerrainTexture(TextureId); await Notify(client, _localId, "TerrainTexture");

        // A stopped real server must fail the update, retain every good image, then reconnect.
        Guid lateId = Guid.Parse("99999999-0000-0000-0000-000000000002");
        await TerrainTexture(lateId); var good = Images();
        await whip.Stop();
        try { await Notify(client, _localId, "TerrainTexture", HttpStatusCode.InternalServerError); Unchanged(good); }
        finally { await whip.Restart(); }
        await whip.Put(WhipAsset(lateId));
        await EventuallyNotify(client, _localId);
        Unchanged(good); // Same decoded color through a reconnected transport.

        // Pausing the real process preserves the TCP connection and delays an actual WHIP reply.
        Guid delayedId = Guid.Parse("99999999-0000-0000-0000-000000000003");
        await whip.Put(WhipAsset(delayedId)); await TerrainTexture(delayedId);
        await whip.Pause();
        try {
            var watch = Stopwatch.StartNew();
            await Notify(client, _localId, "TerrainTexture", HttpStatusCode.InternalServerError);
            Assert.That(watch.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2)).And.LessThan(TimeSpan.FromSeconds(15)));
            Unchanged(good);
        } finally { await whip.Unpause(); }
        await EventuallyNotify(client, _localId); Unchanged(good);

        // Actual main and RDB service outages, observed by the published process.
        await _coreContainer.StopAsync();
        try { await Notify(client, _localId, "TerrainElevation", HttpStatusCode.InternalServerError); Unchanged(good); }
        finally { await _coreContainer.StartAsync(); await WaitForDatabase(_core); }
        await _remoteContainer.StopAsync();
        try { await Notify(client, _remoteId, "Prim", HttpStatusCode.InternalServerError); Unchanged(good); }
        finally {
            await _remoteContainer.StartAsync(); await WaitForDatabase(_remote);
            await Execute(_core, "UPDATE RdbHosts SET host_name=@host WHERE id=1", ("host", $"{_remoteContainer.Hostname}:{_remoteContainer.GetMappedPublicPort(3306)}"));
        }
        await Notify(client, _localId, "TerrainElevation"); Unchanged(good);
        Assert.That(File.ReadAllBytes(Tile(1001,1000)), Is.EqualTo(neighbor));
        await host.Signal("-TERM"); Assert.That(await host.Exit(), Is.EqualTo(130), host.Output);
        Assert.That(host.Output, Does.Not.Contain(_config.Server.APIKeys).And.Not.Contain("anax-fixture-only"));
    }

    private static async Task WaitForDatabase(string route) {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true) {
            deadline.Token.ThrowIfCancellationRequested();
            try { await Execute(route, "SELECT 1"); return; }
            catch (MySqlException) { await Task.Delay(100, deadline.Token); }
        }
    }

    private static async Task EventuallyNotify(HttpClient client, Guid id) {
        var deadline = Stopwatch.StartNew();
        while (true) {
            using var response = await client.PostAsync("updateregion/" + id, new StringContent("{\"changes\":[\"TerrainTexture\"]}", Encoding.UTF8,"application/json"));
            if (response.StatusCode == HttpStatusCode.NoContent) return;
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(deadline.Elapsed, Is.LessThan(TimeSpan.FromSeconds(40)), "WHIP reconnect/retry deadline.");
            await Task.Delay(250);
        }
    }

    [Test]
    public async Task ConcurrentNotificationsPublishReadableImagesAndShutdownCancelsAnInFlightWhipRead() {
        await using var whip = await WhipService.Start(); ConfigureWhip(whip);
        _config.MapTileInfo.PixelScale = 64;
        // This case is about 2D concurrency and shutdown. The 3D drape is a constant 1024 px whatever PixelScale is (ADR 0067), so twelve serialized
        // updates of an all-water region would pass the 30 s client timeout; 3D publishing is covered by ProcessSmokeTests (batch and server process).
        _config.Tiles3D.Enabled = false;
        await SeedProcessTerrain(); await whip.Put(WhipAsset(TextureId)); await TerrainTexture(TextureId);
        var config = ProcessConfig(true);
        await using var host = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true);
        using var client = new HttpClient { BaseAddress = await host.Listening(), Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("Authorization", _config.Server.APIKeys);
        var good = Images();
        await Execute(_local, "UPDATE regionsettings SET water_height=1000 WHERE regionUUID=@id", ("id", _localId.ToString()));
        using (var badClient = new HttpClient { BaseAddress = client.BaseAddress }) {
            badClient.DefaultRequestHeaders.Add("Authorization", "bad-key");
            await Notify(badClient, _localId, "TerrainElevation", HttpStatusCode.Forbidden);
        }
        Unchanged(good);
        // Keep decoding public and raw images during actual overlapping HTTP submissions.
        using var stopReader = new CancellationTokenSource();
        int reads = 0;
        var reader = Task.Run(async () => {
            while (!stopReader.IsCancellationRequested) {
                foreach (string path in good.Keys) {
                    using var image = SKBitmap.Decode(File.ReadAllBytes(path));
                    Assert.That(image, Is.Not.Null, path); Assert.That(image.Width, Is.AnyOf(64,128)); reads++;
                }
                await Task.Delay(1);
            }
        });
        try { await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Notify(client, _localId, "TerrainElevation"))); }
        finally { stopReader.Cancel(); await reader; }
        Assert.That(reads, Is.GreaterThan(0));
        byte[] converged = File.ReadAllBytes(Tile());
        await Notify(client, _localId, "TerrainElevation"); Assert.That(File.ReadAllBytes(Tile()), Is.EqualTo(converged));
        using (var image = SKBitmap.Decode(Tile())) Assert.That(image.GetPixel(20,20), Is.EqualTo(SKColors.Blue));
        Assert.That(File.ReadAllBytes(Tile(1001,1000)), Is.EqualTo(good[Tile(1001,1000)]));

        Guid blockedId = Guid.Parse("99999999-0000-0000-0000-000000000004");
        await whip.Put(WhipAsset(blockedId)); await TerrainTexture(blockedId);
        var beforeStop = Images();
        await whip.Pause();
        try {
            var pending = Notify(client, _localId, "TerrainTexture", HttpStatusCode.ServiceUnavailable);
            await Task.Delay(300); Assert.That(pending.IsCompleted, Is.False, "Real WHIP reply is held by the paused owned server.");
            var stopping = Stopwatch.StartNew(); await host.Signal("-TERM");
            Assert.That(await host.Exit(), Is.EqualTo(130), host.Output);
            Assert.That(stopping.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
            try { await pending; } catch (HttpRequestException) { }
            Unchanged(beforeStop);
        } finally { await whip.Unpause(); }
        await Task.Delay(100); Unchanged(beforeStop);
        Assert.That(Directory.GetFiles(_output.FullName, "*.tmp", SearchOption.AllDirectories), Is.Empty);
    }
}
