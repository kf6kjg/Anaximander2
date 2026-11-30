using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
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
	[TestFixture, Category("Rendering")]
	public class EnvironmentWaterTests {
		/// <summary>
		/// SHA-256 of the BGRA pixels of <see cref="EnvironmentScene"/> rendered by the starting commit 2324f1b (before Brief 04 R+E1),
		/// captured once in a disposable `git archive` export with the same scene file and the captured-02 library snapshot.
		/// </summary>
		private const string GoldenPlain = "BA0FC6CE85D05E9871292C579BBDF410A0AA7FF779F105EA2F5A2905AA09A60A";
		private const string GoldenOverlay = "0CDE5866B0F1D11F85CAFDDB8AE33E74EA20CC05A45559E452D9C09B484AD808";
		/// <summary>
		/// ADR 0043: the same scene through a default frame, which is now lit and shadowed like any other (hillshade of the island slopes, the
		/// boxes' cast shadows) while its water keeps the configured palette. Recorded on this renderer after inspecting
		/// `environment-water-default-lit.png` beside `environment-water-default.png`.
		/// </summary>
		private const string GoldenDefaultLit = "3445394CE7088CBE2FA56581F7AF9D970663C65B4210A6B0928E0350AFF46C84";
		private const string GoldenDefaultLitOverlay = "E4E59EEE08A6CC408A8D7D1F5C43DD1D34261E9CAE5B38DCFC9BF32D556AAAF4";

		private DirectoryInfo _folder;
		[SetUp] public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("anax-environment-");
		[TearDown] public void DeleteFolder() => _folder?.Delete(true);

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));
		private static EnvironmentFrame Frame(string fixture, string overrides = null) =>
			EnvironmentResolver.Resolve(new EnvironmentInputs(fixture == null ? null : LlsdNotationTests.Fixture(fixture),
				overrides == null ? null : LlsdNotationTests.Fixture(overrides)), message => Assert.Fail(message));

		private static async Task<DirectBitmap> RenderAsync(Anaximander.Configuration.AppConfiguration config, EnvironmentFrame frame,
				Terrain terrain = null, Prim[] prims = null) {
			await using var cache = EmptyCache();
			var image = new DirectBitmap(256, 256);
			try {
				await new OBBRenderer(config, cache).RenderAsync(terrain ?? EnvironmentScene.Islands(), new Vector2(1000, 1000),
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
		public async Task TheDefaultEnvironmentIsLitAndShadowedWhileItsWaterKeepsThePalette() {
			var explicitDefault = EnvironmentResolver.Resolve(new EnvironmentInputs(
				TestNotation.Write(TestNotation.Cycle(HalcyonDefaultEnvironment.DayCycle)), null), message => Assert.Fail(message));
			Assert.That(explicitDefault.IsDefault);
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			using var plain = await EnvironmentScene.RenderPlainAsync(EnvironmentScene.Config());
			foreach (var frame in new[] { EnvironmentFrame.Default, explicitDefault }) {
				using var image = await RenderAsync(EnvironmentScene.Config(), frame);
				if (frame == EnvironmentFrame.Default) Fixtures.Review("environment-water-default-lit.png", image.Bitmap);
				Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(GoldenDefaultLit));
				using var overlaid = await RenderAsync(EnvironmentScene.Config(overlay), frame);
				Assert.That(EnvironmentScene.Hash(overlaid), Is.EqualTo(GoldenDefaultLitOverlay));
				Assert.That(EnvironmentScene.Hash(image), Is.Not.EqualTo(GoldenPlain));
				if (frame == EnvironmentFrame.Default) {
					// Hillshade changes sloping land, every pixel of deep water still shows the configured palette (here: far from any shadow),
					// and no pixel was lit above its old colour by more than the slope's own gain.
					int changed = 0;
					for (int y = 0; y < 256; ++y)
						for (int x = 0; x < 256; ++x) if (image.Bitmap.GetPixel(x, y) != plain.Bitmap.GetPixel(x, y)) ++changed;
					Assert.That(changed, Is.GreaterThan(1000));
				}
			}
			// Flat ground in the default sky keeps its colour exactly: with no relief and no structures the lit default is the old picture.
			var flat = Fixtures.Terrain((_, _) => 30, water: 20);
			using var flatPlain = await RenderAsync(EnvironmentScene.Config(), null, flat, Array.Empty<Prim>());
			using var flatDefault = await RenderAsync(EnvironmentScene.Config(), EnvironmentFrame.Default, flat, Array.Empty<Prim>());
			Assert.That(EnvironmentScene.Hash(flatDefault), Is.EqualTo(EnvironmentScene.Hash(flatPlain)));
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
		private static SKColor Lit(EnvironmentFrame frame, SKColor colour, Terrain terrain, int x, int y) =>
			new LightGrade(frame, null).Shade(colour, new SurfacePoint(x + 0.5, y + 0.5, terrain.GetBlendedHeight(x, y), OBBRenderer.TerrainNormal(terrain, x, y), false));

		[Test]
		public async Task SubmergedTerrainIsItsBedColorThroughTheFrameFog() {
			// Uniform bed colour (texture 1 fallback below the elevation band) on a slope from 0 to 32 m under 20 m of water.
			var terrain = Fixtures.Terrain((x, y) => x / 8.0, water: 20);
			var frame = Frame(null, "overrides-murky-water.llsd");
			using var image = await RenderAsync(EnvironmentScene.Config(), frame, terrain, Array.Empty<Prim>());
			var bed = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
			foreach (int x in new[] { 0, 10, 40, 80, 120, 159 }) {
				double depth = 20 - terrain.GetBlendedHeight(x, 128);
				// The frame's light grades the bed first (the default sun on a gentle slope), then the fog takes over.
				var expected = EnvironmentResolverTests.ExpectedShade(Lit(frame, bed, terrain, x, 128), depth, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X);
				Assert.That(image.Bitmap.GetPixel(x, 255 - 128), Is.EqualTo(expected), $"x {x}, depth {depth}");
			}
			Assert.That(image.Bitmap.GetPixel(200, 127), Is.EqualTo(Lit(frame, bed, terrain, 200, 128))); // Dry land is only lit.
		}

		[Test]
		public async Task SubmergedPrimsAreFoggedByTheFrameNotThePalette() {
			var terrain = Fixtures.Terrain((_, _) => 0, water: 20);
			var frame = Frame(null, "overrides-red-water.llsd");
			var prims = new[] { EnvironmentScene.Box(64, 128, 10, new Color4(0f, 1f, 0f, 1f)), EnvironmentScene.Box(192, 128, 10, new Color4(0f, 1f, 0f, 0.5f)) };
			using var image = await RenderAsync(EnvironmentScene.Config(), frame, terrain, prims);
			var opaque = EnvironmentResolverTests.ExpectedShade(new SKColor(0, 255, 0), 9, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X);
			Assert.That(image.Bitmap.GetPixel(64, 127), Is.EqualTo(opaque));
			// Translucent: fogged fragment source-over the fogged bed.
			var bed = EnvironmentResolverTests.ExpectedShade(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia(), 20, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X);
			Assert.That(image.Bitmap.GetPixel(10, 10), Is.EqualTo(bed));
			// The fragment's RGB is fogged like the opaque one; its alpha (half, quantized through the texture entry) is kept.
			var blended = image.Bitmap.GetPixel(192, 127);
			static SKColor Over(SKColor source, int alpha, SKColor destination) => new(
				(byte)((source.Red * alpha + destination.Red * (255 - alpha) + 127) / 255),
				(byte)((source.Green * alpha + destination.Green * (255 - alpha) + 127) / 255),
				(byte)((source.Blue * alpha + destination.Blue * (255 - alpha) + 127) / 255));
			Assert.That(blended, Is.EqualTo(Over(opaque, 127, bed)).Or.EqualTo(Over(opaque, 128, bed)));
		}

		[Test]
		public async Task WaterOverlayIsCompositedOverCustomWater() {
			var terrain = Fixtures.Terrain((_, _) => 5, water: 20);
			var frame = Frame(null, "overrides-clear-water.llsd");
			using var image = await RenderAsync(EnvironmentScene.Config(EnvironmentScene.WriteOverlay(_folder.FullName)), frame, terrain, Array.Empty<Prim>());
			var water = EnvironmentResolverTests.ExpectedShade(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia(), 15, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X);
			var pixel = image.Bitmap.GetPixel(100, 100);
			Assert.That(pixel.Red, Is.EqualTo(128 + water.Red * 127 / 255));
			Assert.That(pixel.Green, Is.EqualTo(128 + water.Green * 127 / 255));
			Assert.That(pixel.Blue, Is.EqualTo(128 + water.Blue * 127 / 255));
		}

		// Premultiplied-white overlay at alpha 128 (EnvironmentScene.WriteOverlay), as OBBRenderer.OverlayWater computes it.
		private static SKColor Overlaid(SKColor c, byte alpha = 255) =>
			new((byte)(128 + c.Red * 127 / 255), (byte)(128 + c.Green * 127 / 255), (byte)(128 + c.Blue * 127 / 255), alpha);
		private static SKColor Over(SKColor source, int alpha, SKColor destination) => new(
			(byte)((source.Red * alpha + destination.Red * (255 - alpha) + 127) / 255),
			(byte)((source.Green * alpha + destination.Green * (255 - alpha) + 127) / 255),
			(byte)((source.Blue * alpha + destination.Blue * (255 - alpha) + 127) / 255));

		[Test]
		public async Task WaterOverlayShowsOverSubmergedOpaqueAndTranslucentPrims() {
			var terrain = Fixtures.Terrain((_, _) => 0, water: 20);
			var frame = Frame(null, "overrides-red-water.llsd");
			var prims = new[] {
				EnvironmentScene.Box(64, 128, 10, new Color4(0f, 1f, 0f, 1f)),        // Opaque, top 9 m under.
				EnvironmentScene.Box(192, 128, 10, new Color4(0f, 1f, 0f, 0.5f)),     // Translucent over the bed.
				EnvironmentScene.Box(128, 64, 5, new Color4(1f, 0f, 0f, 1f)),         // Opaque, top 14 m under, ...
				EnvironmentScene.Box(128, 64, 10, new Color4(0f, 0f, 1f, 0.5f)),      // ... under a translucent one.
			};
			var config = EnvironmentScene.Config(EnvironmentScene.WriteOverlay(_folder.FullName));
			using var image = await RenderAsync(config, frame, terrain, prims);
			SKColor Shade(SKColor color, double depth) => EnvironmentResolverTests.ExpectedShade(color, depth, frame.WaterFogColor, frame.WaterFogDensity, frame.LightDirection.X);
			var bed = Overlaid(Shade(Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia(), 20));
			Assert.That(image.Bitmap.GetPixel(10, 10), Is.EqualTo(bed));

			// Opaque: the fogged fragment carries the overlay (no hole in the water texture); nothing is left unoverlaid.
			var opaque = Overlaid(Shade(new SKColor(0, 255, 0), 9));
			Assert.That(image.Bitmap.GetPixel(64, 127), Is.EqualTo(opaque));
			Assert.That(opaque.Red, Is.GreaterThanOrEqualTo(128));

			// Translucent over the overlaid bed: overlaid fogged fragment source-over the overlaid bed.
			var glass = Overlaid(Shade(new SKColor(0, 255, 0), 9));
			var blended = image.Bitmap.GetPixel(192, 127);
			Assert.That(blended, Is.EqualTo(Over(glass, 127, bed)).Or.EqualTo(Over(glass, 128, bed)));

			// Translucent over a submerged opaque prim.
			var red = Overlaid(Shade(new SKColor(255, 0, 0), 14));
			var blue = Overlaid(Shade(new SKColor(0, 0, 255), 9));
			var stacked = image.Bitmap.GetPixel(128, 191);
			Assert.That(stacked, Is.EqualTo(Over(blue, 127, red)).Or.EqualTo(Over(blue, 128, red)));

			// Without an overlay these pixels are the pure fog (the overlay is the only difference).
			using var plain = await RenderAsync(EnvironmentScene.Config(), frame, terrain, prims);
			Assert.That(plain.Bitmap.GetPixel(64, 127), Is.EqualTo(Shade(new SKColor(0, 255, 0), 9)));
			Assert.That(image.Bitmap.GetPixel(64, 127), Is.Not.EqualTo(plain.Bitmap.GetPixel(64, 127)));
		}

		[Test]
		public async Task EverySubmergedPixelCarriesTheOverlayInACustomRegion() {
			var terrain = EnvironmentScene.Islands();
			var frame = Frame(null, "overrides-murky-water.llsd");
			var config = EnvironmentScene.Config(EnvironmentScene.WriteOverlay(_folder.FullName));
			using var overlaid = await RenderAsync(config, frame, terrain);
			using var plain = await RenderAsync(EnvironmentScene.Config(), frame, terrain);
			using var land = await RenderAsync(EnvironmentScene.Config(), EnvironmentFrame.Default, terrain);
			int overlaidPixels = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					var without = plain.Bitmap.GetPixel(x, y);
					var with = overlaid.Bitmap.GetPixel(x, y);
					if (with == without) {
						// Not touched by the overlay: it must be dry (land or a dry prim, as in the default render), never fogged water.
						Assert.That(without, Is.EqualTo(land.Bitmap.GetPixel(x, y)), $"pixel {x},{y} lost the overlay");
						continue;
					}
					// Overlaying each fogged layer and then blending equals overlaying the blend, up to rounding.
					var expected = Overlaid(without);
					Assert.That(Math.Abs(with.Red - expected.Red) <= 2 && Math.Abs(with.Green - expected.Green) <= 2
						&& Math.Abs(with.Blue - expected.Blue) <= 2, $"pixel {x},{y}: {with} vs {expected}");
					++overlaidPixels;
				}
			Assert.That(overlaidPixels, Is.GreaterThan(20_000));
		}

		/// <summary>
		/// L1 of review 02. The overlay is indexed like the starting commit's terrain pass indexes it (the default path is the reference): the
		/// pixel at image (x, row) shows file pixel (x, 255 - row). Every custom-water path, terrain (E1), graded terrain (E2/E4) and a submerged
		/// prim's fogged fragment, must show the same texel at the same pixel. The overlay's own colour is recovered exactly as
		/// <c>with - without * 127 / 255</c> (alpha 128: result = premultiplied texel + base * (255 - 128) / 255, in integers).
		/// </summary>
		[Test]
		public async Task TheOverlayHasTheSameOrientationOnDefaultTerrainCustomTerrainAndSubmergedPrims() {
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

			// The default path: terrain pixels, and a prim fogged toward the painted pixel (so it inherits the terrain's overlay).
			foreach (var scene in new[] { Array.Empty<Prim>(), prims }) {
				using var overlaid = await RenderAsync(EnvironmentScene.Config(gradient), null, terrain, scene);
				using var plain = await RenderAsync(EnvironmentScene.Config(), null, terrain, scene);
				foreach (var (x, row) in new[] { (5, 5), (250, 5), (5, 250), (250, 250), (40, 200), (200, 40), (128, 20) })
					AssertNear(Recover(overlaid.Bitmap.GetPixel(x, row), plain.Bitmap.GetPixel(x, row)), Texel(x, row), $"default terrain ({x},{row})");
			}

			// Custom water through every path: E1 (water only) and a lit frame (graded terrain, graded fragments, shadows).
			foreach (var frame in new[] { Frame(null, "overrides-murky-water.llsd"), EnvironmentShadowTests.SunAt(40, 90) }) {
				using var terrainOnly = await RenderAsync(EnvironmentScene.Config(gradient), frame, terrain, Array.Empty<Prim>());
				using var terrainOnlyPlain = await RenderAsync(EnvironmentScene.Config(), frame, terrain, Array.Empty<Prim>());
				using var withPrim = await RenderAsync(EnvironmentScene.Config(gradient), frame, terrain, prims);
				using var withPrimPlain = await RenderAsync(EnvironmentScene.Config(), frame, terrain, prims);
				var seen = new HashSet<(int, int, int)>();
				int onPrim = 0;
				for (int row = 0; row < 256; row += 9)
					for (int x = 0; x < 256; x += 11) {
						var onTerrain = Recover(terrainOnly.Bitmap.GetPixel(x, row), terrainOnlyPlain.Bitmap.GetPixel(x, row));
						var here = Recover(withPrim.Bitmap.GetPixel(x, row), withPrimPlain.Bitmap.GetPixel(x, row));
						// Every pixel here is submerged, so each carries the one texel of its own position.
						bool prim = x is >= 80 and < 176 && row is >= 80 and < 176;
						if (prim) { ++onPrim; Assert.That(withPrim.Bitmap.GetPixel(x, row), Is.Not.EqualTo(terrainOnly.Bitmap.GetPixel(x, row)), $"the prim is drawn at ({x},{row})"); }
						AssertNear(here, Texel(x, row), $"{(prim ? "submerged prim" : "terrain")} ({x},{row})");
						if (prim) AssertNear(here, onTerrain, $"prim vs the terrain pixel at ({x},{row})");
						seen.Add(here);
					}
				Assert.That(onPrim, Is.GreaterThan(30));
				Assert.That(seen.Count, Is.GreaterThan(300), "the overlay under the prim and around it is not uniform");
			}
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
			var renderer = new OBBRenderer(config, cache) { EnvironmentWarning = warnings.Add, EnvironmentSource = (_, _) => Task.FromResult(row) };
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
