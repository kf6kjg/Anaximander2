using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering {
	/// <summary>
	/// The void ocean (ADR 0049, 0050 amendment): with environments enabled the empty space of zoom ancestors and the ocean tile are the mean of the
	/// default water's wave field, a change of the resolved value redraws them (<see cref="VoidOceanFollower"/>), and that mean is what bottomless
	/// default water inside a region averages to.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class VoidOceanZoomTests {
		private static readonly SKColor Classic = new(0, 0, 255);
		// A colour no fill produces, for the region tiles: the test asks what fills empty space, not what a region looks like.
		private static readonly SKColor Land = new(200, 120, 40);
		// The fill passed in, as production passes the wave field's mean.
		private static readonly SKColor Fill = new(31, 45, 62);

		private DirectoryInfo _folder;
		[SetUp] public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("anax-void-ocean-");
		[TearDown] public void DeleteFolder() => _folder?.Delete(true);

		// A region next to empty grid space, and a second region far enough away to need its own ancestors.
		private (Anaximander.Configuration.AppConfiguration Config, RDBMap Map, TileImageWriter Writer, Vector2[] Locations) Grid(string folder) {
			var config = Fixtures.Config(folder, 8, maxZoom: 3);
			var writer = new TileImageWriter(config);
			var points = new[] { (0, 0, Guid.NewGuid()), (2, 2, Guid.NewGuid()) };
			using var tile = new SKBitmap(8, 8);
			tile.Erase(Land);
			foreach (var (x, y, id) in points) writer.WriteTile(x, y, 1, id, tile);
			return (config, Fixtures.Map(points), writer, points.Select(p => new Vector2(p.Item1, p.Item2)).ToArray());
		}

		private static string[] ZoomFiles(string folder) =>
			Directory.GetFiles(folder, "map-*-*.png").Where(f => !Path.GetFileName(f).StartsWith("map-1-")).Order().ToArray();

		private static int Count(SKBitmap image, SKColor color) {
			int n = 0;
			for (int y = 0; y < image.Height; ++y) for (int x = 0; x < image.Width; ++x) if (image.GetPixel(x, y) == color) ++n;
			return n;
		}

		[Test]
		public void ZoomAncestorsFillEmptySpaceWithTheVoidOceanWhenEnabledAndTheClassicColourWhenDisabled() {
			string classic = Path.Combine(_folder.FullName, "classic"), configured = Path.Combine(_folder.FullName, "configured"),
				eep = Path.Combine(_folder.FullName, "eep");
			foreach (var (folder, enabled) in new[] { (classic, (bool?)false), (configured, null), (eep, true) }) {
				var grid = Grid(folder);
				using var zoom = new SuperTileGenerator(grid.Config, grid.Map, enabled, Fill);
				zoom.PreloadTileTrees(grid.Map.GetRegionUUIDs(), true); zoom.GeneratePreloadedTree();
			}
			// Disabled is the classic picture byte for byte: the same files as a generator given no value (the configured auto, unresolved: off).
			var classicFiles = ZoomFiles(classic);
			Assert.That(classicFiles, Has.Length.GreaterThan(2));
			foreach (string file in classicFiles) {
				string twin = Path.Combine(configured, Path.GetFileName(file));
				Assert.That(File.ReadAllBytes(file), Is.EqualTo(File.ReadAllBytes(twin)), Path.GetFileName(file));
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Classic), Is.GreaterThan(0), "the empty quadrants are the configured OceanColor");
				Assert.That(Count(image, Fill), Is.Zero);
			}
			// Enabled: empty space is the fill passed in, never the classic blue; the regions are their own colour.
			foreach (string file in ZoomFiles(eep)) {
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Classic), Is.Zero, Path.GetFileName(file));
				Assert.That(Count(image, Fill), Is.GreaterThan(0), Path.GetFileName(file));
				Assert.That(Count(image, Fill) + Count(image, Land), Is.EqualTo(image.Width * image.Height), Path.GetFileName(file));
			}
			// The live regeneration path fills the same way.
			var live = Grid(Path.Combine(_folder.FullName, "live"));
			using (var update = new SuperTileGenerator(live.Config, live.Map, true, Fill)) update.RegenerateAncestors(live.Locations, default);
			foreach (string file in ZoomFiles(Path.Combine(_folder.FullName, "live"))) {
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Classic), Is.Zero, Path.GetFileName(file));
				Assert.That(Count(image, Fill) + Count(image, Land), Is.EqualTo(image.Width * image.Height), Path.GetFileName(file));
			}
			Assert.That(SuperTileGenerator.OceanFill(new Anaximander.Configuration.MapTileInfoOptions(), true, Fill).ToSkia(), Is.EqualTo(Fill));
			Assert.That(SuperTileGenerator.OceanFill(new Anaximander.Configuration.MapTileInfoOptions(), false, Fill).ToSkia(), Is.EqualTo(Classic));
		}

		[Test]
		public async Task TheFollowerRedrawsOnAFlipCommitsOnlyAfterSuccessAndRetriesAnUnfinishedRedraw() {
			var locations = new Vector2?[] { new Vector2(0, 0), null, new Vector2(2, 2), new Vector2(0, 0) };
			var all = new[] { new Vector2(0, 0), new Vector2(2, 2) };
			var calls = new List<bool>();
			bool failOcean = false;
			var follower = new VoidOceanFollower(true, (value, _) => {
				calls.Add(value);
				if (failOcean) throw new IOException("injected ocean tile failure");
				return Task.CompletedTask;
			});
			// No change: nothing is redrawn and no coordinate is added.
			Assert.That(await follower.PrepareAsync(true, locations, default), Is.Empty);
			Assert.That(calls, Is.Empty);
			follower.Commit(true);

			// L1: a flip to false redraws the ocean tile with false first, then the zoom fails (no commit) ...
			Assert.That(await follower.PrepareAsync(false, locations, default), Is.EquivalentTo(all));
			Assert.That(calls, Is.EqualTo(new[] { false }));
			Assert.That(follower.Unknown, Is.True);
			Assert.That(follower.Drawn, Is.Null);
			// ... and the next update sees true again: the abandoned style is redrawn, although true is the last committed value.
			Assert.That(await follower.PrepareAsync(true, locations, default), Is.EquivalentTo(all));
			Assert.That(calls, Is.EqualTo(new[] { false, true }));
			follower.Commit(true);
			Assert.That(follower.Drawn, Is.True);
			Assert.That(await follower.PrepareAsync(true, locations, default), Is.Empty);

			// A failing ocean tile write propagates and leaves the redraw unfinished, so it is retried with the same value.
			failOcean = true;
			await Assert.ThrowsAsync<IOException>(async () => await follower.PrepareAsync(false, locations, default));
			Assert.That(follower.Unknown, Is.True);
			failOcean = false;
			Assert.That(await follower.PrepareAsync(false, locations, default), Is.EquivalentTo(all));
			Assert.That(calls, Is.EqualTo(new[] { false, true, false, false }));
			follower.Commit(false);
			Assert.That(follower.Drawn, Is.False);

			// Without a switch nothing ever flips.
			var none = new VoidOceanFollower(null, (_, _) => throw new InvalidOperationException());
			Assert.That(await none.PrepareAsync(null, locations, default), Is.Empty);
			// The pure decision.
			Assert.That(MapUpdateCoordinator.VoidOceanRedraw(true, true, locations).Flipped, Is.False);
			Assert.That(MapUpdateCoordinator.VoidOceanRedraw(false, true, locations).Redraw, Is.EquivalentTo(all));
		}

		[Test]
		public void AFlipRegeneratesEveryAncestorAndRawCacheAndBackAgain() {
			var grid = Grid(_folder.FullName);
			var follower = new VoidOceanFollower(false, (_, _) => Task.CompletedTask);
			using (var full = new SuperTileGenerator(grid.Config, grid.Map, false)) { full.PreloadTileTrees(grid.Map.GetRegionUUIDs(), true); full.GeneratePreloadedTree(); }
			using (var settle = new SuperTileGenerator(grid.Config, grid.Map, false)) settle.RegenerateAncestors(grid.Locations, default);
			var classic = ZoomFiles(_folder.FullName).ToDictionary(f => f, File.ReadAllBytes);
			var on = follower.PrepareAsync(true, grid.Locations.Select(l => (Vector2?)l), default).Result;
			using (var flip = new SuperTileGenerator(grid.Config, grid.Map, true, Fill)) flip.RegenerateAncestors(on, default);
			follower.Commit(true);
			foreach (string file in ZoomFiles(_folder.FullName)) {
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Classic), Is.Zero, Path.GetFileName(file));
			}
			foreach (int z in new[] { 2, 3 }) {
				using var raw = grid.Writer.LoadRawTile(0, 0, z);
				Assert.That(Count(raw, Classic), Is.Zero, $"raw zoom {z}");
			}
			var off = follower.PrepareAsync(false, grid.Locations.Select(l => (Vector2?)l), default).Result;
			using (var back = new SuperTileGenerator(grid.Config, grid.Map, false)) back.RegenerateAncestors(off, default);
			foreach (var (file, bytes) in classic) Assert.That(File.ReadAllBytes(file), Is.EqualTo(bytes), Path.GetFileName(file));
		}

		// ---- the wave field's mean

		private static Vec3 Linear(SKColor c) => new(WaterFog.SrgbToLinear(c.Red / 255d), WaterFog.SrgbToLinear(c.Green / 255d), WaterFog.SrgbToLinear(c.Blue / 255d));

		[Test]
		public void TheVoidOceanIsTheMeanDisplayedPixelOfBottomlessWaterWithinItsMeasuredError() {
			var frame = EnvironmentFrame.Default;
			var haze = new Haze(frame);
			var refracted = VoidOcean.Refracted(frame);
			var (mean, error) = VoidOcean.MeanPixel(new WaterSurface(frame, WaterTestMaps.Ripples()), haze, refracted, 512);
			TestContext.Out.WriteLine($"512 px: mean pixel {mean}, standard error {error}");
			Assert.That(Math.Max(error.X, Math.Max(error.Y, error.Z)), Is.LessThan(0.25), "a quarter of a level at most");
			// Brute force: every pixel of a contiguous 1024 x 1024 block at the same scale (512 m), elsewhere in the grid, agrees within four combined
			// standard errors and half a level.
			var (brute, bruteError) = VoidOcean.MeanPixel(new WaterSurface(frame, WaterTestMaps.Ripples()), haze, refracted, 512, 1024, 512, 777 * 256, 431 * 256);
			TestContext.Out.WriteLine($"contiguous block {brute}, standard error {bruteError}");
			foreach (var (a, b, ea, eb) in new[] { (mean.X, brute.X, error.X, bruteError.X), (mean.Y, brute.Y, error.Y, bruteError.Y), (mean.Z, brute.Z, error.Z, bruteError.Z) }) {
				Assert.That(Math.Abs(a - b), Is.LessThan(Math.Max(4 * Math.Sqrt(ea * ea + eb * eb), 0.05)));
				Assert.That(Math.Abs(a - b), Is.LessThan(0.5));
			}
			// The colour is that mean, rounded; cached and deterministic; the glints lift it above the flat surface's colour.
			var color = VoidOcean.Color(frame, WaterTestMaps.Ripples(), pixelScale: 512);
			Assert.That(color, Is.EqualTo(new SKColor((byte)Math.Round(mean.X, MidpointRounding.AwayFromZero), (byte)Math.Round(mean.Y, MidpointRounding.AwayFromZero),
				(byte)Math.Round(mean.Z, MidpointRounding.AwayFromZero))));
			Assert.That(VoidOcean.Color(frame, WaterTestMaps.Ripples(), pixelScale: 512), Is.EqualTo(color));
			var flat = EnvironmentLook.VoidOcean(frame);
			Assert.That(color.Red + color.Green + color.Blue, Is.GreaterThan(flat.Red + flat.Green + flat.Blue));
			// The linear mean of the same field lies above the byte mean: sparse bright glints (reported, the reason the scale matters).
			var (linear, linearError) = VoidOcean.Mean(new WaterSurface(frame, WaterTestMaps.Ripples()), refracted);
			TestContext.Out.WriteLine($"linear mean {linear}, standard error {linearError}, displayed {haze.Apply(new SKColor(WaterSurface.Encode(linear.X), WaterSurface.Encode(linear.Y), WaterSurface.Encode(linear.Z)))}");
			// The viewer's grey image is a different, consistent colour (no glitter, mostly sky); another map or scale is another key.
			var grey = VoidOcean.Color(frame, WaterNormalMap.Grey, pixelScale: 512);
			Assert.That(grey, Is.EqualTo(VoidOcean.Color(frame, WaterNormalMap.Grey, pixelScale: 512)));
			Assert.That(grey, Is.Not.EqualTo(color));
			Assert.That(VoidOcean.Color(frame, WaterTestMaps.Ripples(rmsSlope: 0.3), pixelScale: 512), Is.Not.EqualTo(color));
		}

		[TestCase(512)]
		[TestCase(1024)]
		public async Task BottomlessDefaultWaterInsideARegionAveragesToTheVoidOcean(int pixels) {
			// The coast-step test: a bottomless default basin rendered with its wavelets, averaged in linear light, against the void ocean tile.
			var config = EnvironmentScene.Config();
			config.MapTileInfo.PixelScale = pixels;
			await using var cache = WaterTestMaps.Cache();
			using var generator = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(true));
			// The ocean tile is the far tile (ADR 0051), whose mean is this colour within a level (OceanRingTests).
			using var oceanTile = await generator.GenerateOceanTileAsync(true);
			var far = OceanTiles.Far(EnvironmentFrame.Default, WaterTestMaps.Ripples(), null, pixels);
			Assert.That(oceanTile.Bitmap.GetPixel(3, 3), Is.EqualTo(far[3 * pixels + 3]));
			var ocean = await generator.VoidOceanColorAsync();
			Assert.That(ocean, Is.EqualTo(VoidOcean.Color(EnvironmentFrame.Default, WaterTestMaps.Ripples(), pixelScale: pixels)));
			using var region = new DirectBitmap(pixels, pixels);
			await new OBBRenderer(config, cache).RenderAsync(Fixtures.Terrain((_, _) => -4000, water: 20), new Vector2(1000, 1000), Array.Empty<Prim>(),
				region, CancellationToken.None, EnvironmentFrame.Default);
			double r = 0, g = 0, b = 0, sr = 0, sg = 0, sb = 0;
			for (int y = 0; y < pixels; ++y)
				for (int x = 0; x < pixels; ++x) {
					var c = region.Bitmap.GetPixel(x, y);
					var l = Linear(c);
					r += l.X; g += l.Y; b += l.Z; sr += c.Red; sg += c.Green; sb += c.Blue;
				}
			double n = (double)pixels * pixels;
			var linear = new SKColor(WaterSurface.Encode(r / n), WaterSurface.Encode(g / n), WaterSurface.Encode(b / n));
			TestContext.Out.WriteLine($"{pixels} px: void ocean {ocean}; region mean of the bytes ({sr / n:F2}, {sg / n:F2}, {sb / n:F2}); in linear light {linear}");
			// The region's pixels average, as bytes (as its zoom ancestors average them), to the void ocean within a level.
			Assert.That(Math.Abs(sr / n - ocean.Red), Is.LessThanOrEqualTo(1));
			Assert.That(Math.Abs(sg / n - ocean.Green), Is.LessThanOrEqualTo(1));
			Assert.That(Math.Abs(sb / n - ocean.Blue), Is.LessThanOrEqualTo(1));
		}

		[Test]
		public async Task TheOceanTileIsDrawnForTheValueItIsAskedFor() {
			var config = EnvironmentScene.Config();
			await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
			// The generator's own switch says off; the coordinator asks for the value it has just seen. A missing map is the viewer's grey.
			using var generator = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(false));
			using (var on = await generator.GenerateOceanTileAsync(true))
				Assert.That(on.Bitmap.GetPixel(4, 4), Is.EqualTo(VoidOcean.Color(EnvironmentFrame.Default, WaterNormalMap.Grey, pixelScale: 256)));
			using (var off = await generator.GenerateOceanTileAsync(false)) Assert.That(off.Bitmap.GetPixel(4, 4), Is.EqualTo(new SKColor(20, 60, 110)));
			using (var current = await generator.GenerateOceanTileAsync()) Assert.That(current.Bitmap.GetPixel(4, 4), Is.EqualTo(new SKColor(20, 60, 110)));
		}
	}
}
