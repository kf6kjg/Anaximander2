using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering {
	[TestFixture, Category("Rendering")]
	public class EnvironmentWaterTests {
		/// <summary>
		/// SHA-256 of the BGRA pixels of <see cref="EnvironmentScene"/> rendered by the starting commit 2324f1b (before E1),
		/// captured once in a disposable `git archive` export with the same scene file and the captured-02 library snapshot.
		/// </summary>
		private const string GoldenPlain = "BA0FC6CE85D05E9871292C579BBDF410A0AA7FF779F105EA2F5A2905AA09A60A";
		private const string GoldenOverlay = "0CDE5866B0F1D11F85CAFDDB8AE33E74EA20CC05A45559E452D9C09B484AD808";
		/// <summary>
		/// ADR 0049: the same scene through a default frame, drawn by the default environment's own values like any other frame: lit and
		/// shadowed in absolute terms (no gain normalization), its water fogged by the default water settings (no ocean/beach palette, no
		/// WaterOverlay) and the whole picture hazed by the default sky. Recorded on this renderer after inspecting
		/// `environment-water-default-lit.png` beside `environment-water-default.png` and the ADR 0043 picture it replaces
		/// (3445394C..., palette water, flat default ground at its old colour). ADR 0050 (E7) re-recorded it after comparing
		/// `water-surface-default.png` with `water-surface-default-e1.png` (E6's F363A91D...): only water pixels changed, which now carry the
		/// default water's surface over the synthetic normal map these tests serve (glints, the wobble of the bed, 3 % sky reflection). ADR 0065 re-recorded it after inspecting `environment-water-default-lit.png`: the
		/// land and the bed are the viewer's terrain composition over the default terrain colours.
		/// </summary>
		private const string GoldenDefault = "64DC3C722C578CC1187373385AEAD2F375800CF22383A3E279B8865072BA2FA2";

		private DirectoryInfo _folder;
		[SetUp] public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("anax-environment-");
		[TearDown] public void DeleteFolder() => _folder?.Delete(true);

		// Every texture is missing except Halcyon's default water normal map, a synthetic one (E7, ADR 0050).
		private static TextureCache EmptyCache() => UnitTests.Eep.WaterTestMaps.Cache();
		private static EnvironmentFrame Frame(string fixture, string overrides = null) =>
			EnvironmentResolver.Resolve(new EnvironmentInputs(fixture == null ? null : LlsdNotationTests.Fixture(fixture),
				overrides == null ? null : LlsdNotationTests.Fixture(overrides)), message => Assert.Fail(message));

		/// <param name="surface">False draws E1's fogged water alone, without E7's surface (ADR 0050), for the tests of E1's own arithmetic.</param>
		private static async Task<DirectBitmap> RenderAsync(Anaximander.Configuration.AppConfiguration config, EnvironmentFrame frame,
				Terrain terrain = null, Prim[] prims = null, bool surface = true) {
			await using var cache = EmptyCache();
			var image = new DirectBitmap(256, 256);
			try {
				await new OBBRenderer(config, cache) { DrawWaterSurface = surface }.RenderAsync(terrain ?? EnvironmentScene.Islands(), new Vector2(1000, 1000),
					prims ?? EnvironmentScene.IslandPrims(), image, CancellationToken.None, frame);
				return image;
			} catch { image.Dispose(); throw; }
		}

		[Test]
		public async Task DisabledEnvironmentsAreByteIdenticalToTheStartingCommit() {
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			using var plain = await EnvironmentScene.RenderPlainAsync(EnvironmentScene.Config());
			Assert.That(EnvironmentScene.Hash(plain), Is.EqualTo(GoldenPlain));
			// `[Environment] Enabled = false` resolves to no frame at all: the old flat path, with or without the overlay.
			using var image = await RenderAsync(EnvironmentScene.Config(), null);
			Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(GoldenPlain));
			using var overlaid = await RenderAsync(EnvironmentScene.Config(overlay), null);
			Assert.That(EnvironmentScene.Hash(overlaid), Is.EqualTo(GoldenOverlay));
			Fixtures.Review("environment-water-default.png", plain.Bitmap);
		}

		[Test]
		public async Task TheDefaultEnvironmentIsDrawnByItsOwnValuesWaterIncluded() {
			var explicitDefault = EnvironmentResolver.Resolve(new EnvironmentInputs(
				TestNotation.Write(TestNotation.Cycle(HalcyonDefaultEnvironment.DayCycle)), null), message => Assert.Fail(message));
			Assert.That(explicitDefault.IsDefault);
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			using var plain = await EnvironmentScene.RenderPlainAsync(EnvironmentScene.Config());
			foreach (var frame in new[] { EnvironmentFrame.Default, explicitDefault }) {
				using var image = await RenderAsync(EnvironmentScene.Config(), frame);
				if (frame == EnvironmentFrame.Default) Fixtures.Review("environment-water-default-lit.png", image.Bitmap);
				Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(GoldenDefault));
				// The palette keys and the WaterOverlay apply only with environments disabled.
				var recoloured = EnvironmentScene.Config(overlay);
				recoloured.MapTileInfo.OceanColorRed = 250; recoloured.MapTileInfo.BeachColorGreen = 10;
				using var overlaid = await RenderAsync(recoloured, frame);
				Assert.That(EnvironmentScene.Hash(overlaid), Is.EqualTo(GoldenDefault));
				Assert.That(EnvironmentScene.Hash(image), Is.Not.EqualTo(GoldenPlain));
			}
			// Submerged pixels are the default water's fog over the lit bed, hazed by the default sky (E1 with the default settings, pinned
			// exactly by TheDefaultWaterHasNoBeachItsShallowsAreTheBedThroughTheDefaultFog): none shows the palette.
			var terrain = EnvironmentScene.Islands();
			var look = new EnvironmentLook(EnvironmentFrame.Default, SceneLights.None);
			using var standard = await RenderAsync(EnvironmentScene.Config(), EnvironmentFrame.Default, terrain, Array.Empty<Prim>());
			using var unlit = await RenderAsync(EnvironmentScene.Config(), null, terrain, Array.Empty<Prim>());
			int checkedWater = 0;
			for (int x = 4; x < 256; x += 25)
				for (int y = 4; y < 256; y += 25) {
					double ground = terrain.GetBlendedHeight(x, y);
					if (ground > EnvironmentScene.WaterHeight - 1) continue;
					// Submerged terrain is drawn by the default water, never by the configured palette (the disabled render's colour).
					var pixel = standard.Bitmap.GetPixel(x, 255 - y);
					Assert.That(pixel, Is.Not.EqualTo(unlit.Bitmap.GetPixel(x, 255 - y)), $"water pixel {x},{y} kept the palette");
					++checkedWater;
				}
			Assert.That(checkedWater, Is.GreaterThan(10));
			// Flat dry ground in the default sky is lit by the default sun and ambient and hazed by the default sky: every pixel is the
			// composed function of its unlit colour (the old picture), and none keeps that colour.
			var flat = Fixtures.Terrain((_, _) => 30, water: 20);
			using var flatPlain = await RenderAsync(EnvironmentScene.Config(), null, flat, Array.Empty<Prim>());
			using var flatDefault = await RenderAsync(EnvironmentScene.Config(), EnvironmentFrame.Default, flat, Array.Empty<Prim>());
			for (int y = 0; y < 256; y += 17)
				for (int x = 0; x < 256; x += 13) {
					var before = flatPlain.Bitmap.GetPixel(x, y);
					var expected = look.Compose(before, null, SurfacePoint.Flat(x + 0.5, 255.5 - y, 30));
					Assert.That(flatDefault.Bitmap.GetPixel(x, y), Is.EqualTo(expected), $"flat {x},{y}");
					Assert.That(expected, Is.Not.EqualTo(before));
				}
		}

		[Test]
		public async Task TheDefaultWaterHasNoBeachItsShallowsAreTheBedThroughTheDefaultFog() {
			// A beach: a slope from 0 to 32 m under 20 m of water, one uniform bed colour, in the default environment.
			var terrain = Fixtures.Terrain((x, y) => x / 8.0, water: 20);
			var frame = EnvironmentFrame.Default;
			var look = new EnvironmentLook(frame, SceneLights.None);
			using var image = await RenderAsync(EnvironmentScene.Config(), frame, terrain, Array.Empty<Prim>(), surface: false); // E1 alone
			var bed = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
			foreach (int x in new[] { 0, 10, 40, 80, 120, 159 }) {
				double depth = 20 - terrain.GetBlendedHeight(x, 128);
				var expected = look.Haze.Apply(EnvironmentResolverTests.ExpectedShadeLinear(LitLinear(frame, bed, terrain, x, 128), depth, frame.WaterFogColor,
					frame.WaterFogDensity, frame.LightDirection.X));
				Assert.That(image.Bitmap.GetPixel(x, 255 - 128), Is.EqualTo(expected), $"x {x}, depth {depth}");
			}
			// Shallower is closer to the bed's own lit colour; nothing on the slope is the configured beach or ocean colour.
			var shore = image.Bitmap.GetPixel(159, 127); var offshore = image.Bitmap.GetPixel(0, 127);
			var litBed = look.Haze.Apply(Lit(frame, bed, terrain, 159, 128));
			int Distance(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
			Assert.That(Distance(shore, litBed), Is.LessThan(Distance(offshore, litBed)));
			for (int x = 0; x < 256; ++x) {
				var c = image.Bitmap.GetPixel(x, 127);
				Assert.That(c, Is.Not.EqualTo(new SKColor(20, 60, 110)).And.Not.EqualTo(new SKColor(60, 150, 170)), $"x {x}");
			}
		}

		[Test]
		public async Task TheVoidOceanTileIsBottomlessDefaultWaterUnderTheDefaultSkyWhenEnabled() {
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			var config = EnvironmentScene.Config();
			config.MapTileInfo.OceanOverlay = overlay;
			await using var cache = EmptyCache();
			// Enabled: the far ocean tile (ADR 0051), the default water's wavelets on the periodic lattice, whose mean is the void ocean colour of the
			// ADR 0050 amendment within a level; this cache has no normal map, so the viewer's grey (the decoded-texture memory is process-wide, so an
			// earlier test's map may be served: the generator's own colour is the reference).
			using (var enabled = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(true)))
			using (var tile = await enabled.GenerateOceanTileAsync()) {
				var expected = await enabled.VoidOceanColorAsync();
				double r = 0, g = 0, b = 0;
				for (int y = 0; y < tile.Height; ++y)
					for (int x = 0; x < tile.Width; ++x) { var c = tile.Bitmap.GetPixel(x, y); r += c.Red; g += c.Green; b += c.Blue; }
				double n = tile.Width * (double)tile.Height;
				Assert.That(Math.Abs(r / n - expected.Red), Is.LessThanOrEqualTo(1));
				Assert.That(Math.Abs(g / n - expected.Green), Is.LessThanOrEqualTo(1));
				Assert.That(Math.Abs(b / n - expected.Blue), Is.LessThanOrEqualTo(1));
				Fixtures.Review("environment-void-ocean.png", tile.Bitmap);
			}
			// Without its surface a region's bottomless default water is E1's deep fog, hazed (the surface's mean is VoidOceanZoomTests' coast test).
			var deepBasin = Fixtures.Terrain((_, _) => -4000, water: 20);
			using (var region = await RenderAsync(config, EnvironmentFrame.Default, deepBasin, Array.Empty<Prim>(), surface: false))
				Assert.That(region.Bitmap.GetPixel(128, 128), Is.EqualTo(new Haze(EnvironmentFrame.Default).Apply(WaterFog.Deep(EnvironmentFrame.Default))));
			// Disabled: exactly the configured colour and overlay, as before.
			using (var disabled = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(false)))
			using (var tile = await disabled.GenerateOceanTileAsync()) {
				var flat = new FlatTileRenderer(config);
				using var reference = flat.RenderToBitmap(new DirectBitmap(tile.Width, tile.Height), null);
				Assert.That(tile.Bitmap.GetPixel(3, 3), Is.Not.EqualTo(reference.Bitmap.GetPixel(3, 3)), "the overlay is drawn");
			}
			config.MapTileInfo.OceanOverlay = "";
			using (var disabled = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(false)))
			using (var tile = await disabled.GenerateOceanTileAsync())
				Assert.That(tile.Bitmap.GetPixel(9, 9), Is.EqualTo(new SKColor(20, 60, 110)));
		}

		[Test]
		public void TheClassicWaterKeysAreReportedAsIgnoredOnlyWhenEnabledAndSet() {
			var tile = new Anaximander.Configuration.MapTileInfoOptions();
			Assert.That(TileGenerator.ClassicWaterKeysSet(tile), Is.Empty);
			Assert.That(TileGenerator.ClassicWaterKeysIgnoredMessage(tile, true), Is.Null);
			tile.OceanColorBlue = 200; tile.BeachColorRed = 9; tile.WaterOverlay = "water.png"; tile.OceanOverlay = " ";
			Assert.That(TileGenerator.ClassicWaterKeysSet(tile), Is.EqualTo(new[] { "OceanColorBlue", "BeachColorRed", "WaterOverlay" }));
			Assert.That(TileGenerator.ClassicWaterKeysIgnoredMessage(tile, false), Is.Null);
			string message = TileGenerator.ClassicWaterKeysIgnoredMessage(tile, true);
			Assert.That(message, Does.Contain("OceanColorBlue, BeachColorRed, WaterOverlay").And.Contain("ignored").And.Not.Contain("water.png"));
		}

		[Test]
		public async Task CustomWaterChangesOnlySubmergedPixels() {
			var terrain = EnvironmentScene.Islands();
			using var before = await RenderAsync(EnvironmentScene.Config(), EnvironmentFrame.Default, terrain); // The default's lighting is the murky frame's, so dry pixels agree.
			using var after = await RenderAsync(EnvironmentScene.Config(), Frame(null, "overrides-murky-water.llsd"), terrain);
			int changed = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					bool dry = terrain.GetBlendedHeight(x, 255 - y) > EnvironmentScene.WaterHeight
						&& terrain.GetBlendedHeight(Math.Min(255, x + 0.5), Math.Min(255, 255.5 - y)) > EnvironmentScene.WaterHeight;
					if (dry) Assert.That(after.Bitmap.GetPixel(x, y), Is.EqualTo(before.Bitmap.GetPixel(x, y)), $"dry pixel {x},{y}");
					else if (after.Bitmap.GetPixel(x, y) != before.Bitmap.GetPixel(x, y)) ++changed;
				}
			Assert.That(changed, Is.GreaterThan(20_000));
		}

		/// <summary>The terrain pass's own grade of a colour at terrain sample (x, y) of a 256-pixel tile: the default's lighting, no shadow.</summary>
		private static Vec3 LitLinear(EnvironmentFrame frame, SKColor colour, Terrain terrain, int x, int y) =>
			new LightGrade(frame, null).ShadeLinear(colour, new SurfacePoint(x + 0.5, y + 0.5, terrain.GetBlendedHeight(x, y), OBBRenderer.TerrainNormal(terrain, x, y), false, 0, Underwater.DepthBelow(terrain.WaterHeight, terrain.GetBlendedHeight(x, y))));

		private static SKColor Lit(EnvironmentFrame frame, SKColor colour, Terrain terrain, int x, int y) =>
			new LightGrade(frame, null).Shade(colour, new SurfacePoint(x + 0.5, y + 0.5, terrain.GetBlendedHeight(x, y), OBBRenderer.TerrainNormal(terrain, x, y), false, 0, Underwater.DepthBelow(terrain.WaterHeight, terrain.GetBlendedHeight(x, y))));

		[Test]
		public async Task SubmergedTerrainIsItsBedColorThroughTheFrameFog() {
			// Uniform bed colour (texture 1 fallback below the elevation band) on a slope from 0 to 32 m under 20 m of water.
			var terrain = Fixtures.Terrain((x, y) => x / 8.0, water: 20);
			var frame = Frame(null, "overrides-murky-water.llsd");
			var haze = new Haze(frame);
			using var image = await RenderAsync(EnvironmentScene.Config(), frame, terrain, Array.Empty<Prim>(), surface: false); // E1 alone
			var bed = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
			foreach (int x in new[] { 0, 10, 40, 80, 120, 159 }) {
				double depth = 20 - terrain.GetBlendedHeight(x, 128);
				// The frame's light grades the bed first (the default sun on a gentle slope), then the fog takes over, then the (default) haze.
				var expected = haze.Apply(EnvironmentResolverTests.ExpectedShadeLinear(LitLinear(frame, bed, terrain, x, 128), depth, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X));
				Assert.That(image.Bitmap.GetPixel(x, 255 - 128), Is.EqualTo(expected), $"x {x}, depth {depth}");
			}
			Assert.That(image.Bitmap.GetPixel(200, 127), Is.EqualTo(haze.Apply(Lit(frame, bed, terrain, 200, 128)))); // Dry land is lit and hazed.
		}

		[Test]
		public async Task SubmergedPrimsAreFoggedByTheFrameNotThePalette() {
			var terrain = Fixtures.Terrain((_, _) => 0, water: 20);
			var frame = Frame(null, "overrides-red-water.llsd");
			var prims = new[] { EnvironmentScene.Box(64, 128, 10, new Color4(0f, 1f, 0f, 1f)), EnvironmentScene.Box(192, 128, 10, new Color4(0f, 1f, 0f, 0.5f)) };
			using var image = await RenderAsync(EnvironmentScene.Config(), frame, terrain, prims, surface: false); // E1 alone
			// Every surface is lit by the frame's (default) sun first, fogged, and the finished pixel is hazed (ADR 0049).
			var grade = new LightGrade(frame, null);
			var haze = new Haze(frame);
			// The lit colour reaches the fog in linear light, unclamped (ADR 0049 amendment, L4).
			SKColor Fog(Vec3 c, double depth) => EnvironmentResolverTests.ExpectedShadeLinear(c, depth, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X);
			var opaque = Fog(grade.ShadeLinear(new SKColor(0, 255, 0), new SurfacePoint(64.5, 128.5, 11, SurfacePoint.Up, false, 0, 9)), 9);
			Assert.That(image.Bitmap.GetPixel(64, 127), Is.EqualTo(haze.Apply(opaque)));
			// Translucent: fogged fragment source-over the fogged bed, then the haze.
			var bed = Fog(grade.ShadeLinear(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia(), new SurfacePoint(10.5, 245.5, 0, SurfacePoint.Up, false, 0, 20)), 20);
			Assert.That(image.Bitmap.GetPixel(10, 10), Is.EqualTo(haze.Apply(bed)));
			// The fragment's RGB is fogged like the opaque one; its alpha (half, quantized through the texture entry) is kept.
			var blended = image.Bitmap.GetPixel(192, 127);
			static SKColor Over(SKColor source, int alpha, SKColor destination) => new(
				(byte)((source.Red * alpha + destination.Red * (255 - alpha) + 127) / 255),
				(byte)((source.Green * alpha + destination.Green * (255 - alpha) + 127) / 255),
				(byte)((source.Blue * alpha + destination.Blue * (255 - alpha) + 127) / 255));
			Assert.That(blended, Is.EqualTo(haze.Apply(Over(opaque, 127, bed))).Or.EqualTo(haze.Apply(Over(opaque, 128, bed))));
		}

		[Test]
		public async Task TheWaterOverlayAndThePaletteKeysAreIgnoredWithEnvironments() {
			// ADR 0049: OceanColor*, BeachColor* and WaterOverlay describe the classic water and apply only with environments disabled.
			var terrain = EnvironmentScene.Islands();
			var recoloured = EnvironmentScene.Config(EnvironmentScene.WriteOverlay(_folder.FullName));
			recoloured.MapTileInfo.OceanColorBlue = 3; recoloured.MapTileInfo.BeachColorRed = 240;
			foreach (var frame in new[] { EnvironmentFrame.Default, Frame(null, "overrides-murky-water.llsd"), Frame(null, "overrides-red-water.llsd"),
					EnvironmentShadowTests.SunAt(40, 90) }) {
				using var configured = await RenderAsync(recoloured, frame, terrain);
				using var plain = await RenderAsync(EnvironmentScene.Config(), frame, terrain);
				Assert.That(EnvironmentScene.Hash(configured), Is.EqualTo(EnvironmentScene.Hash(plain)));
			}
			// Disabled, the same keys still draw the classic water.
			using var classic = await RenderAsync(recoloured, null, terrain);
			using var classicPlain = await RenderAsync(EnvironmentScene.Config(), null, terrain);
			Assert.That(EnvironmentScene.Hash(classic), Is.Not.EqualTo(EnvironmentScene.Hash(classicPlain)));
		}

		/// <summary>
		/// Now for the one path that still draws the overlay (environments disabled, ADR 0049): the pixel at image (x, row)
		/// shows file pixel (x, 255 - row), on terrain and on a submerged prim fogged toward the painted pixel. The overlay's own colour is
		/// recovered exactly as <c>with - without * 127 / 255</c> (alpha 128: result = premultiplied texel + base * (255 - 128) / 255, in integers).
		/// </summary>
		[Test]
		public async Task TheOverlayHasTheSameOrientationOnTerrainAndSubmergedPrimsWithEnvironmentsDisabled() {
			var terrain = Fixtures.Terrain((_, _) => 5, water: 20);
			var gradient = EnvironmentScene.WriteGradientOverlay(_folder.FullName);
			var prims = new[] { EnvironmentScene.Box(128, 128, 10, new Color4(0f, 1f, 0f, 1f), size: 100) };   // x and rows 78..177, top 11 m: 9 m under.

			static (int R, int G, int B) Recover(SKColor with, SKColor without) =>
				(with.Red - without.Red * 127 / 255, with.Green - without.Green * 127 / 255, with.Blue - without.Blue * 127 / 255);
			// The premultiplied texel of file pixel (x, 255 - row), as OBBRenderer builds it.
			static (int R, int G, int B) Texel(int x, int row) => (x * 128 / 255, (255 - row) * 128 / 255, (255 - x) * 128 / 255);
			static void AssertNear((int R, int G, int B) actual, (int R, int G, int B) expected, string what) {
				Assert.That(Math.Abs(actual.R - expected.R) <= 2 && Math.Abs(actual.G - expected.G) <= 2 && Math.Abs(actual.B - expected.B) <= 2,
					$"{what}: overlay {actual} but file pixel (x, 255 - row) gives {expected}");
			}

			foreach (var scene in new[] { Array.Empty<Prim>(), prims }) {
				using var overlaid = await RenderAsync(EnvironmentScene.Config(gradient), null, terrain, scene);
				using var plain = await RenderAsync(EnvironmentScene.Config(), null, terrain, scene);
				foreach (var (x, row) in new[] { (5, 5), (250, 5), (5, 250), (250, 250), (40, 200), (200, 40), (128, 20) })
					AssertNear(Recover(overlaid.Bitmap.GetPixel(x, row), plain.Bitmap.GetPixel(x, row)), Texel(x, row), $"terrain ({x},{row})");
			}
			// With environments the same gradient changes nothing.
			using var custom = await RenderAsync(EnvironmentScene.Config(gradient), Frame(null, "overrides-murky-water.llsd"), terrain, prims);
			using var customPlain = await RenderAsync(EnvironmentScene.Config(), Frame(null, "overrides-murky-water.llsd"), terrain, prims);
			Assert.That(EnvironmentScene.Hash(custom), Is.EqualTo(EnvironmentScene.Hash(customPlain)));
		}

		[Test]
		public async Task ReviewImageOfTheOverlayOverSubmergedPrims() {
			var terrain = EnvironmentScene.Islands();
			var config = EnvironmentScene.Config(EnvironmentScene.WriteOverlay(_folder.FullName));
			using var plain = await RenderAsync(config, null, terrain);
			using var custom = await RenderAsync(config, Frame(null, "overrides-murky-water.llsd"), terrain);
			using var both = new SKBitmap(512, 256);
			using (var canvas = new SKCanvas(both)) {
				canvas.DrawBitmap(plain.Bitmap, 0, 0);
				canvas.DrawBitmap(custom.Bitmap, 256, 0);
			}
			Fixtures.Review("environment-water-submerged-overlay.png", both);
		}

		[Test]
		public async Task ReviewImagesOfCustomWater() {
			foreach (var (name, frame) in new[] {
					("murky", Frame("murky-water.llsd")), ("clear", Frame("clear-water.llsd")),
					("red-override", Frame(null, "overrides-red-water.llsd")), ("night", Frame("night-only.llsd")) }) {
				Assert.That(frame.IsDefault, Is.False, name);
				using var image = await RenderAsync(EnvironmentScene.Config(), frame);
				Assert.That(EnvironmentScene.Hash(image), Is.Not.EqualTo(GoldenPlain), name);
				Fixtures.Review($"environment-water-{name}.png", image.Bitmap);
			}
		}

		// ---- wiring

		private static EnvironmentRow Row(string dayCycle, string overrides) {
			var table = new DataTable();
			table.Columns.Add("env_version", typeof(int));
			table.Columns.Add("day_asset_id", typeof(string));
			table.Columns.Add("allow_parcel_override", typeof(bool));
			table.Columns.Add("day_cycle_bytes", typeof(long));
			table.Columns.Add("day_cycle", typeof(string));
			table.Columns.Add("script_overrides_bytes", typeof(long));
			table.Columns.Add("script_overrides", typeof(string));
			table.Rows.Add(1, Guid.Empty.ToString(), true, dayCycle == null ? DBNull.Value : dayCycle.Length, (object)dayCycle ?? DBNull.Value,
				overrides == null ? DBNull.Value : overrides.Length, (object)overrides ?? DBNull.Value);
			using var reader = table.CreateDataReader();
			reader.Read();
			return EnvironmentRow.FromRecord(reader, true);
		}

		[Test]
		public async Task DisabledEnvironmentsNeverReadTheRow() {
			await using var cache = EmptyCache();
			var renderer = new OBBRenderer(Fixtures.Config("."), cache) {
				EnvironmentSource = (_, _) => throw new InvalidOperationException("Environment read while disabled."),
			};
			Assert.That(await renderer.ResolveEnvironmentAsync(new Region(null) { Id = Guid.NewGuid() }, CancellationToken.None), Is.Null);
		}

		[Test]
		public async Task EveryRenderReadsTheCurrentRow() {
			var config = Fixtures.Config(".");
			config.Environment.Enabled = true;
			await using var cache = EmptyCache();
			var rows = new Queue<EnvironmentRow>(new[] {
				EnvironmentRow.NoTable, EnvironmentRow.NoTable, EnvironmentRow.NoRow, Row(LlsdNotationTests.Fixture("murky-water.llsd"), null),
				Row(LlsdNotationTests.Fixture("murky-water.llsd"), LlsdNotationTests.Fixture("overrides-red-water.llsd")), Row("{broken", null), Row(null, null),
			});
			int reads = 0;
			var renderer = new OBBRenderer(config, cache) { EnvironmentSource = (_, _) => { ++reads; return Task.FromResult(rows.Dequeue()); } };
			var region = new Region(null) { Id = Guid.NewGuid() };
			Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None), Is.SameAs(EnvironmentFrame.Default));
			Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None), Is.SameAs(EnvironmentFrame.Default));
			Assert.That(await renderer.ResolveEnvironmentAsync(region, CancellationToken.None), Is.SameAs(EnvironmentFrame.Default));
			var murky = await renderer.ResolveEnvironmentAsync(region, CancellationToken.None);
			Assert.That(murky.WaterFogDensity, Is.EqualTo(14));
			var red = await renderer.ResolveEnvironmentAsync(region, CancellationToken.None);
			Assert.That(red.WaterFogDensity, Is.EqualTo(6));
			Assert.That((await renderer.ResolveEnvironmentAsync(region, CancellationToken.None)).IsDefault); // Unreadable: default, warned.
			Assert.That((await renderer.ResolveEnvironmentAsync(region, CancellationToken.None)).IsDefault); // Row with NULL day cycle.
			Assert.That(reads, Is.EqualTo(7));
		}

		[Test]
		public async Task WarningsAreNotRepeatedOnEveryRender() {
			var config = Fixtures.Config(".");
			config.Environment.Enabled = true;
			await using var cache = EmptyCache();
			var warnings = new List<string>();
			EnvironmentRow row = EnvironmentRow.NoTable;
			var renderer = new OBBRenderer(config, cache) {
				GridDefault = GridDefaultEnvironment.Fixed(DefaultEnvironment.BuiltIn), // The grid's default has its own tests (ADR 0066).
				EnvironmentWarning = warnings.Add, EnvironmentSource = (_, _) => Task.FromResult(row),
			};
			var first = new Region(null) { Id = Guid.NewGuid() };
			var second = new Region(null) { Id = Guid.NewGuid() };
			async Task Render(Region region, int times) { for (int i = 0; i < times; ++i) await renderer.ResolveEnvironmentAsync(region, CancellationToken.None); }

			// Missing table, then (after upgrade 2) a missing column: one warning each per region.
			await Render(first, 3); await Render(second, 2);
			Assert.That(warnings, Has.Count.EqualTo(2));
			row = EnvironmentRow.NoOverridesColumn;
			await Render(first, 3);
			Assert.That(warnings, Has.Count.EqualTo(3));
			Assert.That(warnings[2], Does.Contain("script_overrides"));
			warnings.Clear();

			// Unusable stored text: once per region and distinct content, even with two bad inputs in one row.
			row = Row("{broken", "{also broken");
			await Render(first, 4);
			Assert.That(warnings, Has.Count.EqualTo(2));
			await Render(second, 2);
			Assert.That(warnings, Has.Count.EqualTo(4));
			row = Row("{broken differently", "{also broken");
			await Render(first, 3);
			Assert.That(warnings, Has.Count.EqualTo(6));
			row = EnvironmentRow.NoRow;
			await Render(first, 2);
			Assert.That(warnings, Has.Count.EqualTo(6));
		}

		[Test]
		public async Task CancellationDuringResolutionPropagates() {
			var config = Fixtures.Config(".");
			config.Environment.Enabled = true;
			await using var cache = EmptyCache();
			using var cancelled = new CancellationTokenSource();
			var renderer = new OBBRenderer(config, cache) {
				EnvironmentSource = (_, _) => { cancelled.Cancel(); return Task.FromResult(Row(LlsdNotationTests.Fixture("murky-water.llsd"), null)); },
			};
			await Assert.CatchAsync<OperationCanceledException>(async () =>
				await renderer.ResolveEnvironmentAsync(new Region(null) { Id = Guid.NewGuid() }, cancelled.Token));
		}
	}
}
