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
	/// ADR 0051 against a real region render: a ring tile continues a bottomless default region's water across the coast as the region's own
	/// pixels continue each other (the waves at global coordinates), deterministically; the far tile in its place would not.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class OceanRingRenderTests {
		private static double Diff(SKColor a, SKColor b) => (Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue)) / 3.0;
		private static double Lum(SKColor c) => c.Red + c.Green + c.Blue;

		private static (double Step, double Correlation) Pair(Func<int, SKColor> a, Func<int, SKColor> b, int n) {
			double step = 0, sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
			for (int i = 0; i < n; ++i) {
				var u = a(i); var v = b(i);
				step += Diff(u, v);
				double x = Lum(u), y = Lum(v);
				sa += x; sb += y; saa += x * x; sbb += y * y; sab += x * y;
			}
			double cov = sab / n - sa / n * (sb / n), va = saa / n - sa * sa / n / n, vb = sbb / n - sb * sb / n / n;
			return (step / n, cov / Math.Sqrt(Math.Max(va * vb, 1e-12)));
		}

		[TestCase(512)]
		public async Task ARingTileContinuesARegionsWaterAcrossTheCoast(int p) {
			var config = EnvironmentScene.Config();
			config.MapTileInfo.PixelScale = p;
			await using var cache = WaterTestMaps.Cache();
			using var generator = new TileGenerator(config, cache, EnvironmentSwitch.FromSetting(true));
			using var region = new DirectBitmap(p, p);
			await new OBBRenderer(config, cache).RenderAsync(Fixtures.Terrain((_, _) => -4000, water: 20), new Vector2(1000, 1000), Array.Empty<Prim>(),
				region, CancellationToken.None, EnvironmentFrame.Default);
			using var ring = await generator.RenderRingTileAsync((1001, 1000), new[] { (1000, 1000) });
			using var again = await generator.RenderRingTileAsync((1001, 1000), new[] { (1000, 1000) });
			Assert.That(again.Bitmap.Bytes, Is.EqualTo(ring.Bitmap.Bytes), "byte-identical on re-render");
			using var far = await generator.GenerateOceanTileAsync(true);
			var r = region.Bitmap; var g = ring.Bitmap; var f = far.Bitmap;
			// The coast: the region's east column against the ring tile's west column.
			var coast = Pair(y => r.GetPixel(p - 1, y), y => g.GetPixel(0, y), p);
			// Interior neighbours on either side of the coast.
			var inRegion = Enumerable.Range(p - 9, 8).Select(x => Pair(y => r.GetPixel(x, y), y => r.GetPixel(x + 1, y), p)).ToArray();
			var inRing = Enumerable.Range(0, 8).Select(x => Pair(y => g.GetPixel(x, y), y => g.GetPixel(x + 1, y), p)).ToArray();
			var interior = inRegion.Concat(inRing).ToArray();
			// What the far tile would have given there (the ocean tile at the coast, ADR 0050 amendment had one colour; a repeating tile would not continue).
			var farCoast = Pair(y => r.GetPixel(p - 1, y), y => f.GetPixel(0, y), p);
			TestContext.Out.WriteLine($"{p} px: coast step {coast.Step:F3} correlation {coast.Correlation:F3}; interior steps {interior.Min(s => s.Step):F3}.."
				+ $"{interior.Max(s => s.Step):F3}, correlations {interior.Min(s => s.Correlation):F3}..{interior.Max(s => s.Correlation):F3}; "
				+ $"far tile at the coast step {farCoast.Step:F3} correlation {farCoast.Correlation:F3}");
			Assert.That(coast.Step, Is.InRange(interior.Min(s => s.Step), interior.Max(s => s.Step)));
			Assert.That(coast.Correlation, Is.InRange(interior.Min(s => s.Correlation), interior.Max(s => s.Correlation)));
			Assert.That(farCoast.Correlation, Is.LessThan(interior.Min(s => s.Correlation)), "the far tile alone would leave a seam at the coast");
			// Near the coast the ring tile is the region's arithmetic at its own position: its west column is within a level of the real
			// global-coordinate water (weights of at most 0.00002 there).
			Fixtures.Review("ocean-ring-coast-region.png", r);
			Fixtures.Review("ocean-ring-coast-ring.png", g);
			Fixtures.Review("ocean-ring-far.png", f);
		}
	}
}
