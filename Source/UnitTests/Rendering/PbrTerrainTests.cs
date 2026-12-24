using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D.Structures;
using Anaximander.ViewerTerrain;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using CoreJ2K.Skia;
using SkiaSharp;
using UnitTests.Plants;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0086: PBR terrain. The weight vectors against the viewer's <c>get_terrain_mix_weights</c> written out
/// in single precision, the planar mapping and its transform against <c>terrain_texture_transform</c>, the normal map's frame against the face path's
/// <c>tangent_space_transform</c>, the legacy fallback, the classic path's means, the drape key, and render goldens for a flat and a textured set.
/// The goldens were recorded after the before (44a59644: the legacy textures) and after pictures were compared side by side.
/// An amendment re-recorded three after the same comparison and tests the viewer's fallback rule.
/// </summary>
[TestFixture, Category("Rendering")]
public class PbrTerrainTests {
	// SHA-256 of the bitmap bytes, recorded after the side-by-side review. The three textured goldens that environments draw were recorded again in
	// an amendment of ADR 0086 (the sky's reflection read from the reflected-sky table, PbrTerrain.Version 2): 0.3% of their pixels differ, by 1/255 at most;
	// the flat set (roughness 1: the sky term is the hemisphere mean either way) and the disabled path are unchanged.
	private static readonly Dictionary<string, string> Goldens = new() {
		["flat-default"] = "8EBB24D7B8C2647C9385F0AB0D117395B8841266FF9EECDA37D53B0C4EEFDFF0",
		["flat-classic"] = "A291432401A8E121E13AA6E51FD211F00B1191AD464E5D6B95C2C641C0DA5F5D",
		["flat-disabled"] = "1A3B9E93F74351A340995808F965FED80DA534772784D6EADEC391EC92012F70",
		["textured-default"] = "3AD7C58C5E502CFF92A215B355D84E56399B541A2639F154074D69E864B7B0DE",
		["textured-classic"] = "210DA00F465CAF66810B269F41BAD4B8B3537196AFDF5A13F4D403D0926141FE",
		["textured-disabled"] = "ED57ADDD0CB82C6C186A7EC35873341B9100871C17A69C0424112A103BCA7612",
		["textured-drape"] = "7ECBB793BAA31FC6B96FC396051DDB695D0460DF407E2D5C04521BA7CF3C1D70",
	};

	// ---- Weights ------------------------------------------------------------------------------------------------------------------------

	/// <summary>The viewer's <c>get_terrain_mix_weights</c> (pbrterrainUtilF.glsl) written out in single precision, from the ramp's three alphas.</summary>
	private static float[] ViewerWeights(float alpha1, float alpha2, float alphaFinal) {
		static float Mix(float a, float b, float t) => a * (1 - t) + b * t;
		float[] x = [1, 0, 0, 0], y = [0, 1, 0, 0], z = [0, 0, 1, 0], w = [0, 0, 0, 1];
		var weight = new float[4];
		for (int i = 0; i < 4; ++i) weight[i] = Mix(Mix(w[i], z[i], alpha2), Mix(y[i], x[i], alpha1), alphaFinal) - 0.1f;
		for (int i = 0; i < 4; ++i) weight[i] *= Math.Max(0, (int)MathF.Ceiling(weight[i]));
		float sum = weight[0] + weight[1] + weight[2] + weight[3];
		return weight.Select(v => v / sum).ToArray();
	}

	private static double[] OurWeights(double a1, double a2, double final) {
		// TerrainRamp.Weights' composition of the three alphas, then the threshold.
		var (w0, w1, w2, w3) = PbrTerrain.Weights(a1 * final, (1 - a1) * final, a2 * (1 - final), (1 - a2) * (1 - final));
		return [w0, w1, w2, w3];
	}

	[TestCase(1, 1, 1, new[] { 1d, 0, 0, 0 })]
	[TestCase(0, 0, 0, new[] { 0d, 0, 0, 1 })]
	// Raw (0.4, 0.1, 0.15, 0.35): the second is exactly the threshold and is dropped; the rest less 0.1 over their sum 0.6.
	[TestCase(0.8, 0.3, 0.5, new[] { 0.3 / 0.6, 0, 0.05 / 0.6, 0.25 / 0.6 })]
	// Raw (0.25, 0.25, 0.25, 0.25): each 0.15 of 0.6.
	[TestCase(0.5, 0.5, 0.5, new[] { 0.25, 0.25, 0.25, 0.25 })]
	// Raw (0.06, 0.54, 0.32, 0.08): two drop below the threshold, (0.44, 0.22) over 0.66.
	[TestCase(0.1, 0.8, 0.6, new[] { 0, 0.44 / 0.66, 0.22 / 0.66, 0 })]
	public void WeightsAreTheViewersThresholdedAndRenormalized(double a1, double a2, double final, double[] expected) {
		var ours = OurWeights(a1, a2, final);
		Assert.That(ours, Is.EqualTo(expected).Within(1e-12));
		Assert.That(ours, Is.EqualTo(ViewerWeights((float)a1, (float)a2, (float)final).Select(v => (double)v)).Within(2e-6));
	}

	[Test]
	public void WeightsMatchTheViewerOverTheRamp() {
		// Every composition and row the ramp can produce, through TerrainRamp's alphas: against the viewer's single-precision formula.
		for (double c = 0; c <= 3; c += 1 / 64d)
			for (double r = 0; r <= 1; r += 1 / 16d) {
				double a1 = TerrainRamp.Sample(c, r), a2 = TerrainRamp.Sample(c - 2, r), final = TerrainRamp.Sample(c - 1, r);
				var (w0, w1, w2, w3) = TerrainRamp.Weights(c, r);
				var (p0, p1, p2, p3) = PbrTerrain.Weights(w0, w1, w2, w3);
				double[] ours = [p0, p1, p2, p3];
				var viewer = ViewerWeights((float)a1, (float)a2, (float)final);
				for (int i = 0; i < 4; ++i)
					Assert.That(ours[i], viewer[i] == 0 && ours[i] < 1e-5 ? Is.LessThan(1e-5) : Is.EqualTo(viewer[i]).Within(2e-6), $"comp {c} row {r} weight {i}");
				Assert.That(ours.Sum(), Is.EqualTo(1).Within(1e-12));
				Assert.That(ours, Is.All.InRange(0d, 1d));
			}
	}

	[Test]
	public void AtTheRampsEndsOneMaterialIsAlone() {
		// Composition 0: the legacy mix keeps 0.8 % of the others; the threshold drops them, so the first material is alone, as in the viewer.
		var (w0, w1, w2, w3) = TerrainRamp.Weights(0, 0.5);
		Assert.That(w0, Is.LessThan(1));
		Assert.That(PbrTerrain.Weights(w0, w1, w2, w3), Is.EqualTo((1d, 0d, 0d, 0d)));
		(w0, w1, w2, w3) = TerrainRamp.Weights(3, 0.5);
		Assert.That(PbrTerrain.Weights(w0, w1, w2, w3), Is.EqualTo((0d, 0d, 0d, 1d)));
	}

	// ---- Mapping ------------------------------------------------------------------------------------------------------------------------

	private static PbrMaterialValues Values(float r, float g, float b, float metallic = 0, float roughness = 1, PbrTransform? transform = null) {
		var values = new PbrMaterialValues { Metallic = metallic, Roughness = roughness };
		values.BaseColor[0] = r; values.BaseColor[1] = g; values.BaseColor[2] = b;
		if (transform is { } t) values.Transforms[PbrMaterialValues.BaseColorSlot] = t;
		return values;
	}

	/// <summary>The viewer's planar terrain UV for a vertex at region (x, y) metres (pbrterrainV.glsl, terrain_texture_transform, textureUtilV.glsl's
	/// khr_texture_transform as GLSL's column-major mat3), with RenderTerrainPBRScale folded into the scale; the sampler's V counts from the image's
	/// decoded row 0, which is our image's bottom row.</summary>
	private static (double U, double V) ViewerUv(double x, double y, PbrTransform t) {
		double sx = t.ScaleX / 8.0, sy = t.ScaleY / 8.0, c = Math.Cos(t.Rotation), s = Math.Sin(t.Rotation);
		double px = x, py = -y;                       // texcoord.y = -texcoord.y
		double qx = sx * px, qy = sy * py;            // scale_mat
		double rx = c * qx + s * qy, ry = -s * qx + c * qy; // rotation_mat: columns (cos, -sin) and (sin, cos)
		double ux = rx + t.OffsetX, uy = ry + t.OffsetY;    // offset_mat
		return (ux, -uy);                             // texcoord.y = -texcoord.y
	}

	[Test]
	public void TheMappingIsTheViewersPlanarTransform() {
		var transforms = new[] {
			PbrTransform.Default,
			new PbrTransform(0, 0, 2, 2, 0.5236f),          // the dev grid's slot 2: scale 2, 30 degrees
			new PbrTransform(0.25f, 0.1f, 2, 3, 0.5236f),
			new PbrTransform(-0.4f, 0.7f, -1.5f, 0.5f, -2.1f), // a mirror
		};
		foreach (var t in transforms) {
			var material = new PbrTerrainMaterial(Values(1, 1, 1, transform: t), null, null, null, null);
			foreach (var (x, y) in new[] { (0d, 0d), (8d, 0d), (0d, 8d), (3.25, 17.5), (255d, 255d), (128.4, 61.9) }) {
				var (u, row) = material.Coordinate(x, y);
				var (vu, vv) = ViewerUv(x, y, t);
				Assert.That(u, Is.EqualTo(vu).Within(1e-9), $"{t} u at ({x}, {y})");
				Assert.That(row, Is.EqualTo(1 - vv).Within(1e-9), $"{t} row at ({x}, {y})");
			}
		}
		// Untransformed: 8 m a repeat, the image upright on a north-up map (north is toward the image's top row).
		var plain = new PbrTerrainMaterial(Values(1, 1, 1), null, null, null, null);
		Assert.That(plain.Coordinate(4, 2), Is.EqualTo((0.5, 0.75)));
		Assert.That(plain.Coordinate(4, 6), Is.EqualTo((0.5, 0.25)));
	}

	[Test]
	public void TheLevelIsClosestToTheFootprintAtTheMaterialsRepeat() {
		var texture = TerrainDetail.FromRgba(64, 64, new byte[64 * 64 * 4]);
		// 8 m over 64 texels is 0.125 m: a 0.25 m footprint takes the 32 level (0.25 m), 1 m the 8 level, the scale-2 transform halves the repeat.
		Assert.That(texture.Levels[PbrTerrainField.LevelFor(texture, 0.25, 8)].Width, Is.EqualTo(32));
		Assert.That(texture.Levels[PbrTerrainField.LevelFor(texture, 1, 8)].Width, Is.EqualTo(8));
		Assert.That(texture.Levels[PbrTerrainField.LevelFor(texture, 1, 4)].Width, Is.EqualTo(4));
		Assert.That(texture.Levels[PbrTerrainField.LevelFor(texture, 16, 8)].Width, Is.EqualTo(1));
	}

	[Test]
	public void TheNormalMapsFrameIsTheFacePathsTangentSpaceTransform() {
		// For flat ground the terrain's frame is (east, north, up), sign +1; each material's transform turns it as the face path's (and the viewer's)
		// tangent_space_transform does. Both must give the same world normal for the same tangent-space texel.
		var up = new Vec3(0, 0, 1);
		var vectors = new[] { (0.3, 0.2, 0.93), (-0.5, 0.1, 0.86), (0.0, -0.6, 0.8) };
		foreach (var t in new[] { PbrTransform.Default, new PbrTransform(0, 0, 2, 2, 0.5236f), new PbrTransform(0, 0, -1, 1, 1.2f), new PbrTransform(0, 0, 1, -2, -2.5f) }) {
			var material = new PbrTerrainMaterial(Values(1, 1, 1, transform: t), null, null, null, null);
			var (tangent, sign) = PbrTriangleFrame.ApplyNormalTransform(new Vec3(1, 0, 0), 1, up, t);
			var bitangent = new Vec3(-tangent.Y, tangent.X, 0) * sign; // sign * cross(up, T)
			foreach (var (x, y, z) in vectors) {
				var expected = (tangent * x + bitangent * y + up * z).Normalized();
				var (tx, ty) = material.ToTerrainFrame(x, y);
				var ours = PbrTerrainField.Perturb(up, tx, ty, z);
				Assert.That(ours.Near(expected, 1e-12), Is.True, $"{t}: {ours} against {expected}");
			}
		}
	}

	[Test]
	public void OnASlopeTheTangentIsEastInTheSurface() {
		// A slope rising to the north: the tangent stays east, the bitangent climbs the slope.
		var normal = new Vec3(0, -0.6, 0.8);
		var east = PbrTerrainField.Perturb(normal, 1, 0, 0);
		Assert.That(east.Near(new Vec3(1, 0, 0), 1e-12), Is.True);
		var north = PbrTerrainField.Perturb(normal, 0, 1, 0);
		Assert.That(north.Near(new Vec3(0, 0.8, 0.6), 1e-12), Is.True);
		Assert.That(PbrTerrainField.Perturb(normal, 0, 0, 1), Is.EqualTo(normal));
	}

	[Test]
	public void TheClassicMeanIsTheTexturesMeanTimesTheFactorDisplayed() {
		var plain = new PbrTerrain(Enumerable.Range(0, 4).Select(_ => new PbrTerrainMaterial(Values(0.65f, 0.3f, 0.25f), null, null, null, null)).ToArray());
		static byte Encode(double linear) => DisplayTransform.ToByte(WaterFog.LinearToSrgb(linear));
		Assert.That(plain.MeanColor(0), Is.EqualTo(System.Drawing.Color.FromArgb(Encode(0.65f), Encode(0.3f), Encode(0.25f))), "no texture: the factor alone");
		var grey = TerrainDetail.FromRgba(2, 2, [100, 150, 200, 255, 100, 150, 200, 255, 100, 150, 200, 0, 100, 150, 200, 0]);
		var textured = new PbrTerrain(Enumerable.Range(0, 4).Select(_ => new PbrTerrainMaterial(Values(0.5f, 1, 1), grey, null, null, null)).ToArray());
		Assert.That(textured.MeanColor(2), Is.EqualTo(System.Drawing.Color.FromArgb(Encode(WaterFog.SrgbToLinear(100 / 255d) * 0.5),
			Encode(WaterFog.SrgbToLinear(150 / 255d)), Encode(WaterFog.SrgbToLinear(200 / 255d)))), "alpha ignored, linear times the factor");
	}

	[Test]
	public void LinearizationOfFilteredValuesIsTheViewersFunction() {
		for (double v = 0; v <= 255; v += 0.37)
			Assert.That(PbrTerrainField.Linear(v), Is.EqualTo(WaterFog.SrgbToLinear(v / 255)).Within(1e-7), $"{v}");
		Assert.That(PbrTerrainField.Linear(255), Is.EqualTo(1).Within(1e-15));
		Assert.That(PbrTerrainField.Linear(0), Is.Zero);
	}

	// ---- The scene ----------------------------------------------------------------------------------------------------------------------

	internal const double Water = 20;

	/// <summary>A ramp from 5 m in the west to 70 m in the east, with ridges running east to west, under water west of about 50 m: every band of
	/// Halcyon's default elevations (start 10, range 60) and slopes for the hillshade and normal maps.</summary>
	internal static Terrain Ramp() {
		var terrain = Fixtures.Terrain((x, y) => 5 + 65 * x / 255d + 6 * Math.Sin(y / 12d), Water);
		foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) {
			Fixtures.Set(terrain, "Elevation" + corner + "Low", 10d);
			Fixtures.Set(terrain, "Elevation" + corner + "High", 60d);
		}
		return terrain;
	}

	/// <summary>The development grid's flat-colour set (Map Lab Terrain, 1010,1000; Halcyon's LabBuild): brick, grass, rock and sand, metallic 0,
	/// roughness 1, no textures, no overrides.</summary>
	internal static TerrainMaterialSet FlatSet(SculptRenderTests.Assets assets) => new(Guid.NewGuid(), [
		PbrScene.Material(assets, PbrScene.Json([0.65f, 0.3f, 0.25f, 1], 0, 1)),
		PbrScene.Material(assets, PbrScene.Json([0.3f, 0.6f, 0.25f, 1], 0, 1)),
		PbrScene.Material(assets, PbrScene.Json([0.5f, 0.5f, 0.52f, 1], 0, 1)),
		PbrScene.Material(assets, PbrScene.Json([0.85f, 0.78f, 0.55f, 1], 0, 1)),
	], null, null);

	private static byte[] Encode(int size, Func<int, int, SKColor> texel) {
		using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
		for (int y = 0; y < size; ++y)
			for (int x = 0; x < size; ++x) bitmap.SetPixel(x, y, texel(x, y));
		return PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless());
	}

	/// <summary>The development grid's overrides blob of Map Lab PBR Terrain (1010,1030): slot 2 (index 1), every transform scale 2, rotation 30 degrees.</summary>
	internal static readonly byte[] DevGridOverrides = Convert.FromHexString("0A47" + "0801" + "6A0F150000004015000000401D920A063F" + "720F150000004015000000401D920A063F"
		+ "7A0F150000004015000000401D920A063F" + "82010F150000004015000000401D920A063F");

	/// <summary>
	/// A textured set like Map Lab PBR Terrain's: a green cell pattern low, a pale sand with an arrow (asymmetric, so a transform shows) under the dev
	/// grid's slot 2 override (scale 2, 30 degrees), the bricks of ADR 0083 with their normal and metallic-roughness maps (metallic 0.5), and a dark
	/// red-brown pebble pattern high with a faint emissive factor.
	/// </summary>
	internal static TerrainMaterialSet TexturedSet(SculptRenderTests.Assets assets) {
		var green = assets.Add(Encode(32, (x, y) => ((x / 4 + y / 4) % 2 == 0) ? new SKColor(70, 140, 60) : new SKColor(40, 100, 45))).Id;
		var sand = assets.Add(Encode(32, (x, y) => {
			bool shaft = x >= 14 && x < 18 && y >= 10 && y < 28, head = y >= 4 && y < 12 && Math.Abs(x - 16) <= (y - 4);
			return shaft || head ? new SKColor(150, 120, 70) : new SKColor(225, 205, 160);
		})).Id;
		var pebbles = assets.Add(Encode(32, (x, y) => ((x * 7 + y * 13) % 11) < 4 ? new SKColor(110, 60, 45) : new SKColor(80, 40, 30))).Id;
		var bricks = PbrScene.Data(assets);
		return new TerrainMaterialSet(Guid.NewGuid(), [
			PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 1, baseTexture: green)),
			PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 0.9f, baseTexture: sand)),
			PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0.5f, 1, baseTexture: bricks.BricksBase, normalTexture: bricks.BricksNormal,
				metallicRoughnessTexture: bricks.BricksOrm)),
			PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 1, baseTexture: pebbles, emissive: [0.05f, 0.01f, 0f])),
		], DevGridOverrides, null);
	}

	internal static async Task<DirectBitmap> RenderAsync(SculptRenderTests.Assets assets, EnvironmentFrame frame, TerrainMaterialSet set, Terrain terrain = null,
			Action<OBBRenderer> configure = null, int pixels = 256) {
		await using var cache = PbrScene.Cache(assets);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
		configure?.Invoke(renderer);
		var image = new DirectBitmap(pixels, pixels);
		try {
			await renderer.RenderAsync(terrain ?? Ramp(), new Vector2(1000, 1000), Array.Empty<Prim>(), image, CancellationToken.None, frame, Array.Empty<PrimLight>(), set);
			return image;
		} catch { image.Dispose(); throw; }
	}

	internal static IEnumerable<(string Name, EnvironmentFrame Frame)> Frames() {
		yield return ("default", EnvironmentFrame.Default);
		yield return ("classic", UnitTests.Eep.TestFrames.Fixed(s => s with { ProbePresent = false, ProbeAmbiance = 0 }));
		yield return ("disabled", null);
	}

	[Test]
	public async Task TheFlatAndTexturedSetsAreDrawnFromTheirMaterials() {
		var hashes = new Dictionary<string, string>();
		var assets = new SculptRenderTests.Assets();
		var flat = FlatSet(assets);
		var textured = TexturedSet(assets);
		foreach (var (name, frame) in Frames()) {
			using var legacy = await RenderAsync(assets, frame, null);
			Fixtures.Review($"pbr-terrain-legacy-{name}.png", legacy.Bitmap);
			using var a = await RenderAsync(assets, frame, flat);
			Fixtures.Review($"pbr-terrain-flat-{name}.png", a.Bitmap);
			hashes[$"flat-{name}"] = EnvironmentScene.Hash(a);
			using var b = await RenderAsync(assets, frame, textured);
			Fixtures.Review($"pbr-terrain-textured-{name}.png", b.Bitmap);
			hashes[$"textured-{name}"] = EnvironmentScene.Hash(b);
			Assert.That(EnvironmentScene.Hash(a), Is.Not.EqualTo(EnvironmentScene.Hash(legacy)), name + ": the flat set replaces the legacy textures");
			Assert.That(EnvironmentScene.Hash(b), Is.Not.EqualTo(EnvironmentScene.Hash(a)), name + ": the textures show");
			// The same inputs give the same bytes (rows run in parallel, ADR 0085).
			using var again = await RenderAsync(assets, frame, textured);
			Assert.That(EnvironmentScene.Hash(again), Is.EqualTo(EnvironmentScene.Hash(b)), name + ": deterministic");
		}
		// The 3D drape: the same passes, no haze (ADR 0058), at 256 px here.
		{
			await using var cache = PbrScene.Cache(assets);
			var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
			using var drape = new DirectBitmap(256, 256);
			await renderer.RenderDrapeAsync(Ramp(), new Vector2(1000, 1000), drape, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default),
				Array.Empty<PrimLight>(), terrainMaterials: textured);
			Fixtures.Review("pbr-terrain-textured-drape.png", drape.Bitmap);
			hashes["textured-drape"] = EnvironmentScene.Hash(drape);
		}
		AssertGoldens(hashes);
	}

	[Test]
	public async Task AFlatMaterialAloneIsLitByPbrShadeAtTheHillshadeNormal() {
		// Start 100 m above flat ground at 40 m: the composition is 0 everywhere, so the first material is alone (the threshold drops the rest).
		var terrain = Fixtures.Terrain((_, _) => 40, 0);
		foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) { Fixtures.Set(terrain, "Elevation" + corner + "Low", 100d); Fixtures.Set(terrain, "Elevation" + corner + "High", 60d); }
		var assets = new SculptRenderTests.Assets();
		using var image = await RenderAsync(assets, EnvironmentFrame.Default, FlatSet(assets), terrain);
		var grade = new LightGrade(EnvironmentFrame.Default, SceneLights.None);
		var sample = PbrSample.Plain(new Vec3(0.65f, 0.3f, 0.25f), 0, 1, SurfacePoint.Up);
		var lit = grade.ShadePbrTerrain(sample, new SurfacePoint(128.5, 128.5, 40, SurfacePoint.Up, false), 255);
		// The overhead haze follows the light grade, as for every pixel (E3).
		using var expected = new DirectBitmap(1, 1);
		expected.Bitmap.Erase(lit);
		var pixels = new PixelEnvironment(EnvironmentField.Uniform(EnvironmentFrame.Default), 1, 1);
		pixels.BuildLooks(SceneLights.None);
		pixels.ApplyHaze(expected.Bitmap, CancellationToken.None);
		Assert.That(image.Bitmap.GetPixel(128, 128), Is.EqualTo(expected.Bitmap.GetPixel(0, 0)));
		Assert.That(image.Bitmap.GetPixel(10, 200), Is.EqualTo(expected.Bitmap.GetPixel(0, 0)), "flat ground: every pixel alike");
	}

	// ---- The fallback follows the viewer -------------------------------------------------------------------------------

	private static async Task<(DirectBitmap Image, List<string> Warnings)> RenderWarnedAsync(SculptRenderTests.Assets assets, EnvironmentFrame frame, TerrainMaterialSet set) {
		var warnings = new List<string>();
		await using var cache = PbrScene.Cache(assets);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false, TerrainWarning = warnings.Add };
		var image = new DirectBitmap(256, 256);
		try {
			// Twice: the warning is for the region, not for each render.
			await renderer.RenderAsync(Ramp(), new Vector2(1000, 1000), Array.Empty<Prim>(), image, CancellationToken.None, frame, Array.Empty<PrimLight>(), set);
			await renderer.RenderAsync(Ramp(), new Vector2(1000, 1000), Array.Empty<Prim>(), image, CancellationToken.None, frame, Array.Empty<PrimLight>(), set);
			return (image, warnings);
		} catch { image.Dispose(); throw; }
	}

	/// <summary>The viewer's <c>LLGLTFMaterial::sDefault</c> as a material document: base white, metallic 1, roughness 1, no textures.</summary>
	private static string DefaultJson() => PbrScene.Json([1, 1, 1, 1], 1, 1);

	[Test]
	public async Task OnlyARegionWithNoLoadingMaterialDrawsTheLegacyTexturesWithOneWarning() {
		var assets = new SculptRenderTests.Assets();
		var good = FlatSet(assets);
		var garbage = () => assets.Add(new byte[] { 1, 2, 3 }, 57).Id;
		var faults = new (string Name, TerrainMaterialSet Set)[] {
			("four missing materials", good with { Materials = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()] }),
			("four malformed materials", good with { Materials = [garbage(), garbage(), garbage(), garbage()] }),
			("missing and malformed materials", good with { Materials = [Guid.NewGuid(), garbage(), Guid.NewGuid(), garbage()] }),
			("no material and oversized overrides", good with { Materials = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()], OverridesOversizeBytes = 70_000 }),
		};
		foreach (var frame in new[] { EnvironmentFrame.Default, null }) {
			using var legacy = await RenderAsync(assets, frame, null);
			foreach (var (name, set) in faults) {
				var (image, warnings) = await RenderWarnedAsync(assets, frame, set);
				using (image) Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(EnvironmentScene.Hash(legacy)), name);
				Assert.That(warnings, Has.Count.EqualTo(1), name + ": one warning for the region, not one per render");
				Assert.That(warnings[0], Does.Contain(set.Region.ToString()).And.Contain("legacy terrain textures"), name);
			}
		}
	}

	[Test]
	public async Task AMissingOrMalformedMaterialIsTheViewersDefaultMaterialAndTheOthersAreDrawn() {
		// llvlcomposition.cpp 299-310 (non-strict) and lldrawpoolterrain.cpp 370-374: a slot whose material did not load is LLGLTFMaterial::sDefault, with
		// no override (the viewer applies the override to the material it loaded). TexturedSet's one override is on slot 2 (index 1).
		var assets = new SculptRenderTests.Assets();
		foreach (var make in new Func<TerrainMaterialSet>[] { () => FlatSet(assets), () => TexturedSet(assets) }) {
			var good = make();
			foreach (int slot in new[] { 0, 1, 2, 3 }) {
				Guid[] Replace(Guid with) { var ids = good.Materials.ToArray(); ids[slot] = with; return ids; }
				var asDefault = good with { Materials = Replace(PbrScene.Material(assets, DefaultJson())), Overrides = null };
				foreach (var (name, broken) in new[] { ("missing", Guid.NewGuid()), ("malformed", assets.Add(new byte[] { 1, 2, 3 }, 57).Id) }) {
					var set = good with { Materials = Replace(broken) };
					foreach (var frame in new[] { EnvironmentFrame.Default, null }) {
						// Only the slot's own override is gone: TexturedSet's override is on slot 2, so on another slot the others keep theirs.
						var expected = slot == 1 || good.Overrides == null ? asDefault : asDefault with { Overrides = good.Overrides };
						using var legacy = await RenderAsync(assets, frame, null);
						using var whole = await RenderAsync(assets, frame, good);
						var (image, warnings) = await RenderWarnedAsync(assets, frame, set);
						using (image) {
							using var reference = await RenderAsync(assets, frame, expected);
							Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(EnvironmentScene.Hash(reference)), $"slot {slot + 1} {name}, frame {frame != null}: drawn as the default material");
							Assert.That(EnvironmentScene.Hash(image), Is.Not.EqualTo(EnvironmentScene.Hash(legacy)), "not the legacy textures");
							Assert.That(EnvironmentScene.Hash(image), Is.Not.EqualTo(EnvironmentScene.Hash(whole)), "the slot shows");
						}
						Assert.That(warnings, Has.Count.EqualTo(1), "one warning for the region");
						Assert.That(warnings[0], Does.Contain(set.Region.ToString()).And.Contain(broken.ToString()).And.Not.Contain("legacy"));
					}
				}
			}
		}
	}

	[Test]
	public async Task AMissingOrUndecodableTextureIsWhiteAndAMissingNormalMapIsFlat() {
		// llfetchedgltfmaterial.cpp 97-136: a texture that is not there binds white (base, metallic-roughness, emissive) or the flat normal image.
		var assets = new SculptRenderTests.Assets();
		var bricks = PbrScene.Data(assets);
		var undecodable = assets.Add(new byte[] { 1, 2, 3 }, 0).Id;
		float[] emissive = [0.2f, 0.1f, 0.05f];
		TerrainMaterialSet With(Func<int, Guid?> baseT, Func<int, Guid?> ormT, Func<int, Guid?> emissiveT, Func<int, Guid?> normalT) => new(Guid.NewGuid(),
			Enumerable.Range(0, 4).Select(i => PbrScene.Material(assets, PbrScene.Json([0.9f, 0.8f, 0.7f, 1], 0.4f, 0.6f, baseTexture: baseT(i), metallicRoughnessTexture: ormT(i),
				emissive: emissive, emissiveTexture: emissiveT(i), normalTexture: normalT(i)))).ToArray(), null, null);
		Guid?[] none = [null, null, null, null];
		var plain = With(i => none[i], i => none[i], i => none[i], i => none[i]);
		var real = With(i => bricks.BricksBase, i => bricks.BricksOrm, i => bricks.BricksBase, i => bricks.BricksNormal);
		foreach (var frame in new[] { EnvironmentFrame.Default, null }) {
			using var reference = await RenderAsync(assets, frame, plain);
			using var withTextures = await RenderAsync(assets, frame, real);
			Assert.That(EnvironmentScene.Hash(withTextures), Is.Not.EqualTo(EnvironmentScene.Hash(reference)), "the textures matter");
			foreach (var (name, id) in new[] { ("missing", Guid.NewGuid()), ("undecodable", undecodable) }) {
				var broken = With(i => id, i => id, i => id, i => id);
				var (image, warnings) = await RenderWarnedAsync(assets, frame, broken);
				using (image) Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(EnvironmentScene.Hash(reference)), $"{name} textures, frame {frame != null}: white and flat");
				Assert.That(warnings, Has.Count.EqualTo(1), "one warning for the region");
				Assert.That(warnings[0], Does.Contain(id.ToString()).And.Not.Contain("legacy"), name);
			}
			// One texture of one material missing: only that texture is replaced.
			var oneMissing = With(i => i == 2 ? Guid.NewGuid() : bricks.BricksBase, i => bricks.BricksOrm, i => bricks.BricksBase, i => bricks.BricksNormal);
			var oneNone = With(i => i == 2 ? null : bricks.BricksBase, i => bricks.BricksOrm, i => bricks.BricksBase, i => bricks.BricksNormal);
			using var a = await RenderAsync(assets, frame, oneMissing);
			using var b = await RenderAsync(assets, frame, oneNone);
			Assert.That(EnvironmentScene.Hash(a), Is.EqualTo(EnvironmentScene.Hash(b)));
			Assert.That(EnvironmentScene.Hash(a), Is.Not.EqualTo(EnvironmentScene.Hash(withTextures)));
		}
	}

	[Test]
	public async Task OverridesThatCannotBeReadAreNoOverridesAndTheNoneIdRemovesATexture() {
		// llviewerregion.cpp 3425 and llpbrterrainfeatures.cpp 100-140: a failed or invalid override query leaves the region's materials as loaded, without
		// overrides on any slot; llgltfmaterial.cpp 596-608: the override-to-none id removes the texture (an override the viewer applies, not a fault).
		var assets = new SculptRenderTests.Assets();
		var textured = TexturedSet(assets);
		foreach (var frame in new[] { EnvironmentFrame.Default, null }) {
			using var without = await RenderAsync(assets, frame, textured with { Overrides = null });
			using var withOverrides = await RenderAsync(assets, frame, textured);
			// (With environments disabled only the base colours' means are drawn, which a transform does not change.)
			if (frame != null) Assert.That(EnvironmentScene.Hash(withOverrides), Is.Not.EqualTo(EnvironmentScene.Hash(without)), "the dev grid's override shows");
			foreach (var (name, set) in new[] { ("unreadable", textured with { Overrides = [0xff] }), ("oversized", textured with { OverridesOversizeBytes = 70_000 }) }) {
				var (image, warnings) = await RenderWarnedAsync(assets, frame, set);
				using (image) Assert.That(EnvironmentScene.Hash(image), Is.EqualTo(EnvironmentScene.Hash(without)), $"{name} overrides: none applied, the materials stay, frame {frame != null}");
				Assert.That(warnings, Has.Count.EqualTo(1), name);
				Assert.That(warnings[0], Does.Contain(set.Region.ToString()).And.Contain("overrides").And.Not.Contain("legacy"), name);
			}
		}
		// The override-to-none id on slot 1's base colour texture equals a material without that texture.
		var green = assets.Add(Encode(32, (x, y) => ((x / 4 + y / 4) % 2 == 0) ? new SKColor(70, 140, 60) : new SKColor(40, 100, 45))).Id;
		TerrainMaterialSet Set(Guid? texture, byte[] overrides) => new(Guid.NewGuid(), [
			PbrScene.Material(assets, PbrScene.Json([0.9f, 0.9f, 0.9f, 1], 0, 1, baseTexture: texture)), PbrScene.Material(assets, PbrScene.Json([0.3f, 0.6f, 0.25f, 1], 0, 1)),
			PbrScene.Material(assets, PbrScene.Json([0.5f, 0.5f, 0.52f, 1], 0, 1)), PbrScene.Material(assets, PbrScene.Json([0.85f, 0.78f, 0.55f, 1], 0, 1))], overrides, null);
		var removeBase = PbrWire.TerrainOverrides(PbrWire.Record(0, PbrWire.GuidField(2, PbrMaterialValues.OverrideToNoTexture)));
		using var textureless = await RenderAsync(assets, EnvironmentFrame.Default, Set(null, null));
		using var removed = await RenderAsync(assets, EnvironmentFrame.Default, Set(green, removeBase));
		using var kept = await RenderAsync(assets, EnvironmentFrame.Default, Set(green, null));
		Assert.That(EnvironmentScene.Hash(removed), Is.EqualTo(EnvironmentScene.Hash(textureless)));
		Assert.That(EnvironmentScene.Hash(kept), Is.Not.EqualTo(EnvironmentScene.Hash(textureless)));
	}

	[Test]
	public async Task AMissingMaterialOrTextureIsDrawnAgainOnceTheAssetExists() {
		// The misses are recorded for the 3D bake's reuse check (ADR 0060), so a later-appearing asset re-bakes.
		var assets = new SculptRenderTests.Assets();
		var missingMaterial = Guid.NewGuid(); var missingTexture = Guid.NewGuid();
		var set = new TerrainMaterialSet(Guid.NewGuid(), [PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 1, baseTexture: missingTexture)), missingMaterial,
			PbrScene.Material(assets, DefaultJson()), PbrScene.Material(assets, DefaultJson())], null, null);
		await using var cache = PbrScene.Cache(assets);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false, TerrainWarning = _ => { } };
		var misses = new AssetMisses();
		AssetMisses.Current = misses;
		try { await renderer.LoadPbrTerrainAsync(set, CancellationToken.None); }
		finally { AssetMisses.Current = null; }
		Assert.That(misses.Misses.Select(m => (m.Kind, m.Id)), Is.EquivalentTo(new[] { (AssetMissKind.Material, missingMaterial), (AssetMissKind.Texture, missingTexture) }));
	}

	[Test]
	public async Task ATerrainSetsTexturesAreNeverDroppedFromTheProcessedStore() {
		// A terrain material's textures are kind 5 chains used by a terrain slot, so the store's limits never drop them (PBR faces' own are droppable).
		var assets = new SculptRenderTests.Assets();
		var textures = new[] { 70, 90, 110 }.Select(r => assets.Add(Encode(32, (x, y) => new SKColor((byte)r, (byte)(x * 7), (byte)(y * 5)))).Id).ToArray();
		var set = new TerrainMaterialSet(Guid.NewGuid(), [
			PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 1, baseTexture: textures[0])),
			PbrScene.Material(assets, PbrScene.Json([1, 1, 1, 1], 0, 1, baseTexture: textures[1], normalTexture: textures[2])),
			PbrScene.Material(assets, DefaultJson()), PbrScene.Material(assets, DefaultJson())], null, null);
		var folder = System.IO.Directory.CreateTempSubdirectory("anax-pbr-terrain-store-");
		try {
			using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
			await using var cache = PbrScene.Cache(assets);
			var renderer = new OBBRenderer(EnvironmentScene.Config(), cache) { DrawWaterSurface = false };
			var region = Guid.NewGuid();
			var filler = new byte[64 * 64 * 4]; new Random(7).NextBytes(filler);
			var chain = Texture.FromRgba(64, 64, filler, default, 64, ignoreAlpha: true);
			int one = TextureSummaryCodec.EncodeDetail(chain).Length;
			var fillerIds = Enumerable.Range(0, RegionTable.MaxFileBytes / one + 40).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
			using (var scope = cache.BeginRegion(store, region)) {
				Assert.That(await renderer.LoadPbrTerrainAsync(set, CancellationToken.None), Is.Not.Null);
				foreach (var id in textures) Assert.That(scope.IsPbrOnlyDetail(id), Is.False, "a terrain set's chain is a terrain chain");
				foreach (var id in fillerIds) scope.UseDetail(id, chain, forPbr: true);
				scope.Commit();
			}
			var entries = store.Load(region, TextureCache.ProcessorVersion);
			Assert.That(entries, Is.Not.Null);
			foreach (var id in textures) Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.TerrainDetail, id)), Is.True, "kept through FitToStoreLimits");
			Assert.That(fillerIds.Count(id => entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.TerrainDetail, id))), Is.LessThan(fillerIds.Length), "the PBR-only chains were dropped to fit");
		} finally { folder.Delete(true); }
	}

	[Test]
	public async Task APixelWithoutALookKeepsTheMixedBaseColourTheFirstPassUsedToDraw() {
		// The first pass no longer draws what the light grade replaces; a pixel with no look (none has one in a real render: every frame
		// has a look) is still drawn as it was: the encoded mixed base colour above water, the bed seen through the frame's fog below it.
		var assets = new SculptRenderTests.Assets();
		await using var cache = PbrScene.Cache(assets);
		var renderer = new OBBRenderer(EnvironmentScene.Config(), cache);
		var pbr = await renderer.LoadPbrTerrainAsync(TexturedSet(assets), CancellationToken.None);
		var terrain = Ramp();
		var field = pbr.Bind(TerrainComposition.Build(terrain, new Vector2(1000, 1000), CancellationToken.None), 255d / 255);
		var environment = new PixelEnvironment(EnvironmentField.Uniform(EnvironmentFrame.Default), 256, 256);
		int above = 0, below = 0;
		for (int yr = 20; yr < 256; yr += 37)
			for (int x = 5; x < 256; x += 41) {
				int y = 255 - yr;
				var drawn = OBBRenderer.PbrGroundPixel(terrain, field, environment, 256, 256, x, yr, out var ground);
				Assert.That(ground, Is.EqualTo(WaterFog.Encode(field.BaseAt(x, y), 255)));
				double height = terrain.GetBlendedHeight(x, y);
				if (height > terrain.WaterHeight) { Assert.That(drawn, Is.EqualTo(new SKColor(ground.Red, ground.Green, ground.Blue))); ++above; }
				else {
					var fogged = WaterFog.Shade(ground, terrain.WaterHeight - height, EnvironmentFrame.Default);
					Assert.That(drawn, Is.EqualTo(new SKColor(fogged.Red, fogged.Green, fogged.Blue))); ++below;
				}
			}
		Assert.That(above > 0 && below > 0, Is.True, "both sides of the shore are checked");
	}

	[Test]
	public void TheTableSkyIsTerrainsAndStaysCloseToTheExactSky() {
		// Terrain reads the reflected sky from the 65 x 65 table; a face, a yaw-averaged sprite and a view that is not straight up keep the exact sky.
		var frames = new[] { EnvironmentFrame.Default, UnitTests.Eep.TestFrames.Fixed(s => s with { ProbePresent = false, ProbeAmbiance = 0 }),
			UnitTests.Eep.TestFrames.Fixed(s => s with { ProbeAmbiance = 0.5 }), UnitTests.Eep.TestFrames.Moonlit(0.6) };
		double worst = 0, worstDisplay = 0, sumDisplay = 0; int compared = 0; string where = "";
		static double Display(double linear) => 255 * WaterFog.LinearToSrgb(Math.Clamp(linear, 0, 1));
		foreach (var frame in frames) {
			var shade = new PbrShade(frame);
			foreach (double roughness in new[] { 0, 0.05, 0.2, 0.5, 0.8, 0.95 })
				foreach (double metallic in new[] { 0, 0.5, 1 })
					foreach (double tilt in new[] { 0, 3, 10, 20, 35, 50 })
						foreach (double azimuth in new[] { 0, 1.3, 3, 5 }) {
							double t = tilt * Math.PI / 180;
							var n = new Vec3(Math.Sin(t) * Math.Cos(azimuth), Math.Sin(t) * Math.Sin(azimuth), Math.Cos(t));
							var sample = new PbrSample(new Vec3(0.5, 0.4, 0.3), metallic, roughness, 1, default, n);
							var exact = shade.ShadeLinear(sample, SurfacePoint.Up, 1);
							var table = shade.ShadeLinear(sample, SurfacePoint.Up, 1, skyTable: true);
							worst = Math.Max(worst, Math.Max(Math.Abs(exact.X - table.X), Math.Max(Math.Abs(exact.Y - table.Y), Math.Abs(exact.Z - table.Z))));
							double shown = Math.Max(Math.Abs(Display(exact.X) - Display(table.X)), Math.Max(Math.Abs(Display(exact.Y) - Display(table.Y)), Math.Abs(Display(exact.Z) - Display(table.Z))));
							sumDisplay += shown;
							if (shown > worstDisplay) { worstDisplay = shown; where = $"frame {Array.IndexOf(frames, frame)}, roughness {roughness}, metallic {metallic}, tilt {tilt}, azimuth {azimuth}"; }
							++compared;
							// Not straight up: the table does not apply, whatever is asked.
							var slanted = new Vec3(0.3, 0, 0.954).Normalized();
							Assert.That(shade.ShadeLinear(sample, slanted, 1, skyTable: true), Is.EqualTo(shade.ShadeLinear(sample, slanted, 1)));
						}
			// A yaw-averaged shade (sprites) ignores the request.
			var yaw = new PbrShade(frame, yawAveraged: true);
			var turned = new PbrSample(new Vec3(0.5, 0.4, 0.3), 0.5, 0.3, 1, default, new Vec3(0.3, 0, 0.954).Normalized());
			Assert.That(yaw.ShadeLinear(turned, SurfacePoint.Up, 1, skyTable: true), Is.EqualTo(yaw.ShadeLinear(turned, SurfacePoint.Up, 1)));
		}
		TestContext.Progress.WriteLine($"table sky against the exact sky over {compared} samples: worst linear {worst:G4}; display worst {worstDisplay:F2}/255 ({where}), mean {sumDisplay / compared:F3}/255");
		Assert.That(worstDisplay, Is.LessThan(6), "within 6/255 of display in the worst of these (a mirror metal at the sun disk's edge); the mean is far smaller");
		// The flat-roughness case is exact: at roughness 1 the sky term is the hemisphere mean whichever way it is read.
		var flat = new PbrShade(EnvironmentFrame.Default);
		var rough = new PbrSample(new Vec3(0.5, 0.4, 0.3), 0, 1, 1, default, new Vec3(0.2, 0.1, 0.97).Normalized());
		Assert.That(flat.ShadeLinear(rough, SurfacePoint.Up, 1, skyTable: true), Is.EqualTo(flat.ShadeLinear(rough, SurfacePoint.Up, 1)));
	}

	[Test]
	public async Task TheClassicPathUsesTheMaterialsMeansInTheBands() {
		// With environments disabled the bands take the materials' mean colours. A set whose means are the legacy defaults' colours
		// (the colours missing legacy textures fall back to) draws exactly the legacy picture.
		var defaults = new[] { Texture.TERRAIN_TEXTURE_1_COLOR, Texture.TERRAIN_TEXTURE_2_COLOR, Texture.TERRAIN_TEXTURE_3_COLOR, Texture.TERRAIN_TEXTURE_4_COLOR };
		var assets = new SculptRenderTests.Assets();
		static float Factor(byte value) => (float)WaterFog.SrgbToLinear(value / 255d);
		var set = new TerrainMaterialSet(Guid.NewGuid(), defaults.Select(c => PbrScene.Material(assets, PbrScene.Json([Factor(c.R), Factor(c.G), Factor(c.B), 1], 0, 1))).ToArray(), null, null);
		using var legacy = await RenderAsync(assets, null, null);
		using var pbr = await RenderAsync(assets, null, set);
		Assert.That(EnvironmentScene.Hash(pbr), Is.EqualTo(EnvironmentScene.Hash(legacy)));
		using var other = await RenderAsync(assets, null, FlatSet(assets));
		Assert.That(EnvironmentScene.Hash(other), Is.Not.EqualTo(EnvironmentScene.Hash(legacy)));
	}

	[Test]
	public async Task OnlyARegionWithASetWritesTheDrapeKeysTerm() {
		await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
		var baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), null, TimeSpan.FromMinutes(5));
		var terrain = Fixtures.Terrain((_, _) => 20);
		var region = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f");
		var location = new Vector2(1000, 1000);
		var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
		var set = new TerrainMaterialSet(region, [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()], null, null);
		string Key(EnvironmentField environment, TerrainMaterialSet materials) =>
			baker.DrapeKey(region, 3, 4, terrain, [], location, environment, Array.Empty<PrimLight>(), terrainMaterials: materials);
		foreach (var environment in new[] { field, null }) {
			string none = Key(environment, null);
			Assert.That(baker.DrapeKey(region, 3, 4, terrain, [], location, environment, Array.Empty<PrimLight>()), Is.EqualTo(none), "no set: the key is unchanged");
			Assert.That(Key(environment, set), Is.Not.EqualTo(none), "a set re-bakes the region (classic and enabled)");
			Assert.That(Key(environment, set with { Overrides = [1, 2] }), Is.Not.EqualTo(Key(environment, set)), "the override bytes are in the key");
			Assert.That(Key(environment, set with { Materials = set.Materials.Reverse().ToArray() }), Is.Not.EqualTo(Key(environment, set)), "the ids in slot order");
			Assert.That(Key(environment, set with { Region = Guid.NewGuid() }), Is.EqualTo(Key(environment, set)), "the set's region label is not a term");
		}
		Assert.That(TerrainMaterialSet.From(region, TerrainMaterialsRow.NoRow), Is.Null);
		Assert.That(TerrainMaterialSet.From(region, TerrainMaterialsRow.NoTable), Is.Null);
	}

	[Test]
	public void TheDrapeKeysTermCarriesThePbrLightingVersionSoALightingChangeBakesASetWithoutPbrFacesAgain() {
		// The terrain is lit by PbrShade, so a change of the PBR lighting must change the key of a region that has a set but no PBR face.
		static string Hex(Action<StructureInputKey.Writer> write) {
			using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
			write(new StructureInputKey.Writer(hash));
			return Convert.ToHexStringLower(hash.GetHashAndReset());
		}
		var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
		var set = new TerrainMaterialSet(Guid.NewGuid(), ids, [1, 2, 3], null);
		string Term(int lighting) => Hex(w => {
			w.Text("pbr-terrain"); w.Int(PbrTerrain.Version);
			foreach (var id in ids) w.Guid(id);
			w.Bytes([1, 2, 3]); w.Int(-1); w.Int(lighting);
		});
		Assert.That(Hex(set.WriteKey), Is.EqualTo(Term(StructureBake.PbrLightingVersion)), "the term ends with the PBR lighting version");
		Assert.That(Hex(set.WriteKey), Is.Not.EqualTo(Term(StructureBake.PbrLightingVersion + 1)), "another lighting version is another key");
		Assert.That(PbrTerrain.Version, Is.EqualTo(2), "ADR 0086 amendment: the sky's reflection comes from the reflected-sky table");
	}

	private static void AssertGoldens(Dictionary<string, string> hashes) {
		var mismatches = hashes.Where(pair => !Goldens.TryGetValue(pair.Key, out var golden) || golden != pair.Value).ToArray();
		Assert.That(mismatches, Is.Empty, "golden mismatches: " + string.Join(", ", mismatches.Select(pair => $"[\"{pair.Key}\"] = \"{pair.Value}\"")));
	}
}
