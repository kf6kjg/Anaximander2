using System;
using System.Collections.Generic;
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
	/// <summary>
	/// E7 renders (ADR 0050) on the production path, synthetic scenes and a synthetic normal map only (<see cref="WaterTestMaps"/>): the default
	/// water's wavelets, the missing-map case, hard seams, continuity across a region edge and byte-identical re-renders. Nothing here was compared with
	/// a viewer.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class WaterSurfaceRenderTests {
		/// <summary>The default environment over <see cref="EnvironmentScene"/> with the synthetic map, recorded after inspecting
		/// `water-surface-default.png` beside `water-surface-default-e1.png` (the same render without the surface, E1 alone);
		/// re-recorded by ADR 0065 (the viewer's terrain composition on land and bed) after inspecting both again.</summary>
		private const string GoldenDefault = "64DC3C722C578CC1187373385AEAD2F375800CF22383A3E279B8865072BA2FA2";
		/// <summary>The murky custom water (fixture <c>murky-water.llsd</c>, surface keys from Halcyon's default water) with a stronger refraction
		/// and broader glitter by override, recorded after inspecting `water-surface-custom.png`;
		/// re-recorded by ADR 0065 (the viewer's terrain composition) after inspecting it again.</summary>
		private const string GoldenCustom = "6E86B6500E253C3A2AB6C62B9C0FE3E669CE0D04C8477C29D18E8BBC1C57785C";

		private static TextureCache Missing(List<Guid> requested = null) => new((id, _) => {
			if (requested != null) lock (requested) requested.Add(id);
			return Task.FromResult<StratusAsset>(null);
		});

		private static async Task<DirectBitmap> RenderAsync(EnvironmentField field, TextureCache cache = null, Terrain terrain = null, IEnumerable<Prim> prims = null,
				int size = 256, Vector2? location = null, Action<OBBRenderer> setup = null) {
			await using var owned = cache == null ? WaterTestMaps.Cache() : null;
			var image = new DirectBitmap(size, size);
			try {
				var renderer = new OBBRenderer(EnvironmentScene.Config(), cache ?? owned);
				setup?.Invoke(renderer);
				await renderer.RenderAsync(terrain ?? EnvironmentScene.Islands(), location ?? new Vector2(1000, 1000), (prims ?? EnvironmentScene.IslandPrims()).ToArray(),
					image, CancellationToken.None, field, Array.Empty<PrimLight>());
				return image;
			} catch { image.Dispose(); throw; }
		}

		private static Task<DirectBitmap> RenderAsync(EnvironmentFrame frame, TextureCache cache = null, Terrain terrain = null, IEnumerable<Prim> prims = null,
				int size = 256, Vector2? location = null, Action<OBBRenderer> setup = null) =>
			RenderAsync(EnvironmentField.Uniform(frame), cache, terrain, prims, size, location, setup);

		private static EnvironmentFrame Custom => EnvironmentResolver.Resolve(new EnvironmentInputs(LlsdNotationTests.Fixture("murky-water.llsd"),
			"{'water':{'scale_above':r0.3,'blur_multiplier':r0.2}}"), message => Assert.Fail(message));

		private static int Distance(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);

		[Test]
		public async Task TheDefaultWaterShowsWaveletsAndReRendersByteIdentically() {
			using var image = await RenderAsync(EnvironmentFrame.Default);
			using var again = await RenderAsync(EnvironmentFrame.Default);
			using var plain = await RenderAsync(EnvironmentFrame.Default, setup: r => r.DrawWaterSurface = false);
			Fixtures.Review("water-surface-default.png", image.Bitmap);
			Fixtures.Review("water-surface-default-e1.png", plain.Bitmap);
			Assert.That(EnvironmentScene.Hash(again), Is.EqualTo(EnvironmentScene.Hash(image)), "fixed phase: the same picture every time");
			TestContext.Out.WriteLine($"default {EnvironmentScene.Hash(image)}");
			Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(GoldenDefault));
			// Without the surface the picture is E6's: ADR 0049's E1 to E5 picture (F363A91D... at E6; re-recorded after its amendment, which
			// gave the default sky its own glow and carried the lit bed into the water fog in linear light, after the images were compared; re-recorded
			// by ADR 0065 for the viewer's terrain composition after inspecting `water-surface-default-e1.png`, and by ADR 0087, which lights the bed under
			// the water by the bent sun: every golden of a wet 2D scene was re-recorded there, the dry ones are unchanged).
			Assert.That(EnvironmentScene.Hash(plain), Is.EqualTo("D48EE6C79439DCB690D1AF6C4B75EDD64DC2712612916342E7F8C35B077CA54B"));
			// Only water pixels change: dry land and the dry box are the E1 picture.
			var terrain = EnvironmentScene.Islands();
			int changed = 0, water = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					double ground = terrain.GetBlendedHeight(x, 255 - y);
					bool dryBox = x >= 48 && x < 72 && 255 - y >= 28 && 255 - y < 52;
					if (ground > EnvironmentScene.WaterHeight + 0.5 || dryBox) {
						if (!dryBox && Math.Abs(ground - EnvironmentScene.WaterHeight) < 2) continue;
						Assert.That(image.Bitmap.GetPixel(x, y), Is.EqualTo(plain.Bitmap.GetPixel(x, y)), $"dry {x},{y}");
					}
					else if (ground < EnvironmentScene.WaterHeight - 0.5) { ++water; if (image.Bitmap.GetPixel(x, y) != plain.Bitmap.GetPixel(x, y)) ++changed; }
				}
			Assert.That(changed, Is.GreaterThan(water / 2), "most water pixels show the surface");
		}

		[Test]
		public async Task CustomWaterHasItsOwnSurface() {
			var custom = Custom;
			Assert.That(custom.WaterWaves.ScaleAbove, Is.EqualTo(0.3));
			using var image = await RenderAsync(custom);
			using var plain = await RenderAsync(custom, setup: r => r.DrawWaterSurface = false);
			Fixtures.Review("water-surface-custom.png", image.Bitmap);
			Fixtures.Review("water-surface-custom-e1.png", plain.Bitmap);
			TestContext.Out.WriteLine($"custom {EnvironmentScene.Hash(image)}");
			Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(GoldenCustom));
		}

		[Test]
		public async Task AMissingNormalMapDrawsTheViewersGreyImageAndWarnsOnce() {
			var warnings = new List<string>();
			var requested = new List<Guid>();
			await using var missing = Missing(requested);
			var renderer = new OBBRenderer(EnvironmentScene.Config(), missing) { EnvironmentWarning = warnings.Add };
			using var first = new DirectBitmap(256, 256);
			using var second = new DirectBitmap(256, 256);
			foreach (var image in new[] { first, second })
				await renderer.RenderAsync(EnvironmentScene.Islands(), new Vector2(1000, 1000), EnvironmentScene.IslandPrims(), image, CancellationToken.None,
					EnvironmentFrame.Default, Array.Empty<PrimLight>());
			Assert.That(requested, Does.Contain(WaterWaves.HalcyonNormalMap));
			Assert.That(warnings.Count(w => w.Contains(WaterWaves.HalcyonNormalMap.ToString())), Is.EqualTo(1), string.Join("\n", warnings));
			Assert.That(EnvironmentScene.Hash(second), Is.EqualTo(EnvironmentScene.Hash(first)));
			Fixtures.Review("water-surface-missing-map.png", first.Bitmap);
			// The grey image leans down: three quarters of each water pixel is the sky, so the water is sky blue with no glints.
			using var mapped = await RenderAsync(EnvironmentFrame.Default);
			var deep = (X: 200, Y: 255 - 20);
			Assert.That(EnvironmentScene.Islands().GetBlendedHeight(deep.X, 20), Is.LessThan(EnvironmentScene.WaterHeight - 5));
			var g = first.Bitmap.GetPixel(deep.X, deep.Y); var m = mapped.Bitmap.GetPixel(deep.X, deep.Y);
			Assert.That(g.Blue, Is.GreaterThan(g.Red + 60), $"grey {g}");
			Assert.That(g.Blue, Is.GreaterThan(m.Blue + 40), $"grey {g} vs mapped {m}");
			// A null map is the viewer's built-in default, which the viewer fetches like any other.
			Assert.That(OBBRenderer.WaterNormalMapIds(WaterWaves.HalcyonCalm with { NormalMap = Guid.Empty }),
				Is.EqualTo((OBBRenderer.ViewerDefaultWaterNormalMap, OBBRenderer.ViewerDefaultWaterNormalMap)));
			Assert.That(OBBRenderer.ViewerDefaultWaterNormalMap, Is.EqualTo(Guid.Parse("822ded49-9a6c-f61c-cb89-6df54f42cdf4")));
		}

		[Test]
		public async Task AnUndecodableNormalMapIsGreyToo() {
			await using var corrupt = new TextureCache((id, _) => Task.FromResult(id == WaterWaves.HalcyonNormalMap
				? new StratusAsset { Id = id, Type = 0, Data = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 } } : null));
			await using var missing = Missing();
			using var bad = await RenderAsync(EnvironmentFrame.Default, corrupt);
			using var grey = await RenderAsync(EnvironmentFrame.Default, missing);
			Assert.That(EnvironmentScene.Hash(bad), Is.EqualTo(EnvironmentScene.Hash(grey)));
		}

		[Test]
		public async Task ADryRegionReadsNoNormalMap() {
			var requested = new List<Guid>();
			await using var cache = WaterTestMaps.Cache(requested);
			using var image = await RenderAsync(EnvironmentFrame.Default, cache, Fixtures.Terrain((_, _) => 30, water: 20), Array.Empty<Prim>());
			Assert.That(requested, Does.Not.Contain(WaterWaves.HalcyonNormalMap));
		}

		[Test]
		public async Task SeamsBetweenDifferentWaterStayHard() {
			// West half: the default water; east half: a much stronger fresnel and a long wobble, then the same with a very different fog. No west
			// pixel depends on the east frame (its refraction never reaches across), and a pixel beyond the wobble's reach is its frame's own render.
			var strong = TestFrames.Edited(water: w => w with { Waves = w.Waves with { FresnelOffset = 1, FresnelScale = 0.2, ScaleAbove = 0.1 } });
			var red = TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.8, 0.1, 0.1), 9, w.Waves with { ScaleAbove = 0.1 }));
			EnvironmentField Halves(EnvironmentFrame west, EnvironmentFrame east) => EnvironmentField.Build(west,
				new[] { new ParcelClaim(new Guid("00000000-0000-0000-0000-000000000001"), ParcelFieldTests.Bitmap((x, _) => x >= 32), () => east) },
				message => Assert.Fail(message));
			using var mixed = await RenderAsync(Halves(EnvironmentFrame.Default, strong));
			using var mixedRed = await RenderAsync(Halves(EnvironmentFrame.Default, red));
			using var flipped = await RenderAsync(Halves(strong, EnvironmentFrame.Default));
			using var flippedRed = await RenderAsync(Halves(red, EnvironmentFrame.Default));
			using var a = await RenderAsync(EnvironmentFrame.Default);
			using var b = await RenderAsync(strong);
			int reach = (int)Math.Ceiling(WaterSurface.RefractionMetres(0.1) * 1.5) + 1; // pixels: 1 m each, |wavef.xy| is at most about 1.5
			int far = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					if (x < 128) Assert.That(mixedRed.Bitmap.GetPixel(x, y), Is.EqualTo(mixed.Bitmap.GetPixel(x, y)), $"west {x},{y} depends on the east");
					else Assert.That(flippedRed.Bitmap.GetPixel(x, y), Is.EqualTo(flipped.Bitmap.GetPixel(x, y)), $"east {x},{y} depends on the west");
					if (Math.Abs(x + 0.5 - 128) <= reach) continue;
					Assert.That(mixed.Bitmap.GetPixel(x, y), Is.EqualTo((x < 128 ? a : b).Bitmap.GetPixel(x, y)), $"{x},{y}");
					++far;
				}
			Assert.That(far, Is.GreaterThan(30_000));
			Assert.That(EnvironmentScene.Hash(a), Is.Not.EqualTo(EnvironmentScene.Hash(b)));
		}

		[Test]
		public async Task WavesCarryOnAcrossARegionEdgeWhereTheSettingsAgree() {
			// Smooth terms only (broad glitter, strong fresnel, no picture under the water to move), 1024 px so each pixel is one sample at its centre.
			var smooth = TestFrames.Edited(water: w => w with { Waves = w.Waves with { BlurMultiplier = 0.5, FresnelScale = 1, FresnelOffset = 0.6 } });
			var sea = Fixtures.Terrain((_, _) => -200, water: 20);
			using var west = await RenderAsync(smooth, terrain: sea, prims: Array.Empty<Prim>(), size: 1024, location: new Vector2(1000, 1000));
			using var east = await RenderAsync(smooth, terrain: sea, prims: Array.Empty<Prim>(), size: 1024, location: new Vector2(1001, 1000));
			double edge = 0, inside = 0, wrap = 0;
			for (int y = 0; y < 1024; ++y) {
				edge += Distance(west.Bitmap.GetPixel(1023, y), east.Bitmap.GetPixel(0, y));
				inside += Distance(west.Bitmap.GetPixel(1022, y), west.Bitmap.GetPixel(1023, y));
				// What region-local positions would give: the east tile's first column against its own last column's neighbour pattern.
				wrap += Distance(west.Bitmap.GetPixel(1023, y), west.Bitmap.GetPixel(0, y));
			}
			TestContext.Out.WriteLine($"mean step: across the edge {edge / 1024:F2}, inside {inside / 1024:F2}, region-local wrap {wrap / 1024:F2}");
			Assert.That(inside, Is.GreaterThan(0), "the surface varies");
			Assert.That(edge, Is.LessThan(inside * 2 + 1024 * 0.5));
			Assert.That(edge, Is.LessThan(wrap / 2));
			Assert.That(EnvironmentScene.Hash(west), Is.Not.EqualTo(EnvironmentScene.Hash(east)), "global positions: each region its own waves");
		}

		[Test]
		public async Task ATranslucentPrimAboveTheWaterIsCompositedOverTheSurface() {
			var sea = Fixtures.Terrain((_, _) => 5, water: 20);
			var glass = EnvironmentScene.Box(128, 128, 22, new Color4(1f, 1f, 1f, 0.5f), 40);
			using var bare = await RenderAsync(EnvironmentFrame.Default, terrain: sea, prims: Array.Empty<Prim>());
			using var covered = await RenderAsync(EnvironmentFrame.Default, terrain: sea, prims: new[] { glass });
			using var coveredE1 = await RenderAsync(EnvironmentFrame.Default, terrain: sea, prims: new[] { glass }, setup: r => r.DrawWaterSurface = false);
			using var bareE1 = await RenderAsync(EnvironmentFrame.Default, terrain: sea, prims: Array.Empty<Prim>(), setup: r => r.DrawWaterSurface = false);
			// Under the glass the surface still shows (the picture differs from E1 alone there), and the white glass still shows over it.
			var at = (X: 128, Y: 127);
			var c = covered.Bitmap.GetPixel(at.X, at.Y); var b = bare.Bitmap.GetPixel(at.X, at.Y);
			Assert.That(c, Is.Not.EqualTo(coveredE1.Bitmap.GetPixel(at.X, at.Y)));
			Assert.That(c.Red + c.Green + c.Blue, Is.GreaterThan(b.Red + b.Green + b.Blue + 30), $"glass {c} over water {b}");
			// Outside the glass nothing changed.
			Assert.That(covered.Bitmap.GetPixel(20, 20), Is.EqualTo(bare.Bitmap.GetPixel(20, 20)));
		}

		[Test]
		public async Task DisabledEnvironmentsDrawNoSurfaceAndReadNoMap() {
			var requested = new List<Guid>();
			await using var cache = WaterTestMaps.Cache(requested);
			using var image = await RenderAsync((EnvironmentField)null, cache);
			Assert.That(requested, Does.Not.Contain(WaterWaves.HalcyonNormalMap));
		}

		/// <summary>The cost of the pass at 4096 px on a water-heavy synthetic scene; run by hand, not in the suite (it is CPU-heavy).</summary>
		[Test, Explicit("Timing on a shared machine; run by hand.")]
		public async Task Cost4096() {
			var terrain = Fixtures.Terrain((x, y) => 10 + 6 * Math.Sin(x / 23.0) * Math.Cos(y / 31.0) + (x > 200 ? (x - 200) * 0.5 : 0), water: 20);
			foreach (bool surface in new[] { false, true }) {
				var watch = System.Diagnostics.Stopwatch.StartNew();
				OBBRenderer used = null;
				using var image = await RenderAsync(EnvironmentFrame.Default, terrain: terrain, prims: EnvironmentScene.IslandPrims(), size: 4096,
					setup: r => { r.DrawWaterSurface = surface; used = r; });
				TestContext.Out.WriteLine($"4096 px, surface {surface}: {watch.ElapsedMilliseconds} ms total, pass {used.LastWaterSurfaceMilliseconds} ms");
			}
		}
	}
}
