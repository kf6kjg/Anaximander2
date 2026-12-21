using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Geometry;
using DataReader;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>Production-path renders of the environment's light (E2) and haze (E3): ADR 0034.</summary>
	[TestFixture, Category("Rendering")]
	public class EnvironmentLightTests {
		private static readonly SKColor Black = new(0, 0, 0);

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));

		internal static Prim Box(float x, float y, float z, Color4 tint, float size = 24, byte[] extraParams = null, bool fullbright = false, float glow = 0) {
			var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
			Fixtures.Set(prim, "Shape", PrimShape.Box);
			Fixtures.Set(prim, "GroupPosition", new Vector3(x, y, z));
			Fixtures.Set(prim, "Rotation", new Quaternion(0, 0, 0, 1));
			Fixtures.Set(prim, "Scale", new Vector3(size, size, 2));
			var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
			entry.DefaultTexture.RGBA = tint;
			entry.DefaultTexture.Fullbright = fullbright;
			entry.DefaultTexture.Glow = glow;
			Fixtures.Set(prim, "Texture", entry.GetBytes());
			if (extraParams != null) Fixtures.Set(prim, "ExtraParams", extraParams);
			return prim;
		}

		/// <summary>What the light query would return for these prims: one record per prim that carries ExtraParams, at its group position.</summary>
		internal static PrimLight[] LightsOf(IEnumerable<Prim> prims) => prims.Where(p => p.ExtraParams != null)
			.Select(p => new PrimLight(Guid.NewGuid(), p.GroupPosition.Value, default, null, p.ExtraParams)).ToArray();

		/// <summary>A light-only prim as the light query returns it: a position and an ExtraParams blob, nothing to draw.</summary>
		internal static PrimLight LightOnly(float x, float y, float z, byte[] extraParams) => new(Guid.NewGuid(), new Vector3(x, y, z), default, null, extraParams);

		/// <summary>Renders like production does: geometry from <paramref name="prims"/>, lights from <paramref name="lights"/> (the light query's
		/// answer), which default to what the query would return for <paramref name="prims"/>.</summary>
		/// <remarks>E7's water surface is off (<see cref="OBBRenderer.DrawWaterSurface"/>): these scenes and their goldens pin E1 to E4; the surface
		/// is pinned by <see cref="WaterSurfaceRenderTests"/> (ADR 0050).</remarks>
		internal static async Task<DirectBitmap> RenderAsync(EnvironmentFrame frame, Terrain terrain, IEnumerable<Prim> prims, string overlay = null,
				IEnumerable<PrimLight> lights = null, bool shadows = true) {
			await using var cache = EmptyCache();
			var image = new DirectBitmap(256, 256);
			try {
				prims = prims.ToArray();
				await new OBBRenderer(EnvironmentScene.Config(overlay), cache) { CastShadows = shadows, DrawWaterSurface = false }.RenderAsync(terrain, new Vector2(1000, 1000), prims, image, CancellationToken.None, frame,
					lights ?? LightsOf(prims));
				return image;
			} catch { image.Dispose(); throw; }
		}

		private static double Luma(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
		/// <summary>The pixel at world position (x, y) in a 256-pixel tile: north up, so row = 255 - y.</summary>
		private static SKColor At(DirectBitmap image, int x, int y) => image.Bitmap.GetPixel(x, 255 - y);
		private static Terrain Flat(double height = 30) => Fixtures.Terrain((_, _) => height, water: 20);

		private static byte[] Lamp(float radius = 12, float falloff = 0.5f, byte intensity = 255) =>
			ExtraParamsLightTests.LightBlob(255, 255, 255, intensity, radius, 0, falloff);

		// Night scene on flat ground: an ordinary box, a fullbright box, a glowing box, a floating lamp with a white light, a box beside it
		// and a box far from every light.
		private static Prim[] NightPrims(bool lampVisible = true) => new[] {
			Box(60, 60, 31, new Color4(0.8f, 0.2f, 0.2f, 1f)),
			Box(110, 60, 31, new Color4(0.2f, 0.8f, 0.2f, 1f), fullbright: true),
			Box(160, 60, 31, new Color4(0.2f, 0.2f, 0.9f, 1f), glow: 0.4f),
			Box(60, 160, 36, new Color4(0.5f, 0.5f, 0.5f, lampVisible ? 1f : 0f), size: 6, extraParams: Lamp()),
			Box(70, 160, 31, new Color4(0.8f, 0.8f, 0.8f, 1f), size: 8),
			Box(200, 200, 31, new Color4(0.8f, 0.8f, 0.2f, 1f)),
		};

		[Test]
		public async Task PitchBlackNightKeepsFullbrightAndGlowFacesAndLightsTheirSurroundings() {
			var night = TestFrames.PitchBlack();
			using var today = await RenderAsync(null, Flat(), NightPrims());
			using var image = await RenderAsync(night, Flat(), NightPrims());
			static bool Near(SKColor a, SKColor b, int tolerance = 8) => Math.Abs(a.Red - b.Red) <= tolerance && Math.Abs(a.Green - b.Green) <= tolerance && Math.Abs(a.Blue - b.Blue) <= tolerance;

			// No readability floor: far ground and an ordinary prim away from any light are black.
			Assert.That(At(image, 230, 20), Is.EqualTo(Black));
			Assert.That(At(image, 20, 230), Is.EqualTo(Black));
			Assert.That(At(image, 60, 60), Is.EqualTo(Black));
			Assert.That(At(image, 200, 200), Is.EqualTo(Black));
			// Fullbright and glow faces are exempt from the darkening: they keep today's colour. Only the haze touches them, and a pitch-black sky
			// has none of the default's faint blue haze, so the dark blue channel of a pixel moves by a few units.
			Assert.That(At(today, 110, 60), Is.Not.EqualTo(Black));
			Assert.That(Near(At(image, 110, 60), At(today, 110, 60)), $"fullbright {At(image, 110, 60)} vs {At(today, 110, 60)}");
			Assert.That(Near(At(image, 160, 60), At(today, 160, 60)), $"glow {At(image, 160, 60)} vs {At(today, 160, 60)}");

			// The lamp (60, 160, 36; a 6 m box, whose own top faces away from its light) lights the ground and the box beside it, nothing beyond
			// its 18 m reach. The ground is 6 m below the light.
			Assert.That(At(image, 60, 160), Is.EqualTo(Black));
			double previous = double.PositiveInfinity;
			foreach (int distance in new[] { 5, 7, 9, 12, 14 }) {
				double luma = Luma(At(image, 60, 160 - distance));
				Assert.That(luma, Is.GreaterThan(0), $"{distance} m");
				Assert.That(luma, Is.LessThan(previous), $"{distance} m");
				previous = luma;
			}
			Assert.That(At(image, 60, 160 - 20), Is.EqualTo(Black));
			Assert.That(At(image, 60 + 22, 160 + 12), Is.EqualTo(Black));
			// The box beside the lamp (top face at 32 m, 4 m below the lamp's height and 10 m away) is lit on its top.
			Assert.That(Luma(At(image, 70, 160)), Is.GreaterThan(0));
			// A lit surface stays darker than its daylit self.
			Assert.That(Luma(At(image, 60, 160 - 5)), Is.LessThan(Luma(At(today, 60, 160 - 5))));
		}

		[Test]
		public async Task TheDefaultFrameLightsLikeAnyOtherAndOnlyTheDisabledPathIsTheOldPicture() {
			using var plain = await RenderAsync(null, Flat(), NightPrims());
			using var plainNoLights = await RenderAsync(null, Flat(), NightPrims(), lights: Array.Empty<PrimLight>());
			// Disabled: no frame, so no grade, lamps ignored.
			Assert.That(EnvironmentScene.Hash(plain), Is.EqualTo(EnvironmentScene.Hash(plainNoLights)));
			// ADR 0049: a default frame with no lamps and no shadows on a scene of flat surfaces is no longer that picture: every flat surface is
			// lit by the default sun and ambient and hazed, and an emissive (fullbright or glowing) one is only hazed ...
			using var flatLit = await RenderAsync(EnvironmentFrame.Default, Flat(), NightPrims(), lights: Array.Empty<PrimLight>(), shadows: false);
			Assert.That(EnvironmentScene.Hash(flatLit), Is.Not.EqualTo(EnvironmentScene.Hash(plain)));
			var look = new EnvironmentLook(EnvironmentFrame.Default, SceneLights.None);
			for (int y = 0; y < 256; y += 3)
				for (int x = 0; x < 256; x += 3) {
					var before = At(plain, x, y);
					Assert.That(At(flatLit, x, y), Is.EqualTo(look.Compose(before, null, SurfacePoint.Flat(x + 0.5, 255.5 - y, 30)))
						.Or.EqualTo(look.Haze.Apply(before)), $"{x},{y}");
				}
			// ... a lamp now lights its surroundings in the default sky too (the frame's light is added to the sky's) ...
			using var withLamp = await RenderAsync(EnvironmentFrame.Default, Flat(), NightPrims(), shadows: false);
			Assert.That(Luma(At(withLamp, 60, 160 - 5)), Is.GreaterThan(Luma(At(flatLit, 60, 160 - 5))));
			Assert.That(At(withLamp, 230, 20), Is.EqualTo(At(flatLit, 230, 20)), "far from every lamp nothing changes");
			// ... and with shadows on, a structure shades the ground beside it and nothing is ever lit above what the sun alone gives.
			var tower = new[] { EnvironmentShadowTests.Tower(128, 128, 30, 8, 8, 60, new Color4(0.7f, 0.7f, 0.7f, 1f)) };
			using var shadowed = await RenderAsync(EnvironmentFrame.Default, Flat(), tower, lights: Array.Empty<PrimLight>());
			using var unshadowed = await RenderAsync(EnvironmentFrame.Default, Flat(), tower, lights: Array.Empty<PrimLight>(), shadows: false);
			int darker = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					var a = shadowed.Bitmap.GetPixel(x, y); var b = unshadowed.Bitmap.GetPixel(x, y);
					Assert.That(a.Red <= b.Red && a.Green <= b.Green && a.Blue <= b.Blue, $"{x},{y}");
					if (a != b) ++darker;
				}
			Assert.That(darker, Is.GreaterThan(20), "the tower's shadow falls on the ground in the default sun");
		}

		[Test]
		public async Task ALightDoesNotNeedItsPrimToDrawAnything() {
			var night = TestFrames.PitchBlack();
			using var lit = await RenderAsync(night, Flat(), NightPrims());
			Assert.That(Luma(At(lit, 60, 150)), Is.GreaterThan(0));
			// An invisible lamp (alpha 0) adds no triangles but still shines: the viewer's light does not depend on the prim's alpha.
			using var invisible = await RenderAsync(night, Flat(), NightPrims(lampVisible: false));
			Assert.That(Luma(At(invisible, 60, 150)), Is.GreaterThan(0));
			Assert.That(At(invisible, 60, 150), Is.EqualTo(At(lit, 60, 150)));
			// A lamp whose prim is wholly outside the region draws nothing but its light reaches in, up to its 30 m reach.
			var outside = NightPrims().Where((_, i) => i != 3).Append(Box(-12, 160, 36, new Color4(0.5f, 0.5f, 0.5f, 1f), size: 6, extraParams: Lamp(20))).ToArray();
			using var edge = await RenderAsync(night, Flat(), outside);
			Assert.That(Luma(At(edge, 2, 160)), Is.GreaterThan(0));
			Assert.That(At(edge, 40, 160), Is.EqualTo(Black)); // Beyond the 30 m reach.
			// A light parameter that is unusable adds no light and the prim draws exactly as it did without lights.
			var broken = Box(60, 160, 36, new Color4(0.5f, 0.5f, 0.5f, 1f), size: 6, extraParams: ExtraParamsLightTests.Blob((0x20, new byte[15])));
			using var plainLamp = await RenderAsync(night, Flat(), new[] { Box(60, 160, 36, new Color4(0.5f, 0.5f, 0.5f, 1f), size: 6) });
			using var brokenLamp = await RenderAsync(night, Flat(), new[] { broken });
			Assert.That(EnvironmentScene.Hash(brokenLamp), Is.EqualTo(EnvironmentScene.Hash(plainLamp)));
		}

		[Test]
		public async Task LightsAreTakenOnlyFromTheLightQueryNeverFromTheDrawnPrimsAndNeverCountedTwice() {
			var night = TestFrames.PitchBlack();
			var prims = NightPrims();
			var fromQuery = LightsOf(prims);
			Assert.That(fromQuery, Has.Length.EqualTo(1));
			using var both = await RenderAsync(night, Flat(), prims, lights: fromQuery);
			// With an empty query answer the drawn lamp contributes no light at all: the geometry pass is not a light source.
			using var none = await RenderAsync(night, Flat(), prims, lights: Array.Empty<PrimLight>());
			Assert.That(At(none, 60, 150), Is.EqualTo(Black));
			Assert.That(EnvironmentScene.Hash(none), Is.Not.EqualTo(EnvironmentScene.Hash(both)));
			// The lamp's light with and without its prim being drawn is the same light: not doubled by the geometry loop.
			using var lightOnly = await RenderAsync(night, Flat(), prims.Where((_, i) => i != 3), lights: fromQuery);
			Assert.That(At(lightOnly, 60, 150), Is.EqualTo(At(both, 60, 150)));
			Assert.That(At(lightOnly, 60, 160 - 9), Is.EqualTo(At(both, 60, 160 - 9)));
		}

		[Test]
		public async Task ATinyUndrawnLampLightsItsSurroundingsAtNightWithoutRenderingAnyGeometry() {
			var night = TestFrames.PitchBlack();
			// A 0.3 m lamp is far below the geometry query's 1 m rule: the geometry pass never sees it, the light query does.
			var lamp = LightOnly(128, 128, 34, Lamp(12, 0.6f));
			var ground = new[] { Box(60, 60, 31, new Color4(0.8f, 0.2f, 0.2f, 1f)), Box(138, 128, 31, new Color4(0.8f, 0.8f, 0.8f, 1f), size: 6) };
			using var dark = await RenderAsync(night, Flat(), ground, lights: Array.Empty<PrimLight>());
			using var lit = await RenderAsync(night, Flat(), ground, lights: new[] { lamp });
			Assert.That(At(dark, 128, 128), Is.EqualTo(Black));
			double previous = double.PositiveInfinity;
			foreach (int distance in new[] { 3, 6, 9, 12, 14 }) {
				double luma = Luma(At(lit, 128, 128 - distance));
				Assert.That(luma, Is.GreaterThan(0), $"{distance} m");
				Assert.That(luma, Is.LessThan(previous), $"{distance} m");
				previous = luma;
			}
			Assert.That(At(lit, 128, 128 - 20), Is.EqualTo(Black)); // Beyond the 18 m reach.
			Assert.That(At(lit, 60, 60), Is.EqualTo(Black));       // Far prim stays dark.
			Assert.That(Luma(At(lit, 138, 128)), Is.GreaterThan(0)); // The beside box's top is lit by it.
			// No geometry: every pixel the light does not reach is exactly the render with no light at all.
			for (int y = 0; y < 256; y += 5)
				for (int x = 0; x < 256; x += 5)
					if (Math.Sqrt((x - 128) * (x - 128) + (y - 128) * (y - 128)) > 25) Assert.That(At(lit, x, y), Is.EqualTo(At(dark, x, y)), $"{x},{y}");
			using var noLamps = await RenderAsync(night, Flat(), ground, lights: Array.Empty<PrimLight>());
			Assert.That(EnvironmentScene.Hash(noLamps), Is.EqualTo(EnvironmentScene.Hash(dark)));
		}

		[Test]
		public async Task ReviewImageOfSmallLampsAtNight() {
			var terrain = EnvironmentScene.Islands();
			float Ground(double x, double y) => (float)terrain.GetBlendedHeight(x, y);
			var frame = TestFrames.Moonlit(0.15);
			var lamps = new[] {
				LightOnly(70, 70, Ground(70, 70) + 2, Lamp(12, 0.6f)),
				LightOnly(100, 120, Ground(100, 120) + 3, ExtraParamsLightTests.LightBlob(255, 150, 60, 255, 14, 0, 0.7f)),
				LightOnly(180, 90, Ground(180, 90) + 2, ExtraParamsLightTests.LightBlob(120, 180, 255, 255, 10, 0, 0.5f)),
				LightOnly(150, 190, Ground(150, 190) + 2, ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 8, 0, 0.5f)),
				LightOnly(160, 190, Ground(160, 190) + 2, ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 8, 0, 0.5f)),
				LightOnly(40, 200, Ground(40, 200) + 2, ExtraParamsLightTests.LightBlob(255, 80, 80, 255, 12, 0, 0.5f)),
			};
			var prims = EnvironmentScene.IslandPrims();
			using var dark = await RenderAsync(frame, terrain, prims, lights: Array.Empty<PrimLight>());
			using var lit = await RenderAsync(frame, terrain, prims, lights: lamps);
			Assert.That(EnvironmentScene.Hash(lit), Is.Not.EqualTo(EnvironmentScene.Hash(dark)));
			Save("environment-night-small-lamps.png", dark, lit);
		}

		[Test]
		public async Task TheOrderAndDuplicationOfTheLightQueryRowsDoNotChangeTheRender() {
			var night = TestFrames.Moonlit();
			var rng = new Random(11);
			var lamps = Enumerable.Range(0, 40).Select(i => LightOnly(10 + (float)rng.NextDouble() * 236, 10 + (float)rng.NextDouble() * 236, 34,
				ExtraParamsLightTests.LightBlob((byte)(100 + i * 3), 200, (byte)(255 - i * 2), 255, 4 + i % 12, 0, 0.5f))).ToList();
			// Two prims at the very same place with the very same light are two lights, in either order.
			lamps.Add(lamps[0]); lamps.Add(LightOnly(lamps[1].GroupPosition.X, lamps[1].GroupPosition.Y, lamps[1].GroupPosition.Z, lamps[1].ExtraParams));
			using var forward = await RenderAsync(night, Flat(), Array.Empty<Prim>(), lights: lamps);
			using var backward = await RenderAsync(night, Flat(), Array.Empty<Prim>(), lights: Enumerable.Reverse(lamps).ToArray());
			var shuffled = lamps.OrderBy(_ => rng.Next()).ToArray();
			using var mixed = await RenderAsync(night, Flat(), Array.Empty<Prim>(), lights: shuffled);
			Assert.That(EnvironmentScene.Hash(backward), Is.EqualTo(EnvironmentScene.Hash(forward)));
			Assert.That(EnvironmentScene.Hash(mixed), Is.EqualTo(EnvironmentScene.Hash(forward)));
			using var withoutDuplicates = await RenderAsync(night, Flat(), Array.Empty<Prim>(), lights: lamps.Take(40).ToArray());
			Assert.That(EnvironmentScene.Hash(withoutDuplicates), Is.Not.EqualTo(EnvironmentScene.Hash(forward)));
		}

		[Test]
		public async Task EveryEnabledFrameRunsTheLightQueryAndADisabledOneNever() {
			await using var cache = EmptyCache();
			var enabled = EnvironmentScene.Config(); enabled.Environment.Enabled = true;
			int calls = 0;
			var renderer = new OBBRenderer(enabled, cache) { LightSource = (_, _) => { ++calls; return Task.FromResult(new PrimLightSet(new[] { LightOnly(1, 2, 3, Lamp()) }, 0)); } };
			var region = new Region(null) { Id = Guid.NewGuid(), Location = new Vector2(1000, 1000) };
			// Disabled by the caller (no frame): nothing is read.
			Assert.That(await renderer.ResolveLightsAsync(region, null, CancellationToken.None), Is.Null);
			Assert.That(calls, Is.Zero);
			// ADR 0043: the default, a water-only and a haze-only frame are lit like any other, so each reads the lamps once.
			var waterOnly = TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.3, 0.1, 0.1), 5));
			var hazeOnly = TestFrames.Edited(sky => sky with { HazeHorizon = 0.5, BlueHorizon = new Vec3(0.7, 0.45, 0.4) });
			foreach (var frame in new[] { EnvironmentFrame.Default, waterOnly, hazeOnly })
				Assert.That(await renderer.ResolveLightsAsync(region, frame, CancellationToken.None), Has.Count.EqualTo(1));
			Assert.That(calls, Is.EqualTo(3));
			calls = 0;
			// A night frame reads once and the answer is used.
			var read = await renderer.ResolveLightsAsync(region, TestFrames.PitchBlack(), CancellationToken.None);
			Assert.That(read, Has.Count.EqualTo(1));
			Assert.That(calls, Is.EqualTo(1));
			// A failure of the read propagates, and so does cancellation.
			var failing = new OBBRenderer(enabled, cache) { LightSource = (_, _) => throw new DatabaseException("down") };
			await Assert.ThrowsAsync<DatabaseException>(async () => await failing.ResolveLightsAsync(region, TestFrames.PitchBlack(), CancellationToken.None));
			// A cut read is reported, not hidden.
			var warnings = new List<string>();
			var cut = new OBBRenderer(enabled, cache) { LightSource = (_, _) => Task.FromResult(new PrimLightSet(Array.Empty<PrimLight>(), 2)), LightWarning = warnings.Add };
			await cut.ResolveLightsAsync(region, TestFrames.PitchBlack(), CancellationToken.None);
			Assert.That(warnings, Has.Count.EqualTo(1));
			Assert.That(warnings[0], Does.Contain(region.Id.ToString()).And.Contain("4096"));
		}

		[Test]
		public async Task DisabledRendersIgnoreSuppliedLightsAndDefaultRendersUseThem() {
			// A null frame (Enabled = false) never uses lights handed to the renderer; a default frame lights with them (ADR 0043).
			var lamps = new[] { LightOnly(60, 160, 36, Lamp()) };
			using var plain = await RenderAsync(null, Flat(), NightPrims(), lights: Array.Empty<PrimLight>());
			using var withLights = await RenderAsync(null, Flat(), NightPrims(), lights: lamps);
			using var asDefault = await RenderAsync(EnvironmentFrame.Default, Flat(), NightPrims(), lights: lamps, shadows: false);
			using var asDefaultDark = await RenderAsync(EnvironmentFrame.Default, Flat(), NightPrims(), lights: Array.Empty<PrimLight>(), shadows: false);
			Assert.That(EnvironmentScene.Hash(withLights), Is.EqualTo(EnvironmentScene.Hash(plain)));
			Assert.That(EnvironmentScene.Hash(asDefault), Is.Not.EqualTo(EnvironmentScene.Hash(asDefaultDark)));
			Assert.That(EnvironmentScene.Hash(asDefault), Is.Not.EqualTo(EnvironmentScene.Hash(plain)));
		}

		[Test]
		public async Task TheOrderOfThePrimsDoesNotChangeTheRender() {
			var night = TestFrames.Moonlit();
			using var forward = await RenderAsync(night, Flat(), NightPrims());
			using var backward = await RenderAsync(night, Flat(), NightPrims().Reverse());
			Assert.That(EnvironmentScene.Hash(backward), Is.EqualTo(EnvironmentScene.Hash(forward)));
			using var again = await RenderAsync(night, Flat(), NightPrims());
			Assert.That(EnvironmentScene.Hash(again), Is.EqualTo(EnvironmentScene.Hash(forward)));
		}

		[Test]
		public async Task ParallelRendersOfDifferentFramesAreIndependentAndMatchTheirSerialRenders() {
			var frames = new[] { TestFrames.PitchBlack(), TestFrames.Moonlit(), TestFrames.DenseFog(), TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(12) }) };
			var serial = new List<string>();
			foreach (var frame in frames) { using var image = await RenderAsync(frame, EnvironmentScene.Islands(), NightPrims()); serial.Add(EnvironmentScene.Hash(image)); }
			var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i => {
				using var image = await RenderAsync(frames[i % frames.Length], EnvironmentScene.Islands(), NightPrims());
				return (i % frames.Length, EnvironmentScene.Hash(image));
			}));
			foreach (var (index, hash) in parallel) Assert.That(hash, Is.EqualTo(serial[index]), $"frame {index}");
			Assert.That(serial.Distinct().Count(), Is.EqualTo(frames.Length));
		}

		[Test]
		public void FullbrightAndGlowAreReadFromTheViewersTextureEntryBytes() {
			// One default face in the wire layout: image, colour, scale s and t, offset s and t, rotation, bump, media, glow.
			byte[] Entry(byte bump, byte glow) {
				var bytes = new List<byte>();
				void Field(params byte[] value) { bytes.AddRange(value); bytes.Add(0); }
				Field(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)).GetBytes());
				Field(0, 0, 0, 0); Field(0, 0, 128, 63); Field(0, 0, 128, 63); Field(0, 0); Field(0, 0); Field(0, 0); Field(bump); Field(0);
				bytes.Add(glow);
				return bytes.ToArray();
			}
			var plain = new Primitive.TextureEntry(Entry(0x00, 0), 0, Entry(0x00, 0).Length).GetFace(0);
			Assert.That(plain.Fullbright, Is.False);
			Assert.That(plain.Glow, Is.EqualTo(0f));
			var bright = new Primitive.TextureEntry(Entry(0x20, 0), 0, Entry(0x20, 0).Length).GetFace(0);
			Assert.That(bright.Fullbright, Is.True); // Bit 5 of the bump byte.
			Assert.That(bright.Glow, Is.EqualTo(0f));
			var glowing = new Primitive.TextureEntry(Entry(0x05, 102), 0, Entry(0x05, 102).Length).GetFace(0);
			Assert.That(glowing.Fullbright, Is.False);
			Assert.That(glowing.Glow, Is.EqualTo(102 / 255f).Within(1e-6)); // The glow byte over 255.
		}

		[Test]
		public async Task ABusyHighResolutionTileKeepsTheLightWorkBounded() {
			var rng = new Random(5);
			var prims = Enumerable.Range(0, 400).Select(i => Box(10 + (float)rng.NextDouble() * 236, 10 + (float)rng.NextDouble() * 236, 36,
				new Color4(0.6f, 0.6f, 0.6f, 1f), size: 3 + (i % 4), extraParams: Lamp(2 + (i % 18)))).ToArray();
			await using var cache = EmptyCache();
			using var image = new DirectBitmap(512, 512);
			var watch = System.Diagnostics.Stopwatch.StartNew();
			await new OBBRenderer(EnvironmentScene.Config(), cache).RenderAsync(Flat(), new Vector2(1000, 1000), prims, image, CancellationToken.None,
				TestFrames.Moonlit(0.3), LightsOf(prims));
			TestContext.WriteLine($"512 px tile with 400 lights: {watch.ElapsedMilliseconds} ms");
			Assert.That(SceneLights.Create(prims.Select(p => SceneLight.From(p.GroupPosition.Value.X, p.GroupPosition.Value.Y, p.GroupPosition.Value.Z,
				ExtraParams.TryRead(p.ExtraParams, out _, out var light) && light.HasValue ? light.Value : default))).Count, Is.EqualTo(SceneLights.MaxLights));
			Assert.That(Luma(image.Bitmap.GetPixel(256, 256)), Is.GreaterThanOrEqualTo(0));
		}

		// ---- hillshade

		[Test]
		public async Task HillshadeLightsSlopesAgainstTheSunAndFlatGroundAlike() {
			// Flat at 40 m, an east-facing slope falling 0.6 m per metre, flat at 10 m, a west-facing slope rising back to 40 m.
			static double Height(int x, int y) => x < 80 ? 40 : x < 130 ? 40 - (x - 80) * 0.6 : x < 180 ? 10 : x < 230 ? 10 + (x - 180) * 0.6 : 40;
			var terrain = Fixtures.Terrain(Height, water: 0);
			using var today = await RenderAsync(null, terrain, Array.Empty<Prim>());
			var groundToday = At(today, 20, 128);
			Assert.That(At(today, 100, 128), Is.EqualTo(groundToday)); // Today's look has no hillshade at all.

			// The default's own sun elevation at another azimuth: flat ground is lit exactly as in the default sky (no longer today's colour,
			// ADR 0049), at any height, and slopes are shaded.
			using var sameElevation = await RenderAsync(TestFrames.DefaultElevationOtherAzimuth(), terrain, Array.Empty<Prim>());
			using var standard = await RenderAsync(EnvironmentFrame.Default, terrain, Array.Empty<Prim>());
			Assert.That(At(sameElevation, 20, 128), Is.EqualTo(At(standard, 20, 128)));
			Assert.That(At(sameElevation, 150, 128), Is.EqualTo(At(sameElevation, 20, 128)));
			Assert.That(At(sameElevation, 20, 128), Is.Not.EqualTo(groundToday));

			// A lower sun in the east: slopes facing it are brighter than flat ground, slopes facing away are darker.
			using var low = await RenderAsync(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(35) }), terrain, Array.Empty<Prim>());
			double flat = Luma(At(low, 20, 128)), toward = Luma(At(low, 105, 128)), away = Luma(At(low, 205, 128));
			Assert.That(At(low, 150, 128), Is.EqualTo(At(low, 20, 128))); // Flat is flat at any height.
			Assert.That(toward, Is.GreaterThan(flat));
			Assert.That(flat, Is.GreaterThan(away));
			Fixtures.Review("environment-hillshade.png", low.Bitmap);
		}

		[Test]
		public void TheTerrainNormalPointsAwayFromTheUphillSide() {
			var terrain = Fixtures.Terrain((x, _) => 100 - x * 0.5, water: 0);
			var normal = OBBRenderer.TerrainNormal(terrain, 100, 100);
			Assert.That(normal.Length, Is.EqualTo(1).Within(1e-12));
			Assert.That(normal.X, Is.GreaterThan(0)); // Falls toward +x, so the surface faces east.
			Assert.That(normal.Y, Is.EqualTo(0).Within(1e-12));
			Assert.That(normal.X / normal.Z, Is.EqualTo(0.5).Within(1e-9));
			Assert.That(OBBRenderer.TerrainNormal(terrain, 0, 0).Length, Is.EqualTo(1).Within(1e-12)); // The region's corners are inside the reach.
			Assert.That(OBBRenderer.TerrainNormal(terrain, 255, 255).Length, Is.EqualTo(1).Within(1e-12));
			Assert.That(OBBRenderer.TerrainNormal(Flat(), 40, 40), Is.EqualTo(new Vec3(0, 0, 1)));
		}

		// ---- haze and the combination with water

		[Test]
		public async Task DenseFogGreysTheWholeRegionOut() {
			using var image = await RenderAsync(TestFrames.DenseFog(), EnvironmentScene.Islands(), EnvironmentScene.IslandPrims());
			int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
			for (int y = 0; y < 256; ++y)
				for (int x = 0; x < 256; ++x) {
					var c = image.Bitmap.GetPixel(x, y);
					minR = Math.Min(minR, c.Red); maxR = Math.Max(maxR, c.Red); minG = Math.Min(minG, c.Green); maxG = Math.Max(maxG, c.Green);
					minB = Math.Min(minB, c.Blue); maxB = Math.Max(maxB, c.Blue);
				}
			Assert.That(Math.Max(maxR - minR, Math.Max(maxG - minG, maxB - minB)), Is.LessThanOrEqualTo(3));
			Assert.That(maxG, Is.GreaterThan(100));
			Fixtures.Review("environment-dense-fog.png", image.Bitmap);
		}

		[Test]
		public async Task WaterLightAndHazeComposeInTheDocumentedOrderOnEveryPixel() {
			// Flat sea bed at 5 m under 20 m of water on the west half, flat land at 30 m on the east half.
			var terrain = Fixtures.Terrain((x, _) => x < 128 ? 5 : 30, water: 20);
			var frame = TestFrames.Fixed(s => s with {
				SunRotation = TestFrames.Sun(28), HazeDensity = 1.2, DensityMultiplier = 0.0015, HazeHorizon = 0.5,
			}, w => WaterSettings.Create(new Vec3(0.1, 0.25, 0.3), 3));
			using var image = await RenderAsync(frame, terrain, Array.Empty<Prim>());
			var look = new EnvironmentLook(frame, SceneLights.None);
			var ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
			foreach (var (x, y) in new[] { (10, 10), (60, 200), (100, 128) }) {
				var expected = look.Compose(ground, 15, new SurfacePoint(x + 0.5, y + 0.5, 5, new Vec3(0, 0, 1), false, 0, 15));
				Assert.That(At(image, x, y), Is.EqualTo(expected), $"sea bed {x},{y}");
			}
			foreach (var (x, y) in new[] { (200, 10), (240, 200), (160, 128) }) {
				var expected = look.Compose(ground, null, new SurfacePoint(x + 0.5, y + 0.5, 30, new Vec3(0, 0, 1), false));
				Assert.That(At(image, x, y), Is.EqualTo(expected), $"land {x},{y}");
			}
			// The sunlit sea bed is dimmed by the low sun before the fog, the fog colour is not.
			Assert.That(At(image, 10, 10), Is.Not.EqualTo(At(image, 200, 10)));
		}

		// ---- goldens

		/// <summary>
		/// SHA-256 of the BGRA pixels of the E1 water-only scenes (default sky, custom water). Until ADR 0043 these were the pictures of the
		/// commit before E2/E3, d74a455, because a default-lit frame skipped the light grade; they are now recorded on this renderer, after
		/// inspection, with the default sky's hillshade and shadows on land and the custom water as before. Land pixels must equal the
		/// default frame's render, which is asserted beside the hash.
		/// </summary>
		[TestCase("overrides-murky-water.llsd", false, "5D25EEA61200A745A3E66BEA6668B055699AD0843792D7A06BDD86F033E5D614")]
		[TestCase("overrides-murky-water.llsd", true, "5D25EEA61200A745A3E66BEA6668B055699AD0843792D7A06BDD86F033E5D614")]
		[TestCase("overrides-red-water.llsd", false, "322290BDE3228969D44C2D82504A3C3C901EFFB32F0C9E990D74D5FB2CEC3F48")]
		[TestCase("overrides-clear-water.llsd", true, "1F83174216DB9B21E99CF7A3FEA4FBAFAE0EA2667F6F747B260960A34A02F3B8")]
		public async Task WaterOnlyFramesAreTheDefaultLitPictureOnLandAndGoldenOnWater(string overrides, bool withOverlay, string golden) {
			var frame = EnvironmentResolver.Resolve(new EnvironmentInputs(null, LlsdNotationTests.Fixture(overrides)), message => Assert.Fail(message));
			Assert.That(frame.IsDefault, Is.False);
			// The frame's sky is the default's, so its haze is the default's (ADR 0049: the default hazes too, nothing is skipped).
			var look = new EnvironmentLook(frame, SceneLights.None);
			var standard = new Haze(EnvironmentFrame.Default);
			Assert.That(look.Haze.Scale, Is.EqualTo(standard.Scale));
			Assert.That(look.Haze.Offset, Is.EqualTo(standard.Offset));
			var folder = System.IO.Directory.CreateTempSubdirectory("anax-environment-golden-");
			try {
				string overlay = withOverlay ? EnvironmentScene.WriteOverlay(folder.FullName) : null;
				using var image = await RenderAsync(frame, EnvironmentScene.Islands(), EnvironmentScene.IslandPrims(), overlay);
				using var reference = await RenderAsync(EnvironmentFrame.Default, EnvironmentScene.Islands(), EnvironmentScene.IslandPrims(), overlay);
				var terrain = EnvironmentScene.Islands();
				for (int y = 0; y < 256; ++y)
					for (int x = 0; x < 256; ++x)
						if (terrain.GetBlendedHeight(x, 255 - y) > EnvironmentScene.WaterHeight && terrain.GetBlendedHeight(Math.Min(255, x + 0.5), Math.Min(255, 255.5 - y)) > EnvironmentScene.WaterHeight)
							Assert.That(image.Bitmap.GetPixel(x, y), Is.EqualTo(reference.Bitmap.GetPixel(x, y)), $"land {x},{y}");
				Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(golden));
				if (withOverlay) {
					// ADR 0049: WaterOverlay applies only with environments disabled, so the overlaid render is the plain one.
					using var plain = await RenderAsync(frame, EnvironmentScene.Islands(), EnvironmentScene.IslandPrims());
					Assert.That(EnvironmentScene.Hash(plain), Is.EqualTo(golden));
				}
			} finally { folder.Delete(true); }
		}

		/// <summary>
		/// Pixel hashes of the review scenes (see <see cref="ReviewImages"/>), captured only after the images were inspected. They are
		/// a tripwire for unintended change; an intended change to the effects regenerates them together with a fresh look at the images.
		/// E4 (ADR 0035) regenerated noon, dusk, moonlit and the two lit-water strips, whose frames have a sun or moon up that structures
		/// and terrain now shade; night and the dense fog are unchanged. ADR 0043 re-recorded the water-only strip (strip-a) after inspection: its frame has the default's lighting, which is now lit, so land shows the default sun's hillshade. The earlier values stay in
		/// <see cref="ShadowlessReviewGoldens"/> as the shadows-off pictures. ADR 0049 re-recorded every one after the before/after images were
		/// inspected: the light is absolute (no normalization to the default sky), the default sky's haze applies, the moon lights with the
		/// sunlight colour and the sky gamma is the display step's, so every scene is darker and warmer by day and the lamps relatively brighter. ADR 0065 re-recorded every one, and the shadowless set, after inspecting the images: the
		/// land is the viewer's terrain composition over the default terrain colours (noise-blended bands instead of HSV bands).
		/// </summary>
		private static readonly Dictionary<string, string> ReviewGoldens = new() {
			["noon"] = "B8D99D250144AD4717BFCA82CFAFAC1D2F17D1A1BA2ADF14129FF62D225C6093",
			["dusk"] = "BDDAFBE6A31352E9B4AFBA04F447E3EE91652BA03B1761109C81AB61653E6A7F",
			["night"] = "F906F64BD0DD7257830537C79319BC86F961DB9243FAA8B52AD447CBA6B4AB5B",
			["moonlit"] = "94DF0F23649F18F165C3566347EB6D02DE71C5CAD2F87F9DB687D5B3BFE5F7B9",
			["fog"] = "1B664AB5676E8063903182B1D08055F8D6F603E1E78E3A27BC4BC4ADA901FDE3",
			["strip-a"] = "22887AA4D58A563334C70BB2752CA47EA51552F0642BA33AD81CBEC385C3EDE6",
			["strip-b"] = "9794CCBB7B2B7B32E04AE151DC518D4E75DA400846B5B445BC66F662CC6E8A36",
			["strip-c"] = "A2FA00AAB27E4A9F4176B156C18554DD1A53E921F365E6B26D2FFE1ED232435C",
		};

		/// <summary>What the review scenes render with E4's shadows switched off (first recorded by ADR 0034, before E4; re-recorded by ADR 0049 with
		/// the absolute light), and still what they render with them on whenever the frame has no up and bright light body.</summary>
		private static readonly Dictionary<string, string> ShadowlessReviewGoldens = new() {
			["noon"] = "46B56E9589262B7E1D129C78FDDC6DB1DD29278AD9F4A4649C85A21BC3FB858B",
			["dusk"] = "231862AD85FB85FD0BB2BF2C55071C5339A84A796FDAABB3FD2EF98E3F1EBFBD",
			["night"] = "F906F64BD0DD7257830537C79319BC86F961DB9243FAA8B52AD447CBA6B4AB5B",
			["moonlit"] = "516E84BD4C6BDFBE15D90903ABA17E19F03535518D4902C1507CB9C348690093",
			["fog"] = "1B664AB5676E8063903182B1D08055F8D6F603E1E78E3A27BC4BC4ADA901FDE3",
		};

		internal static string EarlierReviewHash(string name) => ShadowlessReviewGoldens[name];

		/// <summary>The scene and frames of <see cref="ReviewImages"/> that carry a light-body frame of their own (no water-only variants).</summary>
		internal static (Terrain Terrain, Prim[] Prims, Dictionary<string, EnvironmentFrame> Frames) ReviewScene() {
			var terrain = EnvironmentScene.Islands();
			return (terrain, ReviewPrims(terrain), new Dictionary<string, EnvironmentFrame> {
				["noon"] = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(62), SunlightColor = new Vec3(1.1, 1.05, 0.95) }),
				["dusk"] = TestFrames.Fixed(Dusk),
				["night"] = TestFrames.PitchBlack(),
				["moonlit"] = TestFrames.Moonlit(0.6),
				["fog"] = TestFrames.DenseFog(0.0025, 3, 0.45),
			});
		}

		// ---- review images

		private static SkySettings Dusk(SkySettings s) => s with {
			SunRotation = TestFrames.Sun(7), SunlightColor = new Vec3(1.4, 0.8, 0.45), Ambient = new Vec3(0.45, 0.4, 0.5), HazeHorizon = 0.5,
			BlueHorizon = new Vec3(0.7, 0.45, 0.4),
		};

		private static Prim[] ReviewPrims(Terrain terrain) {
			float Ground(double x, double y) => (float)terrain.GetBlendedHeight(x, y);
			return EnvironmentScene.IslandPrims().Concat(new[] {
				Box(100, 60, Ground(100, 60) + 7, new Color4(0.6f, 0.6f, 0.6f, 1f), size: 5, extraParams: Lamp(15, 0.6f)),
				Box(215, 90, Ground(215, 90) + 7, new Color4(0.6f, 0.6f, 0.6f, 1f), size: 5, extraParams: ExtraParamsLightTests.LightBlob(255, 150, 60, 255, 14, 0, 0.7f)),
				Box(40, 190, Ground(40, 190) + 1, new Color4(0.2f, 0.9f, 0.3f, 1f), size: 16, fullbright: true),
				Box(190, 215, Ground(190, 215) + 1, new Color4(0.9f, 0.3f, 0.9f, 1f), size: 16, glow: 0.5f),
				Box(120, 170, Ground(120, 170) + 1, new Color4(0.85f, 0.85f, 0.85f, 1f), size: 20),
			}).ToArray();
		}

		private static void Save(string name, params DirectBitmap[] images) {
			using var strip = new SKBitmap(256 * images.Length, 256);
			using (var canvas = new SKCanvas(strip))
				for (int i = 0; i < images.Length; ++i) canvas.DrawBitmap(images[i].Bitmap, 256 * i, 0);
			Fixtures.Review(name, strip);
		}

		[Test]
		public async Task ReviewImages() {
			var terrain = EnvironmentScene.Islands();
			var prims = ReviewPrims(terrain);
			var water = WaterSettings.Create(new Vec3(0.08, 0.3, 0.3), 1.5);
			var frames = new Dictionary<string, EnvironmentFrame> {
				["noon"] = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(62), SunlightColor = new Vec3(1.1, 1.05, 0.95) }),
				["dusk"] = TestFrames.Fixed(Dusk),
				["night"] = TestFrames.PitchBlack(),
				["moonlit"] = TestFrames.Moonlit(0.6),
				["fog"] = TestFrames.DenseFog(0.0025, 3, 0.45),
			};
			using var today = await RenderAsync(null, terrain, prims);
			Fixtures.Review("environment-default.png", today.Bitmap);
			var rendered = new Dictionary<string, DirectBitmap>();
			var hashes = new Dictionary<string, string>();
			try {
				foreach (var (name, frame) in frames) {
					Assert.That(frame.IsDefault, Is.False, name);
					rendered[name] = await RenderAsync(frame, terrain, prims);
					Fixtures.Review($"environment-{name}.png", rendered[name].Bitmap);
					Assert.That(EnvironmentScene.Hash(rendered[name]), Is.Not.EqualTo(EnvironmentScene.Hash(today)), name);
					hashes[name] = EnvironmentScene.Hash(rendered[name]);
				}
				// Water alone, then the same water under a low sun, then under fog.
				var waterOnly = TestFrames.Edited(water: _ => water);
				var duskWater = TestFrames.Fixed(Dusk, _ => water);
				var fogWater = TestFrames.Edited(sky => sky with { HazeDensity = 2.5, DensityMultiplier = 0.0015, DistanceMultiplier = 1.5, HazeHorizon = 0.45 }, _ => water);
				using var a = await RenderAsync(waterOnly, terrain, prims);
				using var b = await RenderAsync(duskWater, terrain, prims);
				using var c = await RenderAsync(fogWater, terrain, prims);
				Save("environment-water-fog-strip.png", a, b, c);
				Assert.That(EnvironmentScene.Hash(a), Is.Not.EqualTo(EnvironmentScene.Hash(b)));
				Assert.That(EnvironmentScene.Hash(b), Is.Not.EqualTo(EnvironmentScene.Hash(c)));
				hashes["strip-a"] = EnvironmentScene.Hash(a); hashes["strip-b"] = EnvironmentScene.Hash(b); hashes["strip-c"] = EnvironmentScene.Hash(c);
				foreach (var (name, golden) in ReviewGoldens)
					Assert.That(hashes[name], Is.EqualTo(golden), $"{name}; all hashes: {string.Join(' ', hashes.Select(h => h.Key + '=' + h.Value))}");
			} finally { foreach (var image in rendered.Values) image.Dispose(); }
		}
	}
}
