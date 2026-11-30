using System;
using System.Diagnostics;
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
	/// The 4096 px cost of the environment passes (ADR 0049 amendment, review 04 L5). Explicit: run on purpose, once, in Release
	/// (<c>dotnet test -c Release --filter FullyQualifiedName~EnvironmentCostTests</c>); it asserts nothing about time and prints the figures.
	/// </summary>
	[TestFixture, Explicit("A 4096 px timing run, minutes long; run on purpose in Release."), Category("Benchmark")]
	public class EnvironmentCostTests {
		private const int Size = 4096;

		private static Terrain WaterHeavy() => Fixtures.Terrain((x, y) => 8 + 10 * Math.Sin(x / 23.0) * Math.Cos(y / 31.0) - 6, water: 20);
		private static Terrain Land() => Fixtures.Terrain((x, y) => 40 + 16 * Math.Sin(x / 37.0) + 10 * Math.Cos(y / 29.0), water: 20);
		private static Prim[] Towers() => Enumerable.Range(0, 60).Select(i => EnvironmentShadowTests.Tower(10 + (i * 37) % 236, 10 + (i * 61) % 236, 30, 6, 6,
			10 + i % 30, new Color4(0.6f, 0.6f, 0.6f, 1f))).ToArray();

		private static async Task<long> RenderAsync(Terrain terrain, EnvironmentFrame frame, bool surface, Action<OBBRenderer> after = null) {
			await using var cache = WaterTestMaps.Cache();
			var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = surface };
			using var image = new DirectBitmap(Size, Size);
			var clock = Stopwatch.StartNew();
			await renderer.RenderAsync(terrain, new Vector2(1000, 1000), Towers(), image, CancellationToken.None, frame, Array.Empty<PrimLight>());
			long ms = clock.ElapsedMilliseconds;
			after?.Invoke(renderer);
			return ms;
		}

		[Test]
		public async Task MeasureThePassesAt4096Pixels() {
			foreach (var (name, terrain) in new[] { ("water-heavy", (Func<Terrain>)WaterHeavy), ("land", Land) }) {
				long disabled = await RenderAsync(terrain(), null, false);
				long shadowMs = 0;
				long full = await RenderAsync(terrain(), EnvironmentFrame.Default, true, r => shadowMs = r.LastShadowMilliseconds);
				long noSurface = await RenderAsync(terrain(), EnvironmentFrame.Default, false);
				TestContext.Out.WriteLine($"{name}: disabled {disabled} ms; enabled {full} ms (shadow field and sweep {shadowMs} ms); without the water surface {noSurface} ms; surface pass about {full - noSurface} ms");
			}
			// The two per-pixel stages on their own, 4096 x 4096 pixels.
			using var bitmap = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Bgra8888, SKAlphaType.Premul));
			bitmap.Erase(new SKColor(120, 140, 90));
			var haze = new Haze(EnvironmentFrame.Default);
			var clock = Stopwatch.StartNew();
			haze.Apply(bitmap);
			TestContext.Out.WriteLine($"Haze.Apply on {Size} x {Size}: {clock.ElapsedMilliseconds} ms");
			var grade = new LightGrade(EnvironmentFrame.Default, null);
			var rng = new Random(1);
			var normals = Enumerable.Range(0, 1024).Select(_ => new Vec3(rng.NextDouble() - 0.5, rng.NextDouble() - 0.5, 1).Normalized()).ToArray();
			clock.Restart();
			long sum = 0;
			for (int i = 0; i < Size * Size; ++i) sum += grade.Shade(new SKColor(120, 140, 90), new SurfacePoint(1, 1, 1, normals[i & 1023], false)).Red;
			TestContext.Out.WriteLine($"LightGrade.Shade on {Size} x {Size} varying normals: {clock.ElapsedMilliseconds} ms ({sum})");
			clock.Restart();
			var ocean = VoidOcean.Color(EnvironmentFrame.Default, WaterTestMaps.Ripples(rmsSlope: 0.151), pixelScale: 256);
			TestContext.Out.WriteLine($"Void ocean mean at 256 px per region: {clock.ElapsedMilliseconds} ms ({ocean})");
			clock.Restart();
			ocean = VoidOcean.Color(EnvironmentFrame.Default, WaterTestMaps.Ripples(rmsSlope: 0.151), pixelScale: 32);
			TestContext.Out.WriteLine($"Void ocean mean at 32 px per region: {clock.ElapsedMilliseconds} ms ({ocean})");
		}
	}
}
