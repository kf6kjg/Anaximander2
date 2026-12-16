using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.ViewerTerrain;
using Chattel.Stratus;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

/// <summary>
/// The viewer's legacy terrain composition and detail textures (ADR 0065): the fixtures, the noise against glibc
/// and an independent reference, the ramp fit, and the classic path left alone.
/// </summary>
[TestFixture, Category("Rendering")]
public class ViewerTerrainTests {
	// ---- glibc rand() and the noise tables ---------------------------------------------------------------------------------------------

	[Test]
	public void TheGeneratorIsGlibcRandAfterSrand42() {
		// Values printed by glibc 2.43's own rand() after srand(42) (ctypes), not by this code.
		var random = new GlibcRandom(42);
		var values = Enumerable.Range(0, 2000).Select(_ => random.Next()).ToArray();
		Assert.That(values[..8], Is.EqualTo(new[] { 71876166, 708592740, 1483128881, 907283241, 442951012, 537146758, 1366999021, 1854614940 }));
		Assert.That((values[343], values[344], values[999], values[1999]), Is.EqualTo((507858287, 1092965890, 896784309, 1889358727)));
	}

	[Test]
	public void TheNoiseTablesAreTheReferences() {
		// From the independent numpy reference over the real glibc.
		Assert.That(Enumerable.Range(0, 8).Select(ViewerNoise.PermutationAt), Is.EqualTo(new[] { 76, 171, 83, 88, 158, 126, 187, 55 }));
		Assert.That((ViewerNoise.PermutationAt(255), ViewerNoise.PermutationAt(256), ViewerNoise.PermutationAt(513)), Is.EqualTo((244, 76, 171)));
		Assert.That(ViewerNoise.GradientAt(0), Is.EqualTo((-0.6018503f, -0.798609f)));
		Assert.That(ViewerNoise.GradientAt(255), Is.EqualTo((-0.02574254f, 0.99966866f)));
		for (int i = 0; i < 514; ++i) {
			var (x, y) = ViewerNoise.GradientAt(i);
			Assert.That(Math.Sqrt(x * x + y * y), Is.EqualTo(1).Within(1e-6), $"gradient {i}");
		}
	}

	[TestCase(0.5f, 0.5f, 0.33302552f)]
	[TestCase(1.25f, 3.75f, 0.09734267f)]
	[TestCase(52017.3f, 40000.1f, 0.18826264f)]
	[TestCase(10f, 20f, 0f)]
	public void NoiseMatchesTheReference(float x, float y, float expected) => Assert.That(ViewerNoise.Noise2(x, y), Is.EqualTo(expected));

	[TestCase(256000d, 256000d, -0.40611398f, 0.30957913f)]
	[TestCase(256128d, 256077d, 1.9911381f, 0.61112505f)]
	[TestCase(266240d, 258560d, -4.879908f, 0.60418516f)]
	[TestCase(258815d, 261631d, 3.235447f, 0.55779636f)]
	[TestCase(3d, 5d, 1.6385524f, 0.5184833f)]
	[TestCase(768001d, 768007d, 1.5277419f, 0.520501912f)] // beyond region 2481, where the row's fmod(..., 256) matters (0.520198762 without it)
	public void TwiddleAndRampRowMatchTheReference(double x, double y, float twiddle, float row) {
		Assert.That(TerrainComposition.Twiddle(x, y), Is.EqualTo(twiddle));
		Assert.That(TerrainComposition.RampRow(x, y), Is.EqualTo(row));
	}

	// ---- The ramp ----------------------------------------------------------------------------------------------------------------------

	[TestCase(0.5, 0.5, 0.29836093991989465)]
	[TestCase(0.25, 0.1, 0.9034959429111009)]
	[TestCase(0.75, 0.9, 0.15858603260976636)]
	[TestCase(0.6, 0.3, 0.52907927168256)]
	public void TheRampFitIsTheRecordedFunction(double x, double r, double expected) =>
		Assert.That(TerrainRamp.Fit(x, r), Is.EqualTo(expected).Within(1e-6));

	[Test]
	public void EveryRowStartsAt254AndEndsAt2AndFalls() {
		for (int i = 0; i <= 64; ++i) {
			double r = i / 64d;
			Assert.That(TerrainRamp.Sample(0, r) * 255, Is.EqualTo(254).Within(0.01), $"start of row {r}");
			Assert.That(TerrainRamp.Sample(1, r) * 255, Is.EqualTo(2).Within(0.05), $"end of row {r}");
			Assert.That(TerrainRamp.Sample(-3, r), Is.EqualTo(TerrainRamp.Sample(0, r)), "clamped before the start");
			Assert.That(TerrainRamp.Sample(4, r), Is.EqualTo(TerrainRamp.Sample(1, r)), "clamped after the end");
			double last = 2;
			for (int x = 0; x <= 256; ++x) {
				double value = TerrainRamp.Sample(x / 256d, r);
				Assert.That(value, Is.LessThanOrEqualTo(last + 0.02 / 255), $"row {r} at {x}"); // the fit rises by at most 0.014/255 in 9 rows
				last = value;
			}
		}
	}

	private const double Hi = TerrainRamp.High, Lo = TerrainRamp.Low;

	private static IEnumerable<TestCaseData> IntegerCompositions() {
		// mix(mix(t3, t2, a2), mix(t1, t0, a1), aFinal) with a1 = ramp(c), a2 = ramp(c - 2), aFinal = ramp(c - 1), clamped: every sample is a row's
		// start (HI) or end (LO), so the weights are row-independent.
		yield return new TestCaseData(0d, new[] { Hi * Hi, (1 - Hi) * Hi, Hi * (1 - Hi), (1 - Hi) * (1 - Hi) });
		yield return new TestCaseData(1d, new[] { Lo * Hi, (1 - Lo) * Hi, Hi * (1 - Hi), (1 - Hi) * (1 - Hi) });
		yield return new TestCaseData(2d, new[] { Lo * Lo, (1 - Lo) * Lo, Hi * (1 - Lo), (1 - Hi) * (1 - Lo) });
		yield return new TestCaseData(3d, new[] { Lo * Lo, (1 - Lo) * Lo, Lo * (1 - Lo), (1 - Lo) * (1 - Lo) });
	}

	// Within 0.02/255: the fitted rows end between 2.000 and 2.007/255 and start within 0.0001/255 of 254.
	[TestCaseSource(nameof(IntegerCompositions))]
	public void WeightsAtWholeCompositionsAreHandComputed(double composition, double[] expected) {
		foreach (double row in new[] { 0, 0.13, 0.5, 0.77, 1 }) {
			var (w0, w1, w2, w3) = TerrainRamp.Weights(composition, row);
			Assert.That(new[] { w0, w1, w2, w3 }, Is.EqualTo(expected).Within(0.02 / 255), $"row {row}");
			Assert.That(w0 + w1 + w2 + w3, Is.EqualTo(1).Within(1e-12));
		}
	}

	[Test]
	public void WeightsAlwaysSumToOne() {
		for (double c = 0; c <= 3; c += 0.0625)
			for (double r = 0; r <= 1; r += 0.125) {
				var (w0, w1, w2, w3) = TerrainRamp.Weights(c, r);
				Assert.That(w0 + w1 + w2 + w3, Is.EqualTo(1).Within(1e-12));
				Assert.That(new[] { w0, w1, w2, w3 }, Is.All.InRange(0d, 1d));
			}
	}

	// ---- Composition -------------------------------------------------------------------------------------------------------------------

	private static Terrain Region(Func<int, int, double> height, double start, double range, double water = -1e6) {
		var terrain = Fixtures.Terrain(height, water);
		foreach (string corner in new[] { "NW", "NE", "SW", "SE" }) {
			Fixtures.Set(terrain, "Elevation" + corner + "Low", start);
			Fixtures.Set(terrain, "Elevation" + corner + "High", range);
		}
		return terrain;
	}

	[Test]
	public void ElevationTwoIsARangeAsHalcyonSendsIt() {
		// Halcyon's defaults: Elevation1 (TerrainStartHeight) 10, Elevation2 (TerrainHeightRange) 60.
		var terrain = Region((_, _) => 25, 10, 60);
		var location = new Vector2(1000, 1000);
		var composition = TerrainComposition.Build(terrain, location, CancellationToken.None);
		foreach (var (i, j) in new[] { (0, 0), (17, 200), (128, 128), (255, 255) }) {
			float twiddle = TerrainComposition.Twiddle(256000 + i, 256000 + j);
			float expected = Math.Clamp((25f + twiddle - 10f) * 4f / 60f, 0f, 3f); // (15 + twiddle) / 15: a band is 15 m wide
			Assert.That(composition.Lattice(i, j).Composition, Is.EqualTo(expected), $"({i}, {j})");
			Assert.That(composition.Lattice(i, j).Row, Is.EqualTo(TerrainComposition.RampRow(256000 + i, 256000 + j)));
		}
		// The fourth band starts at start + 0.75 range = 55 m, not at the "high" value read as a height (60 m).
		Assert.That(TerrainComposition.Composition(55f, 0f, 10f, 60f), Is.EqualTo(3f));
		Assert.That(TerrainComposition.Composition(40f, 0f, 10f, 60f), Is.EqualTo(2f));
		Assert.That(TerrainComposition.Composition(5f, 0f, 10f, 60f), Is.EqualTo(0f));
		Assert.That(TerrainComposition.Composition(10f, 0f, 10f, 0f), Is.EqualTo(0f), "a zero range at the start height is 0, not NaN");
		Assert.That(TerrainComposition.Composition(11f, 0f, 10f, 0f), Is.EqualTo(3f));
	}

	[TestCase("SE", 255, 0, 0, 255)]
	[TestCase("NW", 0, 255, 255, 0)]
	[TestCase("NE", 255, 255, 0, 0)]
	[TestCase("SW", 0, 0, 255, 255)]
	public void CornersAreGeographic(string high, int highI, int highJ, int lowI, int lowJ) {
		// One corner's start height far above the ground: near that corner the composition is 0, at the opposite corner it is not.
		var terrain = Region((_, _) => 30, 0, 60);
		Fixtures.Set(terrain, "Elevation" + high + "Low", 1000d);
		var composition = TerrainComposition.Build(terrain, new Vector2(1000, 1000), CancellationToken.None);
		Assert.That(composition.Lattice(highI, highJ).Composition, Is.Zero);
		Assert.That(composition.Lattice(lowI, lowJ).Composition, Is.GreaterThan(1));
	}

	[Test]
	public void ThePixelCompositionIsBilinearBetweenLatticePoints() {
		var terrain = Region((x, y) => 5 + 0.3 * x + 0.1 * y, 0, 60);
		var composition = TerrainComposition.Build(terrain, new Vector2(1000, 1000), CancellationToken.None);
		var (c00, r00) = composition.Lattice(10, 20); var (c10, r10) = composition.Lattice(11, 20);
		var (c01, r01) = composition.Lattice(10, 21); var (c11, r11) = composition.Lattice(11, 21);
		var (c, r) = composition.At(10.25, 20.5);
		Assert.That(c, Is.EqualTo(c00 * .375 + c10 * .125 + c01 * .375 + c11 * .125).Within(1e-12));
		Assert.That(r, Is.EqualTo(r00 * .375 + r10 * .125 + r01 * .375 + r11 * .125).Within(1e-12));
		Assert.That(composition.At(255, 255), Is.EqualTo(((double)composition.Lattice(255, 255).Composition, (double)composition.Lattice(255, 255).Row)));
	}

	// ---- Detail sampling ---------------------------------------------------------------------------------------------------------------

	private static Texture Rgba(int width, int height, Func<int, int, (byte R, byte G, byte B)> pixel) {
		var rgba = new byte[width * height * 4];
		for (int y = 0; y < height; ++y)
			for (int x = 0; x < width; ++x) {
				var (r, g, b) = pixel(x, y);
				int i = (y * width + x) * 4;
				rgba[i] = r; rgba[i + 1] = g; rgba[i + 2] = b; rgba[i + 3] = 255;
			}
		return TerrainDetail.FromRgba(width, height, rgba);
	}

	[TestCase(1024, 64)] // 0.25 m: the 64 level (0.19 m texels)
	[TestCase(512, 32)]  // 0.5 m: 32 (0.375 m)
	[TestCase(256, 16)]  // 1 m: 16 (0.75 m)
	[TestCase(32, 2)]    // 8.2 m: 2 (6 m)
	[TestCase(22, 1)]    // 12.1 m: the mean
	[TestCase(16, 1)]    // 17 m: the mean
	public void TheLevelIsTheOneClosestToTheFootprint(int pixels, int expectedWidth) {
		var texture = Rgba(512, 512, (x, y) => ((byte)x, (byte)y, 0));
		Assert.That(texture.Levels, Has.Length.EqualTo(7));
		Assert.That(texture.Levels[^1].Width, Is.EqualTo(64));
		Assert.That(texture.Levels[TerrainDetail.LevelFor(texture, 255d / (pixels - 1))].Width, Is.EqualTo(expectedWidth));
	}

	[Test]
	public void TheImageIsUprightOnANorthUpMap() {
		// A 2 x 2 texture: top row red, bottom row blue. North of the repeat's middle reads the top row.
		var texture = Rgba(2, 2, (_, y) => y == 0 ? ((byte)255, (byte)0, (byte)0) : ((byte)0, (byte)0, (byte)255));
		var level = texture.Levels[^1];
		Assert.That(TerrainDetail.Sample(level, 6, 9), Is.EqualTo((255d, 0d, 0d)), "three quarters north: the top row's centre");
		Assert.That(TerrainDetail.Sample(level, 6, 3), Is.EqualTo((0d, 0d, 255d)), "a quarter north: the bottom row's centre");
		Assert.That(TerrainDetail.Sample(level, 6 + 12 * 21334, 9 - 12 * 3), Is.EqualTo((255d, 0d, 0d)).Using<(double, double, double)>(
			(a, b) => Math.Abs(a.Item1 - b.Item1) < 1e-6 && Math.Abs(a.Item3 - b.Item3) < 1e-6), "periodic in 12 m, also at grid coordinates and below zero");
	}

	// ---- The pass, end to end (the terrain colours the light grade consumes) -----------------------------------------------------------

	private static readonly Guid[] Slots = { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };

	private static OBBRenderer Renderer(TextureCache cache, params Texture[] slots) {
		var renderer = new OBBRenderer(Fixtures.Config(System.IO.Path.GetTempPath()), cache);
		renderer.TerrainDetailSource = (id, fallback, _) => Task.FromResult(Array.IndexOf(Slots, id) is int i and >= 0 ? slots[i] : new Texture(fallback));
		return renderer;
	}

	private static Terrain WithSlots(Terrain terrain) {
		for (int i = 0; i < 4; ++i) Fixtures.Set(terrain, "TerrainTexture" + (i + 1), Slots[i]);
		return terrain;
	}

	/// <summary>The terrain pass alone with the default environment: the unfogged colours (row 0 north) and the picture.</summary>
	private static async Task<(SKColor[] Colors, byte[] Picture)> TerrainAsync(OBBRenderer renderer, Terrain terrain, Vector2 location, int pixels) {
		using var bitmap = new DirectBitmap(pixels, pixels);
		var colors = new SKColor[pixels * pixels];
		var environment = new PixelEnvironment(EnvironmentField.Uniform(EnvironmentFrame.Default), pixels, pixels);
		await renderer.TerrainToBitmapAsync(terrain, location, bitmap, CancellationToken.None, environment, colors);
		return (colors, bitmap.Bitmap.Bytes.ToArray());
	}

	private static Texture Flat(byte r, byte g, byte b) => new(Color.FromArgb(r, g, b));

	[Test]
	public async Task FourFlatColoursAtSetCompositionsAreTheHandComputedMix() {
		// Start 0 and a range of 400 km: the composition is height / 100 km to 1e-4 whatever the noise, so each quadrant's whole value
		// samples only the ramp's clamped ends.
		var colours = new[] { (R: 200d, G: 40d, B: 10d), (R: 30d, G: 180d, B: 60d), (R: 90d, G: 20d, B: 210d), (R: 250d, G: 250d, B: 120d) };
		var slots = colours.Select(c => Flat((byte)c.R, (byte)c.G, (byte)c.B)).ToArray();
		await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
		var renderer = Renderer(cache, slots);
		// Quadrants (south-west, south-east, north-west, north-east) at compositions 0, 1, 2, 3.
		var terrain = WithSlots(Region((x, y) => 1e5 * ((x < 128 ? 0 : 1) + (y < 128 ? 0 : 2)), 0, 4e5));
		var (colors, _) = await TerrainAsync(renderer, terrain, new Vector2(1000, 1000), 256);
		foreach (var (comp, x, y) in new[] { (0, 64, 64), (1, 192, 64), (2, 64, 192), (3, 192, 192) }) {
			var weights = IntegerCompositions().ElementAt(comp).Arguments[1] as double[];
			byte Expect(Func<(double R, double G, double B), double> channel) =>
				(byte)Math.Floor(weights.Select((w, i) => w * channel(colours[i])).Sum() + 0.5);
			var pixel = colors[(255 - y) * 256 + x];
			Assert.That((pixel.Red, pixel.Green, pixel.Blue), Is.EqualTo((Expect(c => c.R), Expect(c => c.G), Expect(c => c.B))), $"composition {comp}");
		}
		// The fourth texture is not reached alone: 6 % of the third and the others remain at composition 3.
		Assert.That(colors[(255 - 192) * 256 + 192], Is.Not.EqualTo(new SKColor(250, 250, 120)));
	}

	private static Texture Checkerboard() =>
		// 64 x 64 texels in 8 x 8 checks of 1.5 m, with a red mark in one corner so a phase error cannot hide.
		Rgba(64, 64, (x, y) => x < 8 && y < 8 ? ((byte)220, (byte)30, (byte)30) : ((x / 8 + y / 8) % 2 == 0 ? ((byte)40, (byte)40, (byte)40) : ((byte)200, (byte)200, (byte)200)));

	[Test]
	public async Task ATwelveMetreCheckerboardIsPeriodicInGridMetresAndSeamlessAcrossARegionEdge() {
		var board = Checkerboard();
		await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
		var renderer = Renderer(cache, board, board, board, board);
		var terrain = WithSlots(Region((x, y) => 20 + 0.05 * x, 10, 60));
		var west = (await TerrainAsync(renderer, terrain, new Vector2(1000, 1000), 256)).Colors;
		var east = (await TerrainAsync(renderer, terrain, new Vector2(1001, 1000), 256)).Colors;
		SKColor At(SKColor[] colors, int x, int y) => colors[(255 - y) * 256 + x];
		Assert.That(west.Distinct().Count(), Is.GreaterThan(3), "the detail is drawn");
		// Positions 12 m apart are the same texture position up to the last bit of u = metres / 12, so a value at exactly half a level may
		// round either way: at most one level, and almost always exactly.
		int compared = 0, exact = 0;
		void Same(SKColor a, SKColor b, string where) {
			++compared; if (a == b) ++exact;
			Assert.That(new[] { a.Red - b.Red, a.Green - b.Green, a.Blue - b.Blue }, Is.All.InRange(-1, 1), where);
		}
		for (int y = 0; y < 256; y += 5) {
			for (int x = 0; x + 12 < 256; x += 7) Same(At(west, x + 12, y), At(west, x, y), $"periodic at ({x}, {y})");
			// Across the edge: the east region's first column is 12 m after the west's column 244 (256 = 244 + 12).
			Same(At(east, 0, y), At(west, 244, y), $"seamless at row {y}");
			Same(At(east, 11, y), At(west, 255, y), $"seamless at row {y}");
		}
		Assert.That(exact, Is.GreaterThan(compared * 0.97), $"{exact} of {compared} exact");
		// A phase error of even one metre would move the red mark: it is where global metres put it in both regions.
		int MarkColumns(SKColor[] colors, int y) => Enumerable.Range(0, 256).Count(x => At(colors, x, y).Red > At(colors, x, y).Green + 60);
		Assert.That(Enumerable.Range(0, 256).Sum(y => MarkColumns(west, y)), Is.GreaterThan(0));
	}

	// The viewer ignores terrain alpha, so a transparent texel shows its stored colour. The detail chains are plain area averages
	// with alpha ignored; the alpha-weighted chain every other texture keeps (ADR 0027) would leave RGB 0 under alpha 0, a black patch.
	[Test]
	public async Task TransparentTexelsInATerrainSlotShowTheirStoredColourNotBlack() {
		// Columns 0 to 31 a stored red at alpha 0, columns 32 to 63 green at alpha 255.
		var rgba = new byte[64 * 64 * 4];
		for (int i = 0; i < 64 * 64; ++i) {
			bool left = i % 64 < 32;
			rgba[4 * i] = left ? (byte)200 : (byte)40; rgba[4 * i + 1] = left ? (byte)40 : (byte)200; rgba[4 * i + 2] = 40; rgba[4 * i + 3] = left ? (byte)0 : (byte)255;
		}
		var detail = TerrainDetail.FromRgba(64, 64, rgba);
		var weighted = Texture.FromRgba(64, 64, rgba, CancellationToken.None, TerrainDetail.MaximumAxis); // as before the fix
		Assert.That(detail.Levels[^1].Pixels.Take(4), Is.EqualTo(new byte[] { 200, 40, 40, 255 }), "the stored colour, opaque");
		Assert.That(detail.Levels[0].Pixels, Is.EqualTo(new byte[] { 120, 120, 40, 255 }), "the 1 x 1 level is the plain mean");
		Assert.That(weighted.Levels[^1].Pixels.Take(4), Is.EqualTo(new byte[] { 0, 0, 0, 0 }), "alpha-weighted: black under alpha 0");
		var terrain = WithSlots(Region((x, y) => 20 + 0.05 * x, 10, 60));
		async Task<SKColor[]> Render(Texture slot) {
			await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
			return (await TerrainAsync(Renderer(cache, slot, slot, slot, slot), terrain, new Vector2(1000, 1000), 512)).Colors;
		}
		var after = await Render(detail); var before = await Render(weighted);
		int Dark(SKColor[] colors) => colors.Count(c => c.Red + c.Green + c.Blue < 60);
		Assert.That(Dark(after), Is.Zero, "no black patch");
		Assert.That(Dark(before), Is.GreaterThan(512 * 512 / 4), "the alpha-weighted chain drew the transparent half black");
		Assert.That(after.Count(c => c.Red > 150 && c.Green < 100), Is.GreaterThan(512 * 512 / 4), "the stored red shows");
		// Before and after on a real texture with cut-out texels (textures/fence-cutout.jp2), for review.
		var fence = TextureDecodeTests.Asset("textures/fence-cutout.jp2");
		var fenceAfter = await Render(TerrainDetail.FromAsset(fence, CancellationToken.None));
		var fenceBefore = await Render(Texture.FromAsset(fence, CancellationToken.None, TerrainDetail.MaximumAxis));
		TestContext.Out.WriteLine($"near-black pixels: synthetic {Dark(before)} before, {Dark(after)} after; fence-cutout {Dark(fenceBefore)} before, {Dark(fenceAfter)} after");
		Assert.That(Dark(fenceAfter), Is.LessThan(Dark(fenceBefore)));
		foreach (var (name, colors) in new[] { ("terrain-alpha-before", before), ("terrain-alpha-after", after), ("terrain-fence-before", fenceBefore), ("terrain-fence-after", fenceAfter) }) {
			using var bitmap = new SKBitmap(new SKImageInfo(512, 512, SKColorType.Rgba8888, SKAlphaType.Unpremul));
			for (int i = 0; i < colors.Length; ++i) bitmap.SetPixel(i % 512, i / 512, colors[i]);
			Fixtures.Review(name + ".png", bitmap);
		}
	}

	private static Texture Noise(int seed, int size = 128) {
		var random = new Random(seed);
		return Rgba(size, size, (_, _) => ((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
	}

	[Test]
	public async Task AtSixteenMetresPerPixelThePassIsTheMeanWithinOneByte() {
		var texture = Noise(7);
		var rgba = new byte[128 * 128 * 4];
		{
			var random = new Random(7);
			for (int i = 0; i < 128 * 128; ++i) { rgba[4 * i] = (byte)random.Next(256); rgba[4 * i + 1] = (byte)random.Next(256); rgba[4 * i + 2] = (byte)random.Next(256); rgba[4 * i + 3] = 255; }
		}
		var summary = Texture.FromRgba(128, 128, rgba).AverageColor; // the 32-capped summary, as the classic pass reads it
		await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
		var renderer = Renderer(cache, texture, texture, texture, texture);
		var terrain = WithSlots(Region((x, y) => 20 + 0.2 * x + 0.1 * y, 10, 60));
		var (colors, _) = await TerrainAsync(renderer, terrain, new Vector2(1000, 1000), 16);
		foreach (var pixel in colors) {
			Assert.That((int)pixel.Red, Is.EqualTo(summary.R).Within(1));
			Assert.That((int)pixel.Green, Is.EqualTo(summary.G).Within(1));
			Assert.That((int)pixel.Blue, Is.EqualTo(summary.B).Within(1));
		}
	}

	[TestCase(256)]
	[TestCase(512)]
	[TestCase(1024)]
	[TestCase(2048)]
	public async Task StripesFinerThanEveryLevelAreTheirMeanGrey(int pixels) {
		// One-texel black and white columns in a 512 px source (4.7 cm apart): beyond every stored level (64 and below average whole pairs),
		// so this checks that the source is never point sampled, whatever level is chosen. The level choice itself is pinned by the next test.
		var stripes = Rgba(512, 512, (x, _) => x % 2 == 0 ? ((byte)0, (byte)0, (byte)0) : ((byte)255, (byte)255, (byte)255));
		await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
		var renderer = Renderer(cache, stripes, stripes, stripes, stripes);
		var terrain = WithSlots(Region((x, y) => 20 + 0.05 * x, 10, 60));
		var (colors, _) = await TerrainAsync(renderer, terrain, new Vector2(1000, 1000), pixels);
		var values = colors.Select(c => (double)c.Red).ToArray();
		double mean = values.Average(), variance = values.Select(v => (v - mean) * (v - mean)).Average();
		Assert.That(variance, Is.LessThan(0.25), $"mean {mean}");
		Assert.That(mean, Is.EqualTo(127).Within(1));
	}

	// Black and white columns at the chosen level's own Nyquist (a 2-texel period there): a 64 px source with 2-texel stripes at 512 px (the
	// 32 level, 0.375 m texels at 0.5 m pixels) and with 1-texel stripes at 1024 px (the 64 level at 0.25 m). "Closest" (ADR 0065, Q1 kept
	// by the owner) keeps the stripes and leaves a known beat: about 8.2/255 RMS in components with a period over 16 px. The next finer
	// level (the 64 at 512 px) beats at 11.8 and draws the stripes at full contrast (standard deviation 104); a coarser level (0027's rule,
	// the 16 at 512 px, the 32 at 1024 px) loses them (0). Measured on one row: the columns are the same in every row.
	[TestCase(512, 4)]
	[TestCase(1024, 2)]
	public async Task StripesAtTheChosenLevelsNyquistKeepTheirDetailAndOnlyTheKnownBeat(int pixels, int period) {
		var stripes = Rgba(64, 64, (x, _) => x / (period / 2) % 2 == 0 ? ((byte)255, (byte)255, (byte)255) : ((byte)0, (byte)0, (byte)0));
		int chosen = stripes.Levels[TerrainDetail.LevelFor(stripes, 255d / (pixels - 1))].Width;
		var level = stripes.Levels.Single(l => l.Width == chosen);
		Assert.That(Enumerable.Range(0, chosen).Select(x => level.Pixels[4 * x]), Is.EqualTo(Enumerable.Range(0, chosen).Select(x => x % 2 == 0 ? 255 : 0)),
			"the chosen level keeps a 2-texel period");
		await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
		var renderer = Renderer(cache, stripes, stripes, stripes, stripes);
		var terrain = WithSlots(Region((x, y) => 20 + 0.05 * x, 10, 60));
		var (colors, _) = await TerrainAsync(renderer, terrain, new Vector2(1000, 1000), pixels);
		var row = Enumerable.Range(0, pixels).Select(x => (double)colors[(pixels / 2) * pixels + x].Red).ToArray();
		double mean = row.Average(), deviation = Math.Sqrt(row.Select(v => (v - mean) * (v - mean)).Average());
		// The RMS of the row's Fourier components with a period longer than 16 px.
		double lowSquares = 0;
		for (int k = 1; k <= pixels / 16; ++k) {
			double re = 0, im = 0;
			for (int x = 0; x < pixels; ++x) { re += (row[x] - mean) * Math.Cos(2 * Math.PI * k * x / pixels); im -= (row[x] - mean) * Math.Sin(2 * Math.PI * k * x / pixels); }
			lowSquares += 2 * (re * re + im * im);
		}
		double low = Math.Sqrt(lowSquares) / pixels;
		TestContext.Out.WriteLine($"{pixels} px: level {chosen}, standard deviation {deviation:F2}, low-frequency RMS {low:F2}");
		Assert.Multiple(() => {
			Assert.That(low, Is.LessThanOrEqualTo(9d), "no more beat than the closest level's");
			Assert.That(deviation, Is.InRange(50d, 90d), "the stripes are kept at the chosen level's contrast");
		});
	}

	[Test]
	public async Task TheSamePassGivesTheSameBytes() {
		var slots = new[] { Noise(1), Noise(2, 64), Checkerboard(), Noise(4, 512) };
		var terrain = WithSlots(Region((x, y) => 18 + 30 * Math.Sin(x / 40.0) * Math.Cos(y / 55.0), 10, 60, water: 12));
		byte[] first, second;
		await using (var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null)))
			first = (await TerrainAsync(Renderer(cache, slots), terrain, new Vector2(1003, 997), 512)).Picture;
		await using (var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null)))
			second = (await TerrainAsync(Renderer(cache, slots), terrain, new Vector2(1003, 997), 512)).Picture;
		Assert.That(second, Is.EqualTo(first));
		Assert.That(first.Distinct().Count(), Is.GreaterThan(64));
	}

	[Test]
	public async Task TheClassicPassReadsNoDetailChainAndTheEnabledPassNoSummary() {
		int details = 0, reads = 0;
		await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult<StratusAsset>(null); });
		var renderer = new OBBRenderer(Fixtures.Config(System.IO.Path.GetTempPath()), cache);
		renderer.TerrainDetailSource = (_, fallback, _) => { Interlocked.Increment(ref details); return Task.FromResult(new Texture(fallback)); };
		var terrain = WithSlots(Region((_, _) => 25, 10, 60));
		using (var bitmap = new DirectBitmap(64, 64)) await renderer.RenderAsync(terrain, new Vector2(1000, 1000), Array.Empty<Prim>(), bitmap);
		Assert.That((details, reads), Is.EqualTo((0, 4)), "classic: the four summaries, no detail chain");
		reads = 0;
		using (var bitmap = new DirectBitmap(64, 64)) await renderer.RenderAsync(terrain, new Vector2(1000, 1000), Array.Empty<Prim>(), bitmap, CancellationToken.None, EnvironmentFrame.Default);
		Assert.That((details, reads), Is.EqualTo((4, 0)), "enabled: the four detail chains, no summary");
	}

	[Test]
	public async Task CancellationStopsThePass() {
		await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(null));
		var renderer = Renderer(cache, Flat(1, 2, 3), Flat(1, 2, 3), Flat(1, 2, 3), Flat(1, 2, 3));
		using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
		using var bitmap = new DirectBitmap(64, 64);
		var environment = new PixelEnvironment(EnvironmentField.Uniform(EnvironmentFrame.Default), 64, 64);
		await Assert.CatchAsync<OperationCanceledException>(() => renderer.TerrainToBitmapAsync(WithSlots(Region((_, _) => 25, 10, 60)), new Vector2(1000, 1000), bitmap,
			cancelled.Token, environment, new SKColor[64 * 64]));
		await Assert.CatchAsync<OperationCanceledException>(() => Task.Run(() => TerrainComposition.Build(Region((_, _) => 25, 10, 60), new Vector2(0, 0), cancelled.Token)));
	}
}
