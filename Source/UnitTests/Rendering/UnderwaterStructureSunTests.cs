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
