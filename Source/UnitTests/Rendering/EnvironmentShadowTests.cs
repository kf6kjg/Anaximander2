using System;
using System.Collections.Generic;
using System.Diagnostics;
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
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>Production-path renders of the environment's cast shadows (E4): ADR 0035.</summary>
	[TestFixture, Category("Rendering")]
	public class EnvironmentShadowTests {
		private static readonly SKColor Black = new(0, 0, 0);
		private static readonly Vec3 Up = new(0, 0, 1);

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));

		/// <summary>A box with a footprint and a height, standing on <paramref name="groundZ"/>.</summary>
		internal static Prim Tower(float x, float y, float groundZ, float width, float depth, float height, Color4 tint, bool fullbright = false) {
			var prim = (Prim)Activator.CreateInstance(typeof(Prim), nonPublic: true);
			Fixtures.Set(prim, "Shape", PrimShape.Box);
			Fixtures.Set(prim, "GroupPosition", new Vector3(x, y, groundZ + height / 2));
			Fixtures.Set(prim, "Rotation", new Quaternion(0, 0, 0, 1));
			Fixtures.Set(prim, "Scale", new Vector3(width, depth, height));
			var entry = new Primitive.TextureEntry(new UUID(Guid.Parse(Texture.BLANK_TEXTURE_ID)));
			entry.DefaultTexture.RGBA = tint;
			entry.DefaultTexture.Fullbright = fullbright;
			Fixtures.Set(prim, "Texture", entry.GetBytes());
			return prim;
		}

		private static Color4 Grey(float alpha = 1f) => new(0.7f, 0.7f, 0.7f, alpha);

		internal static EnvironmentFrame SunAt(double elevation, double azimuth) => TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(elevation, azimuth) });

		internal static async Task<DirectBitmap> RenderAsync(EnvironmentFrame frame, Terrain terrain, IEnumerable<Prim> prims, bool shadows = true,
				IEnumerable<PrimLight> lights = null, int size = 256, string overlay = null, OBBRenderer[] used = null) {
			await using var cache = EmptyCache();
			var image = new DirectBitmap(size, size);
			try {
				// E7's water surface is off: these scenes pin E4 over E1's water; the surface is pinned by WaterSurfaceRenderTests (ADR 0050).
				var renderer = new OBBRenderer(EnvironmentScene.Config(overlay), cache) { CastShadows = shadows, DrawWaterSurface = false };
				await renderer.RenderAsync(terrain, new Vector2(1000, 1000), prims.ToArray(), image, CancellationToken.None, frame, lights ?? Array.Empty<PrimLight>());
				if (used != null) used[0] = renderer;
				return image;
			} catch { image.Dispose(); throw; }
		}

		private static SKColor At(DirectBitmap image, int x, int y) => image.Bitmap.GetPixel(x, image.Height - 1 - y);
		private static double Luma(SKColor c) => 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
		private static Terrain Flat(double height = 30, double water = 20) => Fixtures.Terrain((_, _) => height, water);
		private static readonly SKColor Ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();

		/// <summary>What the whole chain says for a flat terrain pixel of the 256 px tile at world (x, y): the reference function with a given shadow.</summary>
		private static SKColor Expected(EnvironmentFrame frame, int x, int y, double z, double shadow, double? waterDepth = null) =>
			new EnvironmentLook(frame, SceneLights.None).Compose(Ground, waterDepth, new SurfacePoint(x + 0.5, y + 0.5, z, Up, false, shadow, waterDepth ?? 0));

		// ---- land

		[Test]
		public async Task ALowSunCastsATowersShadowOverLandAwayFromTheSunAndLeavesTheRestAsItWas() {
			var frame = SunAt(20, 0);     // The sun in the east, 20 degrees up: 30 m of tower throw a shadow of 30 / tan 20 = 82 m to the west.
			Assert.That(new LightGrade(frame, null).CastsShadows, Is.True);
			var prims = new[] { Tower(128, 128, 30, 10, 10, 30, Grey()) };
			using var shadowed = await RenderAsync(frame, Flat(), prims);
			using var unshadowed = await RenderAsync(frame, Flat(), prims, shadows: false);
			Assert.That(EnvironmentScene.Hash(shadowed), Is.Not.EqualTo(EnvironmentScene.Hash(unshadowed)));

			// Umbra: the direct light is gone, the ambient is not. The pixel is exactly the reference chain with shadow 1.
			foreach (int x in new[] { 120, 100, 80, 60, 50 }) {
				Assert.That(At(shadowed, x, 128), Is.EqualTo(Expected(frame, x, 128, 30, 1)), $"umbra x={x}");
				Assert.That(At(unshadowed, x, 128), Is.EqualTo(Expected(frame, x, 128, 30, 0)), $"lit x={x}");
				Assert.That(Luma(At(shadowed, x, 128)), Is.LessThan(Luma(At(unshadowed, x, 128))), $"x={x}");
			}
			Assert.That(Luma(At(shadowed, 100, 128)), Is.GreaterThan(5), "ambient survives");
			// The tip: shadow runs to 123 - 82 = 41 and not beyond it.
			Assert.That(At(shadowed, 46, 128), Is.EqualTo(Expected(frame, 46, 128, 30, 1)));
			Assert.That(At(shadowed, 36, 128), Is.EqualTo(At(unshadowed, 36, 128)));
			// Everything elsewhere is unchanged: the sunward side, the sides of the shadow and the far field, exactly as unshadowed.
			foreach (var (x, y) in new[] { (140, 128), (200, 128), (240, 128), (100, 150), (100, 105), (60, 200), (128, 200), (128, 60), (20, 20) })
				Assert.That(At(shadowed, x, y), Is.EqualTo(At(unshadowed, x, y)), $"{x},{y}");
			// The shadow is as wide as the tower: 10 m, plus a pixel of edge.
			int width = Enumerable.Range(0, 256).Count(y => At(shadowed, 90, y) != At(unshadowed, y == 0 ? 0 : 90, y) || At(shadowed, 90, y) != At(unshadowed, 90, y));
			Assert.That(width, Is.InRange(9, 12));
			// The tower's own top is lit (it is the highest thing there).
			Assert.That(At(shadowed, 128, 128), Is.EqualTo(At(unshadowed, 128, 128)));
		}

		[Test]
		public async Task ShadowsFollowTheLightsAzimuthInEveryQuadrant() {
			var prims = new[] { Tower(128, 128, 30, 8, 8, 20, Grey()) };
			foreach (var (azimuth, dx, dy) in new[] { (0.0, -1, 0), (90.0, 0, -1), (180.0, 1, 0), (270.0, 0, 1), (45.0, -1, -1), (135.0, 1, -1), (225.0, 1, 1), (315.0, -1, 1) }) {
				var frame = SunAt(25, azimuth);
				using var on = await RenderAsync(frame, Flat(), prims);
				using var off = await RenderAsync(frame, Flat(), prims, shadows: false);
				double length = 20 / Math.Tan(25 * Math.PI / 180);   // 43 m
				double scale = (dx != 0 && dy != 0) ? Math.Sqrt(0.5) : 1;
				// Ten metres down the shadow's axis, past the tower's edge.
				int x = 128 + (int)Math.Round(dx * (4 + 10) * scale), y = 128 + (int)Math.Round(dy * (4 + 10) * scale);
				Assert.That(At(on, x, y), Is.Not.EqualTo(At(off, x, y)), $"azimuth {azimuth}: in the shadow at {x},{y}");
				Assert.That(Luma(At(on, x, y)), Is.LessThan(Luma(At(off, x, y))));
				// The same distance on the sunward side and well beyond the tip: untouched.
				Assert.That(At(on, 128 - (x - 128), 128 - (y - 128)), Is.EqualTo(At(off, 128 - (x - 128), 128 - (y - 128))), $"azimuth {azimuth}: sunward");
				int fx = 128 + (int)Math.Round(dx * (4 + length + 25) * scale), fy = 128 + (int)Math.Round(dy * (4 + length + 25) * scale);
				if (fx is >= 0 and < 256 && fy is >= 0 and < 256) Assert.That(At(on, fx, fy), Is.EqualTo(At(off, fx, fy)), $"azimuth {azimuth}: beyond the tip");
			}
		}

		[Test]
		public async Task ANoonSunHasShortShadowsAndADuskSunLongOnes() {
			var prims = new[] { Tower(128, 128, 30, 10, 10, 30, Grey()) };
			int Extent(DirectBitmap on, DirectBitmap off) => Enumerable.Range(0, 128).Count(i => At(on, 123 - i, 128) != At(off, 123 - i, 128));
			var lengths = new List<int>();
			foreach (double elevation in new[] { 70.0, 45.0, 25.0, 10.0 }) {
				var frame = SunAt(elevation, 0);
				using var on = await RenderAsync(frame, Flat(), prims);
				using var off = await RenderAsync(frame, Flat(), prims, shadows: false);
				int length = Extent(on, off);
				Assert.That(length, Is.EqualTo(Math.Min(30 / Math.Tan(elevation * Math.PI / 180), 123)).Within(3), $"{elevation} degrees");
				lengths.Add(length);
			}
			Assert.That(lengths, Is.Ordered.Ascending);
		}

		[Test]
		public async Task ARidgeShadesItsLeeSideAndTheSunwardSlopeIsNotSelfShadowed() {
			// A north-south ridge 60 m over a 30 m plain, sun low in the west.
			var terrain = Fixtures.Terrain((x, _) => 30 + 40 * Math.Exp(-Math.Pow((x - 100) / 12.0, 2)), water: 0);
			var frame = SunAt(14, 180);
			using var on = await RenderAsync(frame, terrain, Array.Empty<Prim>());
			using var off = await RenderAsync(frame, terrain, Array.Empty<Prim>(), shadows: false);
			Assert.That(At(on, 40, 128), Is.EqualTo(At(off, 40, 128)), "the plain in front of the ridge is lit");
			Assert.That(At(on, 85, 128), Is.EqualTo(At(off, 85, 128)), "the sunward slope is lit");
			Assert.That(Luma(At(on, 130, 128)), Is.LessThan(Luma(At(off, 130, 128))), "the lee is shaded");
			// A 40 m ridge at 14 degrees shades 40 / tan 14 = 160 m beyond the crest, which is the rest of the tile.
			Assert.That(Luma(At(on, 250, 128)), Is.LessThan(Luma(At(off, 250, 128))));
			// A north-south ridge shades the same at every row.
			Assert.That(At(on, 130, 10), Is.EqualTo(At(on, 130, 240)));
		}

		// ---- water

		[Test]
		public async Task ATowerShadowsShallowWaterAndASubmergedPillarDoesNot() {
			var frame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(20, 0) }, w => WaterSettings.Create(new Vec3(0.1, 0.3, 0.3), 2));
			var bed = Flat(17, 20);     // A 3 m deep sheet of water.
			// A platform over the water: its top at 50 m, 30 m over the surface, shadows 30 / tan 20 = 82 m of it.
			var platform = new[] { Tower(128, 128, 48, 10, 10, 2, Grey()) };
			using var on = await RenderAsync(frame, bed, platform);
			using var off = await RenderAsync(frame, bed, platform, shadows: false);
			foreach (int x in new[] { 110, 90, 70, 55 }) {
				Assert.That(At(on, x, 128), Is.EqualTo(Expected(frame, x, 128, 17, 1, waterDepth: 3)), $"shadowed water x={x}");
				Assert.That(At(off, x, 128), Is.EqualTo(Expected(frame, x, 128, 17, 0, waterDepth: 3)), $"sunlit water x={x}");
				Assert.That(Luma(At(on, x, 128)), Is.LessThan(Luma(At(off, x, 128))));
			}
			Assert.That(At(on, 180, 128), Is.EqualTo(At(off, 180, 128)));
			Assert.That(At(on, 20, 128), Is.EqualTo(At(off, 20, 128)), "beyond the tip");

			// A pillar whose top is 0.5 m under the surface does not shade the water; one that pierces the surface does.
			using var sunken = await RenderAsync(frame, bed, new[] { Tower(128, 128, 17, 10, 10, 2.5f, Grey()) });
			using var sunkenOff = await RenderAsync(frame, bed, new[] { Tower(128, 128, 17, 10, 10, 2.5f, Grey()) }, shadows: false);
			Assert.That(EnvironmentScene.Hash(sunken), Is.EqualTo(EnvironmentScene.Hash(sunkenOff)));
			using var piercing = await RenderAsync(frame, bed, new[] { Tower(128, 128, 17, 10, 10, 20, Grey()) });
			using var piercingOff = await RenderAsync(frame, bed, new[] { Tower(128, 128, 17, 10, 10, 20, Grey()) }, shadows: false);
			Assert.That(At(piercing, 100, 128), Is.Not.EqualTo(At(piercingOff, 100, 128)));
			// 17 m tower over a 20 m surface: top 37, 17 m over the water, shadow 17 / tan 20 = 47 m.
			Assert.That(At(piercing, 100, 128), Is.EqualTo(Expected(frame, 100, 128, 17, 1, waterDepth: 3)));
		}

		[Test]
		public async Task AShadowedSubmergedPixelLosesTheDirectLightBeforeTheWaterFogAndTheHazeStayAfterIt() {
			var frame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(20, 0), HazeDensity = 1.2, DensityMultiplier = 0.0015, HazeHorizon = 0.5 },
				w => WaterSettings.Create(new Vec3(0.1, 0.3, 0.3), 2));
			var look = new EnvironmentLook(frame, SceneLights.None);
			var point = new SurfacePoint(10.5, 10.5, 17, Up, false, 1);
			var lit = look.Light.Shade(Ground, point);
			Assert.That(look.Compose(Ground, 3, point), Is.EqualTo(look.Haze.Apply(WaterFog.Shade(lit, 3, frame))));
			// The fog colour is never dimmed by a shadow: at depth the shadowed and the sunlit pixel converge on it (this frame without haze, which
			// would grey both out).
			var clear = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(20, 0) }, w => WaterSettings.Create(new Vec3(0.1, 0.3, 0.3), 2));
			var plain = new EnvironmentLook(clear, SceneLights.None);
			var deepShadow = plain.Compose(Ground, 80, point);
			var deepLit = plain.Compose(Ground, 80, point with { Shadow = 0 });
			Assert.That(Math.Abs(Luma(deepShadow) - Luma(deepLit)), Is.LessThan(1.0));
			var shallowShadow = plain.Compose(Ground, 0.5, point);
			var shallowLit = plain.Compose(Ground, 0.5, point with { Shadow = 0 });
			Assert.That(Luma(shallowShadow), Is.LessThan(Luma(shallowLit) - 5));
		}

		// ---- night, lights, emissive

		[Test]
		public async Task ANightWithNoLightBodyHasNoShadowsAndItsLampsAreUnaffected() {
			var night = TestFrames.PitchBlack();
			var prims = new[] { Tower(128, 128, 30, 10, 10, 30, Grey()), Tower(60, 60, 30, 6, 6, 3, new Color4(0.8f, 0.2f, 0.2f, 1f)) };
			var lamp = new[] { EnvironmentLightTests.LightOnly(100, 140, 36, ExtraParamsLightTests.LightBlob(255, 255, 255, 255, 12, 0, 0.5f)) };
			using var on = await RenderAsync(night, Flat(), prims, lights: lamp);
			using var off = await RenderAsync(night, Flat(), prims, shadows: false, lights: lamp);
			Assert.That(EnvironmentScene.Hash(on), Is.EqualTo(EnvironmentScene.Hash(off)));
			Assert.That(Luma(At(on, 100, 140 - 6)), Is.GreaterThan(0), "the lamp lights its surroundings");
		}

		[Test]
		public async Task TheMoonCastsShadowsButItsShadowsLeavePrimLightsAlone() {
			var moonlit = TestFrames.Fixed(sky => sky with {
				SunRotation = TestFrames.Body(-40, 0), MoonRotation = TestFrames.Body(30, 0), SunlightColor = new Vec3(0.4, 0.45, 0.7),
				Ambient = new Vec3(0.02, 0.025, 0.05), MoonBrightness = 0.6, CloudShadow = 0,
			});
			Assert.That(moonlit.SunUp, Is.False);
			Assert.That(moonlit.MoonUp, Is.True);
			var tower = Tower(128, 128, 30, 10, 10, 30, Grey());
			var lamp = new[] { EnvironmentLightTests.LightOnly(100, 128, 34, ExtraParamsLightTests.LightBlob(255, 220, 160, 255, 16, 0, 0.5f)) };
			using var dark = await RenderAsync(moonlit, Flat(), new[] { tower }, lights: Array.Empty<PrimLight>());
			using var darkNoShadow = await RenderAsync(moonlit, Flat(), new[] { tower }, shadows: false, lights: Array.Empty<PrimLight>());
			using var lit = await RenderAsync(moonlit, Flat(), new[] { tower }, lights: lamp);
			using var litNoShadow = await RenderAsync(moonlit, Flat(), new[] { tower }, shadows: false, lights: lamp);
			// The moon in the east at 30 degrees: 30 m of tower shade 52 m to the west, in the moon's own light.
			Assert.That(At(dark, 90, 128), Is.EqualTo(Expected(moonlit, 90, 128, 30, 1)));
			Assert.That(Luma(At(darkNoShadow, 90, 128)), Is.GreaterThan(Luma(At(dark, 90, 128))));
			// The lamp at (100, 128) lights the shadowed ground: the lamp's light is not a shadowed light. Its addition to the shadowed pixel
			// is the same as its addition to the unshadowed one, once the moon's direct term is gone in the first.
			Assert.That(Luma(At(lit, 100, 128 - 6)), Is.GreaterThan(Luma(At(dark, 100, 128 - 6)) + 2), "lamp light in the lamp's own reach");
			Assert.That(Luma(At(lit, 92, 128)), Is.GreaterThan(Luma(At(dark, 92, 128)) + 2), "lamp light inside the shadow");
			Assert.That(Luma(At(lit, 92, 128)), Is.LessThan(Luma(At(litNoShadow, 92, 128))), "but the moon's direct term is still gone there");
			// Outside the lamp's reach, in the shadow, the pixel is moon ambient only.
			Assert.That(At(lit, 60, 128), Is.EqualTo(At(dark, 60, 128)));
		}

		[Test]
		public async Task EmissiveSurfacesIgnoreShadowsAndOrdinaryOnesDoNot() {
			var frame = SunAt(20, 0);
			// Two boxes the same distance west of a tall tower: one fullbright, one ordinary. Their tops (31 m) are under the shadow plane.
			var prims = new[] {
				Tower(128, 128, 30, 10, 10, 30, Grey()),
				Tower(95, 100, 30, 8, 8, 1, new Color4(0.2f, 0.9f, 0.3f, 1f), fullbright: true),
				Tower(95, 156, 30, 8, 8, 1, new Color4(0.2f, 0.9f, 0.3f, 1f)),
			};
			// (95 is 33 m from the tower's west face: the plane there is 60 - 33 * tan 20 = 48 m... the boxes' tops are far below it.)
			using var on = await RenderAsync(frame, Flat(), prims);
			using var off = await RenderAsync(frame, Flat(), prims, shadows: false);
			Assert.That(At(on, 95, 100), Is.EqualTo(At(off, 95, 100)), "fullbright box");
			// Tower at y=128 shades only rows 123..133: the boxes at y=100 and y=156 are beside the shadow, so move them into it for this check.
			var inside = new[] {
				Tower(128, 128, 30, 10, 10, 30, Grey()),
				Tower(95, 128, 30, 8, 8, 1, new Color4(0.2f, 0.9f, 0.3f, 1f), fullbright: true),
				Tower(70, 128, 30, 8, 8, 1, new Color4(0.2f, 0.9f, 0.3f, 1f)),
			};
			using var in1 = await RenderAsync(frame, Flat(), inside);
			using var in0 = await RenderAsync(frame, Flat(), inside, shadows: false);
			Assert.That(At(in1, 95, 128), Is.EqualTo(At(in0, 95, 128)), "fullbright in the shadow keeps its colour");
			Assert.That(Luma(At(in1, 70, 128)), Is.LessThan(Luma(At(in0, 70, 128))), "an ordinary box in the shadow is shaded");
			Assert.That(Luma(At(in1, 70, 128)), Is.GreaterThan(5));
		}

		[Test]
		public async Task ATranslucentOrInvisibleSurfaceDoesNotCastAShadow() {
			var frame = SunAt(20, 0);
			foreach (float alpha in new[] { 0.5f, 0.99f, 0f }) {
				var prims = new[] { Tower(128, 128, 30, 10, 10, 30, Grey(alpha)) };
				using var on = await RenderAsync(frame, Flat(), prims);
				using var off = await RenderAsync(frame, Flat(), prims, shadows: false);
				Assert.That(EnvironmentScene.Hash(on), Is.EqualTo(EnvironmentScene.Hash(off)), $"alpha {alpha}");
			}
			// An opaque one does.
			var solid = new[] { Tower(128, 128, 30, 10, 10, 30, Grey()) };
			using var s1 = await RenderAsync(frame, Flat(), solid);
			using var s0 = await RenderAsync(frame, Flat(), solid, shadows: false);
			Assert.That(EnvironmentScene.Hash(s1), Is.Not.EqualTo(EnvironmentScene.Hash(s0)));
		}

		// ---- identity, order, determinism

		[Test]
		public async Task DisabledIsByteIdenticalWhetherOrNotShadowsAreOnAndEveryEnabledFrameCastsIncludingTheDefault() {
			var prims = EnvironmentScene.IslandPrims().Concat(new[] { Tower(60, 150, 30, 10, 10, 40, Grey()) }).ToArray();
			var waterOnly = TestFrames.Edited(water: w => WaterSettings.Create(new Vec3(0.3, 0.1, 0.1), 5));
			var hazeOnly = TestFrames.Edited(sky => sky with { HazeHorizon = 0.5, BlueHorizon = new Vec3(0.7, 0.45, 0.4) });
			// Enabled = false: no frame, no sweep, the old picture whatever the seam says.
			using (var on = await RenderAsync(null, EnvironmentScene.Islands(), prims))
			using (var off = await RenderAsync(null, EnvironmentScene.Islands(), prims, shadows: false))
				Assert.That(EnvironmentScene.Hash(on), Is.EqualTo(EnvironmentScene.Hash(off)), "disabled");
			// ADR 0043: the default, and frames that differ from it only in water or haze, are lit by the default sun and cast like any other.
			foreach (var frame in new EnvironmentFrame[] { EnvironmentFrame.Default, waterOnly, hazeOnly }) {
				Assert.That(new LightGrade(frame, null).CastsShadows, Is.True);
				using var on = await RenderAsync(frame, EnvironmentScene.Islands(), prims);
				using var off = await RenderAsync(frame, EnvironmentScene.Islands(), prims, shadows: false);
				Assert.That(EnvironmentScene.Hash(on), Is.Not.EqualTo(EnvironmentScene.Hash(off)), frame.IsDefault ? "default" : "default-lit");
			}
			// The sweep runs for the default frame and not for a disabled render.
			var used = new OBBRenderer[1];
			using (var image = await RenderAsync(null, EnvironmentScene.Islands(), prims, used: used)) Assert.That(used[0].LastShadowMilliseconds, Is.Zero);
		}

		[Test]
		public async Task TheShadowedPictureIsDeterministicAndIndependentOfPrimOrderAndOfConcurrency() {
			var frame = SunAt(18, 215);
			var terrain = EnvironmentScene.Islands();
			var prims = EnvironmentScene.IslandPrims().Concat(new[] { Tower(60, 150, 40, 10, 10, 40, Grey()), Tower(200, 60, 40, 12, 6, 25, Grey()) }).ToArray();
			using var first = await RenderAsync(frame, terrain, prims);
			string hash = EnvironmentScene.Hash(first);
			using var reversed = await RenderAsync(frame, terrain, prims.Reverse());
			Assert.That(EnvironmentScene.Hash(reversed), Is.EqualTo(hash));
			var parallel = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ => { using var image = await RenderAsync(frame, EnvironmentScene.Islands(), prims); return EnvironmentScene.Hash(image); }));
			Assert.That(parallel.Distinct().Single(), Is.EqualTo(hash));
		}

		/// <summary>
		/// The E2/E3 pictures of <c>EnvironmentLightTests.ReviewImages</c> without E4: the shadow layer is the only thing this stage adds, so
		/// turning it off must give exactly the hashes recorded before it existed (those that a frame with no sun up never had a shadow in
		/// are unchanged even with it on: see <see cref="ReviewScenesWithAnUpSunHaveShadowsNowAndOthersAreUnchanged"/>).
		/// </summary>
		[Test]
		public async Task WithShadowsOffTheEarlierReviewScenesAreExactlyTheE2E3Pictures() {
			var scenes = ReviewScenes();
			var hashes = new Dictionary<string, string>();
			foreach (var (name, frame) in scenes.Frames) {
				using var image = await RenderAsync(frame, scenes.Terrain, scenes.Prims, shadows: false, lights: EnvironmentLightTests.LightsOf(scenes.Prims));
				hashes[name] = EnvironmentScene.Hash(image);
			}
			foreach (var (name, hash) in hashes)
				Assert.That(hash, Is.EqualTo(EnvironmentLightTests.EarlierReviewHash(name)), $"{name}; all hashes: {string.Join(' ', hashes.Select(h => h.Key + '=' + h.Value))}");
		}

		[Test]
		public async Task ReviewScenesWithAnUpSunHaveShadowsNowAndOthersAreUnchanged() {
			var scenes = ReviewScenes();
			foreach (var (name, frame) in scenes.Frames) {
				using var on = await RenderAsync(frame, scenes.Terrain, scenes.Prims, lights: EnvironmentLightTests.LightsOf(scenes.Prims));
				using var off = await RenderAsync(frame, scenes.Terrain, scenes.Prims, shadows: false, lights: EnvironmentLightTests.LightsOf(scenes.Prims));
				bool casts = new LightGrade(frame, null).CastsShadows;
				TestContext.WriteLine($"{name}: casts shadows {casts}, same picture {EnvironmentScene.Hash(on) == EnvironmentScene.Hash(off)}");
				if (!casts) Assert.That(EnvironmentScene.Hash(on), Is.EqualTo(EnvironmentScene.Hash(off)), name);
			}
		}


		[Test]
		public async Task TheShadowsLengthInMetresIsTheSameAtOtherPixelScales() {
			var frame = SunAt(30, 0);
			var prims = new[] { Tower(128, 128, 30, 10, 10, 20, Grey()) };
			foreach (int size in new[] { 128, 256, 512 }) {
				double pitch = 256.0 / size;
				using var on = await RenderAsync(frame, Flat(), prims, size: size);
				using var off = await RenderAsync(frame, Flat(), prims, shadows: false, size: size);
				int row = size / 2, tower = (int)(123 / pitch);
				int count = Enumerable.Range(0, tower).Count(x => on.Bitmap.GetPixel(tower - x, row) != off.Bitmap.GetPixel(tower - x, row));
				Assert.That(count * pitch, Is.EqualTo(20 / Math.Tan(30 * Math.PI / 180)).Within(3 * pitch + 1), $"{size} px");
			}
		}

		[Test]
		public async Task ABusyHighResolutionTileKeepsTheShadowWorkBounded() {
			var rng = new Random(21);
			var prims = Enumerable.Range(0, 400).Select(i => Tower(10 + (float)rng.NextDouble() * 236, 10 + (float)rng.NextDouble() * 236, 30,
				3 + i % 6, 3 + i % 5, 5 + i % 40, Grey())).ToArray();
			var frame = SunAt(12, 215);
			foreach (int size in new[] { 512, 1024 }) {
				var used = new OBBRenderer[1];
				var watch = Stopwatch.StartNew();
				using var on = await RenderAsync(frame, Flat(), prims, size: size, used: used);
				long total = watch.ElapsedMilliseconds;
				watch.Restart();
				using var off = await RenderAsync(frame, Flat(), prims, shadows: false, size: size);
				long without = watch.ElapsedMilliseconds;
				TestContext.WriteLine($"{size} px tile, 400 towers: {total} ms with shadows (field and plane {used[0].LastShadowMilliseconds} ms), {without} ms without");
				Assert.That(EnvironmentScene.Hash(on), Is.Not.EqualTo(EnvironmentScene.Hash(off)));
				// A loose bound: the field is the picture's opaque pass again and the sweep is one pass over the pixels.
				Assert.That(used[0].LastShadowMilliseconds, Is.LessThan(size == 1024 ? 20_000 : 5_000));
			}
		}

		// ---- review images

		private static Prim[] ReviewTowers(Terrain terrain) {
			float Ground(double x, double y) => (float)terrain.GetBlendedHeight(x, y);
			return EnvironmentScene.IslandPrims().Concat(new[] {
				Tower(40, 200, Ground(40, 200), 8, 8, 30, Grey()),
				Tower(90, 170, Ground(90, 170), 6, 6, 24, new Color4(0.9f, 0.85f, 0.6f, 1f)),
				Tower(70, 70, Ground(70, 70), 10, 10, 35, Grey()),
				Tower(200, 60, 44, 16, 14, 2, new Color4(0.8f, 0.3f, 0.3f, 1f)),                     // A roof 46 m up, over deep water.
				Tower(215, 150, Ground(215, 150), 6, 6, 40, Grey()),                                 // A pier rising out of the sea.
				Tower(150, 200, Ground(150, 200), 5, 5, 30, new Color4(0.5f, 0.7f, 0.9f, 1f)),
				Tower(125, 112, Ground(125, 112) - 1, 6, 6, 4, new Color4(0.9f, 0.9f, 0.2f, 1f), fullbright: true),
			}).ToArray();
		}

		private static void SaveStrip(string name, params DirectBitmap[] images) {
			using var strip = new SKBitmap(images.Sum(i => i.Width), images[0].Height);
			using (var canvas = new SKCanvas(strip)) {
				int x = 0;
				foreach (var image in images) { canvas.DrawBitmap(image.Bitmap, x, 0); x += image.Width; }
			}
			Fixtures.Review(name, strip);
		}

		private static EnvironmentFrame Dusk() => TestFrames.Fixed(s => s with {
			SunRotation = TestFrames.Body(8, 200), SunlightColor = new Vec3(1.5, 0.9, 0.5), Ambient = new Vec3(0.25, 0.22, 0.3), HazeHorizon = 0.5,
			BlueHorizon = new Vec3(0.7, 0.45, 0.4),
		}, w => WaterSettings.Create(new Vec3(0.08, 0.3, 0.3), 1.5));

		/// <summary>Pixel hashes of the review scenes, recorded only after the images were inspected: a tripwire, regenerated with a new look at the images
		/// (last by ADR 0065, the viewer's terrain composition).</summary>
		private static readonly Dictionary<string, string> ReviewGoldens = new() {
			["low-sun"] = "E97F6A875A1F64A8220FF37E1B418866DFD1F0092EFBCDC559A35DFA02E5B2E5",
			["noon"] = "27067E829C6FF79B47D2C1BC9FCD87F6544B59AA78C46B11D918BC641C441D80",
			["dusk"] = "DDF3D71BD06EE58A9E98407BCA8973C6452E1A430A5FB2C95D09AF1DC80E1AB1",
			["hill"] = "824D39F81A1FCEC36812D385A39944C116957D62A3A7261112054B0E167800DF",
		};

		[Test]
		public async Task ReviewImages() {
			var terrain = EnvironmentScene.Islands();
			var prims = ReviewTowers(terrain);
			var water = WaterSettings.Create(new Vec3(0.08, 0.3, 0.3), 1.5);
			var frames = new Dictionary<string, EnvironmentFrame> {
				["low-sun"] = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(22, 140) }, _ => water),
				["noon"] = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(68, 140), SunlightColor = new Vec3(1.1, 1.05, 0.95) }, _ => water),
				["dusk"] = Dusk(),
			};
			var hashes = new Dictionary<string, string>();
			using var today = await RenderAsync(null, terrain, prims);
			Fixtures.Review("environment-shadow-default.png", today.Bitmap);
			foreach (var (name, frame) in frames) {
				using var on = await RenderAsync(frame, terrain, prims);
				using var off = await RenderAsync(frame, terrain, prims, shadows: false);
				Assert.That(EnvironmentScene.Hash(on), Is.Not.EqualTo(EnvironmentScene.Hash(off)), name);
				Fixtures.Review($"environment-shadow-{name}.png", on.Bitmap);
				if (name == "low-sun") SaveStrip("environment-shadow-low-sun-compare.png", off, on);
				hashes[name] = EnvironmentScene.Hash(on);
			}
			// A hill that shades its own lee: rolling hills at 12 degrees from the west-south-west, no prims at all.
			var hills = Fixtures.Terrain((x, y) => 25 + 36 * Math.Exp(-(Math.Pow(x - 90, 2) + Math.Pow(y - 150, 2)) / 900.0) + 26 * Math.Exp(-(Math.Pow(x - 175, 2) + Math.Pow(y - 80, 2)) / 1400.0) + 6 * Math.Sin(x / 17.0) * Math.Cos(y / 23.0), water: 0);
			foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) { Fixtures.Set(hills, "Elevation" + corner + "Low", 15d); Fixtures.Set(hills, "Elevation" + corner + "High", 55d); }
			var hillFrame = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(11, 200), SunlightColor = new Vec3(1.5, 0.95, 0.6), Ambient = new Vec3(0.3, 0.28, 0.35) });
			using var hillOn = await RenderAsync(hillFrame, hills, Array.Empty<Prim>());
			using var hillOff = await RenderAsync(hillFrame, hills, Array.Empty<Prim>(), shadows: false);
			Assert.That(EnvironmentScene.Hash(hillOn), Is.Not.EqualTo(EnvironmentScene.Hash(hillOff)));
			Fixtures.Review("environment-shadow-hill.png", hillOn.Bitmap);
			SaveStrip("environment-shadow-hill-compare.png", hillOff, hillOn);
			hashes["hill"] = EnvironmentScene.Hash(hillOn);
			TestContext.WriteLine(string.Join(Environment.NewLine, hashes.Select(h => $"[\"{h.Key}\"] = \"{h.Value}\",")));
			foreach (var (name, golden) in ReviewGoldens)
				Assert.That(hashes[name], Is.EqualTo(golden), $"{name}; all hashes: {string.Join(' ', hashes.Select(h => h.Key + '=' + h.Value))}");
		}

		private static (Terrain Terrain, Prim[] Prims, Dictionary<string, EnvironmentFrame> Frames) ReviewScenes() => EnvironmentLightTests.ReviewScene();
	}
}
