using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Database {
	public partial class DatabaseTests {
		// Run the real executable in a different working directory with synthetic DBs.
		// Set ANAX_PROCESS_APP_DLL to a fresh publish to check that artifact instead.
		[Test]
		public async Task ExecutableRunsBatchAndServerWithDisposableConfiguration() {
			await Execute(_core, "DELETE FROM estate_map WHERE RegionID<>@id", ("id", _localId.ToString()));
			await SeedTerrain(_local, _localId, File.ReadAllBytes(UnitTests.Rendering.Fixtures.Input("terrain.f64le")));
			string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
			string app = Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL") ??
				Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Anaximander", configuration, "Anaximander.dll"));
			Assert.That(File.Exists(app), Is.True, "Build the application or select ANAX_PROCESS_APP_DLL.");
			string maps = Path.Combine(_output.FullName, "maps");
			string ini = Path.Combine(_output.FullName, "smoke.ini");
			string log = Path.Combine(_output.FullName, "console.config");
			File.WriteAllText(log, """
				<log4net><appender name="Console" type="log4net.Appender.ConsoleAppender">
				<layout type="log4net.Layout.PatternLayout"><conversionPattern value="%message%newline" /></layout>
				</appender><root><level value="INFO" /><appender-ref ref="Console" /></root></log4net>
				""");
			string Config(bool server) => $$"""
				[Startup]
				ServerMode={{server}}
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
				[Server]
				Domain=maps.example.invalid
				ListenAddress=127.0.0.1
				Port=0
				UseSSL=false
				AdvertisedBaseUri="https://maps.example.invalid/cartographer/"
				APIKeys=fixture-process-key
				""";
			File.WriteAllText(ini, Config(false));
			await using (var batch = new ChildApplication(app, ini, log, _output.FullName)) {
				Assert.That(await batch.Exit(), Is.Zero, batch.Output);
			}
			string tile = Path.Combine(maps, "map-1-1000-1000-objects.png");
			using (var image = SKBitmap.Decode(tile)) {
				Assert.That(image, Is.Not.Null); Assert.That(image.Width, Is.EqualTo(8));
			}
			Assert.That(File.Exists(Path.Combine(maps, "ocean.png")), Is.True);
			// ADR 0058: the 3D tileset is on by default, and every file its index names is on disk.
			var before3d = TilesetUris(maps);
			Assert.That(before3d, Has.Some.Match(@"^1-1000-1000-[0-9a-f]{16}\.glb$"));

			File.WriteAllText(ini, Config(true));
			await using var host = new ChildApplication(app, ini, log, _output.FullName);
			var uri = await host.Listening();
			Assert.That(Directory.GetFiles(Path.Combine(maps, "raw"), "*.png", SearchOption.AllDirectories), Is.Not.Empty);
			using var client = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15) };
			Assert.That(await client.GetStringAsync("test"), Is.EqualTo("OK"));
			using (var rules = JsonDocument.Parse(await client.GetStringAsync("maprules"))) {
				Assert.That(rules.RootElement.GetProperty("info").GetProperty("pushNotifyUri").GetString(),
					Is.EqualTo("https://maps.example.invalid/cartographer/"));
			}
			byte[] previous = File.ReadAllBytes(tile);
			using (var denied = await client.PostAsync("updateregion/" + _localId, Body()))
				Assert.That(denied.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
			client.DefaultRequestHeaders.Add("Authorization", "fixture-process-key");
			await Execute(_local, "UPDATE regionsettings SET water_height=1000 WHERE regionUUID=@id", ("id", _localId.ToString()));
			using (var updated = await client.PostAsync("updateregion/" + _localId, Body()))
				Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), host.Output);
			Assert.That(File.ReadAllBytes(tile), Is.Not.EqualTo(previous), "204 follows a real terrain DB read and tile replacement.");
			var after3d = TilesetUris(maps);
			Assert.That(after3d.Single(u => u.StartsWith("1-1000-1000-")), Is.Not.EqualTo(before3d.Single(u => u.StartsWith("1-1000-1000-"))),
				"the region's 3D tile follows the water update under a new content name");
			Assert.That(File.Exists(Path.Combine(maps, "3d", before3d.Single(u => u.StartsWith("1-1000-1000-")))), Is.True,
				"the superseded tile stays for Tiles3D.RetainHours, for viewers still holding the previous index");
			await using (var competitor = new ChildApplication(app, ini, log, _output.FullName))
				Assert.That(await competitor.Exit(), Is.EqualTo(2), competitor.Output);

			// Send SIGTERM only to the child we own. Main must drain and release the lease.
			await host.Signal("-TERM");
			Assert.That(await host.Exit(), Is.EqualTo(130), host.Output);
			await using (var restarted = new ChildApplication(app, ini, log, _output.FullName)) {
				var restartedUri = await restarted.Listening();
                // Cancellation must interrupt an actual DB read, not merely an idle host.
                await using var blocker = new MySqlConnector.MySqlConnection(_local);
                await blocker.OpenAsync();
                await using (var command = new MySqlConnector.MySqlCommand("LOCK TABLES terrain WRITE", blocker)) await command.ExecuteNonQueryAsync();
                using var pendingClient = new HttpClient { BaseAddress = restartedUri };
                pendingClient.DefaultRequestHeaders.Add("Authorization", "fixture-process-key");
                var pending = pendingClient.PostAsync("updateregion/" + _localId, Body());
                await Task.Delay(200);
                Assert.That(pending.IsCompleted, Is.False, "Notification is blocked reading the locked terrain table.");
                var stopping = Stopwatch.StartNew();
                await restarted.Signal("-INT");
                Assert.That(await restarted.Exit(), Is.EqualTo(130), restarted.Output);
                Assert.That(stopping.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
                try { using var response = await pending; } catch (HttpRequestException) { }
                Assert.That(restarted.Output, Does.Not.Contain("fixture-process-key").And.Not.Contain("anax-fixture-only"));
			}
			Assert.That(File.Exists(Path.Combine(maps, ".anaximander.server.lock")), Is.True);
			TestContext.Out.WriteLine("Process smoke passed: " + app);
		}


		// The content URIs of the 3D tileset index (ADR 0058, 0060), each checked to exist next to it.
		private static string[] TilesetUris(string maps) {
			string folder = Path.Combine(maps, "3d");
			using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "tileset.json")));
			var uris = new System.Collections.Generic.List<string>();
			void Visit(JsonElement tile) {
				if (tile.TryGetProperty("content", out var content)) uris.Add(content.GetProperty("uri").GetString());
				// ADR 0060: a node with structures lists terrain and structure contents.
				if (tile.TryGetProperty("contents", out var contents)) foreach (var item in contents.EnumerateArray()) uris.Add(item.GetProperty("uri").GetString());
				if (tile.TryGetProperty("children", out var children)) foreach (var child in children.EnumerateArray()) Visit(child);
			}
			Visit(document.RootElement.GetProperty("root"));
			foreach (string uri in uris) Assert.That(File.Exists(Path.Combine(folder, uri)), Is.True, uri);
			return uris.ToArray();
		}
		private static StringContent Body() => new("{\"changes\":[\"TerrainElevation\"]}", Encoding.UTF8, "application/json");

		private sealed class ChildApplication : IAsyncDisposable {
			// .NET runtime only; application/source/legacy bin cannot be resolved from this filesystem.
			private const string RuntimeImage = "mcr.microsoft.com/dotnet/aspnet@sha256:4b8a4aa9ede33b3a99dfe48c6155ccdad29fe3e840adc15b8b8ad7866a5d7153";
			private readonly string _containerName;
			private readonly Process _process;
			private readonly ConcurrentQueue<string> _lines = new();
			private readonly Task _stdout, _stderr;
			private readonly TaskCompletionSource<Uri> _listening = new(TaskCreationOptions.RunContinuationsAsynchronously);
			public string Output => string.Join(Environment.NewLine, _lines);

			public ChildApplication(string app, string ini, string log, string workingDirectory, bool isolated = false) {
				string executable = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
				if (isolated) {
					Assert.That(Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL"), Is.Not.Null.And.Not.Empty,
						"Run mise run test:integration to select a fresh publish.");
					executable = "docker";
					_containerName = "anax-process-" + Guid.NewGuid().ToString("N");
				}
				var start = new ProcessStartInfo(executable) {
					WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
				};
				if (isolated) {
					string user = Environment.GetEnvironmentVariable("ANAX_TEST_CONTAINER_USER");
					Assert.That(user, Is.Not.Null.And.Not.Empty, "Use mise run test:integration to supply the output owner UID/GID.");
					foreach (string argument in new[] { "run", "--rm", "--name", _containerName, "--network", "host", "--read-only", "--tmpfs", "/tmp", "--env", "HOME=/tmp",
						"--user", user, "--entrypoint", "dotnet",
						"--mount", "type=bind,src=" + workingDirectory + ",dst=" + workingDirectory, "--workdir", workingDirectory,
						Environment.GetEnvironmentVariable("ANAX_PROCESS_CONTAINER_IMAGE") ?? RuntimeImage }) start.ArgumentList.Add(argument);
					if (Environment.GetEnvironmentVariable("ANAX_PROCESS_CONTAINER_IMAGE") == null) {
                        // Insert the bind before the image argument.
                        int index = start.ArgumentList.Count - 1;
                        start.ArgumentList.Insert(index, "--mount");
                        start.ArgumentList.Insert(index + 1, "type=bind,src=" + Path.GetDirectoryName(app) + ",dst=/app,readonly");
                    }
                    app = "/app/Anaximander.dll";
				}
				foreach (string name in start.Environment.Keys.Where(k => k.StartsWith("ANAX__", StringComparison.OrdinalIgnoreCase)).ToArray()) start.Environment.Remove(name);
				foreach (string argument in new[] { app, "--config=" + ini }) start.ArgumentList.Add(argument);
				if (log != null) start.ArgumentList.Add("--logconfig=" + log);
                if (isolated && Environment.GetEnvironmentVariable("ANAX_PROCESS_CONTAINER_IMAGE") != null) {
                    var config = Anaximander.Configuration.ConfigurationLoader.ReadFile(ini);
                    foreach (string argument in new[] { "--Startup.ServerMode=" + config.Startup.ServerMode,
                        "--Server.ListenAddress=127.0.0.1", "--Server.Port=" + config.Server.Port, "--Folders.MapTilePath=" + config.Folders.MapTilePath }) start.ArgumentList.Add(argument);
                }
				_process = Process.Start(start);
				_stdout = Read(_process.StandardOutput); _stderr = Read(_process.StandardError);
			}
			private async Task Read(StreamReader reader) {
				while (await reader.ReadLineAsync() is { } line) {
					_lines.Enqueue(line);
					var match = Regex.Match(line, @"Notification API listening on (http://[^;]+);");
					if (match.Success) _listening.TrySetResult(new Uri(match.Groups[1].Value));
				}
			}
			/// <summary>How long a test waits for the application to draw what it was asked to.</summary>
			internal static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);
			public async Task<Uri> Listening() {
				var exit = _process.WaitForExitAsync();
				// It listens once every region is drawn, and compressing the 3D tiles' pictures (ADR 0096) takes most of that: a busy or small machine needs more than half a minute.
				var completed = await Task.WhenAny(_listening.Task, exit).WaitAsync(Patience);
				if (completed == exit) {
					await Task.WhenAll(_stdout, _stderr);
					Assert.Fail("Application exited before listening: " + Output);
				}
				return await _listening.Task;
			}
			public async Task<int> Exit() {
				await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
				await Task.WhenAll(_stdout, _stderr);
				return _process.ExitCode;
			}
			public async Task Signal(string signal) {
				if (_containerName != null) {
					await WhipService.Docker(TimeSpan.FromSeconds(15), "kill", "--signal", signal.TrimStart('-'), _containerName); return;
				}
				using var sender = Process.Start(new ProcessStartInfo("kill") {
					ArgumentList = { signal, _process.Id.ToString() }, UseShellExecute = false
				});
				await sender.WaitForExitAsync(); Assert.That(sender.ExitCode, Is.Zero);
			}
			public async ValueTask DisposeAsync() {
				if (_containerName != null && !_process.HasExited)
					await WhipService.Docker(TimeSpan.FromSeconds(15), "rm", "--force", _containerName);
				if (!_process.HasExited) _process.Kill(entireProcessTree: true);
				await _process.WaitForExitAsync();
				await Task.WhenAll(_stdout, _stderr);
				if (TestContext.CurrentContext.Result.Outcome.Status == NUnit.Framework.Interfaces.TestStatus.Failed)
					TestContext.Error.WriteLine("Child application output:\n" + Output);
				_process.Dispose();
			}
		}
	}
}
