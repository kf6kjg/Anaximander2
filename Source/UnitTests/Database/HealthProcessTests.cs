using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using MySqlConnector;
using NUnit.Framework;

namespace UnitTests.Database;

public partial class DatabaseTests {
    [Test]
    public async Task HealthIsObservableBeforeInitialDatabaseRenderCompletes() {
        await SeedProcessTerrain();
        _config.Server.ListenAddress = "127.0.0.1";
        _config.Server.Port = WhipService.AvailablePort();
        _config.Server.APIKeys = "health-process-fixture";
        _config.MapTileInfo.PixelScale = 16;
        _config.Database.CommandTimeoutSeconds = 30;
        var config = ProcessConfig(true);
        await using var blocker = new MySqlConnection(_local);
        await blocker.OpenAsync();
        await using (var command = new MySqlCommand("LOCK TABLES terrain WRITE", blocker)) await command.ExecuteNonQueryAsync();
        await using var host = new ChildApplication(PublishedApp, config.Config, config.Log, _output.FullName, isolated: true);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_config.Server.Port}/"), Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true) {
            try { using var live = await client.GetAsync("health/live"); Assert.That(live.StatusCode, Is.EqualTo(HttpStatusCode.OK)); break; }
            catch (HttpRequestException) when (DateTime.UtcNow < deadline) { await Task.Delay(50); }
        }
        foreach (string endpoint in new[] { "health/ready", "health/startup", "maprules" }) {
            using var response = await client.GetAsync(endpoint);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), endpoint);
        }
        Assert.That(File.Exists(Tile()), Is.False);
        await using (var command = new MySqlCommand("UNLOCK TABLES", blocker)) await command.ExecuteNonQueryAsync();
        await host.Listening();
        foreach (string endpoint in new[] { "health/live", "health/ready", "health/startup" }) {
            using var response = await client.GetAsync(endpoint);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), endpoint);
        }
        Assert.That(File.Exists(Tile()), Is.True);
        await host.Signal("-TERM");
        Assert.That(await host.Exit(), Is.EqualTo(130));
    }
}
