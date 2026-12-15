using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Geometry;
using DataReader;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>What a region's prims submitted to the structure bake, and what the input budgets left out.</summary>
	internal sealed class StructureSources {
		internal List<SourceTriangle> Triangles { get; } = new();
		/// <summary>Prims omitted whole because the emitted-triangle or occupancy budget would have been passed.</summary>
		internal int BudgetOmitted { get; set; }
		/// <summary>Sculpt and mesh prims omitted by the 3D asset share.</summary>
		internal int ShareOmitted { get; set; }
	}

	/// <summary>
	/// Measurement only (the throwaway harness, tests): per-bake callbacks with each phase's name and elapsed milliseconds, and the kept coloured
	/// samples' positions (x, y, z per sample). Production passes none (nothing static or shared).
	/// </summary>
	internal sealed class BakeMeasurement {
		internal Action<string, long> Phase { get; init; }
		internal Action<float[]> KeptSamples { get; init; }
	}

	/// <summary>
	/// The stop lines of one bake, derived from its memory budget, so a runaway tile stops before it can exhaust memory. A bake
	/// passes through phases; in each, the lines alive times their per-item figures fit the budget:
	/// emission (sources while their list grows, bricks), flood (sources, bricks, the stack while it grows), sampling (sources, bricks, samples
	/// while their list grows), surface (bricks, samples, marching-cubes triangles through decimation) and colour (samples and their index).
	/// The sources are freed after sampling and the flood stack after the flood. Lists grow by doubling to a power-of-two line, so a growing
	/// list costs at most 1.5 times its items. These are defensive bounds, not output caps: a tile that passes one is baked again coarser.
	/// </summary>
	internal sealed record StructureLimits {
		/// <summary>An emitted source triangle (the struct is 144 bytes).</summary>
		internal const int BytesPerSourceTriangle = 144;
		/// <summary>A mixed 16³ brick: occupied, exterior and sample bit planes (3 x 536 bytes) and the flood's per-brick state.</summary>
		internal const int BytesPerMixedBrick = 2048;
		/// <summary>A flood stack entry.</summary>
		internal const int BytesPerFloodEntry = 4;
		/// <summary>A kept coloured sample in its list (trimmed after sampling).</summary>
		internal const int BytesPerKeptSample = 16;
		/// <summary>A kept sample in the colour pass: the sample, its sorted cell key and index, and the cell ranges.</summary>
		internal const int BytesPerColourSample = 64;
		/// <summary>
		/// A marching-cubes triangle through extraction, the support filter and decimation (positions, indices and the vertex index with their
		/// growth, the decimator's quadrics, adjacency, edge map and heap): about 370 bytes by the data structures, 363 bytes per triangle by
		/// peak resident memory between Region A and lab-04; 400 is used. A parent's clustered triangle is counted the same (it goes to the same
		/// decimator).
		/// </summary>
		internal const int BytesPerSurfaceTriangle = 400;
		/// <summary>
		/// A parent's vertex cluster, which is one vertex of the decimator's input: its key in the cell map (about 42 bytes with growth), its
		/// fixed-point position sums (72), colour sums (36) and count (6), its mean position (24), and the decimator's per-vertex arrays (review
		/// C3-5: position 24, quadric 80, weight 8, the flags, version, first, mark, mark stamp and map, 135 in all): about 315 bytes; 320 is
		/// used. Its triangles are counted at <see cref="BytesPerSurfaceTriangle"/>.
		/// </summary>
		internal const int BytesPerCluster = 320;

		/// <summary>The production limits, from <see cref="StructureBake.MemoryBudgetBytes"/>.</summary>
		internal static readonly StructureLimits Production = For(StructureBake.MemoryBudgetBytes);

		internal long BudgetBytes { get; private init; }
		/// <summary>Source triangles per tile (a prim that would pass it is omitted whole); all of them may come from sculpts and meshes.</summary>
		internal int EmittedTriangles { get; private init; }
		internal int MixedBricks { get; private init; }
		internal int FloodStack { get; private init; }
		internal int KeptSamples { get; private init; }
		internal int SurfaceTriangles { get; private init; }

		/// <summary>
		/// The lines for <paramref name="budget"/> bytes: a sixth for the mixed bricks and a twenty-fourth for the kept samples (both powers of two);
		/// the emitted triangles the largest power of two that fits emission and sampling; the flood stack the largest power of two that fits the
		/// flood beside the sources and bricks; and the marching-cubes triangles whatever the surface phase has left.
		/// </summary>
		internal static StructureLimits For(long budget) {
			static int Floor2(long value) => value < 1 ? 1 : (int)Math.Min(1L << 30, 1L << System.Numerics.BitOperations.Log2((ulong)value));
			int bricks = Floor2(budget / 6 / BytesPerMixedBrick);
			int samples = Floor2(budget / 24 / BytesPerKeptSample);
			long bricksBytes = (long)bricks * BytesPerMixedBrick;
			int emitted = Floor2(Math.Min((budget - bricksBytes) * 2 / (3 * BytesPerSourceTriangle),
				(budget - bricksBytes - (long)samples * BytesPerKeptSample * 3 / 2) / BytesPerSourceTriangle));
			int stack = Floor2((budget - (long)emitted * BytesPerSourceTriangle - bricksBytes) * 2 / (3 * BytesPerFloodEntry));
			int surface = (int)Math.Max(1, Math.Min(int.MaxValue, (budget - bricksBytes - (long)samples * BytesPerKeptSample) / BytesPerSurfaceTriangle));
			return new StructureLimits { BudgetBytes = budget, EmittedTriangles = emitted, MixedBricks = bricks, FloodStack = stack, KeptSamples = samples, SurfaceTriangles = surface };
		}

		/// <summary>Raises <paramref name="list"/>'s capacity for <paramref name="needed"/> items in powers of two, never past <paramref name="line"/>.</summary>
		internal static void Reserve<T>(List<T> list, int needed, int line) {
			if (needed <= list.Capacity) return;
			list.Capacity = (int)Math.Min(line, Math.Max(2L * list.Capacity, (long)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)needed)));
		}
	}

	/// <summary>
	/// The sample bake and voxel remesh of a region tile's structures (ADR 0060): surface samples from the renderer's own per-prim triangles, a
	/// voxel solid with filled interiors, marching cubes, a support filter, error-bounded decimation and the nearest sample's colour per vertex;
	/// and a parent tile's structures by clustering its children's. All values are constants of the bake; changing the bake's output for the
	/// same input raises <see cref="BakeVersion"/>.
	/// </summary>
	internal static class StructureBake {
		/// <summary>
		/// The bake's version, part of a region's reuse key and of the index's mark that its parents' structures are current:
		/// raise it whenever a region's or a parent's output for the same input can change, including the stop lines and the parents' clustering.
		/// </summary>
		internal const int BakeVersion = 4;
		/// <summary>
		/// The version of the shared per-prim path the bake reads, part of the reuse key: raise it whenever a change to placement,
		/// the parametric, sculpt or mesh geometry and its simplification tiers, the asset geometry cache, the face sampler (colours, alpha,
		/// materials) or an omission rule can change any triangle, texture coordinate or colour a prim submits. A 2D-only change (raster, shading,
		/// environment) does not. <see cref="TextureCache.ProcessorVersion"/> is in the key as well.
		/// </summary>
		internal const int GeometryVersion = 1;
		/// <summary>The region tile's voxel, metres.</summary>
		internal const double RegionVoxel = 0.25;
		/// <summary>Columns of margin round a region's square, metres.</summary>
		internal const double RegionMargin = 8;
		/// <summary>The 3D consumer's pixels across 256 m, for sculpt detail (one pixel per voxel).</summary>
		internal const int DetailPixels = 1024;

		/// <summary>Memory one bake may use at its peak; <see cref="RegionStructureBaker.MaxConcurrentBakes"/> bakes run at once (3 GiB).</summary>
		internal const long MemoryBudgetBytes = 1536L << 20;
		/// <summary>
		/// The occupancy points of a tile, counted at half the voxel of each bake level (a prim that would pass it is omitted whole). It bounds the
		/// sources, not the kept samples: overlapping or stacked faces can give up to about a quarter of it in kept samples at any level.
		/// </summary>
		internal const double MaxOccupancyPoints = 67_108_864;
		internal const double MaxHeightAboveGround = 1024;
		/// <summary>
		/// How many times a region bake that passes a stop line is baked again with voxels twice as large: 0.25 m up to 8 m, the
		/// largest voxel that still divides the 8 m margin. Within the input lines an 8 m bake fits the brick, flood and surface lines, but
		/// not always the kept-sample line: coincident or stacked exterior faces pass every sample filter, and as the occupancy
		/// line is counted at each level's own voxel, such a region can pass that line at every level. It is then emitted and partly baked six
		/// times under its one render deadline before its structure is omitted (recorded, so the cost is paid once per change of its inputs).
		/// </summary>
		internal const int MaxRegionCoarsening = 5;
		/// <summary>How far under the terrain a coloured sample may lie and still count (metres).</summary>
		private const double TerrainSlack = 0.01;
		/// <summary>The farthest a vertex looks for its colour sample, in voxels.</summary>
		private const int ColourReach = 16;
		private const int FallbackGrey = 0x808080;

		/// <summary>The voxel at zoom <paramref name="zoom"/>: 0.25 m x 2^(z-1).</summary>
		internal static double VoxelAt(int zoom) => RegionVoxel * (1L << (zoom - 1));
		/// <summary>The decimation tolerance T at zoom <paramref name="zoom"/>: half a voxel.</summary>
		internal static double ToleranceAt(int zoom) => VoxelAt(zoom) / 2;

		/// <summary>
		/// The geometric error a content made at a coarser voxel or cell than its zoom's own carries, metres: three times it. A
		/// clustered vertex moves up to a cell diagonal (1.73 cells) to its cluster's mean and the decimator's light pass up to about one cell
		/// more; a voxel bake places the surface within a voxel and decimates within half of one.
		/// </summary>
		internal static double CoarseningError(double cell) => 3 * cell;

		/// <summary>
		/// How far a prim's vertices can lie from its position, in units of its scale diagonal: no vertex component of a unit-scale
		/// shape passes it. Sculpts and meshes stay within 0.5 (0.5001 for meshes); a parametric shape on a straight path within 1.21 (half the
		/// twisted profile's diagonal plus the top shear); on a circular path, from the mesher's own limits (hole size up to 2, full skew, taper,
		/// top shear and radius offset), within about 1.80 across, 2.12 and 2.05 in the path's plane. A search of valid shapes
		/// found 1.90. A vertex with every unit component within 2.25 lies within 2.25 times the scale diagonal of the position, at any rotation.
		/// </summary>
		internal const double ReachFactor = 2.25;

		/// <summary>
		/// The prims a region's bake reads, in query order: the non-plant prims the shared prim loop would draw (placed, not omitted
		/// by the altitude policy) that can reach the region square grown by <see cref="RegionMargin"/>, the reach being <see cref="ReachFactor"/>
		/// times the scale diagonal. The region's prim list also holds the eight neighbours' prims, offset into its frame; only those near the
		/// shared edges are inputs, so an edit elsewhere in a neighbour changes neither this region's key nor its bake.
		/// </summary>
		internal static List<Prim> Inputs(IEnumerable<Prim> prims, double maxPrimHeight) {
			var inputs = new List<Prim>();
			foreach (var prim in prims) {
				if (prim.IsPlant || !OBBRenderer.TryPlace(prim, out var pos, out _) || OBBRenderer.AboveAltitude(pos, maxPrimHeight)) continue;
				double reach = ReachFactor * prim.Scale.Length();
				if (pos.X + reach <= -RegionMargin || pos.X - reach >= 256 + RegionMargin || pos.Y + reach <= -RegionMargin || pos.Y - reach >= 256 + RegionMargin)
					continue;
				inputs.Add(prim);
			}
			return inputs;
		}

		/// <summary>The altitude bound of a region's prims (issue #23), as the 2D tile uses it.</summary>
		internal static double MaxPrimHeight(Terrain terrain) => terrain.TerrainHeightMin + 256.0;

		/// <summary>
		/// Runs a region's prims through the renderer's per-prim path in its all-facings mode, by the one prim loop of a region render, under the
		/// input budgets (a prim that would pass the emitted-triangle or occupancy budget is omitted whole, in query order). Plants are passed over
		/// in ADR 0060 (a later change adds them through the same loop).
		/// </summary>
		internal static Task<StructureSources> EmitAsync(OBBRenderer renderer, Terrain terrain, IEnumerable<Prim> prims, CancellationToken cancellationToken) =>
			EmitAsync(renderer, terrain, prims, RegionVoxel, StructureLimits.Production, cancellationToken);

		/// <param name="voxel">The voxel the sources are for (the occupancy budget counts points at half of it).</param>
		internal static async Task<StructureSources> EmitAsync(OBBRenderer renderer, Terrain terrain, IEnumerable<Prim> prims, double voxel, StructureLimits limits,
				CancellationToken cancellationToken) {
			var sources = new StructureSources();
			var triangles = sources.Triangles;
			// One prim's triangles wait here until they are known to fit, so the tile's list never grows past its line.
			var pending = new List<SourceTriangle>();
			var pass = new OBBRenderer.PrimPass(renderer,
				(a, b, c, ua, ub, uc, sampler, _) => pending.Add(new SourceTriangle(a.X, a.Y, a.Z, b.X, b.Y, b.Z, c.X, c.Y, c.Z, ua, ub, uc, sampler)),
				DetailPixels, DetailPixels, regionBounded: true) {
				AllFacings = true,
				MeshDetail = MeshSimplifier.BakeDetail,
				AssetTriangleShare = limits.EmittedTriangles,
				RegionMargin = (float)RegionMargin,
			};
			double occupancy = 0, spacing = voxel / 2;
			await OBBRenderer.ForEachRegionPrimAsync(prims, MaxPrimHeight(terrain), (_, _, _) => Task.CompletedTask, async (prim, pos, rot) => {
				pending.Clear();
				await pass.AddAsync(prim, pos, rot, cancellationToken).ConfigureAwait(false);
				double points = 0;
				foreach (var t in pending)
					if (t.Normal(out _, out _, out _, out double area)) points += SurfaceLattice.Estimate(area, spacing);
				if (triangles.Count + pending.Count > limits.EmittedTriangles || occupancy + points > MaxOccupancyPoints) ++sources.BudgetOmitted;
				else {
					StructureLimits.Reserve(triangles, triangles.Count + pending.Count, limits.EmittedTriangles);
					triangles.AddRange(pending);
					occupancy += points;
				}
			}, cancellationToken).ConfigureAwait(false);
			sources.ShareOmitted = pass.ShareOmitted;
			return sources;
		}

		/// <summary>
		/// A region tile's structure mesh from its sources (consumed: the list is emptied once sampled, to free its memory before the surface
		/// work), or null when nothing of it survives. <paramref name="terrainAt"/> gives the terrain
		/// height at a point of the region square (clamped by the caller to [0, 255]). Throws <see cref="StructureLimitException"/> past a stop line.
		/// </summary>
		internal static StructureMesh BakeRegion(List<SourceTriangle> sources, Func<double, double, double> terrainAt, double waterHeight,
				CancellationToken cancellationToken, BakeMeasurement measurement = null) =>
			BakeRegion(sources, terrainAt, waterHeight, 0, StructureLimits.Production, cancellationToken, measurement);

		/// <param name="level">The coarsening level: the voxel is <see cref="RegionVoxel"/> x 2^level, at most <see cref="MaxRegionCoarsening"/>.</param>
		internal static StructureMesh BakeRegion(List<SourceTriangle> sources, Func<double, double, double> terrainAt, double waterHeight, int level,
				StructureLimits limits, CancellationToken cancellationToken, BakeMeasurement measurement = null) {
			if (level is < 0 or > MaxRegionCoarsening) throw new ArgumentOutOfRangeException(nameof(level));
			double v = RegionVoxel * (1 << level);
			int marginColumns = (int)Math.Round(RegionMargin / v), inner = (int)Math.Round(256 / v), columns = inner + 2 * marginColumns;
			var ground = new double[columns * columns];
			double lowest = double.PositiveInfinity;
			for (int j = 0; j < columns; ++j) {
				cancellationToken.ThrowIfCancellationRequested();
				double y = Math.Clamp(-RegionMargin + (j + 0.5) * v, 0, 255);
				for (int i = 0; i < columns; ++i) {
					double x = Math.Clamp(-RegionMargin + (i + 0.5) * v, 0, 255);
					double g = Math.Max(terrainAt(x, y), waterHeight);
					ground[j * columns + i] = g;
					lowest = Math.Min(lowest, g);
				}
			}
			bool Visible(double x, double y, double z) =>
				x >= 0 && x < 256 && y >= 0 && y < 256 && z >= terrainAt(Math.Min(x, 255), Math.Min(y, 255)) - TerrainSlack && z >= waterHeight;
			var mesh = Bake(sources, v, -RegionMargin, columns, marginColumns, inner, ground, lowest, 256, Visible, limits, cancellationToken, measurement);
			// A coarser bake carries its geometric error.
			return mesh == null || level == 0 ? mesh : new StructureMesh(mesh.Positions, mesh.Colors, mesh.Indices) { Error = CoarseningError(v) };
		}

		/// <summary>A child's published structure in its parent's frame: the child's mesh and its offset east and north (metres).</summary>
		internal readonly record struct ParentPart(StructureMesh Mesh, double East, double North);

		/// <summary>
		/// A parent's bake: its mesh (null when nothing is left), the cell it was clustered with and, when that is coarser than its zoom's own,
		/// why the finer cells were passed over (null otherwise).
		/// </summary>
		internal readonly record struct ParentBake(StructureMesh Mesh, double Cell, string Passed);

		/// <summary>
		/// A parent tile's structure mesh from its children's published structures, by vertex clustering (owner, 2026-12-13): each vertex goes to
		/// the cell of the parent's grid (<see cref="VoxelAt"/>(zoom) on a side, aligned to the node) that holds it, a cell's vertices merge into
		/// one at their mean position with their mean colour, a triangle that collapses or repeats an earlier one is dropped, and the decimator
		/// makes a light pass at half a cell. Vertices on the node's square edges cluster only along their edge, so they stay on it, the
		/// decimator keeps them and neighbouring parents meet. A clustering that would pass the memory budget (the children's meshes counted)
		/// is done again with cells twice as large, until it fits; the mesh then carries the geometric error of its cell.
		/// It carries its children's errors too, when larger. Null when nothing is left.
		/// </summary>
		internal static StructureMesh BakeParent(IReadOnlyList<ParentPart> children, int zoom, CancellationToken cancellationToken, BakeMeasurement measurement = null) =>
			BakeParent(children, zoom, StructureLimits.Production, cancellationToken, measurement).Mesh;

		internal static ParentBake BakeParent(IReadOnlyList<ParentPart> children, int zoom, StructureLimits limits, CancellationToken cancellationToken,
				BakeMeasurement measurement = null) {
			double size = 256d * (1L << (zoom - 1));
			long childBytes = 0;
			double childError = 0;
			foreach (var child in children) {
				childBytes += (long)child.Mesh.Positions.Length * 8 + child.Mesh.Colors.Length + (long)child.Mesh.Indices.Length * 4 + (long)child.Mesh.VertexCount * 4;
				childError = Math.Max(childError, child.Mesh.Error);
			}
			string passed = null;
			for (double cell = VoxelAt(zoom); ; cell *= 2) {
				StructureMesh mesh;
				try { mesh = Cluster(children, cell, size, limits.BudgetBytes - childBytes, cancellationToken, measurement); }
				catch (StructureLimitException limit) when (cell * 4 <= size) {
					passed = limit.Message;
					continue;
				}
				double error = Math.Max(childError, cell > VoxelAt(zoom) ? CoarseningError(cell) : 0);
				if (mesh != null && error > 0) mesh = new StructureMesh(mesh.Positions, mesh.Colors, mesh.Indices) { Error = error };
				return new ParentBake(mesh, cell, passed);
			}
		}

		private static StructureMesh Cluster(IReadOnlyList<ParentPart> children, double cell, double size, long available, CancellationToken cancellationToken,
				BakeMeasurement measurement) {
			var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
			void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
			const double edge = 1e-6;
			const int MaxClusters = 1 << 21;
			var cells = new Dictionary<long, int>(Decimator.MixedKey.Instance);
			// Positions are summed in fixed point (2^-20 m), exactly, so a cluster's mean does not depend on the order of its members and two
			// neighbouring parents give identical positions to the vertices they share on their common edge.
			var sums = new List<Int128>();
			var colourSums = new List<long>();
			var counts = new List<int>();
			var indices = new List<int>();
			var seen = new HashSet<long>(Decimator.MixedKey.Instance);
			void Check() {
				if (counts.Count >= MaxClusters || (long)counts.Count * StructureLimits.BytesPerCluster + (long)(indices.Count / 3) * StructureLimits.BytesPerSurfaceTriangle > available)
					throw new StructureLimitException($"the parent's clustering at {cell} m passes the memory budget");
			}
			int ClusterOf(double x, double y, double z, byte r, byte g, byte b) {
				// An edge vertex keeps its edge coordinate exactly and clusters only with vertices on the same edge.
				int fx = Math.Abs(x) <= edge ? 1 : Math.Abs(x - size) <= edge ? 2 : 0, fy = Math.Abs(y) <= edge ? 1 : Math.Abs(y - size) <= edge ? 2 : 0;
				if (fx != 0) x = fx == 1 ? 0 : size;
				if (fy != 0) y = fy == 1 ? 0 : size;
				long cx = fx != 0 ? 0 : Math.Clamp((long)Math.Floor(x / cell) + 2048, 0, 4095);
				long cy = fy != 0 ? 0 : Math.Clamp((long)Math.Floor(y / cell) + 2048, 0, 4095);
				long cz = Math.Clamp((long)Math.Floor(z / cell) + (1L << 31), 0, uint.MaxValue);
				long key = (long)((uint)fx | (ulong)(uint)fy << 2 | (ulong)cx << 4 | (ulong)cy << 16 | (ulong)cz << 28);
				if (!cells.TryGetValue(key, out int id)) {
					id = counts.Count;
					cells.Add(key, id);
					sums.Add(0); sums.Add(0); sums.Add(0);
					colourSums.Add(0); colourSums.Add(0); colourSums.Add(0);
					counts.Add(0);
					Check();
				}
				sums[3 * id] += Fixed(x); sums[3 * id + 1] += Fixed(y); sums[3 * id + 2] += Fixed(z);
				colourSums[3 * id] += r; colourSums[3 * id + 1] += g; colourSums[3 * id + 2] += b;
				counts[id]++;
				return id;
			}
			Span<int> corner = stackalloc int[3];
			foreach (var child in children) {
				var p = child.Mesh.Positions;
				var c = child.Mesh.Colors;
				var triangles = child.Mesh.Indices;
				var local = new int[child.Mesh.VertexCount];
				Array.Fill(local, -1);
				for (int t = 0; t < triangles.Length; t += 3) {
					if ((t & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
					for (int k = 0; k < 3; ++k) {
						int v = triangles[t + k];
						if (local[v] < 0) local[v] = ClusterOf(p[3 * v] + child.East, p[3 * v + 1] + child.North, p[3 * v + 2], c[3 * v], c[3 * v + 1], c[3 * v + 2]);
						corner[k] = local[v];
					}
					int a = corner[0], b = corner[1], d = corner[2];
					if (a == b || b == d || a == d) continue;
					int lo = Math.Min(a, Math.Min(b, d)), hi = Math.Max(a, Math.Max(b, d)), mid = a + b + d - lo - hi;
					if (!seen.Add((long)lo << 42 | (long)mid << 21 | (uint)hi)) continue;
					indices.Add(a); indices.Add(b); indices.Add(d);
					Check();
				}
			}
			seen = null;
			cells = null;
			Done($"clustering at {cell} m ({counts.Count} clusters, {indices.Count / 3} triangles)");
			if (indices.Count == 0) return null;
			var positions = new double[counts.Count * 3];
			for (int i = 0; i < counts.Count; ++i)
				for (int k = 0; k < 3; ++k) positions[3 * i + k] = (double)sums[3 * i + k] / counts[i] / FixedScale;
			var origins = new List<int>();
			var (finalPositions, finalIndices) = Decimator.Decimate(positions, indices, cell / 2, size, cancellationToken, origins);
			Done($"decimation ({finalIndices.Length / 3} triangles)");
			if (finalIndices.Length == 0) return null;
			var colours = new byte[finalPositions.Length];
			for (int i = 0; i < origins.Count; ++i) {
				int id = origins[i], n = counts[id];
				for (int k = 0; k < 3; ++k) colours[3 * i + k] = (byte)((colourSums[3 * id + k] + n / 2) / n);
			}
			return new StructureMesh(finalPositions, colours, finalIndices);
		}

		/// <summary>The fixed-point unit of a parent's position sums: 2^-20 m.</summary>
		private const double FixedScale = 1 << 20;
		private static Int128 Fixed(double value) => (Int128)Math.Round(value * FixedScale);

		private readonly record struct Sample(float X, float Y, float Z, int Rgb);

		private static StructureMesh Bake(List<SourceTriangle> sources, double v, double origin, int columns, int marginColumns, int inner,
				double[] ground, double lowest, double size, Func<double, double, double, bool> keep, StructureLimits limits,
				CancellationToken cancellationToken, BakeMeasurement measurement) {
			if (sources.Count == 0) return null;
			var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
			void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
			double z0 = lowest - v;
			double top = z0, far = origin + columns * v;
			// The grid's height from what lies over its columns only.
			foreach (var t in sources) {
				if (Math.Max(t.Ax, Math.Max(t.Bx, t.Cx)) < origin || Math.Min(t.Ax, Math.Min(t.Bx, t.Cx)) > far
					|| Math.Max(t.Ay, Math.Max(t.By, t.Cy)) < origin || Math.Min(t.Ay, Math.Min(t.By, t.Cy)) > far) continue;
				top = Math.Max(top, Math.Max(t.Az, Math.Max(t.Bz, t.Cz)));
			}
			top = Math.Min(top, lowest + MaxHeightAboveGround);
			int layers = (int)Math.Ceiling((top - z0) / v) + 2;
			var grid = new VoxelGrid(v, origin, origin, columns, columns, z0, layers, ground, limits.MixedBricks, cancellationToken, limits.FloodStack);

			// Occupancy at half a voxel, each point also marking the voxel half a voxel inward.
			double half = v / 2;
			foreach (var t in sources) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!t.Normal(out double nx, out double ny, out double nz, out _)) continue;
				var level = SurfaceLattice.Level(t, half);
				SurfaceLattice.Sample(t, half, (x, y, z, w0, w1, w2) => {
					// Content above the height stop line is dropped, so the grid keeps air over it for the flood.
					if (z > top || !SurfaceLattice.Colour(t, level, w0, w1, w2, out _)) return;
					var (ax, ay, az) = grid.VoxelOf(x, y, z);
					grid.MarkOccupied(ax, ay, az);
					var (bx, by, bz) = grid.VoxelOf(x - nx * half, y - ny * half, z - nz * half);
					grid.MarkOccupied(bx, by, bz);
				}, cancellationToken);
			}
			Done("occupancy");
			grid.Flood(cancellationToken);
			Done("flood");

			// Coloured samples at one voxel: visible, kept by the caller's test, and facing exterior air.
			var samples = new List<Sample>();
			foreach (var t in sources) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!t.Normal(out double nx, out double ny, out double nz, out _)) continue;
				var level = SurfaceLattice.Level(t, v);
				SurfaceLattice.Sample(t, v, (x, y, z, w0, w1, w2) => {
					if (z > top || !keep(x, y, z) || !SurfaceLattice.Colour(t, level, w0, w1, w2, out int rgb)) return;
					var (ax, ay, az) = grid.VoxelOf(x + nx * 0.75 * v, y + ny * 0.75 * v, z + nz * 0.75 * v);
					var (bx, by, bz) = grid.VoxelOf(x + nx * 1.5 * v, y + ny * 1.5 * v, z + nz * 1.5 * v);
					if (!grid.IsExterior(ax, ay, az) && !grid.IsExterior(bx, by, bz)) return;
					var (sx, sy, sz) = grid.VoxelOf(x, y, z);
					if (!grid.Inside(sx, sy, sz)) return;
					if (samples.Count >= limits.KeptSamples) throw new StructureLimitException($"more than {limits.KeptSamples} kept surface samples");
					grid.MarkSample(sx, sy, sz);
					samples.Add(new Sample((float)x, (float)y, (float)z, rgb));
				}, cancellationToken);
			}
			// The sources are spent: free them before the surface work.
			sources.Clear();
			sources.TrimExcess();
			samples.TrimExcess();
			Done($"samples (flood stack peak {grid.PeakFloodStack}, {grid.MixedBricks} mixed bricks)");
			if (measurement?.KeptSamples is { } report) {
				var kept = new float[samples.Count * 3];
				for (int i = 0; i < samples.Count; ++i) { kept[3 * i] = samples[i].X; kept[3 * i + 1] = samples[i].Y; kept[3 * i + 2] = samples[i].Z; }
				report(kept);
			}
			if (samples.Count == 0) return null;

			var (positions, indices) = MarchingCubes.Extract(grid, marginColumns, marginColumns, marginColumns + inner, marginColumns + inner, limits.SurfaceTriangles, cancellationToken);
			// The support filter: a triangle stays only with a kept sample in the 3 x 3 x 3 voxels round its centroid's voxel.
			var supported = new List<int>(indices.Count);
			for (int i = 0; i < indices.Count; i += 3) {
				if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				int a = indices[i], b = indices[i + 1], c = indices[i + 2];
				var (cx, cy, cz) = grid.VoxelOf((positions[3 * a] + positions[3 * b] + positions[3 * c]) / 3,
					(positions[3 * a + 1] + positions[3 * b + 1] + positions[3 * c + 1]) / 3, (positions[3 * a + 2] + positions[3 * b + 2] + positions[3 * c + 2]) / 3);
				bool found = false;
				for (int dz = -1; dz <= 1 && !found; ++dz)
					for (int dy = -1; dy <= 1 && !found; ++dy)
						for (int dx = -1; dx <= 1 && !found; ++dx) found = grid.HasSample(cx + dx, cy + dy, cz + dz);
				if (found) { supported.Add(a); supported.Add(b); supported.Add(c); }
			}
			Done($"surface ({indices.Count / 3} triangles, {supported.Count / 3} supported, {grid.MixedBricks} mixed bricks)");
			grid = null;
			if (supported.Count == 0) return null;
			var (finalPositions, finalIndices) = Decimator.Decimate(positions, supported, v / 2, size, cancellationToken);
			Done($"decimation ({finalIndices.Length / 3} triangles)");
			if (finalIndices.Length == 0) return null;
			var colours = Colour(finalPositions, samples, v, cancellationToken);
			Done($"colour ({samples.Count} samples)");
			return new StructureMesh(finalPositions, colours, finalIndices);
		}

		/// <summary>Each vertex's colour: the nearest kept sample's, searched in cells of two voxels out to <see cref="ColourReach"/> voxels.</summary>
		private static byte[] Colour(double[] positions, List<Sample> samples, double v, CancellationToken cancellationToken) {
			double cell = 2 * v;
			long CellKey(long x, long y, long z) => (x & 0x1FFFFF) | (y & 0x1FFFFF) << 21 | (z & 0x1FFFFF) << 42;
			var keyed = new (long Key, int Index)[samples.Count];
			for (int i = 0; i < samples.Count; ++i) {
				var s = samples[i];
				keyed[i] = (CellKey((long)Math.Floor(s.X / cell), (long)Math.Floor(s.Y / cell), (long)Math.Floor(s.Z / cell)), i);
			}
			Array.Sort(keyed);
			var ranges = new Dictionary<long, (int Start, int Count)>(Decimator.MixedKey.Instance);
			for (int i = 0; i < keyed.Length;) {
				int j = i;
				while (j < keyed.Length && keyed[j].Key == keyed[i].Key) ++j;
				ranges.Add(keyed[i].Key, (i, j - i));
				i = j;
			}
			int reach = (int)Math.Ceiling(ColourReach * v / cell);
			var colors = new byte[positions.Length];
			for (int vertex = 0; vertex < positions.Length / 3; ++vertex) {
				if ((vertex & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
				double px = positions[3 * vertex], py = positions[3 * vertex + 1], pz = positions[3 * vertex + 2];
				long hx = (long)Math.Floor(px / cell), hy = (long)Math.Floor(py / cell), hz = (long)Math.Floor(pz / cell);
				double best = double.PositiveInfinity;
				int rgb = FallbackGrey, bestIndex = int.MaxValue;
				for (int r = 0; r <= reach; ++r) {
					// A sample in shell r is at least (r - 1) cells away: stop once the best is nearer.
					if (r > 0 && best <= (r - 1) * cell * ((r - 1) * cell)) break;
					for (long dz = -r; dz <= r; ++dz)
						for (long dy = -r; dy <= r; ++dy)
							for (long dx = -r; dx <= r; ++dx) {
								if (Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) != r) continue;
								if (!ranges.TryGetValue(CellKey(hx + dx, hy + dy, hz + dz), out var range)) continue;
								for (int k = range.Start; k < range.Start + range.Count; ++k) {
									int index = keyed[k].Index;
									var s = samples[index];
									double ex = s.X - px, ey = s.Y - py, ez = s.Z - pz, d = ex * ex + ey * ey + ez * ez;
									// Ties go to the earlier sample, so the result does not depend on the search order.
									if (d < best || d == best && index < bestIndex) { best = d; bestIndex = index; rgb = s.Rgb; }
								}
							}
				}
				colors[3 * vertex] = (byte)(rgb >> 16); colors[3 * vertex + 1] = (byte)(rgb >> 8); colors[3 * vertex + 2] = (byte)rgb;
			}
			return colors;
		}
	}
}
