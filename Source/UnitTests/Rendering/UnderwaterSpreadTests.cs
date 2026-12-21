using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Plants;
using Anaximander.Tiles3D.Structures;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;
using UnitTests.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0087: the sun's visibility under water is the share of a stratified spread of bent rays, the spread being the
/// waves' slopes. The expectations are worked out here from the formulas (the code-made map's own statistics read by this file, Snell's law written
/// out, the first-order spread of the refracted ray), never from the code under test: the moments of the strata, the law at each tilted surface, the
/// penumbra under a straight deck edge at 2, 10 and 40 m against the analytic spread, monotone visibility, and the same bytes at any parallelism.
/// </summary>
[TestFixture, Category("Rendering")]
public class UnderwaterSpreadTests {
	private const double Voxel = 0.25, DeckX0 = 30, Thick = 0.5, EdgeY = 20;

	private static Vec3 Toward(double zenithDegrees) => new(Math.Sin(zenithDegrees * Math.PI / 180), 0, Math.Cos(zenithDegrees * Math.PI / 180));
	private static double Tan(double degrees) => Math.Tan(degrees * Math.PI / 180);

	/// <summary>The code-made map's statistics, worked out here: variance of the normal's east and north components, their covariance, mean height component.</summary>
	private static (double Vx, double Vy, double C, double Mz) Map() {
		var rgb = WaterNormalTexture.Rgb();
		int n = rgb.Length / 3;
		double mx = 0, my = 0, mz = 0, vx = 0, vy = 0, c = 0;
		for (int i = 0; i < n; ++i) { mx += rgb[3 * i] / 255.0 * 2 - 1; my += rgb[3 * i + 1] / 255.0 * 2 - 1; mz += rgb[3 * i + 2] / 255.0 * 2 - 1; }
		mx /= n; my /= n; mz /= n;
		for (int i = 0; i < n; ++i) {
			double x = rgb[3 * i] / 255.0 * 2 - 1 - mx, y = rgb[3 * i + 1] / 255.0 * 2 - 1 - my;
			vx += x * x; vy += y * y; c += x * y;
		}
		return (vx / n, vy / n, c / n, mz);
	}

	/// <summary>The leaned slope's covariance for a lean: the three layers' weights squared (0.5, 0.2, 0.3), the lean per axis, the normal's mean height.</summary>
	private static (double Xx, double Yy, double Xy) Target(double leanX, double leanY) {
		var (vx, vy, c, mz) = Map();
		double k = (0.5 * 0.5 + 0.2 * 0.2 + 0.3 * 0.3) / (mz * mz);
		return (k * leanX * leanX * vx, k * leanY * leanY * vy, k * leanX * leanY * c);
	}

	// ---- the strata -----------------------------------------------------------------------------------------------------------------------

	[Test]
	public void TheStrataHaveTheDistributionsMomentsAndNoMeanAndRepeatExactly([Values(4, 8, 16)] int rays, [Values(1.0, 0.45)] double lean) {
		double leanY = lean * 0.6;
		var (txx, tyy, txy) = Target(lean, leanY);
		var slopes = SunSpread.Stratified(lean, leanY, WaveSlopes.CodeMade, rays);
		Assert.That(slopes.Length, Is.EqualTo(rays));
		double mx = slopes.Average(s => s.X), my = slopes.Average(s => s.Y);
		double sxx = slopes.Average(s => s.X * s.X), syy = slopes.Average(s => s.Y * s.Y), sxy = slopes.Average(s => s.X * s.Y);
		TestContext.Out.WriteLine($"rays {rays}, lean {lean}: sigma east {Math.Sqrt(sxx):0.0000} (target {Math.Sqrt(txx):0.0000}), north {Math.Sqrt(syy):0.0000} ({Math.Sqrt(tyy):0.0000})");
		Assert.That(mx, Is.EqualTo(0).Within(1e-12));
		Assert.That(my, Is.EqualTo(0).Within(1e-12));
		Assert.That(sxx, Is.EqualTo(txx).Within(1e-9 * txx), "east variance");
		Assert.That(syy, Is.EqualTo(tyy).Within(1e-9 * tyy), "north variance");
		Assert.That(sxy, Is.EqualTo(txy).Within(1e-9 * txx), "covariance");
		Assert.That(SunSpread.Stratified(lean, leanY, WaveSlopes.CodeMade, rays), Is.EqualTo(slopes), "no random source");
		Assert.That(slopes.Select(s => Math.Round(s.X, 12) + "," + Math.Round(s.Y, 12)).Distinct().Count(), Is.EqualTo(rays), "every ray its own slope");
	}

	[Test]
	public void ThePlansDefaultSurfaceIsAboutFivePercentSlope() {
		// About 0.046 per axis is estimated at the default normal scale: the sum of three layers of the 0.15 RMS map, leaned.
		var (xx, yy, _) = Target(1, 1);
		TestContext.Out.WriteLine($"lean 1: sigma {Math.Sqrt(xx):0.0000} east, {Math.Sqrt(yy):0.0000} north");
		Assert.That(Math.Sqrt(xx), Is.InRange(0.03, 0.09));
		Assert.That(Math.Sqrt(yy), Is.InRange(0.03, 0.09));
		var frame = EnvironmentShadowTests.SunAt(73.3, 0);
		var waves = frame.WaterWaves;
		var spread = SunSpread.For(frame, Toward(16.7));
		Assert.That(spread.Count, Is.EqualTo(SunSpread.Rays));
		double lean = waves.NormalScale.X / (2 * Math.Max(waves.NormalScale.Z, 1d / 512));
		Assert.That(Math.Sqrt(spread.Slopes.ToArray().Average(s => s.X * s.X)), Is.EqualTo(Math.Sqrt(Target(lean, waves.NormalScale.Y / (2 * Math.Max(waves.NormalScale.Z, 1d / 512))).Xx)).Within(1e-9));
	}

	[Test]
	public void ANoLeanSurfaceAndAnOddCountAndTheSunBelowTheHorizonAreHandled() {
		var sun = Toward(40);
		var flat = Underwater.Refract(sun)!.Value.Direction;
		var none = SunSpread.For(sun, 0, 0);
		Assert.That(none.Count, Is.EqualTo(SunSpread.Rays));
		for (int i = 0; i < none.Count; ++i) Assert.That(none[i], Is.EqualTo(flat), "no lean, no spread: the flat refracted direction");
		var odd = SunSpread.For(sun, 1, 1, 7);
		Assert.That(odd.Count, Is.EqualTo(7));
		Assert.That(odd.Slopes.ToArray().Count(s => s.X == 0 && s.Y == 0), Is.EqualTo(1), "an odd count adds the flat slope");
		Assert.That(SunSpread.For(new Vec3(0.8, 0, -0.6), 1, 1), Is.Null, "no sun to bend");
		Assert.That(SunSpread.For(sun, 1, 1, 0), Is.Null, "no rays: the hard edge of the last fallback");
		Assert.That(Math.Abs(none[3 + none.Count] .Z - flat.Z), Is.Zero, "the index wraps");
	}

	[Test]
	public void EveryRayObeysSnellsLawAtItsOwnTiltedSurface([Values(16.7, 30, 60, 80)] double zenith) {
		var sun = Toward(zenith);
		var flat = Underwater.Refract(sun)!.Value.Direction;
		var spread = SunSpread.For(sun, 1.2, 0.8);
		var slopes = spread.Slopes.ToArray();
		Vec3 Cross(Vec3 a, Vec3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
		var mean = new Vec3(0, 0, 0);
		for (int i = 0; i < spread.Count; ++i) {
			var d = spread[i];
			double length = Math.Sqrt(slopes[i].X * slopes[i].X + slopes[i].Y * slopes[i].Y + 1);
			var n = new Vec3(slopes[i].X / length, slopes[i].Y / length, 1 / length);
			Assert.That(d.Length, Is.EqualTo(1).Within(1e-12));
			Assert.That(d.Z, Is.GreaterThan(0));
			// Snell: |l x n| = n_water |d x n|, and the three directions lie in one plane.
			Assert.That(Cross(sun, n).Length, Is.EqualTo(Underwater.Ior * Cross(d, n).Length).Within(1e-9), $"ray {i}: the law");
			Assert.That(Cross(sun, n).Dot(d), Is.EqualTo(0).Within(1e-9), $"ray {i}: one plane");
			Assert.That(d.Dot(n), Is.GreaterThan(0));
			mean += d * (1.0 / spread.Count);
		}
		Assert.That((mean - flat).Length, Is.LessThan(0.01), "the spread is centred on the flat refracted direction");
	}

	// ---- the penumbra ---------------------------------------------------------------------------------------------------------------------

	/// <summary>A grid over x 0..60 m and y 0..40 m with a deck from x 30 to 58, over every y, a thick slab from the surface up.</summary>
	private static ShadowTracer DeckTracer(double water) {
		int nz = (int)Math.Ceiling((water + 4) / Voxel);
		var grid = new VoxelGrid(Voxel, 0, 0, 240, 160, 0, nz, Enumerable.Repeat(-1.0, 240 * 160).ToArray(), 1_000_000, CancellationToken.None);
		for (int z = (int)Math.Round(water / Voxel); z < (int)Math.Round((water + Thick) / Voxel); ++z)
			for (int y = 0; y < 160; ++y)
				for (int x = (int)Math.Round(DeckX0 / Voxel); x < 232; ++x) grid.MarkOccupied(x, y, z);
		grid.Flood(CancellationToken.None);
		return new ShadowTracer(grid, (_, _) => 0, Voxel);
	}

	[Test]
	public void ThePenumbraUnderAStraightDeckEdgeIsTheWavesSpreadAtTwoTenAndFortyMetres([Values(2.0, 10.0, 40.0)] double depth, [Values(16.7, 45.0)] double zenith) {
		double water = depth + 1, bed = 1;
		var tracer = DeckTracer(water).ForStructures();
		var sun = Toward(zenith);
		var frame = EnvironmentShadowTests.SunAt(90 - zenith, 0);
		var spread = SunSpread.For(frame, sun);
		var up = new Vec3(0, 0, 1);
		double reach = water - (bed + tracer.Epsilon); // the receiver's ray starts one voxel above the bed
		double thetaI = zenith * Math.PI / 180, thetaR = Math.Asin(Math.Sin(thetaI) / Underwater.Ior);

		// Each ray's own edge: it is blocked once its crossing of the surface plane, x + reach a_i, reaches the deck's west face less the air leg's rise.
		var edges = Enumerable.Range(0, spread.Count).Select(i => DeckX0 - Thick * Tan(zenith) - reach * spread[i].X / spread[i].Z).ToArray();
		double visibilityAt(double x) => tracer.SunVisibility(new Vec3(x, EdgeY, bed), up, sun, water, spread);
		double first = edges.Min() - 0.3, last = edges.Max() + 0.3;
		double previous = 2;
		var mass = new List<(double X, double Share)>();
		for (double x = first; x <= last; x += 0.005) {
			double v = visibilityAt(x);
			Assert.That(v, Is.LessThanOrEqualTo(previous + 1e-12), $"monotone: visibility never rises toward the edge, x {x:0.000}");
			double expected = edges.Count(e => x < e) / (double)spread.Count;
			Assert.That(v, Is.EqualTo(expected).Within(1e-12), $"the share of rays that pass, x {x:0.000}");
			if (previous <= 1 && previous - v > 1e-12) mass.Add((x, previous - v));
			previous = v;
		}
		Assert.That(visibilityAt(first), Is.EqualTo(1), "well clear of the edge: fully lit");
		Assert.That(visibilityAt(last), Is.Zero, "well inside: fully shadowed");

		// The measured spread of the edge (from the visibility's own steps) against the first-order analytic spread of a refracted ray under a tilt.
		double total = mass.Sum(m => m.Share), meanEdge = mass.Sum(m => m.X * m.Share) / total;
		double sigmaMeasured = Math.Sqrt(mass.Sum(m => (m.X - meanEdge) * (m.X - meanEdge) * m.Share) / total);
		var (txx, _, _) = Target(frame.WaterWaves.NormalScale.X / (2 * Math.Max(frame.WaterWaves.NormalScale.Z, 1d / 512)),
			frame.WaterWaves.NormalScale.Y / (2 * Math.Max(frame.WaterWaves.NormalScale.Z, 1d / 512)));
		// d(theta_r in the global frame)/d(tilt) = 1 - cos(theta_i) / (n cos(theta_r)); the edge moves by reach sec^2(theta_r) of it.
		double gain = Math.Abs(1 - Math.Cos(thetaI) / (Underwater.Ior * Math.Cos(thetaR))) * reach / (Math.Cos(thetaR) * Math.Cos(thetaR));
		double sigmaAnalytic = gain * Math.Sqrt(txx);
		TestContext.Out.WriteLine($"depth {depth} m, zenith {zenith}: edge spread sigma {sigmaMeasured:0.0000} m traced, {sigmaAnalytic:0.0000} m analytic; width {last - first - 0.6:0.000} m; "
			+ $"flat edge {DeckX0 - Thick * Tan(zenith) - reach * Math.Tan(thetaR):0.000}, mean {meanEdge:0.000}");
		Assert.That(sigmaMeasured, Is.EqualTo(sigmaAnalytic).Within(0.06 * sigmaAnalytic + 0.003), "the penumbra's spread");
		Assert.That(meanEdge, Is.EqualTo(DeckX0 - Thick * Tan(zenith) - reach * Math.Tan(thetaR)).Within(0.02 * reach + 0.02), "centred on the flat bent edge");
	}

	[Test]
	public void ThePenumbraGrowsWithDepthAndALitOrShadowedReceiverKeepsItsValue() {
		var sun = Toward(30);
		var spread = SunSpread.For(sun, 1, 1);
		var up = new Vec3(0, 0, 1);
		double Width(double depth) {
			double water = depth + 1;
			var tracer = DeckTracer(water).ForStructures();
			double first = double.NaN, last = double.NaN;
			for (double x = 0; x < DeckX0; x += 0.01) {
				double v = tracer.SunVisibility(new Vec3(x, EdgeY, 1), up, sun, water, spread);
				if (v < 1 && double.IsNaN(first)) first = x;
				if (v > 0) last = x;
			}
			return last - first;
		}
		double w2 = Width(2), w10 = Width(10), w40 = Width(40);
		TestContext.Out.WriteLine($"penumbra widths at 2, 10, 40 m: {w2:0.000}, {w10:0.000}, {w40:0.000} m");
		Assert.That(w2, Is.GreaterThan(0));
		Assert.That(w10, Is.GreaterThan(w2 * 3));
		Assert.That(w40, Is.GreaterThan(w10 * 2));
		// Far from every edge, and under the deck's middle, the share is 1 and 0 whatever the spread.
		var tracer10 = DeckTracer(11).ForStructures();
		Assert.That(tracer10.SunVisibility(new Vec3(5, EdgeY, 1), up, sun, 11, spread), Is.EqualTo(1));
		Assert.That(tracer10.SunVisibility(new Vec3(40, EdgeY, 1), up, sun, 11, spread), Is.Zero);
		// No spread, or a receiver above the water, gives the one ray: 0 or 1.
		for (double x = 0; x < 40; x += 0.37) {
			Assert.That(tracer10.SunVisibility(new Vec3(x, EdgeY, 1), up, sun, 11), Is.AnyOf(0, 1));
			Assert.That(tracer10.SunVisibility(new Vec3(x, EdgeY, 12), up, sun, 11, spread), Is.AnyOf(0, 1), "above the water the spread is not used");
		}
	}

	[Test]
	public void ADryReceiverIsUntouchedBySpreadAndTheDrapeAsksItOnlyUnderWater() {
		var tracer = DeckTracer(11);
		var sun = Toward(30);
		var spread = SunSpread.For(sun, 1, 1);
		// The drape: a spread function is asked only of a receiver below the water height.
		int asked = 0;
		var shadow = tracer.Sun(sun, 2551, 256, 11, (_, _) => { Interlocked.Increment(ref asked); return spread; });
		Assert.That(shadow.Occlusion(100, 100, 12), Is.AnyOf(0, 1));
		Assert.That(shadow.Occlusion(100, 100, 11), Is.AnyOf(0, 1));
		Assert.That(asked, Is.Zero, "at and above the water the ray is the one straight ray");
		double soft = Enumerable.Range(0, 2551).Select(x => shadow.Occlusion(x, 255 - 20, 1)).Count(v => v > 0 && v < 1);
		Assert.That(soft, Is.GreaterThan(0), "a bed under the water has a penumbra");
		Assert.That(asked, Is.GreaterThan(0));
		// Without a spread, the drape is the one bent ray, exactly as before the stage.
		var without = tracer.Sun(sun, 2551, 256, 11);
		var noSpread = tracer.Sun(sun, 2551, 256, 11, (_, _) => null);
		for (int x = 0; x < 2551; x += 7) {
			Assert.That(noSpread.Occlusion(x, 235, 1), Is.EqualTo(without.Occlusion(x, 235, 1)));
			Assert.That(without.Occlusion(x, 235, 1), Is.AnyOf(0, 1));
		}
	}

	// ---- parallelism ----------------------------------------------------------------------------------------------------------------------

	[Test]
	public void TheDrapeTheTexelsAndThePlantSamplesAreTheSameBytesAtAnyParallelism() {
		var tracer = DeckTracer(11);
		var sun = Toward(30);
		var spread = SunSpread.For(sun, 1, 1);
		var shadow = tracer.Sun(sun, 2551, 256, 11, (_, _) => spread);
		double[] Drape(int degree) {
			var result = new double[2551];
			Parallel.For(0, result.Length, new ParallelOptions { MaxDegreeOfParallelism = degree }, x => result[x] = shadow.Occlusion(x, 255 - 20, 1) + 7 * shadow.Occlusion(x, 255 - 20, 3));
			return result;
		}
		var serial = Drape(1);
		Assert.That(Drape(8), Is.EqualTo(serial));
		Assert.That(serial.Any(v => v % 1 != 0 && v > 0), Is.True);

		var frame = EnvironmentShadowTests.SunAt(60, 0);
		var field = EnvironmentField.Uniform(frame);
		var structures = DeckTracer(11);
		var lit = new StructureLighting(field, SceneLights.None, waterHeight: 11).Bind(structures);
		int[] Texels(int degree) {
			var result = new int[1200];
			Parallel.For(0, result.Length, new ParallelOptions { MaxDegreeOfParallelism = degree }, i => result[i] = lit(0xB0B0B0, false, new Vec3(10 + i * 0.02, EdgeY, 1), new Vec3(0, 0, 1)));
			return result;
		}
		var texelsSerial = Texels(1);
		Assert.That(Texels(8), Is.EqualTo(texelsSerial));
		Assert.That(texelsSerial.Distinct().Count(), Is.GreaterThan(3), "the penumbra shades the texels in steps");
	}

	[Test]
	public async Task APlantsSunVisibilityTakesTheSpreadAndIsTheSameAtAnyParallelism() {
		const float ground = 1;
		const double water = 11;
		var terrain = Fixtures.Terrain((_, _) => ground, water: 0);
		await using var cache = new TextureCache(PlantFixtures.Textures.For(2).Read);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
		var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(60, 0));
		var tracer = DeckTracer(water);
		var wet = new PlantLighting.Sampler(field, tracer, null, SceneLights.None, true, false, water);
		var hard = new PlantLighting.Sampler(field, tracer, null, SceneLights.None, true, false, water, spreadRays: 0);
		var dry = new PlantLighting.Sampler(field, tracer, null, SceneLights.None, true, false);
		// A tree at x east of the deck's edge: the shadow's penumbra under the deck's west edge crosses its crown.
		double sunTan = Tan(30);
		var sun = field.ShadowDirections[field.ShadowGroupOf(0)];
		var refracted = Underwater.Refract(sun)!.Value.Direction;
		double edge = DeckX0 - Thick * (sun.X / sun.Z) - (water - ground - 3) * refracted.X / refracted.Z;
		int soft = 0, hardSoft = 0, differ = 0;
		for (double x = edge - 3; x <= edge + 3; x += 0.25) {
			var tree = PlantInstanceTests.Own(PlantFixtures.Tree((float)x, (float)EdgeY, ground, 2, new Vector3(4, 4, 6), Quaternion.Identity));
			var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, terrain, [tree], field, 256, CancellationToken.None);
			var (group, index, frame) = plants.Delivered.Single();
			var instance = group.Instances[index];
			byte[] Grid(PlantLighting.Sampler sampler) => PlantLighting.Light(sampler, group.Kind, group.Species, group.Look, instance, frame, PlantLighting.GridSide, CancellationToken.None);
			var a = Grid(wet);
			var h = Grid(hard);
			Assert.That(Grid(wet), Is.EqualTo(a), "repeatable");
			byte[] viaParallel = null;
			Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => { var g = Grid(wet); if (i == 3) viaParallel = g; });
			Assert.That(viaParallel, Is.EqualTo(a), "the same bytes from any thread");
			if (a.Where((_, i) => i % 4 == 3).Any(v => v > 0 && v < 255)) ++soft;
			if (h.Where((_, i) => i % 4 == 3).Any(v => v > 0 && v < 255)) ++hardSoft;
			if (!a.SequenceEqual(h)) ++differ;
			_ = Grid(dry);
		}
		TestContext.Out.WriteLine($"trees with a fractional visibility: {soft} with the spread, {hardSoft} with one ray; grids that differ: {differ}; sun tan {sunTan:0.00}");
		Assert.That(differ, Is.GreaterThan(0), "the spread changes the grids at the edge");
	}
}
