using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
	/// The 3D ocean's geometry and files (ring tiles at the 2D ring's positions, the far tile around them, owned content
	/// names, reuse, retention and cleanup that never touch operator files) and the common skirt floor.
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

		/// <summary>The ring tile west of region 1000,1000 (it has the region to its east: neighbour bit 4), and one at a position that is no ring position.</summary>
		private static RegionTilesetOutput.OceanInput Input(string farKey = "far-1", string ringKey = "ring-1", SKColor? ring = null) => new(
			new[] {
				new RegionTilesetOutput.OceanRingSource(999, 1000, 16, ringKey, () => Picture(ring ?? SKColors.Blue)),
				new RegionTilesetOutput.OceanRingSource(5, 5, 16, "stray", () => Picture(SKColors.Red)),
			}, farKey, () => Picture(SKColors.Navy));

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
		public void ARingTileFadesItsRippleFromTheCoastToTheOpenSea() {
			// Region 1000,1000 lies to the east of ring tile 999,1000 (neighbour bit 4: dy 0, dx +1).
			Assert.That(OceanMesh.NeighboursOf((999, 1000), 16), Is.EqualTo(new[] { (1000, 1000) }));
			var mesh = OceanMesh.Ring((999, 1000), 16);
			Assert.That(mesh.Vertices, Has.Count.EqualTo(17 * 17));
			Assert.That(mesh.Indices, Has.Count.EqualTo(16 * 16 * 6));
			Assert.That(mesh.Vertices.All(v => v.Up == 20 && v.East >= 0 && v.East <= 256 && v.North >= 0 && v.North <= 256), Is.True);
			for (int i = 0; i < mesh.Vertices.Count; ++i) {
				Assert.That(mesh.Ripple[i], Is.InRange(0f, 1f));
				if (mesh.Vertices[i].East == 256) Assert.That(mesh.Ripple[i], Is.EqualTo(1f), "at the coast");
				if (mesh.Vertices[i].East == 0) Assert.That(mesh.Ripple[i], Is.EqualTo(0f).Within(1e-6), "256 m out");
			}
			// Weaker the farther from the coast, along a row.
			var row = Enumerable.Range(0, mesh.Vertices.Count).Where(i => mesh.Vertices[i].North == 128).OrderBy(i => mesh.Vertices[i].East).Select(i => mesh.Ripple[i]).ToArray();
			Assert.That(row, Is.Ordered);
			// A picture-coordinate for each vertex: one picture per 256 m, row 0 north.
			Assert.That(mesh.Vertices.All(v => Math.Abs(v.U - v.East / 256) < 1e-12 && Math.Abs(v.V - (1 - v.North / 256)) < 1e-12), Is.True);
		}

		[Test]
		public void TheFarTileCoversEveryCellInReachExceptTheOccupiedOnes() {
			var occupied = Set((10, 20), (11, 20), (10, 21));
			var far = OceanMesh.Far(occupied);
			int side = 2 * OceanMesh.FarReachCells;
			Assert.That(far.OriginEast, Is.EqualTo((10 - OceanMesh.FarReachCells) * 256d));
			Assert.That(far.OriginNorth, Is.EqualTo((20 - OceanMesh.FarReachCells) * 256d));
			// Total area of the rectangles: the bounding box of cells (reach on every side of the occupied extent) less the occupied cells.
			double area = 0;
			for (int q = 0; q < far.Vertices.Count; q += 4) area += (far.Vertices[q + 1].East - far.Vertices[q].East) * (far.Vertices[q + 2].North - far.Vertices[q].North);
			int columns = 2 + side, rows = 2 + side; // two columns (10, 11) and two rows (20, 21) are occupied, the reach on both sides of each
			Assert.That(far.Width, Is.EqualTo(columns * 256d));
			Assert.That(far.HeightAcross, Is.EqualTo(rows * 256d));
			Assert.That(area / (256d * 256d), Is.EqualTo(columns * rows - 3));
			Assert.That(far.Ripple.All(r => r == 0), Is.True);
			Assert.That(far.Vertices.All(v => v.Up == 20), Is.True);
			// No rectangle overlaps an occupied cell.
			for (int q = 0; q < far.Vertices.Count; q += 4) {
				double e0 = far.OriginEast + far.Vertices[q].East, e1 = far.OriginEast + far.Vertices[q + 1].East;
				double n0 = far.OriginNorth + far.Vertices[q].North, n1 = far.OriginNorth + far.Vertices[q + 2].North;
				foreach (var (x, y) in occupied) Assert.That(e1 <= x * 256d || e0 >= (x + 1) * 256d || n1 <= y * 256d || n0 >= (y + 1) * 256d, Is.True, $"overlaps {x},{y}");
			}
			Assert.That(OceanMesh.Far(new HashSet<(int, int)>()), Is.Null);
		}

		[Test]
		public void AnOceanTileIsOpaqueMarkedAndGivenTheWaterPropertiesAGenericClientCanIgnore() {
			var mesh = OceanMesh.Ring((999, 1000), 16);
			byte[] picture, property = RegionTilesetOutput.EncodeProperty(1, 1, new byte[] { 255 }, new byte[] { 255 });
			using (var image = Picture(SKColors.Blue)) picture = RegionTilesetOutput.EncodeDrape(image);
			var (json, bin) = Parse(Glb.WriteOcean(mesh, picture, property, false));
			using (json) {
				var root = json.RootElement;
				var primitive = root.GetProperty("meshes")[0].GetProperty("primitives")[0];
				Assert.That(primitive.GetProperty("attributes").EnumerateObject().Select(p => p.Name), Is.EquivalentTo(new[] { "POSITION", "TEXCOORD_0", "_ANAXWATER" }));
				Assert.That(root.GetProperty("materials")[0].TryGetProperty("alphaMode", out var mode) && mode.GetString() == "BLEND", Is.False, "opaque: it writes depth");
				Assert.That(root.GetProperty("extensionsUsed").EnumerateArray().Select(e => e.GetString()), Does.Contain("EXT_structural_metadata"));
				Assert.That(root.GetProperty("samplers")[0].GetProperty("wrapS").GetInt32(), Is.EqualTo(33071), "a ring tile's picture does not repeat");
				// The marker is 2 plus the ripple strength, vertex for vertex.
				var accessor = root.GetProperty("accessors")[primitive.GetProperty("attributes").GetProperty("_ANAXWATER").GetInt32()];
				var view = root.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
				Assert.That(accessor.GetProperty("count").GetInt32(), Is.EqualTo(mesh.Vertices.Count));
				int offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
				for (int i = 0; i < mesh.Vertices.Count; ++i)
					Assert.That(BitConverter.ToSingle(bin, offset + 4 * i), Is.EqualTo(2f + mesh.Ripple[i]).Within(1e-6));
			}
			using var far = Parse(Glb.WriteOcean(OceanMesh.Far(Set((1, 1))), picture, property, true)).Json;
			Assert.That(far.RootElement.GetProperty("samplers")[0].GetProperty("wrapS").GetInt32(), Is.EqualTo(10497), "the far tile's picture repeats");
			// Deterministic.
			Assert.That(Glb.WriteOcean(mesh, picture, property, false), Is.EqualTo(Glb.WriteOcean(mesh, picture, property, false)));
		}

		// Output ----------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void OceanNamesAreOwnedAndNeverTheOperatorsOrA2DNames() {
			string ring = Tileset.OceanRingNameFor(999, 1000, new byte[] { 1 }), far = Tileset.OceanFarNameFor(new byte[] { 1 });
			Assert.That(ring, Does.Match(@"^ocean-ring-999-1000-[0-9a-f]{16}\.glb$"));
			Assert.That(far, Does.Match(@"^ocean-far-[0-9a-f]{16}\.glb$"));
			Assert.That(Tileset.ParseOceanRingName(ring), Is.EqualTo((999, 1000)));
			Assert.That(Tileset.IsOwnedName(ring) && Tileset.IsOwnedName(far), Is.True);
			Assert.That(Tileset.HashOf(ring), Is.EqualTo(Tileset.Hash(new byte[] { 1 })));
			foreach (string other in new[] { "ocean-ring-1-2.glb", "ocean-far.glb", "ocean.png", "ocean-ring-01-2-0123456789abcdef.glb", "ocean-ring--1-2-0123456789abcdef.glb",
				"ocean-ring-1-2-0123456789ABCDEF.glb", "ocean-far-0123456789abcde.glb", "ocean-far-0123456789abcdef.glb.tmp", "my-ocean-far-0123456789abcdef.glb" })
				Assert.That(Tileset.IsOwnedName(other), Is.False, other);
		}

		[Test]
		public void CommitPublishesTheOceanAsRootChildrenAndTheIndexNamesEveryFile() {
			var output = Output();
			Stage(output, 1000, 1000, (_, _) => 25);
			Assert.That(output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			var files = OceanFiles();
			Assert.That(files, Has.Length.EqualTo(2), "one ring tile (the stray position is no ring position) and the far tile");
			using var document = JsonDocument.Parse(File.ReadAllBytes(Index));
			var rootNode = document.RootElement.GetProperty("root");
			Assert.That(rootNode.GetProperty("extras").GetProperty("anaximander").GetProperty("ocean").GetProperty("height").GetDouble(), Is.EqualTo(20));
			var named = rootNode.GetProperty("children").EnumerateArray().Where(c => c.TryGetProperty("extras", out var e) && e.GetProperty("anaximander").TryGetProperty("ocean", out _))
				.Select(c => (Name: c.GetProperty("content").GetProperty("uri").GetString(), Tile: c)).ToList();
			Assert.That(named.Select(n => n.Name).OrderBy(n => n), Is.EqualTo(files));
			foreach (var (name, tile) in named) {
				// Content-addressed and complete before the index named it, in the tile's own frame with a flat box at the ocean's height and no refinement.
				Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(Folder3D, name))), Is.EqualTo(Tileset.HashOf(name)));
				Assert.That(tile.GetProperty("geometricError").GetDouble(), Is.EqualTo(0));
				var box = tile.GetProperty("boundingVolume").GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray();
				Assert.That(box[2], Is.EqualTo(20)); Assert.That(box[11], Is.InRange(0.001, 1), "a thin slab at the ocean's height");
				Assert.That(File.GetLastWriteTimeUtc(Path.Combine(Folder3D, name)), Is.LessThanOrEqualTo(File.GetLastWriteTimeUtc(Index)));
			}
			var read = Tileset.ReadOcean(File.ReadAllBytes(Index));
			Assert.That(read.Select(t => t.Name).OrderBy(n => n), Is.EqualTo(files));
			Assert.That(read.Single(t => !t.Far), Has.Property("X").EqualTo(999).And.Property("Y").EqualTo(1000));
			Assert.That(read.Single(t => t.Far).Area.MaxX - read.Single(t => t.Far).Area.MinX, Is.GreaterThan(256 * 2 * OceanMesh.FarReachCells));
		}

		[Test]
		public void AnUnchangedOceanIsKeptAsItIsAndAChangedRingPictureMakesOnlyThatTile() {
			var output = Output();
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var first = OceanFiles();
			var stamps = first.ToDictionary(n => n, n => File.GetLastWriteTimeUtc(Path.Combine(Folder3D, n)));
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.EqualTo(first), "the same bytes, the same names");
			foreach (var (name, stamp) in stamps) Assert.That(File.GetLastWriteTimeUtc(Path.Combine(Folder3D, name)), Is.EqualTo(stamp), "not rewritten");

			// A new ring picture key (the 2D ring tile changed): a new ring tile, the same far tile.
			var changed = Output(null, () => Input(ringKey: "ring-2", ring: SKColors.Orange));
			Stage(changed, 1000, 1000, (_, _) => 25);
			changed.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var second = Tileset.ReadOcean(File.ReadAllBytes(Index));
			var before = first.Single(n => Tileset.ParseOceanRingName(n) != null);
			Assert.That(second.Single(t => !t.Far).Name, Is.Not.EqualTo(before));
			Assert.That(second.Single(t => t.Far).Name, Is.EqualTo(first.Single(Tileset.IsOceanFarName)));
		}

		[Test]
		public void ASupersededOceanTileIsRemovedOnlyAfterRetentionAndOperatorFilesAreNeverTouched() {
			var clock = new ManualClock();
			var output = Output(clock);
			Stage(output, 1000, 1000, (_, _) => 25);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var before = OceanFiles();
			string operatorRing = Path.Combine(Folder3D, "ocean-ring-1-2.glb"), operatorFar = Path.Combine(Folder3D, "ocean-far.glb"), operatorPicture = Path.Combine(Folder3D, "ocean.png");
			File.WriteAllText(operatorRing, "operator"); File.WriteAllText(operatorFar, "operator"); File.WriteAllText(operatorPicture, "operator");

			// The ocean goes away (no 3D ocean input): the tiles are no longer named, and are kept for the retention time first.
			var without = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock) { LookSalt = TestSalt.Value, Ocean = () => null };
			Stage(without, 1000, 1000, (_, _) => 25);
			without.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)), Is.Empty);
			Assert.That(OceanFiles(), Is.EqualTo(before), "kept while a page may still ask for them");
			clock.Advance(Day + TimeSpan.FromMinutes(1));
			Stage(without, 1000, 1000, (_, _) => 25);
			without.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.Empty, "owned ocean tiles are gone");
			Assert.That(File.ReadAllText(operatorRing), Is.EqualTo("operator"));
			Assert.That(File.ReadAllText(operatorFar), Is.EqualTo("operator"));
			Assert.That(File.ReadAllText(operatorPicture), Is.EqualTo("operator"));
		}

		[Test]
		public void ARingPictureThatCannotBeReadLeavesThatPositionToTheFarTile() {
			var broken = new RegionTilesetOutput.OceanInput(new[] { new RegionTilesetOutput.OceanRingSource(999, 1000, 16, "x", () => throw new IOException("gone")) }, "far-1", () => Picture(SKColors.Navy));
			var output = Output(null, () => broken);
			Stage(output, 1000, 1000, (_, _) => 25);
			Assert.That(output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None).Failed, Is.False);
			var read = Tileset.ReadOcean(File.ReadAllBytes(Index));
			Assert.That(read.Count(t => !t.Far), Is.Zero);
			var far = read.Single(t => t.Far);
			// The far tile now has a hole only where the region is, so it covers the dropped ring position too.
			var mesh = OceanMesh.Far(Set((1000, 1000)));
			Assert.That(far.Area.MinX, Is.EqualTo(mesh.OriginEast));
		}

		[Test]
		public void WithoutTheLookFileThereIsNoOcean() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16) { LookSalt = TestSalt.Value, Ocean = () => Input() };
			using (var drape = Picture(SKColors.Green)) output.StageRegion(1000, 1000, Fixtures.Terrain((_, _) => 25, 21), drape, CancellationToken.None);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			Assert.That(OceanFiles(), Is.Empty);
			Assert.That(Tileset.ReadOcean(File.ReadAllBytes(Index)), Is.Empty);
		}

		// The common skirt floor --------------------------------------------------------------------------------------------------------------

		/// <summary>The skirt columns of <paramref name="mesh"/> (ADR 0075): two vertices each, the top first, at one (east, north).</summary>
		private static List<SkirtVertex[]> Columns(TileMesh mesh) {
			Assert.That(mesh.SkirtVertices.Count % 2, Is.Zero);
			var columns = new List<SkirtVertex[]>();
			for (int i = 0; i < mesh.SkirtVertices.Count; i += 2) columns.Add(mesh.SkirtVertices.GetRange(i, 2).ToArray());
			return columns;
		}

		/// <summary>Every skirt bottom of <paramref name="mesh"/> against the rule: a column's bottom vertex is at the same (east, north) as its top
		/// and at <see cref="TileMesh.SkirtBottom"/> of the top's height, with the same drape coordinate; the depths are 0 and the wall's height.
		/// Returns how many columns were checked.</summary>
		private static int AssertSkirtsFollowTheRule(TileMesh mesh, string name) {
			var columns = Columns(mesh);
			foreach (var column in columns) {
				Assert.That(column.Select(v => (v.East, v.North, v.U, v.V)).Distinct().Count(), Is.EqualTo(1), name);
				Assert.That(column[1].Up, Is.EqualTo(TileMesh.SkirtBottom(column[0].Up)).Within(1e-12), name);
				Assert.That(column[0].Up, Is.GreaterThan(column[1].Up), name + ": every wall has height");
				Assert.That(column[0].Depth, Is.Zero, name);
				Assert.That(column[1].Depth, Is.EqualTo(column[0].Up - column[1].Up).Within(1e-12), name);
			}
			return columns.Count;
		}

		[Test]
		public void SkirtBottomsFollowTheirOwnEdgeVertexNotTheRegion() {
			Assert.That(TileMesh.SkirtBottom(25), Is.EqualTo(0));
			Assert.That(TileMesh.SkirtBottom(1), Is.EqualTo(0));
			Assert.That(TileMesh.SkirtBottom(0.5), Is.EqualTo(-0.5));
			Assert.That(TileMesh.SkirtBottom(0), Is.EqualTo(-1));
			Assert.That(TileMesh.SkirtBottom(-3), Is.EqualTo(-4));

			double Positive(int x, int y) => 25 + 0.01 * x;
			double Zero(int x, int y) => x < 10 ? 0 : 5;
			// One edge dips below zero, the rest stands above: only the vertices at the dip follow the terrain.
			double Dip(int x, int y) => y == 0 && x is >= 100 and <= 140 ? -6 : 30;
			foreach (var (name, height) in new (string, Func<int, int, double>)[] { ("positive", Positive), ("touches zero", Zero), ("one edge dips", Dip) }) {
				var mesh = TileMesh.ForRegion(Fixtures.Terrain(height, 21), 16, 16);
				Assert.That(AssertSkirtsFollowTheRule(mesh, name), Is.GreaterThanOrEqualTo(4), name);
			}
			var dipped = TileMesh.ForRegion(Fixtures.Terrain(Dip, 21), 16, 16);
			Assert.That(dipped.HeightRange().Min, Is.EqualTo(-7).Within(1e-12), "the dip's vertices hang one metre under their own terrain");
			Assert.That(Columns(dipped).Where(c => c[0].North == 256).Select(c => c[1].Up), Is.All.EqualTo(0).Within(1e-12),
				"the north edge stands above 0, so its skirts hang to 0, not to the dip's depth");
			Assert.That(Columns(dipped).Where(c => c[0].North == 0 && c[0].East is >= 100 and <= 140).Select(c => c[1].Up), Is.All.EqualTo(-7).Within(1e-12));
		}

		[Test]
		public void SkirtsFaceOutwardAndTheTerrainMaterialIsSingleSided() {
			var mesh = TileMesh.ForRegion(Fixtures.Terrain((x, y) => 25 + 0.01 * x + 0.02 * y, 21), 16, 16);
			using var picture = Picture(SKColors.Green);
			var bytes = Glb.Write(mesh, picture.Encode(SKEncodedImageFormat.Png, 100).ToArray());
			var glb = Glb.Read(bytes);
			int walls = 0, ground = 0;
			// (east, north, up) of a triangle's corner, from float32 glTF positions (x east, y up, z south).
			(double, double, double) P(float[] positions, int i) => (positions[i * 3], -(double)positions[i * 3 + 2], positions[i * 3 + 1]);
			void Triangles(float[] positions, int[] list, bool skirt) {
				for (int t = 0; t + 2 < list.Length; t += 3) {
					var (ax, ay, az) = P(positions, list[t]); var (bx, by, bz) = P(positions, list[t + 1]); var (cx, cy, cz) = P(positions, list[t + 2]);
					// Normal of the triangle in (east, north, up).
					double ux = bx - ax, uy = by - ay, uz = bz - az, vx = cx - ax, vy = cy - ay, vz = cz - az;
					double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx;
					if (!skirt) { Assert.That(nz, Is.GreaterThan(0), "every terrain triangle is a surface triangle and faces up"); ++ground; continue; }
					// A wall: vertical, with the normal pointing away from the tile's centre, out of the region.
					Assert.That(Math.Abs(nz), Is.LessThan(1e-9), "a skirt triangle is vertical");
					double mx = (ax + bx + cx) / 3 - 128, my = (ay + by + cy) / 3 - 128;
					Assert.That(nx * mx + ny * my, Is.GreaterThan(0), "a skirt wall faces outward");
					++walls;
				}
			}
			foreach (var list in glb.Primitives) Triangles(glb.Positions, list, false);
			Triangles(glb.SkirtPositions, glb.SkirtIndices, true);
			Assert.That(ground, Is.GreaterThan(0)); Assert.That(walls, Is.GreaterThan(0));
			using var document = JsonDocument.Parse(JsonOf(bytes));
			var materials = document.RootElement.GetProperty("materials");
			Assert.That(materials.GetArrayLength(), Is.EqualTo(3), "terrain, water and skirts");
			Assert.That(materials[0].GetProperty("doubleSided").GetBoolean(), Is.False, "the terrain is culled from behind");
			Assert.That(materials[1].GetProperty("doubleSided").GetBoolean(), Is.True, "the water quad is seen from below too");
			Assert.That(materials[2].GetProperty("doubleSided").GetBoolean(), Is.False, "the skirts are culled from behind, like the terrain");
			Assert.That(materials[2].GetProperty("pbrMetallicRoughness").GetProperty("baseColorTexture").GetProperty("index").GetInt32(), Is.Zero, "a skirt shows the terrain's own texture");
			Assert.That(materials[2].GetProperty("extensions").TryGetProperty("KHR_materials_unlit", out _), Is.True);
			var primitives = document.RootElement.GetProperty("meshes")[0].GetProperty("primitives");
			var skirtAttributes = primitives[primitives.GetArrayLength() - 1].GetProperty("attributes");
			Assert.That(skirtAttributes.TryGetProperty(Glb.SkirtAttribute, out _), Is.True);
			Assert.That(skirtAttributes.TryGetProperty("TEXCOORD_0", out _), Is.True, "the drape coordinate of the edge");
			Assert.That(skirtAttributes.TryGetProperty("COLOR_0", out _), Is.False, "no baked colour: the page draws the skirt");
		}

		[Test]
		public void SkirtsCarryTheEdgesDrapeCoordinateAndTheirDepthBelowTheirTop() {
			// A plateau 40 m high with a flat top: every wall is 40 m.
			var mesh = TileMesh.ForRegion(Fixtures.Terrain((_, _) => 40, 21), 64, 64);
			var columns = Columns(mesh);
			Assert.That(columns, Is.Not.Empty);
			Assert.That(columns.Count, Is.LessThan(4 * 256 / 8), "a column per surface vertex on the edge: no 8 m columns of baked colour any more");
			foreach (var column in columns) {
				var (u, v) = (TileMesh.DrapeCoordinate(column[0].East, 64), 1 - TileMesh.DrapeCoordinate(column[0].North, 64));
				Assert.That(column[0].U, Is.EqualTo(u).Within(1e-12));
				Assert.That(column[0].V, Is.EqualTo(v).Within(1e-12));
				Assert.That(column[0].Depth, Is.Zero);
				Assert.That(column[1].Depth, Is.EqualTo(40).Within(1e-12));
			}
			// The depth is linear on the wall, so a point halfway down a quad is halfway in depth: check one triangle's corners against height.
			foreach (var vertex in mesh.SkirtVertices) Assert.That(vertex.Depth, Is.EqualTo(40 - vertex.Up).Within(1e-12));
		}

		[Test]
		public void ASkirtDepthIsMeasuredFromItsOwnColumnsTopWhereTheEdgeSlopes() {
			var mesh = TileMesh.ForRegion(Fixtures.Terrain((x, _) => 25 + 0.1 * x, 21), 16, 16);
			foreach (var column in Columns(mesh)) {
				Assert.That(column[0].Depth, Is.Zero);
				Assert.That(column[1].Depth, Is.EqualTo(column[0].Up).Within(1e-9), "the floor is 0 m, so the depth of the foot is the column's own height");
			}
			Assert.That(Columns(mesh).Select(c => c[1].Depth).Distinct().Count(), Is.GreaterThan(1), "depths differ along a sloping edge");
		}

		[Test]
		public void TheTerrainPrimitiveHoldsNoWallsAndTheSkirtPrimitiveRoundTrips() {
			using var drape = Picture(SKColors.Green);
			var terrain = Fixtures.Terrain((x, y) => 25 + 0.01 * x + 0.02 * y, 21);
			var mesh = TileMesh.ForRegion(terrain, 64, 64);
			foreach (int i in mesh.Terrain.Distinct()) Assert.That(mesh.Vertices[i].Up, Is.GreaterThan(24.9), "the terrain primitive's vertices are the surface only");
			var png = drape.Encode(SKEncodedImageFormat.Png, 100).ToArray();
			var bytes = Glb.Write(mesh, png);
			Assert.That(Glb.Write(mesh, png), Is.EqualTo(bytes), "deterministic bytes");
			var glb = Glb.Read(bytes);
			Assert.That(glb.VertexCount, Is.EqualTo(mesh.Vertices.Count), "the terrain's vertex list holds no skirt vertex");
			Assert.That(glb.SkirtPositions.Length, Is.EqualTo(mesh.SkirtVertices.Count * 3));
			Assert.That(glb.SkirtTexCoords.Length, Is.EqualTo(mesh.SkirtVertices.Count * 2));
			Assert.That(glb.SkirtDepths, Is.EqualTo(mesh.SkirtVertices.Select(v => (float)v.Depth).ToArray()));
			Assert.That(glb.SkirtTexCoords[0], Is.EqualTo((float)mesh.SkirtVertices[0].U));
			Assert.That(glb.SkirtTexCoords[1], Is.EqualTo((float)mesh.SkirtVertices[0].V));
		}

		private static byte[] JsonOf(byte[] glb) => glb.AsSpan(20, (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(glb.AsSpan(12))).ToArray();

		[Test]
		public void ParentsFollowTheSameFloorAndSeamsStayClosed() {
			void Commit(string folder, Func<int, int, double> west, Func<int, int, double> east, double water = 21) {
				var output = new RegionTilesetOutput(folder, 2, 16);
				using (var a = Picture(SKColors.Green)) output.StageRegion(1000, 1000, Fixtures.Terrain(west, water), a, CancellationToken.None);
				using (var b = Picture(SKColors.Brown)) output.StageRegion(1001, 1000, Fixtures.Terrain(east, water), b, CancellationToken.None);
				output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			}
			double LowestOf(string folder, int zoom) {
				return IndexNames(Path.Combine(folder, Tileset.FolderName, Tileset.IndexName)).Where(n => Tileset.ParseName(n)?.Zoom == zoom).Min(name => {
					var glb = Glb.Read(File.ReadAllBytes(Path.Combine(folder, Tileset.FolderName, name)));
					// The skirts' bottoms are in their own primitive (ADR 0074).
					return Math.Min(Enumerable.Range(0, glb.VertexCount).Min(i => glb.Point(i).Up), Enumerable.Range(0, glb.SkirtPositions.Length / 3).Min(i => (double)glb.SkirtPositions[i * 3 + 1]));
				});
			}
			string positive = Directory.CreateTempSubdirectory("anax-floor-a-").FullName, dipping = Directory.CreateTempSubdirectory("anax-floor-b-").FullName;
			try {
				Commit(positive, (x, _) => 25 + 0.01 * x, (_, _) => 30);
				Assert.That(LowestOf(positive, 1), Is.EqualTo(0).Within(1e-12));
				Assert.That(LowestOf(positive, 2), Is.EqualTo(0).Within(1e-12), "the parent hangs to the same floor");
				// The parent's skirts hang from the edge of its composed drape: drape coordinates inside the picture, depths from 0 at the top (ADR 0075).
				var parentName = IndexNames(Path.Combine(positive, Tileset.FolderName, Tileset.IndexName)).First(n => Tileset.ParseName(n)?.Zoom == 2);
				var parent = Glb.Read(File.ReadAllBytes(Path.Combine(positive, Tileset.FolderName, parentName)));
				Assert.That(parent.SkirtTexCoords, Is.All.InRange(0f, 1f));
				Assert.That(parent.SkirtDepths.Min(), Is.Zero);
				Assert.That(parent.SkirtDepths.Max(), Is.GreaterThan(1));
				Commit(dipping, (x, _) => -3 + 0.01 * x, (_, _) => 30, -10); // water below the ground: the parent's surface is the terrain itself
				Assert.That(LowestOf(dipping, 2), Is.EqualTo(-4).Within(1e-9), "a parent over a region below 0 follows that region's edge terrain, one metre lower");
			}
			finally { Directory.Delete(positive, true); Directory.Delete(dipping, true); }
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
