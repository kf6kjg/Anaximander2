using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering {
	/// <summary>
	/// What shades the glint (ADR 0050 amendment): the sun's (or moon's) glitter on water is multiplied by E4's lit share at the water surface, as
	/// the viewer multiplies it by its sun shadow map (<c>waterF.glsl</c> 248-253, 323). Structures above the water shade it, submerged ones do not,
	/// and the shadow's soft edge passes through.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class WaterGlintShadowTests {
		private const double WaterHeight = 20;
		// The sun in the east, high enough for glints (a wave normal tilted 12.5 degrees toward it) and low enough for an 80 m tower to throw
		// about 37 m of shadow west across the water.
		private static readonly EnvironmentFrame Frame = EnvironmentShadowTests.SunAt(65, 0);
		private static Terrain Deep() => Fixtures.Terrain((_, _) => -4000, water: WaterHeight);

		private static async Task<DirectBitmap> RenderAsync(params Prim[] prims) {
			await using var cache = WaterTestMaps.Cache();
			var image = new DirectBitmap(256, 256);
			try {
				await new OBBRenderer(EnvironmentScene.Config(), cache).RenderAsync(Deep(), new Vector2(1000, 1000), prims, image, CancellationToken.None,
					Frame, Array.Empty<PrimLight>());
				return image;
			} catch { image.Dispose(); throw; }
		}

		private static SKColor At(DirectBitmap image, int x, int y) => image.Bitmap.GetPixel(x, 255 - y);

		/// <summary>The surface pass's arithmetic for the pixel of a 256 px tile at region (x, y) over bottomless water, with a given lit share.</summary>
		private static SKColor Expected(int x, int y, double lit) {
			var surface = new WaterSurface(Frame, WaterTestMaps.Ripples());
			var deep = WaterFog.Deep(Frame);
			var refracted = new Vec3(WaterFog.SrgbToLinear(deep.Red / 255d), WaterFog.SrgbToLinear(deep.Green / 255d), WaterFog.SrgbToLinear(deep.Blue / 255d));
			long px = 1000L * 256 + x, py = 1000L * 256 + y;
			var mean = WaterSurfacePass.FootprintMean(surface, px, py, 1, px, py, WaterSurfacePass.SamplesPerAxis(1), refracted, lit);
			return new Haze(Frame).Apply(new SKColor(WaterSurface.Encode(mean.X), WaterSurface.Encode(mean.Y), WaterSurface.Encode(mean.Z)));
		}

		private static bool Between(SKColor c, SKColor low, SKColor high) =>
			c.Red >= Math.Min(low.Red, high.Red) && c.Red <= Math.Max(low.Red, high.Red) && c.Green >= Math.Min(low.Green, high.Green)
			&& c.Green <= Math.Max(low.Green, high.Green) && c.Blue >= Math.Min(low.Blue, high.Blue) && c.Blue <= Math.Max(low.Blue, high.Blue);

		[Test]
		public async Task ATowerAboveTheWaterShadesTheGlintAndOnlyTheGlint() {
			// A 10 x 10 m tower from just under the surface to 80 m above it, at x 145..155.
			var tower = EnvironmentShadowTests.Tower(150, 128, 19, 10, 10, 81, new Color4(0.6f, 0.6f, 0.6f, 1f));
			using var shaded = await RenderAsync(tower);
			using var open = await RenderAsync();
			int glints = 0, umbra = 0;
			for (int y = 125; y <= 131; ++y)
				for (int x = 115; x <= 140; ++x) {
					var dark = Expected(x, y, 0); var bright = Expected(x, y, 1);
					// Without the tower the pixel is the full surface, glints included ...
					Assert.That(At(open, x, y), Is.EqualTo(bright), $"open {x},{y}");
					if (bright.Red + bright.Green + bright.Blue >= dark.Red + dark.Green + dark.Blue + 6) ++glints;
					// ... and in the tower's umbra the glitter alone is gone: refraction and reflection stay.
					Assert.That(At(shaded, x, y), Is.EqualTo(dark), $"umbra {x},{y}");
					++umbra;
				}
			Assert.That(glints, Is.GreaterThan(3), "the open water glints where the shadow will fall");
			Assert.That(umbra, Is.EqualTo(26 * 7));
			// Outside the shadow (east of the tower, and well north and south of it) nothing changes.
			foreach (var (x, y) in new[] { (170, 128), (200, 100), (128, 160), (128, 96), (60, 128) })
				Assert.That(At(shaded, x, y), Is.EqualTo(At(open, x, y)), $"lit {x},{y}");
			// The soft edge (E4's smoothstep at the shadow's tip and sides, HeightShadowTests) lies between the two: every pixel around the shadow is
			// between its unlit and its fully lit surface; the glitter is linear in the lit share (TheGlitterScalesWithTheLitShare...).
			int partial = 0;
			for (int y = 120; y <= 136; ++y)
				for (int x = 95; x <= 144; ++x) {
					var c = At(shaded, x, y); var dark = Expected(x, y, 0); var bright = Expected(x, y, 1);
					Assert.That(Between(c, dark, bright), Is.True, $"edge {x},{y}: {c} not between {dark} and {bright}");
					if (c != dark && c != bright) ++partial;
				}
			TestContext.Out.WriteLine($"{partial} pixels around the shadow are partly lit and glinting");
			Fixtures.Review("water-glint-shadow.png", shaded.Bitmap);
		}

		[Test]
		public async Task ASubmergedPillarCastsNoGlintShadow() {
			// The same footprint, top 1 m under the surface: E4 clamps the caster field to the water, so nothing shades the water surface.
			var pillar = EnvironmentShadowTests.Tower(150, 128, -40, 10, 10, 59, new Color4(0.6f, 0.6f, 0.6f, 1f));
			using var submerged = await RenderAsync(pillar);
			using var open = await RenderAsync();
			// Beyond the refraction's reach of the pillar (a few metres), the water where the tower's shadow fell is exactly the open water.
			for (int y = 125; y <= 131; ++y)
				for (int x = 110; x <= 138; ++x) Assert.That(At(submerged, x, y), Is.EqualTo(At(open, x, y)), $"{x},{y}");
		}

		[Test]
		public void TheGlitterScalesWithTheLitShareAndFollowsTheMoonAtNight() {
			var surface = new WaterSurface(Frame, WaterTestMaps.Ripples());
			var refracted = new Vec3(0.01, 0.02, 0.03);
			// A wave normal halfway between the sun and straight up glints; the glitter is linear in the lit share (below the clamp).
			var light = Frame.LightDirection;
			var half = (light + new Vec3(0, 0, 1)).Normalized();
			var w = half * 2; // wavef is (w1 + 0.4 w2 + 0.6 w3) / 2, so equal layers of 2 * half give wavef = half
			var none = surface.Shade(refracted, w, w, w, WaterSurface.Combine(w, w, w), 0);
			var full = surface.Shade(refracted, w, w, w, WaterSurface.Combine(w, w, w), 1);
			var part = surface.Shade(refracted, w, w, w, WaterSurface.Combine(w, w, w), 0.3);
			Assert.That(full.X, Is.GreaterThan(none.X + 0.01));
			if (full.X < 1) Assert.That(part.X, Is.EqualTo(none.X + (full.X - none.X) * 0.3).Within(1e-9));
			// At night the moon is the light body: its direction places the glint and the sunlight colour lights it (ADR 0049), shadowed the same way.
			var night = TestFrames.Fixed(s => s with { SunRotation = TestFrames.Sun(-30), MoonRotation = TestFrames.Body(60, 90),
				SunlightColor = new Vec3(0.4, 0.45, 0.7) });
			Assert.That(night.LightDirection, Is.EqualTo(night.MoonDirection));
			var moonlit = new WaterSurface(night, WaterTestMaps.Ripples());
			var toMoon = (night.MoonDirection + new Vec3(0, 0, 1)).Normalized() * 2;
			var glint = moonlit.Shade(refracted, toMoon, toMoon, toMoon, WaterSurface.Combine(toMoon, toMoon, toMoon), 1);
			var dark = moonlit.Shade(refracted, toMoon, toMoon, toMoon, WaterSurface.Combine(toMoon, toMoon, toMoon), 0);
			Assert.That(glint.Z, Is.GreaterThan(dark.Z + 0.001));
			// The cloud shadow does not touch the glitter (the viewer's sunlit carries no cloud term).
			var cloudy = new WaterSurface(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(65, 0), CloudShadow = 1 }), WaterTestMaps.Ripples());
			var clear = new WaterSurface(TestFrames.Fixed(s => s with { SunRotation = TestFrames.Body(65, 0), CloudShadow = 0 }), WaterTestMaps.Ripples());
			Assert.That(cloudy.Glitter(half), Is.EqualTo(clear.Glitter(half)));
		}
	}
}
