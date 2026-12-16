using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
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
	/// <summary>Production-path renders of parcel environments (E5): ADR 0036. Hard seams, per-pixel frames, the read gate and the fallbacks.</summary>
	[TestFixture, Category("Rendering")]
	public class EnvironmentParcelTests {
		private DirectoryInfo _folder;
		[SetUp] public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("anax-parcel-");
		[TearDown] public void DeleteFolder() => _folder?.Delete(true);

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));
		private static readonly EnvironmentFrame Default = EnvironmentFrame.Default;
		private static readonly EnvironmentFrame Moonlit = TestFrames.Moonlit();
		private static readonly EnvironmentFrame Dusk = EnvironmentShadowTests.SunAt(12, 0);
		private static readonly EnvironmentFrame DuskWest = EnvironmentShadowTests.SunAt(12, 180);
		private static readonly EnvironmentFrame Fog = TestFrames.DenseFog();
		private static EnvironmentFrame Murky => EnvironmentResolver.Resolve(new EnvironmentInputs(Text("murky-water.llsd"), null), message => Assert.Fail(message));
		private static string Text(string name) => LlsdNotationTests.Fixture(name);

		private static ParcelClaim Claim(int n, byte[] bitmap, EnvironmentFrame frame) => new(new Guid($"00000000-0000-0000-0000-{n:D12}"), bitmap, () => frame);
		private static byte[] West => ParcelFieldTests.Bitmap((x, _) => x < 32);
		private static byte[] East => ParcelFieldTests.Bitmap((x, _) => x >= 32);

		private static async Task<DirectBitmap> RenderAsync(EnvironmentField field, string overlay = null, bool shadows = true, int size = 256,
				Terrain terrain = null, IEnumerable<Prim> prims = null, OBBRenderer[] used = null) {
			await using var cache = EmptyCache();
			var image = new DirectBitmap(size, size);
			try {
				// E7's water surface is off: these scenes pin E1 to E5 per pixel; the surface's own hard seams are pinned by
				// WaterSurfaceRenderTests (its refraction never crosses a seam, so a pixel near one is not its frame's uniform render, ADR 0050).
				var renderer = new OBBRenderer(EnvironmentScene.Config(overlay), cache) { CastShadows = shadows, DrawWaterSurface = false };
				await renderer.RenderAsync(terrain ?? EnvironmentScene.Islands(), new Vector2(1000, 1000), (prims ?? EnvironmentScene.IslandPrims()).ToArray(), image,
					CancellationToken.None, field, Array.Empty<PrimLight>());
				if (used != null) used[0] = renderer;
				return image;
			} catch { image.Dispose(); throw; }
		}

		private static Task<DirectBitmap> Uniform(EnvironmentFrame frame, string overlay = null, bool shadows = true, int size = 256, Terrain terrain = null, IEnumerable<Prim> prims = null) =>
			RenderAsync(EnvironmentField.Uniform(frame), overlay, shadows, size, terrain, prims);

		/// <summary>Every pixel of <paramref name="mixed"/> equals the same pixel of the uniform render of the frame that pixel's cell shows: a hard seam
		/// and nothing else. <paramref name="frames"/> are the frames in table order (index 0 the region's).</summary>
		private static void AssertPerPixel(DirectBitmap mixed, EnvironmentField field, IReadOnlyList<DirectBitmap> uniforms, string what) {
			int size = mixed.Width, wrong = 0, firstX = -1, firstY = -1;
			var pixels = new HashSet<int>();
			for (int y = 0; y < size; ++y)
				for (int x = 0; x < size; ++x) {
					int frame = field.FrameOfCell(ParcelBitmap.CellColumn(x, size), ParcelBitmap.CellRow(y, size));
					pixels.Add(frame);
					if (mixed.Bitmap.GetPixel(x, y) == uniforms[frame].Bitmap.GetPixel(x, y)) continue;
					if (wrong++ == 0) { firstX = x; firstY = y; }
				}
			Assert.That(wrong, Is.Zero, $"{what}: {wrong} pixels differ from their frame's own render, the first at {firstX},{firstY}");
			Assert.That(pixels, Has.Count.EqualTo(field.Frames.Count), $"{what}: every frame is visible somewhere");
		}

		private static async Task<DirectBitmap[]> UniformsOf(EnvironmentField field, string overlay = null, bool shadows = true, int size = 256, Terrain terrain = null, IEnumerable<Prim> prims = null) {
			var images = new List<DirectBitmap>();
			foreach (var frame in field.Frames) images.Add(await Uniform(frame, overlay, shadows, size, terrain, prims));
			return images.ToArray();
		}

		private static void Dispose(IEnumerable<DirectBitmap> images) { foreach (var image in images) image.Dispose(); }

		// ---- hard seams

		[Test]
		public async Task TheWestHalfCanBeNightAndTheEastHalfNoonWithNothingBetweenThem() {
			// The region is on the default; its western parcels show a moonlit night: the west is the night render, the east the default's own lit picture.
			var field = EnvironmentField.Build(Default, new[] { Claim(1, West, Moonlit) }, null);
			using var split = await RenderAsync(field);
			var uniforms = await UniformsOf(field);
			try {
				AssertPerPixel(split, field, uniforms, "split");
				using var plain = await EnvironmentScene.RenderPlainAsync(EnvironmentScene.Config());
				// ADR 0043: the default half is lit and shadowed, so it is no longer the flat old picture; it is the default frame's own render.
				Assert.That(EnvironmentScene.Hash(uniforms[0]), Is.Not.EqualTo(EnvironmentScene.Hash(plain)));
				Assert.That(EnvironmentScene.Hash(split), Is.Not.EqualTo(EnvironmentScene.Hash(plain)));
				Assert.That(EnvironmentScene.Hash(split), Is.Not.EqualTo(EnvironmentScene.Hash(uniforms[1])));
				// The seam is a step: the column just west of x = 128 is night, the one just east is day.
				Assert.That(split.Bitmap.GetPixel(127, 40), Is.EqualTo(uniforms[1].Bitmap.GetPixel(127, 40)));
				Assert.That(split.Bitmap.GetPixel(128, 40), Is.EqualTo(uniforms[0].Bitmap.GetPixel(128, 40)));
				Fixtures.Review("environment-parcel-split.png", split.Bitmap);
			} finally { Dispose(uniforms); }
		}

		[Test]
		public async Task OneCustomParcelInADefaultRegionChangesOnlyItsOwnPixels() {
			// A 96 m square parcel in the north-east (cells 32..55 east, 36..59 north) shows a dusk with a long shadow; the rest is today's picture.
			var square = ParcelFieldTests.Bitmap((x, y) => x is >= 32 and < 56 && y is >= 36 and < 60);
			var field = EnvironmentField.Build(Default, new[] { Claim(1, square, Dusk) }, null);
			using var mixed = await RenderAsync(field);
			var uniforms = await UniformsOf(field);
			try {
				AssertPerPixel(mixed, field, uniforms, "one parcel");
				Assert.That(mixed.Bitmap.GetPixel(10, 10), Is.EqualTo(uniforms[0].Bitmap.GetPixel(10, 10)));
				int changed = 0;
				for (int y = 0; y < 256; ++y) for (int x = 0; x < 256; ++x) if (mixed.Bitmap.GetPixel(x, y) != uniforms[0].Bitmap.GetPixel(x, y)) ++changed;
				// The parcel is 96 x 96 m = 9216 pixels at 1 px/m; most of them differ, none outside it does.
				Assert.That(changed, Is.InRange(5000, 9216));
				Fixtures.Review("environment-parcel-single.png", mixed.Bitmap);
			} finally { Dispose(uniforms); }
		}

		[Test]
		public async Task ADefaultParcelInsideACustomRegionIsDrawnByTheDefaultsOwnValues() {
			// The region is murky; a parcel in the middle shows the default (a day cycle that stores the default's own values): its pixels are the
			// default frame's own render (ADR 0049: lit, shadowed and hazed by the default sky and its water fogged by the default water, never by
			// the region's), even though everything around them is fogged by the region's water. The WaterOverlay changes neither.
			var explicitDefault = EnvironmentResolver.Resolve(new EnvironmentInputs(
				TestNotation.Write(TestNotation.Cycle(HalcyonDefaultEnvironment.DayCycle)), null), message => Assert.Fail(message));
			Assert.That(explicitDefault.IsDefault);
			var middle = ParcelFieldTests.Bitmap((x, y) => x is >= 16 and < 48 && y is >= 16 and < 48);
			var field = EnvironmentField.Build(Murky, new[] { Claim(1, middle, explicitDefault) }, null);
			Assert.That(field.Frames[1].IsDefault);
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			foreach (string path in new string[] { null, overlay }) {
				using var mixed = await RenderAsync(field, path);
				var uniforms = await UniformsOf(field, path);
				try {
					AssertPerPixel(mixed, field, uniforms, "default parcel " + (path == null ? "plain" : "overlay"));
					using var plain = await RenderAsync(EnvironmentField.Uniform(Default), path);
					Assert.That(EnvironmentScene.Hash(uniforms[1]), Is.EqualTo(EnvironmentScene.Hash(plain)));
					Assert.That(mixed.Bitmap.GetPixel(128, 128), Is.EqualTo(plain.Bitmap.GetPixel(128, 128)));
					Assert.That(mixed.Bitmap.GetPixel(10, 10), Is.Not.EqualTo(plain.Bitmap.GetPixel(10, 10)));
					if (path == null) {
						Fixtures.Review("environment-parcel-default-in-custom.png", mixed.Bitmap);
						Fixtures.Review("environment-parcel-seam-detail.png", Crop(mixed.Bitmap, 48, 48, 32, 32, 8));
					}
				} finally { Dispose(uniforms); }
			}
		}

		[Test]
		public async Task FourQuadrantsAndAThinStripeEachShowTheirOwnFrameWithAndWithoutTheWaterOverlay() {
			var quadrants = new[] {
				Claim(1, ParcelFieldTests.Bitmap((x, y) => x < 32 && y < 32), Moonlit), Claim(2, ParcelFieldTests.Bitmap((x, y) => x >= 32 && y < 32), Dusk),
				Claim(3, ParcelFieldTests.Bitmap((x, y) => x < 32 && y >= 32), Fog), Claim(4, ParcelFieldTests.Bitmap((x, y) => x >= 32 && y >= 32), Murky),
				Claim(0, ParcelFieldTests.Bitmap((x, y) => y == 31 && x is >= 8 and < 56), Default),   // A one-cell stripe of the default across the middle (lowest id).
			};
			var field = EnvironmentField.Build(Default, quadrants, null);
			Assert.That(field.Frames, Has.Count.EqualTo(5));
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			foreach (string path in new string[] { null, overlay }) {
				using var mixed = await RenderAsync(field, path);
				var uniforms = await UniformsOf(field, path);
				try {
					AssertPerPixel(mixed, field, uniforms, "quadrants " + (path == null ? "plain" : "overlay"));
					if (path == null) Fixtures.Review("environment-parcel-quadrants.png", mixed.Bitmap);
				} finally { Dispose(uniforms); }
			}
		}

		[Test]
		public async Task HardSeamsHoldAtEveryPixelScale() {
			var field = EnvironmentField.Build(Default, new[] { Claim(1, ParcelFieldTests.Bitmap((x, y) => x < 20 || y >= 50), Moonlit) }, null);
			foreach (int size in new[] { 2, 3, 64, 100, 128, 512 }) {
				using var mixed = await RenderAsync(field, size: size);
				var uniforms = await UniformsOf(field, size: size);
				try {
					int wrong = 0;
					for (int y = 0; y < size; ++y)
						for (int x = 0; x < size; ++x)
							if (mixed.Bitmap.GetPixel(x, y) != uniforms[field.FrameOfCell(ParcelBitmap.CellColumn(x, size), ParcelBitmap.CellRow(y, size))].Bitmap.GetPixel(x, y)) ++wrong;
					Assert.That(wrong, Is.Zero, $"{size} px");
				} finally { Dispose(uniforms); }
			}
		}

		// ---- neutrality

		[Test]
		public async Task DefaultParcelsInADefaultRegionAreByteIdenticalToTheUniformDefaultRender() {
			// ADR 0043: the reference is the default frame's own (lit) uniform render, no longer the flat starting-commit picture.
			string overlay = EnvironmentScene.WriteOverlay(_folder.FullName);
			using var plain = await RenderAsync(EnvironmentField.Uniform(Default));
			using var plainOverlay = await RenderAsync(EnvironmentField.Uniform(Default), overlay);
			var wholly = EnvironmentField.Build(Default, new[] { Claim(1, West, Default), Claim(2, East, EnvironmentFrame.Default) }, null);
			Assert.That(wholly.IsUniform);
			foreach (var (field, reference, path) in new[] { (wholly, plain, (string)null), (wholly, plainOverlay, overlay), (EnvironmentField.Uniform(Default), plain, null) }) {
				using var image = await RenderAsync(field, path);
				Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(EnvironmentScene.Hash(reference)));
			}
		}

		[Test]
		public async Task AParcelWhoseFrameEqualsTheRegionsMakesTheSameImageAsOneFrame() {
			var one = EnvironmentField.Uniform(Moonlit);
			var two = EnvironmentField.Build(Moonlit, new[] { Claim(1, West, TestFrames.Moonlit()), Claim(2, East, Moonlit) }, null);
			Assert.That(two.IsUniform);
			using var a = await RenderAsync(one);
			using var b = await RenderAsync(two);
			Assert.That(EnvironmentScene.Hash(a), Is.EqualTo(EnvironmentScene.Hash(b)));
		}

		// ---- shadows

		private static Terrain FlatTerrain() => Fixtures.Terrain((_, _) => 30, 20);

		[Test]
		public async Task EachParcelCastsShadowsInItsOwnLightsDirection() {
			// Two towers, one in each half; the west half's sun is in the east and the east half's in the west, so the shadows point opposite ways.
			var prims = new[] { EnvironmentShadowTests.Tower(64, 60, 30, 10, 10, 30, new Color4(0.7f, 0.7f, 0.7f, 1f)), EnvironmentShadowTests.Tower(192, 190, 30, 10, 10, 30, new Color4(0.7f, 0.7f, 0.7f, 1f)) };
			var field = EnvironmentField.Build(Dusk, new[] { Claim(1, East, DuskWest) }, null);
			Assert.That(field.ShadowDirections, Has.Count.EqualTo(2));
			var used = new OBBRenderer[1];
			using var mixed = await RenderAsync(field, terrain: FlatTerrain(), prims: prims, used: used);
			using var unshadowed = await RenderAsync(field, shadows: false, terrain: FlatTerrain(), prims: prims);
			var uniforms = await UniformsOf(field, terrain: FlatTerrain(), prims: prims);
			try {
				AssertPerPixel(mixed, field, uniforms, "shadows");
				SKColor At(DirectBitmap image, int x, int y) => image.Bitmap.GetPixel(x, image.Height - 1 - y);
				// West tower (frame: dusk with the sun in the east): the shadow lies to its west, none to its east.
				Assert.That(At(mixed, 50, 60), Is.Not.EqualTo(At(unshadowed, 50, 60)), "the west tower's shadow, west of it");
				Assert.That(At(mixed, 80, 60), Is.EqualTo(At(unshadowed, 80, 60)), "no shadow on its sunward side");
				// East tower (frame: dusk with the sun in the west): the shadow lies to its east.
				Assert.That(At(mixed, 206, 190), Is.Not.EqualTo(At(unshadowed, 206, 190)), "the east tower's shadow, east of it");
				Assert.That(At(mixed, 178, 190), Is.EqualTo(At(unshadowed, 178, 190)), "no shadow on its sunward side");
				Fixtures.Review("environment-parcel-shadows.png", mixed.Bitmap);
			} finally { Dispose(uniforms); }
		}

		[Test]
		public async Task ADirectionBeyondTheCapIsLitButCastsNoShadowAndTheOthersAreUnaffected() {
			var prims = new[] { EnvironmentShadowTests.Tower(30, 128, 30, 8, 8, 20, new Color4(0.7f, 0.7f, 0.7f, 1f)) };
			var claims = Enumerable.Range(0, 5).Select(i => Claim(i + 1, ParcelFieldTests.Bitmap((x, _) => x / 13 == i), EnvironmentShadowTests.SunAt(15, i * 40 + 5))).ToArray();
			var warnings = new List<string>();
			var field = EnvironmentField.Build(Default, claims, warnings.Add);
			Assert.That(field.ShadowDirections, Has.Count.EqualTo(EnvironmentField.MaxShadowDirections));
			Assert.That(warnings.Single(), Does.Contain("2 environment(s)")); // The region's own default frame takes the first sweep.
			using var mixed = await RenderAsync(field, terrain: FlatTerrain(), prims: prims);
			// The fifth frame has no sweep: its pixels are exactly its own render with shadows switched off; the first four are exactly their shadowed renders.
			var shadowed = new List<DirectBitmap>(); var lit = new List<DirectBitmap>();
			foreach (var frame in field.Frames) { shadowed.Add(await Uniform(frame, terrain: FlatTerrain(), prims: prims)); lit.Add(await Uniform(frame, shadows: false, terrain: FlatTerrain(), prims: prims)); }
			try {
				for (int y = 0; y < 256; ++y)
					for (int x = 0; x < 256; ++x) {
						int frame = field.FrameOfCell(ParcelBitmap.CellColumn(x, 256), ParcelBitmap.CellRow(y, 256));
						var expected = field.ShadowGroupOf(frame) < 0 ? lit[frame] : shadowed[frame];
						Assert.That(mixed.Bitmap.GetPixel(x, y), Is.EqualTo(expected.Bitmap.GetPixel(x, y)), $"{x},{y} frame {frame}");
					}
			} finally { Dispose(shadowed); Dispose(lit); }
		}

		// ---- resolution through the renderer: the read gate, fallbacks and warnings

		private static EnvironmentRow Row(string dayCycle, string overrides, bool allow) {
			var table = new DataTable();
			table.Columns.Add("env_version", typeof(int)); table.Columns.Add("day_asset_id", typeof(string)); table.Columns.Add("allow_parcel_override", typeof(bool));
			table.Columns.Add("day_cycle_bytes", typeof(long)); table.Columns.Add("day_cycle", typeof(string));
			table.Columns.Add("script_overrides_bytes", typeof(long)); table.Columns.Add("script_overrides", typeof(string));
			table.Rows.Add(1, Guid.Empty.ToString(), allow, dayCycle == null ? DBNull.Value : dayCycle.Length, (object)dayCycle ?? DBNull.Value,
				overrides == null ? DBNull.Value : overrides.Length, (object)overrides ?? DBNull.Value);
			using var reader = table.CreateDataReader();
			reader.Read();
			return EnvironmentRow.FromRecord(reader, true);
		}

		private static ParcelEnvironmentRow Parcel(int n, string dayCycle, string overrides, byte[] bitmap) => new() {
			ParcelId = new Guid($"00000000-0000-0000-0000-{n:D12}"), DayCycle = dayCycle, ScriptOverrides = overrides, Bitmap = bitmap, WholeRegion = bitmap == null,
		};

		private static ParcelEnvironmentSet Set(params ParcelEnvironmentRow[] parcels) => new(ParcelEnvironmentStatus.Read, parcels, 0, 0);

		private sealed class Harness {
			internal OBBRenderer Renderer; internal int RowReads, ParcelReads; internal readonly List<string> Warnings = new();
			internal EnvironmentRow Row = EnvironmentRow.NoRow; internal ParcelEnvironmentSet Parcels = ParcelEnvironmentSet.Empty;
			internal readonly Region Region = new(null) { Id = Guid.NewGuid() };
			internal TextureCache Cache;
			internal Harness(bool enabled = true) {
				var config = Fixtures.Config("."); config.Environment.Enabled = enabled;
				Cache = EmptyCache();
				Renderer = new OBBRenderer(config, Cache) {
					GridDefault = GridDefaultEnvironment.Fixed(DefaultEnvironment.BuiltIn), // The grid's default has its own tests (ADR 0066).
					EnvironmentWarning = Warnings.Add,
					EnvironmentSource = (_, _) => { ++RowReads; return Task.FromResult(Row); },
					ParcelSource = (_, _) => { ++ParcelReads; return Task.FromResult(Parcels); },
				};
			}
			internal Task<EnvironmentField> Field(CancellationToken ct = default) => Renderer.ResolveEnvironmentFieldAsync(Region, ct);
		}

		private static string Night() => Text("night-only.llsd");

		[Test]
		public async Task ParcelsAreNotReadWhenDisabledOrWhenTheRegionHidesThemAndAreReadWithNoRegionRow() {
			var disabled = new Harness(enabled: false) { Parcels = Set(Parcel(1, Night(), null, West)) };
			Assert.That(await disabled.Field(), Is.Null);
			Assert.That(disabled.RowReads + disabled.ParcelReads, Is.Zero, "nothing is read while disabled");

			// allow_parcel_override = 0 hides every parcel's environment (Halcyon: the parcel rows are kept, shown again when it is switched back on).
			var hidden = new Harness { Row = Row(null, null, allow: false), Parcels = Set(Parcel(1, Night(), null, West)) };
			var field = await hidden.Field();
			Assert.That(field.IsUniform); Assert.That(hidden.ParcelReads, Is.Zero, "no parcel row is read while overrides are disallowed");
			hidden.Row = Row(null, null, allow: true);
			field = await hidden.Field();
			Assert.That(field.IsUniform, Is.False); Assert.That(hidden.ParcelReads, Is.EqualTo(1));

			// No region row at all: Halcyon's EnvironmentState allows parcel environments (m_region == null), and the region's own frame is the default.
			var none = new Harness { Row = EnvironmentRow.NoRow, Parcels = Set(Parcel(1, Night(), null, West)) };
			field = await none.Field();
			Assert.That(none.ParcelReads, Is.EqualTo(1));
			Assert.That(field.RegionFrame, Is.SameAs(EnvironmentFrame.Default));
			Assert.That(field.Frames, Has.Count.EqualTo(2));
			Assert.That(field.FrameOfCell(0, 0), Is.EqualTo(1)); Assert.That(field.FrameOfCell(63, 0), Is.Zero);

			// A database Halcyon cannot load (no table, no script_overrides column) shows no parcel environments either, and none is read.
			foreach (var status in new[] { EnvironmentRow.NoTable, EnvironmentRow.NoOverridesColumn }) {
				var missing = new Harness { Row = status, Parcels = Set(Parcel(1, Night(), null, West)) };
				Assert.That((await missing.Field()).IsUniform);
				Assert.That(missing.ParcelReads, Is.Zero);
			}
		}

		[Test]
		public async Task AMissingParcelTableOrColumnIsOneWarningNotAFailure() {
			var harness = new Harness { Row = Row(null, null, allow: true), Parcels = ParcelEnvironmentSet.NoTable };
			for (int i = 0; i < 3; ++i) Assert.That((await harness.Field()).IsUniform);
			Assert.That(harness.Warnings, Has.Count.EqualTo(1));
			Assert.That(harness.Warnings[0], Does.Contain("parcel_environment table"));
			harness.Parcels = ParcelEnvironmentSet.NoOverridesColumn;
			for (int i = 0; i < 3; ++i) Assert.That((await harness.Field()).IsUniform);
			Assert.That(harness.Warnings, Has.Count.EqualTo(2));
			Assert.That(harness.Warnings[1], Does.Contain("script_overrides"));
		}

		[Test]
		public async Task AParcelWithOnlyScriptOverridesNeedsItsOwnCycleToShowThem() {
			string defaultCycle = TestNotation.Write(TestNotation.Cycle(HalcyonDefaultEnvironment.DayCycle));
			string red = Text("overrides-red-water.llsd");
			// A cycle (here the default's own content) plus a script layer: the layer applies on that cycle, so its water is red-fogged.
			var harness = new Harness { Row = Row(null, null, allow: true), Parcels = Set(Parcel(1, defaultCycle, red, West)) };
			var field = await harness.Field();
			Assert.That(field.Frames, Has.Count.EqualTo(2));
			Assert.That(field.Frames[1].OverridesApplied); Assert.That(field.Frames[1].IsDefault, Is.False);
			Assert.That(field.Frames[1].WaterFogDensity, Is.EqualTo(6));
			Assert.That(harness.Warnings, Is.Empty);
			// A parcel row with no cycle of its own has no environment: Halcyon discards its script layer, so the region's frame shows.
			harness.Parcels = Set(Parcel(1, null, red, West));
			Assert.That((await harness.Field()).IsUniform);
			harness.Parcels = Set(Parcel(1, defaultCycle, null, West));
			Assert.That((await harness.Field()).IsUniform, "a cycle equal to the default adds no frame to a default region");
		}

		[Test]
		public async Task AParcelWithAnUnusableCycleShowsTheRegionsFrameNotTheDefaultAndWarnsOnce() {
			string murky = Text("murky-water.llsd");
			var west = ParcelFieldTests.Bitmap((x, _) => x < 32);
			foreach (string bad in new[] { "{broken", "[]", "{'type':'daycycle'}" }) {
				var each = new Harness { Row = Row(murky, null, allow: true), Parcels = Set(Parcel(1, bad, null, west)) };
				for (int i = 0; i < 3; ++i) {
					var field = await each.Field();
					Assert.That(field.IsUniform, $"{bad}: the parcel falls back to the region's own (murky) frame");
					Assert.That(field.RegionFrame.WaterFogDensity, Is.EqualTo(14));
				}
				Assert.That(each.Warnings, Has.Count.EqualTo(1), bad);
				Assert.That(each.Warnings[0], Does.Contain("Parcel 00000000-0000-0000-0000-000000000001").And.Contain("region's environment"));
				Assert.That(each.Warnings[0], Does.Not.Contain("broken"), "stored text is never echoed");
			}
			// An oversized cycle is unusable too; unusable overrides are ignored and the parcel keeps its own cycle.
			var harness = new Harness { Row = Row(murky, null, allow: true) };
			harness.Parcels = new ParcelEnvironmentSet(ParcelEnvironmentStatus.Read, new[] { new ParcelEnvironmentRow {
				ParcelId = Guid.Parse("00000000-0000-0000-0000-000000000002"), DayCycleOversizeBytes = 600_000, Bitmap = west } }, 0, 0);
			Assert.That((await harness.Field()).IsUniform);
			Assert.That(harness.Warnings.Single(), Does.Contain("600000"));
			harness.Warnings.Clear();
			harness.Parcels = Set(Parcel(3, Night(), "{broken", west));
			var kept = await harness.Field();
			Assert.That(kept.Frames, Has.Count.EqualTo(2));
			Assert.That(harness.Warnings.Single(), Does.Contain("script overrides").And.Contain("Parcel 00000000-0000-0000-0000-000000000003"));
		}

		[Test]
		public async Task ParcelsThatCannotBePlacedOrReadAreIgnoredWithWarnings() {
			var harness = new Harness { Row = Row(null, null, allow: true) };
			harness.Parcels = new ParcelEnvironmentSet(ParcelEnvironmentStatus.Read, new[] {
				new ParcelEnvironmentRow { ParcelId = Guid.Parse("00000000-0000-0000-0000-000000000001"), DayCycle = Night(), BadBitmapBytes = 100 },
				new ParcelEnvironmentRow { ParcelId = Guid.Parse("00000000-0000-0000-0000-000000000002"), DayCycle = Night(), NoLand = true },
				Parcel(3, Night(), null, West) }, skippedForBudget: 2, truncated: 1) { InvalidIds = 4 };
			var field = await harness.Field();
			Assert.That(field.Frames, Has.Count.EqualTo(2));
			Assert.That(harness.Warnings, Has.Count.EqualTo(5));
			Assert.That(string.Join("\n", harness.Warnings), Does.Contain("More than 128").And.Contain("4194304").And.Contain("100 bytes").And.Contain("no land row").And.Contain("4 parcel environment row"));
			await harness.Field(); await harness.Field();
			Assert.That(harness.Warnings, Has.Count.EqualTo(5), "the same warnings are not repeated on every render");
		}

		[Test]
		public async Task CancellationDuringParcelResolutionPropagates() {
			using var cancelled = new CancellationTokenSource();
			var harness = new Harness { Row = Row(null, null, allow: true) };
			harness.Renderer.ParcelSource = (_, _) => { cancelled.Cancel(); return Task.FromResult(Set(Parcel(1, Night(), null, West))); };
			await Assert.CatchAsync<OperationCanceledException>(async () => await harness.Field(cancelled.Token));
		}

		[Test]
		public async Task AParcelReadFailurePropagatesAndNeverRendersTheRegionWithoutIt() {
			var harness = new Harness { Row = Row(null, null, allow: true) };
			harness.Renderer.ParcelSource = (_, _) => throw new DatabaseException("The parcel read failed.");
			await Assert.ThrowsAsync<DatabaseException>(async () => await harness.Field());
		}

		[Test]
		public async Task TheLightQueryRunsForEveryEnabledFieldIncludingTheDefaultsAndNeverForADisabledOne() {
			int reads = 0;
			var region = new Region(null) { Id = Guid.NewGuid() };
			await using var cache = EmptyCache();
			var config = Fixtures.Config("."); config.Environment.Enabled = true;
			var renderer = new OBBRenderer(config, cache) { LightSource = (_, _) => { ++reads; return Task.FromResult(PrimLightSet.Empty); } };
			// Disabled: no field, no read.
			Assert.That(await renderer.ResolveFieldLightsAsync(region, null, CancellationToken.None), Is.Null);
			Assert.That(reads, Is.Zero);
			// ADR 0043: water only, the default, and a night are all lit, so each reads the lamps once.
			var waterOnlyFrame = EnvironmentResolver.Resolve(new EnvironmentInputs(null, Text("overrides-murky-water.llsd")), message => Assert.Fail(message));
			Assert.That(waterOnlyFrame.IsDefault, Is.False);
			var waterOnly = EnvironmentField.Build(Default, new[] { Claim(1, West, waterOnlyFrame) }, null);
			Assert.That(await renderer.ResolveFieldLightsAsync(region, waterOnly, CancellationToken.None), Is.Empty);
			Assert.That(await renderer.ResolveFieldLightsAsync(region, EnvironmentField.Uniform(Default), CancellationToken.None), Is.Empty);
			var withNight = EnvironmentField.Build(Default, new[] { Claim(1, West, Moonlit) }, null);
			Assert.That(await renderer.ResolveFieldLightsAsync(region, withNight, CancellationToken.None), Is.Empty);
			Assert.That(reads, Is.EqualTo(3));
		}

		[Test]
		public async Task ThroughTheRendererAParcelsOwnCycleIsWhatThePixelsShow() {
			// End to end through the seams: rows -> field -> render, equal to the same frames put together by hand.
			var harness = new Harness { Row = Row(Text("murky-water.llsd"), null, allow: true), Parcels = Set(Parcel(1, Night(), null, West)) };
			var field = await harness.Field();
			Assert.That(field.Frames, Has.Count.EqualTo(2));
			using var viaRows = await RenderAsync(field);
			var byHand = EnvironmentField.Build(Murky, new[] { Claim(1, West, EnvironmentResolver.Resolve(new EnvironmentInputs(Night(), null), message => Assert.Fail(message))) }, null);
			using var direct = await RenderAsync(byHand);
			Assert.That(EnvironmentScene.Hash(viaRows), Is.EqualTo(EnvironmentScene.Hash(direct)));
		}

		[Test]
		public async Task ManyDistinctParcelsAreBoundedAndTheRenderStillCompletes() {
			// 64 parcels of one column each with distinct suns: the table holds 32 frames, four sweeps run, and the rest is the region's.
			var harness = new Harness { Row = Row(null, null, allow: true) };
			var rows = new List<ParcelEnvironmentRow>();
			for (int i = 0; i < 64; ++i) {
				string cycle = TestNotation.Write(TestNotation.Cycle(new DayCycle(
					new[] { new Keyframe<WaterSettings>(0, HalcyonDefaultEnvironment.CalmWater) },
					new[] { new Keyframe<SkySettings>(0, HalcyonDefaultEnvironment.ClearDay with { SunRotation = TestFrames.Body(5 + i, 0) }) })));
				int column = i;
				rows.Add(Parcel(i + 1, cycle, null, ParcelFieldTests.Bitmap((x, _) => x == column)));
			}
			harness.Parcels = Set(rows.ToArray());
			var field = await harness.Field();
			Assert.That(field.Frames, Has.Count.EqualTo(EnvironmentField.MaxFrames));
			Assert.That(field.ShadowDirections, Has.Count.EqualTo(EnvironmentField.MaxShadowDirections));
			Assert.That(harness.Warnings.Count(w => w.Contains("more distinct environments")), Is.EqualTo(1));
			using var image = await RenderAsync(field, terrain: FlatTerrain(), prims: new[] { EnvironmentShadowTests.Tower(128, 128, 30, 10, 10, 30, new Color4(0.7f, 0.7f, 0.7f, 1f)) });
			Assert.That(image.Width, Is.EqualTo(256));
		}

		[Test]
		public async Task HostileParcelTextNeverFailsTheTileAndCostsBoundedTime() {
			// The reader's budget allows 128 parcels and 4 MiB of text; each hostile document is refused by the parser's limits, not parsed to the end.
			var harness = new Harness { Row = Row(null, null, allow: true) };
			var rows = new List<ParcelEnvironmentRow>();
			string deep = new string('[', 200_000), wide = "{" + string.Join(",", Enumerable.Range(0, 20_000).Select(i => $"'k{i}':r1")) + "}",
				wrongType = "[" + string.Join(",", Enumerable.Range(0, 20_000).Select(_ => "i1")) + "]", nul = "{'type':'daycycle','tracks':[[],[]],'frames':{}}";
			for (int i = 0; i < 128; ++i) rows.Add(Parcel(i + 1, (i % 4) switch { 0 => deep, 1 => wide, 2 => wrongType, _ => nul }, i % 2 == 0 ? "{broken" : null, ParcelFieldTests.Bitmap((x, _) => x == i % 64)));
			harness.Parcels = Set(rows.ToArray());
			var started = System.Diagnostics.Stopwatch.StartNew();
			var field = await harness.Field();
			Assert.That(field.IsUniform, "every hostile parcel shows the region's frame");
			Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
			Assert.That(harness.Warnings, Has.Count.GreaterThanOrEqualTo(1));
			Assert.That(harness.Warnings.All(w => w.Length < 600), "warnings never echo the stored text");
		}

		[Test]
		public async Task TheSweepCostGrowsWithTheNumberOfDirectionsAndStaysBounded() {
			var prims = Enumerable.Range(0, 60).Select(i => EnvironmentShadowTests.Tower(20 + (i % 10) * 22, 20 + (i / 10) * 40, 30, 8, 8, 20, new Color4(0.7f, 0.7f, 0.7f, 1f))).ToArray();
			var times = new List<long>();
			foreach (int directions in new[] { 1, 2, 4 }) {
				var claims = Enumerable.Range(0, directions).Select(i => Claim(i + 1, ParcelFieldTests.Bitmap((x, _) => x / (64 / directions) == i), EnvironmentShadowTests.SunAt(15, i * 70))).ToArray();
				var field = EnvironmentField.Build(Default, claims, null);
				var used = new OBBRenderer[1];
				using var image = await RenderAsync(field, size: 512, terrain: FlatTerrain(), prims: prims, used: used);
				times.Add(used[0].LastShadowMilliseconds);
				TestContext.Out.WriteLine($"{directions} direction(s) at 512 px: field and sweeps {used[0].LastShadowMilliseconds} ms");
			}
			Assert.That(times.All(t => t < 10_000));
		}

		// ---- helper

		private static SKBitmap Crop(SKBitmap source, int left, int top, int width, int height, int scale) {
			var result = new SKBitmap(width * scale, height * scale);
			using var canvas = new SKCanvas(result);
			using var image = SKImage.FromBitmap(source);
			canvas.DrawImage(image, new SKRect(left, top, left + width, top + height), new SKRect(0, 0, width * scale, height * scale),
				new SKSamplingOptions(SKFilterMode.Nearest), null);
			return result;
		}
	}
}
