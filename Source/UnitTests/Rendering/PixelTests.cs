using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	[TestFixture, Category("Rendering")]
	public class PixelTests {
		[Test]
		public async Task RotatedLinkedPrimUsesBaselineVerticesAndRendersOverTerrain() {
			var directory = Directory.CreateTempSubdirectory("anax-scene-");
			try {
				var asset = Fixtures.Asset();
				await using var cache = new TextureCache((id, _) => Task.FromResult(id == asset.Id ? asset : null));
				var prim = Fixtures.LinkedPrim(asset.Id);
				var vertices = OBBRenderer.ComputeVertices(prim.ComputeWorldPosition().Value, prim.ComputeWorldRotation().Value, prim.Scale);
				using var baseline = JsonDocument.Parse(File.ReadAllBytes(Fixtures.Input("linked-prim.json")));
				var expected = baseline.RootElement.GetProperty("expected").GetProperty("topFaceXY");
				// Fixture lists --,-+,++,+-; the renderer retains its --,+-,++,-+ winding.
				int[] fixtureCorner = { 0, 3, 2, 1 };
				for (int i = 0; i < 4; ++i) {
					Assert.That(vertices[i].X, Is.EqualTo(expected[fixtureCorner[i]][0].GetDouble()).Within(0.00002));
					Assert.That(vertices[i].Y, Is.EqualTo(expected[fixtureCorner[i]][1].GetDouble()).Within(0.00002));
					Assert.That(vertices[i].Z, Is.EqualTo(37).Within(0.00002));
				}
				using var image = new DirectBitmap(512, 512);
				var renderer = new OBBRenderer(Fixtures.Config(directory.FullName, 512), cache);
				await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, image);
				Assert.That(image.Bitmap.GetPixel(196, 256), Is.EqualTo(new SKColor(76, 0, 0)));
				Assert.That(image.Bitmap.GetPixel(220, 256), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
				Assert.That(image.Bitmap.GetPixel(196, 200), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
				Fixtures.Review("terrain-linked-prim.png", image.Bitmap);
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public async Task TerrainAndOverlaysPreserveNorthUpAndPremultipliedSourceOver() {
			var directory = Directory.CreateTempSubdirectory("anax-overlay-");
			try {
				var config = Fixtures.Config(directory.FullName);
				using var overlay = new SKBitmap(new SKImageInfo(256, 256, SKColorType.Bgra8888, SKAlphaType.Premul));
				overlay.Erase(new SKColor(255, 0, 0, 128));
				string path = Path.Combine(directory.FullName, "overlay.png");
				using (var image = SKImage.FromBitmap(overlay))
				using (var encoded = image.Encode(SKEncodedImageFormat.Png, 100))
				using (var output = File.Create(path)) encoded.SaveTo(output);
				config.MapTileInfo.WaterOverlay = path;
				config.MapTileInfo.OceanOverlay = path;
				await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
				var renderer = new OBBRenderer(config, cache);
				using var terrain = new DirectBitmap(256, 256);
				await renderer.RenderAsync(Fixtures.Terrain((x, y) => y < 128 ? 0 : 1000, water: 20), Vector2.Zero,
					Array.Empty<Prim>(), terrain);
				Assert.That(terrain.Bitmap.GetPixel(30, 30), Is.EqualTo(Texture.TERRAIN_TEXTURE_4_COLOR.ToSkia()));
				Assert.That(terrain.Bitmap.GetPixel(30, 220), Is.EqualTo(new SKColor(128, 0, 127)));
				using var generator = new TileGenerator(config, cache);
				using var ocean = await generator.GenerateOceanTileAsync();
				Assert.That(ocean.Bitmap.GetPixel(30, 220), Is.EqualTo(new SKColor(128, 0, 127)));
				using var flat = generator.GenerateConstantColorTile(Color.FromArgb(11, 22, 33));
				Assert.That(flat.Bitmap.GetPixel(255, 255), Is.EqualTo(new SKColor(11, 22, 33)));
				Fixtures.Review("north-up-water-overlay.png", terrain.Bitmap);
				Fixtures.Review("ocean-overlay.png", ocean.Bitmap);
			}
			finally { directory.Delete(true); }
		}

		// ADR 0067: the classic drape is 1024 px whatever PixelScale is, so the water overlay is also kept at that size (256 here).
		[Test]
		public async Task TheClassicDrapeAt1024PixelsOverlaysTheWaterAtItsOwnSize() {
			var directory = Directory.CreateTempSubdirectory("anax-overlay-drape-");
			try {
				var config = Fixtures.Config(directory.FullName);
				using var overlay = new SKBitmap(new SKImageInfo(256, 256, SKColorType.Bgra8888, SKAlphaType.Premul));
				overlay.Erase(new SKColor(255, 0, 0, 128));
				string path = Path.Combine(directory.FullName, "overlay.png");
				using (var image = SKImage.FromBitmap(overlay))
				using (var encoded = image.Encode(SKEncodedImageFormat.Png, 100))
				using (var output = File.Create(path)) encoded.SaveTo(output);
				config.MapTileInfo.WaterOverlay = path;
				await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
				var renderer = new OBBRenderer(config, cache);
				var terrain = Fixtures.Terrain((x, y) => y < 128 ? 0 : 1000, water: 20);
				using var drape = new DirectBitmap(1024, 1024);
				await renderer.RenderDrapeAsync(terrain, Vector2.Zero, drape, CancellationToken.None);
				Assert.That(drape.Bitmap.GetPixel(120, 120), Is.EqualTo(Texture.TERRAIN_TEXTURE_4_COLOR.ToSkia()));
				Assert.That(drape.Bitmap.GetPixel(120, 880), Is.EqualTo(new SKColor(128, 0, 127)), "the overlay reaches the last drape row");
				Assert.That(drape.Bitmap.GetPixel(1023, 1023), Is.EqualTo(new SKColor(128, 0, 127)));
				using var tile = new DirectBitmap(256, 256);
				await renderer.RenderAsync(terrain, Vector2.Zero, Array.Empty<Prim>(), tile);
				Assert.That(tile.Bitmap.GetPixel(30, 220), Is.EqualTo(new SKColor(128, 0, 127)), "the 2D tile keeps its own PixelScale overlay");
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public async Task CorruptPrimTextureIsOmittedButReadFailureAndCancellationAbortRendering() {
			var directory = Directory.CreateTempSubdirectory("anax-failure-");
			try {
				var prim = Fixtures.LinkedPrim(Guid.NewGuid());
				await using var corrupt = new TextureCache((id, _) => Task.FromResult(new Chattel.Stratus.StratusAsset {
					Id = id,
					Type = 0,
					Data = new byte[] { 1, 2, 3 }
				}));
				using var bitmap = new DirectBitmap(512, 512);
				var renderer = new OBBRenderer(Fixtures.Config(directory.FullName, 512), corrupt);
				await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, bitmap);
				Assert.That(bitmap.Bitmap.GetPixel(196, 256), Is.EqualTo(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia()));
				Assert.That(corrupt.CachedCount, Is.Zero);
				await using var failing = new TextureCache((_, _) => Task.FromException<Chattel.Stratus.StratusAsset>(new IOException("upstream unavailable")));
				var failed = new OBBRenderer(Fixtures.Config(directory.FullName, 512), failing);
				await Assert.ThrowsAsync<IOException>(async () => await failed.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { prim }, bitmap));
				using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
				await Assert.CatchAsync<OperationCanceledException>(async () => await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero,
					new[] { prim }, bitmap, cancellation.Token));
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public async Task CancelledRenderCannotWritePixelsAfterLateAssetCompletion() {
			var directory = Directory.CreateTempSubdirectory("anax-render-cancel-");
			try {
				var asset = Fixtures.Asset();
				var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				var response = new TaskCompletionSource<Chattel.Stratus.StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
				await using var cache = new TextureCache((_, _) => { started.SetResult(); return response.Task; });
				var terrain = Fixtures.Terrain(); Fixtures.Set(terrain, "TerrainTexture1", asset.Id);
				using var bitmap = new DirectBitmap(256, 256); bitmap.Bitmap.Erase(SKColors.Green);
				using var cancellation = new CancellationTokenSource();
				var rendering = new OBBRenderer(Fixtures.Config(directory.FullName), cache)
					.RenderAsync(terrain, Vector2.Zero, Array.Empty<Prim>(), bitmap, cancellation.Token);
				await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
				cancellation.Cancel();
				await Assert.CatchAsync<OperationCanceledException>(async () => await rendering);
				response.SetResult(asset);
				Assert.That((await cache.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84));
				Assert.That(bitmap.Bitmap.GetPixel(128, 128), Is.EqualTo(SKColors.Green));
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public void RemovedCloudFilesConfigurationFailsBeforeConnectorCreation() {
            var config = new Anaximander.Configuration.AppConfiguration();
            config.Database.MasterDatabaseConnectionString = "Server=localhost;";
            config.AssetsRead.Servers = "old-cloud";
            config.Upstreams["old-cloud"] = new Anaximander.Configuration.UpstreamOptions { Type = "cf" };
            var error = Assert.Throws<NotSupportedException>(() => ConfigurationValidation.Validate(config));
            Assert.That(error.Message, Does.Contain("Type=whip"));
		}

		[Test]
		public void LinearResamplingMatchesIndependentBilinearWeights() {
			using var source = new SKBitmap(2, 2);
			source.SetPixel(0, 0, SKColors.Red); source.SetPixel(1, 0, SKColors.Lime);
			source.SetPixel(0, 1, SKColors.Blue); source.SetPixel(1, 1, SKColors.White);
			using var scaled = Imaging.Resize(source, 4, 4);
			// Target (1,1) samples source (.25,.25); weights 9/16,3/16,3/16,1/16.
			var pixel = scaled.GetPixel(1, 1);
			Assert.That(pixel.Red, Is.EqualTo(159).Within(1));
			Assert.That(pixel.Green, Is.EqualTo(64).Within(1));
			Assert.That(pixel.Blue, Is.EqualTo(64).Within(1));
			Assert.That(pixel.Alpha, Is.EqualTo(255));
		}

		[Test]
		public void HsvBlendingPreservesColorInterpolationAndEndpointClamping() {
			var red = new HSV(Color.Red); var green = new HSV(Color.Lime);
			Assert.That(red.InterpolateHSV(ref green, 0.5f).ToColor().ToArgb(), Is.EqualTo(Color.Yellow.ToArgb()));
			Assert.That(red.InterpolateHSV(ref green, -1f).ToColor().ToArgb(), Is.EqualTo(Color.Red.ToArgb()));
			Assert.That(red.InterpolateHSV(ref green, 2f).ToColor().ToArgb(), Is.EqualTo(Color.Lime.ToArgb()));
		}

		[Test]
		public async Task RepeatedRenderingReportsMemoryAfterWarmup() {
			var directory = Directory.CreateTempSubdirectory("anax-workload-");
			try {
				var config = Fixtures.Config(directory.FullName);
				var terrain = Fixtures.Terrain(); var asset = Fixtures.Asset();
				int reads = 0;
				await using var cache = new TextureCache((id, _) => {
					Interlocked.Increment(ref reads);
					return Task.FromResult(id == Guid.Empty ? null : new Chattel.Stratus.StratusAsset {
						Id = id,
						Type = asset.Type,
						Data = asset.Data
					});
				}, capacity: 16);
				var renderer = new OBBRenderer(config, cache);
				var prims = Enumerable.Range(0, 64).Select(_ => Fixtures.LinkedPrim(Guid.NewGuid())).ToArray();
				var writer = new TileImageWriter(config);
				var samples = new long[4];
				var elapsed = new long[4];
				var workload = Stopwatch.StartNew();
				long rawIoTicks = 0;
				for (int batch = 0; batch < 4; ++batch) {
					for (int i = 0; i < 100; ++i) {
						using var bitmap = new DirectBitmap(256, 256);
						await renderer.RenderAsync(terrain, Vector2.Zero, new[] { prims[i % prims.Length] }, bitmap);
						writer.WriteTile(0, 0, 1, Guid.Empty, bitmap.Bitmap);
						using var parent = new TileTreeNode(0, 0, 2);
						parent.CreateImage(512, 512, Color.Blue);
						Imaging.Composite(parent.Image, bitmap.Bitmap, new SKRect(0, 0, 256, 256));
						long rawStart = Stopwatch.GetTimestamp();
						writer.WriteRawTile(0, 0, 2, parent.Image);
						using var restored = writer.LoadRawTile(0, 0, 2);
						rawIoTicks += Stopwatch.GetTimestamp() - rawStart;
						parent.CreateImage(256, 256, restored);
					}
					GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
					using var process = Process.GetCurrentProcess(); process.Refresh();
					samples[batch] = process.PrivateMemorySize64;
					elapsed[batch] = workload.ElapsedMilliseconds;
					Assert.That(cache.CachedCount, Is.LessThanOrEqualTo(16));
					Assert.That(cache.PendingCount, Is.Zero);
				}
				string result = JsonSerializer.Serialize(new {
					warmupRenders = 100,
					measuredBatches = 3,
					rendersPerBatch = 100,
					pixels = 256,
					cacheEntries = cache.CachedCount,
					reads,
					privateBytesAfterEachBatch = samples,
					elapsedMsAfterEachBatch = elapsed,
					rawWriteReadAverageMs = rawIoTicks * 1000.0 / Stopwatch.Frequency / 400,
					rawBytes = new FileInfo(Path.Combine(directory.FullName, "raw", "png-v1", "256", "2-0-0.png")).Length
				});
				TestContext.Out.WriteLine(result);
				string review = Environment.GetEnvironmentVariable("ANAX_RENDER_REVIEW_DIR");
				if (!string.IsNullOrEmpty(review)) { Directory.CreateDirectory(review); File.WriteAllText(Path.Combine(review, "memory.json"), result); }
			}
			finally { directory.Delete(true); }
		}
	}
}
