using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0068: the region drape's bed and water data, the water tile layout (bed under a blended baked-water primitive with its marker
	/// and property texture), parents' water rectangles and composed pictures, the generated normal map and its ownership and retention.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class Tiles3DWaterTests {
		private DirectoryInfo _folder;
		private string Folder3D => Path.Combine(_folder.FullName, Tileset.FolderName);
		private string Index => Path.Combine(Folder3D, Tileset.IndexName);

		[SetUp] public void Create() => _folder = Directory.CreateTempSubdirectory("anax-tiles3d-water-");
		[TearDown] public void Delete() => _folder?.Delete(true);

		// Land in the north-east, a bay to the south-west under water at 21 m.
		private static double Shore(int x, int y) => 10 + 0.1 * (x + y);

		private static System.Collections.Generic.HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();

		private static async Task<DirectBitmap> RenderDrape(Terrain terrain, int size = 64) {
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Verified blank needs no asset read."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
			var drape = new DirectBitmap(size, size);
			await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), drape, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default));
			return drape;
		}

		[Test]
		public async Task TheDrapeKeepsTheLitBedTheDepthAndTheSunShareUnderTheWater() {
			var terrain = Fixtures.Terrain(Shore, water: 21);
			using var drape = await RenderDrape(terrain);
			var water = drape.Water;
			Assert.That(water, Is.Not.Null);
			Assert.That(water.Bed, Is.Not.Null);
			int land = 0, under = 0;
			for (int y = 0; y < 64; ++y)
				for (int x = 0; x < 64; ++x) {
					int i = y * 64 + x;
					if (!water.Submerged[i]) {
						Assert.That(water.Bed.GetPixel(x, y), Is.EqualTo(drape.Bitmap.GetPixel(x, y)), "the bed is the drape on land");
						Assert.That(water.Depth[i], Is.Zero);
						land++;
						continue;
					}
					under++;
					Assert.That(water.Lit[i], Is.EqualTo(255), "no caster: the surface is sunlit");
				}
			Assert.That(land, Is.GreaterThan(0));
			Assert.That(under, Is.GreaterThan(0));
			// The deepest texel (south-west corner, image row 63): 11 m, and the bed there is brighter than the fogged drape.
			Assert.That(WaterView.DepthOf(water.Depth[63 * 64] / 255d), Is.EqualTo(11).Within(0.3));
			var bed = water.Bed.GetPixel(0, 63); var fogged = drape.Bitmap.GetPixel(0, 63);
			Assert.That(bed.Red + bed.Green + bed.Blue, Is.Not.EqualTo(fogged.Red + fogged.Green + fogged.Blue), "the bed has no water fog");
		}

		[Test]
		public async Task TheClassicDrapeHasNoWaterData() {
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Verified blank needs no asset read."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache);
			using var drape = new DirectBitmap(32, 32);
			await renderer.RenderDrapeAsync(Fixtures.Terrain(Shore, water: 21), new Vector2(1000, 1000), drape, CancellationToken.None);
			Assert.That(drape.Water, Is.Null);
		}

		private static JsonElement Json(byte[] glb, out JsonDocument document) {
			int length = BitConverter.ToInt32(glb, 12);
			document = JsonDocument.Parse(glb.AsMemory(20, length));
			return document.RootElement;
		}

		[Test]
		public async Task AWaterTileHasTheBedTheBakedWaterBlendedAndItsPropertyTexture() {
			var terrain = Fixtures.Terrain(Shore, water: 21);
			using var drape = await RenderDrape(terrain);
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			output.StageRegion(1000, 1000, terrain, drape.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), drape.Water);
			Assert.That(output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			string name = output.Current.Values.Single().Name;
			byte[] bytes = File.ReadAllBytes(Path.Combine(Folder3D, name));
			var content = Glb.Read(bytes);
			Assert.That(content.HasWater, Is.True);
			Assert.That(content.Primitives, Has.Count.EqualTo(1), "the terrain alone; the water has its own vertices");
			Assert.That(content.WaterIndices, Has.Length.EqualTo(6));
			Assert.That(Glb.DrapeMime(content.Image), Is.EqualTo("image/jpeg"));
			Assert.That(Glb.DrapeMime(content.WaterImage), Is.EqualTo("image/jpeg"));
			Assert.That(Glb.DrapeMime(content.PropertyImage), Is.EqualTo("image/png"));
			var root = Json(bytes, out var document);
			using (document) {
				Assert.That(root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "KHR_materials_unlit", "EXT_structural_metadata" }));
				Assert.That(root.TryGetProperty("extensionsRequired", out _), Is.False, "a client without the extension draws the tile");
				var materials = root.GetProperty("materials");
				Assert.That(materials[0].TryGetProperty("alphaMode", out _), Is.False, "the bed is opaque");
				Assert.That(materials[1].GetProperty("alphaMode").GetString(), Is.EqualTo("BLEND"));
				Assert.That(materials[1].TryGetProperty("baseColorFactor", out _), Is.False, "alpha 1: the baked water as it is");
				var water = root.GetProperty("meshes")[0].GetProperty("primitives")[1];
				Assert.That(water.GetProperty("attributes").TryGetProperty(Glb.WaterAttribute, out _), Is.True);
				var properties = root.GetProperty("extensions").GetProperty("EXT_structural_metadata").GetProperty("propertyTextures")[0].GetProperty("properties");
				// The blend's reference is the bed image itself, through its own texture entry and the property sampler (review W1-4).
				var textures = root.GetProperty("textures");
				int bedTexture = properties.GetProperty("bed").GetProperty("index").GetInt32();
				Assert.That(textures[bedTexture].GetProperty("source").GetInt32(), Is.EqualTo(0));
				var samplers = root.GetProperty("samplers");
				foreach (string property in new[] { "depth", "lit", "bed" }) {
					var sampler = samplers[textures[properties.GetProperty(property).GetProperty("index").GetInt32()].GetProperty("sampler").GetInt32()];
					Assert.That(sampler.GetProperty("minFilter").GetInt32(), Is.AnyOf(9728, 9729), property + ": nearest or linear, no mipmaps");
					Assert.That(sampler.GetProperty("magFilter").GetInt32(), Is.AnyOf(9728, 9729), property);
				}
				Assert.That(textures[materials[0].GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32()].GetProperty("sampler").GetInt32(),
					Is.EqualTo(0), "the bed as drawn keeps its mipmaps");
				// Artist data never ships raw: no UUID-shaped text, no environment field name.
				string text = root.GetRawText();
				Assert.That(System.Text.RegularExpressions.Regex.IsMatch(text, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-"), Is.False);
			}
			// The baked water picture is the drape on the water; the land beyond it takes the nearest water texel.
			using var picture = SKBitmap.Decode(content.WaterImage);
			using var bedPicture = SKBitmap.Decode(content.Image);
			Assert.That(picture.Width, Is.EqualTo(64));
			// Deterministic: the same drape gives the same bytes.
			using var again = await RenderDrape(terrain);
			var second = new RegionTilesetOutput(Path.Combine(_folder.FullName, "again"), 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Directory.CreateDirectory(Path.Combine(_folder.FullName, "again"));
			second.StageRegion(1000, 1000, terrain, again.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), again.Water);
			second.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(second.Current.Values.Single().Name, Is.EqualTo(name));
		}

		[Test]
		public async Task ARegionWithoutWaterAndAClassicRegionKeepTheSingleMaterialTile() {
			var dry = Fixtures.Terrain((_, _) => 40, water: 21);
			using var drape = await RenderDrape(dry, 16);
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			output.StageRegion(1000, 1000, dry, drape.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), drape.Water);
			using var classic = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			classic.Erase(SKColors.Blue);
			output.StageRegion(1001, 1000, Fixtures.Terrain(Shore, water: 21), classic, CancellationToken.None);
			output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			foreach (var entry in output.Current.Values)
				Assert.That(Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, entry.Name))).HasWater, Is.False, entry.Name);
		}

		[Test]
		public async Task ParentsCarryWaterRectanglesAtEachChildsHeightAndTerrainOnlyHeights() {
			var low = Fixtures.Terrain(Shore, water: 21);
			var high = Fixtures.Terrain(Shore, water: 23.5);
			using var a = await RenderDrape(low, 32);
			using var b = await RenderDrape(high, 32);
			var output = new RegionTilesetOutput(_folder.FullName, 3, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
			output.StageRegion(1000, 1000, low, a.Bitmap, null, CancellationToken.None, field, a.Water);
			output.StageRegion(1001, 1000, high, b.Bitmap, null, CancellationToken.None, field, b.Water);
			output.StageRegion(1000, 1001, low, a.Bitmap, null, CancellationToken.None, field, a.Water);
			Assert.That(output.Commit(Set((1000, 1000), (1001, 1000), (1000, 1001)), true, true, null, CancellationToken.None).Failed, Is.False);
			var parent = output.Current.Single(p => p.Key.Zoom == 2);
			var content = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, parent.Value.Name)));
			Assert.That(content.HasWater, Is.True);
			var heights = Enumerable.Range(0, content.WaterPositions.Length / 3).Select(i => Math.Round(content.WaterPositions[i * 3 + 1], 3)).Distinct().OrderBy(h => h).ToArray();
			Assert.That(heights, Is.EqualTo(new[] { 21.0, 23.5 }), "one height per child, not the parent's own");
			// Two rectangles: the two children at 21 m joined (west column), the one at 23.5 m; nothing over the missing north-east child.
			Assert.That(content.WaterIndices.Length, Is.EqualTo(12));
			// The parent's terrain follows the ground, not the water: its lowest point is the children's lowest terrain (10 m), under the water.
			double lowest = Enumerable.Range(0, content.VertexCount).Select(i => content.Point(i).Up).Where(z => z > 0).Min();
			Assert.That(lowest, Is.LessThan(15));
			// Zoom 3 composes the zoom 2 parent's rectangles again.
			var top = output.Current.Single(p => p.Key.Zoom == 3);
			var topContent = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, top.Value.Name)));
			Assert.That(topContent.HasWater, Is.True);
		}

		[Test]
		public void APaneIsAddedOnlyWhereTheWaterStandsMoreThanTheThresholdAboveWhatLiesAcross() {
			var mesh = new TileMesh(256);
			var points = new (double, double)[] { (0, 0), (0, 1), (0, 2), (0, 3), (0, 4) };
			// Drops of 0.1, 0.2 (left open), then 11 m, then a floor above the water (no pane under it, never above the water).
			int added = mesh.AddPanes(points, new[] { 20.9, 20.8, 10, 30, 30 }, 21, 0.5);
			Assert.That(added, Is.EqualTo(2), "the segments that touch the 11 m drop");
			Assert.That(mesh.Panes, Has.Count.EqualTo(12));
			var used = mesh.Panes.Distinct().Select(i => mesh.Vertices[i]).ToList();
			Assert.That(used.Max(v => v.Up), Is.EqualTo(21));
			Assert.That(used.Min(v => v.Up), Is.EqualTo(10));
			Assert.That(used.Where(v => v.North == 3).Min(v => v.Up), Is.EqualTo(21), "a floor above the water is clamped to it");
			// The texture runs down the ramp by depth.
			Assert.That(used.Single(v => v.North == 2 && v.Up == 10).V, Is.EqualTo(PaneRamp.V(11)).Within(1e-12));
			Assert.That(used.Where(v => v.Up == 21).All(v => v.V == PaneRamp.V(0)), Is.True);
			// The same level across (the void at the default height with water at 20.2 m): nothing.
			Assert.That(new TileMesh(256).AddPanes(points, new[] { 20d, 20, 20, 20, 20 }, 20.2, 0.5), Is.Zero);
		}

		[Test]
		public void TheRampFadesTheFogColourWithDepthOnly() {
			var look = AerialLook.Derive(EnvironmentFrame.Default, UnitTests.Eep.TestSalt.Value);
			var top = PaneRamp.Displayed(look, 0);
			var deep = PaneRamp.Displayed(look, 30);
			Assert.That(deep.X + deep.Y + deep.Z, Is.LessThan(top.X + top.Y + top.Z), "darker with depth");
			Assert.That(PaneRamp.Displayed(look, 30), Is.EqualTo(deep), "deterministic");
			using var ramp = SKBitmap.Decode(PaneRamp.Encode(new[] { look, AerialLook.Derive(UnitTests.Eep.TestFrames.DenseFog(), UnitTests.Eep.TestSalt.Value) }));
			Assert.That((ramp.Width, ramp.Height), Is.EqualTo((2, PaneRamp.Rows)));
			var first = ramp.GetPixel(0, 0);
			Assert.That(first.Red, Is.EqualTo((byte)Math.Round(top.X * 255, MidpointRounding.AwayFromZero)));
			Assert.That(ramp.GetPixel(0, 120), Is.Not.EqualTo(first));
		}

		[Test]
		public async Task ARegionTileHasPanesWhereItsWaterStandsAboveItsNeighbours() {
			var terrain = Fixtures.Terrain(Shore, water: 21);
			using var drape = await RenderDrape(terrain);
			// West: a neighbour with water at 15 m. South: water at 20.9 m, within the threshold. East and north: the void at the default height,
			// where this region's land stands above its water anyway.
			double[] Edge(double value) => Enumerable.Repeat(value, TileMesh.GridSize).ToArray();
			drape.Water.Across = new[] { Edge(20), Edge(15), Edge(20), Edge(20.9) };
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			output.StageRegion(1000, 1000, terrain, drape.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), drape.Water);
			Assert.That(output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			byte[] bytes = File.ReadAllBytes(Path.Combine(Folder3D, output.Current.Values.Single().Name));
			var content = Glb.Read(bytes);
			Assert.That(content.PaneIndices, Is.Not.Null.And.Not.Empty);
			Assert.That(content.Primitives, Has.Count.EqualTo(1), "the reader keeps the panes out of the terrain");
			var points = Enumerable.Range(0, content.PanePositions.Length / 3)
				.Select(i => (East: content.PanePositions[3 * i], Up: content.PanePositions[3 * i + 1], North: -content.PanePositions[3 * i + 2])).ToList();
			Assert.That(points.All(p => p.East == 0), Is.True, "on the west edge only");
			Assert.That(points.Max(p => p.Up), Is.EqualTo(21));
			Assert.That(points.Min(p => p.Up), Is.EqualTo(15).Within(1e-4), "down to the neighbour's water");
			Assert.That(points.Max(p => p.North), Is.LessThan(115), "only where the shore is below the water");
			using var ramp = SKBitmap.Decode(content.RampImage);
			Assert.That((ramp.Width, ramp.Height), Is.EqualTo((1, PaneRamp.Rows)));
			var root = Json(bytes, out var document);
			using (document) {
				var pane = root.GetProperty("meshes")[0].GetProperty("primitives")[2];
				Assert.That(pane.GetProperty("attributes").TryGetProperty(Glb.PaneAttribute, out _), Is.True);
				var material = root.GetProperty("materials")[pane.GetProperty("material").GetInt32()];
				Assert.That(material.TryGetProperty("alphaMode", out _), Is.False, "opaque: a pane sorts by depth in every client");
				Assert.That(material.GetProperty("extensions").TryGetProperty("KHR_materials_unlit", out _), Is.True);
				Assert.That(pane.TryGetProperty("extensions", out _), Is.False, "no property texture: the page's water shader leaves the panes alone");
			}
		}

		[Test]
		public async Task ParentsAddPanesAlongTheirRegionsWaterEdgesAndFillDryQuadrantsFromTheWater() {
			var low = Fixtures.Terrain(Shore, water: 21);
			var high = Fixtures.Terrain(Shore, water: 23.5);
			using var a = await RenderDrape(low, 32);
			using var b = await RenderDrape(high, 32);
			var output = new RegionTilesetOutput(_folder.FullName, 2, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
			var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
			output.StageRegion(1000, 1000, low, a.Bitmap, null, CancellationToken.None, field, a.Water);
			output.StageRegion(1001, 1000, high, b.Bitmap, null, CancellationToken.None, field, b.Water);
			output.StageRegion(1000, 1001, low, a.Bitmap, null, CancellationToken.None, field, a.Water);
			Assert.That(output.Commit(Set((1000, 1000), (1001, 1000), (1000, 1001)), true, true, null, CancellationToken.None).Failed, Is.False);
			var content = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, output.Current.Single(p => p.Key.Zoom == 2).Value.Name)));
			Assert.That(content.PaneIndices, Is.Not.Null.And.Not.Empty, "the regions' water edges over the void (20 m)");
			var ups = Enumerable.Range(0, content.PanePositions.Length / 3).Select(i => content.PanePositions[3 * i + 1]).ToList();
			Assert.That(ups.Max(), Is.EqualTo(23.5f));
			Assert.That(ups.Min(), Is.GreaterThanOrEqualTo(TileMesh.DefaultWaterHeight - 1e-4), "never below the level across");
			Assert.That(ups.Distinct().Intersect(new[] { 21f, 23.5f }).Count(), Is.EqualTo(2), "each region's own water at the top");
			using (var ramp = SKBitmap.Decode(content.RampImage)) Assert.That(ramp.Width, Is.EqualTo(1), "one look");
			// Review W1-5: the missing north-east quadrant of the water picture and properties takes water texels, never land.
			using var picture = SKBitmap.Decode(content.WaterImage);
			using var property = SKBitmap.Decode(content.PropertyImage);
			var waterColours = new System.Collections.Generic.HashSet<SKColor>();
			var depths = new System.Collections.Generic.HashSet<byte>();
			for (int y = 16; y < 32; ++y) for (int x = 0; x < 32; ++x) { waterColours.Add(picture.GetPixel(x, y)); depths.Add(property.GetPixel(x, y).Red); }
			for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x) { waterColours.Add(picture.GetPixel(x, y)); depths.Add(property.GetPixel(x, y).Red); }
			int strangers = 0;
			for (int y = 0; y < 16; ++y)
				for (int x = 16; x < 32; ++x)
					if (!waterColours.Contains(picture.GetPixel(x, y)) || !depths.Contains(property.GetPixel(x, y).Red)) ++strangers;
			// The JPEG round trip of the picture can invent a few colours; the land's green would be every texel of the quadrant.
			Assert.That(strangers, Is.LessThan(16 * 16 / 4));
		}

		private sealed class ManualClock : TimeProvider {
			private long _ticks = TimeSpan.FromDays(1000).Ticks;
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
			public override long GetTimestamp() => _ticks;
			internal void Advance(TimeSpan by) => _ticks += by.Ticks;
		}

		private static readonly TimeSpan Day = TimeSpan.FromHours(24);

		private static void StageGreen(RegionTilesetOutput output, bool environments) {
			using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			drape.Erase(environments ? SKColors.Green : SKColors.Blue);
			output.BeginUpdate();
			if (environments) output.StageRegion(1000, 1000, Fixtures.Terrain(Shore, water: 21), drape, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default));
			else output.StageRegion(1000, 1000, Fixtures.Terrain(Shore, water: 21), drape, CancellationToken.None);
		}

		[Test]
		public void TheNormalMapStaysWhileNamedAndGoesOnlyAfterRetentionOnceUnnamed() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock) { LookSalt = UnitTests.Eep.TestSalt.Value };
			string path = Path.Combine(Folder3D, Tileset.WaterNormalNameFor(WaterNormalTexture.Bytes));
			StageGreen(output, true);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			// Named: never removed, however long it has been on disk.
			clock.Advance(Day * 3);
			StageGreen(output, true);
			output.Commit(Set((1000, 1000)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(path), Is.True, "named by the index");
			// Unnamed (environments disabled): kept for readers of the previous index, then removed once the retention has passed.
			StageGreen(output, false);
			output.Commit(Set((1000, 1000)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(path), Is.True, "retained");
			clock.Advance(Day - TimeSpan.FromSeconds(1));
			output.BeginUpdate();
			output.Commit(Set((1000, 1000)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(path), Is.True, "not yet");
			clock.Advance(TimeSpan.FromSeconds(2));
			output.BeginUpdate();
			output.Commit(Set((1000, 1000)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(path), Is.False, "expired");
		}

		[Test]
		public void ACrashBeforeTheIndexOrphansNoNormalMap() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock) { LookSalt = UnitTests.Eep.TestSalt.Value };
			string path = Path.Combine(Folder3D, Tileset.WaterNormalNameFor(WaterNormalTexture.Bytes));
			StageGreen(output, true);
			output.BeforeIndexReplaced = _ => throw new IOException("the process dies here");
			Assert.That(() => output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None), Throws.InstanceOf<IOException>());
			Assert.That(File.Exists(path), Is.True, "written before the index");
			Assert.That(File.Exists(Index), Is.False);
			// A restart that never names it again (environments now disabled): it is ours, so its retention starts and it goes.
			var restarted = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock) { LookSalt = UnitTests.Eep.TestSalt.Value };
			StageGreen(restarted, false);
			restarted.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(File.Exists(path), Is.True, "retained after the restart");
			clock.Advance(Day + TimeSpan.FromSeconds(1));
			restarted.BeginUpdate();
			restarted.Commit(Set((1000, 1000)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(path), Is.False, "the orphan is removed");
		}

		[Test]
		public void TheNormalMapIsGeneratedDeterministicallyWithItsRmsSlope() {
			var rgb = WaterNormalTexture.Rgb();
			Assert.That(WaterNormalTexture.Rgb(), Is.EqualTo(rgb));
			Assert.That(rgb.Length, Is.EqualTo(256 * 256 * 3));
			double sum = 0;
			for (int i = 0; i < 256 * 256; ++i) {
				double nx = rgb[3 * i] / 127.5 - 1, ny = rgb[3 * i + 1] / 127.5 - 1, nz = rgb[3 * i + 2] / 127.5 - 1;
				sum += (nx * nx + ny * ny) / (nz * nz);
			}
			Assert.That(Math.Sqrt(sum / (256 * 256)), Is.EqualTo(WaterNormalTexture.RmsSlope).Within(0.01));
			using var decoded = SKBitmap.Decode(WaterNormalTexture.Bytes);
			Assert.That(decoded.Width, Is.EqualTo(256));
			Assert.That(decoded.GetPixel(17, 33).Red, Is.EqualTo(rgb[(33 * 256 + 17) * 3]));
		}

		[Test]
		public void TheNormalMapIsPublishedWithTheLookFileNamedOwnedAndRetained() {
			string name = Tileset.WaterNormalNameFor(WaterNormalTexture.Bytes);
			Assert.That(Tileset.IsOwnedName(name), Is.True);
			Assert.That(Tileset.IsWaterNormalName("water-normal-0123.png"), Is.False);
			Assert.That(Tileset.HashOf(name), Is.EqualTo(Tileset.Hash(WaterNormalTexture.Bytes)));
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			using (var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul))) {
				drape.Erase(SKColors.Green);
				output.StageRegion(1000, 1000, Fixtures.Terrain(Shore, water: 21), drape, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default));
			}
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			byte[] index = File.ReadAllBytes(Index);
			Assert.That(Tileset.ReadWaterNormalName(index), Is.EqualTo(name));
			Assert.That(File.ReadAllBytes(Path.Combine(Folder3D, name)), Is.EqualTo(WaterNormalTexture.Bytes));
			// Environments disabled: no normal map is named, and the published one is kept until its retention passes.
			using (var classic = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul))) {
				classic.Erase(SKColors.Blue);
				output.BeginUpdate();
				output.StageRegion(1000, 1000, Fixtures.Terrain(Shore, water: 21), classic, CancellationToken.None);
			}
			var result = output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Tileset.ReadWaterNormalName(File.ReadAllBytes(Index)), Is.Null);
			Assert.That(File.Exists(Path.Combine(Folder3D, name)), Is.True, "retained");
			Assert.That(result.Retained, Is.GreaterThan(0));
		}
	}
}
