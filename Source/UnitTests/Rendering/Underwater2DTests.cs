using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0087: the 2D tile of a wet region takes the same submerged light as the 3D bake (the bend, the
/// legs, the softening, from the one light model), its shadow is asked where the bent ray enters the water, a dry region and flat land at exactly the
/// water's height are what they were, and the code-made normal map is part of a wet region's key. Expectations are worked out here from the geometry.
/// </summary>
[TestFixture, Category("Rendering")]
public class Underwater2DTests {
	private static TextureCache EmptyCache() => new((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));

	/// <summary>A fixed sun (elevation, azimuth: 0 = east) with no haze and no water fog, so a pixel is the bed's light and nothing else.</summary>
	private static EnvironmentFrame Clear(double elevation, double azimuth = 0) => TestFrames.Fixed(
		s => s with { SunRotation = TestFrames.Body(elevation, azimuth), HazeDensity = 0, DensityMultiplier = 0 },
		w => WaterSettings.Create(new Vec3(0.1, 0.25, 0.3), 0));

	private static async Task<DirectBitmap> Render2D(Terrain terrain, EnvironmentFrame frame, Prim[] prims = null, int size = 256, bool shadows = true) {
		await using var cache = EmptyCache();
		var image = new DirectBitmap(size, size);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { CastShadows = shadows, DrawWaterSurface = false };
		await renderer.RenderAsync(terrain, new Vector2(1000, 1000), prims ?? Array.Empty<Prim>(), image, CancellationToken.None, frame, Array.Empty<PrimLight>());
		return image;
	}

	/// <summary>The drape of the terrain: with the traced shadows of an empty voxel grid and the terrain when <paramref name="traced"/>.</summary>
	private static async Task<DirectBitmap> RenderDrape(Terrain terrain, EnvironmentFrame frame, int size = 256, bool shadows = true, bool traced = false) {
		await using var cache = EmptyCache();
		var image = new DirectBitmap(size, size);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { CastShadows = shadows, DrawWaterSurface = false };
		IDrapeShadows tracer = null;
		if (traced) {
			var grid = new VoxelGrid(1.0, 0, 0, 256, 256, 0, 64, Enumerable.Repeat(-1.0, 256 * 256).ToArray(), 1_000_000, CancellationToken.None);
			grid.Flood(CancellationToken.None);
			tracer = new ShadowTracer(grid, (x, y) => terrain.GetBlendedHeight(x, y), 1.0);
		}
		await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), image, CancellationToken.None, EnvironmentField.Uniform(frame), null, tracer);
		return image;
	}

	/// <summary>A shadow standing on the columns where <paramref name="blocked"/> holds, whatever the height.</summary>
	private sealed class Columns(Func<int, int, bool> blocked) : ISunShadow {
		public double Occlusion(int x, int y, double height) => blocked(x, y) ? 1 : 0;
	}

	// ---- where the bent ray enters the water -----------------------------------------------------------------------------------------------

	[Test]
	public void ASubmergedReceiversShadowIsAskedWhereItsBentRayEntersTheWater([Values(2.0, 15.0)] double depth, [Values(25.0, 45.0, 70.0)] double elevation) {
		var toLight = TestFrames.Toward(elevation, 0);
		double tanR = Math.Tan(Math.Asin(Math.Sin((90 - elevation) * Math.PI / 180) / WaterView.Ior)); // Snell's law, written out
		var shadow = new WaterEntryShadow(new Columns((x, _) => x >= 100 && x < 110), toLight, 256, 256, 20, null);
		for (int x = 40; x < 140; ++x) {
			double entry = x + 0.5 + depth * tanR; // metres east of the tile's edge where the ray crosses the water's top
			bool expected = (int)Math.Floor(entry) is >= 100 and < 110;
			Assert.That(shadow.BedOcclusion(x, 128, depth), Is.EqualTo(expected ? 1 : 0), $"x {x}, entry {entry:0.00}");
		}
		// What is not submerged is the inner shadow's, untouched.
		Assert.That(shadow.Occlusion(105, 128, 25), Is.EqualTo(1));
		Assert.That(shadow.Occlusion(95, 128, 25), Is.Zero);
	}

	[Test]
	public void AnEntryUnderTerrainOrAPrimAboveTheWaterBlocksTheRayAndAnEntryOffTheTileIsClamped() {
		var toLight = TestFrames.Toward(45, 0);
		var covered = new bool[256 * 256];
		for (int y = 0; y < 256; ++y)
			for (int x = 120; x < 256; ++x) covered[y * 256 + x] = true;
		var shadow = new WaterEntryShadow(new Columns((_, _) => false), toLight, 256, 256, 20, null, covered);
		double tanR = Math.Tan(Math.Asin(Math.Sin(45 * Math.PI / 180) / WaterView.Ior));
		// A bed 10 m down enters 6.2 m toward the sun: from x 113.8 on it enters the covered columns.
		Assert.That(shadow.BedOcclusion(113, 128, 10), Is.Zero);
		Assert.That(shadow.BedOcclusion(114, 128, 10), Is.EqualTo(1), $"entry {114.5 + 10 * tanR:0.00}");
		// The tile's edge: a ray that enters beyond it asks the last column, not an index out of range.
		var open = new WaterEntryShadow(new Columns((x, _) => x == 255), toLight, 256, 256, 20, null);
		Assert.That(open.BedOcclusion(255, 128, 30), Is.EqualTo(1));
		Assert.That(open.BedOcclusion(10, 128, 30), Is.Zero);
	}

	[Test]
	public void TheWavesSpreadSoftensTheEdgeAs8RaysAndItsShareIsTheMeanOfTheRays() {
		var toLight = TestFrames.Toward(40, 0);
		var spread = SunSpread.For(toLight, 1, 1);
		Assert.That(spread, Is.Not.Null);
		var stripe = new Columns((x, _) => x >= 100);
		var soft = new WaterEntryShadow(stripe, toLight, 256, 256, 20, (_, _) => spread);
		var hard = new WaterEntryShadow(stripe, toLight, 256, 256, 20, null);
		double depth = 30;
		int fractional = 0;
		for (int x = 40; x < 160; ++x) {
			double expected = 0;
			for (int i = 0; i < spread.Count; ++i) {
				int column = (int)Math.Floor(x + 0.5 + depth * spread[i].X / spread[i].Z);
				expected += column >= 100 ? 1 : 0;
			}
			Assert.That(soft.BedOcclusion(x, 128, depth), Is.EqualTo(expected / spread.Count).Within(1e-12), $"x {x}");
			double share = soft.BedOcclusion(x, 128, depth);
			if (share > 0 && share < 1) ++fractional;
			Assert.That(hard.BedOcclusion(x, 128, depth), Is.AnyOf(0, 1));
		}
		Assert.That(fractional, Is.GreaterThan(0), "a penumbra, where the hard edge has none");
	}

	// ---- the 2D tile --------------------------------------------------------------------------------------------------------------------

	private static Terrain HalfBay() => Fixtures.Terrain((x, _) => x < 128 ? 5 : 30, water: 20);

	[Test]
	public async Task AWetTilesSubmergedTexelIsTheDrapesTexelAndNotTheStraightSun() {
		var terrain = HalfBay();
		var frame = Clear(35, 20);
		using var tile = await Render2D(terrain, frame, shadows: false);
		using var drape = await RenderDrape(terrain, frame, shadows: false);
		var look = new EnvironmentLook(frame, SceneLights.None);
		var ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
		int submerged = 0, land = 0;
		for (int y = 0; y < 256; y += 5)
			for (int x = 0; x < 256; x += 5) {
				var a = tile.Bitmap.GetPixel(x, y);
				Assert.That(a, Is.EqualTo(drape.Bitmap.GetPixel(x, y)), $"2D and the drape light the same point alike at {x},{y}");
				if (x < 128) {
					++submerged;
					var straight = look.Compose(ground, 15, new SurfacePoint(x + 0.5, 255 - y + 0.5, 5, new Vec3(0, 0, 1), false));
					Assert.That(a, Is.Not.EqualTo(straight), $"the bend, the legs and the surface's loss change the bed {x},{y}");
					Assert.That(a, Is.EqualTo(look.Compose(ground, 15, new SurfacePoint(x + 0.5, 255 - y + 0.5, 5, new Vec3(0, 0, 1), false, 0, 15))), $"bed {x},{y}");
				}
				else if (x > 132) {
					++land;
					// A dry texel is the light it was: no depth.
					Assert.That(a, Is.EqualTo(look.Compose(ground, null, new SurfacePoint(x + 0.5, 255 - y + 0.5, 30, new Vec3(0, 0, 1), false))), $"land {x},{y}");
				}
			}
		Assert.That(submerged, Is.GreaterThan(500));
		Assert.That(land, Is.GreaterThan(500));
	}

	[Test]
	public async Task ADryRegionsTileIsTheStraightSun() {
		var terrain = Fixtures.Terrain((_, _) => 30, water: 20);
		var frame = Clear(35, 20);
		using var tile = await Render2D(terrain, frame);
		var look = new EnvironmentLook(frame, SceneLights.None);
		var ground = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();
		for (int y = 0; y < 256; y += 9)
			for (int x = 0; x < 256; x += 9)
				Assert.That(tile.Bitmap.GetPixel(x, y), Is.EqualTo(look.Compose(ground, null, new SurfacePoint(x + 0.5, 255 - y + 0.5, 30, new Vec3(0, 0, 1), false))), $"{x},{y}");
	}

	[Test]
	public async Task ADeckAboveTheWaterShadesTheBedAlongTheBentRayNotTheStraightOne() {
		// A flat bed 15 m under the water; a deck 5 m over it from x 150 to 190 (and y 108 to 148); the sun 45 degrees up in the east.
		var terrain = Fixtures.Terrain((_, _) => 5, water: 20);
		var frame = Clear(45, 0);
		using var tile = await Render2D(terrain, frame, new[] { EnvironmentScene.Box(170, 128, 24, new Color4(0.5f, 0.5f, 0.5f, 1f), 40) });
		int row = 255 - 128;
		SKColor Bed(int x) => tile.Bitmap.GetPixel(x, row);
		var lit = Bed(100);
		var shaded = Bed(148); // beside the deck's west edge, in the shadow its edge casts
		Assert.That(lit, Is.Not.EqualTo(shaded), "the bed is lit away from the deck and dark in its shadow");
		Assert.That(Bed(145), Is.EqualTo(shaded));
		// The surface's shadow ends 5 m beyond the deck's west edge (x 145); the bent ray reaches the surface 15 tan(32.0 degrees) = 9.4 m toward the sun, so
		// the bed's shadow ends 9.4 m further west (x 135.6). At x 140 the straight sun would be lit; the bent ray is under the deck's shadow.
		Assert.That(Bed(140), Is.EqualTo(shaded), "x 140: its ray enters the water inside the surface's shadow");
		Assert.That(Bed(130), Is.EqualTo(lit), "x 130: its ray enters the water west of the shadow");
		Assert.That(Bed(137), Is.Not.EqualTo(lit), "x 137: the edge is nearly at 135.6");
	}

	[Test]
	public async Task OnlyWetRegionsHaveAnEntryShadowAndTheSpreadSoftensIt() {
		var terrain = Fixtures.Terrain((_, _) => 5, water: 20);
		var frame = Clear(45, 0);
		var deck = new[] { EnvironmentScene.Box(170, 128, 24, new Color4(0.5f, 0.5f, 0.5f, 1f), 40) };
		using var tile = await Render2D(terrain, frame, deck);
		// The tile's penumbra under water: pixels along the bed's shadow edge take more than two distinct colours (the surface's own smoothstep gives
		// the unspread edge three at most; the 8 rays of the waves' spread give each of the share's eighths).
		int row = 255 - 128;
		var colours = Enumerable.Range(120, 40).Select(x => tile.Bitmap.GetPixel(x, row)).Distinct().Count();
		Assert.That(colours, Is.GreaterThan(2), "the edge is soft");
	}

	// ---- flat land at exactly the water height ------------------------------------------------------------------------------------

	[Test]
	public void TheDepthThresholdIsOneConstantAndFlatLandIsNotUnderWater() {
		Assert.That(Underwater.DepthBelow(20, 20), Is.Zero);
		Assert.That(Underwater.DepthBelow(20, 20 - 4e-15), Is.Zero, "the bilinear dip of a flat region at the water's height");
		Assert.That(Underwater.DepthBelow(20, 20 - 1e-7), Is.Zero);
		Assert.That(Underwater.DepthBelow(20, 19.99), Is.EqualTo(0.01).Within(1e-12));
		Assert.That(Underwater.IsSubmerged(20, 19.99), Is.True);
		Assert.That(Underwater.IsSubmerged(20, 20.5), Is.False);
		Assert.That(Underwater.IsSubmerged(double.NegativeInfinity, 0), Is.False);
		Assert.That(Underwater.IsSubmerged(20, double.NaN), Is.False);
		Assert.That(Underwater.MinDepth, Is.EqualTo(1e-6));
	}

	[Test]
	public async Task ARegionFilledFlatAtExactlyTheWaterHeightIsTheDryPathInTheTileAndInTheDrape([Values(512)] int size, [Values(20.0, 17.3)] double water) {
		// The drape's bilinear heights of four equal samples can fall a few 1e-15 under the sample; such a texel is not under water, and the region (no sample
		// under the water) is dry, so nothing in it is lit by the bent sun.
		var frame = Clear(40, 30);
		var flush = Fixtures.Terrain((_, _) => water, water: water);
		var dry = Fixtures.Terrain((_, _) => water, water: water - 1e-3);
		Assert.That(Underwater.IsWet((x, y) => flush.GetBlendedHeight(x, y), flush.WaterHeight), Is.False);
		int dips = 0;
		for (int y = 0; y < size; ++y)
			for (int x = 0; x < size; ++x)
				if (flush.GetBlendedHeight(255.0 * x / (size - 1), 255.0 * y / (size - 1)) < water) ++dips;
		TestContext.Out.WriteLine($"{dips} of {size * size} drape samples fall under the water's height");
		using var tile = await Render2D(flush, frame, size: size);
		using var tileDry = await Render2D(dry, frame, size: size);
		using var drape = await RenderDrape(flush, frame, size, traced: true);
		using var drapeDry = await RenderDrape(dry, frame, size, traced: true);
		for (int y = 0; y < size; ++y)
			for (int x = 0; x < size; ++x) {
				Assert.That(tile.Bitmap.GetPixel(x, y), Is.EqualTo(tileDry.Bitmap.GetPixel(x, y)), $"2D {x},{y}");
				Assert.That(drape.Bitmap.GetPixel(x, y), Is.EqualTo(drapeDry.Bitmap.GetPixel(x, y)), $"drape {x},{y}");
			}
	}

	[Test]
	public async Task FlatLandAtTheWaterHeightBesideARealBayIsNotLitAsWater() {
		// A wet region (one corner dips under the water) whose land is flat at exactly the water's height: far from the bay it is lit as the flat dry region is.
		var frame = Clear(40, 30);
		var flush = Fixtures.Terrain((x, y) => x < 12 && y < 12 ? 10 : 20, water: 20);
		var flat = Fixtures.Terrain((_, _) => 20, water: 20);
		Assert.That(Underwater.IsWet((x, y) => flush.GetBlendedHeight(x, y), flush.WaterHeight), Is.True);
		const int size = 512;
		using var tile = await Render2D(flush, frame, size: size);
		using var tileFlat = await Render2D(flat, frame, size: size);
		using var drape = await RenderDrape(flush, frame, size, traced: true);
		using var drapeFlat = await RenderDrape(flat, frame, size, traced: true);
		int compared = 0;
		for (int y = 0; y < size; ++y)
			for (int x = 0; x < size; ++x) {
				// Image row y is north y' = size - 1 - y: keep clear of the bay's corner (x < 12 m, north < 12 m) and its shadow reach.
				if (x < size / 2 && y > size / 2) continue;
				++compared;
				Assert.That(tile.Bitmap.GetPixel(x, y), Is.EqualTo(tileFlat.Bitmap.GetPixel(x, y)), $"2D {x},{y}");
				Assert.That(drape.Bitmap.GetPixel(x, y), Is.EqualTo(drapeFlat.Bitmap.GetPixel(x, y)), $"drape {x},{y}");
			}
		Assert.That(compared, Is.GreaterThan(size * size / 2));
	}

	// ---- the code-made map in the wet key -----------------------------------------------------------------------------------------

	[Test]
	public void TheCodeMadeMapsFingerprintIsAHashOfItsBytes() {
		string expected = Convert.ToHexString(SHA256.HashData(WaterNormalTexture.Rgb()));
		Assert.That(WaveSlopes.CodeMadeFingerprint, Is.EqualTo(expected));
		Assert.That(WaveSlopes.CodeMadeFingerprint, Has.Length.EqualTo(64));
	}

	[Test]
	public void TheMapsFingerprintAndTheVersionAreInAWetRegionsKeyTerm() {
		static string Hex(Action<StructureInputKey.Writer> write) {
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			write(new StructureInputKey.Writer(hash));
			return Convert.ToHexString(hash.GetHashAndReset());
		}
		string now = Hex(w => RegionStructureBaker.WriteUnderwaterKey(w, WaveSlopes.CodeMadeFingerprint));
		Assert.That(Hex(w => RegionStructureBaker.WriteUnderwaterKey(w, WaveSlopes.CodeMadeFingerprint)), Is.EqualTo(now), "deterministic");
		Assert.That(Hex(w => RegionStructureBaker.WriteUnderwaterKey(w, WaveSlopes.CodeMadeFingerprint + "0")), Is.Not.EqualTo(now), "another map is another key");
		Assert.That(Hex(w => { w.Text("underwater"); w.Int(Underwater.Version + 1); w.Text(WaveSlopes.CodeMadeFingerprint); }), Is.Not.EqualTo(now), "another version is another key");
		Assert.That(Underwater.Version, Is.EqualTo(6), "ADR 0087: the version is 6");
	}
}
