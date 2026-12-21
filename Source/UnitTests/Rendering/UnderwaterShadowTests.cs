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
using UnitTests.Geometry;
using UnitTests.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0087: the sun's shadow under water is traced along the bent ray. The expected positions are worked out by hand from the geometry
/// (a receiver's ray rises along l_r to the plane of the water's top and goes on along l), never by the tracer: a wall that stands through the
/// surface, a deck at the surface, a box wholly under water, and the guards (a dry receiver is the straight trace).
/// </summary>
[TestFixture, Category("Rendering")]
public class UnderwaterShadowTests {
	private const double Voxel = 0.25, Water = 10, WallX = 40;

	private static Vec3 Toward(double zenithDegrees) => new(Math.Sin(zenithDegrees * Math.PI / 180), 0, Math.Cos(zenithDegrees * Math.PI / 180));
	private static double Tan(double degrees) => Math.Tan(degrees * Math.PI / 180);
	private static double RefractedZenith(double zenithDegrees) => Math.Asin(Math.Sin(zenithDegrees * Math.PI / 180) / Underwater.Ior) * 180 / Math.PI;

	/// <summary>A voxel grid over x 0..60 m, 2 m deep in y, 14 m high, with the boxes' voxels marked (metres: x0, x1, z0, z1, over every y).</summary>
	private static VoxelGrid Grid(params (double X0, double X1, double Z0, double Z1)[] boxes) {
		var grid = new VoxelGrid(Voxel, 0, 0, 240, 8, 0, 56, Enumerable.Repeat(-1.0, 240 * 8).ToArray(), 1_000_000, CancellationToken.None);
		foreach (var (x0, x1, z0, z1) in boxes)
			for (int z = (int)Math.Round(z0 / Voxel); z < (int)Math.Round(z1 / Voxel); ++z)
				for (int y = 0; y < 8; ++y)
					for (int x = (int)Math.Round(x0 / Voxel); x < (int)Math.Round(x1 / Voxel); ++x) grid.MarkOccupied(x, y, z);
		grid.Flood(CancellationToken.None);
		return grid;
	}

	private static ShadowTracer Tracer(VoxelGrid grid) => new(grid, (_, _) => 0, Voxel);

	/// <summary>The drape's shadow on a width of 2551 pixels (0.1 m a pixel) and 256 rows: receiver at metres east <c>x</c>, 1 m north, at the bed.</summary>
	private static double Drape(ISunShadow shadow, double x, double receiver = 0) => shadow.Occlusion((int)Math.Round(x * 10), 255 - 1, receiver);

	/// <summary>The first x (scanning east in 0.01 m steps from <paramref name="from"/>) at which <paramref name="blocked"/> becomes true; NaN when none.</summary>
	private static double FirstBlocked(Func<double, bool> blocked, double from, double to) {
		for (double x = from; x <= to; x += 0.01) if (blocked(x)) return x;
		return double.NaN;
	}

	[Test]
	public void AWallThroughTheSurfaceShadowsTheBedToTheBentTip([Values(5.0, 10.0)] double depth, [Values(30.0, 60.0)] double zenith) {
		// The wall stands from the bed through the water's top and 3 m above it. The bed is at z = Water - depth; the sun is in the east.
		const double above = 3;
		double bed = Water - depth;
		var tracer = Tracer(Grid((WallX, WallX + 0.5, 0, Water + above)));
		var sun = Toward(zenith);
		double lift = tracer.DrapeLift;
		var shadow = tracer.Sun(sun, 2551, 256, Water);
		var straight = tracer.Sun(sun, 2551, 256);
		// A bed receiver (the drape's voxel walk starts DrapeLift above it) reaches the plane of the top at x0 + (depth - lift) tan(theta_r); the air
		// leg must clear the wall's top: x_s + above tan(theta_i) < the wall.
		double tip = WallX - above * Tan(zenith) - (depth - lift) * Tan(RefractedZenith(zenith));
		double bent = FirstBlocked(x => Drape(shadow, x, bed) >= 1, tip - 3, WallX - 0.1);
		TestContext.Out.WriteLine($"depth {depth}, zenith {zenith}: tip {tip:0.000} analytic, {bent:0.000} traced; straight {FirstBlocked(x => Drape(straight, x, bed) >= 1, tip - 12, WallX - 0.1):0.000}");
		Assert.That(bent, Is.EqualTo(tip).Within(0.06), "the shadow's tip: the bent under-water leg and the air leg beyond");
		Assert.That(Drape(shadow, tip - 0.3, bed), Is.Zero);
		Assert.That(Drape(shadow, tip + 0.3, bed), Is.EqualTo(1));
		// The straight trace puts the tip where the unbent sun would: farther from the wall under a sun this far off the zenith.
		double straightTip = WallX - (above + depth - lift) * Tan(zenith);
		Assert.That(FirstBlocked(x => Drape(straight, x, bed) >= 1, straightTip - 3, WallX - 0.1), Is.EqualTo(straightTip).Within(0.06));
		Assert.That(straightTip, Is.LessThan(tip - 0.2));
		// The water's own surface (asked at the water height) and any receiver above it are traced straight, as before.
		Assert.That(Drape(shadow, straightTip + 0.3, Water), Is.EqualTo(Drape(straight, straightTip + 0.3, Water)));
		Assert.That(Drape(shadow, tip - 0.3, Water + 1), Is.EqualTo(Drape(straight, tip - 0.3, Water + 1)));
	}

	[Test]
	public void ADeckAtTheSurfaceShiftsItsShadowsEdgeByTheBend() {
		// A deck over x 30..40, from the surface up 0.5 m: a ray from the bed passes the plane of the top at x0 + d tan(theta_r) and meets the deck there.
		const double deckX0 = 30, deckX1 = 40, depth = 10, thick = 0.5;
		var tracer = Tracer(Grid((deckX0, deckX1, Water, Water + thick))).ForStructures();
		foreach (double zenith in new[] { 16.7, 30, 60 }) {
			var sun = Toward(zenith);
			var up = new Vec3(0, 0, 1);
			double reach = depth - tracer.Epsilon; // the structure receiver's ray starts one voxel above the bed
			bool Blocked(double x, double water) => tracer.SunVisibility(new Vec3(x, 1, 0), up, sun, water) < 1;
			double edge = FirstBlocked(x => Blocked(x, Water), 5, deckX0), straightEdge = FirstBlocked(x => Blocked(x, double.NegativeInfinity), 5, deckX0);
			// The deck's own west face (0.5 m thick) catches the rays that pass the plane just short of it, on either trace.
			double expected = deckX0 - thick * Tan(zenith) - reach * Tan(RefractedZenith(zenith)), expectedStraight = deckX0 - (thick + reach) * Tan(zenith);
			TestContext.Out.WriteLine($"zenith {zenith}: edge {edge:0.000} (analytic {expected:0.000}), straight {straightEdge:0.000} ({expectedStraight:0.000}), shift {straightEdge - edge:0.000}");
			Assert.That(edge, Is.EqualTo(expected).Within(0.02), $"bent edge at {zenith}");
			Assert.That(straightEdge, Is.EqualTo(expectedStraight).Within(0.02), $"straight edge at {zenith}");
			Assert.That(edge - straightEdge, Is.EqualTo(reach * (Tan(zenith) - Tan(RefractedZenith(zenith)))).Within(0.04), "the shift is d (tan theta_i - tan theta_r)");
			// The deck's far edge: the shadow ends where the ray passes the deck's east end.
			double end = FirstBlocked(x => !Blocked(x, Water) && x > edge, edge, deckX1);
			Assert.That(end, Is.EqualTo(deckX1 - reach * Tan(RefractedZenith(zenith))).Within(0.03), "and ends where the bent ray clears its far edge");
		}
		// At the midday sun of the development grid 10 m down the shift is 0.79 m (to within the receiver's lift).
		double shift = 9.75 * (Tan(16.7) - Tan(RefractedZenith(16.7)));
		Assert.That(shift, Is.EqualTo(0.79).Within(0.03));
	}

	[Test]
	public void ABoxWhollyUnderWaterCastsTheStraightShadowOfTheRefractedSun() {
		var tracer = Tracer(Grid((30, 32, 2, 3)));
		foreach (double zenith in new[] { 16.7, 30, 60, 80 }) {
			var sun = Toward(zenith);
			var refracted = Underwater.Refract(sun)!.Value.Direction;
			int blockedCount = 0, count = 0;
			for (double x = 8; x < 40; x += 0.07, ++count) {
				var origin = new Vec3(x, 1, 0.5);
				bool bent = tracer.SunBlockedBent(origin, sun, Water), alongRefracted = tracer.SunBlocked(origin, refracted);
				Assert.That(bent, Is.EqualTo(alongRefracted), $"zenith {zenith}, x {x:0.00}");
				if (bent) ++blockedCount;
			}
			Assert.That(blockedCount, Is.GreaterThan(0), $"the box casts a shadow at {zenith}");
			Assert.That(blockedCount, Is.LessThan(count));
		}
		// Analytic edges at 60 degrees: the box (x 30..32, z 2..3) from a receiver at z 0.5 is hit by x0 in [30 - 2.5 tan, 32 - 1.5 tan].
		double t = Tan(RefractedZenith(60));
		bool Hit(double x) => tracer.SunBlockedBent(new Vec3(x, 1, 0.5), Toward(60), Water);
		Assert.That(FirstBlocked(Hit, 20, 31), Is.EqualTo(30 - 2.5 * t).Within(0.02));
		Assert.That(Hit(32 - 1.5 * t - 0.05), Is.True);
		Assert.That(Hit(32 - 1.5 * t + 0.05), Is.False);
	}

	[Test]
	public void ADryReceiverIsTheStraightTrace() {
		var tracer = Tracer(Grid((30, 34, 0, 9), (38, 39, 4, 12)));
		var structures = tracer.ForStructures();
		var rng = new Random(87);
		for (int i = 0; i < 400; ++i) {
			var origin = new Vec3(rng.NextDouble() * 55, 1, rng.NextDouble() * 13);
			var sun = Toward(rng.NextDouble() * 85);
			// No water height at all: every ray is straight.
			Assert.That(tracer.SunBlockedBent(origin, sun, double.NegativeInfinity), Is.EqualTo(tracer.SunBlocked(origin, sun)), $"no water, {origin}");
			Assert.That(structures.SunVisibility(origin, new Vec3(0, 0, 1), sun, double.NegativeInfinity), Is.EqualTo(structures.SunVisibility(origin, new Vec3(0, 0, 1), sun)));
			// A water height under the receiver: the same.
			Assert.That(tracer.SunBlockedBent(origin, sun, origin.Z - 0.001), Is.EqualTo(tracer.SunBlocked(origin, sun)), $"above the water, {origin}");
			Assert.That(tracer.DrapeSunBlocked(origin, sun, origin.Z), Is.EqualTo(tracer.DrapeSunBlocked(origin, sun)), $"drape at the water's height, {origin}");
		}
		// The drape's shadow with a water height below every receiver is the drape's shadow without one, pixel by pixel.
		var sunShadow = Toward(40);
		var with = tracer.Sun(sunShadow, 2551, 256, -5);
		var without = tracer.Sun(sunShadow, 2551, 256);
		for (int x = 0; x < 600; x += 3)
			for (double z = 0; z < 13; z += 2) Assert.That(with.Occlusion(x, 254, z), Is.EqualTo(without.Occlusion(x, 254, z)), $"{x} {z}");
	}

	[Test]
	public void TheSunBelowTheHorizonAndTheVerticalSunAreUnbent() {
		var tracer = Tracer(Grid((30, 32, 2, 3)));
		Assert.That(tracer.SunBlockedBent(new Vec3(20, 1, 0.5), new Vec3(0.8, 0, -0.6), Water), Is.EqualTo(tracer.SunBlocked(new Vec3(20, 1, 0.5), new Vec3(0.8, 0, -0.6))));
		// Straight overhead the bend is nothing: a box right above the receiver shades it either way.
		var over = Tracer(Grid((20, 22, 3, 4)));
		Assert.That(over.SunBlockedBent(new Vec3(21, 1, 0.5), new Vec3(0, 0, 1), Water), Is.True);
		Assert.That(over.SunBlockedBent(new Vec3(25, 1, 0.5), new Vec3(0, 0, 1), Water), Is.False);
	}

	[Test]
	public void ATexelOnAPostThroughTheSurfaceIsNotShadowedByItsOwnBody() {
		// A structure receiver on a post's side face just under the surface is not shadowed by the post it stands on (the leading-run rule of the first
		// leg), and the air leg, which belongs to nobody, takes no such skip.
		var tracer = Tracer(Grid((40, 41, 0, 13))).ForStructures();
		var sun = Toward(60);
		// West face of the post, 0.5 m under the surface: the sun is in the east, so the face is turned from it and not traced.
		Assert.That(tracer.SunVisibility(new Vec3(40, 1, Water - 0.5), new Vec3(-1, 0, 0), sun, Water), Is.EqualTo(1));
		// East face: turned toward the sun, nothing in the way, lit even at the surface.
		Assert.That(tracer.SunVisibility(new Vec3(41, 1, Water - 0.5), new Vec3(1, 0, 0), sun, Water), Is.EqualTo(1));
		// A receiver west of a wall's shadow zone but under a deck that spans the surface: its air leg meets the deck's body.
		var deck = Tracer(Grid((20, 30, Water - 0.5, Water + 0.5))).ForStructures();
		Assert.That(deck.SunVisibility(new Vec3(19, 1, Water - 2), new Vec3(0, 0, 1), Toward(45), Water), Is.EqualTo(0), "under the deck's west edge");
	}

	// ---- structure texels and plants ---------------------------------------------------------------------------------------------------

	[Test]
	public void AFaceTurnedFromTheAirSunButTowardTheRefractedOneIsTracedUnderWater() {
		var tracer = Tracer(Grid()).ForStructures();
		var sun = Toward(60);
		double tilt = 45 * Math.PI / 180;
		var normal = new Vec3(-Math.Sin(tilt), 0, Math.Cos(tilt));
		Assert.That(tracer.SunVisibility(new Vec3(20, 1, 3), normal, sun), Is.EqualTo(1), "in air it is turned away and is not traced");
		Assert.That(tracer.SunVisibility(new Vec3(20, 1, 3), normal, sun, Water), Is.EqualTo(1), "under water it faces the sun: open sky traced, lit");
		var shaded = Tracer(Grid((24, 26, 0, 13))).ForStructures();
		Assert.That(shaded.SunVisibility(new Vec3(20, 1, 3), normal, sun, Water), Is.EqualTo(0), "and a wall in the bent sun's way shades it");
	}

	[Test]
	public void AWetRegionsTexelsUnderWaterAreLitByTheRefractedSunAndDryOnesAreNot() {
		var frame = EnvironmentShadowTests.SunAt(60, 0);
		var field = EnvironmentField.Uniform(frame);
		var tracer = Tracer(Grid());
		var wet = new StructureLighting(field, SceneLights.None, waterHeight: Water).Bind(tracer);
		var dry = new StructureLighting(field, SceneLights.None).Bind(tracer);
		var up = new Vec3(0, 0, 1);
		const int grey = 0xB0B0B0;
		// Under the water the up-facing texel is lit by T_F cos(theta_i) instead of cos(theta_i): darker; above it, the same as a dry region's.
		var low = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(25, 0));
		int under = new StructureLighting(low, SceneLights.None, waterHeight: Water).Bind(tracer)(grey, false, new Vec3(20, 1, 3), up);
		int dryLow = new StructureLighting(low, SceneLights.None).Bind(tracer)(grey, false, new Vec3(20, 1, 3), up);
		int Sum(int rgb) => (rgb >> 16 & 0xFF) + (rgb >> 8 & 0xFF) + (rgb & 0xFF);
		Assert.That(Sum(under), Is.LessThan(Sum(dryLow)), "T_F cos(theta_i) < cos(theta_i) on a horizontal bed");
		int underDry = dry(grey, false, new Vec3(20, 1, 3), up);
		Assert.That(wet(grey, false, new Vec3(20, 1, Water + 2), up), Is.EqualTo(dry(grey, false, new Vec3(20, 1, Water + 2), up)));
		// No water height: every texel is as it was.
		var none = new StructureLighting(field, SceneLights.None, waterHeight: double.NegativeInfinity).Bind(tracer);
		Assert.That(none(grey, false, new Vec3(20, 1, 3), up), Is.EqualTo(underDry));
		// A wall that casts onto the water's bed by the bent ray shades a texel the straight ray would leave lit (and the reverse is not true).
		// Sun 60 degrees up: the bent tip of a wall standing through the surface is nearer the wall (about 34.5 m) than the straight one (about 32.7 m).
		var walled = Tracer(Grid((WallX, WallX + 0.5, 0, Water + 3)));
		var wetWalled = new StructureLighting(field, SceneLights.None, waterHeight: Water).Bind(walled);
		var dryWalled = new StructureLighting(field, SceneLights.None).Bind(walled);
		int Blue(TexelShade shade, double x) { int rgb = shade(grey, false, new Vec3(x, 1, 0.1), up); return (rgb >> 16 & 0xFF) + (rgb >> 8 & 0xFF) + (rgb & 0xFF); }
		Assert.That(Blue(wetWalled, 30), Is.LessThan(Blue(dryWalled, 30)), "lit either way: the beam's loss");
		Assert.That(Blue(wetWalled, 33.5), Is.GreaterThan(Blue(dryWalled, 33.5)), "the straight ray is shadowed there, the bent one clears the wall's top");
		Assert.That(Blue(wetWalled, 37), Is.LessThan(Blue(dryWalled, 37)), "shadowed either way: the sky's light alone, dimmed through the water");
		// The texel's depth is its region's water height less its own height, so a deeper texel keeps less, red first.
		int Red(int rgb) => rgb >> 16 & 0xFF;
		int Bl(int rgb) => rgb & 0xFF;
		int shallow = wet(grey, false, new Vec3(20, 1, Water - 1), up), deep = wet(grey, false, new Vec3(20, 1, 0.5), up);
		Assert.That(Sum(deep), Is.LessThan(Sum(shallow)));
		Assert.That(Red(deep) - Bl(deep), Is.LessThan(Red(shallow) - Bl(shallow)), "the grid's water takes red first");
		var expected = new LightGrade(frame, SceneLights.None).Shade(new SkiaSharp.SKColor(0xB0, 0xB0, 0xB0), new SurfacePoint(20, 1, 0.5, up, false, 0, Water - 0.5));
		var display = new DisplayStep(frame);
		var shownExpected = display.Apply(expected);
		Assert.That(deep, Is.EqualTo(shownExpected.Red << 16 | shownExpected.Green << 8 | shownExpected.Blue), "the texel is the grade at its own depth, displayed");
	}

	[Test]
	public async Task APlantsCrownShadesTheBedAlongTheBentRay() {
		const float ground = 30;
		const double water = 80;
		var terrain = Fixtures.Terrain((_, _) => ground, water: 0);
		await using var cache = new TextureCache(PlantFixtures.Textures.For(2).Read);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
		var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(40, 0));
		var tree = PlantInstanceTests.Own(PlantFixtures.Tree(100, 128, ground, 2, new Vector3(8, 8, 12), Quaternion.Identity));
		var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, terrain, [tree], field, 256, CancellationToken.None);
		var occluder = new PlantOccluder(plants.Casters, CancellationToken.None);
		var sun = field.ShadowDirections[field.ShadowGroupOf(0)];
		var refracted = Underwater.Refract(sun)!.Value.Direction;
		int bentOnly = 0, straightOnly = 0, blocked = 0, count = 0;
		for (double x = 70; x < 104; x += 0.25, ++count) {
			var origin = new Vec3(x, 128, ground + 0.2);
			bool bent = occluder.SunBlocksBent(origin, sun, water), viaRefracted = occluder.SunBlocks(origin, refracted), straight = occluder.SunBlocks(origin, sun);
			// The tree is wholly under the water (30 + 12 m < 80 m): its shadow is the straight shadow of the refracted sun.
			Assert.That(bent, Is.EqualTo(viaRefracted), $"x {x}");
			Assert.That(occluder.SunBlocksBent(origin, sun, double.NegativeInfinity), Is.EqualTo(straight), $"no water, x {x}");
			Assert.That(occluder.SunBlocksBent(origin, sun, ground), Is.EqualTo(straight), $"the water at the origin's feet, x {x}");
			if (bent) ++blocked;
			if (bent && !straight) ++bentOnly;
			if (straight && !bent) ++straightOnly;
		}
		TestContext.Out.WriteLine($"{blocked} of {count} bed points shaded by the bent ray; {bentOnly} only by it, {straightOnly} only by the straight one");
		Assert.That(blocked, Is.GreaterThan(0));
		Assert.That(bentOnly + straightOnly, Is.GreaterThan(0), "the bend moves the shadow");
		// The grid's sample: a point in the shadow of the bent ray sees less sun than the straight bake would have said.
		var tracer = new ShadowTracer(null, (_, _) => ground, 0.25);
		var wet = new PlantLighting.Sampler(field, tracer, occluder, SceneLights.None, true, true, water);
		var dry = new PlantLighting.Sampler(field, tracer, occluder, SceneLights.None, true, true);
		var (group, index, frame) = plants.Delivered.Single();
		var instance = group.Instances[index];
		var wetGrid = PlantLighting.Light(wet, group.Kind, group.Species, group.Look, instance, frame, PlantLighting.GridSide, CancellationToken.None);
		var dryGrid = PlantLighting.Light(dry, group.Kind, group.Species, group.Look, instance, frame, PlantLighting.GridSide, CancellationToken.None);
		Assert.That(wetGrid.Length, Is.EqualTo(dryGrid.Length));
		Assert.That(wetGrid.Where((_, i) => i % 4 == 3).Sum(v => (int)v), Is.Not.EqualTo(dryGrid.Where((_, i) => i % 4 == 3).Sum(v => (int)v)), "the crown's own shading moves with the bend");
		var wetNone = new PlantLighting.Sampler(field, tracer, occluder, SceneLights.None, true, true, double.NegativeInfinity);
		Assert.That(PlantLighting.Light(wetNone, group.Kind, group.Species, group.Look, instance, frame, PlantLighting.GridSide, CancellationToken.None), Is.EqualTo(dryGrid));
	}

	[Test]
	public async Task ASubmergedPlantCarriesTheWatersTintOnItsOwnNodeAndADryOneNothing() {
		// A tree whose middle is under the water gets the tint, as the bytes the page multiplies its sun and sky light by.
		const float ground = 30;
		var terrain = Fixtures.Terrain((_, _) => ground, water: 0);
		await using var cache = new TextureCache(PlantFixtures.Textures.For(2, 3).Read);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
		var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(60, 0));
		var tree = PlantInstanceTests.Own(PlantFixtures.Tree(100, 128, ground, 2, new Vector3(8, 8, 12), Quaternion.Identity));
		// Another species on a pier above the wet case's water (70 m): its node is never tinted.
		var high = PlantInstanceTests.Own(PlantFixtures.Tree(150, 128, 75, 3, new Vector3(4, 4, 6), Quaternion.Identity));
		var tracer = new ShadowTracer(null, (_, _) => ground, 0.25);

		async Task<RegionPlants> Bake(double waterHeight) {
			var plants = await RegionPlants.BuildAsync(renderer, PlantInstanceTests.GroveRegion, terrain, [tree, high], field, 256, CancellationToken.None);
			PlantLighting.Bake(plants, field, tracer, null, SceneLights.None, true, true, CancellationToken.None, waterHeight: waterHeight);
			return plants;
		}
		var dry = await Bake(double.NegativeInfinity);
		var dryBytes = dry.Content.Write();
		Assert.That(dry.Content.Groups.SelectMany(g => g.Instances).All(i => i.Water == null), "a dry region: no tint");
		Assert.That(System.Text.Encoding.ASCII.GetString(dryBytes).Contains(PlantContent.WaterAttribute), Is.False, "and no attribute");
		var shallow = await Bake(ground + 0.5);
		Assert.That(shallow.Content.Groups.SelectMany(g => g.Instances).All(i => i.Water == null), "middles above the water: no tint");
		Assert.That(shallow.Content.Write(), Is.EqualTo(dryBytes), "nor any byte of difference: the grids see no water on their own bent rays here");

		var wet = await Bake(70);
		var treeGroup = wet.Content.Groups.Single(g => g.Species == 2);
		Assert.That(wet.Content.Groups.Single(g => g.Species == 3).Instances.Single().Water, Is.Null, "above the water");
		var tint = treeGroup.Instances.Single().Water;
		Assert.That(tint, Is.Not.Null);
		TestContext.Out.WriteLine($"tint at about {40 - 6} m: {string.Join(", ", tint)}");
		Assert.That(tint[3], Is.EqualTo(255));
		Assert.That(tint[0], Is.LessThan(tint[1]), "the grid's water takes red first");
		Assert.That(tint[1], Is.LessThanOrEqualTo(tint[2]));
		Assert.That(tint[2], Is.LessThan(255));
		// The tint is the look's own: a deeper plant is darker.
		var look = treeGroup.Look.Light;
		var deeper = look.WaterTint(1, 30);
		var nearer = look.WaterTint(1, 3);
		Assert.That(deeper[0] + deeper[1] + deeper[2], Is.LessThan(nearer[0] + nearer[1] + nearer[2]));
		// The content carries the attribute on the tree's node, and reads back the same tint; a node without a submerged plant has none.
		var bytes = wet.Content.Write();
		var read = PlantContent.Read(bytes);
		Assert.That(read.Groups.Single(g => g.Species == 2).Instances.Single().Water, Is.EqualTo(tint));
		var (root, _, document) = Glb.Chunks(bytes);
		using (document) {
			var nodes = root.GetProperty("nodes").EnumerateArray().ToList();
			int withWater = nodes.Count(n => n.GetProperty("extensions").GetProperty(PlantContent.Extension).GetProperty("attributes").TryGetProperty(PlantContent.WaterAttribute, out _));
			int submergedGroups = wet.Content.Groups.Count(g => g.Instances.Exists(i => i.Water != null));
			Assert.That(withWater, Is.EqualTo(submergedGroups));
			Assert.That(withWater, Is.EqualTo(1), "the submerged species' node alone");
			Assert.That(nodes.Count, Is.EqualTo(2));
		}
		// A parent keeps the tint of a submerged plant it keeps (the tree is tall enough for zoom 2).
		var parent = PlantContent.Compose([(read, 0, 0)], 2);
		Assert.That(parent?.Groups.SelectMany(g => g.Instances).Any(i => i.Water != null), Is.True);
	}
}
