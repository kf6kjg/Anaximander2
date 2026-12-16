using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Tiles3D;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0058, the terrain-and-water 3D tileset: RTIN simplification, the region mesh's frame and bounds, the glTF binary parsed back, the
	/// content names, the parent-last write order, cleanup limited to our names (never operator files, links, directories or special files) and
	/// to files unreferenced for longer than the retention period,
	/// cancellation keeping the old tree, the operator's folder or index left alone, and the drape drawn by the tile renderer without prims or haze.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class Tiles3DTests {
		private DirectoryInfo _folder;
		private string Folder3D => Path.Combine(_folder.FullName, Tileset.FolderName);
		private string Index => Path.Combine(Folder3D, Tileset.IndexName);

		[SetUp] public void Create() => _folder = Directory.CreateTempSubdirectory("anax-tiles3d-");
		[TearDown] public void Delete() => _folder?.Delete(true);

		[DllImport("libc", SetLastError = true)] private static extern int mkfifo(string path, uint mode);

		private static double Hill(int x, int y) => 20 + 15 * Math.Exp(-((x - 128) * (x - 128) + (y - 100) * (y - 100)) / 1800.0) + 0.01 * x;

		private static SKBitmap Drape(SKColor color, int size = 16) {
			var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
			bitmap.Erase(color);
			return bitmap;
		}

		private static void Stage(RegionTilesetOutput output, int x, int y, Terrain terrain, SKColor color) {
			using var drape = Drape(color);
			output.StageRegion(x, y, terrain, drape, CancellationToken.None);
		}

		/// <summary>A retention clock the test moves by hand. Retention reads only its monotonic timestamp.</summary>
		private sealed class ManualClock : TimeProvider {
			private long _ticks = TimeSpan.FromDays(1000).Ticks;
			internal DateTimeOffset Wall = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
			public override long GetTimestamp() => _ticks;
			public override DateTimeOffset GetUtcNow() => Wall;
			internal void Advance(TimeSpan by) { _ticks += by.Ticks; Wall += by; }
			/// <summary>A wall-clock step (NTP, an operator): the monotonic clock does not move.</summary>
			internal void StepWall(TimeSpan by) => Wall += by;
		}
		private static readonly TimeSpan Day = TimeSpan.FromHours(24);
		private static readonly TimeSpan Past = Day + TimeSpan.FromSeconds(1);

		private static HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();
		private string[] ContentFiles() => Directory.GetFiles(Folder3D, "*.glb").Select(Path.GetFileName).OrderBy(n => n).ToArray();
		private string[] Temporaries() => Directory.GetFiles(Folder3D, ".anax-*.tmp");

		private static List<string> IndexUris(string index) {
			var uris = new List<string>();
			using var document = JsonDocument.Parse(File.ReadAllBytes(index));
			void Visit(JsonElement tile) {
				if (tile.TryGetProperty("content", out var c)) uris.Add(c.GetProperty("uri").GetString());
				if (tile.TryGetProperty("children", out var children)) foreach (var child in children.EnumerateArray()) Visit(child);
			}
			Visit(document.RootElement.GetProperty("root"));
			return uris;
		}

		// RTIN ---------------------------------------------------------------------------------------------------------------------------------

		/// <summary>
		/// Asserts the triangles are counter-clockwise, tile the present part of the grid exactly once, and that every present sample lies within
		/// <paramref name="tolerance"/> of the triangle covering it. Returns the covered area in cells.
		/// </summary>
		private static double AssertWithinTolerance(double[] grid, List<(int A, int B, int C)> triangles, double tolerance) {
			const int n = 257;
			var covered = new int[grid.Length];
			double area = 0, worst = 0;
			foreach (var (a, b, c) in triangles) {
				int ax = a % n, ay = a / n, bx = b % n, by = b / n, cx = c % n, cy = c / n;
				double twice = (bx - ax) * (double)(cy - ay) - (by - ay) * (double)(cx - ax);
				Assert.That(twice, Is.GreaterThan(0), "counter-clockwise seen from above");
				area += twice / 2;
				for (int y = Math.Min(ay, Math.Min(by, cy)); y <= Math.Max(ay, Math.Max(by, cy)); ++y)
					for (int x = Math.Min(ax, Math.Min(bx, cx)); x <= Math.Max(ax, Math.Max(bx, cx)); ++x) {
						double wa = ((bx - x) * (double)(cy - y) - (by - y) * (double)(cx - x)) / twice;
						double wb = ((cx - x) * (double)(ay - y) - (cy - y) * (double)(ax - x)) / twice;
						double wc = 1 - wa - wb;
						if (wa < -1e-12 || wb < -1e-12 || wc < -1e-12) continue;
						Assert.That(grid[y * n + x], Is.Not.NaN, "no emitted triangle covers an empty sample");
						worst = Math.Max(worst, Math.Abs(wa * grid[a] + wb * grid[b] + wc * grid[c] - grid[y * n + x]));
						covered[y * n + x]++;
					}
			}
			Assert.That(worst, Is.LessThanOrEqualTo(tolerance + 1e-9), "every sample within the tolerance of its triangle");
			// A sample next to an empty one can belong only to triangles with an empty corner, which are not emitted; every other is covered.
			bool Surrounded(int x, int y) {
				for (int j = Math.Max(0, y - 1); j <= Math.Min(n - 1, y + 1); ++j)
					for (int i = Math.Max(0, x - 1); i <= Math.Min(n - 1, x + 1); ++i) if (double.IsNaN(grid[j * n + i])) return false;
				return true;
			}
			for (int i = 0; i < grid.Length; ++i)
				if (Surrounded(i % n, i / n)) Assert.That(covered[i], Is.GreaterThan(0), $"sample {i % n},{i / n} covered");
			return area;
		}

		private static double[] HillGrid(double scale = 1) {
			var hill = new double[TileMesh.GridSize * TileMesh.GridSize];
			for (int y = 0; y < TileMesh.GridSize; ++y)
				for (int x = 0; x < TileMesh.GridSize; ++x) hill[y * TileMesh.GridSize + x] = scale * Hill(Math.Min(x, 255), Math.Min(y, 255));
			return hill;
		}

		[Test]
		public void FlatGridIsTwoTrianglesAndEverySampleStaysWithinTheTolerance() {
			var flat = new double[TileMesh.GridSize * TileMesh.GridSize];
			Array.Fill(flat, 12.5);
			Assert.That(Rtin.Triangulate(flat, TileMesh.GridSize, 0.25), Has.Count.EqualTo(2));

			// A region tile: 0.25 m for every sample, not only at the split midpoints; the triangles tile the square exactly once.
			var hill = HillGrid();
			var triangles = Rtin.Triangulate(hill, TileMesh.GridSize, TileMesh.MaxError(1));
			Assert.That(triangles.Count, Is.LessThan(256 * 256 * 2 / 4), "a smooth hill needs far fewer triangles than the full grid");
			Assert.That(AssertWithinTolerance(hill, triangles, 0.25), Is.EqualTo(256.0 * 256.0).Within(1e-6));
			// Parents: 0.25 x 2^(z-1) m, on a rougher surface (a steeper hill plus a deterministic ripple).
			var rough = HillGrid(8);
			for (int i = 0; i < rough.Length; ++i) rough[i] += 3 * Math.Sin(i % 257 * 0.37) * Math.Cos(i / 257 * 0.23);
			foreach (int zoom in new[] { 2, 3, 5 })
				Assert.That(AssertWithinTolerance(rough, Rtin.Triangulate(rough, TileMesh.GridSize, TileMesh.MaxError(zoom)), 0.25 * (1 << (zoom - 1))),
					Is.EqualTo(256.0 * 256.0).Within(1e-6), $"zoom {zoom}");
		}

		[Test]
		public void ANonFiniteOrNegativeToleranceIsRefused() {
			var grid = HillGrid();
			foreach (double tolerance in new[] { double.PositiveInfinity, double.NaN, -0.25 })
				Assert.That(() => Rtin.Triangulate(grid, TileMesh.GridSize, tolerance), Throws.InstanceOf<ArgumentOutOfRangeException>(), $"{tolerance}");
		}

		[Test]
		public void HolesAreCutOutAndTheRestStaysWithinTheTolerance() {
			var grid = HillGrid(4);
			for (int y = 0; y < 257; ++y)
				for (int x = 0; x < 257; ++x)
					if ((x - 90) * (x - 90) + (y - 170) * (y - 170) < 2000 || (x * 7919 + y * 104729) % 97 == 0) grid[y * 257 + x] = double.NaN;
			AssertWithinTolerance(grid, Rtin.Triangulate(grid, TileMesh.GridSize, 0.25), 0.25);
		}

		[Test]
		public void EmptySamplesAreLeftOutExactlyUpToTheirBoundary() {
			var grid = new double[TileMesh.GridSize * TileMesh.GridSize];
			// Only the south-west quadrant (x, y <= 128) has content.
			for (int y = 0; y < 257; ++y) for (int x = 0; x < 257; ++x) grid[y * 257 + x] = x <= 128 && y <= 128 ? 5 : double.NaN;
			var triangles = Rtin.Triangulate(grid, TileMesh.GridSize, 1);
			double area = triangles.Sum(t => {
				int ax = t.A % 257, ay = t.A / 257, bx = t.B % 257, by = t.B / 257, cx = t.C % 257, cy = t.C / 257;
				return ((bx - ax) * (double)(cy - ay) - (by - ay) * (double)(cx - ax)) / 2;
			});
			Assert.That(area, Is.EqualTo(128.0 * 128.0).Within(1e-9));
			Assert.That(triangles.SelectMany(t => new[] { t.A, t.B, t.C }).All(i => i % 257 <= 128 && i / 257 <= 128), Is.True);
		}

		// Mesh and glTF ------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void RegionMeshCoversTheRegionInItsOwnFrameWithSkirtsAndWater() {
			var terrain = Fixtures.Terrain(Hill, water: 21.5);
			var mesh = TileMesh.ForRegion(terrain, 512, 512);
			Assert.That(mesh.Size, Is.EqualTo(256));
			Assert.That(mesh.Vertices.All(v => v.East >= 0 && v.East <= 256 && v.North >= 0 && v.North <= 256), Is.True);
			Assert.That(mesh.Vertices.Max(v => v.East), Is.EqualTo(256));
			Assert.That(mesh.Vertices.Max(v => v.North), Is.EqualTo(256));
			double lowest = Enumerable.Range(0, 256).SelectMany(x => Enumerable.Range(0, 256).Select(y => Hill(x, y))).Min();
			double highest = Enumerable.Range(0, 256).SelectMany(x => Enumerable.Range(0, 256).Select(y => Hill(x, y))).Max();
			var (min, max) = mesh.HeightRange();
			Assert.That(min, Is.EqualTo(TileMesh.SkirtBottom(lowest)).Within(1e-12), "the hill stands above 1 m, so every skirt hangs to 0");
			Assert.That(max, Is.LessThanOrEqualTo(highest).And.GreaterThan(highest - 0.5), "the summit within the simplification's error");
			// The terrain's own heights reach the mesh as doubles: every surface vertex is a sample.
			foreach (var v in mesh.Vertices.Where(v => v.Up > min + 1e-9 && mesh.Water.All(i => mesh.Vertices[i] != v)))
				Assert.That(v.Up, Is.EqualTo(Hill(Math.Min((int)v.East, 255), Math.Min((int)v.North, 255))));
			Assert.That(mesh.Water, Has.Count.EqualTo(6));
			Assert.That(mesh.Water.Select(i => mesh.Vertices[i].Up).Distinct(), Is.EqualTo(new[] { 21.5 }));
			// Drape coordinates: the centre of the pixel the renderer draws each sample at, sample s at column s * (W-1) / 255,
			// row 0 north. Sample 0 is pixel 0's centre and samples 255 and 256 are the last pixel's centre.
			foreach (var v in mesh.Vertices) {
				Assert.That(v.U, Is.EqualTo((Math.Min(v.East, 255) * 511 / 255 + 0.5) / 512).Within(1e-12));
				Assert.That(v.V, Is.EqualTo(1 - (Math.Min(v.North, 255) * 511 / 255 + 0.5) / 512).Within(1e-12));
			}
			Assert.That(TileMesh.DrapeCoordinate(0, 512), Is.EqualTo(0.5 / 512));
			Assert.That(TileMesh.DrapeCoordinate(256, 512), Is.EqualTo(511.5 / 512));
			Assert.That(TileMesh.DrapeCoordinate(255, 256), Is.EqualTo(255.5 / 256), "at 256 px sample s is exactly pixel s");
		}

		[Test]
		public void GlbParsesBackWithGltfAxesUnlitMaterialAndTheDrape() {
			var terrain = Fixtures.Terrain(Hill, water: 21.5);
			var mesh = TileMesh.ForRegion(terrain, 16, 16);
			using var drape = Drape(new SKColor(10, 120, 30));
			using var image = SKImage.FromBitmap(drape);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
			byte[] png = encoded.ToArray();
			byte[] glb = Glb.Write(mesh, png);
			Assert.That(Glb.Write(mesh, png), Is.EqualTo(glb), "deterministic bytes");
			Assert.That(BitConverter.ToUInt32(glb, 0), Is.EqualTo(0x46546C67u));
			Assert.That(BitConverter.ToUInt32(glb, 8), Is.EqualTo((uint)glb.Length));
			var back = Glb.Read(glb);
			Assert.That(back.Unlit, Is.True);
			Assert.That(back.Image, Is.EqualTo(png));
			Assert.That(back.VertexCount, Is.EqualTo(mesh.Vertices.Count));
			Assert.That(back.Primitives.Select(p => p.Length), Is.EqualTo(new[] { mesh.Terrain.Count, mesh.Water.Count }));
			for (int i = 0; i < mesh.Vertices.Count; ++i) {
				var v = mesh.Vertices[i];
				// glTF y up and z south; 3D Tiles turns that into its z up.
				Assert.That(back.Positions[i * 3], Is.EqualTo((float)v.East));
				Assert.That(back.Positions[i * 3 + 1], Is.EqualTo((float)v.Up));
				Assert.That(back.Positions[i * 3 + 2], Is.EqualTo((float)-v.North));
				Assert.That(back.TexCoords[i * 2], Is.EqualTo((float)v.U));
				Assert.That(back.TexCoords[i * 2 + 1], Is.EqualTo((float)v.V));
			}
			using var json = JsonDocument.Parse(glb.AsMemory(20, BitConverter.ToInt32(glb, 12)));
			Assert.That(json.RootElement.GetProperty("extensionsUsed")[0].GetString(), Is.EqualTo("KHR_materials_unlit"));
			Assert.That(json.RootElement.GetProperty("images")[0].GetProperty("mimeType").GetString(), Is.EqualTo("image/png"));
			var truncated = glb[..^4];
			Assert.Throws<InvalidDataException>(() => Glb.Read(truncated));
			var bad = (byte[])glb.Clone(); bad[0] ^= 1;
			Assert.Throws<InvalidDataException>(() => Glb.Read(bad));
		}

		// Names --------------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void ContentNamesAreContentAddressedAndNeverOperatorOr2DNames() {
			var key = new NodeKey(3, 1000, 1004);
			string name = Tileset.NameFor(key, new byte[] { 1, 2, 3 });
			Assert.That(name, Does.Match(@"^3-1000-1004-[0-9a-f]{16}\.glb$"));
			Assert.That(Tileset.ParseName(name), Is.EqualTo(key));
			Assert.That(Tileset.NameFor(key, new byte[] { 1, 2, 4 }), Is.Not.EqualTo(name));
			foreach (string other in new[] {
				"3-1001-1004-0123456789abcdef.glb", // not aligned to zoom 3
				"1-01-2-0123456789abcdef.glb", "0-1-2-0123456789abcdef.glb", "25-0-0-0123456789abcdef.glb",
				"1-1-2-0123456789ABCDEF.glb", "1-1-2-0123456789abcde.glb", "1-1-2-0123456789abcdef.glb.tmp", "1-1-2-0123456789abcdef.GLB",
				"tileset.json", ".anax-0123.tmp", "map-1-1-2-objects.jpg", "map-1-1-2-objects.png", "../1-1-2-0123456789abcdef.glb",
				"1-1-2-0123456789abcdef.glb\n", "1-99999999999-2-0123456789abcdef.glb" })
				Assert.That(Tileset.ParseName(other), Is.Null, other);
		}

		// Output: order, ancestors, cleanup ----------------------------------------------------------------------------------------------------

		[Test]
		public void CommitWritesRegionsAndAncestorsAndTheIndexLast() {
			var output = new RegionTilesetOutput(_folder.FullName, 3, 16);
			Stage(output, 1000, 1000, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Stage(output, 1001, 1000, Fixtures.Terrain((_, _) => 30, 21), SKColors.Brown);
			Assert.That(File.Exists(Index), Is.False, "staging publishes nothing");
			bool checkedOrder = false;
			output.BeforeIndexReplaced = nodes => {
				// Every file the new index will name is already complete on disk, and the index has not been replaced yet.
				foreach (var entry in nodes.Values) Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(Folder3D, entry.Name))), Is.EqualTo(Tileset.HashOf(entry.Name)));
				Assert.That(File.Exists(Index), Is.False);
				checkedOrder = true;
			};
			var result = output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			Assert.That(checkedOrder, Is.True);
			Assert.That(result.Nodes, Is.EqualTo(4), "two regions, one zoom-2 and one zoom-3 ancestor");
			var uris = IndexUris(Index);
			Assert.That(uris.OrderBy(u => u), Is.EqualTo(ContentFiles()));
			Assert.That(uris.Select(u => Tileset.ParseName(u).Value).OrderBy(k => k), Is.EqualTo(new[] {
				new NodeKey(1, 1000, 1000), new NodeKey(1, 1001, 1000), new NodeKey(2, 1000, 1000), new NodeKey(3, 1000, 1000) }));
			using var document = JsonDocument.Parse(File.ReadAllBytes(Index));
			var root = document.RootElement.GetProperty("root");
			Assert.That(document.RootElement.GetProperty("asset").GetProperty("version").GetString(), Is.EqualTo("1.1"));
			Assert.That(root.GetProperty("transform").EnumerateArray().Select(v => v.GetDouble()), Is.EqualTo(new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 }));
			Assert.That(root.TryGetProperty("content", out _), Is.False);
			// Zoom 3 at grid metres (256000, 256000); zoom 2 at the same corner (no offset); the east region 256 m further.
			var z3 = root.GetProperty("children")[0];
			Assert.That(z3.GetProperty("transform")[12].GetDouble(), Is.EqualTo(256000));
			Assert.That(z3.GetProperty("transform")[13].GetDouble(), Is.EqualTo(256000));
			var z2 = z3.GetProperty("children")[0];
			Assert.That(z2.GetProperty("transform")[12].GetDouble(), Is.EqualTo(0));
			var east = z2.GetProperty("children")[1];
			Assert.That(east.GetProperty("transform")[12].GetDouble(), Is.EqualTo(256));
			Assert.That(east.GetProperty("geometricError").GetDouble(), Is.EqualTo(0));
			var box = east.GetProperty("boundingVolume").GetProperty("box").EnumerateArray().Select(v => v.GetDouble()).ToArray();
			// The square: no structure reaches past it, and nothing is grown by a constant.
			Assert.That(box[0], Is.EqualTo(128)); Assert.That(box[3], Is.EqualTo(128)); Assert.That(box[7], Is.EqualTo(128));
			Assert.That(box[2] - box[11], Is.EqualTo(TileMesh.SkirtFloor).Within(1e-9), "the box's bottom is the common skirt floor (ADR 0070), below the water quad at 21 m");
			Assert.That(box[2] + box[11], Is.EqualTo(30).Within(1e-9));
			// The parent reads its children back: its surface spans both regions and its drape has both colours in the southern half.
			var parent = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, uris.Single(u => u.StartsWith("2-")))));
			Assert.That(Enumerable.Range(0, parent.VertexCount).Max(i => parent.Point(i).East), Is.EqualTo(512));
			Assert.That(Enumerable.Range(0, parent.VertexCount).Where(i => parent.Point(i).Up > 0).Max(i => parent.Point(i).North), Is.EqualTo(256));
			using var parentDrape = SKBitmap.Decode(parent.Image);
			// The drapes are JPEG q85 (ADR 0067), so flat colours come back within a few levels (largest measured: 4 levels, in the blue of Green).
			void Near(SKColor actual, SKColor expected) {
				Assert.That(Math.Abs(actual.Red - expected.Red), Is.LessThanOrEqualTo(6), actual.ToString());
				Assert.That(Math.Abs(actual.Green - expected.Green), Is.LessThanOrEqualTo(6), actual.ToString());
				Assert.That(Math.Abs(actual.Blue - expected.Blue), Is.LessThanOrEqualTo(6), actual.ToString());
			}
			Near(parentDrape.GetPixel(4, 12), SKColors.Green);
			Near(parentDrape.GetPixel(12, 12), SKColors.Brown);
			// The empty northern quadrants carry the southern edge upward, never black.
			Near(parentDrape.GetPixel(4, 2), SKColors.Green);
			Near(parentDrape.GetPixel(12, 2), SKColors.Brown);
			Assert.That(Temporaries(), Is.Empty);
		}

		[Test]
		public void UnchangedContentKeepsItsNamesAndSupersededFilesGoOnlyAfterRetention() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock);
			var terrain = Fixtures.Terrain(Hill, 21);
			Stage(output, 10, 10, terrain, SKColors.Green);
			output.Commit(Set((10, 10)), true, true, null, CancellationToken.None);
			var first = ContentFiles();
			// The same content again: nothing new, nothing removed.
			output.BeginUpdate();
			Stage(output, 10, 10, terrain, SKColors.Green);
			var same = output.Commit(Set((10, 10)), true, false, null, CancellationToken.None);
			Assert.That(ContentFiles(), Is.EqualTo(first));
			Assert.That(same.Composed, Is.Zero, "no child changed, so no ancestor is recomposed");
			// New content: new names; the old ones stay for readers of the previous index...
			output.BeginUpdate();
			Stage(output, 10, 10, terrain, SKColors.Blue);
			output.Commit(Set((10, 10)), true, false, null, CancellationToken.None);
			var second = IndexUris(Index);
			Assert.That(second.Intersect(first), Is.Empty);
			Assert.That(ContentFiles(), Is.EqualTo(first.Concat(second).OrderBy(n => n)));
			// ...through every commit inside the retention period...
			clock.Advance(Day);
			output.BeginUpdate();
			var held = output.Commit(Set((10, 10)), true, false, null, CancellationToken.None);
			Assert.That(held.Removed, Is.Zero);
			Assert.That(held.Retained, Is.EqualTo(first.Length));
			Assert.That(ContentFiles(), Is.EqualTo(first.Concat(second).OrderBy(n => n)));
			// ...and the first commit after it removes them; what the index names is never removed, however old.
			clock.Advance(TimeSpan.FromSeconds(1));
			output.BeginUpdate();
			var third = output.Commit(Set((10, 10)), true, false, null, CancellationToken.None);
			Assert.That(third.Removed, Is.EqualTo(first.Length));
			Assert.That(ContentFiles(), Is.EqualTo(second.OrderBy(n => n)));
			clock.Advance(TimeSpan.FromDays(400));
			output.BeginUpdate();
			Assert.That(output.Commit(Set((10, 10)), true, false, null, CancellationToken.None).Removed, Is.Zero);
			Assert.That(ContentFiles(), Is.EqualTo(second.OrderBy(n => n)));
		}

		[Test]
		public void ContentNamedAgainLeavesRetentionAndASecondSupersessionRestartsItsClock() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			var terrain = Fixtures.Terrain(Hill, 21);
			Stage(output, 0, 0, terrain, SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			string green = output.Current[new NodeKey(1, 0, 0)].Name;
			output.BeginUpdate();
			Stage(output, 0, 0, terrain, SKColors.Blue);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			// Green comes back after 20 h, then is superseded again: its clock starts from the second supersession.
			clock.Advance(TimeSpan.FromHours(20));
			output.BeginUpdate();
			Stage(output, 0, 0, terrain, SKColors.Green);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(output.Current[new NodeKey(1, 0, 0)].Name, Is.EqualTo(green));
			output.BeginUpdate();
			Stage(output, 0, 0, terrain, SKColors.Blue);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			clock.Advance(TimeSpan.FromHours(20));
			output.BeginUpdate();
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(Path.Combine(Folder3D, green)), Is.True, "40 h after the first supersession, 20 h after the second");
			clock.Advance(TimeSpan.FromHours(5));
			output.BeginUpdate();
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(Path.Combine(Folder3D, green)), Is.False);
		}

		[Test]
		public void ARestartRestartsTheRetentionClock() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			var terrain = Fixtures.Terrain(Hill, 21);
			Stage(output, 0, 0, terrain, SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			string green = output.Current[new NodeKey(1, 0, 0)].Name;
			output.BeginUpdate();
			Stage(output, 0, 0, terrain, SKColors.Blue);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			// 23 h later the process restarts; its clock for green starts now, so 2 h later (25 h after the supersession) green stays.
			clock.Advance(TimeSpan.FromHours(23));
			var restarted = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			clock.Advance(TimeSpan.FromHours(2));
			var early = restarted.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			Assert.That(early.Removed, Is.Zero);
			Assert.That(File.Exists(Path.Combine(Folder3D, green)), Is.True, "nothing goes sooner than the retention period after a start");
			clock.Advance(Day - TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1));
			restarted.BeginUpdate();
			Assert.That(restarted.Commit(Set((0, 0)), true, false, null, CancellationToken.None).Removed, Is.EqualTo(1));
			Assert.That(File.Exists(Path.Combine(Folder3D, green)), Is.False);
			Assert.That(IndexUris(Index).All(u => File.Exists(Path.Combine(Folder3D, u))), Is.True);
		}

		[Test]
		public void AWallClockStepNeverRemovesAFileEarly() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			var terrain = Fixtures.Terrain(Hill, 21);
			Stage(output, 0, 0, terrain, SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			string green = output.Current[new NodeKey(1, 0, 0)].Name;
			output.BeginUpdate();
			Stage(output, 0, 0, terrain, SKColors.Blue);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			// The wall clock jumps far past the retention period; the monotonic clock does not (A3-N1).
			clock.StepWall(TimeSpan.FromDays(400));
			output.BeginUpdate();
			Assert.That(output.Commit(Set((0, 0)), true, false, null, CancellationToken.None).Removed, Is.Zero);
			Assert.That(File.Exists(Path.Combine(Folder3D, green)), Is.True);
		}

		[Test]
		public void AParentNameTakenByTheOperatorIsLeftAloneAndDropped() {
			foreach (string kind in new[] { "directory", "link" }) {
				string maps = Path.Combine(_folder.FullName, kind), folder = Path.Combine(maps, Tileset.FolderName);
				var output = new RegionTilesetOutput(maps, 3, 16);
				using (var green = Drape(SKColors.Green)) output.StageRegion(0, 0, Fixtures.Terrain(Hill, 21), green, CancellationToken.None);
				using (var blue = Drape(SKColors.Blue)) output.StageRegion(2, 0, Fixtures.Terrain(Hill, 21), blue, CancellationToken.None);
				output.Commit(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None);
				// The operator replaces the published zoom-2 parent at 2,0 with a directory or a link of the same name.
				string taken = Path.Combine(folder, output.Current[new NodeKey(2, 2, 0)].Name);
				string target = Path.Combine(maps, "operator.glb");
				File.WriteAllText(target, "operator");
				File.Delete(taken);
				if (kind == "directory") Directory.CreateDirectory(taken); else File.CreateSymbolicLink(taken, target);
				// A sibling region changes, so the zoom-3 node is recomposed and reads that parent: the commit succeeds, the
				// operator's entry is left as it is, and the subtree under it is dropped rather than rebuilt over it.
				output.BeginUpdate();
				using (var red = Drape(SKColors.Red)) output.StageRegion(0, 0, Fixtures.Terrain(Hill, 21), red, CancellationToken.None);
				var result = output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None);
				Assert.That(result.Failed, Is.False, kind);
				if (kind == "directory") Assert.That(Directory.Exists(taken), Is.True);
				else Assert.That(new FileInfo(taken).LinkTarget, Is.EqualTo(target));
				Assert.That(File.ReadAllText(target), Is.EqualTo("operator"));
				Assert.That(output.Current.ContainsKey(new NodeKey(2, 2, 0)), Is.False, kind);
				Assert.That(output.Current.ContainsKey(new NodeKey(1, 0, 0)), Is.True, kind);
				var uris = IndexUris(Path.Combine(folder, Tileset.IndexName));
				Assert.That(output.Current.Values.Select(e => e.Name).OrderBy(n => n), Is.EqualTo(uris.OrderBy(n => n)), kind);
				Assert.That(uris.All(u => new FileInfo(Path.Combine(folder, u)) is { Exists: true, LinkTarget: null }), Is.True, kind);
			}
		}

		[Test]
		public void CleanupNeverTouchesOperatorFilesLinksDirectoriesOrSpecialFiles() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			Stage(output, 3, 4, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((3, 4)), true, true, null, CancellationToken.None);
			string target = Path.Combine(_folder.FullName, "operator-target.glb");
			File.WriteAllText(target, "operator");
			var operatorNames = new Dictionary<string, Action<string>> {
				["notes.txt"] = p => File.WriteAllText(p, "operator"),
				["1-5-5-0123456789abcdef.glb.bak"] = p => File.WriteAllText(p, "operator"),
				["1-6-6-0123456789abcdef.glb"] = p => File.CreateSymbolicLink(p, target),
				["1-7-7-0123456789abcdef.glb"] = p => Directory.CreateDirectory(p),
				["1-8-8-0123456789abcdef.glb"] = p => File.WriteAllBytes(p, Array.Empty<byte>()),
				["1-9-9-0123456789abcdef.glb"] = p => Assert.That(mkfifo(p, Convert.ToUInt32("644", 8)), Is.Zero),
			};
			foreach (var (name, make) in operatorNames) make(Path.Combine(Folder3D, name));
			// Our pattern outside 3d/ is not ours either.
			string outside = Path.Combine(_folder.FullName, "1-3-4-0123456789abcdef.glb");
			File.WriteAllText(outside, "operator");
			// A stray file of ours (regular, our name, unreferenced) is the only thing removed, and only once it has been unreferenced past
			// retention: the first pass starts its clock. Age never makes a link, directory, special file or other name ours.
			string stray = Path.Combine(Folder3D, "1-2-2-0123456789abcdef.glb");
			File.WriteAllText(stray, "stray");
			output.BeginUpdate();
			Assert.That(output.Commit(Set((3, 4)), true, false, null, CancellationToken.None).Removed, Is.Zero);
			Assert.That(File.Exists(stray), Is.True);
			clock.Advance(TimeSpan.FromDays(400));
			output.BeginUpdate();
			var result = output.Commit(Set((3, 4)), true, false, null, CancellationToken.None);
			Assert.That(result.Removed, Is.EqualTo(1));
			Assert.That(File.Exists(stray), Is.False);
			foreach (string name in operatorNames.Keys) {
				string path = Path.Combine(Folder3D, name);
				Assert.That(File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null, Is.True, name);
			}
			Assert.That(new FileInfo(Path.Combine(Folder3D, "1-6-6-0123456789abcdef.glb")).LinkTarget, Is.EqualTo(target));
			Assert.That(File.ReadAllText(target), Is.EqualTo("operator"));
			Assert.That(File.ReadAllText(outside), Is.EqualTo("operator"));
		}

		[Test]
		public void RemovedRegionsLeaveOnlyWithAnAuthoritativeSnapshot() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Stage(output, 1, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			output.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			var before = ContentFiles();
			// Not authoritative: region (1,0) is missing from the members, but nothing is dropped or deleted.
			output.BeginUpdate();
			var held = output.Commit(Set((0, 0)), false, false, null, CancellationToken.None);
			Assert.That(held.Removed, Is.Zero);
			Assert.That(IndexUris(Index).Select(u => Tileset.ParseName(u).Value), Does.Contain(new NodeKey(1, 1, 0)));
			Assert.That(ContentFiles(), Is.EqualTo(before));
			// Authoritative: it leaves the index; the ancestor is recomposed; the lease is taken for the removals.
			int leases = 0;
			output.BeginUpdate();
			output.Commit(Set((0, 0)), true, false, () => { leases++; return null; }, CancellationToken.None);
			Assert.That(leases, Is.EqualTo(1));
			Assert.That(IndexUris(Index).Select(u => Tileset.ParseName(u).Value), Does.Not.Contain(new NodeKey(1, 1, 0)));
		}

		[Test]
		public void CancellationKeepsTheOldTreeAndLeavesNoTemporaryFile() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			byte[] published = File.ReadAllBytes(Index);
			var files = ContentFiles();
			// Cancelled after the new tiles are written, just before the index would be replaced.
			using var cancel = new CancellationTokenSource();
			output.BeginUpdate();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Red);
			output.BeforeIndexReplaced = _ => cancel.Cancel();
			Assert.That(() => output.Commit(Set((0, 0)), true, false, null, cancel.Token), Throws.InstanceOf<OperationCanceledException>());
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
			Assert.That(output.Current.Values.Select(e => e.Name).OrderBy(n => n), Is.EqualTo(files));
			Assert.That(files.All(f => File.Exists(Path.Combine(Folder3D, f))), Is.True, "nothing the published index names was removed");
			Assert.That(Temporaries(), Is.Empty);
			// A cancelled render stages nothing; a fresh update converges and the unpublished tiles are cleaned up later.
			output.BeforeIndexReplaced = null;
			output.BeginUpdate();
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			using (var drape = Drape(SKColors.Yellow))
				Assert.That(() => output.StageRegion(0, 0, Fixtures.Terrain(Hill, 21), drape, cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published), "the cancelled update's staging was forgotten");
			clock.Advance(Past);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(ContentFiles(), Is.EqualTo(files), "the orphans of the cancelled update are ours and are removed");
		}

		[Test]
		public void TheOperatorsFolderOrIndexIsLeftAlone() {
			string elsewhere = Path.Combine(_folder.FullName, "elsewhere");
			Directory.CreateDirectory(elsewhere);
			Directory.CreateSymbolicLink(Folder3D, elsewhere);
			var linked = new RegionTilesetOutput(_folder.FullName, 1, 16);
			Stage(linked, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Assert.That(linked.Commit(Set((0, 0)), true, true, null, CancellationToken.None).Skipped, Is.True);
			Assert.That(Directory.GetFileSystemEntries(elsewhere), Is.Empty);
			Directory.Delete(Folder3D);

			Directory.CreateDirectory(Folder3D);
			string target = Path.Combine(_folder.FullName, "operator.json");
			File.WriteAllText(target, "{}");
			File.CreateSymbolicLink(Index, target);
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Assert.That(output.Commit(Set((0, 0)), true, true, null, CancellationToken.None).Skipped, Is.True);
			Assert.That(new FileInfo(Index).LinkTarget, Is.EqualTo(target));
			Assert.That(File.ReadAllText(target), Is.EqualTo("{}"));
			Assert.That(ContentFiles(), Is.Empty);
		}

		[Test]
		public void ARestartReadsThePublishedIndexAndAnUnreadableChildIsLeftOut() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Stage(output, 1, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			output.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			var restarted = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Assert.That(restarted.Current.Keys.OrderBy(k => k), Is.EqualTo(output.Current.Keys.OrderBy(k => k)));
			Assert.That(restarted.Current.Values.Select(e => e.Name).OrderBy(n => n), Is.EqualTo(output.Current.Values.Select(e => e.Name).OrderBy(n => n)));
			// A damaged region file: the restart's full rebuild leaves it out rather than publishing a broken tree.
			string damaged = Path.Combine(Folder3D, restarted.Current[new NodeKey(1, 1, 0)].Name);
			File.WriteAllText(damaged, "damaged");
			var result = restarted.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			Assert.That(restarted.Current.ContainsKey(new NodeKey(1, 1, 0)), Is.False);
			Assert.That(IndexUris(Index).All(u => File.Exists(Path.Combine(Folder3D, u))), Is.True);
			Assert.That(result.Nodes, Is.EqualTo(2));
		}

		// Review fixes F2 to F6 and F9 ----------------------------------------------------------------------------------------------------------

		private static Func<CancellationToken, Task<(DirectBitmap, Terrain)>> Render(SKColor color, Action<CancellationToken> before = null) => ct => {
			before?.Invoke(ct);
			var bitmap = new DirectBitmap(16, 16);
			bitmap.Bitmap.Erase(color);
			return Task.FromResult((bitmap, Fixtures.Terrain(Hill, 21)));
		};

		[Test]
		public async Task AFailedDrapeIsAWarningAndKeepsThePublishedTileButCancellationPropagates() {
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16);
			Assert.That(await output.StageRegionAsync(0, 0, "r", Render(SKColors.Green), CancellationToken.None), Is.True);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			byte[] published = File.ReadAllBytes(Index);
			// A database read failure, the drape's own deadline (a cancellation the caller did not ask for) and a file error are all isolated.
			output.BeginUpdate();
			Assert.That(await output.StageRegionAsync(0, 0, "r", Render(SKColors.Red, _ => throw new InvalidOperationException("read failed")), CancellationToken.None), Is.False);
			Assert.That(await output.StageRegionAsync(0, 0, "r", Render(SKColors.Red, _ => throw new OperationCanceledException("deadline")), CancellationToken.None), Is.False);
			Assert.That(await output.StageRegionAsync(0, 0, "r", Render(SKColors.Red, _ => throw new IOException("disk")), CancellationToken.None), Is.False);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published), "the region keeps its published 3D tile");
			// The caller's cancellation is not swallowed.
			using var cancel = new CancellationTokenSource();
			Assert.That(async () => await output.StageRegionAsync(0, 0, "r", Render(SKColors.Red, _ => { cancel.Cancel(); cancel.Token.ThrowIfCancellationRequested(); }), cancel.Token),
				Throws.InstanceOf<OperationCanceledException>());
		}

		[Test]
		public async Task NoDrapeIsRenderedWhenTheOperatorOwnsTheIndex() {
			Directory.CreateDirectory(Folder3D);
			string target = Path.Combine(_folder.FullName, "operator.json");
			File.WriteAllText(target, "{}");
			File.CreateSymbolicLink(Index, target);
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16);
			Assert.That(output.CanWrite, Is.False);
			int renders = 0;
			Assert.That(await output.StageRegionAsync(0, 0, "r", Render(SKColors.Green, _ => renders++), CancellationToken.None), Is.False);
			Assert.That(renders, Is.Zero);
		}

		[Test]
		public void AnUnreadableTileWrittenInThisCommitFailsItAndADamagedCarriedParentIsRebuilt() {
			var output = new RegionTilesetOutput(_folder.FullName, 3, 16);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Stage(output, 2, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			output.Commit(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None);
			byte[] published = File.ReadAllBytes(Index);
			// A tile staged in this commit cannot be read back: the commit fails, nothing is published, the update will retry.
			output.BeginUpdate();
			var before = ContentFiles();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Red);
			// The file this Stage added, found by listing rather than by time.
			string staged = Path.Combine(Folder3D, ContentFiles().Except(before).Single());
			File.WriteAllText(staged, "damaged");
			Assert.That(() => output.Commit(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None), Throws.InstanceOf<IOException>());
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
			// A carried-over zoom-2 tile damaged from outside: it is rebuilt from its healthy region child, which stays in the tree;
			// same content, same name, and the file is whole again. Memory matches the published index.
			output.BeginUpdate();
			var carried = output.Current[new NodeKey(2, 2, 0)];
			var region = output.Current[new NodeKey(1, 2, 0)];
			File.WriteAllText(Path.Combine(Folder3D, carried.Name), "damaged");
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Yellow);
			output.Commit(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None);
			Assert.That(output.Current.Keys.OrderBy(k => k), Is.EqualTo(IndexUris(Index).Select(u => Tileset.ParseName(u).Value).OrderBy(k => k)));
			Assert.That(output.Current[new NodeKey(1, 2, 0)], Is.EqualTo(region));
			Assert.That(output.Current[new NodeKey(2, 2, 0)].Name, Is.EqualTo(carried.Name));
			Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(Folder3D, carried.Name))), Is.EqualTo(Tileset.HashOf(carried.Name)));
			Assert.That(IndexUris(Index).All(u => File.Exists(Path.Combine(Folder3D, u))), Is.True);
			// A damaged carried region tile is not derived data: it leaves the tree, and its parent, damaged too, has nothing left to be rebuilt
			// from, so it goes as well. The other region stays.
			output.BeginUpdate();
			File.WriteAllText(Path.Combine(Folder3D, region.Name), "damaged");
			File.WriteAllText(Path.Combine(Folder3D, carried.Name), "damaged");
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None);
			Assert.That(output.Current.ContainsKey(new NodeKey(1, 2, 0)), Is.False);
			Assert.That(output.Current.ContainsKey(new NodeKey(2, 2, 0)), Is.False);
			Assert.That(output.Current.ContainsKey(new NodeKey(1, 0, 0)), Is.True);
			Assert.That(output.Current.Keys.OrderBy(k => k), Is.EqualTo(IndexUris(Index).Select(u => Tileset.ParseName(u).Value).OrderBy(k => k)));
			Assert.That(IndexUris(Index).All(u => File.Exists(Path.Combine(Folder3D, u))), Is.True);
		}

		[Test]
		public void AFailedCommitIsDeferredAndTheNextCommitPublishesWhatWasStaged() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			byte[] published = File.ReadAllBytes(Index);
			var current = output.Current.ToDictionary(e => e.Key, e => e.Value);
			// The index write fails: no exception for the 2D update, the published index and memory unchanged.
			output.BeginUpdate();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			string blue = Path.GetFileName(Directory.GetFiles(Folder3D, "1-0-0-*.glb").Select(Path.GetFileName).Except(current.Values.Select(e => e.Name)).Single());
			output.BeforeIndexReplaced = _ => throw new IOException("index write failed");
			var failed = output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(failed.Failed, Is.True);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
			Assert.That(output.Current, Is.EquivalentTo(current));
			// A later update stages nothing for that region (it did not change again), yet once the retry interval has passed its commit
			// publishes the deferred tile.
			output.BeforeIndexReplaced = null;
			output.BeginUpdate();
			clock.Advance(RegionTilesetOutput.RetryInterval);
			var retried = output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(retried.Failed, Is.False);
			Assert.That(output.Current[new NodeKey(1, 0, 0)].Name, Is.EqualTo(blue));
			Assert.That(IndexUris(Index), Does.Contain(blue));
			Assert.That(IndexUris(Index).All(u => File.Exists(Path.Combine(Folder3D, u))), Is.True);
			// Cancellation is not swallowed.
			using var cancel = new CancellationTokenSource();
			output.BeginUpdate();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Red);
			output.BeforeIndexReplaced = _ => cancel.Cancel();
			Assert.That(() => output.CommitOrDefer(Set((0, 0)), true, false, null, cancel.Token), Throws.InstanceOf<OperationCanceledException>());
			// A cancelled commit's tile is never published by a later one.
			string red = Directory.GetFiles(Folder3D, "1-0-0-*.glb").Select(Path.GetFileName).Except(new[] { blue }).Except(current.Values.Select(e => e.Name)).Single();
			output.BeforeIndexReplaced = null;
			output.BeginUpdate();
			Assert.That(output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None).Failed, Is.False);
			Assert.That(output.Current[new NodeKey(1, 0, 0)].Name, Is.EqualTo(blue));
			Assert.That(IndexUris(Index), Does.Not.Contain(red));
		}

		[Test]
		public void ADeferredCommitBacksOffUntilSomethingIsStagedOrTheIntervalHasPassed() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16, Day, clock);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			int attempts = 0;
			output.BeforeIndexReplaced = _ => { attempts++; throw new IOException("index write failed"); };
			output.BeginUpdate();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			Assert.That(output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None).Failed, Is.True);
			Assert.That(attempts, Is.EqualTo(1));
			// Nothing new staged, inside the interval: skipped, no 3D work at all.
			clock.Advance(RegionTilesetOutput.RetryInterval - TimeSpan.FromSeconds(1));
			output.BeginUpdate();
			Assert.That(output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None).Failed, Is.True);
			Assert.That(attempts, Is.EqualTo(1), "skipped");
			// Something newly staged: retried at once (and fails again, restarting the interval).
			output.BeginUpdate();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Red);
			output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(attempts, Is.EqualTo(2));
			output.BeginUpdate();
			clock.Advance(TimeSpan.FromMinutes(1));
			output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(attempts, Is.EqualTo(2), "the interval restarted at the second failure");
			// The interval has passed: retried with nothing staged, and it succeeds, publishing the newest deferred tile.
			output.BeforeIndexReplaced = _ => attempts++;
			output.BeginUpdate();
			clock.Advance(RegionTilesetOutput.RetryInterval);
			Assert.That(output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None).Failed, Is.False);
			Assert.That(attempts, Is.EqualTo(3));
			Assert.That(IndexUris(Index).All(u => File.Exists(Path.Combine(Folder3D, u))), Is.True);
			// Nothing deferred any more: the next call commits normally.
			output.BeginUpdate();
			output.CommitOrDefer(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(attempts, Is.EqualTo(4));
		}

		[Test]
		public void AFailedFullRebuildIsOwedToTheNextCommit() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 3, 16, Day, clock);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Stage(output, 2, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			output.Commit(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None);
			// A startup rebuild fails at the index; the first update's commit rebuilds every ancestor instead of only the changed ones.
			output.BeforeIndexReplaced = _ => throw new IOException("index write failed");
			Assert.That(output.CommitOrDefer(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None).Failed, Is.True);
			output.BeforeIndexReplaced = null;
			output.BeginUpdate();
			clock.Advance(RegionTilesetOutput.RetryInterval);
			Assert.That(output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None).Composed, Is.EqualTo(3));
			output.BeginUpdate();
			Assert.That(output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None).Composed, Is.Zero, "owed once");
		}

		[Test]
		public void CancellationAfterTheIndexIsReplacedDefersCleanupQuietly() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			File.WriteAllText(Path.Combine(Folder3D, "1-9-9-0123456789abcdef.glb"), "stray");
			output.BeginUpdate();
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			using var cancel = new CancellationTokenSource();
			// The lease is taken after the index is replaced; a shutdown arriving then must not report a published update as cancelled.
			var result = output.Commit(Set((0, 0)), true, false, () => { cancel.Cancel(); return null; }, cancel.Token);
			Assert.That(result.Removed, Is.Zero);
			Assert.That(IndexUris(Index), Is.EqualTo(output.Current.Values.Select(e => e.Name).ToList()));
			Assert.That(File.Exists(Path.Combine(Folder3D, "1-9-9-0123456789abcdef.glb")), Is.True, "left for the next authoritative commit");
			clock.Advance(Past);
			output.BeginUpdate();
			Assert.That(output.Commit(Set((0, 0)), true, false, null, CancellationToken.None).Removed, Is.GreaterThanOrEqualTo(1));
		}

		[Test]
		public void AFullRebuildVerifiesCarriedOverRegionTilesEvenWithoutParents() {
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16);
			Stage(output, 0, 0, Fixtures.Terrain(Hill, 21), SKColors.Green);
			Stage(output, 1, 0, Fixtures.Terrain(Hill, 21), SKColors.Blue);
			output.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			File.Delete(Path.Combine(Folder3D, output.Current[new NodeKey(1, 0, 0)].Name));
			File.WriteAllText(Path.Combine(Folder3D, output.Current[new NodeKey(1, 1, 0)].Name), "damaged");
			// A restart (an offline member's tile is carried over, not rendered) re-verifies both.
			var restarted = new RegionTilesetOutput(_folder.FullName, 1, 16);
			restarted.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			Assert.That(IndexUris(Index), Is.Empty);
			Assert.That(restarted.Current, Is.Empty);
		}

		[Test]
		public void EmptyQuadrantsAreFilledFromTheirNeighboursEdges() {
			using var drape = Drape(SKColors.Black, 8);
			using (var canvas = new SKCanvas(drape)) {
				// Only the south-west quadrant (bottom-left in the image): a gradient so the edge matters.
				for (int y = 4; y < 8; ++y) for (int x = 0; x < 4; ++x) drape.SetPixel(x, y, new SKColor((byte)(x * 60), (byte)(y * 30), 7));
			}
			RegionTilesetOutput.ExtendIntoEmptyQuadrants(drape, new[] { true, false, false, false });
			for (int y = 0; y < 8; ++y)
				for (int x = 0; x < 8; ++x) Assert.That(drape.GetPixel(x, y), Is.Not.EqualTo(SKColors.Black), $"{x},{y}");
			// South-east takes the east column of south-west; north-west the top row of south-west; north-east the corner texel.
			Assert.That(drape.GetPixel(6, 5), Is.EqualTo(drape.GetPixel(3, 5)));
			Assert.That(drape.GetPixel(1, 2), Is.EqualTo(drape.GetPixel(1, 4)));
			Assert.That(drape.GetPixel(6, 1), Is.EqualTo(drape.GetPixel(3, 4)));
		}

		// ADR 0067: a region tile's drape is its own size and a parent's is PixelScale, so a parent reduces a drape by more than 2 : 1.
		[Test]
		public void AParentAveragesAChildDrapeLargerThanItsQuadrantByArea() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			// 64 px stripes of period 8 (white at x mod 8 in 2..5): an 8 : 1 reduction into a quadrant of 8. Linear sampling alone reads the two
			// texels around each centre (both white or both black by phase); the mean of the covered texels is half white everywhere.
			using (var drape = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul))) {
				for (int y = 0; y < 64; ++y)
					for (int x = 0; x < 64; ++x) drape.SetPixel(x, y, x % 8 is >= 2 and <= 5 ? SKColors.White : SKColors.Black);
				output.StageRegion(1000, 1000, Fixtures.Terrain(Hill, 21), drape, CancellationToken.None);
			}
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			var parent = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, IndexUris(Index).Single(u => u.StartsWith("2-")))));
			using var image = SKBitmap.Decode(parent.Image);
			Assert.That(image.Width, Is.EqualTo(16), "a parent's drape follows the drape size given to the output (PixelScale)");
			// The south-west quadrant is the bottom-left 8 x 8.
			for (int y = 8; y < 16; ++y)
				for (int x = 0; x < 8; ++x)
					Assert.That((int)image.GetPixel(x, y).Red, Is.InRange(120, 135), $"{x},{y}: the mean of white and black stripes");
		}

		// ADR 0067: every drape, region tile and parent alike, is a JPEG at quality 85, and a glb with a JPEG or a PNG drape reads back.
		[Test]
		public void EveryDrapeIsAJpegAndEitherFormatReadsBack() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Stage(output, 1000, 1000, Fixtures.Terrain(Hill, 21), SKColors.Green);
			output.Commit(Set((1000, 1000)), true, true, null, CancellationToken.None);
			foreach (var uri in IndexUris(Index)) {
				var content = Glb.Read(File.ReadAllBytes(Path.Combine(Folder3D, uri)));
				Assert.That(Glb.DrapeMime(content.Image), Is.EqualTo("image/jpeg"), uri);
				Assert.That(System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Path.Combine(Folder3D, uri))), Does.Contain("\"mimeType\":\"image/jpeg\"").And.Not.Contain("image/png"), uri);
			}
			using var bitmap = Drape(SKColors.Brown);
			var jpeg = RegionTilesetOutput.EncodeDrape(bitmap);
			Assert.That(RegionTilesetOutput.EncodeDrape(bitmap), Is.EqualTo(jpeg), "deterministic");
			Assert.That(Glb.DrapeMime(jpeg), Is.EqualTo("image/jpeg"));
			Assert.Throws<InvalidDataException>(() => Glb.DrapeMime(new byte[16]));
		}

		// ADR 0067: the traced shadow's sample grid is the drape bitmap's own (0058's sample-to-pixel rule).
		[Test]
		public void TheTracersDrapeSamplesFollowTheBitmapSizeNotPixelScale() {
			foreach (int size in new[] { 256, 512, 1024, 300 }) {
				var (east, north) = Anaximander.Tiles3D.Structures.ShadowTracer.DrapeSample(size - 1, size - 1, size, size);
				Assert.That(east, Is.EqualTo(255).Within(1e-9), $"{size}: the last pixel is the last height sample");
				Assert.That(north, Is.EqualTo(255).Within(1e-9));
				var (e0, n0) = Anaximander.Tiles3D.Structures.ShadowTracer.DrapeSample(0, 0, size, size);
				Assert.That((e0, n0), Is.EqualTo((0d, 0d)));
			}
			Assert.That(Anaximander.Tiles3D.Structures.ShadowTracer.DrapeSample(512, 0, 1024, 1024).East, Is.EqualTo(255d * 512 / 1023).Within(1e-12));
			Assert.That(TileMesh.DrapeCoordinate(255, 1024), Is.EqualTo((255d * 1023 / 255 + 0.5) / 1024).Within(1e-12), "the mesh's UV rule at 1024 px");
		}

		[Test]
		public async Task TheRegionLeafDrapeIsAQuarterMetreAWhateverPixelScaleIs() {
			Assert.That(DrapeDensity.RegionLeafPixels * DrapeDensity.MetresPerTexel, Is.EqualTo(256));
			await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
			var baker = new Anaximander.Tiles3D.Structures.RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), null, TimeSpan.FromMinutes(1));
			Assert.That(baker.DrapeSize, Is.EqualTo(1024), "the production baker's drape, with PixelScale left at its default");
		}

		// The drape ----------------------------------------------------------------------------------------------------------------------------

		[Test]
		public async Task TheDrapeIsTheTilesGroundWithoutPrims() {
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Verified blank needs no asset read."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache);
			var terrain = Fixtures.Terrain(Hill, water: 22);
			var box = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(128, 128, 60), new Vector3(40, 40, 4));
			using var ground = new DirectBitmap(256, 256);
			using var withPrim = new DirectBitmap(256, 256);
			using var drape = new DirectBitmap(256, 256);
			await renderer.RenderAsync(terrain, new Vector2(1000, 1000), Array.Empty<Prim>(), ground);
			await renderer.RenderAsync(terrain, new Vector2(1000, 1000), new[] { box }, withPrim);
			await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), drape, CancellationToken.None);
			Assert.That(drape.Bitmap.Bytes, Is.EqualTo(ground.Bitmap.Bytes), "the classic drape is the tile's ground pass exactly");
			Assert.That(withPrim.Bitmap.Bytes, Is.Not.EqualTo(ground.Bitmap.Bytes), "the prim is drawn on the tile, never on the drape");
			Fixtures.Review("tiles3d-drape-classic.png", drape.Bitmap);
		}

		[Test]
		public async Task TheEnvironmentDrapeIsLitButSkipsOnlyTheHaze() {
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException("Verified blank needs no asset read."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache) { DrawWaterSurface = false };
			var terrain = Fixtures.Terrain(Hill, water: 22);
			var frame = Anaximander.Eep.EnvironmentFrame.Default;
			using var tile = new DirectBitmap(64, 64);
			using var drape = new DirectBitmap(64, 64);
			await renderer.RenderAsync(terrain, new Vector2(1000, 1000), Array.Empty<Prim>(), tile, CancellationToken.None, frame);
			await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), drape, CancellationToken.None, Anaximander.Eep.EnvironmentField.Uniform(frame));
			using var classic = new DirectBitmap(64, 64);
			await renderer.RenderDrapeAsync(terrain, new Vector2(1000, 1000), classic, CancellationToken.None);
			Assert.That(drape.Bitmap.Bytes, Is.Not.EqualTo(classic.Bitmap.Bytes), "the environment lights the drape (E2, E4)");
			Assert.That(drape.Bitmap.Bytes, Is.Not.EqualTo(tile.Bitmap.Bytes), "the tile's overhead haze (E3) is not in the drape");
			Fixtures.Review("tiles3d-drape-environment.png", drape.Bitmap);
			Fixtures.Review("tiles3d-tile-environment.png", tile.Bitmap);
		}
	}
}
