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

		private static async Task<DirectBitmap> RenderDrape(Terrain terrain, int size = 64, EnvironmentFrame frame = null) {
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Verified blank needs no asset read."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
			var drape = new DirectBitmap(size, size);
			await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), drape, CancellationToken.None, EnvironmentField.Uniform(frame ?? EnvironmentFrame.Default));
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
		public void TheSunShareIsTheShareOfTheLuminanceTheSunAdds() {
			// ADR 0087: f = 1 - Y(without) / Y(with), Rec. 709 luminance in linear light, as a byte.
			var grey = new Vec3(0.4, 0.4, 0.4);
			Assert.That(Underwater.SunShare(grey, grey * 0.25), Is.EqualTo(191), "three quarters: 0.75 x 255 = 191.25");
			Assert.That(Underwater.SunShare(grey, new Vec3(0, 0, 0)), Is.EqualTo(255), "lit by the sun alone");
			Assert.That(Underwater.SunShare(grey, grey), Is.Zero, "no sun term: the point is shadowed");
			Assert.That(Underwater.SunShare(new Vec3(0, 0, 0), new Vec3(0, 0, 0)), Is.Zero, "a black point");
			Assert.That(Underwater.SunShare(grey * 0.5, grey), Is.Zero, "never negative");
			Assert.That(Underwater.SunShare(new Vec3(double.NaN, 0, 0), grey), Is.Zero);
			// The weights are luminance's: green counts most. Y(with) = 0.7152, Y(without) = 0.2126: f = 0.70274, 179.2.
			Assert.That(Underwater.SunShare(new Vec3(0, 1, 0), new Vec3(1, 0, 0)), Is.EqualTo(179));
		}

		[Test]
		public async Task TheDrapeKeepsTheBedsSunShareUnderTheWaterAndThePropertyPictureCarriesItInBlue() {
			var terrain = Fixtures.Terrain(Shore, water: 21);
			using var day = await RenderDrape(terrain, 64, EnvironmentShadowTests.SunAt(40, 30));
			using var night = await RenderDrape(terrain, 64, EnvironmentShadowTests.SunAt(-20, 30));
			int under = 0;
			for (int i = 0; i < 64 * 64; ++i) {
				if (!day.Water.Submerged[i]) {
					Assert.That(day.Water.Sun[i], Is.Zero, "land carries no share");
					continue;
				}
				under++;
				Assert.That(day.Water.Sun[i], Is.InRange(1, 254), "a sunlit bed: both the sun and the sky light it");
				Assert.That(night.Water.Sun[i], Is.Zero, "no light body above the horizon: no sun term under water");
			}
			Assert.That(under, Is.GreaterThan(0));
			// The property picture: red the depth, green the surface's lit share, blue the bed's sun share, alpha opaque.
			using var property = new WaterProperty(64, 64, day.Water.Depth, day.Water.Lit, day.Water.Sun).ToPicture();
			for (int y = 0; y < 64; ++y)
				for (int x = 0; x < 64; ++x) {
					var c = property.GetPixel(x, y);
					int i = y * 64 + x;
					Assert.That((c.Red, c.Green, c.Blue, c.Alpha), Is.EqualTo((day.Water.Depth[i], day.Water.Lit[i], day.Water.Sun[i], (byte)255)), $"({x}, {y})");
				}
			var back = WaterProperty.Of(property);
			Assert.That((back.Depth, back.Lit, back.Sun), Is.EqualTo((day.Water.Depth, day.Water.Lit, day.Water.Sun)));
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
		public async Task AWaterTileHasTheBedAFlatWaterColourAndItsPropertyTexture() {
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
			Assert.That(content.WaterImage, Is.Null, "no baked water picture (ADR 0078): the water is one flat colour");
			Assert.That(content.WaterColour, Is.Not.Null);
			Assert.That(content.Property.Where(p => p.Image != null).Select(p => Glb.DrapeMime(p.Image)), Is.All.EqualTo("image/png"));
			using (var picture = content.PropertyPicture()) {
				var stored = WaterProperty.Of(picture);
				Assert.That(stored.Depth, Is.EqualTo(drape.Water.Depth));
				Assert.That(stored.Lit, Is.EqualTo(drape.Water.Lit));
				Assert.That(stored.Sun, Is.EqualTo(drape.Water.Sun));
			}
			var root = Json(bytes, out var document);
			using (document) {
				Assert.That(root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "KHR_materials_unlit", "EXT_structural_metadata" }));
				Assert.That(root.TryGetProperty("extensionsRequired", out _), Is.False, "a client without the extension draws the tile");
				var materials = root.GetProperty("materials");
				Assert.That(materials[0].TryGetProperty("alphaMode", out _), Is.False, "the bed is opaque");
				Assert.That(materials[1].GetProperty("alphaMode").GetString(), Is.EqualTo("BLEND"));
				var factor = materials[1].GetProperty("pbrMetallicRoughness").GetProperty("baseColorFactor").EnumerateArray().Select(v => v.GetDouble()).ToArray();
				Assert.That(factor[3], Is.EqualTo(1), "alpha 1: the water's own flat colour");
				Assert.That(materials[1].GetProperty("pbrMetallicRoughness").TryGetProperty("baseColorTexture", out _), Is.False, "no baked water texture");
				Assert.That(root.GetProperty("textures").GetArrayLength(), Is.EqualTo(3), "the bed as drawn, the depth, and the two shares");
				var water = root.GetProperty("meshes")[0].GetProperty("primitives")[1];
				Assert.That(water.GetProperty("attributes").TryGetProperty(Glb.WaterAttribute, out _), Is.True);
				var properties = root.GetProperty("extensions").GetProperty("EXT_structural_metadata").GetProperty("propertyTextures")[0].GetProperty("properties");
				// The property schema carries depth, lit and (ADR 0087) the bed's sun share in blue; the bed property is gone (ADR 0078).
				Assert.That(properties.TryGetProperty("bed", out _), Is.False);
				// ADR 0094: the depth in a grey picture of its own, the shares together in another, so that a card holds one byte a value.
				Assert.That(properties.EnumerateObject().Select(p => (p.Name, p.Value.GetProperty("index").GetInt32(), p.Value.GetProperty("channels")[0].GetInt32())),
					Is.EqualTo(new[] { ("depth", 1, 0), ("lit", 2, 0), ("sun", 2, 1) }));
				Assert.That((ColourType(content.Property[0].Image), ColourType(content.Property[1].Image)), Is.EqualTo((0, 2)), "grey, and RGB (PNG has no pair without alpha)");
				var textures = root.GetProperty("textures");
				var samplers = root.GetProperty("samplers");
				foreach (string property in new[] { "depth", "lit", "sun" }) {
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
			using var bedPicture = SKBitmap.Decode(content.Image);
			Assert.That(bedPicture.Width, Is.EqualTo(64));
			// Deterministic: the same drape gives the same bytes.
			using var again = await RenderDrape(terrain);
			var second = new RegionTilesetOutput(Path.Combine(_folder.FullName, "again"), 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Directory.CreateDirectory(Path.Combine(_folder.FullName, "again"));
			second.StageRegion(1000, 1000, terrain, again.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), again.Water);
			second.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(second.Current.Values.Single().Name, Is.EqualTo(name));
		}

		private static int ColourType(byte[] png) => png[25]; // IHDR's colour type: 0 grey, 2 RGB, 6 RGBA

		private static TileMesh Quad() {
			var mesh = new TileMesh(256);
			mesh.AddSurface(TileMesh.RegionHeights(Fixtures.Terrain(Shore, water: 21)), 1, 0.5);
			mesh.AddWater(21);
			return mesh;
		}

		/// <summary>ADR 0094: a share that is 0 or 255 everywhere is stated by its class property and has no picture; any other value is stored as it is.</summary>
		[Test]
		public async Task AShareThatIsTheSameEverywhereIsStatedOnceAndEveryValueComesBackAsItWas() {
			using var drape = await RenderDrape(Fixtures.Terrain(Shore, water: 21), 8);
			byte[] bed = RegionTilesetOutput.EncodeDrape(drape.Water.Bed);
			byte[] Same(byte value) => Enumerable.Repeat(value, 64).ToArray();
			byte[] depth = Enumerable.Range(0, 64).Select(i => (byte)(4 * i)).ToArray(), ramp = Enumerable.Range(0, 64).Select(i => (byte)(255 - i)).ToArray();
			// One texel at the picture's border is enough for a picture of its own.
			byte[] border = Same(0);
			border[63] = 1;
			byte[] fullButOne = Same(255);
			fullButOne[0] = 254;
			foreach (var (lit, sun, images, named) in new[] {
				(ramp, ramp.Reverse().ToArray(), new[] { 0, 2 }, "depth 1.0 lit 2.0 sun 2.1"),
				(Same(255), ramp, new[] { 0, 0 }, "depth 1.0 sun 2.0"),
				(ramp, Same(0), new[] { 0, 0 }, "depth 1.0 lit 2.0"),
				(Same(255), Same(0), new[] { 0 }, "depth 1.0"),
				(Same(0), Same(255), new[] { 0 }, "depth 1.0"),
				(Same(255), border, new[] { 0, 0 }, "depth 1.0 sun 2.0"),
				(fullButOne, Same(0), new[] { 0, 0 }, "depth 1.0 lit 2.0"),
				(Same(200), Same(0), new[] { 0, 0 }, "depth 1.0 lit 2.0"), // only 0 and 255 read the same from a constant as from a picture, to the last bit
			}) {
				byte[] glb = Glb.WriteWater(Quad(), bed, (1, 2, 3), new WaterProperty(8, 8, depth, lit, sun));
				Assert.That(Glb.WriteWater(Quad(), bed, (1, 2, 3), new WaterProperty(8, 8, depth, lit, sun)), Is.EqualTo(glb), "the same input, the same bytes");
				var root = Json(glb, out var document);
				using (document) {
					var metadata = root.GetProperty("extensions").GetProperty("EXT_structural_metadata");
					Assert.That(string.Join(' ', metadata.GetProperty("propertyTextures")[0].GetProperty("properties").EnumerateObject()
						.Select(p => $"{p.Name} {p.Value.GetProperty("index")}.{p.Value.GetProperty("channels")[0]}")), Is.EqualTo(named));
					var declared = metadata.GetProperty("schema").GetProperty("classes").GetProperty("water").GetProperty("properties");
					foreach (var (name, values) in new[] { ("lit", lit), ("sun", sun) }) {
						bool stated = declared.GetProperty(name).TryGetProperty("default", out var value);
						Assert.That(stated, Is.EqualTo(!named.Contains(name)), name);
						if (stated) Assert.That(value.GetDouble(), Is.EqualTo(values[0] / 255d), name);
					}
					Assert.That(root.GetProperty("images").GetArrayLength(), Is.EqualTo(1 + images.Length));
					Assert.That(root.GetProperty("textures").GetArrayLength(), Is.EqualTo(1 + images.Length));
				}
				var content = Glb.Read(glb);
				Assert.That(content.Property.Where(p => p.Image != null).Select(p => p.Image).Distinct().Select(ColourType), Is.EqualTo(images));
				using var picture = content.PropertyPicture();
				var back = WaterProperty.Of(picture);
				Assert.That(back.Depth, Is.EqualTo(depth));
				Assert.That(back.Lit, Is.EqualTo(lit));
				Assert.That(back.Sun, Is.EqualTo(sun));
			}
		}

		/// <summary>ADR 0094: a tile written before it (one RGBA image) reads as the same properties, and a parent of it is the parent of the tile as written now.</summary>
		[Test]
		public async Task ATileWithItsPropertiesInOneImageReadsAndComposesAsTheTileWrittenNow() {
			byte[] old = File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory, "tiles3d-bake9-fixtures", "water-region-bake10.glb"));
			var before = Glb.Read(old);
			Assert.That(before.Property.Select(p => p.Channel), Is.EqualTo(new[] { 0, 1, 2 }));
			Assert.That(before.Property.Select(p => p.Image).Distinct().Count(), Is.EqualTo(1));
			Assert.That(ColourType(before.Property[0].Image), Is.EqualTo(6));
			var terrain = Fixtures.Terrain(Shore, water: 21);
			using var drape = await RenderDrape(terrain, 32);
			var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
			RegionTilesetOutput Output(string folder) {
				Directory.CreateDirectory(Path.Combine(_folder.FullName, folder));
				return new RegionTilesetOutput(Path.Combine(_folder.FullName, folder), 2, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
			}
			var now = Output("now");
			now.StageRegion(1000, 1000, terrain, drape.Bitmap, null, CancellationToken.None, field, drape.Water);
			Assert.That(now.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			var key = new NodeKey(1, 1000, 1000);
			var written = Glb.Read(File.ReadAllBytes(Path.Combine(now.Folder, now.Current[key].Name)));
			using (var a = before.PropertyPicture()) using (var b = written.PropertyPicture()) Assert.That(b.Pixels, Is.EqualTo(a.Pixels));
			Assert.That(written.Image, Is.EqualTo(before.Image));
			// The upgrade: the old file under its own name in an index, its parent composed from it.
			Directory.CreateDirectory(Path.Combine(_folder.FullName, "old", Tileset.FolderName));
			string name = Tileset.NameFor(key, old);
			Assert.That(name, Is.Not.EqualTo(now.Current[key].Name), "a page or a cache never takes the new tile for the old one");
			File.WriteAllBytes(Path.Combine(_folder.FullName, "old", Tileset.FolderName, name), old);
			File.WriteAllBytes(Path.Combine(_folder.FullName, "old", Tileset.FolderName, Tileset.IndexName),
				Tileset.Write(new System.Collections.Generic.Dictionary<NodeKey, TileEntry> { [key] = now.Current[key] with { Name = name } }, 1, null, null, null));
			var upgraded = Output("old");
			Assert.That(upgraded.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			var top = new NodeKey(2, 1000, 1000);
			var (ofOld, ofNew) = (Glb.Read(File.ReadAllBytes(Path.Combine(upgraded.Folder, upgraded.Current[top].Name))), Glb.Read(File.ReadAllBytes(Path.Combine(now.Folder, now.Current[top].Name))));
			Assert.That(ofOld.Property.Select(p => p.Channel), Is.EqualTo(new[] { 0, 0, 1 }), "the parent is in the current layout");
			Assert.That(ofOld.Property.Select(p => p.Image), Is.EqualTo(ofNew.Property.Select(p => p.Image)));
			Assert.That(ofOld.Image, Is.EqualTo(ofNew.Image));
		}

		// The mean of a picture's texels the way the spec says it, not through the production helper: channel sums over the counted texels, rounded half up.
		private static (byte R, byte G, byte B) Mean(SKBitmap picture, bool[] inside) {
			long r = 0, g = 0, b = 0, n = 0;
			for (int y = 0; y < picture.Height; ++y)
				for (int x = 0; x < picture.Width; ++x) {
					if (inside != null && !inside[y * picture.Width + x]) continue;
					var c = picture.GetPixel(x, y);
					r += c.Red; g += c.Green; b += c.Blue; ++n;
				}
			return ((byte)((r + n / 2) / n), (byte)((g + n / 2) / n), (byte)((b + n / 2) / n));
		}

		private static (byte R, byte G, byte B) MeanOfColours(params (byte R, byte G, byte B)[] colours) =>
			((byte)((colours.Sum(c => c.R) + colours.Length / 2) / colours.Length), (byte)((colours.Sum(c => c.G) + colours.Length / 2) / colours.Length), (byte)((colours.Sum(c => c.B) + colours.Length / 2) / colours.Length));

		private static void Repaint(DirectBitmap drape, SKColor colour) {
			for (int y = 0; y < drape.Bitmap.Height; ++y)
				for (int x = 0; x < drape.Bitmap.Width; ++x)
					if (drape.Water.Submerged[y * drape.Bitmap.Width + x]) drape.Bitmap.SetPixel(x, y, colour);
		}

		[Test]
		public async Task TheWaterColourIsTheMeanOfTheDrapeOverTheSubmergedTexelsAndAParentsIsTheMeanOfItsChildrens() {
			var low = Fixtures.Terrain(Shore, water: 21);
			var high = Fixtures.Terrain(Shore, water: 23.5);
			using var a = await RenderDrape(low, 32);
			using var b = await RenderDrape(high, 32);
			// The region's own mean first, with the drape as rendered.
			var rendered = Mean(a.Bitmap, a.Water.Submerged);
			var single = new RegionTilesetOutput(Path.Combine(_folder.FullName, "single"), 1, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
			Directory.CreateDirectory(Path.Combine(_folder.FullName, "single"));
			single.StageRegion(1000, 1000, low, a.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), a.Water);
			single.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Glb.Read(File.ReadAllBytes(Path.Combine(_folder.FullName, "single", Tileset.FolderName, single.Current.Values.Single().Name))).WaterColour, Is.EqualTo(rendered),
				"the mean of the drape over the submerged texels");
			// Distinct water colours, and different submerged areas (the higher water covers more of the shore), so that an area-weighted mean would differ.
			Repaint(a, new SKColor(200, 40, 10));
			Repaint(b, new SKColor(20, 100, 250));
			int areaA = a.Water.Submerged.Count(v => v), areaB = b.Water.Submerged.Count(v => v);
			Assert.That(areaB, Is.GreaterThan(areaA), "the fixture's areas differ");
			var output = new RegionTilesetOutput(_folder.FullName, 2, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
			var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
			output.StageRegion(1000, 1000, low, a.Bitmap, null, CancellationToken.None, field, a.Water);
			output.StageRegion(1001, 1000, high, b.Bitmap, null, CancellationToken.None, field, b.Water);
			Assert.That(output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			GlbContent Tile(NodeKey key) => Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, output.Current[key].Name)));
			var colourA = Tile(new NodeKey(1, 1000, 1000)).WaterColour;
			var colourB = Tile(new NodeKey(1, 1001, 1000)).WaterColour;
			Assert.That(colourA, Is.EqualTo(((byte)200, (byte)40, (byte)10)));
			Assert.That(colourB, Is.EqualTo(((byte)20, (byte)100, (byte)250)));
			Assert.That(Tile(new NodeKey(2, 1000, 1000)).WaterColour, Is.EqualTo(MeanOfColours(colourA.Value, colourB.Value)),
				"a parent's colour is the plain mean of its children's, each counting once whatever its water area (ADR 0078)");
		}

		private static byte[] BakeVersion9Tile() => File.ReadAllBytes(Path.Combine(TestContext.CurrentContext.TestDirectory, "tiles3d-bake9-fixtures", "water-region-bake9.glb"));

		// The mean of the fixture's baked water picture (a JPEG; the submerged texels' own mean was 138, 106, 85 before the picture was filled and compressed), pinned so that a change to the reader or to the mean shows.
		private static readonly (byte R, byte G, byte B) BakeVersion9WaterMean = (146, 111, 85);

		[Test]
		public void ATileOfBakeVersion9IsReadWithItsSkirtSkippedAndItsBakedWaterPictureKept() {
			var content = Glb.Read(BakeVersion9Tile());
			Assert.That(content.HasWater, Is.True);
			// The skirt primitive of the file has 8 vertices of its own beside the 4 of the terrain: the reader reads past it.
			Assert.That(content.VertexCount, Is.EqualTo(4), "the terrain's vertices only");
			Assert.That(content.Primitives, Has.Count.EqualTo(1));
			Assert.That(content.WaterColour, Is.Null, "a tile of that layout has a baked picture, not a colour");
			Assert.That(content.WaterImage, Is.Not.Null.And.Not.Empty);
			Assert.That(content.PaneIndices, Is.Not.Null.And.Not.Empty, "the pane primitive, with its texture coordinates and ramp texture, is still read");
			Assert.That(content.Property[0].Image, Is.Not.Null.And.Not.Empty, "the depth and lit image, found through the property texture that also names a bed property");
			Assert.That((content.Property[0].Channel, content.Property[1].Channel, content.Property[2].Image, content.Property[2].Value), Is.EqualTo((0, 1, (byte[])null, (byte)0)),
				"one image for both, and no sun share before ADR 0087");
			using (var properties = content.PropertyPicture()) using (var stored = SKBitmap.Decode(content.Property[0].Image)) Assert.That(properties.Pixels, Is.EqualTo(stored.Pixels));
			// The tile's own water, as the composer sees it, is its baked picture's mean (the stand-in for the missing flat colour).
			using var picture = SKBitmap.Decode(content.WaterImage);
			Assert.That(RegionTilesetOutput.MeanColour(picture), Is.EqualTo(BakeVersion9WaterMean));
		}

		[Test]
		public async Task AParentIsComposedFromAPublishedTileOfTheOlderLayoutAndRetentionKeepsWhatTheOldIndexNamed() {
			var clock = new ManualClock();
			Directory.CreateDirectory(Folder3D);
			// The folder as an upgrade finds it: BakeVersion 9's water tile at (1000,1000), a ring tile and a far tile, and the index naming all three.
			byte[] old = BakeVersion9Tile();
			var key = new NodeKey(1, 1000, 1000);
			string tile = Tileset.NameFor(key, old);
			File.WriteAllBytes(Path.Combine(Folder3D, tile), old);
			string ring = "ocean-ring-999-1000-0123456789abcdef.glb", far = "ocean-far-fedcba9876543210.glb";
			File.WriteAllText(Path.Combine(Folder3D, ring), "old ring"); File.WriteAllText(Path.Combine(Folder3D, far), "old far");
			var (min, max) = TileMesh.ForRegion(Fixtures.Terrain(Shore, water: 21), 16, 16).HeightRange();
			var area = new Extent(1000 * 256d - 256, 1000 * 256d, 1000 * 256d, 1001 * 256d);
			File.WriteAllBytes(Index, Tileset.Write(new System.Collections.Generic.Dictionary<NodeKey, TileEntry> { [key] = new TileEntry(tile, min, max) }, 1, null, null,
				new[] { new OceanTile(ring, "ring-source", area), new OceanTile(far, "far-source", area) }));

			// The upgrade run: the startup render takes longer than the retention time, then the first commit stages the neighbour and composes the parent.
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock) { LookSalt = UnitTests.Eep.TestSalt.Value };
			clock.Advance(Day + TimeSpan.FromHours(1));
			using var fresh = await RenderDrape(Fixtures.Terrain(Shore, water: 21), 16);
			Repaint(fresh, new SKColor(20, 100, 250));
			output.StageRegion(1001, 1000, Fixtures.Terrain(Shore, water: 21), fresh.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), fresh.Water);
			Assert.That(output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			Assert.That(output.Current[key].Name, Is.EqualTo(tile), "the old tile is carried over unchanged");
			var parent = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, output.Current[new NodeKey(2, 1000, 1000)].Name)));
			Assert.That(parent.HasWater, Is.True, "the older child counts as a water child");
			Assert.That(parent.WaterColour, Is.EqualTo(MeanOfColours(BakeVersion9WaterMean, (20, 100, 250))), "the older child contributes its baked picture's mean");
			Assert.That(parent.WaterImage, Is.Null, "the parent is in the current layout");
			Assert.That(File.Exists(Path.Combine(Folder3D, ring)) && File.Exists(Path.Combine(Folder3D, far)), Is.True, "named by the index until this commit, so kept");
			// From this commit on they are superseded: kept for the retention time, then removed.
			clock.Advance(Day - TimeSpan.FromMinutes(1));
			output.BeginUpdate();
			output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			Assert.That(File.Exists(Path.Combine(Folder3D, ring)) && File.Exists(Path.Combine(Folder3D, far)), Is.True, "still within the retention time of the commit that stopped naming them");
			clock.Advance(TimeSpan.FromMinutes(2));
			output.BeginUpdate();
			output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			Assert.That(File.Exists(Path.Combine(Folder3D, ring)) || File.Exists(Path.Combine(Folder3D, far)), Is.False);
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
			int added = mesh.AddPanes(points, new[] { 20.9, 20.8, 10, 30, 30 }, 21);
			Assert.That(added, Is.EqualTo(2), "the segments that touch the 11 m drop");
			Assert.That(mesh.Panes, Has.Count.EqualTo(12));
			var used = mesh.Panes.Distinct().Select(i => mesh.Vertices[i]).ToList();
			Assert.That(used.Max(v => v.Up), Is.EqualTo(21));
			Assert.That(used.Min(v => v.Up), Is.EqualTo(10));
			Assert.That(used.Where(v => v.North == 3).Min(v => v.Up), Is.EqualTo(21), "a floor above the water is clamped to it");
			// The same level across (the void at the default height with water at 20.2 m): nothing.
			Assert.That(new TileMesh(256).AddPanes(points, new[] { 20d, 20, 20, 20, 20 }, 20.2), Is.Zero);
		}

		// The owner's pane rule (2026-12-20, ADR 0098): a wall of water only across the span between two water levels, region to ocean or region to region;
		// never between equal levels, never where both sides are under water, and the ocean's level never moves.
		[TestCase(20, 20, null, TestName = "NoPaneBetweenARegionAndTheOceanAtOneLevel")]
		[TestCase(20.25, 20, null, TestName = "NoPaneOverTheOceanWithinTheThreshold")]
		[TestCase(19.75, 20, null, TestName = "NoPaneUnderTheOceanWithinTheThreshold")]
		[TestCase(20.5, 20, 20d, TestName = "APaneOverTheOceanPastTheThreshold")]
		[TestCase(40, 20, 20d, TestName = "AColumnsPaneStandsOnTheOcean")]
		[TestCase(10, 20, null, TestName = "NoPaneInAPitUnderTheOcean")]
		[TestCase(30, 30, null, TestName = "NoPaneBetweenTwoRegionsAtOneLevel")]
		[TestCase(40, 25, 25d, TestName = "TheHigherRegionsPaneStandsOnTheLowersWater")]
		[TestCase(25, 40, null, TestName = "TheLowerRegionHasNoPaneTowardTheHigher")]
		public void PanesSpanOnlyTheStepBetweenTwoWaterLevels(double water, double across, double? foot) {
			// The bed, 4 m, lies under both waters, so a pane that reached below the lower level would have water on both its sides.
			var heights = Enumerable.Repeat(4d, TileMesh.GridSize * TileMesh.GridSize).ToArray();
			var sides = Enumerable.Range(0, 4).Select(_ => Enumerable.Repeat(across, TileMesh.GridSize).ToArray()).ToArray();
			var mesh = new TileMesh(256);
			int added = mesh.AddRegionPanes(heights, water, sides);
			var ups = mesh.Panes.Select(i => mesh.Vertices[i].Up).ToList();
			Assert.That(added, Is.EqualTo(foot == null ? 0 : 4 * (TileMesh.GridSize - 1)));
			if (foot == null) { Assert.That(ups, Is.Empty); return; }
			Assert.That(ups.Min(), Is.EqualTo(foot));
			Assert.That(ups.Max(), Is.EqualTo(water));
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
			var root = Json(bytes, out var document);
			using (document) {
				var pane = root.GetProperty("meshes")[0].GetProperty("primitives")[2];
				Assert.That(pane.GetProperty("attributes").TryGetProperty(Glb.PaneAttribute, out _), Is.True);
				var material = root.GetProperty("materials")[pane.GetProperty("material").GetInt32()];
				Assert.That(material.TryGetProperty("alphaMode", out _), Is.False, "opaque: a pane sorts by depth in every client");
				Assert.That(material.GetProperty("extensions").TryGetProperty("KHR_materials_unlit", out _), Is.True);
				Assert.That(material.GetProperty("pbrMetallicRoughness").TryGetProperty("baseColorTexture", out _), Is.False, "a flat colour: no ramp texture (ADR 0078)");
				Assert.That(pane.GetProperty("attributes").TryGetProperty("TEXCOORD_0", out _), Is.False);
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
			// The missing north-east quadrant of the properties takes water texels, never land.
			using var property = content.PropertyPicture();
			var depths = new System.Collections.Generic.HashSet<byte>();
			for (int y = 16; y < 32; ++y) for (int x = 0; x < 32; ++x) depths.Add(property.GetPixel(x, y).Red);
			for (int y = 0; y < 16; ++y) for (int x = 0; x < 16; ++x) depths.Add(property.GetPixel(x, y).Red);
			int strangers = 0;
			for (int y = 0; y < 16; ++y)
				for (int x = 16; x < 32; ++x)
					if (!depths.Contains(property.GetPixel(x, y).Red)) ++strangers;
			// The land's depth would be every texel of the quadrant.
			Assert.That(strangers, Is.LessThan(16 * 16 / 4));
		}

		// ADR 0076 amended 2026-12-21: water deeper than 64 m. The fixture is the owner's reported case: water at 255 m over ground from 4 m.
		private const double DeepWater = 255;
		private static double DeepFloor(int x, int y) => 4 + 0.02 * (x + y);

		[Test]
		public async Task ADeepRegionsTileStatesItsDepthRangeAndItsCodesHoldTheTrueFloor() {
			var terrain = Fixtures.Terrain(DeepFloor, water: DeepWater);
			using var drape = await RenderDrape(terrain);
			Assert.That(drape.Water.Range, Is.EqualTo(251));
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16) { LookSalt = UnitTests.Eep.TestSalt.Value };
			output.StageRegion(1000, 1000, terrain, drape.Bitmap, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default), drape.Water);
			Assert.That(output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			byte[] bytes = File.ReadAllBytes(Path.Combine(Folder3D, output.Current.Values.Single().Name));
			var content = Glb.Read(bytes);
			Assert.That(content.DepthRange, Is.EqualTo(251));
			using var property = content.PropertyPicture();
			for (int y = 0; y < 64; y += 7)
				for (int x = 0; x < 64; x += 7) {
					double ground = terrain.GetBlendedHeight(255 * x / 63d, 255 * (63 - y) / 63d);
					Assert.That(DeepWater - WaterView.BedDepth(property.GetPixel(x, y).Red / 255d, content.DepthRange), Is.EqualTo(ground).Within(2), $"({x}, {y})");
				}
			var root = Json(bytes, out var document);
			using (document) {
				var primitives = root.GetProperty("meshes")[0].GetProperty("primitives");
				Assert.That(primitives[1].GetProperty("extras").GetRawText(), Is.EqualTo("{\"anaximander\":{\"depthRange\":251}}"), "the water primitive's one field");
				Assert.That(primitives[0].TryGetProperty("extras", out _), Is.False);
			}
		}

		[Test]
		public async Task ATileNoDeeperThan64MetresStatesNothingAndKeepsItsBytes() {
			foreach (double depth in new[] { 11.0, 64.0 }) {
				// The bed's south-west corner (10 m) lies `depth` under the water; elsewhere it rises.
				var terrain = Fixtures.Terrain(Shore, water: 10 + depth);
				using var drape = await RenderDrape(terrain);
				Assert.That(drape.Water.Range, Is.EqualTo(64));
				for (int i = 0; i < 64 * 64; i += 13) {
					double ground = terrain.GetBlendedHeight(255 * (i % 64) / 63d, 255 * (63 - i / 64) / 63d);
					if (drape.Water.Submerged[i]) Assert.That(drape.Water.Depth[i], Is.EqualTo((byte)Math.Round(255 * Math.Sqrt((10 + depth - ground) / 64), MidpointRounding.AwayFromZero)));
				}
				var mesh = new TileMesh(256);
				mesh.AddSurface(TileMesh.RegionHeights(terrain), 1, 0.5);
				mesh.AddWater(terrain.WaterHeight);
				var property = new WaterProperty(64, 64, drape.Water.Depth, drape.Water.Lit, drape.Water.Sun);
				using var bed = SKImage.FromBitmap(drape.Water.Bed);
				using var png = bed.Encode(SKEncodedImageFormat.Png, 100);
				byte[] own = Glb.WriteWater(mesh, png.ToArray(), (1, 2, 3), property, drape.Water.Range);
				Assert.That(own, Is.EqualTo(Glb.WriteWater(mesh, png.ToArray(), (1, 2, 3), property)));
				Assert.That(System.Text.Encoding.Latin1.GetString(own), Does.Not.Contain("extras").And.Not.Contain("depthRange"));
				Assert.That(Glb.Read(own).DepthRange, Is.Null);
			}
		}

		private async Task<string[]> CommitNames(params (Func<int, int, double> Ground, double Water)[] regions) {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 32) { LookSalt = UnitTests.Eep.TestSalt.Value };
			var field = EnvironmentField.Uniform(EnvironmentFrame.Default);
			for (int i = 0; i < regions.Length; ++i) {
				var terrain = Fixtures.Terrain(regions[i].Ground, water: regions[i].Water);
				using var drape = await RenderDrape(terrain, 32);
				output.StageRegion(1000 + i, 1000, terrain, drape.Bitmap, null, CancellationToken.None, field, drape.Water);
			}
			Assert.That(output.Commit(Enumerable.Range(0, regions.Length).Select(i => (1000 + i, 1000)).ToHashSet(), true, true, null, CancellationToken.None).Failed, Is.False);
			return output.Current.OrderBy(p => p.Key.Zoom).ThenBy(p => p.Key.X).Select(p => p.Value.Name).ToArray();
		}

		[Test]
		public async Task AParentOfAShallowAndADeepRegionHoldsBothBedsInTheDeepOnesRange() {
			var names = await CommitNames((Shore, 21), (DeepFloor, DeepWater));
			var parent = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, names[2])));
			Assert.That(parent.DepthRange, Is.EqualTo(251));
			using var property = parent.PropertyPicture();
			// The south half: the shallow region west, the deep one east (16 texels each).
			double DepthAt(int x, int y) => WaterView.BedDepth(property.GetPixel(x, y).Red / 255d, parent.DepthRange);
			Assert.That(DepthAt(1, 30), Is.EqualTo(21 - 10 - 0.1 * 48).Within(1), "the shallow bed keeps its depth, 24 m in from the corner");
			Assert.That(DepthAt(17, 30), Is.EqualTo(DeepWater - 4 - 0.02 * 48).Within(2), "the deep bed has its own");
			Assert.That(DepthAt(30, 18), Is.EqualTo(DeepWater - 4 - 0.02 * 448).Within(2));
		}

		[Test]
		public void AParentWithAChildOfUnknownDepthStatesNoRange() {
			SKBitmap Picture(byte code) {
				var bitmap = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Premul));
				bitmap.Erase(new SKColor(code, 200, 90, 255));
				return bitmap;
			}
			using var shallow = Picture(100);
			using var deep = Picture(255);
			using var middle = Picture(80);
			Assert.That(RegionTilesetOutput.ParentRange(new[] { (shallow, (double?)null), (middle, null) }), Is.EqualTo(64));
			Assert.That(RegionTilesetOutput.ParentRange(new[] { (shallow, (double?)null), (deep, 251.0), (middle, 100.0) }), Is.EqualTo(251));
			// An old deep tile (saturated, no range) beside a stated one: 64 m is never taken for its bed, so the parent's saturated codes stay unknown.
			Assert.That(RegionTilesetOutput.ParentRange(new[] { (deep, (double?)null), (middle, 251.0) }), Is.EqualTo(64));
			Assert.That(RegionTilesetOutput.Recoded(shallow, 64, 64), Is.Null, "already in the range: the picture itself, byte for byte");
			using var wider = RegionTilesetOutput.Recoded(shallow, 64, 251);
			var c = wider.GetPixel(1, 1);
			Assert.That(WaterView.DepthOf(c.Red / 255d, 251), Is.EqualTo(WaterView.DepthOf(100 / 255d)).Within(0.4));
			Assert.That((c.Green, c.Blue, c.Alpha), Is.EqualTo(((byte)200, (byte)90, (byte)255)), "the depth code alone changes");
			using var narrower = RegionTilesetOutput.Recoded(deep, 251, 64);
			Assert.That(narrower.GetPixel(0, 0).Red, Is.EqualTo(255), "deeper than the range: saturated, so unknown");
		}

		/// <summary>The reuse key: a region deeper than 64 m has a term of its own, so its tile written before (saturated at 64 m) is drawn again; a shallower
		/// region writes nothing more, so its key is what it was.</summary>
		[Test]
		public void OnlyARegionDeeperThan64MetresHasItsDepthRangeInItsReuseKey() {
			static string Hex(double range) {
				using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
				Anaximander.Tiles3D.Structures.RegionStructureBaker.WriteDepthRangeKey(new Anaximander.Tiles3D.Structures.StructureInputKey.Writer(hash), range);
				return Convert.ToHexString(hash.GetHashAndReset());
			}
			string nothing = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>()));
			Assert.That(Hex(WaterView.DepthRangeFor(12)), Is.EqualTo(nothing));
			Assert.That(Hex(WaterView.DepthRangeFor(64)), Is.EqualTo(nothing));
			Assert.That(Hex(WaterView.DepthRangeFor(245)), Is.Not.EqualTo(nothing));
			Assert.That(Hex(WaterView.DepthRangeFor(245)), Is.Not.EqualTo(Hex(WaterView.DepthRangeFor(251))));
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
