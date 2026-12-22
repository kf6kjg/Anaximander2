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
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0060, the structure bake's geometry: marching cubes closed and outward for every corner configuration, the voxel solid's flood and
	/// stop lines, error-bounded decimation (seams locked, determinism), and the region bake through the renderer's own per-prim path: bounds,
	/// visibility (transparent faces, invisiprims, buried prims, sealed rooms, undecodable meshes), thin parts, the water clip, the region edge,
	/// the 3D mesh tier and cancellation.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class StructureBakeTests {
		// Mesh checks ----------------------------------------------------------------------------------------------------------------------------

		/// <summary>Every directed edge appears once and its reverse once: closed and consistently oriented. Returns the boundary edge count otherwise.</summary>
		internal static int OpenEdges(IReadOnlyList<int> indices) {
			var directed = new Dictionary<(int, int), int>();
			for (int t = 0; t < indices.Count; t += 3)
				for (int k = 0; k < 3; ++k) {
					var e = (indices[t + k], indices[t + (k + 1) % 3]);
					directed[e] = directed.GetValueOrDefault(e) + 1;
				}
			Assert.That(directed.Values.All(c => c == 1), Is.True, "no directed edge is used twice (consistent orientation, manifold)");
			return directed.Keys.Count(e => !directed.ContainsKey((e.Item2, e.Item1)));
		}

		internal static double SignedVolume(IReadOnlyList<double> p, IReadOnlyList<int> indices) {
			double volume = 0;
			for (int t = 0; t < indices.Count; t += 3) {
				int a = 3 * indices[t], b = 3 * indices[t + 1], c = 3 * indices[t + 2];
				volume += p[a] * (p[b + 1] * p[c + 2] - p[b + 2] * p[c + 1]) - p[a + 1] * (p[b] * p[c + 2] - p[b + 2] * p[c]) + p[a + 2] * (p[b] * p[c + 1] - p[b + 1] * p[c]);
			}
			return volume / 6;
		}

		private static VoxelGrid EmptyGrid(int columns, int layers, double voxel = 1, double ground = -1, int maxMixed = 100_000) =>
			new(voxel, 0, 0, columns, columns, 0, layers, Enumerable.Repeat(ground, columns * columns).ToArray(), maxMixed, CancellationToken.None);

		// Marching cubes ---------------------------------------------------------------------------------------------------------------------

		[Test]
		public void EveryCornerConfigurationGivesAClosedOutwardSurface() {
			Assert.That(MarchingCubes.Table[0], Is.Empty);
			Assert.That(MarchingCubes.Table[255], Is.Empty);
			for (int config = 1; config < 255; ++config) {
				var grid = EmptyGrid(8, 8);
				for (int corner = 0; corner < 8; ++corner)
					if ((config >> corner & 1) != 0) grid.MarkOccupied(3 + (corner & 1), 3 + (corner >> 1 & 1), 3 + (corner >> 2 & 1));
				grid.Flood(CancellationToken.None);
				var (positions, indices) = MarchingCubes.Extract(grid, 0, 0, 16, 16, int.MaxValue, CancellationToken.None);
				Assert.That(indices, Is.Not.Empty, $"config {config}");
				Assert.That(OpenEdges(indices), Is.Zero, $"config {config} is closed");
				Assert.That(SignedVolume(positions, indices), Is.GreaterThan(0), $"config {config} faces outward");
			}
		}

		[Test]
		public void RandomSolidsAreClosedAndOutward() {
			var random = new Random(7);
			for (int round = 0; round < 20; ++round) {
				var grid = EmptyGrid(16, 16);
				for (int i = 0; i < 300; ++i) grid.MarkOccupied(random.Next(2, 14), random.Next(2, 14), random.Next(2, 14));
				grid.Flood(CancellationToken.None);
				var (positions, indices) = MarchingCubes.Extract(grid, 0, 0, 16, 16, int.MaxValue, CancellationToken.None);
				Assert.That(OpenEdges(indices), Is.Zero);
				Assert.That(SignedVolume(positions, indices), Is.GreaterThan(0));
			}
		}

		[Test]
		public void ASealedCavityIsFilledAndAnOpenOneIsNot() {
			// A 5 x 5 x 5 shell with a 3 x 3 x 3 cavity: the cavity is not reached by the flood, so it is solid and has no surface of its own.
			var grid = EmptyGrid(16, 16);
			for (int z = 4; z < 9; ++z) for (int y = 4; y < 9; ++y) for (int x = 4; x < 9; ++x)
				if (x is 4 or 8 || y is 4 or 8 || z is 4 or 8) grid.MarkOccupied(x, y, z);
			grid.Flood(CancellationToken.None);
			Assert.That(grid.IsSolid(6, 6, 6), Is.True, "the sealed cavity is solid");
			Assert.That(grid.IsExterior(2, 2, 2), Is.True);
			var (positions, indices) = MarchingCubes.Extract(grid, 0, 0, 16, 16, int.MaxValue, CancellationToken.None);
			Assert.That(Enumerable.Range(0, positions.Count / 3).All(v => !(positions[3 * v] is > 5.5 and < 7.5 && positions[3 * v + 1] is > 5.5 and < 7.5 && positions[3 * v + 2] is > 5.5 and < 7.5)),
				Is.True, "no surface inside the sealed cavity");
			// One voxel of the shell removed: the flood enters and the cavity's walls appear.
			var open = EmptyGrid(16, 16);
			for (int z = 4; z < 9; ++z) for (int y = 4; y < 9; ++y) for (int x = 4; x < 9; ++x)
				if ((x is 4 or 8 || y is 4 or 8 || z is 4 or 8) && !(x == 6 && y == 6 && z == 8)) open.MarkOccupied(x, y, z);
			open.Flood(CancellationToken.None);
			Assert.That(open.IsExterior(6, 6, 6), Is.True);
		}

		[Test]
		public void GroundIsSolidForTheFloodAndTheTopAndSidesSeedIt() {
			// Ground at 4.2: layers 0-3 are ground (centres under it), layer 4 is air.
			var grid = EmptyGrid(16, 20, ground: 4.2);
			Assert.That(grid.IsGround(5, 5, 3), Is.True);
			Assert.That(grid.IsGround(5, 5, 4), Is.False);
			// A cup on the ground: walls round (6..9, 6..9) from z 4 to 7, open at the top.
			for (int z = 4; z < 8; ++z) for (int y = 5; y < 11; ++y) for (int x = 5; x < 11; ++x)
				if (x is 5 or 10 || y is 5 or 10) grid.MarkOccupied(x, y, z);
			grid.Flood(CancellationToken.None);
			Assert.That(grid.IsExterior(7, 7, 4), Is.True, "an open cup's inside is reached from the top");
			Assert.That(grid.IsSolid(5, 5, 4), Is.True);
			Assert.That(grid.IsSolid(7, 7, 2), Is.False, "ground is not structure");
		}

		[Test]
		public void TheMixedBrickStopLineThrowsAndTheExtractionStopLineToo() {
			var grid = EmptyGrid(64, 64, maxMixed: 3);
			grid.MarkOccupied(1, 1, 1);
			grid.MarkOccupied(20, 1, 1);
			grid.MarkOccupied(40, 1, 1);
			Assert.Throws<StructureLimitException>(() => grid.MarkOccupied(60, 1, 1));
			var small = EmptyGrid(16, 16);
			for (int i = 2; i < 12; i += 2) small.MarkOccupied(i, i, i);
			small.Flood(CancellationToken.None);
			Assert.Throws<StructureLimitException>(() => MarchingCubes.Extract(small, 0, 0, 16, 16, 10, CancellationToken.None));
		}

		[Test]
		public void FloodAndExtractionObserveCancellation() {
			var grid = EmptyGrid(64, 64);
			grid.MarkOccupied(10, 10, 10);
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			Assert.Catch<OperationCanceledException>(() => grid.Flood(cancelled.Token));
			var ready = EmptyGrid(16, 16);
			ready.MarkOccupied(5, 5, 5);
			ready.Flood(CancellationToken.None);
			Assert.Catch<OperationCanceledException>(() => MarchingCubes.Extract(ready, 0, 0, 16, 16, int.MaxValue, cancelled.Token));
		}

		// Decimation -------------------------------------------------------------------------------------------------------------------------

		private static (List<double> Positions, List<int> Indices) Sphere(double radius, double voxel, double centre) {
			int columns = (int)Math.Ceiling(2 * centre / voxel);
			var grid = new VoxelGrid(voxel, 0, 0, columns, columns, 0, columns, Enumerable.Repeat(-1.0, columns * columns).ToArray(), 100_000, CancellationToken.None);
			for (int z = 0; z < columns; ++z) for (int y = 0; y < columns; ++y) for (int x = 0; x < columns; ++x) {
				double dx = (x + 0.5) * voxel - centre, dy = (y + 0.5) * voxel - centre, dz = (z + 0.5) * voxel - centre;
				if (dx * dx + dy * dy + dz * dz <= radius * radius) grid.MarkOccupied(x, y, z);
			}
			grid.Flood(CancellationToken.None);
			return MarchingCubes.Extract(grid, 0, 0, columns, columns, int.MaxValue, CancellationToken.None);
		}

		[Test]
		public void DecimationKeepsASphereClosedWithinTheToleranceAndIsDeterministic() {
			const double voxel = 0.25, tolerance = 0.125, radius = 3, centre = 4;
			var (positions, indices) = Sphere(radius, voxel, centre);
			var (p, i) = Decimator.Decimate(positions, indices, tolerance, 1000, CancellationToken.None);
			var (p2, i2) = Decimator.Decimate(positions, indices, tolerance, 1000, CancellationToken.None);
			Assert.That(p2, Is.EqualTo(p));
			Assert.That(i2, Is.EqualTo(i));
			TestContext.Out.WriteLine($"sphere: {indices.Count / 3} -> {i.Length / 3} triangles");
			Assert.That(i.Length, Is.LessThan(indices.Count / 2), "a smooth surface loses most of its marching-cubes triangles");
			Assert.That(OpenEdges(i), Is.Zero);
			Assert.That(SignedVolume(p, i), Is.EqualTo(SignedVolume(positions, indices)).Within(0.05 * SignedVolume(positions, indices)));
			// Every vertex stays near the voxel surface: within half a voxel of the sphere plus the tolerance's bound.
			for (int v = 0; v < p.Length / 3; ++v) {
				double r = Math.Sqrt(Math.Pow(p[3 * v] - centre, 2) + Math.Pow(p[3 * v + 1] - centre, 2) + Math.Pow(p[3 * v + 2] - centre, 2));
				Assert.That(Math.Abs(r - radius), Is.LessThan(voxel / 2 + 2 * tolerance + 0.05));
			}
		}

		[Test]
		public void AFlatWallCollapsesToFewTrianglesAndTileEdgeVerticesNeverMove() {
			// A 16 x 16 grid in the plane z = 2, from x = 0 (the tile's edge) to 16.
			var positions = new List<double>();
			var indices = new List<int>();
			for (int y = 0; y <= 16; ++y) for (int x = 0; x <= 16; ++x) positions.AddRange([x, y + 10, 2]);
			for (int y = 0; y < 16; ++y)
				for (int x = 0; x < 16; ++x) { int a = y * 17 + x; indices.AddRange([a, a + 1, a + 18, a, a + 18, a + 17]); }
			var (p, i) = Decimator.Decimate(positions, indices, 0.125, 256, CancellationToken.None);
			Assert.That(i.Length / 3, Is.LessThan(80), "a plane needs few triangles");
			var edge = Enumerable.Range(0, 17).Select(y => (0.0, y + 10.0)).ToHashSet();
			var kept = Enumerable.Range(0, p.Length / 3).Where(v => p[3 * v] == 0).Select(v => (p[3 * v], p[3 * v + 1])).ToHashSet();
			Assert.That(kept, Is.EquivalentTo(edge), "every vertex on x = 0 is kept where it was");
			Assert.That(Enumerable.Range(0, p.Length / 3).All(v => p[3 * v + 2] == 2), Is.True);
			// The outline stays: area unchanged.
			double area = 0;
			for (int t = 0; t < i.Length; t += 3) {
				int a = 3 * i[t], b = 3 * i[t + 1], c = 3 * i[t + 2];
				area += ((p[b] - p[a]) * (p[c + 1] - p[a + 1]) - (p[c] - p[a]) * (p[b + 1] - p[a + 1])) / 2;
			}
			Assert.That(area, Is.EqualTo(256).Within(1e-9));
		}

		// The region bake ---------------------------------------------------------------------------------------------------------------------

		internal static Primitive.TextureEntry Solid(Color4 color, Guid? texture = null) {
			var entry = new Primitive.TextureEntry(new UUID(texture ?? Guid.Parse(Texture.BLANK_TEXTURE_ID)));
			entry.DefaultTexture.RGBA = color;
			return entry;
		}

		internal static Prim Box(Vector3 position, Vector3 scale, Color4? color = null, Quaternion? rotation = null) =>
			ShapeRenderTests.Prim(PrimShape.Box, position, scale, rotation, Solid(color ?? new Color4(1f, 0f, 0f, 1f)));

		internal static async Task<StructureMesh> BakeAsync(Terrain terrain, IEnumerable<Prim> prims, SculptRenderTests.Assets assets = null,
				CancellationToken cancellationToken = default) {
			await using var cache = new TextureCache(assets != null ? assets.Read : (_, _) => throw new InvalidOperationException("No asset read expected."));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache);
			var sources = await StructureBake.EmitAsync(renderer, terrain, prims, cancellationToken);
			return StructureBake.BakeRegion(sources.Triangles, (x, y) => terrain.GetBlendedHeight(x, y), terrain.WaterHeight, cancellationToken);
		}

		private static IEnumerable<(double X, double Y, double Z)> Vertices(StructureMesh mesh) =>
			Enumerable.Range(0, mesh.VertexCount).Select(v => (mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2]));

		[Test]
		public async Task ABoxOnTheGroundBecomesItsVisibleShellWithinHalfAVoxel() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var mesh = await BakeAsync(terrain, [Box(new Vector3(100, 120, 24), new Vector3(10, 6, 8))]);
			Assert.That(mesh, Is.Not.Null);
			TestContext.Out.WriteLine($"box: {mesh.TriangleCount} triangles, {mesh.VertexCount} vertices");
			var vertices = Vertices(mesh).ToList();
			// Marching cubes puts the faces on the box's own planes here. Decimation keeps the RMS distance to the input planes within T and
			// each step within 2T of the current planes, so steps can add up at a corner: three T is the bound this fixture is held to.
			const double bound = 3 * 0.125;
			Assert.That(vertices.Min(v => v.X), Is.EqualTo(95).Within(bound));
			Assert.That(vertices.Max(v => v.X), Is.EqualTo(105).Within(bound));
			Assert.That(vertices.Min(v => v.Y), Is.EqualTo(117).Within(bound));
			Assert.That(vertices.Max(v => v.Y), Is.EqualTo(123).Within(bound));
			Assert.That(vertices.Max(v => v.Z), Is.EqualTo(28).Within(bound));
			Assert.That(vertices.Min(v => v.Z), Is.GreaterThanOrEqualTo(20 - bound), "nothing under the ground");
			Assert.That(mesh.TriangleCount, Is.LessThan(2000), "flat walls collapse");
			// Red, from the face colour, everywhere.
			Assert.That(Enumerable.Range(0, mesh.VertexCount).All(v => mesh.Colors[3 * v] == 255 && mesh.Colors[3 * v + 1] == 0 && mesh.Colors[3 * v + 2] == 0), Is.True);
			// Open only where it meets the ground (the bottom has no visible sample).
			int open = OpenEdges(mesh.Indices);
			Assert.That(open, Is.GreaterThan(0));
			var glb = Glb.WriteStructure(mesh);
			var again = await BakeAsync(terrain, [Box(new Vector3(100, 120, 24), new Vector3(10, 6, 8))]);
			Assert.That(Glb.WriteStructure(again), Is.EqualTo(glb), "the same input gives the same bytes");
		}

		[Test]
		public async Task TransparentFacesInvisiprimsAndBuriedPrimsGiveNothing() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var position = new Vector3(100, 100, 24);
			var size = new Vector3(6, 6, 6);
			Assert.That(await BakeAsync(terrain, [Box(position, size, new Color4(1f, 0f, 0f, 0f))]), Is.Null, "a fully transparent face is nothing");
			var invisiprim = ShapeRenderTests.Prim(PrimShape.Box, position, size, entry: Solid(new Color4(1f, 1f, 1f, 1f), Guid.Parse("e97cf410-8e61-7005-ec06-629eba4cd1fb")));
			Assert.That(await BakeAsync(terrain, [invisiprim]), Is.Null, "an invisiprim is nothing");
			Assert.That(await BakeAsync(terrain, [Box(new Vector3(100, 100, 12), size)]), Is.Null, "a prim under the ground is nothing");
			Assert.That(await BakeAsync(terrain, Array.Empty<Prim>()), Is.Null);
		}

		[Test]
		public async Task ASealedRoomsInsideLeavesTheOutput() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			// A 10 x 10 x 4 m room of 0.3 m walls, floor and roof, with a 2 m crate inside.
			var walls = new List<Prim> {
				Box(new Vector3(100, 100, 20.15f), new Vector3(10, 10, 0.3f)), Box(new Vector3(100, 100, 23.85f), new Vector3(10, 10, 0.3f)),
				Box(new Vector3(95.15f, 100, 22), new Vector3(0.3f, 10, 4)), Box(new Vector3(104.85f, 100, 22), new Vector3(0.3f, 10, 4)),
				Box(new Vector3(100, 95.15f, 22), new Vector3(10, 0.3f, 4)), Box(new Vector3(100, 104.85f, 22), new Vector3(10, 0.3f, 4)),
			};
			var crate = Box(new Vector3(100, 100, 21.3f), new Vector3(2, 2, 2), new Color4(0f, 0f, 1f, 1f));
			var sealedRoom = await BakeAsync(terrain, walls.Append(crate));
			Assert.That(sealedRoom, Is.Not.Null);
			bool Inside((double X, double Y, double Z) v) => v.X is > 96 and < 104 && v.Y is > 96 and < 104 && v.Z is > 20.6 and < 23.4;
			Assert.That(Vertices(sealedRoom).Where(Inside), Is.Empty, "the crate and the inner walls are not published");
			Assert.That(Enumerable.Range(0, sealedRoom.VertexCount).All(v => sealedRoom.Colors[3 * v + 2] == 0), Is.True, "no blue from the hidden crate");
			Assert.That(Glb.WriteStructure(await BakeAsync(terrain, walls)), Is.EqualTo(Glb.WriteStructure(sealedRoom)), "the crate changes nothing");
			// A door (the south wall left out) opens it: the inside is exterior and the crate is published.
			var open = await BakeAsync(terrain, walls.Where((_, i) => i != 4).Append(crate));
			Assert.That(Vertices(open).Where(Inside), Is.Not.Empty);
		}

		[Test]
		public async Task AThinPanelBecomesATwoVoxelSheetAndWhatIsUnderTheWaterIsKept() {
			var terrain = Fixtures.Terrain((_, _) => 10, water: 20);
			// A 2 cm panel standing 4 m tall, from 18 m (under water) to 22 m.
			var panel = await BakeAsync(terrain, [Box(new Vector3(100, 100, 20), new Vector3(4, 0.02f, 4))]);
			Assert.That(panel, Is.Not.Null);
			var vertices = Vertices(panel).ToList();
			double thickness = vertices.Max(v => v.Y) - vertices.Min(v => v.Y);
			Assert.That(thickness, Is.GreaterThanOrEqualTo(0.25).And.LessThanOrEqualTo(1.0), "dilated to about two voxels, not lost and not a slab");
			Assert.That(vertices.Max(v => v.Z), Is.EqualTo(22).Within(0.3));
			Assert.That(vertices.Min(v => v.Z), Is.EqualTo(18).Within(0.3), "kept under the water plane (ADR 0068 supersedes D15's clip)");
			Assert.That(vertices.Max(v => v.X) - vertices.Min(v => v.X), Is.EqualTo(4).Within(0.6));
		}

		[Test]
		public async Task TheRegionEdgeIsAPlaneOfSharedVerticesAndContentBeyondItIsNotPublished() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			// A box from 250 to 262 m east: the part past 256 belongs to the neighbour.
			var mesh = await BakeAsync(terrain, [Box(new Vector3(256, 100, 24), new Vector3(12, 6, 8))]);
			var vertices = Vertices(mesh).ToList();
			Assert.That(vertices.Max(v => v.X), Is.EqualTo(256), "cut exactly at the edge");
			var seam = vertices.Where(v => v.X == 256).ToList();
			Assert.That(seam, Is.Not.Empty, "the cut's rim lies on the edge plane");
			Assert.That(seam.Min(v => v.Z), Is.EqualTo(20).Within(0.3));
			Assert.That(seam.Max(v => v.Z), Is.EqualTo(28).Within(0.3));
			Assert.That(OpenEdges(mesh.Indices), Is.GreaterThan(0), "no cap is published at the edge: it had no source surface");
		}

		[Test]
		public async Task ContentFarAboveTheGroundIsCutAtTheHeightStopLine() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			// The centre stays under the altitude filter's 256 m (issue #23); the top reaches 1,100 m.
			var mesh = await BakeAsync(terrain, [Box(new Vector3(100, 100, 200), new Vector3(4, 4, 1800))]);
			Assert.That(mesh, Is.Not.Null);
			Assert.That(Vertices(mesh).Max(v => v.Z), Is.LessThanOrEqualTo(20 + StructureBake.MaxHeightAboveGround + 1));
		}

		/// <summary>Saddle z = 6 ix iy: every cell is non-planar, so exact collapse cannot reduce it.</summary>
		private static LlsdMap Saddle(int cells) {
			int n = cells + 1, step = 65535 / cells;
			var points = new List<(int, int, int)>(); var indices = new List<int>();
			for (int iy = 0; iy < n; ++iy) for (int ix = 0; ix < n; ++ix) points.Add((ix * step, iy * step, 6 * ix * iy));
			for (int iy = 0; iy < cells; ++iy)
				for (int ix = 0; ix < cells; ++ix) { int a = iy * n + ix; indices.AddRange([a, a + 1, a + n + 1, a, a + n + 1, a + n]); }
			return MeshTestAssets.Face(points, indices, [-0.5, -0.5, -0.5], [0.5, 0.5, 0.5]);
		}

		[Test]
		public async Task AMeshOverThe2DCapFeedsTheBakeAndAnUndecodableOneIsOmitted() {
			var assets = new SculptRenderTests.Assets();
			var big = assets.Add(MeshTestAssets.Asset([Saddle(72)]), 49);            // 10,368 curved triangles: over 8,192
			var junk = assets.Add(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 49);
			await using (var cache = new TextureCache(assets.Read)) {
				Assert.That(await cache.GetMeshAsync(big.Id, Anaximander.Geometry.MeshSimplifier.DetailTriangles.Length - 1), Is.Null, "2D still omits it");
				var bake = await cache.GetMeshAsync(big.Id, Anaximander.Geometry.MeshSimplifier.BakeDetail);
				Assert.That(bake, Is.Not.Null, "the 3D tier keeps it");
				Assert.That(bake.Triangles.Count, Is.GreaterThan(8192));
			}
			var terrain = Fixtures.Terrain((_, _) => 20);
			var meshPrim = MeshRenderTests.MeshPrim(big.Id, 0, new Vector3(100, 100, 30), new Vector3(10, 10, 4), entry: Solid(new Color4(0f, 1f, 0f, 1f)));
			Assert.That(await BakeAsync(terrain, [meshPrim], assets), Is.Not.Null);
			var junkPrim = MeshRenderTests.MeshPrim(junk.Id, 0, new Vector3(100, 100, 30), new Vector3(10, 10, 4), entry: Solid(new Color4(0f, 1f, 0f, 1f)));
			Assert.That(await BakeAsync(terrain, [junkPrim], assets), Is.Null, "an undecodable mesh gives nothing, never a box");
		}

		[Test]
		public async Task TheBakeObservesCancellation() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			await Assert.CatchAsync<OperationCanceledException>(() => BakeAsync(terrain, [Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8))], cancellationToken: cancelled.Token));
			// Inside the voxel work too: a bake that started is stopped by the token.
			await using var cache = new TextureCache((_, _) => throw new InvalidOperationException());
			var sources = await StructureBake.EmitAsync(new OBBRenderer(Fixtures.Config("."), cache), terrain, [Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8))], CancellationToken.None);
			Assert.That(sources.Triangles, Is.Not.Empty);
			Assert.Catch<OperationCanceledException>(() => StructureBake.BakeRegion(sources.Triangles, (x, y) => 20, 0, cancelled.Token));
		}

		// The glTF content and names -----------------------------------------------------------------------------------------------------------

		/// <summary>A closed axis-aligned box mesh, counter-clockwise from outside, in one colour.</summary>
		internal static StructureMesh BoxMesh(double x0, double y0, double z0, double x1, double y1, double z1, byte r = 200, byte g = 100, byte b = 50) {
			double[] p = [x0, y0, z0, x1, y0, z0, x1, y1, z0, x0, y1, z0, x0, y0, z1, x1, y0, z1, x1, y1, z1, x0, y1, z1];
			int[] i = [0, 2, 1, 0, 3, 2, 4, 5, 6, 4, 6, 7, 0, 1, 5, 0, 5, 4, 3, 7, 6, 3, 6, 2, 0, 4, 7, 0, 7, 3, 1, 2, 6, 1, 6, 5];
			var colors = new byte[24];
			for (int v = 0; v < 8; ++v) { colors[3 * v] = r; colors[3 * v + 1] = g; colors[3 * v + 2] = b; }
			return new StructureMesh(p, colors, i);
		}

		[Test]
		public void StructureContentParsesBackWithUnlitVertexColoursAndNothingElse() {
			var mesh = BoxMesh(10, 20, 30, 14, 26, 31.5);
			Assert.That(OpenEdges(mesh.Indices), Is.Zero);
			Assert.That(SignedVolume(mesh.Positions, mesh.Indices), Is.EqualTo(4 * 6 * 1.5).Within(1e-9));
			byte[] glb = Glb.WriteStructure(mesh);
			Assert.That(Glb.WriteStructure(mesh), Is.EqualTo(glb));
			var back = Glb.ReadStructure(glb);
			Assert.That(back.Positions, Is.EqualTo(mesh.Positions));
			Assert.That(back.Colors, Is.EqualTo(mesh.Colors));
			Assert.That(back.Indices, Is.EqualTo(mesh.Indices));
			using var json = JsonDocument.Parse(glb.AsMemory(20, BitConverter.ToInt32(glb, 12)));
			var root = json.RootElement;
			Assert.That(root.GetProperty("extensionsUsed")[0].GetString(), Is.EqualTo("KHR_materials_unlit"));
			var material = root.GetProperty("materials")[0];
			Assert.That(material.GetProperty("doubleSided").GetBoolean(), Is.True);
			Assert.That(material.TryGetProperty("name", out _), Is.False);
			var attributes = root.GetProperty("meshes")[0].GetProperty("primitives")[0].GetProperty("attributes");
			Assert.That(attributes.EnumerateObject().Select(a => a.Name), Is.EquivalentTo(new[] { "POSITION", "COLOR_0" }), "no UV, normal or custom attribute");
			var colour = root.GetProperty("accessors")[attributes.GetProperty("COLOR_0").GetInt32()];
			Assert.That(colour.GetProperty("componentType").GetInt32(), Is.EqualTo(5121));
			Assert.That(colour.GetProperty("normalized").GetBoolean(), Is.True);
			Assert.That(colour.GetProperty("type").GetString(), Is.EqualTo("VEC3"));
			foreach (string key in new[] { "images", "textures", "samplers", "extras" }) Assert.That(root.TryGetProperty(key, out _), Is.False, key);
			Assert.Throws<InvalidDataException>(() => Glb.Read(glb), "the terrain reader refuses a structure content: the two kinds are never confused");
			Assert.Throws<InvalidDataException>(() => Glb.ReadStructure(glb[..^4]));
			Assert.Throws<ArgumentException>(() => Glb.WriteStructure(new StructureMesh([], [], [])));
		}

		[Test]
		public void StructureNamesAreContentAddressedAndNeverTerrainOperatorOr2DNames() {
			var key = new NodeKey(2, 1000, 1002);
			string name = Tileset.StructureNameFor(key, new byte[] { 1, 2, 3 });
			Assert.That(name, Does.Match(@"^2-1000-1002-structure-[0-9a-f]{16}\.glb$"));
			Assert.That(Tileset.ParseStructureName(name), Is.EqualTo(key));
			Assert.That(Tileset.ParseName(name), Is.Null, "never a terrain name");
			Assert.That(Tileset.ParseOwnedName(name), Is.EqualTo(key));
			Assert.That(Tileset.HashOf(name), Is.EqualTo(Tileset.Hash(new byte[] { 1, 2, 3 })));
			Assert.That(Tileset.ParseStructureName(Tileset.NameFor(key, new byte[] { 1, 2, 3 })), Is.Null);
			foreach (string other in new[] {
				"2-1001-1002-structure-0123456789abcdef.glb", "1-1-1-structures-0123456789abcdef.glb", "1-1-1-0123456789abcdef-structure.glb",
				"1-1-1-Structure-0123456789abcdef.glb", "1-1-1-structure-0123456789ABCDEF.glb", "1-1-1-structure-0123456789abcdef.glb.tmp",
				"1-01-1-structure-0123456789abcdef.glb", "../1-1-1-structure-0123456789abcdef.glb", "1-1-1-structure-0123456789abcdef.glb\n",
				"map-1-1-1-objects.png", "tileset.json" })
				Assert.That(Tileset.ParseOwnedName(other), Is.Null, other);
		}

		[Test]
		public void ANodeWithStructuresHasTwoContentsTerrainFirstAndReadsBack() {
			var nodes = new Dictionary<NodeKey, TileEntry> {
				[new NodeKey(1, 0, 0)] = new("1-0-0-0123456789abcdef.glb", 10, 30, "1-0-0-structure-fedcba9876543210.glb"),
				[new NodeKey(1, 1, 0)] = new("1-1-0-0123456789abcdef.glb", 10, 20),
				[new NodeKey(2, 0, 0)] = new("2-0-0-0123456789abcdef.glb", 10, 30, "2-0-0-structure-fedcba9876543210.glb"),
			};
			byte[] index = Tileset.Write(nodes, 2);
			using var document = JsonDocument.Parse(index);
			var top = document.RootElement.GetProperty("root").GetProperty("children")[0];
			Assert.That(top.TryGetProperty("content", out _), Is.False, "never both content and contents");
			var contents = top.GetProperty("contents");
			Assert.That(contents.EnumerateArray().Select(c => c.GetProperty("uri").GetString()), Is.EqualTo(new[] { "2-0-0-0123456789abcdef.glb", "2-0-0-structure-fedcba9876543210.glb" }));
			var plain = top.GetProperty("children")[1];
			Assert.That(plain.GetProperty("content").GetProperty("uri").GetString(), Is.EqualTo("1-1-0-0123456789abcdef.glb"));
			Assert.That(plain.TryGetProperty("contents", out _), Is.False);
			var back = Tileset.Read(index);
			Assert.That(back[new NodeKey(1, 0, 0)].Structure, Is.EqualTo("1-0-0-structure-fedcba9876543210.glb"));
			Assert.That(back[new NodeKey(1, 1, 0)].Structure, Is.Null);
			// A second content that is not our structure name for the same node is not ours to name.
			var foreign = System.Text.Encoding.UTF8.GetString(index).Replace("1-0-0-structure-fedcba9876543210.glb", "1-1-0-structure-fedcba9876543210.glb");
			Assert.That(Tileset.Read(System.Text.Encoding.UTF8.GetBytes(foreign))[new NodeKey(1, 0, 0)].Structure, Is.Null);
		}
	}

	/// <summary>
	/// ADR 0060 on disk: a region tile with structures publishes two contents, parents compose structures from their children's published files,
	/// every named file is complete before the index (no torn tileset), superseded structure files go only after retention and operator files
	/// with structure-like names are never touched, cancellation keeps the old tree, and startup reuse by the input key and the reuse
	/// record in the private processed store.
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class Tiles3DStructureOutputTests {
		private DirectoryInfo _folder;
		private string Folder3D => Path.Combine(_folder.FullName, Tileset.FolderName);
		private string Index => Path.Combine(Folder3D, Tileset.IndexName);
		private static readonly TimeSpan Day = TimeSpan.FromHours(24);

		[SetUp] public void Create() => _folder = Directory.CreateTempSubdirectory("anax-structures-");
		[TearDown] public void Delete() => _folder?.Delete(true);

		[DllImport("libc", SetLastError = true)] private static extern int mkfifo(string path, uint mode);

		private sealed class ManualClock : TimeProvider {
			private long _ticks = TimeSpan.FromDays(1000).Ticks;
			public override long TimestampFrequency => TimeSpan.TicksPerSecond;
			public override long GetTimestamp() => _ticks;
			internal void Advance(TimeSpan by) => _ticks += by.Ticks;
		}

		private static HashSet<(int X, int Y)> Set(params (int, int)[] p) => p.ToHashSet();

		private static void Stage(RegionTilesetOutput output, int x, int y, StructureMesh structure, Action<string> recorded = null) {
			using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			drape.Erase(SKColors.Green);
			var record = recorded == null ? null : new Action<string, string, CancellationToken>((_, name, _) => recorded(name));
			output.StageRegion(x, y, Fixtures.Terrain((_, _) => 21, 20), drape, new RegionStructure(structure, false, null, record), CancellationToken.None);
		}

		private static List<List<string>> IndexContents(string index) {
			var nodes = new List<List<string>>();
			using var document = JsonDocument.Parse(File.ReadAllBytes(index));
			void Visit(JsonElement tile) {
				if (tile.TryGetProperty("content", out var c)) nodes.Add([c.GetProperty("uri").GetString()]);
				if (tile.TryGetProperty("contents", out var cs)) nodes.Add(cs.EnumerateArray().Select(e => e.GetProperty("uri").GetString()).ToList());
				if (tile.TryGetProperty("children", out var children)) foreach (var child in children.EnumerateArray()) Visit(child);
			}
			Visit(document.RootElement.GetProperty("root"));
			return nodes;
		}

		[Test]
		public void RegionsAndParentsPublishTwoContentsAndEveryNamedFileIsCompleteBeforeTheIndex() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			string recorded = null;
			Stage(output, 1000, 1000, StructureBakeTests.BoxMesh(100, 100, 21, 110, 108, 30), name => recorded = name);
			Stage(output, 1001, 1000, null);
			Assert.That(recorded, Does.Match(@"^1-1000-1000-structure-[0-9a-f]{16}\.glb$"), "the reuse record is written with the staged name");
			Assert.That(File.Exists(Index), Is.False);
			bool checkedOrder = false;
			output.BeforeIndexReplaced = nodes => {
				foreach (var entry in nodes.Values)
					foreach (string name in new[] { entry.Name, entry.Structure }.Where(n => n != null))
						Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(Folder3D, name))), Is.EqualTo(Tileset.HashOf(name)), name);
				Assert.That(File.Exists(Index), Is.False);
				checkedOrder = true;
			};
			output.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			Assert.That(checkedOrder, Is.True);
			var contents = IndexContents(Index);
			Assert.That(contents.Count(c => c.Count == 2), Is.EqualTo(2), "the region with structures and its parent");
			Assert.That(contents.Single(c => c[0].StartsWith("1-1000-1000-")), Is.EqualTo(new[] { output.Current[new NodeKey(1, 1000, 1000)].Name, recorded }));
			Assert.That(contents.Single(c => c[0].StartsWith("1-1001-1000-")), Has.Count.EqualTo(1), "a region without structures keeps one content");
			var parent = output.Current[new NodeKey(2, 1000, 1000)];
			Assert.That(parent.Structure, Does.Match(@"^2-1000-1000-structure-[0-9a-f]{16}\.glb$"));
			var composed = Glb.ReadStructure(File.ReadAllBytes(Path.Combine(Folder3D, parent.Structure)));
			var (min, max) = composed.HeightRange();
			Assert.That(min, Is.EqualTo(21).Within(0.6));
			Assert.That(max, Is.EqualTo(30).Within(0.6));
			Assert.That(Enumerable.Range(0, composed.VertexCount).All(v => composed.Colors[3 * v] == 200 && composed.Colors[3 * v + 1] == 100), Is.True, "children's colours");
			Assert.That(parent.MaxUp, Is.GreaterThanOrEqualTo(max), "the box covers the structure");
			// A restart reads both names back; a rebuild with nothing changed keeps every name.
			var again = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Assert.That(again.Current[new NodeKey(1, 1000, 1000)].Structure, Is.EqualTo(recorded));
			byte[] published = File.ReadAllBytes(Index);
			again.Commit(Set((1000, 1000), (1001, 1000)), true, true, null, CancellationToken.None);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
		}

		[Test]
		public void SupersededStructureFilesGoAfterRetentionAndStructureLikeOperatorFilesAreNeverTouched() {
			var clock = new ManualClock();
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16, Day, clock);
			Stage(output, 3, 4, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			output.Commit(Set((3, 4)), true, true, null, CancellationToken.None);
			string first = output.Current[new NodeKey(1, 3, 4)].Structure;
			string target = Path.Combine(_folder.FullName, "operator-target.glb");
			File.WriteAllText(target, "operator");
			var operatorNames = new Dictionary<string, Action<string>> {
				["1-6-6-structure-0123456789abcdef.glb"] = p => File.CreateSymbolicLink(p, target),
				["1-7-7-structure-0123456789abcdef.glb"] = p => Directory.CreateDirectory(p),
				["1-8-8-structure-0123456789abcdef.glb"] = p => File.WriteAllBytes(p, Array.Empty<byte>()),
				["1-9-9-structure-0123456789abcdef.glb"] = p => Assert.That(mkfifo(p, Convert.ToUInt32("644", 8)), Is.Zero),
				["1-5-5-structures-0123456789abcdef.glb"] = p => File.WriteAllText(p, "operator"),
			};
			foreach (var (name, make) in operatorNames) make(Path.Combine(Folder3D, name));
			// The structure changes: the old file is superseded, kept through retention, then removed.
			output.BeginUpdate();
			Stage(output, 3, 4, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 26));
			output.Commit(Set((3, 4)), true, false, null, CancellationToken.None);
			string second = output.Current[new NodeKey(1, 3, 4)].Structure;
			Assert.That(second, Is.Not.EqualTo(first));
			Assert.That(File.Exists(Path.Combine(Folder3D, first)), Is.True, "inside retention");
			clock.Advance(Day + TimeSpan.FromSeconds(1));
			output.BeginUpdate();
			output.Commit(Set((3, 4)), true, false, null, CancellationToken.None);
			Assert.That(File.Exists(Path.Combine(Folder3D, first)), Is.False);
			Assert.That(File.Exists(Path.Combine(Folder3D, second)), Is.True);
			foreach (string name in operatorNames.Keys) {
				string path = Path.Combine(Folder3D, name);
				Assert.That(File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null, Is.True, name);
			}
			Assert.That(File.ReadAllText(target), Is.EqualTo("operator"));
			// The structure goes away (nothing left to publish): the node is back to one content and the file is superseded.
			output.BeginUpdate();
			Stage(output, 3, 4, null);
			output.Commit(Set((3, 4)), true, false, null, CancellationToken.None);
			Assert.That(output.Current[new NodeKey(1, 3, 4)].Structure, Is.Null);
			Assert.That(IndexContents(Index).Single(), Has.Count.EqualTo(1));
		}

		[Test]
		public void CancellationKeepsTheOldTreeWithItsStructures() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			byte[] published = File.ReadAllBytes(Index);
			var files = Directory.GetFiles(Folder3D).Select(Path.GetFileName).OrderBy(n => n).ToArray();
			output.BeginUpdate();
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 29));
			using var cancelled = new CancellationTokenSource();
			cancelled.Cancel();
			Assert.Catch<OperationCanceledException>(() => output.Commit(Set((0, 0)), true, false, null, cancelled.Token));
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
			foreach (string name in files) Assert.That(File.Exists(Path.Combine(Folder3D, name)), Is.True, name);
			Assert.That(Directory.GetFiles(Folder3D, ".anax-*.tmp"), Is.Empty);
		}

		[Test]
		public async Task ABakeFailureKeepsThePublishedTileButCancellationPropagates() {
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16);
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			var published = output.Current[new NodeKey(1, 0, 0)];
			output.BeginUpdate();
			bool staged = await output.StageRegionAsync(0, 0, "r", _ => Task.FromException<(DirectBitmap, Terrain, RegionStructure)>(new TimeoutException("deadline")),
				CancellationToken.None);
			Assert.That(staged, Is.False);
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That(output.Current[new NodeKey(1, 0, 0)], Is.EqualTo(published));
			using var cancelled = new CancellationTokenSource();
			await Assert.CatchAsync<OperationCanceledException>(() => output.StageRegionAsync(0, 0, "r", ct => {
				cancelled.Cancel();
				ct.ThrowIfCancellationRequested();
				return Task.FromResult<(DirectBitmap, Terrain, RegionStructure)>(default);
			}, cancelled.Token));
		}

		// Startup reuse ----------------------------------------------------------------------------------------------------------------

		private sealed class Store : IDisposable {
			internal readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory("anax-processed-");
			internal readonly List<string> Warnings = new();
			internal readonly ProcessedRegionStore Value;
			internal Store() => Value = ProcessedRegionStore.TryOpen(Directory.FullName, Warnings.Add);
			public void Dispose() { Value.Dispose(); Directory.Delete(true); }
		}

		private static readonly Guid RegionId = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f");
		private static readonly Guid OtherRegionId = Guid.Parse("0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f");

		/// <summary>A baker, a tileset output and a store, with a helper that bakes (or reuses) and stages one region.</summary>
		private sealed class Reuse : IAsyncDisposable {
			internal readonly Store Store = new();
			internal readonly SculptRenderTests.Assets Assets = new();
			internal readonly TextureCache Cache;
			internal readonly RegionStructureBaker Baker;
			internal readonly RegionTilesetOutput Output;
			internal Reuse(string folder, int maxZoom = 1) {
				Cache = new TextureCache(Assets.Read);
				Baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), Cache), Store.Value, TimeSpan.FromMinutes(5));
				Output = new RegionTilesetOutput(folder, maxZoom, 16);
			}
			internal async Task<RegionStructure> Run(Guid region, int x, int y, Terrain terrain, IReadOnlyList<Prim> prims) {
				var structure = await Baker.BakeAsync(region, x, y, terrain, prims, Output.IsPublishedStructure, CancellationToken.None);
				using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
				Output.StageRegion(x, y, terrain, drape, structure, CancellationToken.None);
				return structure;
			}
			public async ValueTask DisposeAsync() { await Cache.DisposeAsync(); Store.Dispose(); }
		}

		[Test]
		public async Task AnUnchangedRegionReusesItsPublishedStructureAndAnyChangeRebakes() {
			await using var reuse = new Reuse(_folder.FullName);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var prims = new List<Prim> { StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)) };
			var first = await reuse.Run(RegionId, 0, 0, terrain, prims);
			Assert.That(first.Reused, Is.False);
			Assert.That(reuse.Baker.Baked, Is.EqualTo(1));
			var record = reuse.Store.Value.LoadStructureRecord(RegionId);
			Assert.That(record, Is.Not.Null);
			Assert.That(record.Name, Does.Match(@"^1-0-0-structure-[0-9a-f]{16}\.glb$"));
			Assert.That(record.Misses, Is.Empty);
			// Unchanged: reused, nothing baked.
			var second = await reuse.Run(RegionId, 0, 0, terrain, prims);
			Assert.That(second.Reused, Is.True);
			Assert.That(second.ReusedName, Is.EqualTo(record.Name));
			Assert.That(reuse.Baker.Baked, Is.EqualTo(1));
			// A moved prim, a terrain or water change: baked again.
			var moved = new List<Prim> { StructureBakeTests.Box(new Vector3(101, 100, 24), new Vector3(6, 6, 8)) };
			Assert.That((await reuse.Run(RegionId, 0, 0, terrain, moved)).Reused, Is.False);
			Assert.That((await reuse.Run(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20, 1), moved)).Reused, Is.False);
			Assert.That(reuse.Baker.Baked, Is.EqualTo(3));
			// The published file is gone: baked again even with the same key.
			File.Delete(Path.Combine(Folder3D, reuse.Store.Value.LoadStructureRecord(RegionId).Name));
			Assert.That((await reuse.Run(RegionId, 0, 0, Fixtures.Terrain((_, _) => 20, 1), moved)).Reused, Is.False);
			Assert.That(reuse.Baker.Baked, Is.EqualTo(4));
			// Nothing to publish is recorded as "none" and reused as none.
			var empty = await reuse.Run(RegionId, 0, 0, terrain, Array.Empty<Prim>());
			Assert.That(empty.Mesh, Is.Null);
			Assert.That(reuse.Store.Value.LoadStructureRecord(RegionId).Name, Is.Null);
			var emptyAgain = await reuse.Run(RegionId, 0, 0, terrain, Array.Empty<Prim>());
			Assert.That(emptyAgain.Reused, Is.True);
			Assert.That(emptyAgain.ReusedName, Is.Null);
			Assert.That(reuse.Store.Warnings, Is.Empty);
		}

		[Test]
		public async Task AMovedOrSwappedRegionIsBakedAtItsNewNodeAndNeverReusesAnotherNodesStructure() {
			await using var reuse = new Reuse(_folder.FullName);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var one = new List<Prim> { StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)) };
			var two = new List<Prim> { StructureBakeTests.Box(new Vector3(60, 60, 24), new Vector3(4, 4, 12)) };
			await reuse.Run(RegionId, 0, 0, terrain, one);
			await reuse.Run(OtherRegionId, 5, 0, terrain, two);
			reuse.Output.Commit(Set((0, 0), (5, 0)), true, true, null, CancellationToken.None);
			Assert.That(reuse.Baker.Baked, Is.EqualTo(2));
			// Moved from (0,0) to the empty (2,0): its prims and terrain are unchanged, but it is baked for its new node.
			reuse.Output.BeginUpdate();
			var moved = await reuse.Run(RegionId, 2, 0, terrain, one);
			Assert.That(moved.Reused, Is.False);
			Assert.That(reuse.Baker.Baked, Is.EqualTo(3));
			reuse.Output.Commit(Set((2, 0), (5, 0)), true, false, null, CancellationToken.None);
			Assert.That(reuse.Output.Current[new NodeKey(1, 2, 0)].Structure, Does.StartWith("1-2-0-structure-"));
			// A key that matches but names another node's file is not reused either (a record written before the position was in the key).
			string key = RegionStructureBaker.StructuresKey(RegionId, 5, 0, terrain, one);
			reuse.Store.Value.CommitStructureRecord(RegionId, key, reuse.Output.Current[new NodeKey(1, 2, 0)].Structure,
				bounds: new StructureBounds(Extent.Square(256), 20, 30));
			// Swapped: each region is now at the other's node; both are baked, and each node shows its new region.
			reuse.Output.BeginUpdate();
			Assert.That((await reuse.Run(RegionId, 5, 0, terrain, one)).Reused, Is.False);
			Assert.That((await reuse.Run(OtherRegionId, 2, 0, terrain, two)).Reused, Is.False);
			Assert.That(reuse.Baker.Baked, Is.EqualTo(5));
			reuse.Output.Commit(Set((2, 0), (5, 0)), true, false, null, CancellationToken.None);
			var atFive = Glb.ReadStructure(File.ReadAllBytes(Path.Combine(Folder3D, reuse.Output.Current[new NodeKey(1, 5, 0)].Structure)));
			Assert.That(atFive.HeightRange().Max, Is.EqualTo(28).Within(0.4), "region one's 8 m box, not region two's 12 m one");
		}

		[Test]
		public async Task OnlyMissedReadsThatNowGiveSomethingBlockReuse() {
			await using var reuse = new Reuse(_folder.FullName);
			var terrain = Fixtures.Terrain((_, _) => 20);
			// A permanent condition: an undecodable mesh. It is listed, repeated before the reuse, still gives nothing, and is reused.
			var junk = reuse.Assets.Add(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 49);
			var withJunk = new List<Prim> {
				StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)),
				MeshRenderTests.MeshPrim(junk.Id, 0, new Vector3(60, 60, 30), new Vector3(4, 4, 4), entry: StructureBakeTests.Solid(new Color4(0f, 1f, 0f, 1f))),
			};
			await reuse.Run(RegionId, 0, 0, terrain, withJunk);
			Assert.That(reuse.Store.Value.LoadStructureRecord(RegionId).Misses,
				Is.EqualTo(new[] { new AssetMiss(AssetMissKind.Mesh, junk.Id, Anaximander.Geometry.MeshSimplifier.BakeDetail) }));
			Assert.That((await reuse.Run(RegionId, 0, 0, terrain, withJunk)).Reused, Is.True, "a mesh that is still undecodable does not block reuse");
			Assert.That(reuse.Baker.Baked, Is.EqualTo(1));
			// An absent texture: listed; still absent, reused; once it appears, baked again.
			var texture = TextureDecodeTests.Asset("textures/solid-gray84.jp2");
			var textured = new List<Prim> { ShapeRenderTests.Prim(PrimShape.Box, new Vector3(100, 100, 24), new Vector3(6, 6, 8),
				entry: StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), texture.Id)) };
			var absent = await reuse.Run(RegionId, 0, 0, terrain, textured);
			Assert.That(absent.Record, Is.Not.Null);
			Assert.That(reuse.Store.Value.LoadStructureRecord(RegionId).Misses, Is.EqualTo(new[] { new AssetMiss(AssetMissKind.Texture, texture.Id, 0) }));
			Assert.That((await reuse.Run(RegionId, 0, 0, terrain, textured)).Reused, Is.True, "still absent: the output would not change");
			Assert.That(reuse.Baker.Baked, Is.EqualTo(2));
			reuse.Assets.Map[texture.Id] = texture;
			var appeared = await reuse.Run(RegionId, 0, 0, terrain, textured);
			Assert.That(appeared.Reused, Is.False, "the texture appeared: baked again");
			Assert.That(reuse.Store.Value.LoadStructureRecord(RegionId).Misses, Is.Empty);
			// A neighbour's prim that cannot reach the region and its margin is no input: its missing texture is never read or listed.
			var far = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(-100, 100, 24), new Vector3(6, 6, 8),
				entry: StructureBakeTests.Solid(new Color4(1f, 1f, 1f, 1f), Guid.NewGuid()));
			await reuse.Run(RegionId, 0, 0, terrain, [.. textured, far]);
			Assert.That(reuse.Store.Value.LoadStructureRecord(RegionId).Misses, Is.Empty);
			Assert.That(reuse.Store.Warnings, Is.Empty);
		}

		[Test]
		public async Task ReuseReReadsRunAsBakeReadsUnderOneDeadlineAndATimeoutBakes() {
			using var store = new Store();
			var texture = Guid.NewGuid();
			bool hang = false;
			await using var cache = new TextureCache(async (id, ct) => {
				if (id == texture && hang) await Task.Delay(Timeout.Infinite, ct);
				return null;
			});
			var baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), store.Value, TimeSpan.FromMilliseconds(300));
			var terrain = Fixtures.Terrain((_, _) => 20);
			// A record for a region with no prims whose only listed miss is a texture: the re-read is all the reuse check does.
			string key = RegionStructureBaker.StructuresKey(RegionId, 0, 0, terrain, []);
			store.Value.CommitStructureRecord(RegionId, key, null, [new AssetMiss(AssetMissKind.Texture, texture, 0)]);
			var reused = await baker.BakeAsync(RegionId, 0, 0, terrain, Array.Empty<Prim>(), _ => false, CancellationToken.None);
			Assert.That(reused.Reused, Is.True, "still absent");
			Assert.That(cache.BakeTextureReads, Is.EqualTo(1), "the re-read is a bake read, in the bake's share of the decoders");
			await cache.GetIfPresentAsync(texture, CancellationToken.None);
			Assert.That(cache.BakeTextureReads, Is.EqualTo(1), "a 2D read is not");
			// A re-read that does not finish within the deadline cannot confirm the miss: the region is baked, promptly.
			hang = true;
			var clock = System.Diagnostics.Stopwatch.StartNew();
			var baked = await baker.BakeAsync(RegionId, 0, 0, terrain, Array.Empty<Prim>(), _ => false, CancellationToken.None);
			Assert.That(baked.Reused, Is.False);
			Assert.That(baker.Baked, Is.EqualTo(1));
			Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "cut by the 300 ms deadline, not the 60 s read timeout");
			// The caller's cancellation still propagates.
			using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
			store.Value.CommitStructureRecord(RegionId, key, null, [new AssetMiss(AssetMissKind.Texture, texture, 0)]);
			var slow = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), store.Value, TimeSpan.FromMinutes(5));
			await Assert.CatchAsync<OperationCanceledException>(() => slow.BakeAsync(RegionId, 0, 0, terrain, Array.Empty<Prim>(), _ => false, cancelled.Token));
		}

		[Test]
		public async Task TheReadsBeforeTheBakeHonourTheRenderDeadline() {
			// The production bake's reads (terrain, prims, environment, lights and the adjacent terrains) run under the render
			// deadline. A database that accepts the connection and never answers is cut by the 300 ms deadline, not by its 60 s timeouts.
			var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
			listener.Start();
			var held = new List<System.Net.Sockets.TcpClient>();
			var accepting = Task.Run(async () => { try { while (true) held.Add(await listener.AcceptTcpClientAsync()); } catch (Exception) { } });
			try {
				int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
				var region = new Region($"Server=127.0.0.1;Port={port};Database=none;User ID=none;Password=none;Connection Timeout=60;Pooling=false", 60) {
					Id = RegionId, Location = new Vector2(0, 0), Size = new Vector2(256, 256),
				};
				await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
				var baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), null, TimeSpan.FromMilliseconds(300));
				var clock = System.Diagnostics.Stopwatch.StartNew();
				Assert.That(async () => await baker.BakeRegionAsync(region, 0, 0, StructureBake.AllNeighbours, _ => false, _ => false, CancellationToken.None),
					Throws.InstanceOf<TimeoutException>());
				Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)));
				Assert.That(baker.Baked, Is.Zero, "nothing was baked");
				// The caller's cancellation is not a deadline: it propagates as itself.
				var slow = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), null, TimeSpan.FromMinutes(5));
				using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
				await Assert.CatchAsync<OperationCanceledException>(() => slow.BakeRegionAsync(region, 0, 0, StructureBake.AllNeighbours, _ => false, _ => false,
					cancelled.Token));
			}
			finally {
				listener.Stop();
				await accepting;
				foreach (var client in held) client.Dispose();
			}
		}

		[Test]
		public void TheKeyCoversThePositionTheCodeVersionsAndOnlyPrimsThatCanReachTheRegion() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			string Key(IEnumerable<Prim> prims, int x = 0, int y = 0, string code = null) {
				var inputs = StructureBake.Inputs(prims, StructureBake.MaxPrimHeight(terrain));
				return code == null
					? StructureInputKey.Compute(x, y, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, inputs, CancellationToken.None)
					: StructureInputKey.Compute(code, x, y, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, inputs, CancellationToken.None);
			}
			var own = StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8));
			// A neighbour's prim far from the shared edge (the list holds the eight neighbours' prims, offset): its edits change nothing.
			var farBefore = StructureBakeTests.Box(new Vector3(-100, 100, 24), new Vector3(6, 6, 8));
			var farAfter = StructureBakeTests.Box(new Vector3(-120, 90, 30), new Vector3(9, 6, 8));
			string baseline = Key([own, farBefore]);
			Assert.That(Key([own, farAfter]), Is.EqualTo(baseline));
			Assert.That(Key([own]), Is.EqualTo(baseline));
			// One whose reach (its whole scale diagonal) touches the 8 m margin is an input.
			var nearBefore = StructureBakeTests.Box(new Vector3(-12, 100, 24), new Vector3(6, 6, 8));
			var nearAfter = StructureBakeTests.Box(new Vector3(-12.5f, 100, 24), new Vector3(6, 6, 8));
			Assert.That(Key([own, nearBefore]), Is.Not.EqualTo(baseline));
			Assert.That(Key([own, nearAfter]), Is.Not.EqualTo(Key([own, nearBefore])));
			// Plants and prims over the altitude bound are no inputs either.
			var high = StructureBakeTests.Box(new Vector3(100, 100, 400), new Vector3(6, 6, 8));
			Assert.That(Key([own, high]), Is.EqualTo(baseline));
			// The position and every code version are in the key.
			Assert.That(Key([own], 1, 0), Is.Not.EqualTo(baseline));
			Assert.That(Key([own], 0, 1), Is.Not.EqualTo(baseline));
			Assert.That(Key([own], code: StructureInputKey.CodeVersion), Is.EqualTo(baseline));
			Assert.That(Key([own], code: StructureInputKey.CodeVersion + " "), Is.Not.EqualTo(baseline));
			Assert.That(StructureInputKey.CodeVersion, Is.EqualTo(
				$"bake {StructureBake.BakeVersion}; geometry {StructureBake.GeometryVersion}; lighting {StructureBake.LightingVersion}; processor {TextureCache.ProcessedValuesVersion}"));
		}

		[Test]
		public async Task APbrFaceIsDrawnFromItsMaterialOrOmittedAndTheKeyCarriesThePbrVersionsOnlyWhenOneIsPresent() {
			var terrain = Fixtures.Terrain((_, _) => 20);
			var assets = new SculptRenderTests.Assets();
			var red = PbrScene.Material(assets, PbrScene.Json([1f, 0f, 0f, 1f], 0, 1));
			var missing = Guid.Parse("fedcba98-7654-3210-0123-456789abcdef");
			Prim Listed(Guid material, params byte[] faces) {
				var prim = StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8));
				Fixtures.Set(prim, "ExtraParams", ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue(faces.Select(f => (f, material)).ToArray()))));
				return prim;
			}
			var plain = StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8));
			var pbr = Listed(missing, 0, 1, 2, 3, 4, 5);
			// A PBR face whose material cannot be read is omitted in 3D as in 2D: no triangle of the box reaches the structure, while the same box
			// without the parameter has its six faces.
			var drawn = await StructureBakeTests.BakeAsync(terrain, [plain]);
			var omitted = await StructureBakeTests.BakeAsync(terrain, [pbr], assets);
			Assert.That(drawn.VertexCount, Is.GreaterThan(0));
			Assert.That(omitted, Is.Null, "every face of the box names a missing material, so nothing is baked");
			// Only the top face listed: the walls and the rest stay, the top goes.
			var topOnly = Listed(missing, 0);
			var partial = await StructureBakeTests.BakeAsync(terrain, [topOnly], assets);
			async Task<IReadOnlyList<SourceTriangle>> Triangles(Prim prim) {
				await using var cache = new TextureCache(assets.Read);
				return (await StructureBake.EmitAsync(new OBBRenderer(Fixtures.Config("."), cache), terrain, [prim], CancellationToken.None)).Triangles;
			}
			Assert.That(partial, Is.Not.Null, "the walls remain");
			Assert.That((await Triangles(topOnly)).Count, Is.GreaterThan(0).And.LessThan((await Triangles(plain)).Count), "only the top face's triangles are gone");
			// A readable material draws every face: the same triangles as the plain box, the base colour from the material's factor.
			var fromMaterial = await Triangles(Listed(red, 0, 1, 2, 3, 4, 5));
			Assert.That(fromMaterial.Count, Is.EqualTo((await Triangles(plain)).Count));
			Assert.That(fromMaterial.All(t => t.Sampler?.Pbr != null && !t.Emissive), Is.True, "every triangle carries the PBR sampler, none baked unshaded");
			var sample = fromMaterial[0].Sampler.Sample(fromMaterial[0].Sampler.Texture.Levels[0], fromMaterial[0].Ua.U, fromMaterial[0].Ua.V);
			Assert.That((sample.Red, sample.Green, sample.Blue, sample.Alpha), Is.EqualTo(((byte)255, (byte)0, (byte)0, (byte)255)), "white texel times the red factor");
			Assert.That(await StructureBakeTests.BakeAsync(terrain, [Listed(red, 0, 1, 2, 3, 4, 5)], assets), Is.Not.Null);

			// The PBR terms are written only when a PBR face is among the prims.
			static string Hex(Action<StructureInputKey.Writer> write) {
				using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
				write(new StructureInputKey.Writer(hash));
				return Convert.ToHexStringLower(hash.GetHashAndReset());
			}
			string empty = Hex(_ => { });
			Assert.That(Hex(w => StructureInputKey.WritePbrTerms(w, false)), Is.EqualTo(empty), "no PBR face: nothing is written");
			Assert.That(Hex(w => StructureInputKey.WritePbrTerms(w, true)), Is.Not.EqualTo(empty));
			Assert.That(Hex(w => StructureInputKey.WritePbrTerms(w, true)), Is.EqualTo(Hex(w => { w.Text("pbr"); w.Int(StructureBake.PbrGeometryVersion); w.Int(StructureBake.PbrLightingVersion); })));
			string Key(params Prim[] prims) => StructureInputKey.Compute(0, 0, (hx, hy) => terrain.GetBlendedHeight(hx, hy), terrain.WaterHeight, StructureBake.Inputs(prims, StructureBake.MaxPrimHeight(terrain)), CancellationToken.None);
			Assert.That(Key(pbr), Is.Not.EqualTo(Key(plain)));
			Assert.That(Key(plain, StructureBakeTests.Box(new Vector3(50, 50, 24), new Vector3(6, 6, 8))), Is.Not.EqualTo(Key(plain)));
			// A parameter whose only entry is no PBR face (face 45) is no PBR region: its key is the plain key with that prim's own bytes, written once.
			Assert.That(PbrFaceSet.HasAny(ExtraParamsLightTests.Blob((0x80, PbrWire.RenderMaterialValue((45, Guid.Parse("fedcba98-7654-3210-0123-456789abcdef")))))), Is.False);
			Assert.That(StructureBake.PbrGeometryVersion, Is.EqualTo(3), "ADR 0083 draws PBR faces and then those with data textures too"); Assert.That(StructureBake.PbrLightingVersion, Is.EqualTo(2), "ADR 0083 lights PBR texels by the PBR model");
		}

		[Test]
		public void TheInputReachCoversEveryParametricShape() {
			// The reach of an input is ReachFactor times the scale diagonal: it holds when no unit-scale vertex component passes ReachFactor.
			var mesher = new Anaximander.Geometry.ParametricMesher();
			var random = new Random(60);
			double worst = 0;
			for (int i = 0; i < 4000; ++i) {
				byte[] curves = [16, 32, 48, 128];
				var shape = new PrimShape {
					PCode = 9, PathCurve = curves[random.Next(curves.Length)], ProfileCurve = (byte)(random.Next(6) | random.Next(4) << 4),
					PathBegin = (ushort)random.Next(65536), PathEnd = (ushort)random.Next(65536), PathScaleX = (byte)random.Next(256),
					PathScaleY = (byte)random.Next(256), PathShearX = (byte)random.Next(256), PathShearY = (byte)random.Next(256),
					PathSkew = (sbyte)random.Next(-128, 128), PathRadiusOffset = (sbyte)random.Next(-128, 128), PathRevolutions = (byte)random.Next(256),
					PathTaperX = (sbyte)random.Next(-128, 128), PathTaperY = (sbyte)random.Next(-128, 128), PathTwist = (sbyte)random.Next(-128, 128),
					PathTwistBegin = (sbyte)random.Next(-128, 128), ProfileBegin = (ushort)random.Next(65536), ProfileEnd = (ushort)random.Next(65536),
					ProfileHollow = (ushort)random.Next(65536),
				};
				var mesh = mesher.GetMesh(shape, CancellationToken.None);
				if (mesh == null) continue;
				foreach (var vertex in mesh.Vertices)
					worst = Math.Max(worst, Math.Max(Math.Abs(vertex.Position.X), Math.Max(Math.Abs(vertex.Position.Y), Math.Abs(vertex.Position.Z))));
			}
			TestContext.Out.WriteLine($"largest unit-scale vertex component, random shapes: {worst:0.###}");
			Assert.That(worst, Is.GreaterThan(0.4).And.LessThanOrEqualTo(StructureBake.ReachFactor));
			// The known extremes explicitly (most random shapes are invalid and rejected): uncut boxes, cylinders, prisms and half
			// circles on a straight path at full taper, shear and twist; tori, tubes, rings and spheres at full hole size, radius offset,
			// revolutions, taper, skew, twist and hollow.
			int meshes = 0, refused = 0;
			double extreme = 0;
			void Measure(PrimShape shape) {
				// A degenerate combination the mesher refuses submits nothing, so it cannot pass the reach.
				var mesh = mesher.GetMesh(shape, CancellationToken.None);
				if (mesh == null) { ++refused; return; }
				++meshes;
				foreach (var vertex in mesh.Vertices)
					extreme = Math.Max(extreme, Math.Max(Math.Abs(vertex.Position.X), Math.Max(Math.Abs(vertex.Position.Y), Math.Abs(vertex.Position.Z))));
			}
			// Circle, square, triangle; the half circle (a sphere's profile) is only valid on a circular path.
			foreach (byte profile in new byte[] { 0, 1, 2, 5 }) {
				if (profile != 5) Measure(new PrimShape { PCode = 9, PathCurve = 16, ProfileCurve = profile, PathScaleX = 100, PathScaleY = 100 });
				if (profile != 5)
				foreach (byte scaleX in new byte[] { 0, 100, 200 }) foreach (byte scaleY in new byte[] { 0, 100, 200 })
				foreach (sbyte shearX in new sbyte[] { -50, 0, 50 }) foreach (sbyte shearY in new sbyte[] { -50, 0, 50 })
				foreach (sbyte twist in new sbyte[] { -100, 100 })
					Measure(new PrimShape { PCode = 9, PathCurve = 16, ProfileCurve = profile, PathScaleX = scaleX, PathScaleY = scaleY,
						PathShearX = unchecked((byte)shearX), PathShearY = unchecked((byte)shearY), PathTwist = twist, PathTwistBegin = (sbyte)-twist });
				foreach (byte scaleX in new byte[] { 0, 200 }) foreach (byte scaleY in new byte[] { 0, 200 })
				foreach (sbyte radius in new sbyte[] { -100, 100 }) foreach (byte revolutions in new byte[] { 0, 200 })
				foreach (sbyte taperX in new sbyte[] { -100, 100 }) foreach (sbyte taperY in new sbyte[] { -100, 100 })
				foreach (sbyte skew in new sbyte[] { -95, 95 }) foreach (sbyte twist in new sbyte[] { -100, 100 })
				foreach (ushort hollow in new ushort[] { 0, 47500 })
					Measure(new PrimShape { PCode = 9, PathCurve = 32, ProfileCurve = profile, PathScaleX = scaleX, PathScaleY = scaleY,
						PathRadiusOffset = radius, PathRevolutions = revolutions, PathTaperX = taperX, PathTaperY = taperY, PathSkew = skew,
						PathTwist = twist, ProfileHollow = hollow });
			}
			// The two worst shapes a search of 400,000 valid shapes and a local search found (1.68 and 1.90).
			Measure(new PrimShape { PCode = 9, PathCurve = 32, ProfileCurve = 49, PathScaleX = 0, PathScaleY = 0, PathRadiusOffset = 90, PathRevolutions = 160,
				PathTaperY = -1, PathSkew = -95, PathShearX = 50, PathShearY = unchecked((byte)(sbyte)-4), PathTwistBegin = -59, PathTwist = 28, ProfileHollow = 20916,
				PathBegin = 40995, PathEnd = 2235, ProfileBegin = 6421, ProfileEnd = 40220 });
			Measure(new PrimShape { PCode = 9, PathCurve = 32, ProfileCurve = 17, PathScaleX = 0, PathScaleY = 0, PathRevolutions = 184, PathTaperX = -1,
				PathTaperY = -1, PathShearX = unchecked((byte)(sbyte)-46), PathShearY = unchecked((byte)(sbyte)-40), PathTwistBegin = 91, PathTwist = 38,
				ProfileHollow = 25920, PathBegin = 43662, PathEnd = 3586, ProfileBegin = 12288, ProfileEnd = 35694 });
			TestContext.Out.WriteLine($"largest unit-scale vertex component, {meshes} extreme shapes ({refused} refused as degenerate): {extreme:0.###}");
			Assert.That(meshes, Is.GreaterThan(1500));
			Assert.That(extreme, Is.GreaterThanOrEqualTo(1.85).And.LessThanOrEqualTo(StructureBake.ReachFactor), "nothing passes the reach");
		}

		[Test]
		public void TheReuseRecordIsCheckedAndLeavesWithItsRegion() {
			using var store = new Store();
			string key = new string('a', 64);
			var misses = new[] { new AssetMiss(AssetMissKind.Texture, Guid.NewGuid(), 0), new AssetMiss(AssetMissKind.Sculpt, Guid.NewGuid(), AssetMiss.SculptArg(1, true, false, 32)) };
			var bounds = new StructureBounds(new Extent(-12.5, 0, 256, 263.25), 18.75, 41.5);
			store.Value.CommitStructureRecord(RegionId, key, "1-0-0-structure-0123456789abcdef.glb", misses, terrain: "1-0-0-fedcba9876543210.glb", bounds: bounds,
				structureError: 1.5);
			var loaded = store.Value.LoadStructureRecord(RegionId);
			Assert.That((loaded.Key, loaded.Name, loaded.Terrain), Is.EqualTo((key, "1-0-0-structure-0123456789abcdef.glb", "1-0-0-fedcba9876543210.glb")));
			Assert.That((loaded.Bounds, loaded.Error), Is.EqualTo(((StructureBounds?)bounds, 1.5)), "the extent and error, so a reuse reads no content back");
			Assert.Throws<ArgumentException>(() => store.Value.CommitStructureRecord(RegionId, key, "1-0-0-structure-0123456789abcdef.glb"), "a name needs its extent");
			Assert.That(loaded.Misses, Is.EqualTo(misses));
			Assert.That(AssetMiss.SplitSculptArg(loaded.Misses[1].Arg), Is.EqualTo(((byte)1, true, false, 32)));
			Assert.Throws<ArgumentException>(() => store.Value.CommitStructureRecord(RegionId, "ABC", null));
			Assert.Throws<ArgumentException>(() => store.Value.CommitStructureRecord(RegionId, key, null,
				Enumerable.Range(0, AssetMisses.MaxRecorded + 1).Select(_ => new AssetMiss(AssetMissKind.Texture, Guid.NewGuid(), 0)).ToArray()));
			string path = Path.Combine(store.Directory.FullName, $"{RegionId:D}.structure3d");
			// Another region's record under this name, or a damaged one: ignored with a warning; an older format is ignored quietly.
			File.WriteAllText(path, $"anaximander-structure3d 4\n{Guid.Empty:D}\n{key}\nnone\nnone\nnone\n0\n");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null);
			File.WriteAllText(path, "garbage");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null);
			File.WriteAllText(path, $"anaximander-structure3d 4\n{RegionId:D}\n{key}\nnone\nnone\nnone\n1\nTexture nonsense 0\n");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null);
			File.WriteAllText(path, $"anaximander-structure3d 4\n{RegionId:D}\n{key}\nnone\n1-0-0-structure-0123456789abcdef.glb\n0 0 256 256 20\n0\n");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null, "a malformed extent");
			Assert.That(store.Warnings, Has.Count.EqualTo(4));
			File.WriteAllText(path, $"anaximander-structure3d 3\n{RegionId:D}\n{key}\nnone\nnone\n0\n");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null, "the first format of ADR 0063 is ignored quietly");
			Assert.That(store.Warnings, Has.Count.EqualTo(4));
			File.WriteAllText(path, $"anaximander-structure3d 1\n{RegionId:D}\n{key}\nnone\n");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null);
			File.WriteAllText(path, $"anaximander-structure3d 2\n{RegionId:D}\n{key}\nnone\n0\n");
			Assert.That(store.Value.LoadStructureRecord(RegionId), Is.Null, "the format of ADR 0060 is ignored quietly");
			Assert.That(store.Value.LoadStructureRecord(Guid.NewGuid()), Is.Null, "no record is not a warning");
			Assert.That(store.Warnings, Has.Count.EqualTo(4));
			// Member cleanup removes a non-member's record and keeps a member's.
			store.Value.CommitStructureRecord(RegionId, key, null);
			var other = Guid.NewGuid();
			store.Value.CommitStructureRecord(other, key, null);
			File.WriteAllText(Path.Combine(store.Directory.FullName, "notes.structure3d"), "operator");
			store.Value.RemoveExcept(new HashSet<Guid> { RegionId });
			Assert.That(File.Exists(path), Is.True);
			Assert.That(File.Exists(Path.Combine(store.Directory.FullName, $"{other:D}.structure3d")), Is.False);
			Assert.That(File.Exists(Path.Combine(store.Directory.FullName, "notes.structure3d")), Is.True);
		}

		[Test]
		public void ARecordThatCannotBeWrittenLeavesTheTileStaged() {
			var output = new RegionTilesetOutput(_folder.FullName, 1, 16);
			using var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
			var structure = new RegionStructure(StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25), false, null,
				(_, _, _) => throw new ObjectDisposedException("store"));
			output.StageRegion(0, 0, Fixtures.Terrain((_, _) => 21, 20), drape, structure, CancellationToken.None);
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			Assert.That(output.Current[new NodeKey(1, 0, 0)].Structure, Does.StartWith("1-0-0-structure-"));
		}

		// Parents ----------------------------------------------------------------------------------------------------------------------------

		[Test]
		public void AFailingOrSlowParentBakeIsIsolatedToItsNodeAndTheCommitGoesOn() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16) { StructureDeadline = TimeSpan.FromMinutes(1) };
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			Stage(output, 2, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			output.Commit(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None);
			string publishedA = output.Current[new NodeKey(2, 0, 0)].Structure, publishedB = output.Current[new NodeKey(2, 2, 0)].Structure;
			Assert.That(publishedA, Is.Not.Null);
			// Node 2-0-0 now fails every time (a defect), node 2-2-0 bakes; both regions changed.
			output.BeforeParentBake = (node, _) => { if (node == new NodeKey(2, 0, 0)) throw new InvalidOperationException("defect"); };
			output.BeginUpdate();
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 27));
			Stage(output, 2, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 27));
			var result = output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None);
			Assert.That(result.Failed, Is.False, "the commit is not deferred");
			Assert.That(output.Current[new NodeKey(1, 0, 0)].Structure, Is.Not.Null, "the region tile is published");
			Assert.That(output.Current[new NodeKey(2, 0, 0)].Structure, Is.EqualTo(publishedA), "the failing node keeps its published structure");
			Assert.That(output.Current[new NodeKey(2, 2, 0)].Structure, Is.Not.EqualTo(publishedB), "the other node is rebuilt");
			Assert.That(File.Exists(Path.Combine(Folder3D, publishedA)), Is.True);
			Assert.That(output.Current[new NodeKey(2, 0, 0)].StaleStructure, Is.True, "marked, so it is never kept as unchanged");
			Assert.That(output.Current[new NodeKey(2, 0, 0)].StructureFailures, Is.EqualTo(1));
			// A second failure in a row: the node is published with terrain only, and the count goes on.
			output.BeginUpdate();
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 26));
			Assert.That(output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None).Failed, Is.False);
			var dropped = output.Current[new NodeKey(2, 0, 0)];
			Assert.That((dropped.Structure, dropped.StaleStructure, dropped.StructureFailures), Is.EqualTo(((string)null, false, 2)), "terrain only");
			Assert.That(dropped.Name, Does.StartWith("2-0-0-"), "its terrain is still published");
			Assert.That(File.ReadAllText(Index), Does.Match("\"structureFailures\":\\s*2"));
			// The caller's cancellation is never a failure: the count is unchanged.
			using (var stop = new CancellationTokenSource()) {
				output.BeforeParentBake = (node, _) => { if (node == new NodeKey(2, 0, 0)) stop.Cancel(); };
				output.BeginUpdate();
				Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
				Assert.Catch<OperationCanceledException>(() => output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, stop.Token));
				Assert.That(output.Current[new NodeKey(2, 0, 0)].StructureFailures, Is.EqualTo(2));
			}
			// A success clears the count (here the next start, the defect gone, rebuilds the node); a first failure keeps a structure again.
			output = new RegionTilesetOutput(_folder.FullName, 2, 16) { StructureDeadline = TimeSpan.FromMinutes(1) };
			Assert.That(output.Current[new NodeKey(2, 0, 0)].StructureFailures, Is.EqualTo(2), "the count is read back from the index");
			output.CommitOrDefer(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None);
			Assert.That(output.Current[new NodeKey(2, 0, 0)].Structure, Is.Not.Null);
			Assert.That(output.Current[new NodeKey(2, 0, 0)].StructureFailures, Is.Zero);
			// A slow parent passes the deadline (a restarted process with a short one): the same isolation, and later updates keep publishing.
			output = new RegionTilesetOutput(_folder.FullName, 2, 16) { StructureDeadline = TimeSpan.FromMilliseconds(200) };
			bool waited = false;
			output.BeforeParentBake = (node, ct) => {
				if (node != new NodeKey(2, 2, 0)) return;
				waited = true;
				try { Task.Delay(Timeout.Infinite, ct).Wait(CancellationToken.None); } catch (AggregateException e) when (e.InnerException is TaskCanceledException) { }
				ct.ThrowIfCancellationRequested();
			};
			string keptB = output.Current[new NodeKey(2, 2, 0)].Structure;
			Stage(output, 2, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 29));
			var slow = output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, CancellationToken.None);
			Assert.That(slow.Failed, Is.False);
			Assert.That(waited, Is.True);
			Assert.That(output.Current[new NodeKey(2, 2, 0)].Structure, Is.EqualTo(keptB), "kept past the deadline");
			Assert.That((output.Current[new NodeKey(2, 2, 0)].StaleStructure, output.Current[new NodeKey(2, 2, 0)].StructureFailures), Is.EqualTo((true, 1)));
			Assert.That(new RegionTilesetOutput(_folder.FullName, 2, 16).Current[new NodeKey(2, 2, 0)].StaleStructure, Is.True, "the mark is read back from the index");
			string region = output.Current[new NodeKey(1, 2, 0)].Structure;
			Assert.That(Glb.ReadStructure(File.ReadAllBytes(Path.Combine(Folder3D, region))).HeightRange().Max, Is.EqualTo(29).Within(0.01));
			// The next start (a full rebuild, the delay gone) rebuilds the kept structure instead of keeping it, and clears the marks.
			output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			output.CommitOrDefer(Set((0, 0), (2, 0)), true, true, null, CancellationToken.None);
			Assert.That(output.Current[new NodeKey(2, 2, 0)].Structure, Is.Not.EqualTo(keptB));
			Assert.That(output.Current.Values.Any(e => e.StaleStructure || e.StructureFailures > 0), Is.False);
			Assert.That(File.ReadAllText(Index), Does.Not.Contain("structureFailures").And.Not.Contain("staleStructure"));
			// A caller's cancellation still propagates.
			using var cancelled = new CancellationTokenSource();
			output.BeforeParentBake = (_, _) => cancelled.Cancel();
			output.BeginUpdate();
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 30));
			Assert.Catch<OperationCanceledException>(() => output.CommitOrDefer(Set((0, 0), (2, 0)), true, false, null, cancelled.Token));
		}

		[Test]
		public void AParentWhoseChildrenAreUnchangedKeepsItsStructureEvenInAFullRebuild() {
			var output = new RegionTilesetOutput(_folder.FullName, 3, 16);
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			Stage(output, 1, 0, StructureBakeTests.BoxMesh(30, 10, 21, 40, 20, 26));
			output.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			var before = output.Current.Where(e => e.Key.Zoom > 1).ToDictionary(e => e.Key, e => e.Value.Structure);
			Assert.That(before.Values, Has.All.Not.Null);
			// A restart: a full rebuild with nothing changed bakes no parent and keeps every name.
			var restarted = new RegionTilesetOutput(_folder.FullName, 3, 16);
			var baked = new List<NodeKey>();
			restarted.BeforeParentBake = (node, _) => baked.Add(node);
			restarted.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			Assert.That(baked, Is.Empty);
			Assert.That(restarted.Current.Where(e => e.Key.Zoom > 1).ToDictionary(e => e.Key, e => e.Value.Structure), Is.EqualTo(before));
			// One child changes: its ancestors are baked again.
			restarted.BeginUpdate();
			Stage(restarted, 1, 0, StructureBakeTests.BoxMesh(30, 10, 21, 40, 20, 28));
			restarted.Commit(Set((0, 0), (1, 0)), true, false, null, CancellationToken.None);
			Assert.That(baked, Is.EqualTo(new[] { new NodeKey(2, 0, 0), new NodeKey(3, 0, 0) }));
			// An index written by another bake version: every parent is baked again.
			File.WriteAllText(Index, File.ReadAllText(Index).Replace(Tileset.Version, "anaximander-structures-0"));
			var older = new RegionTilesetOutput(_folder.FullName, 3, 16);
			baked.Clear();
			older.BeforeParentBake = (node, _) => baked.Add(node);
			older.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			Assert.That(baked, Has.Count.EqualTo(2));
		}

		[Test]
		public void ParentsAreClusteredDeterministicallyWithMeanColoursAndEdgesKept() {
			StructureBake.ParentPart Part(StructureMesh mesh, double east = 0, double north = 0) => new(mesh, east, north);
			// Two boxes on the zoom 2 node's west and east edges (children at east 0 and 256): their edge faces stay exactly on the edges.
			var west = StructureBakeTests.BoxMesh(0, 10, 21, 20, 20, 25);
			var east = StructureBakeTests.BoxMesh(236, 10, 21, 256, 20, 25);
			var parent = StructureBake.BakeParent([Part(west), Part(east, 256)], 2, CancellationToken.None);
			Assert.That(parent, Is.Not.Null);
			// Distinct positions: a textured content splits its vertices at chart seams (ADR 0063).
			var xs = Enumerable.Range(0, parent.VertexCount).Select(v => (parent.Positions[3 * v], parent.Positions[3 * v + 1], parent.Positions[3 * v + 2])).Distinct()
				.Select(p => p.Item1).ToList();
			Assert.That(xs.Count(x => x == 0), Is.EqualTo(4), "the west face's corners, exactly on the edge");
			Assert.That(xs.Count(x => x == 512), Is.EqualTo(4), "the east face's corners");
			Assert.That(xs.Where(x => Math.Abs(x) < 0.01 || Math.Abs(x - 512) < 0.01), Has.All.Matches<double>(x => x == 0 || x == 512));
			Assert.That(Glb.WriteStructure(StructureBake.BakeParent([Part(west), Part(east, 256)], 2, CancellationToken.None)), Is.EqualTo(Glb.WriteStructure(parent)),
				"the same input gives the same bytes");
			// Coincident boxes from two children: each cell's vertices merge, the repeated triangles are dropped, and the texels take the first
			// child's colour (the transfer's tie goes to the lower child face, ADR 0063).
			var one = StructureBake.BakeParent([Part(StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25))], 2, CancellationToken.None);
			var merged = StructureBake.BakeParent([Part(StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25)),
				Part(StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25, 0, 0, 0))], 2, CancellationToken.None);
			Assert.That(merged.TriangleCount, Is.EqualTo(one.TriangleCount));
			Assert.That(Enumerable.Range(0, merged.VertexCount).Select(v => (merged.Colors[3 * v], merged.Colors[3 * v + 1], merged.Colors[3 * v + 2])),
				Has.All.EqualTo((one.Colors[0], one.Colors[1], one.Colors[2])));
			// A box smaller than a cell collapses to one point: nothing is left.
			Assert.That(StructureBake.BakeParent([Part(StructureBakeTests.BoxMesh(10.1, 10.1, 21.1, 10.2, 10.2, 21.2))], 2, CancellationToken.None), Is.Null);
		}

		[Test]
		public void AParentKeepsASheetsOtherSideOnlyNextToItsBorder() {
				// A slab thinner than a parent's cell (0.5 m at zoom 2) clusters into two opposite copies of its top. Away from the
			// border the double-sided material shows one copy from both sides, so the other is dropped; next to a border both are kept, so the
			// border edges keep the parity of their uses for the next level's rim test (an edge used once is a rim edge).
			static StructureMesh Top(StructureMesh mesh, double z) => new(mesh.Positions, mesh.Colors, Enumerable.Range(0, mesh.TriangleCount)
				.Where(t => Enumerable.Range(0, 3).All(k => mesh.Positions[3 * mesh.Indices[3 * t + k] + 2] == z))
				.SelectMany(t => new[] { mesh.Indices[3 * t], mesh.Indices[3 * t + 1], mesh.Indices[3 * t + 2] }).ToArray());
			static StructureMesh Parent(StructureMesh mesh) => StructureBake.BakeParent([new StructureBake.ParentPart(mesh, 0, 0)], 2, CancellationToken.None);
			// The parent's triangles as corner positions, and its edges' uses (by position: an atlas splits vertices at its chart seams).
			static List<(double, double, double)[]> Corners(StructureMesh mesh) => Enumerable.Range(0, mesh.TriangleCount).Select(t => Enumerable.Range(0, 3)
				.Select(k => { int v = mesh.Indices[3 * t + k]; return (mesh.Positions[3 * v], mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2]); }).ToArray()).ToList();
			static bool Reversed((double, double, double)[] a, (double, double, double)[] b) =>
				Enumerable.Range(0, 3).Any(r => a[0] == b[r] && a[1] == b[(r + 2) % 3] && a[2] == b[(r + 1) % 3]);
			var inside = Corners(Parent(StructureBakeTests.BoxMesh(100, 100, 21, 110, 110, 21.1)));
			Assert.That(inside, Has.Count.EqualTo(Parent(Top(StructureBakeTests.BoxMesh(100, 100, 21, 110, 110, 21.1), 21.1)).TriangleCount), "inside: one copy");
			Assert.That(inside.Any(a => inside.Any(b => Reversed(a, b))), Is.False);
			// The copy kept is the one facing up (the top, with its colour and light), whichever comes first: BoxMesh lists the
			// bottom first; reversed, the top comes first. A vertical sheet keeps its first copy.
			static double Nz((double X, double Y, double Z)[] t) => (t[1].X - t[0].X) * (t[2].Y - t[0].Y) - (t[1].Y - t[0].Y) * (t[2].X - t[0].X);
			static double Nx((double X, double Y, double Z)[] t) => (t[1].Y - t[0].Y) * (t[2].Z - t[0].Z) - (t[1].Z - t[0].Z) * (t[2].Y - t[0].Y);
			static StructureMesh Backwards(StructureMesh mesh) => new(mesh.Positions, mesh.Colors,
				Enumerable.Range(0, mesh.TriangleCount).Reverse().SelectMany(t => new[] { mesh.Indices[3 * t], mesh.Indices[3 * t + 1], mesh.Indices[3 * t + 2] }).ToArray());
			Assert.That(inside.Select(Nz), Has.All.GreaterThan(0), "the top is kept, not the ceiling");
			Assert.That(Corners(Parent(Backwards(StructureBakeTests.BoxMesh(100, 100, 21, 110, 110, 21.1)))).Select(Nz), Has.All.GreaterThan(0),
				"in either order");
			var wall = Corners(Parent(StructureBakeTests.BoxMesh(100, 100, 21, 100.1, 110, 31)));
			Assert.That(wall, Is.Not.Empty);
			Assert.That(inside, Is.Not.Empty);
			Assert.That(wall.Select(Nx), Has.All.LessThan(0), "a vertical sheet keeps its first copy (BoxMesh lists the west face first)");
			Assert.That(Corners(Parent(Backwards(StructureBakeTests.BoxMesh(100, 100, 21, 100.1, 110, 31)))).Select(Nx), Has.All.GreaterThan(0));
			var border = Corners(Parent(StructureBakeTests.BoxMesh(0, 100, 21, 10, 110, 21.1)));
			var uses = border.SelectMany(t => Enumerable.Range(0, 3).Select(k => (t[k], t[(k + 1) % 3])))
				.Where(e => e.Item1.Item1 == 0 && e.Item2.Item1 == 0).GroupBy(e => e.Item1.CompareTo(e.Item2) < 0 ? e : (e.Item2, e.Item1)).ToList();
			Assert.That(uses, Is.Not.Empty, "the slab has edges along the border line");
			Assert.That(uses.Select(g => g.Count()), Has.All.EqualTo(2), "next to the border both copies stay: no border edge is open");
		}


		[Test]
		public async Task ABakeOverItsBudgetIsBakedAgainCoarserUntilItFits() {
			// A region: with a 16 MiB budget the 0.25 m bake passes a stop line; the baker bakes it again coarser instead of dropping it.
			var small = StructureLimits.For(16 << 20);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var prims = new List<Prim> { StructureBakeTests.Box(new Vector3(100, 100, 28), new Vector3(16, 16, 16)) };
			await using var cache = new TextureCache(new SculptRenderTests.Assets().Read);
			var renderer = new OBBRenderer(Fixtures.Config("."), cache);
			var sources = await StructureBake.EmitAsync(renderer, terrain, prims, StructureBake.RegionVoxel, small, CancellationToken.None);
			Assert.Throws<StructureLimitException>(() => StructureBake.BakeRegion(sources.Triangles, (x, y) => 20, 0, 0, small, CancellationToken.None));
			var coarse = await new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), small).BakeAsync(RegionId, 0, 0, terrain, prims, _ => false, CancellationToken.None);
			Assert.That(coarse.Mesh, Is.Not.Null, "baked coarser, not dropped");
			Assert.That(coarse.Mesh.HeightRange().Max, Is.EqualTo(36).Within(2.0));
			// It carries the error of its voxel, which its content file keeps.
			var levels = Enumerable.Range(1, StructureBake.MaxRegionCoarsening).Select(l => StructureBake.CoarseningError(StructureBake.RegionVoxel * (1 << l)));
			Assert.That(levels, Has.Member(coarse.Mesh.Error));
			Assert.That(Glb.ReadStructure(Glb.WriteStructure(coarse.Mesh)).Error, Is.EqualTo(coarse.Mesh.Error));
			var fine = await new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5)).BakeAsync(RegionId, 0, 0, terrain, prims, _ => false, CancellationToken.None);
			Assert.That(fine.Mesh.HeightRange().Max, Is.EqualTo(36).Within(0.4));
			Assert.That(fine.Mesh.Error, Is.Zero);
			Assert.That(Glb.ReadStructure(Glb.WriteStructure(fine.Mesh)).Error, Is.Zero, "a content at its own voxel has no error in its file");
			Assert.That(System.Text.Encoding.UTF8.GetString(Glb.WriteStructure(fine.Mesh)), Does.Not.Contain("geometricError"));
			// A parent: a 50 m sheet of 80,000 triangles clusters at 0.5 m with the production budget, and at 1 m with one that leaves 4 MiB.
			var sheet = Sheet(200, 0.25, 10, 10, 30);
			long sheetBytes = (long)sheet.Positions.Length * 8 + sheet.Colors.Length + (long)sheet.Indices.Length * 4 + (long)sheet.VertexCount * 4;
			(List<string> Phases, StructureBake.ParentBake Bake) Phases(StructureLimits limits) {
				var phases = new List<string>();
				var bake = StructureBake.BakeParent([new StructureBake.ParentPart(sheet, 0, 0)], 2, limits, CancellationToken.None,
					new BakeMeasurement { Phase = (phase, _) => phases.Add(phase) });
				Assert.That(bake.Mesh, Is.Not.Null);
				return (phases, bake);
			}
			var production = Phases(StructureLimits.Production);
			Assert.That(production.Phases, Has.Some.StartsWith("clustering at 0.5 m"));
			Assert.That((production.Bake.Cell, production.Bake.Passed, production.Bake.Mesh.Error), Is.EqualTo((0.5, (string)null, 0d)));
			var tight = Phases(StructureLimits.For(sheetBytes + (4 << 20)));
			Assert.That(tight.Phases, Has.Some.StartsWith("clustering at 1 m"));
			Assert.That(tight.Bake.Cell, Is.EqualTo(1));
			Assert.That(tight.Bake.Passed, Does.Contain("0.5 m"));
			Assert.That(tight.Bake.Mesh.Error, Is.EqualTo(StructureBake.CoarseningError(1)), "the error of its cell");
		}

		private static string[] CaptureWarnings(Action action) {
			var repository = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository(typeof(RegionTilesetOutput).Assembly);
			var appender = new log4net.Appender.MemoryAppender();
			var logger = (log4net.Repository.Hierarchy.Logger)log4net.LogManager.GetLogger(typeof(RegionTilesetOutput).Assembly, typeof(RegionTilesetOutput)).Logger;
			var level = logger.Level; var root = repository.Root; var rootLevel = root.Level; var configured = repository.Configured;
			logger.Level = log4net.Core.Level.Warn;
			appender.ActivateOptions(); root.AddAppender(appender); root.Level = log4net.Core.Level.Warn; repository.Configured = true; repository.RaiseConfigurationChanged(EventArgs.Empty);
			try { action(); return appender.GetEvents().Select(e => e.RenderedMessage).ToArray(); }
			finally { root.RemoveAppender(appender); root.Level = rootLevel; logger.Level = level; repository.Configured = configured; }
		}

		private Dictionary<string, (double Error, double? StructureError)> IndexErrors() {
			var errors = new Dictionary<string, (double, double?)>();
			using var document = JsonDocument.Parse(File.ReadAllBytes(Index));
			void Visit(JsonElement tile) {
				string name = tile.TryGetProperty("content", out var c) ? c.GetProperty("uri").GetString()
					: tile.TryGetProperty("contents", out var cs) ? cs[0].GetProperty("uri").GetString() : "root";
				double? structureError = tile.TryGetProperty("extras", out var extras) && extras.GetProperty("anaximander").TryGetProperty("structureError", out var e)
					? e.GetDouble() : null;
				errors[name == "root" ? name : string.Join('-', name.Split('-').Take(3))] = (tile.GetProperty("geometricError").GetDouble(), structureError);
				if (tile.TryGetProperty("children", out var children)) foreach (var child in children.EnumerateArray()) Visit(child);
			}
			Visit(document.RootElement.GetProperty("root"));
			return errors;
		}

		[Test]
		public void ACoarsenedTilePublishesTheErrorOfItsCellNeverBelowItsZoomsOrItsChildrens() {
			// A region baked coarser (its content carries the error) and one at its own voxel; the parent clusters at its own cell.
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16);
			var box = StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25);
			var coarse = new StructureMesh(box.Positions, box.Colors, box.Indices) { Error = StructureBake.CoarseningError(8) };
			Stage(output, 0, 0, coarse);
			Stage(output, 1, 0, StructureBakeTests.BoxMesh(30, 10, 21, 40, 20, 26));
			output.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			var errors = IndexErrors();
			Assert.That(errors["1-0-0"], Is.EqualTo((24d, (double?)24)), "a leaf's error is its content's");
			Assert.That(errors["1-1-0"], Is.EqualTo((0d, (double?)null)), "a leaf at its own voxel keeps 0");
			Assert.That(errors["2-0-0"].Error, Is.EqualTo(24), "at least its child's, above its zoom's 16 m");
			Assert.That(errors["root"].Error, Is.EqualTo(48));
			Assert.That(output.Current[new NodeKey(1, 0, 0)].StructureError, Is.EqualTo(24));
			// A reused region structure keeps its error (it is in the content file); a restart reads it back and changes nothing.
			string name = output.Current[new NodeKey(1, 0, 0)].Structure;
			output.BeginUpdate();
			using (var drape = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul))) {
				drape.Erase(SKColors.Green);
				output.StageRegion(0, 0, Fixtures.Terrain((_, _) => 21, 20), drape, new RegionStructure(null, true, name, null) {
					ReusedBounds = coarse.Bounds(), ReusedError = coarse.Error,
				}, CancellationToken.None);
			}
			byte[] published = File.ReadAllBytes(Index);
			output.Commit(Set((0, 0), (1, 0)), true, false, null, CancellationToken.None);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
			var restarted = new RegionTilesetOutput(_folder.FullName, 2, 16);
			Assert.That(restarted.Current[new NodeKey(1, 0, 0)].StructureError, Is.EqualTo(24));
			restarted.Commit(Set((0, 0), (1, 0)), true, true, null, CancellationToken.None);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));

			// A parent whose clustering passes a forced small budget: clustered at 8 m cells, its own error 24 m, with a warning naming the cell.
			_folder.Delete(true);
			_folder.Create();
			var sheet = Sheet(200, 0.25, 10, 10, 30);
			var stored = Glb.ReadStructure(Glb.WriteStructure(sheet));
			long sheetBytes = (long)stored.Positions.Length * 8 + stored.Colors.Length + (long)stored.Indices.Length * 4 + (long)stored.VertexCount * 4;
			var tight = new RegionTilesetOutput(_folder.FullName, 2, 16) { ParentLimits = StructureLimits.For(sheetBytes + 100_000) };
			Stage(tight, 0, 0, sheet);
			var warnings = CaptureWarnings(() => tight.Commit(Set((0, 0)), true, true, null, CancellationToken.None));
			Assert.That(warnings, Has.Some.Contains("node 2-0-0 clustered with 8 m cells").And.Contains("24 m"));
			errors = IndexErrors();
			Assert.That(errors["2-0-0"], Is.EqualTo((24d, (double?)24)));
			Assert.That(errors["1-0-0"], Is.EqualTo((0d, (double?)null)));
			var parent = tight.Current[new NodeKey(2, 0, 0)];
			Assert.That(Glb.ReadStructure(File.ReadAllBytes(Path.Combine(Folder3D, parent.Structure))).Error, Is.EqualTo(24));
			// Kept on a restart with the production budget (its children are unchanged), error and all.
			published = File.ReadAllBytes(Index);
			new RegionTilesetOutput(_folder.FullName, 2, 16).Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			Assert.That(File.ReadAllBytes(Index), Is.EqualTo(published));
			// At its own cell a parent keeps its zoom's error, and a small child error does not lower it.
			var nodes = new Dictionary<NodeKey, TileEntry> {
				[new NodeKey(1, 0, 0)] = new TileEntry("1-0-0-0000000000000000.glb", 0, 1, "1-0-0-structure-0000000000000000.glb", StructureError: 1.5),
				[new NodeKey(2, 0, 0)] = new TileEntry("2-0-0-0000000000000000.glb", 0, 1, "2-0-0-structure-0000000000000000.glb", StructureError: 1.5),
			};
			Assert.That(Tileset.GeometricErrors(nodes), Is.EqualTo(new Dictionary<NodeKey, double> { [new NodeKey(1, 0, 0)] = 1.5, [new NodeKey(2, 0, 0)] = 16 }));
			Assert.That(Tileset.Read(Tileset.Write(nodes, 2))[new NodeKey(2, 0, 0)].StructureError, Is.EqualTo(1.5));
		}

		[Test]
		public void NeighbouringParentsGiveTheirSharedEdgeVerticesIdenticalPositions() {
			// Five vertices of one edge cell (zoom 2, 0.5 m cells), met in opposite orders by the two parents: summed as doubles their means
			// differ in the last bit; the fixed-point sums give both parents the same position.
			double[] ys = [10.011, 10.41, 10.273, 10.315, 10.091];
			double forward = 0, backward = 0;
			foreach (double y in ys) forward += y;
			foreach (double y in ys.Reverse()) backward += y;
			Assert.That(forward / ys.Length, Is.Not.EqualTo(backward / ys.Length), "the orders give different double means");
			// One triangle per vertex: the edge vertex and two interior ones 5 m in, in cells of their own.
			StructureMesh Fan(double edge, double inward, IEnumerable<int> order) {
				var positions = new List<double>();
				var indices = new List<int>();
				foreach (int k in order) {
					int v = positions.Count / 3;
					positions.AddRange([edge, ys[k], 30.2, edge + inward, 10 + 3 * k, 30.2, edge + inward, 10 + 3 * k, 35.2]);
					indices.AddRange(inward > 0 ? [v, v + 1, v + 2] : [v, v + 2, v + 1]);
				}
				var colours = new byte[positions.Count];
				Array.Fill(colours, (byte)90);
				return new StructureMesh(positions.ToArray(), colours, indices.ToArray());
			}
			// Parent (2, 0, 0): its east child (east 256) has the vertices on x = 256, the parent's east edge at 512. Parent (2, 2, 0): its west
			// child has them on x = 0, met in the reverse order.
			var west = StructureBake.BakeParent([new StructureBake.ParentPart(Fan(256, -5, Enumerable.Range(0, 5)), 256, 0)], 2, CancellationToken.None);
			var east = StructureBake.BakeParent([new StructureBake.ParentPart(Fan(0, 5, Enumerable.Range(0, 5).Reverse()), 0, 0)], 2, CancellationToken.None);
			List<(double Y, double Z)> Edge(StructureMesh mesh, double x) =>
				Enumerable.Range(0, mesh.VertexCount).Where(v => mesh.Positions[3 * v] == x).Select(v => (mesh.Positions[3 * v + 1], mesh.Positions[3 * v + 2])).Distinct().ToList();
			var a = Edge(west, 512);
			Assert.That(a, Has.Count.EqualTo(1), "the five vertices are one edge cluster");
			Assert.That(Edge(east, 0), Is.EqualTo(a), "the same position on both sides, to the bit");
			Assert.That(a[0].Y, Is.EqualTo(10.22).Within(1 / 128d), "their mean, on the parent's lattice of 1/64 m (ADR 0096)");
			// An atlas splits a vertex at its chart seams, so one child can hold a position twice that its neighbour's holds once: a border
			// cluster takes the mean of its distinct positions, so the copy does not move it (the grandparents' seam).
			var split = StructureBake.BakeParent([new StructureBake.ParentPart(Fan(256, -5, [0, 0, 1, 2, 3, 4]), 256, 0)], 2, CancellationToken.None);
			Assert.That(Edge(split, 512), Is.EqualTo(a), "a position held twice counts once");
		}

		[Test]
		public void AnotherBakeVersionStartsTheFailureCountAgain() {
			var output = new RegionTilesetOutput(_folder.FullName, 2, 16) { StructureDeadline = TimeSpan.FromMinutes(1) };
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 25));
			output.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			string first = output.Current[new NodeKey(2, 0, 0)].Structure;
			// One failure: kept, stale, count 1.
			output.BeforeParentBake = (_, _) => throw new InvalidOperationException("defect");
			output.BeginUpdate();
			Stage(output, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 27));
			output.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			Assert.That((output.Current[new NodeKey(2, 0, 0)].Structure, output.Current[new NodeKey(2, 0, 0)].StructureFailures), Is.EqualTo((first, 1)));
			// The index now belongs to another bake version: a failure of the new bake is its first, so the node keeps its structure.
			File.WriteAllText(Index, File.ReadAllText(Index).Replace(Tileset.Version, "anaximander-structures-0"));
			var upgraded = new RegionTilesetOutput(_folder.FullName, 2, 16) { StructureDeadline = TimeSpan.FromMinutes(1) };
			Assert.That(upgraded.Current[new NodeKey(2, 0, 0)].StructureFailures, Is.EqualTo(1), "read back as published");
			upgraded.BeforeParentBake = (_, _) => throw new InvalidOperationException("defect");
			upgraded.Commit(Set((0, 0)), true, true, null, CancellationToken.None);
			var node = upgraded.Current[new NodeKey(2, 0, 0)];
			Assert.That((node.Structure, node.StaleStructure, node.StructureFailures), Is.EqualTo((first, true, 1)));
			// Under the same version the count goes on: a second failure in a row leaves terrain only.
			upgraded.BeginUpdate();
			Stage(upgraded, 0, 0, StructureBakeTests.BoxMesh(10, 10, 21, 20, 20, 26));
			upgraded.Commit(Set((0, 0)), true, false, null, CancellationToken.None);
			node = upgraded.Current[new NodeKey(2, 0, 0)];
			Assert.That((node.Structure, node.StructureFailures), Is.EqualTo(((string)null, 2)));
		}

		/// <summary>A flat square sheet of n x n quads of <paramref name="step"/> metres, south-west corner at (x, y), height z.</summary>
		private static StructureMesh Sheet(int n, double step, double x, double y, double z) {
			var positions = new double[(n + 1) * (n + 1) * 3];
			for (int j = 0; j <= n; ++j)
				for (int i = 0; i <= n; ++i) {
					int v = j * (n + 1) + i;
					positions[3 * v] = x + i * step; positions[3 * v + 1] = y + j * step; positions[3 * v + 2] = z;
				}
			var indices = new List<int>();
			for (int j = 0; j < n; ++j)
				for (int i = 0; i < n; ++i) {
					int a = j * (n + 1) + i, b = a + 1, c = a + n + 1, d = c + 1;
					indices.AddRange([a, b, d, a, d, c]);
				}
			var colours = new byte[positions.Length];
			Array.Fill(colours, (byte)128);
			return new StructureMesh(positions, colours, indices.ToArray());
		}
	}

	/// <summary>ADR 0060: the bake's memory budget, and 3D work kept from starving 2D in the shared caches and decoders.</summary>
	[TestFixture, Category("Rendering")]
	public class StructureBakeBudgetTests {
		[Test]
		public void TheStopLinesFitTheMemoryBudgetInEveryPhase() {
			Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<SourceTriangle>(), Is.LessThanOrEqualTo(StructureLimits.BytesPerSourceTriangle));
			const long MiB = 1 << 20;
			static bool Power(int value) => value > 0 && (value & (value - 1)) == 0;
			foreach (long budget in new[] { StructureBake.MemoryBudgetBytes, 777_777_777L, 16 * MiB, 4 * MiB }) {
				var l = StructureLimits.For(budget);
				Assert.That(l.BudgetBytes, Is.EqualTo(budget));
				long sources = (long)l.EmittedTriangles * StructureLimits.BytesPerSourceTriangle, bricks = (long)l.MixedBricks * StructureLimits.BytesPerMixedBrick;
				long samples = (long)l.KeptSamples * StructureLimits.BytesPerKeptSample, stack = (long)l.FloodStack * StructureLimits.BytesPerFloodEntry;
				long grid = l.GridBytes, colour = (long)l.KeptSamples * StructureLimits.BytesPerColourSample;
				long index = (long)l.EmittedTriangles * SourceIndex.BytesPerSource, atlas = l.AtlasTexels * StructureAtlas.BytesPerTexel;
				// Each phase's lines fit (a growing list holds up to 1.5 times its items, its line being a power of two); the grid is alive in all.
				Assert.That(sources * 3 / 2 + bricks + grid, Is.LessThanOrEqualTo(budget), "emission");
				Assert.That(sources + bricks + grid + stack * 3 / 2, Is.LessThanOrEqualTo(budget), "flood, the stack in its own phase");
				Assert.That(sources + bricks + grid + samples * 3 / 2, Is.LessThanOrEqualTo(budget), "sampling");
				Assert.That(bricks + grid + samples + (long)l.SurfaceTriangles * StructureLimits.BytesPerSurfaceTriangle, Is.LessThanOrEqualTo(budget), "surface");
				Assert.That(colour, Is.LessThanOrEqualTo(budget), "colour");
				Assert.That(sources + index + bricks + grid + colour + atlas, Is.LessThanOrEqualTo(budget), "texture: the sources, their index, the atlas");
				Assert.That(new[] { l.EmittedTriangles, l.MixedBricks, l.FloodStack, l.KeptSamples }, Has.All.Matches<int>(Power));
				Assert.That(l.AtlasTexels & (l.AtlasTexels - 1), Is.Zero);
				// Each is the most its phases allow: twice the emitted or stack line, twice the atlas, or one more surface triangle, passes one.
				Assert.That(sources * 3 + bricks + grid > budget || sources * 2 + bricks + grid + samples * 3 / 2 > budget
					|| 2 * (sources + index) + bricks + grid + colour + budget / 6 > budget, Is.True, "emitted");
				Assert.That(sources + bricks + grid + stack * 3 > budget, Is.True, "flood stack");
				Assert.That(bricks + grid + samples + (l.SurfaceTriangles + 1L) * StructureLimits.BytesPerSurfaceTriangle > budget, Is.True, "surface");
				Assert.That(sources + index + bricks + grid + colour + 2 * atlas > budget, Is.True, "atlas");
			}
			var p = StructureLimits.Production;
			Assert.That((p.EmittedTriangles, p.MixedBricks, p.FloodStack, p.KeptSamples, p.SurfaceTriangles),
				Is.EqualTo((2_097_152, 131_072, 134_217_728, 4_194_304, 3_019_898)));
			Assert.That((p.GridBytes, p.AtlasTexels), Is.EqualTo((64 * MiB, 8_388_608L)));
			// The hierarchy's arrays per triangle are within its line at every size (its nodes counted).
			foreach (int n in new[] { 1, 2, 4, 5, 10, 20, 40, 1000, 4097, 1 << 20 })
				Assert.That(TriangleBvh.Bytes(n), Is.LessThanOrEqualTo((long)n * TriangleBvh.BytesPerTriangle), $"{n} triangles");
			Assert.That(StructureBake.MemoryBudgetBytes * RegionStructureBaker.MaxConcurrentBakes, Is.EqualTo(3072 * MiB));
			// The measured dense fixture (lab-04: 1,434,416 marching-cubes triangles, 453,281 kept samples, 8,106 mixed bricks, a flood stack of
			// 4,768,505) is well inside every line; past one, the bake is done again coarser, not dropped.
			Assert.That(p.SurfaceTriangles, Is.GreaterThan(2 * 1_434_416));
			Assert.That(p.KeptSamples, Is.GreaterThan(8 * 453_281));
			Assert.That(p.MixedBricks, Is.GreaterThan(16 * 8_106));
			Assert.That(p.FloodStack, Is.GreaterThan(14 * 4_768_505));
			// Lists grow in powers of two up to their line.
			var list = new List<int>();
			StructureLimits.Reserve(list, 5, 16);
			Assert.That(list.Capacity, Is.EqualTo(8));
			StructureLimits.Reserve(list, 9, 16);
			Assert.That(list.Capacity, Is.EqualTo(16));
			StructureLimits.Reserve(list, 16, 16);
			Assert.That(list.Capacity, Is.EqualTo(16));
		}

		[Test]
		public async Task BakeTierMeshesHaveTheirOwnTriangleBoundedCacheAndNeverEvict2DEntries() {
			var assets = new SculptRenderTests.Assets();
			var ids = Enumerable.Range(0, 3).Select(_ => assets.Add(MeshTestAssets.Asset([MeshTestAssets.Grid(40)]), 49).Id).ToList();
			await using var textures = new TextureCache(assets.Read);
			var cache = new Anaximander.Geometry.AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), textures.GetMeshAsync, capacity: 2);
			await cache.GetMeshAsync(ids[0], 3);
			await cache.GetMeshAsync(ids[1], 3);
			foreach (var id in ids) await cache.GetMeshAsync(id, Anaximander.Geometry.MeshSimplifier.BakeDetail);
			Assert.That(cache.CachedCount, Is.EqualTo(2), "the 2D entries stay");
			Assert.That(cache.BakeTierCached, Is.EqualTo((3, 3L * 3200)));
			int reads = assets.Reads;
			await cache.GetMeshAsync(ids[0], 3);
			Assert.That(assets.Reads, Is.EqualTo(reads), "still cached");
		}

		[Test]
		public async Task ReadsABakeStartsTakeAtMostItsShareOfTheDecoders() {
			// The policy: with four slots a bake's reads hold at most two, so 2D reads always find two.
			await using var textures = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null), maxDecoders: 4);
			Assert.That(textures.BakeDecoderSlotsAvailable, Is.EqualTo(2));
			// A bake's flight carries the mark into the shared work it starts (the flight runs without the bake's flow).
			bool? inFlight = null;
			var cache = new Anaximander.Geometry.AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null),
				(_, _, _) => { inFlight = AssetMisses.InBake; return Task.FromResult<Anaximander.Geometry.GeometryMesh>(null); });
			await cache.GetMeshAsync(Guid.NewGuid(), 3);
			Assert.That(inFlight, Is.False, "a 2D read");
			AssetMisses.Current = new AssetMisses();
			try { await cache.GetMeshAsync(Guid.NewGuid(), Anaximander.Geometry.MeshSimplifier.BakeDetail); }
			finally { AssetMisses.Current = null; }
			Assert.That(inFlight, Is.True, "a bake's read");
		}

		// ADR 0067: the drape's size is in the reuse key, so a 512 px drape (what PixelScale 512 drew before) is never reused as the 1024 px one.
		[Test]
		public async Task TheDrapeSizeIsInTheReuseKey() {
			await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
			var renderer = new OBBRenderer(Fixtures.Config("."), cache);
			var terrain = Fixtures.Terrain((_, _) => 20);
			var region = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f");
			var prims = new List<Prim> { StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)) };
			var field = Anaximander.Eep.EnvironmentField.Uniform(Anaximander.Eep.EnvironmentFrame.Default);
			string Key(int size, Anaximander.Eep.EnvironmentField environment) =>
				new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(5), drapeSize: size)
					.DrapeKey(region, 3, 4, terrain, prims, new Vector2(1000, 1000), environment, Array.Empty<PrimLight>());
			Assert.That(Key(1024, field), Is.EqualTo(Key(RegionStructureBaker.ProductionDrapeSize, field)));
			Assert.That(Key(512, field), Is.Not.EqualTo(Key(1024, field)), "enabled");
			Assert.That(Key(512, null), Is.Not.EqualTo(Key(1024, null)), "classic");
		}

		// The terrain pass's version (ADR 0065) is in an environments-enabled drape's key only, so a change to the pass re-bakes
		// enabled drapes and leaves classic ones reused.
		[Test]
		public async Task TheTerrainPassVersionIsInTheEnabledDrapeKeyOnly() {
			await using var cache = new TextureCache((_, _) => Task.FromResult<Chattel.Stratus.StratusAsset>(null));
			var baker = new RegionStructureBaker(new OBBRenderer(Fixtures.Config("."), cache), null, TimeSpan.FromMinutes(5));
			var terrain = Fixtures.Terrain((_, _) => 20);
			var region = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f");
			var prims = new List<Prim> { StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8)) };
			var location = new Vector2(1000, 1000);
			var field = Anaximander.Eep.EnvironmentField.Uniform(Anaximander.Eep.EnvironmentFrame.Default);
			int version = Anaximander.ViewerTerrain.TerrainComposition.Version;
			string Key(Anaximander.Eep.EnvironmentField environment, int passVersion) =>
				baker.DrapeKey(region, 3, 4, terrain, prims, location, environment, Array.Empty<PrimLight>(), passVersion);
			Assert.That(Key(field, version), Is.EqualTo(baker.DrapeKey(region, 3, 4, terrain, prims, location, field, Array.Empty<PrimLight>())),
				"the production key uses TerrainComposition.Version");
			Assert.That(Key(field, version + 1), Is.Not.EqualTo(Key(field, version)), "enabled: another pass version is another key");
			Assert.That(Key(null, version + 1), Is.EqualTo(Key(null, version)), "classic: the pass version is not in the key");
			Assert.That(Key(null, version), Is.Not.EqualTo(Key(field, version)), "only the environment changed: the keys differ");
		}
	}
}
