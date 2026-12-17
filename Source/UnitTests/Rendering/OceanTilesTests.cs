using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using DataReader;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Eep;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0078: the 3D ocean is one plain tile, flat at the ocean's height in the 2D far tile's mean colour (no texture, no marker); the ring and far
	/// tiles of ADR 0070 are gone, but their names stay owned until retention removes them. And a tile has no skirts: the page builds its own (ADR 0077).
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class OceanTilesTests {
		private DirectoryInfo _folder;
		private string Folder3D => Path.Combine(_folder.FullName, Tileset.FolderName);
		private string Index => Path.Combine(Folder3D, Tileset.IndexName);

		[SetUp] public void Create() => _folder = Directory.CreateTempSubdirectory("anax-ocean-");
		[TearDown] public void Delete() => _folder?.Delete(true);

		private static readonly TimeSpan Day = TimeSpan.FromHours(24);

		private sealed class ManualClock : TimeProvider {
			private long _ticks = TimeSpan.FromDays(1000).Ticks;
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
			public override long GetTimestamp() => _ticks;
			internal void Advance(TimeSpan by) => _ticks += by.Ticks;
		}

		private static HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();

		private static void Stage(RegionTilesetOutput output, int x, int y, Func<int, int, double> height) {
			using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			drape.Erase(SKColors.Green);
			output.StageRegion(x, y, Fixtures.Terrain(height, 21), drape, null, CancellationToken.None, EnvironmentField.Uniform(EnvironmentFrame.Default));
		}

		private static SKBitmap Picture(SKColor color) {
			var bitmap = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			bitmap.Erase(color);
			return bitmap;
		}

		private static RegionTilesetOutput.OceanInput Input(string farKey = "far-1", SKColor? far = null) => new(farKey, () => Picture(far ?? SKColors.Navy));

		private RegionTilesetOutput Output(TimeProvider clock = null, Func<RegionTilesetOutput.OceanInput> ocean = null) =>
			new(_folder.FullName, 2, 16, Day, clock ?? TimeProvider.System) { LookSalt = TestSalt.Value, Ocean = ocean ?? (() => Input()) };

		private string[] OceanFiles() => Directory.Exists(Folder3D) ? Directory.GetFiles(Folder3D, "ocean-*.glb").Select(Path.GetFileName).Where(Tileset.IsOwnedName).OrderBy(n => n).ToArray() : Array.Empty<string>();

		private static (JsonDocument Json, byte[] Bin) Parse(byte[] glb) {
			int jsonLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(12));
			var json = JsonDocument.Parse(glb.AsMemory(20, jsonLength));
			int at = 20 + jsonLength;
			int binLength = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(at));
			return (json, glb.AsSpan(at + 8, binLength).ToArray());
		}

		// Geometry --------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void ThePlainTileCoversEveryCellInReachExceptTheRegions() {
			var regions = Set((10, 20), (11, 20), (10, 21));
			var plain = OceanMesh.Plain(regions);
			int side = 2 * OceanMesh.FarReachCells;
			Assert.That(plain.OriginEast, Is.EqualTo((10 - OceanMesh.FarReachCells) * 256d));
			Assert.That(plain.OriginNorth, Is.EqualTo((20 - OceanMesh.FarReachCells) * 256d));
			// Total area of the rectangles: the bounding box of cells (reach on every side of the regions' extent) less the region cells.
			double area = 0;
			for (int q = 0; q < plain.Vertices.Count; q += 4) area += (plain.Vertices[q + 1].East - plain.Vertices[q].East) * (plain.Vertices[q + 2].North - plain.Vertices[q].North);
			int columns = 2 + side, rows = 2 + side; // two columns (10, 11) and two rows (20, 21) are occupied, the reach on both sides of each
			Assert.That(plain.Width, Is.EqualTo(columns * 256d));
			Assert.That(plain.HeightAcross, Is.EqualTo(rows * 256d));
			Assert.That(area / (256d * 256d), Is.EqualTo(columns * rows - 3));
			// No rectangle overlaps a region.
			for (int q = 0; q < plain.Vertices.Count; q += 4) {
				double e0 = plain.OriginEast + plain.Vertices[q].East, e1 = plain.OriginEast + plain.Vertices[q + 1].East;
				double n0 = plain.OriginNorth + plain.Vertices[q].North, n1 = plain.OriginNorth + plain.Vertices[q + 2].North;
				foreach (var (x, y) in regions) Assert.That(e1 <= x * 256d || e0 >= (x + 1) * 256d || n1 <= y * 256d || n0 >= (y + 1) * 256d, Is.True, $"overlaps {x},{y}");
			}
			Assert.That(OceanMesh.Plain(new HashSet<(int, int)>()), Is.Null);
		}

		[Test]
		public void TheCellsBesideARegionAreInThePlainTileBecauseThereAreNoRingTilesAnyMore() {
			var plain = OceanMesh.Plain(Set((1000, 1000)));
			bool Covers(int x, int y) {
				for (int q = 0; q < plain.Vertices.Count; q += 4) {
					double e0 = plain.OriginEast + plain.Vertices[q].East, e1 = plain.OriginEast + plain.Vertices[q + 1].East;
					double n0 = plain.OriginNorth + plain.Vertices[q].North, n1 = plain.OriginNorth + plain.Vertices[q + 2].North;
					if (e0 <= x * 256d + 128 && x * 256d + 128 < e1 && n0 <= y * 256d + 128 && y * 256d + 128 < n1) return true;
				}
				return false;
			}
			foreach (var (dx, dy) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (1, 1) }) Assert.That(Covers(1000 + dx, 1000 + dy), Is.True, $"{dx},{dy}");
			Assert.That(Covers(1000, 1000), Is.False);
			Assert.That(Covers(1000 + OceanMesh.FarReachCells, 1000), Is.True);
			Assert.That(Covers(1000 + OceanMesh.FarReachCells + 1, 1000), Is.False);
		}

		[Test]
		public void ThePlainTileIsOneFlatColourWithNoTextureAndNoMarker() {
			var mesh = OceanMesh.Plain(Set((1, 1)));
			var colour = ((byte)12, (byte)90, (byte)200);
			var bytes = Glb.WritePlainOcean(mesh, colour);
			Assert.That(Glb.WritePlainOcean(mesh, colour), Is.EqualTo(bytes), "deterministic");
			var (json, bin) = Parse(bytes);
			using (json) {
				var root = json.RootElement;
				var primitive = root.GetProperty("meshes")[0].GetProperty("primitives").EnumerateArray().Single();
				Assert.That(primitive.GetProperty("attributes").EnumerateObject().Select(p => p.Name), Is.EqualTo(new[] { "POSITION" }), "no texture coordinates and no marker attribute");
				Assert.That(root.TryGetProperty("textures", out _) || root.TryGetProperty("images", out _) || root.TryGetProperty("samplers", out _), Is.False, "no texture");
				Assert.That(root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()), Is.EqualTo(new[] { "KHR_materials_unlit" }));
				var material = root.GetProperty("materials").EnumerateArray().Single();
				Assert.That(material.TryGetProperty("alphaMode", out var mode) && mode.GetString() != "OPAQUE", Is.False, "opaque: it writes depth");
				Assert.That(material.GetProperty("doubleSided").GetBoolean(), Is.True);
				var pbr = material.GetProperty("pbrMetallicRoughness");
				Assert.That(pbr.TryGetProperty("baseColorTexture", out _), Is.False);
				Assert.That(Glb.ColourOf(pbr.GetProperty("baseColorFactor").EnumerateArray().Select(v => v.GetDouble()).ToList()), Is.EqualTo(colour), "the factor is the display colour, linear");
				// Every vertex at the ocean's height.
				var accessor = root.GetProperty("accessors")[primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32()];
				Assert.That(accessor.GetProperty("count").GetInt32(), Is.EqualTo(mesh.Vertices.Count));
				Assert.That(accessor.GetProperty("min")[1].GetDouble(), Is.EqualTo(20));
				Assert.That(accessor.GetProperty("max")[1].GetDouble(), Is.EqualTo(20));
				var view = root.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
				int offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
				for (int i = 0; i < mesh.Vertices.Count; ++i) Assert.That(BitConverter.ToSingle(bin, offset + 12 * i + 4), Is.EqualTo(20f));
			}
		}

		[Test]
		public void AColourSurvivesTheFileAsItsDisplayBytes() {
			for (int c = 0; c < 256; ++c)
				Assert.That(Glb.ColourOf(Glb.ColourFactor(((byte)c, (byte)(255 - c), (byte)((c * 7) % 256)))), Is.EqualTo(((byte)c, (byte)(255 - c), (byte)((c * 7) % 256))), c.ToString());
		}

		// Output ----------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void OceanNamesAreOwnedAndNeverTheOperatorsOrA2DNames() {
			string plain = Tileset.OceanPlainNameFor(new byte[] { 1 });
			Assert.That(plain, Does.Match(@"^ocean-[0-9a-f]{16}\.glb$"));
			Assert.That(Tileset.IsOwnedName(plain), Is.True);
			Assert.That(Tileset.HashOf(plain), Is.EqualTo(Tileset.Hash(new byte[] { 1 })));
			// The ring and far tiles of ADR 0070 are never written now, but stay ours until retention removes them.
			foreach (string old in new[] { "ocean-ring-999-1000-0123456789abcdef.glb", "ocean-far-0123456789abcdef.glb" }) {
				Assert.That(Tileset.IsSupersededOceanName(old), Is.True, old);
				Assert.That(Tileset.IsOwnedName(old), Is.True, old);
				Assert.That(Tileset.HashOf(old), Is.EqualTo("0123456789abcdef"));
			}
			Assert.That(Tileset.IsSupersededOceanName(plain), Is.False);
			foreach (string other in new[] { "ocean-ring-1-2.glb", "ocean-far.glb", "ocean.png", "ocean.glb", "ocean-ring-01-2-0123456789abcdef.glb", "ocean-ring--1-2-0123456789abcdef.glb",
				"ocean-1-2-0123456789abcdef.glb", "ocean-0123456789ABCDEF.glb", "ocean-0123456789abcde.glb", "ocean-0123456789abcdef.glb.tmp", "my-ocean-0123456789abcdef.glb",
				"ocean-far-0123456789abcde.glb", "ocean-far-0123456789abcdef.glb.tmp", "my-ocean-far-0123456789abcdef.glb" })
				Assert.That(Tileset.IsOwnedName(other), Is.False, other);
		}

		[Test]
		public void CommitPublishesOnePlainOceanAsARootChildAndTheIndexNamesIt() {
			var output = Output();
			Stage(output, 1000, 1000, (_, _) => 25);
			Assert.That(output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			var files = OceanFiles();
			Assert.That(files, Has.Length.EqualTo(1), "one plain tile: no ring tiles and no far tile");
			using var document = JsonDocument.Parse(File.ReadAllBytes(Index));
			var rootNode = document.RootElement.GetProperty("root");
			Assert.That(rootNode.GetProperty("extras").GetProperty("anaximander").GetProperty("ocean").GetProperty("height").GetDouble(), Is.EqualTo(20));
			var named = rootNode.GetProperty("children").EnumerateArray().Where(c => c.TryGetProperty("extras", out var e) && e.GetProperty("anaximander").TryGetProperty("ocean", out _)).ToList();
			var tile = named.Single();
			Assert.That(tile.GetProperty("content").GetProperty("uri").GetString(), Is.EqualTo(files.Single()));
			Assert.That(tile.GetProperty("extras").GetProperty("anaximander").GetProperty("ocean").GetProperty("kind").GetString(), Is.EqualTo("plain"));
			// Content-addressed and complete before the index named it, in the tile's own frame with a flat box at the ocean's height and no refinement.
			string name = files.Single();
			Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(Folder3D, name))), Is.EqualTo(Tileset.HashOf(name)));
			Assert.That(tile.GetProperty("geometricError").GetDouble(), Is.EqualTo(0));
			var box = tile.GetProperty("boundingVolume").GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray();
			Assert.That(box[2], Is.EqualTo(20)); Assert.That(box[11], Is.InRange(0.001, 1), "a thin slab at the ocean's height");
			Assert.That(File.GetLastWriteTimeUtc(Path.Combine(Folder3D, name)), Is.LessThanOrEqualTo(File.GetLastWriteTimeUtc(Index)));
			var read = Tileset.ReadOcean(File.ReadAllBytes(Index)).Single();
			Assert.That(read.Name, Is.EqualTo(name));
			Assert.That(read.Area.MaxX - read.Area.MinX, Is.GreaterThan(256 * 2 * OceanMesh.FarReachCells));
			// Its colour is the far picture's mean (Navy is 0, 0, 128).
			var factor = JsonDocument.Parse(Parse(File.ReadAllBytes(Path.Combine(Folder3D, name))).Json.RootElement.GetProperty("materials")[0].GetProperty("pbrMetallicRoughness").GetProperty("baseColorFactor").GetRawText());
			Assert.That(Glb.ColourOf(factor.RootElement.EnumerateArray().Select(v => v.GetDouble()).ToList()), Is.EqualTo(((byte)0, (byte)0, (byte)128)));
		}

		[Test]
		public void AnUnchangedOceanIsKeptAsItIsAndAChangedFarTileOrRegionSetMakesAnother() {
			var output = Output();
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var first = OceanFiles();
			var stamp = File.GetLastWriteTimeUtc(Path.Combine(Folder3D, first.Single()));
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.EqualTo(first), "the same bytes, the same name");
			Assert.That(File.GetLastWriteTimeUtc(Path.Combine(Folder3D, first.Single())), Is.EqualTo(stamp), "not rewritten");

			// A new far tile (its key changed, and its colour): a new plain tile.
			var changed = Output(null, () => Input("far-2", SKColors.Orange));
			Stage(changed, 1000, 1000, (_, _) => 25);
			changed.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)).Single().Name, Is.Not.EqualTo(first.Single()));

			// Another region: the hole moves, so the tile changes.
			var grown = Output();
			Stage(grown, 1000, 1000, (_, _) => 25);
			Stage(grown, 1001, 1000, (_, _) => 25);
			grown.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)).Single().Name, Is.Not.EqualTo(first.Single()));
		}

		[Test]
		public void ASupersededOceanTileIsRemovedOnlyAfterRetentionAndOperatorFilesAreNeverTouched() {
			var clock = new ManualClock();
			var output = Output(clock);
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			// A ring and a far tile of ADR 0070 left by an earlier layout, and an operator's lookalikes.
			string oldRing = Path.Combine(Folder3D, "ocean-ring-999-1000-0123456789abcdef.glb"), oldFar = Path.Combine(Folder3D, "ocean-far-0123456789abcdef.glb");
			File.WriteAllText(oldRing, "old"); File.WriteAllText(oldFar, "old");
			var before = OceanFiles();
			Assert.That(before, Has.Length.EqualTo(3));
			string operatorRing = Path.Combine(Folder3D, "ocean-ring-1-2.glb"), operatorFar = Path.Combine(Folder3D, "ocean-far.glb"), operatorPicture = Path.Combine(Folder3D, "ocean.png");
			File.WriteAllText(operatorRing, "operator"); File.WriteAllText(operatorFar, "operator"); File.WriteAllText(operatorPicture, "operator");

			// The next commit does not name the old tiles: they are kept for the retention time first.
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.EqualTo(before), "kept while a page may still ask for them");
			clock.Advance(Day + TimeSpan.FromMinutes(1));
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(File.Exists(oldRing) || File.Exists(oldFar), Is.False, "the superseded tiles are gone");
			Assert.That(OceanFiles(), Has.Length.EqualTo(1), "the plain tile stays: the index names it");
			Assert.That(File.ReadAllText(operatorRing), Is.EqualTo("operator"));
			Assert.That(File.ReadAllText(operatorFar), Is.EqualTo("operator"));
			Assert.That(File.ReadAllText(operatorPicture), Is.EqualTo("operator"));
		}

		[Test]
		public void AnOceanThatGoesAwayIsRemovedAfterRetention() {
			var clock = new ManualClock();
			var output = Output(clock);
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var before = OceanFiles();
			var without = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock) { LookSalt = TestSalt.Value, Ocean = () => null };
			Stage(without, 1000, 1000, (_, _) => 25);
			without.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)), Is.Empty);
			Assert.That(OceanFiles(), Is.EqualTo(before), "kept while a page may still ask for it");
			clock.Advance(Day + TimeSpan.FromMinutes(1));
			Stage(without, 1000, 1000, (_, _) => 25);
			without.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.Empty);
		}

		// An index as the renderer wrote it before ADR 0078: the region tree of a real commit, with a ring tile and a far tile as ocean children, their files on disk.
		private (string Ring, string Far) PublishOlderIndex(RegionTilesetOutput published) {
			byte[] now = File.ReadAllBytes(Index);
			foreach (string plain in OceanFiles()) File.Delete(Path.Combine(Folder3D, plain));
			string ring = "ocean-ring-999-1000-0123456789abcdef.glb", far = "ocean-far-fedcba9876543210.glb";
			File.WriteAllText(Path.Combine(Folder3D, ring), "old ring"); File.WriteAllText(Path.Combine(Folder3D, far), "old far");
			var area = new Extent(999 * 256d, 1000 * 256d, 1000 * 256d, 1001 * 256d);
			File.WriteAllBytes(Index, Tileset.Write(published.Current, 2, Tileset.ReadEnvironmentName(now), Tileset.ReadWaterNormalName(now),
				new[] { new OceanTile(ring, "ring-source", area), new OceanTile(far, "far-source", area) }));
			return (ring, far);
		}

		[Test]
		public void TheOceanNamesOfAnIndexIncludeTheRingAndFarTilesOfTheOlderLayout() {
			var output = Output();
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Tileset.ReadOceanNames(File.ReadAllBytes(Index)), Is.EqualTo(OceanFiles()), "the plain tile");
			var (ring, far) = PublishOlderIndex(output);
			Assert.That(Tileset.ReadOceanNames(File.ReadAllBytes(Index)), Is.EquivalentTo(new[] { ring, far }));
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)), Is.Empty, "neither is reusable as the plain ocean");
			Assert.That(Tileset.ReadOceanNames(new byte[] { 1, 2, 3 }), Is.Empty);
		}

		[Test]
		public void TheRingAndFarTilesAnOlderIndexNamesAreKeptUntilRetentionAfterTheCommitThatStopsNamingThem() {
			var clock = new ManualClock();
			var first = Output(clock);
			Stage(first, 1000, 1000, (_, _) => 25);
			first.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var (ring, far) = PublishOlderIndex(first);
			bool Kept() => File.Exists(Path.Combine(Folder3D, ring)) && File.Exists(Path.Combine(Folder3D, far));

			// The upgrade run: the startup render outlasts the retention time before the first commit, which is the one that stops naming them.
			var upgraded = Output(clock);
			clock.Advance(Day + TimeSpan.FromHours(1));
			Stage(upgraded, 1000, 1000, (_, _) => 25);
			upgraded.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Kept(), Is.True, "the index they were named by was published until this commit: a client that loaded it may still ask for them");
			Assert.That(Tileset.ReadOceanNames(File.ReadAllBytes(Index)), Has.Count.EqualTo(1).And.All.Matches<string>(Tileset.IsOceanPlainName), "the new index names the plain tile only");

			clock.Advance(Day - TimeSpan.FromMinutes(1));
			Stage(upgraded, 1000, 1000, (_, _) => 25);
			upgraded.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Kept(), Is.True, "not yet the retention time after that commit");
			clock.Advance(TimeSpan.FromMinutes(2));
			Stage(upgraded, 1000, 1000, (_, _) => 25);
			upgraded.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(File.Exists(Path.Combine(Folder3D, ring)) || File.Exists(Path.Combine(Folder3D, far)), Is.False, "gone once the retention time has passed");
			Assert.That(OceanFiles(), Has.Length.EqualTo(1), "the plain tile stays");
		}

		[Test]
		public void WithoutTheLookFileThereIsNoOcean() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16) { LookSalt = TestSalt.Value, Ocean = () => Input() };
			using (var drape = Picture(SKColors.Green)) output.StageRegion(1000, 1000, Fixtures.Terrain((_, _) => 25, 21), drape, CancellationToken.None);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.Empty);
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)), Is.Empty);
		}

		// No skirts --------------------------------------------------------------------------------------------------------------------------

		private static byte[] JsonOf(byte[] glb) => glb.AsSpan(20, (int)BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12))).ToArray();

		[Test]
		public void ATileHasNoSkirtPrimitiveAndItsHeightRangeIsTheSurfaces() {
			var terrain = Fixtures.Terrain((x, y) => 25 + 0.01 * x + 0.02 * y, 21);
			var mesh = TileMesh.ForRegion(terrain, 64, 64);
			using var picture = Picture(SKColors.Green);
			var bytes = Glb.Write(mesh, picture.Encode(SKEncodedImageFormat.Png, 100).ToArray());
			Assert.That(Glb.Write(mesh, picture.Encode(SKEncodedImageFormat.Png, 100).ToArray()), Is.EqualTo(bytes), "deterministic bytes");
			using var document = JsonDocument.Parse(JsonOf(bytes));
			foreach (var primitive in document.RootElement.GetProperty("meshes")[0].GetProperty("primitives").EnumerateArray())
				Assert.That(primitive.GetProperty("attributes").TryGetProperty(Glb.SkirtAttribute, out _), Is.False, "the page builds its own walls (ADR 0077)");
			Assert.That(document.RootElement.GetProperty("materials").GetArrayLength(), Is.EqualTo(2), "terrain and water");
			Assert.That(document.RootElement.GetProperty("materials")[0].GetProperty("doubleSided").GetBoolean(), Is.False, "the terrain is culled from behind");
			Assert.That(document.RootElement.GetProperty("materials")[1].GetProperty("doubleSided").GetBoolean(), Is.True, "the water quad is seen from below too");
			var glb = Glb.Read(bytes);
			Assert.That(glb.VertexCount, Is.EqualTo(mesh.Vertices.Count));
			var (min, max) = mesh.HeightRange();
			Assert.That(min, Is.GreaterThan(20.99), "the lowest vertex is the water quad's at 21 m (the terrain stands above it): no skirt reaches 0");
			Assert.That(max, Is.EqualTo(mesh.Vertices.Max(v => v.Up)));
		}

		[Test]
		public void ATerrainBelowZeroHasNoSkirtsToHangBelowItEither() {
			var mesh = TileMesh.ForRegion(Fixtures.Terrain((x, y) => y == 0 && x is >= 100 and <= 140 ? -6 : 30, 21), 16, 16);
			Assert.That(mesh.HeightRange().Min, Is.EqualTo(-6).Within(1e-12), "the lowest point is the terrain's own");
		}

		[Test]
		public void AParentHasNoSkirtsEither() {
			void Commit(string folder) {
				var output = new RegionTilesetOutput(folder, 2, 16);
				using (var a = Picture(SKColors.Green)) output.StageRegion(1000, 1000, Fixtures.Terrain((x, _) => 25 + 0.01 * x, 21), a, CancellationToken.None);
				using (var b = Picture(SKColors.Brown)) output.StageRegion(1001, 1000, Fixtures.Terrain((_, _) => 30, 21), b, CancellationToken.None);
				output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			}
			string folder = Directory.CreateTempSubdirectory("anax-parent-").FullName;
			try {
				Commit(folder);
				var names = IndexNames(Path.Combine(folder, Tileset.FolderName, Tileset.IndexName)).Where(n => Tileset.ParseName(n) != null).ToList();
				Assert.That(names.Select(n => Tileset.ParseName(n).Value.Zoom), Does.Contain(2));
				foreach (string name in names) {
					var bytes = File.ReadAllBytes(Path.Combine(folder, Tileset.FolderName, name));
					using var document = JsonDocument.Parse(JsonOf(bytes));
					foreach (var primitive in document.RootElement.GetProperty("meshes")[0].GetProperty("primitives").EnumerateArray())
						Assert.That(primitive.GetProperty("attributes").TryGetProperty(Glb.SkirtAttribute, out _), Is.False, name);
					var glb = Glb.Read(bytes);
					Assert.That(Enumerable.Range(0, glb.VertexCount).Min(i => glb.Point(i).Up), Is.GreaterThan(0), name + ": nothing hangs to 0 m any more");
				}
			}
			finally { Directory.Delete(folder, true); }
		}

		private static List<string> IndexNames(string index) {
			var uris = new List<string>();
			using var document = JsonDocument.Parse(File.ReadAllBytes(index));
			void Visit(JsonElement tile) {
				if (tile.TryGetProperty("content", out var c)) uris.Add(c.GetProperty("uri").GetString());
				if (tile.TryGetProperty("children", out var children)) foreach (var child in children.EnumerateArray()) Visit(child);
			}
			Visit(document.RootElement.GetProperty("root"));
			return uris;
		}
	}
}
