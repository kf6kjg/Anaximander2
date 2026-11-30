using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using InWorldz.Data.Assets.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>ADR 0049: with environments enabled the empty space of zoom ancestors is the void ocean, and a change of the resolved value redraws it.</summary>
	[TestFixture, Category("Rendering")]
	public class VoidOceanZoomTests {
		private static readonly SKColor Classic = new(0, 0, 255);
		private static SKColor Ocean => EnvironmentLook.VoidOcean(EnvironmentFrame.Default);

		private DirectoryInfo _folder;
		[SetUp] public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("anax-void-ocean-");
		[TearDown] public void DeleteFolder() => _folder?.Delete(true);

		// An all-ocean region (bottomless default water) next to empty grid space, and a second region far enough away to need its own ancestors.
		private (Anaximander.Configuration.AppConfiguration Config, RDBMap Map, TileImageWriter Writer, Vector2[] Locations) Grid(string folder) {
			var config = Fixtures.Config(folder, 8, maxZoom: 3);
			var writer = new TileImageWriter(config);
			var points = new[] { (0, 0, Guid.NewGuid()), (2, 2, Guid.NewGuid()) };
			using var tile = new SKBitmap(8, 8);
			tile.Erase(Ocean);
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
		public void ZoomAncestorsOfAnAllOceanRegionAreTheVoidOceanWhenEnabledAndTheClassicColourWhenDisabled() {
			string classic = Path.Combine(_folder.FullName, "classic"), configured = Path.Combine(_folder.FullName, "configured"),
				eep = Path.Combine(_folder.FullName, "eep");
			foreach (var (folder, enabled) in new[] { (classic, (bool?)false), (configured, null), (eep, true) }) {
				var grid = Grid(folder);
				using var zoom = new SuperTileGenerator(grid.Config, grid.Map, enabled);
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
			}
			// Enabled: every pixel of every ancestor is the void ocean, the region's own deep water included, so there is no seam and no classic blue.
			foreach (string file in ZoomFiles(eep)) {
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Classic), Is.Zero, Path.GetFileName(file));
				Assert.That(Count(image, Ocean), Is.EqualTo(image.Width * image.Height), Path.GetFileName(file));
			}
			// The live regeneration path fills the same way.
			var live = Grid(Path.Combine(_folder.FullName, "live"));
			using (var update = new SuperTileGenerator(live.Config, live.Map, true)) update.RegenerateAncestors(live.Locations, default);
			foreach (string file in ZoomFiles(Path.Combine(_folder.FullName, "live"))) {
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Ocean), Is.EqualTo(image.Width * image.Height), Path.GetFileName(file));
			}
			Assert.That(SuperTileGenerator.OceanFill(new Anaximander.Configuration.MapTileInfoOptions(), true).ToSkia(), Is.EqualTo(Ocean));
			Assert.That(SuperTileGenerator.OceanFill(new Anaximander.Configuration.MapTileInfoOptions(), false).ToSkia(), Is.EqualTo(Classic));
		}

		[Test]
		public void AFlipOfTheResolvedValueRedrawsEveryAncestorAndTheOceanTile() {
			// The decision: nothing without a switch or without a change; every located member on a change, either way.
			var locations = new Vector2?[] { new Vector2(0, 0), null, new Vector2(2, 2), new Vector2(0, 0) };
			Assert.That(MapUpdateCoordinator.VoidOceanRedraw(null, null, locations).Flipped, Is.False);
			Assert.That(MapUpdateCoordinator.VoidOceanRedraw(true, true, locations).Flipped, Is.False);
			Assert.That(MapUpdateCoordinator.VoidOceanRedraw(false, false, locations).Redraw, Is.Empty);
			foreach (var (drawn, now) in new[] { (false, true), (true, false) }) {
				var (flipped, redraw) = MapUpdateCoordinator.VoidOceanRedraw(drawn, now, locations);
				Assert.That(flipped, Is.True);
				Assert.That(redraw, Is.EquivalentTo(new[] { new Vector2(0, 0), new Vector2(2, 2) }));
			}
			// The redraw: output drawn with environments off, then regenerated from every member with them on, has no classic blue left at any level,
			// raw caches included; and back again restores the classic files byte for byte.
			var grid = Grid(_folder.FullName);
			using (var full = new SuperTileGenerator(grid.Config, grid.Map, false)) { full.PreloadTileTrees(grid.Map.GetRegionUUIDs(), true); full.GeneratePreloadedTree(); }
			using (var settle = new SuperTileGenerator(grid.Config, grid.Map, false)) settle.RegenerateAncestors(grid.Locations, default);
			var classic = ZoomFiles(_folder.FullName).ToDictionary(f => f, File.ReadAllBytes);
			var (_, onCoordinates) = MapUpdateCoordinator.VoidOceanRedraw(false, true, grid.Locations.Select(l => (Vector2?)l));
			using (var flip = new SuperTileGenerator(grid.Config, grid.Map, true)) flip.RegenerateAncestors(onCoordinates, default);
			foreach (string file in ZoomFiles(_folder.FullName)) {
				using var image = SKBitmap.Decode(file);
				Assert.That(Count(image, Classic), Is.Zero, Path.GetFileName(file));
			}
			foreach (int z in new[] { 2, 3 }) {
				using var raw = grid.Writer.LoadRawTile(0, 0, z);
				Assert.That(Count(raw, Classic), Is.Zero, $"raw zoom {z}");
			}
			var (_, offCoordinates) = MapUpdateCoordinator.VoidOceanRedraw(true, false, grid.Locations.Select(l => (Vector2?)l));
			using (var back = new SuperTileGenerator(grid.Config, grid.Map, false)) back.RegenerateAncestors(offCoordinates, default);
			foreach (var (file, bytes) in classic) Assert.That(File.ReadAllBytes(file), Is.EqualTo(bytes), Path.GetFileName(file));
		}

		[Test]
		public async Task TheOceanTileIsDrawnForTheValueItIsAskedFor() {
			var config = EnvironmentScene.Config();
			await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
			// The generator's own switch says off; the coordinator asks for the value it has just seen.
			using var generator = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(false));
			using (var on = generator.GenerateOceanTile(true)) Assert.That(on.Bitmap.GetPixel(4, 4), Is.EqualTo(Ocean));
			using (var off = generator.GenerateOceanTile(false)) Assert.That(off.Bitmap.GetPixel(4, 4), Is.EqualTo(new SKColor(20, 60, 110)));
			using (var current = generator.GenerateOceanTile()) Assert.That(current.Bitmap.GetPixel(4, 4), Is.EqualTo(new SKColor(20, 60, 110)));
		}
	}
}
