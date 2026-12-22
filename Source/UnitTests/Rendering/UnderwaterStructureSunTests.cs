using System;
using System.Linq;
using System.Threading;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using NUnit.Framework;
using UnitTests.Eep;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0087: the sun share <c>f</c> of a submerged structure texel rides the texture atlas as a page of its own, through the content's
/// file, and a parent takes it from its children as it takes their colour. Dry texels, dry regions and contents without a submerged texel keep
/// the bytes they had.
/// </summary>
[TestFixture, Category("Rendering")]
public class UnderwaterStructureSunTests {
	private const double Water = 10;
	private static readonly Vec3 Up = new(0, 0, 1);
	private const int Grey = 0xB0B0B0;

	private static ShadowTracer OpenSky() {
		var grid = new VoxelGrid(0.25, 0, 0, 240, 8, 0, 56, Enumerable.Repeat(-1.0, 240 * 8).ToArray(), 1_000_000, CancellationToken.None);
		grid.Flood(CancellationToken.None);
		return new ShadowTracer(grid, (_, _) => 0, 0.25);
	}

	private static ShadowTracer WithBox(double x0, double x1) {
		var grid = new VoxelGrid(0.25, 0, 0, 240, 8, 0, 56, Enumerable.Repeat(-1.0, 240 * 8).ToArray(), 1_000_000, CancellationToken.None);
		for (int z = 0; z < 56; ++z)
			for (int y = 0; y < 8; ++y)
				for (int x = (int)Math.Round(x0 / 0.25); x < (int)Math.Round(x1 / 0.25); ++x) grid.MarkOccupied(x, y, z);
		grid.Flood(CancellationToken.None);
		return new ShadowTracer(grid, (_, _) => 0, 0.25);
	}

	[Test]
	public void ASubmergedLitTexelCarriesItsSunShareAndEveryOtherTexelNone() {
		var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(50, 0));
		var open = new StructureLighting(field, SceneLights.None, waterHeight: Water).Bind(OpenSky(), packSun: true);
		int lit = open(Grey, false, new Vec3(20, 1, 3), Up);
		int share = (int)((uint)lit >> 24);
		Assert.That(share, Is.InRange(40, 250), "the sun is most of an open, submerged top's light");
		// The colour is what it was without the packing.
		var plain = new StructureLighting(field, SceneLights.None, waterHeight: Water).Bind(OpenSky());
		Assert.That(lit & 0xFFFFFF, Is.EqualTo(plain(Grey, false, new Vec3(20, 1, 3), Up)));
		// Above the water, an emissive texel, and a dry region's texel: nothing in the top byte.
		Assert.That((uint)open(Grey, false, new Vec3(20, 1, Water + 2), Up) >> 24, Is.Zero, "above the water");
		Assert.That((uint)open(Grey, true, new Vec3(20, 1, 3), Up) >> 24, Is.Zero, "emissive");
		var dry = new StructureLighting(field, SceneLights.None).Bind(OpenSky(), packSun: true);
		Assert.That((uint)dry(Grey, false, new Vec3(20, 1, 3), Up) >> 24, Is.Zero, "a dry region has no water height");
		// A texel in a wall's shadow has no sun: f 0 (the shadow carries no caustic).
		var walled = new StructureLighting(field, SceneLights.None, waterHeight: Water).Bind(WithBox(21, 22), packSun: true);
		int shaded = walled(Grey, false, new Vec3(20, 1, 3), Up);
		Assert.That((uint)shaded >> 24, Is.Zero, "shadowed");
		// A face turned from the refracted sun (a south-facing side with the sun in the east takes none) and one turned toward it (an east side).
		Assert.That((uint)open(Grey, false, new Vec3(20, 1, 3), new Vec3(-1, 0, 0)) >> 24, Is.Zero, "a face turned away from the sun");
		Assert.That((uint)open(Grey, false, new Vec3(20, 1, 3), new Vec3(1, 0, 0)) >> 24, Is.GreaterThan(0u), "a sun-facing side takes the refracted sun");
	}

	[Test]
	public void ThePageKeepsTheSunSharesAndTheSharesLeaveTheColourAlone() {
		double[] positions = [0, 0, 5, 10, 0, 5, 10, 10, 5, 0, 10, 5];
		StructureMesh Bake(Func<double, int> sun) => StructureAtlas.Bake(positions, [0, 1, 2, 0, 2, 3], 0.25, 1 << 20,
			(_, p, _) => (int)(p.X * 20) << 16 | (int)(p.Y * 20) << 8 | 77 | sun(p.X) << 24, CancellationToken.None);
		var dry = Bake(_ => 0);
		var wet = Bake(x => x < 5 ? 200 : 0);
		Assert.That(dry.Pages.All(p => p.Sun == null), Is.True, "a content with no submerged texel has no sun page");
		Assert.That(wet.Pages[0].Sun, Is.Not.Null);
		Assert.That(wet.Pages.Select(p => p.Rgb), Is.EqualTo(dry.Pages.Select(p => p.Rgb)), "the share is not part of the colour");
		// The share is where the texels are: its west half 200, its east half 0, and the gutter takes the nearest owned texel's.
		var page = wet.Pages[0];
		Assert.That(page.SampleSun(wet.Uvs[0], wet.Uvs[1]), Is.EqualTo(200), "the west vertex");
		Assert.That(page.SampleSun(wet.Uvs[2], wet.Uvs[3]), Is.Zero, "the east vertex");
		// Through the file: a grey PNG beside the page, read back as it was, and a dry content's file is what it was (no extension).
		byte[] glb = Glb.WriteStructure(wet);
		var back = Glb.ReadStructure(glb);
		Assert.That(back.Pages[0].Sun, Is.EqualTo(page.Sun), "PNG is lossless");
		Assert.That(Glb.WriteStructure(back), Is.EqualTo(glb), "read and written again, the same bytes");
		string json = System.Text.Encoding.UTF8.GetString(glb);
		Assert.That(json, Does.Contain("EXT_structural_metadata").And.Contain("\"sun\""));
		string dryJson = System.Text.Encoding.UTF8.GetString(Glb.WriteStructure(dry));
		Assert.That(dryJson, Does.Not.Contain("EXT_structural_metadata"), "a dry content is written as before");
		Assert.That(wet.Bytes(), Is.GreaterThan(dry.Bytes()));
	}

	/// <summary>ADR 0094: a page whose charts end in its upper half is stored as that half: the same texels, the same stored point of each vertex.</summary>
	[Test]
	public void AHalfEmptyPageIsStoredAsItsUpperHalfWithTheSameTexelsAndCoordinates() {
		// A strip of 20 x 400 texels, which its chart lays along the page (u south, v east): it needs a page 512 wide and 32 rows of it.
		double[] positions = [0, 0, 5, 5, 0, 5, 5, 100, 5, 0, 100, 5];
		foreach (var (name, sun) in new (string, Func<double, int>)[] { ("dry", _ => 0), ("lit all over", _ => 255), ("lit at its border alone", y => y > 99.7 ? 90 : 0) }) {
			int Colour(Vec3 p) => (int)(p.X * 50) << 16 | (int)(p.Y * 2.5) << 8 | 77 | sun(p.Y) << 24;
			var mesh = StructureAtlas.Bake(positions, [0, 1, 2, 0, 2, 3], 0.25, 1 << 20, (_, p, _) => Colour(p), CancellationToken.None);
			var page = mesh.Pages.Single();
			Assert.That((page.Width, page.Height), Is.EqualTo((512, 64)), name);
			Assert.That(page.Sun == null, Is.EqualTo(name == "dry"));
			var back = Glb.ReadStructure(Glb.WriteStructure(mesh));
			Assert.That(back.Pages[0].Rgb, Is.EqualTo(page.Rgb));
			Assert.That(back.Pages[0].Sun, Is.EqualTo(page.Sun));
			// The chart starts at the gutter; the coordinates are those of the 512 x 512 page as it was stored, 8 times as large down the page.
			for (int v = 0; v < 4; ++v) {
				double x = 4 + (100 - positions[3 * v + 1]) / 0.25, y = 4 + positions[3 * v] / 0.25;
				Assert.That(Math.Round(back.Uvs[2 * v] * 65535), Is.EqualTo(Math.Round(x / 512 * 65535)));
				Assert.That(Math.Round(back.Uvs[2 * v + 1] * 65535), Is.EqualTo(8 * Math.Round(y / 512 * 65535)), "the square's own 16-bit value, scaled");
			}
			if (page.Sun != null) Assert.That(page.SampleSun(back.Uvs[4], back.Uvs[5]), Is.EqualTo(sun(100)), "read back at the north-east vertex");
			Assert.That(StructureAtlas.Bake(positions, [0, 1, 2, 0, 2, 3], 0.25, 512 * 512, (_, p, _) => Colour(p), CancellationToken.None).Pages, Has.Count.EqualTo(1));
			Assert.That(() => StructureAtlas.Bake(positions, [0, 1, 2, 0, 2, 3], 0.25, 512 * 512 - 1, (_, p, _) => Colour(p), CancellationToken.None),
				Throws.InstanceOf<StructureLimitException>(), "the texel line still counts the square");
		}
	}

	[Test]
	public void APageIsHalvedOnlyWhileItsChartsAndTheMarginFit() {
		foreach (var (side, foot, height) in new[] { (2048, 2048, 2048), (2048, 993, 2048), (2048, 992, 1024), (2048, 481, 1024), (2048, 480, 512), (1024, 32, 64), (64, 1, 64), (64, 64, 64), (128, 32, 64) })
			Assert.That(StructureAtlas.HeightOf(side, foot), Is.EqualTo(height), $"{side}, {foot}");
	}

	/// <summary>
	/// ADR 0094: what a card reads of a halved page is what it reads of the square, at every point of a chart and every mip level down to the one the margin is
	/// for (level 6); the levels are box means, as the page has them made.
	/// </summary>
	[Test]
	public void AHalvedPageReadsAsTheSquareAtEveryMipLevelTheMarginCovers() {
		const int side = 256, foot = 96;
		Assert.That(StructureAtlas.HeightOf(side, foot), Is.EqualTo(128));
		var random = new Random(7);
		var square = new double[side * side];
		for (int i = 0; i < foot * side; ++i) square[i] = random.Next(256);
		Array.Fill(square, 101, foot * side, square.Length - foot * side); // the unused texels hold the page's mean
		double[][] Levels(double[] texels, int width, int height) {
			var levels = new System.Collections.Generic.List<double[]> { texels };
			while (width > 1 || height > 1) {
				int w = Math.Max(1, width / 2), h = Math.Max(1, height / 2);
				var next = new double[w * h];
				for (int y = 0; y < h; ++y)
					for (int x = 0; x < w; ++x) {
						int x1 = Math.Min(2 * x + 1, width - 1), y1 = Math.Min(2 * y + 1, height - 1);
						next[y * w + x] = Math.Round((texels[2 * y * width + 2 * x] + texels[2 * y * width + x1] + texels[y1 * width + 2 * x] + texels[y1 * width + x1]) / 4);
					}
				levels.Add(texels = next); width = w; height = h;
			}
			return levels.ToArray();
		}
		static double Read(double[] level, int width, int height, double u, double v) {
			double x = u * width - 0.5, y = v * height - 0.5, x0 = Math.Floor(x), y0 = Math.Floor(y);
			double At(double i, double j) => level[(int)Math.Clamp(j, 0, height - 1) * width + (int)Math.Clamp(i, 0, width - 1)];
			return (At(x0, y0) * (1 - x + x0) + At(x0 + 1, y0) * (x - x0)) * (1 - y + y0) + (At(x0, y0 + 1) * (1 - x + x0) + At(x0 + 1, y0 + 1) * (x - x0)) * (y - y0);
		}
		var whole = Levels(square, side, side);
		var half = Levels(square[..(side * 128)], side, 128);
		for (int level = 0; level <= 6; ++level)
			for (int k = 0; k < 2000; ++k) {
				double u = random.Next(65536) / 65535d, stored = random.Next(65535 * foot / side + 1);
				Assert.That(Read(half[level], side >> level, 128 >> level, u, 2 * stored / 65535), Is.EqualTo(Read(whole[level], side >> level, side >> level, u, stored / 65535)), $"level {level}");
			}
	}

	[Test]
	public void AParentTakesItsChildrensSunShareAsItTakesTheirColour() {
		double[] positions = [0, 0, 5, 10, 0, 5, 10, 10, 5, 0, 10, 5];
		var child = StructureAtlas.Bake(positions, [0, 1, 2, 0, 2, 3], 0.25, 1 << 20, (_, p, _) => 0x406080 | (p.X < 5 ? 150 : 0) << 24, CancellationToken.None);
		Assert.That(child.SunAt(0, 0, 1, 0, 0), Is.EqualTo(child.Pages[0].SampleSun(child.Uvs[2 * child.Indices[0]], child.Uvs[2 * child.Indices[0] + 1])));
		Assert.That(new StructureMesh([0, 0, 0, 1, 0, 0, 0, 1, 0], [0x10, 0x20, 0x30, 0x10, 0x20, 0x30, 0x10, 0x20, 0x30], [0, 1, 2]).SunAt(0, 0, 1, 0, 0), Is.Zero,
			"a vertex-coloured content has no share");
	}

	[Test]
	public void TheWetKeyCarriesTheSunShareVersion() {
		Assert.That(Underwater.Version, Is.EqualTo(6), "ADR 0087: the version is 6");
	}
}
