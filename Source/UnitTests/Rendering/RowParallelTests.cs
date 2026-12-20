using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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
	/// ADR 0085: the per-pixel passes split over rows give the same bytes at any degree. Each scene is drawn at degree 1 (the serial loop), 2 and the
	/// processor count, and every output byte is compared: the classic palette terrain and rasterizer, the viewer terrain with grading, shadows, the
	/// water surface, display and haze (uniform and parcel fields), the PBR scenes, the drape with its water data, and the ocean tiles.
	/// </summary>
	[TestFixture]
	[Category("Rendering")]
	[NonParallelizable] // PassDegree divides the bound by the process-wide count of outer items running (RenderParallelism.Share), which other fixtures' ring and region renders change
	public class RowParallelTests {
		private static readonly int[] Degrees = new[] { 1, 2, System.Environment.ProcessorCount }.Distinct().ToArray();

		private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<StratusAsset>(null));

		private static async Task AssertSameAtEveryDegree(string what, Func<Task<byte[][]>> render) {
			byte[][] serial = null;
			foreach (int degree in Degrees) {
				byte[][] parts;
				using (RenderParallelism.Use(degree)) {
					Assert.That(RenderParallelism.Degree, Is.EqualTo(degree));
					parts = await render();
				}
				if (serial == null) { serial = parts; continue; }
				Assert.That(parts, Has.Length.EqualTo(serial.Length), what);
				for (int part = 0; part < parts.Length; ++part) {
					int first = Mismatch(serial[part], parts[part]);
					Assert.That(first, Is.EqualTo(-1), $"{what}, part {part}: degree {degree} differs from the serial run first at byte {first}");
				}
			}
		}

		private static int Mismatch(byte[] a, byte[] b) {
			if (a.Length != b.Length) return Math.Min(a.Length, b.Length);
			for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return i;
			return -1;
		}

		private static byte[] Bytes<T>(T[] values) where T : struct => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

		private static byte[] Bytes(SKColor[] colours) => Bytes(colours.Select(c => (uint)c).ToArray());

		private static async Task<byte[][]> Render(Func<OBBRenderer> renderer, int size, Func<OBBRenderer, DirectBitmap, Task> draw) {
			using var image = new DirectBitmap(size, size);
			await draw(renderer(), image);
			return new[] { image.Bitmap.Bytes };
		}

		[Test]
		public async Task TheClassicTerrainAndTheRasterizerAreTheSameAtEveryDegree([Values(256, 300)] int size) {
			var folder = Directory.CreateTempSubdirectory("anax-rows-");
			try {
				var config = EnvironmentScene.Config(EnvironmentScene.WriteGradientOverlay(folder.FullName));
				config.MapTileInfo.PixelScale = size; // The overlay is resized to the pixel scale.
				await AssertSameAtEveryDegree($"classic {size}", async () => {
					await using var cache = EmptyCache();
					return await Render(() => new OBBRenderer(config, cache), size, (renderer, image) =>
						renderer.RenderAsync(EnvironmentScene.Islands(), new Vector2(1000, 1000), EnvironmentScene.IslandPrims(), image, CancellationToken.None));
				});
			}
			finally { folder.Delete(true); }
		}

		[Test]
		public async Task TheViewerPassesAreTheSameAtEveryDegree([Values(256, 300)] int size) {
			// Uniform frames (Haze.Apply over the whole tile) and a parcel field (each pixel its cell's frame), with shadows and the water surface on.
			var fields = new (string Name, EnvironmentField Field)[] {
				("default", EnvironmentField.Uniform(EnvironmentFrame.Default)),
				("fog", EnvironmentField.Uniform(TestFrames.DenseFog())),
				("parcels", EnvironmentField.Build(EnvironmentFrame.Default, new[] {
					new ParcelClaim(new Guid("00000000-0000-0000-0000-000000000001"), ParcelFieldTests.Bitmap((x, _) => x >= 32), () => TestFrames.DenseFog()),
					new ParcelClaim(new Guid("00000000-0000-0000-0000-000000000002"), ParcelFieldTests.Bitmap((x, y) => x < 32 && y < 20), () => TestFrames.Moonlit(0.6)),
				}, null)),
			};
			foreach (var (name, field) in fields)
				await AssertSameAtEveryDegree($"{name} {size}", async () => {
					await using var cache = WaterTestMaps.Cache();
					return await Render(() => new OBBRenderer(EnvironmentScene.Config(), cache) { CastShadows = true }, size, (renderer, image) =>
						renderer.RenderAsync(EnvironmentScene.Islands(), new Vector2(1000, 1000), EnvironmentScene.IslandPrims(), image, CancellationToken.None, field,
							Array.Empty<PrimLight>()));
				});
		}

		[Test]
		public async Task ThePbrScenesAreTheSameAtEveryDegree() {
			var assets = new SculptRenderTests.Assets();
			var (day, _) = PbrScene.DayRow(assets);
			foreach (var (name, frame) in PbrScene.DayFrames().Where(f => f.Name is "classic" or "hdr" or "disabled"))
				await AssertSameAtEveryDegree($"day {name}", async () => {
					using var image = await PbrScene.RenderAsync(assets, frame, day);
					return new[] { image.Bitmap.Bytes };
				});
			var (night, lights, _) = PbrScene.NightSet(assets);
			await AssertSameAtEveryDegree("night", async () => {
				using var image = await PbrScene.RenderAsync(assets, TestFrames.Moonlit(0.6), night, lights);
				return new[] { image.Bitmap.Bytes };
			});
		}

		[Test]
		public async Task TheDrapeAndItsWaterDataAreTheSameAtEveryDegree() {
			var terrain = Fixtures.Terrain((x, y) => 10 + 0.1 * (x + y), water: 21);
			await AssertSameAtEveryDegree("drape", async () => {
				await using var cache = WaterTestMaps.Cache();
				var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
				using var drape = new DirectBitmap(320, 320);
				await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), drape, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default),
					Array.Empty<PrimLight>());
				var water = drape.Water;
				Assert.That(water?.Bed, Is.Not.Null);
				Assert.That(water.Any, Is.True);
				return new[] { drape.Bitmap.Bytes, water.Bed.Bytes, Bytes(water.LitBed), water.Depth, water.Lit, Bytes(water.Submerged) };
			});
		}

		[Test]
		public async Task TheOceanTilesAreTheSameAtEveryDegree() {
			const int p = 256;
			var map = WaterTestMaps.Ripples();
			var frame = EnvironmentFrame.Default;
			await AssertSameAtEveryDegree("ocean", () => {
				var far = OceanTiles.FarPixels(frame, map, null, p);
				var tile = (1001, 1000);
				var ring = OceanTiles.Ring(frame, map, null, p, tile, OceanRing.Neighbours(tile, new HashSet<(int, int)> { (1000, 1000), (1002, 1001) }), far);
				return Task.FromResult(new[] { Bytes(far), Bytes(ring) });
			});
		}

		[Test]
		public void ARowFailureIsRethrownAsItselfAfterTheOtherRows() {
			using var _ = RenderParallelism.Use(4);
			int finished = 0;
			var error = Assert.Throws<InvalidDataException>(() => RenderParallelism.For(0, 64, CancellationToken.None, y => {
				if (y == 5) throw new InvalidDataException("row 5");
				Interlocked.Increment(ref finished);
			}));
			Assert.That(error.Message, Is.EqualTo("row 5"));
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			Assert.Catch<OperationCanceledException>(() => RenderParallelism.For(0, 64, cancelled.Token, _ => { }));
			Assert.Catch<OperationCanceledException>(() => RenderParallelism.Bands(0, 64, cancelled.Token, () => 0, (_, _, _) => { }));
		}

		[Test]
		public void OuterItemsRunningAtOnceShareTheBound() {
			using var _ = RenderParallelism.Use(16);
			Assert.That(RenderParallelism.PassDegree, Is.EqualTo(16));
			using (RenderParallelism.Share()) {
				Assert.That(RenderParallelism.PassDegree, Is.EqualTo(16), "the only item running takes the whole bound");
				var others = Enumerable.Range(0, 4).Select(_ => RenderParallelism.Share()).ToList();
				Assert.That(RenderParallelism.PassDegree, Is.EqualTo(3), "five items: a fifth each, rounded down");
				var many = Enumerable.Range(0, 40).Select(_ => RenderParallelism.Share()).ToList();
				Assert.That(RenderParallelism.PassDegree, Is.EqualTo(1), "never below one");
				foreach (var share in many.Concat(others)) share.Dispose();
				others[0].Dispose(); // Twice: counted once.
				Assert.That(RenderParallelism.PassDegree, Is.EqualTo(16));
			}
			Assert.That(RenderParallelism.PassDegree, Is.EqualTo(16));
		}

		[Test]
		public void BandsCoverEveryRowOnceWithTheirOwnScratch() {
			foreach (int degree in Degrees.Append(7)) {
				using var _ = RenderParallelism.Use(degree);
				foreach (var (from, to) in new[] { (0, 1), (3, 10), (0, 256), (17, 1041) }) {
					var seen = new int[to];
					RenderParallelism.Bands(from, to, CancellationToken.None, () => new List<int>(), (start, end, scratch) => {
						scratch.Clear();
						for (int y = start; y < end; ++y) { scratch.Add(y); Interlocked.Increment(ref seen[y]); }
					});
					Assert.That(seen.Skip(from), Has.All.EqualTo(1), $"degree {degree}, rows {from}..{to}");
					Assert.That(seen.Take(from), Has.All.EqualTo(0));
				}
			}
		}
	}
}
