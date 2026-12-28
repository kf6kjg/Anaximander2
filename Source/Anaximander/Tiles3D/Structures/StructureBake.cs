using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Eep;
using Anaximander.Geometry;
using DataReader;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>What a region's prims submitted to the structure bake, and what the input budgets left out.</summary>
	internal sealed class StructureSources {
		internal List<SourceTriangle> Triangles { get; } = new();
		/// <summary>Each submitted prim's first triangle and its id, in triangle order (the projector casters' own-prim rule, ADR 0047).</summary>
		internal List<(int Start, Guid Prim)> Prims { get; } = new();
		/// <summary>Prims omitted whole because the emitted-triangle or occupancy budget would have been passed.</summary>
		internal int BudgetOmitted { get; set; }
		/// <summary>Sculpt and mesh prims omitted by the 3D asset share.</summary>
		internal int ShareOmitted { get; set; }
		/// <summary>The occupancy points of the submitted triangles, at half the voxel they were emitted for.</summary>
		internal double OccupancyPoints { get; set; }
		/// <summary>The triangles counted against the 3D asset share.</summary>
		internal long AssetTriangles { get; set; }
		/// <summary>Whether the sources of a bake at exactly 0.25 m and of an automatic one can differ (<see cref="OBBRenderer.PrimPass.DependsOnCell"/>, ADR 0093).</summary>
		internal bool DependsOnCell { get; set; }
		/// <summary>The bytes of the finer texture levels the sources' samplers hold (ADR 0093).</summary>
		internal long TextureBytes { get; set; }
	}

	/// <summary>
	/// What one region bake counted of everything a stop line bounds (ADR 0091): which lines it would have passed, and about how much memory it needed.
	/// </summary>
	internal sealed class BakeCounts {
		internal long Sources { get; set; }
		internal long AssetTriangles { get; set; }
		internal double OccupancyPoints { get; set; }
		internal long GridBytes { get; set; }
		internal long MixedBricks { get; set; }
		internal long FloodStack { get; set; }
		internal long KeptSamples { get; set; }
		internal long SurfaceTriangles { get; set; }
		internal long AtlasTexels { get; set; }
		/// <summary>The bytes of the finer texture levels the sources hold (ADR 0093), in every phase that has the sources.</summary>
		internal long TextureBytes { get; set; }
		/// <summary>The bytes of the region's map of what is painted into its ground picture (<see cref="GroundPaint.Bytes"/>, ADR 0097), in every phase.</summary>
		internal long PaintBytes { get; set; }
		/// <summary>The farthest content reached above or below the lowest ground, metres (<see cref="StructureLimits.HeightAboveGround"/>).</summary>
		internal double HeightReach { get; set; }
		/// <summary>The atlas was made with texels larger than the voxel.</summary>
		internal bool CoarserTexels { get; set; }
		/// <summary>The most memory this bake may come to need, bytes (<see cref="MemoryGate.Limit"/>); no limit for a budgeted bake.</summary>
		internal long MemoryLimit { get; init; } = long.MaxValue;

		/// <summary>Whether a bake with these counts would have left something out or been coarsened under <paramref name="limits"/>.</summary>
		internal bool Passes(StructureLimits limits) =>
			Sources > limits.EmittedTriangles || AssetTriangles >= limits.EmittedTriangles || OccupancyPoints > limits.OccupancyPoints || GridBytes > limits.GridBytes
			|| MixedBricks > limits.MixedBricks || FloodStack > limits.FloodStack || KeptSamples > limits.KeptSamples || SurfaceTriangles > limits.SurfaceTriangles
			|| AtlasTexels > limits.AtlasTexels || HeightReach > limits.HeightAboveGround || CoarserTexels;

		/// <summary>
		/// The memory a bake with these counts takes at its largest phase, by the figures the stop lines are derived from (<see cref="StructureLimits"/>).
		/// </summary>
		internal long PeakBytes() =>
			PaintBytes + Math.Max(Math.Max(Math.Max(EmissionBytes(Sources) + TextureBytes, FloodBytes(MixedBricks, FloodStack)), Math.Max(SamplingBytes(KeptSamples), SurfaceBytes(SurfaceTriangles))),
				AtlasBytes(AtlasTexels));

		// The phases of a bake: what each takes with these counts and, of the one thing that grows in it, as many as its argument says.
		// A list that grows by doubling holds up to twice its items, and half as much again while it is copied.
		private static long Doubled(long items) => items <= 0 ? 0 : (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)items);
		private long SourceBytes => Doubled(Sources) * StructureLimits.BytesPerSourceTriangle + TextureBytes;
		private long SolidBytes => GridBytes + MixedBricks * StructureLimits.BytesPerMixedBrick;
		private long FloodBytes(long bricks, long stack) =>
			SourceBytes + GridBytes + bricks * StructureLimits.BytesPerMixedBrick + Doubled(stack) * StructureLimits.BytesPerFloodEntry * 3 / 2;
		private long SamplingBytes(long samples) => SourceBytes + SolidBytes + Doubled(samples) * StructureLimits.BytesPerKeptSample * 3 / 2;
		private long SurfaceBytes(long triangles) => SolidBytes + KeptSamples * StructureLimits.BytesPerKeptSample + triangles * StructureLimits.BytesPerSurfaceTriangle;
		private long AtlasBytes(long texels) =>
			SourceBytes + Sources * SourceIndex.BytesPerSource + SolidBytes + KeptSamples * StructureLimits.BytesPerColourSample + texels * StructureAtlas.BytesPerTexel;

		// What a bake asks before it takes memory (ADR 0091 amended 2026-12-22): each throws BakeMemoryException where the phase it is in, by what is counted
		// until now, passes MemoryLimit. Every count only grows, so what is refused here would be refused by the finished counts too.
		internal void Require(long bytes) { bytes += PaintBytes; if (bytes > MemoryLimit) throw new BakeMemoryException(bytes, MemoryLimit); }
		/// <summary>For this many bytes beside the sources, before the grid (the map of what is painted, ADR 0097).</summary>
		internal void RequireBesideSources(long bytes) => Require(SourceBytes + bytes);
		/// <summary>For a grid of this many bytes beside the sources.</summary>
		internal void RequireGrid(long bytes) => Require(SourceBytes + bytes);
		/// <summary>For this many mixed bricks, those of <see cref="MixedBricks"/> among them, and a flood stack of this many entries.</summary>
		internal void RequireFlood(long bricks, long stack) => Require(FloodBytes(bricks, stack));
		internal void RequireSamples(long samples) => Require(SamplingBytes(samples));
		/// <summary>For the source triangles read again and their index, and this many atlas texels.</summary>
		internal void RequireAtlas(long texels) => Require(AtlasBytes(texels));

		/// <summary>
		/// Runs a step of the surface with as many triangles as <paramref name="line"/> and the memory allow; past the memory's it throws
		/// <see cref="BakeMemoryException"/>, past the line what the step throws.
		/// </summary>
		internal T WithSurfaceLine<T>(int line, Func<int, T> step) {
			long room = MemoryLimit == long.MaxValue ? line : Math.Max(0, (MemoryLimit - PaintBytes - SurfaceBytes(0)) / StructureLimits.BytesPerSurfaceTriangle);
			if (room >= line) return step(line);
			try { return step((int)room); }
			catch (StructureLimitException) { throw new BakeMemoryException(Math.Max(SurfaceBytes(room + 1), MemoryLimit + 1), MemoryLimit); }
		}

		/// <summary>The memory a list of <paramref name="sources"/> source triangles takes up to its next growth.</summary>
		internal static long EmissionBytes(long sources) =>
			sources <= 0 ? 0 : 3L * (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)sources) * StructureLimits.BytesPerSourceTriangle;

		/// <summary>An upper estimate of the voxel grid's arrays over <paramref name="sources"/> at <paramref name="voxel"/> metres, its strips included.</summary>
		internal static long EstimateGridBytes(List<SourceTriangle> sources, double lowestGround, double voxel, StructureLimits limits) {
			double margin = limits.MarginFor(voxel), minX = -margin, minY = minX, maxX = 256 + margin, maxY = maxX, low = lowestGround, high = lowestGround;
			foreach (var t in sources) {
				if (!double.IsFinite(t.Ax + t.Bx + t.Cx + t.Ay + t.By + t.Cy + t.Az + t.Bz + t.Cz)) continue;
				minX = Math.Min(minX, Math.Min(t.Ax, Math.Min(t.Bx, t.Cx))); maxX = Math.Max(maxX, Math.Max(t.Ax, Math.Max(t.Bx, t.Cx)));
				minY = Math.Min(minY, Math.Min(t.Ay, Math.Min(t.By, t.Cy))); maxY = Math.Max(maxY, Math.Max(t.Ay, Math.Max(t.By, t.Cy)));
				low = Math.Min(low, Math.Min(t.Az, Math.Min(t.Bz, t.Cz))); high = Math.Max(high, Math.Max(t.Az, Math.Max(t.Bz, t.Cz)));
			}
			// The grid reaches one region past the square at most and the height line up and down.
			double brick = VoxelGrid.BrickSide * voxel, columns = (Math.Min(512, maxX) - Math.Max(-256, minX)) / brick + 2, rows = (Math.Min(512, maxY) - Math.Max(-256, minY)) / brick + 2;
			double layers = (Math.Min(high, lowestGround + limits.HeightAboveGround) - Math.Max(low, lowestGround - limits.HeightAboveGround)) / brick + 3;
			return (long)(1.25 * columns * rows * (VoxelGrid.BrickSide * VoxelGrid.BrickSide * StructureLimits.BytesPerGridColumn + layers * StructureLimits.BytesPerGridBrick));
		}

		/// <summary>
		/// What a bake may count, from its emitted sources alone (ADR 0091: a bake asks for its memory before it does its work). One occupancy point is
		/// 1/64 m² of source surface at a 0.25 m voxel and the sampling takes one point in four; the rest are bounds of surfaces that are all visible:
		/// a marching-cubes triangle a point (both sides of a sheet at any slope), an eighth of the flood's mixed-brick voxels waiting at once, and a
		/// texel a point beside two whole pages of gutters and gaps. Hidden surfaces count as well, so a crowded region is overestimated: 1.2 to 1.7 times
		/// the peak by its counts on ADR 0091's scenes.
		/// </summary>
		/// <param name="textureBytes">The finer texture levels the sources hold.</param>
		internal static BakeCounts Estimate(long sources, double occupancyPoints, long gridBytes, long textureBytes = 0) {
			long points = (long)Math.Min(occupancyPoints, 1e15), bricks = Math.Min(points / 256, gridBytes / StructureLimits.BytesPerGridBrick) + 3 * 72 * 72;
			return new BakeCounts {
				Sources = sources, OccupancyPoints = occupancyPoints, GridBytes = gridBytes, TextureBytes = textureBytes, MixedBricks = bricks, FloodStack = bricks * 512, KeptSamples = points / 4,
				SurfaceTriangles = points, AtlasTexels = points + 2L * StructureAtlas.MaxPage * StructureAtlas.MaxPage,
			};
		}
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
	/// while their list grows), surface (bricks, samples, marching-cubes triangles through decimation), colour (samples and their index) and
	/// texture (ADR 0063: the sources emitted again with their index, bricks, samples with their index and the atlas). The voxel grid's
	/// column and brick arrays (<see cref="GridBytes"/>) are alive in every phase. The sources are freed after sampling and the flood stack
	/// after the flood. Lists grow by doubling to a power-of-two line, so a growing list costs at most 1.5 times its items. These are defensive
	/// bounds, not output caps: a tile that passes one is baked again coarser. A bake at a cell size asked for has none of them (<see cref="Unlimited"/>).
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
		/// decimator; its repeat map entry and up-ness, about 32 bytes, are dropped before decimation).
		/// </summary>
		internal const int BytesPerSurfaceTriangle = 400;
		/// <summary>
		/// A parent's vertex cluster, which is one vertex of the decimator's input: its key in the cell map (about 42 bytes with growth), its
		/// fixed-point position sums (72), colour sums (36) and count (6), its border lines (2 with growth), its mean position (24),
		/// and the decimator's per-vertex arrays (position 24, quadric 80, weight 8, the flags, version, first, mark, mark stamp and
		/// map, 135 in all): about 317 bytes; 320 is used. Its triangles are counted at <see cref="BytesPerSurfaceTriangle"/>.
		/// </summary>
		internal const int BytesPerCluster = 320;
		/// <summary>
		/// A child vertex on a parent's border, counted for every child: its weld entry and welded id (about 72 bytes with
		/// growth), the use counts of its border edges while its child is read (about 3 edges at 32), its rim set entry (about 24) and its
		/// distinct position in its cluster's rim or border set (about 64 with growth): about 256; 272 is used.
		/// </summary>
		internal const int BytesPerBorderVertex = 272;
		/// <summary>A voxel grid column (ADR 0063): its ground height (8) and ground count (4), the bake's band flag and marching cubes' solid and
		/// meshed flags (3): 15; 16 is used.</summary>
		internal const int BytesPerGridColumn = 16;
		/// <summary>A brick's entry in the grid's brick arrays: its slot (4), its ground and exterior flags and the surface pass's mark (3).</summary>
		internal const int BytesPerGridBrick = 7;
		/// <summary>A child triangle in a parent's texture (ADR 0063): its hierarchy (<see cref="TriangleBvh.BytesPerTriangle"/>), its owner
		/// (12) and its normal (24).</summary>
		internal const int BytesPerParentTriangle = TriangleBvh.BytesPerTriangle + 36;

		/// <summary>The production limits, from <see cref="StructureBake.MemoryBudgetBytes"/>.</summary>
		internal static readonly StructureLimits Production = For(StructureBake.MemoryBudgetBytes);

		internal long BudgetBytes { get; private init; }
		/// <summary>Source triangles per tile (a prim that would pass it is omitted whole); all of them may come from sculpts and meshes.</summary>
		internal int EmittedTriangles { get; init; }
		internal int MixedBricks { get; private init; }
		internal int FloodStack { get; private init; }
		internal int KeptSamples { get; private init; }
		internal int SurfaceTriangles { get; init; }
		/// <summary>
		/// The voxel grid's column and brick arrays, bytes (<see cref="BytesPerGridColumn"/> per column and <see cref="BytesPerGridBrick"/> per
		/// brick, padded to whole bricks): a grid grown over the void past it (ADR 0063) is baked again coarser.
		/// </summary>
		internal long GridBytes { get; init; }
		/// <summary>
		/// Atlas texels per content (ADR 0063): what the texture phase leaves (the sources emitted again and their index,
		/// <see cref="BytesPerSourceTriangle"/> + <see cref="SourceIndex.BytesPerSource"/> each at their line, the bricks, the kept samples with
		/// their index and the grid) at <see cref="StructureAtlas.BytesPerTexel"/> per texel, a power of two, at least one 64 x 64 page.
		/// </summary>
		internal long AtlasTexels { get; private init; }
		/// <summary>The occupancy points of a tile, counted at half the voxel of each bake level (a prim that would pass it is omitted whole).</summary>
		internal double OccupancyPoints { get; private init; } = StructureBake.MaxOccupancyPoints;
		/// <summary>
		/// The nodes of the map of what is painted (<see cref="GroundPaint"/>, ADR 0097), which is made beside the sources before the grid is: what the budget leaves there at
		/// <see cref="GroundPaint.BytesPerNode"/> each, a power of two (8,388,608, about eight surfaces over one another on the ground of a whole region). A region with more is baked with nothing painted.
		/// </summary>
		internal int PaintNodes { get; init; }
		/// <summary>Content farther than this above or below the lowest ground is dropped, metres.</summary>
		internal double HeightAboveGround { get; private init; } = StructureBake.MaxHeightAboveGround;
		/// <summary>A parent's vertex clusters.</summary>
		internal int ParentClusters { get; private init; } = 1 << 21;
		/// <summary>Three cluster numbers below this fit one 63-bit key; a triangle with a larger one is keyed apart (tests lower it).</summary>
		internal int PackedClusters { get; init; } = 1 << 21;
		/// <summary>These are <see cref="Unlimited"/>'s lines: no budget, only what the bake's arrays can index.</summary>
		internal bool IsUnlimited { get; private init; }

		/// <summary>
		/// How far past a region's square a bake at <paramref name="voxel"/> metres reads and meshes: <see cref="StructureBake.RegionMargin"/>, and with a cell size
		/// asked for at least <see cref="StructureBake.MarginVoxels"/> voxels, so that the band two neighbours bake alike (ADR 0063) lies inside what both of
		/// them read at every size. The solid of the band comes from a strip as wide as the margin on each side of the edge, so a narrower margin loses what
		/// stands in the rest of the band. A budgeted bake takes the wide margin only where it is coarsened so far that the band passes 8 m, at 4 and 8 m
		/// voxels (ADR 0093 amended 2026-12-22), and is the same as ever up to 2 m.
		/// </summary>
		internal double MarginFor(double voxel) => IsUnlimited || StructureBake.SeamBandVoxels * voxel > StructureBake.RegionMargin
			? Math.Max(StructureBake.RegionMargin, StructureBake.MarginVoxels * voxel) : StructureBake.RegionMargin;

		/// <summary>
		/// How far past a region's square a bake at <paramref name="voxel"/> metres reads prims: its margin, and farther where what lies on the ground needs it (ADR 0097). What is paint in the band
		/// that two neighbours bake alike depends on prims up to <see cref="GroundPaint.Decision"/> metres farther out: 8 m in all at 0.25 m voxels, 9 at 0.5, 11 at 1 and 15 at 2, past which the
		/// margin is wide enough. Only prims are read there; the grid is no larger.
		/// </summary>
		internal double ReadMarginFor(double voxel) => Math.Max(MarginFor(voxel), StructureBake.SeamBandVoxels * voxel + GroundPaint.Decision);

		/// <summary>
		/// The lines of a bake at a cell size asked for (ADR 0091): no memory budget, so a bake fails or loses a prim only where an array cannot be longer. Those
		/// are the source triangles' hierarchy (nine coordinates each in one array), the decimator's quadrics (ten numbers a vertex, and a surface has
		/// fewer vertices than triangles) and the lists of samples and waiting voxels. The height line is where a single-precision coordinate becomes
		/// coarser than the lattice quantum the seams rest on (<see cref="VoxelGrid.Quantum"/>).
		/// </summary>
		internal static readonly StructureLimits Unlimited = new() {
			IsUnlimited = true, BudgetBytes = long.MaxValue, EmittedTriangles = Array.MaxLength / 9, MixedBricks = int.MaxValue, FloodStack = Array.MaxLength,
			KeptSamples = Array.MaxLength, SurfaceTriangles = Array.MaxLength / 10, GridBytes = long.MaxValue, AtlasTexels = long.MaxValue,
			OccupancyPoints = double.PositiveInfinity, PaintNodes = Array.MaxLength, HeightAboveGround = 8192, ParentClusters = Array.MaxLength / 10,
		};

		/// <summary>
		/// The lines for <paramref name="budget"/> bytes: a sixth for the mixed bricks, a twenty-fourth for the kept samples (both powers of two)
		/// and a twenty-fourth for the grid's arrays; the emitted triangles the largest power of two that fits emission and sampling and leaves the
		/// texture phase a sixth of the budget for its atlas; the flood stack the largest power of two that fits the flood beside the sources and
		/// bricks; the marching-cubes triangles whatever the surface phase has left; and the atlas whatever the texture phase has left.
		/// </summary>
		internal static StructureLimits For(long budget) {
			static int Floor2(long value) => value < 1 ? 1 : (int)Math.Min(1L << 30, 1L << System.Numerics.BitOperations.Log2((ulong)value));
			int bricks = Floor2(budget / 6 / BytesPerMixedBrick);
			int samples = Floor2(budget / 24 / BytesPerKeptSample);
			long grid = budget / 24;
			long bricksBytes = (long)bricks * BytesPerMixedBrick, fixedBytes = bricksBytes + grid;
			long perSource = BytesPerSourceTriangle + SourceIndex.BytesPerSource;
			long textureFixed = fixedBytes + (long)samples * BytesPerColourSample + budget / 6;
			int emitted = Floor2(Math.Min(Math.Min((budget - fixedBytes) * 2 / (3 * BytesPerSourceTriangle),
				(budget - fixedBytes - (long)samples * BytesPerKeptSample * 3 / 2) / BytesPerSourceTriangle), (budget - textureFixed) / perSource));
			int stack = Floor2((budget - (long)emitted * BytesPerSourceTriangle - fixedBytes) * 2 / (3 * BytesPerFloodEntry));
			int surface = (int)Math.Max(1, Math.Min(int.MaxValue, (budget - fixedBytes - (long)samples * BytesPerKeptSample) / BytesPerSurfaceTriangle));
			long atlas = Math.Max(StructureAtlas.MinPage * StructureAtlas.MinPage, Floor2((budget - (long)emitted * perSource - fixedBytes
				- (long)samples * BytesPerColourSample) / StructureAtlas.BytesPerTexel));
			int nodes = Floor2((budget - (long)emitted * BytesPerSourceTriangle - GroundPaint.MostColumnBytes) / GroundPaint.BytesPerNode);
			return new StructureLimits { BudgetBytes = budget, PaintNodes = nodes, EmittedTriangles = emitted, MixedBricks = bricks, FloodStack = stack, KeptSamples = samples, SurfaceTriangles = surface,
				GridBytes = grid, AtlasTexels = atlas };
		}

		/// <summary>Raises <paramref name="list"/>'s capacity for <paramref name="needed"/> items in powers of two, never past <paramref name="line"/>.</summary>
		/// <param name="growing">Called with the new capacity before it is taken; it may throw. Null for none.</param>
		internal static void Reserve<T>(List<T> list, int needed, int line, Action<int> growing = null) {
			if (needed <= list.Capacity) return;
			int capacity = (int)Math.Min(line, Math.Max(2L * list.Capacity, (long)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)needed)));
			growing?.Invoke(capacity);
			list.Capacity = capacity;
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
		/// <remarks>6: ADR 0068: structures under the water plane are kept (the ground is the terrain alone), and a region tile with water
		/// carries the view-dependent water layout, so every region is baked and drawn again once. 7: the look values a tile carries (the water panes' colour ramp)
		/// are jittered per value under a private salt (ADR 0069), so every region is baked and drawn again once. 8: the skirts are their own primitive,
		/// coloured from the drape's edge (ADR 0074), so every region tile is drawn again once. 9: the skirts carry the drape's edge coordinate and a depth, and the page draws them (ADR 0075), so every region tile is drawn again once.
		/// 10: ADR 0078: a tile has no skirts, no baked water picture and no <c>bed</c> property, its water and panes are one flat colour, and the ocean is one
		/// plain tile, so every region and parent is baked and drawn again once. 11: ADR 0094: an atlas page whose charts end in its upper half is stored as that
		/// half, and the water property image is stored as one picture for the depth and one for the shares, so every region and parent is baked and drawn again once. 12: ADR 0096: the vertices lie on
		/// the tile's lattice and are stored in 16 bits, and the colour pictures are KTX2, so every region and parent is baked and drawn again once. 13: the review of ADR 0097: every region works out a
		/// prim's vertices in its owner's frame, narrow faces and the cubes at an edge keep their support, and what paint ends at stands where it is, so every region and parent is baked and drawn again once.
		/// 14: what floats over the edge of paint is no longer joined to it (ADR 0097), and the highest roof of a region has no holes (ADR 0060), so every region and parent is baked and drawn again once.
		/// 15: what goes into the ground is meshed on under it, and a surface that goes through it is not painted, so every region and parent is baked and drawn again once.</remarks>
		internal const int BakeVersion = 15;
		/// <summary>
		/// The version of the lighting a bake reads (ADR 0063), part of the reuse key: raise it whenever a change to the shared lighting code
		/// (<see cref="LightGrade"/>, <see cref="SceneLights"/>, <see cref="Projector"/>, the environment frames) or the shadow tracer can
		/// change a lit texel or the drape. 2: the display step baked into the drape and the texels. 3: a texel, and a painted surface of the drape,
		/// is lit with its source's smooth normal, a mesh's, a sculpt's or a round prim's (ADR 0099).
		/// </summary>
		internal const int LightingVersion = 3;
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(StructureBake));
		/// <summary>
		/// The version of the shared per-prim path the bake reads, part of the reuse key: raise it whenever a change to placement,
		/// the parametric, sculpt or mesh geometry and its simplification tiers, the asset geometry cache, the face sampler (colours, alpha,
		/// materials) or an omission rule can change any triangle, texture coordinate or colour a prim submits. A 2D-only change (raster, shading,
		/// environment) does not. <see cref="TextureCache.ProcessedValuesVersion"/> is in the key as well.
		/// </summary>
		internal const int GeometryVersion = 1;
		/// <summary>
		/// The PBR terms of the reuse key (ADR 0083), written <b>only</b> when a bake's input prims hold a PBR face (a render-material parameter,
		/// <see cref="PbrFaceSet"/>), so a region without one keeps the key it had and is not baked again. <see cref="PbrGeometryVersion"/> is the
		/// geometry side (which PBR faces are drawn or omitted, and with what colour: 1, every PBR face omitted; 2, ADR 0083, a face whose
		/// material has factors and at most a base colour texture is drawn in its base colour, the stored checked materials of
		/// <see cref="ProcessedKinds.PbrMaterial"/> included; 3, ADR 0083 amended, a face with a normal, metallic-roughness or emissive texture is drawn too,
		/// its data textures read as kind 5 chains), and <see cref="PbrLightingVersion"/> the lighting side (1: PBR texels are lit as
		/// legacy ones, by <see cref="LightGrade"/>; 2, ADR 0083 amended, a texel whose hit is a PBR face is lit by <see cref="PbrShade"/>, viewed head-on,
		/// from the material sample the transfer carries). Raise each when a PBR change alters what a PBR region bakes.
		/// </summary>
		internal const int PbrGeometryVersion = 3, PbrLightingVersion = 2;
		/// <summary>The region tile's voxel, metres.</summary>
		internal const double RegionVoxel = 0.25;
		/// <summary>Columns of margin round a region's square, metres.</summary>
		internal const double RegionMargin = 8;
		/// <summary>The least margin of a bake at a cell size asked for, or coarsened to 4 or 8 m, in voxels (<see cref="StructureLimits.MarginFor"/>): twice <see cref="SeamBandVoxels"/>, within a brick.</summary>
		internal const int MarginVoxels = 8;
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
		/// <summary>
		/// How many voxels deep a structure goes on under the ground it stands in. The page draws a terrain that lies up to <see cref="TileMesh.BaseMaxError"/> under the bake's, whose voxels end up to half a one
		/// off it, so a structure that ended at the ground could hang over what is drawn. Two are deeper than both at every voxel size. No deeper: what lies further down is nobody's to see.
		/// </summary>
		internal const int BurialLayers = 2;
		/// <summary>The farthest a vertex looks for its colour sample, in voxels.</summary>
		private const int ColourReach = 16;
		private const int FallbackGrey = 0x808080;

		/// <summary>The voxel at zoom <paramref name="zoom"/>: 0.25 m x 2^(z-1), or as many times the region tiles' own <paramref name="leaf"/> (ADR 0093).</summary>
		internal static double VoxelAt(int zoom, double leaf = RegionVoxel) => leaf * (1L << (zoom - 1));
		/// <summary>The decimation tolerance T at zoom <paramref name="zoom"/>: half a voxel.</summary>
		internal static double ToleranceAt(int zoom) => VoxelAt(zoom) / 2;

		/// <summary>
		/// The geometric error a content made at a coarser voxel or cell than its zoom's own (0.25 m doubled per zoom, whatever size was asked for) carries, metres: three times it. A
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
		/// shared edges are inputs, so an edit elsewhere in a neighbour changes neither this region's key nor its bake. A mesh posed on a skeleton (ADR 0092)
		/// is an input where the extents of its pose reach the grown square.
		/// </summary>
		/// <param name="whole">The region whose own prims are all inputs, however far they reach (a region with a void edge draws them whole
		/// there, ADR 0063); null for none.</param>
		/// <param name="hood">The region's neighbourhood: a prim over a neighbour's square above that region's altitude line is
		/// left out too, as its own region leaves it out; null for the region's own line only.</param>
		/// <param name="margin">The bake's margin (<see cref="StructureLimits.MarginFor"/>), metres.</param>
		internal static List<Prim> Inputs(IEnumerable<Prim> prims, double maxPrimHeight, Guid? whole = null, Neighbourhood hood = null, double margin = RegionMargin) {
			var inputs = new List<Prim>();
			foreach (var prim in prims) {
				if (prim.IsPlant || prim.IsNeverDrawn || !OBBRenderer.TryPlace(prim, out var pos, out _) || OBBRenderer.AboveAltitude(pos, maxPrimHeight)
					|| hood != null && hood.AboveAltitude(pos)) continue;
				if (whole.HasValue && prim.RegionId == whole) { inputs.Add(prim); continue; }
				if (prim.Pose is AnimeshPose posed) { // it reaches where its pose says, whatever its prim's scale (ADR 0092)
					if (posed.Max.X > -margin && posed.Min.X < 256 + margin && posed.Max.Y > -margin && posed.Min.Y < 256 + margin) inputs.Add(prim);
					continue;
				}
				double reach = ReachFactor * prim.Scale.Length();
				if (pos.X + reach <= -margin || pos.X - reach >= 256 + margin || pos.Y + reach <= -margin || pos.Y - reach >= 256 + margin)
					continue;
				inputs.Add(prim);
			}
			return inputs;
		}

		/// <summary>The altitude bound of a region's prims (issue #23), as the 2D tile uses it.</summary>
		internal static double MaxPrimHeight(Terrain terrain) => terrain.TerrainHeightMin + 256.0;

		/// <summary>
		/// The eight neighbour positions of a region (ADR 0063), one bit each: bit <see cref="NeighbourBit"/>(dx, dy). A set bit is a member region
		/// there (online, or offline with a known position): the bake clips its structures along that edge or corner as before. A clear bit is the
		/// void: the region's own prims are kept whole there, within the bake's margin.
		/// </summary>
		internal const int AllNeighbours = 0xFF;
		internal static int NeighbourBit(int dx, int dy) {
			if (dx is < -1 or > 1 || dy is < -1 or > 1 || dx == 0 && dy == 0) throw new ArgumentOutOfRangeException(nameof(dx));
			int index = (dy + 1) * 3 + (dx + 1);
			return 1 << (index > 4 ? index - 1 : index);
		}
		/// <summary>The neighbour mask of a region whose grid neighbours are given by <paramref name="occupied"/>(dx, dy).</summary>
		internal static int NeighbourMask(Func<int, int, bool> occupied) {
			int mask = 0;
			for (int dy = -1; dy <= 1; ++dy)
				for (int dx = -1; dx <= 1; ++dx)
					if ((dx != 0 || dy != 0) && occupied(dx, dy)) mask |= NeighbourBit(dx, dy);
			return mask;
		}

		/// <summary>
		/// Runs a region's prims through the renderer's per-prim path in its all-facings mode, by the one prim loop of a region render, under the
		/// input budgets (a prim that would pass the emitted-triangle or occupancy budget is omitted whole, in query order). Plants are passed over
		/// in ADR 0060 (ADR 0080 adds them through the same loop). Each triangle carries its face's emissive flag (the 2D rule) and whether its prim
		/// is another region's (<paramref name="own"/> given and the prim's region not it).
		/// </summary>
		internal static Task<StructureSources> EmitAsync(OBBRenderer renderer, Terrain terrain, IEnumerable<Prim> prims, CancellationToken cancellationToken) =>
			EmitAsync(renderer, terrain, prims, RegionVoxel, StructureLimits.Production, cancellationToken);

		/// <summary>The steps of a metre a source's vertices are rounded to in their own region's frame.</summary>
		private const int VertexUnits = 1 << 20;

		/// <param name="voxel">The voxel the sources are for (the occupancy budget counts points at half of it).</param>
		/// <param name="ownWhole">The region's own prims are emitted however far they reach (a void edge, ADR 0063).</param>
		/// <param name="hood">The region's neighbourhood: the altitude rule over its neighbours' squares and the owner of each prim);
		/// null for the region's own line, and the owner by the block holding a prim's centre.</param>
		/// <param name="growing">Awaited with the sources so far (their triangles and texture bytes) after each prim, so a bake without budgets can ask for their
		/// memory (ADR 0093); null for none.</param>
		/// <param name="holding">Called with the bytes of the sources before their list grows (the old list and the new) and after each prim (the list and its
		/// textures): it may throw to end the bake (<see cref="BakeCounts.Require"/>); null for none.</param>
		internal static async Task<StructureSources> EmitAsync(OBBRenderer renderer, Terrain terrain, IEnumerable<Prim> prims, double voxel, StructureLimits limits,
				CancellationToken cancellationToken, Guid? own = null, bool ownWhole = false, Neighbourhood hood = null, Func<long, long, Task> growing = null,
				Action<long> holding = null) {
			var sources = new StructureSources();
			var triangles = sources.Triangles;
			// One prim's triangles wait here until they are known to fit, so the tile's list never grows past its line.
			var pending = new List<SourceTriangle>();
			bool foreign = false;
			byte owner = SourceTriangle.OwnBlock;
			// A prim is placed in its own region's frame, to a millionth of a metre, and the whole regions between that frame and this one are added in double precision, which is
			// exact. So every region that reads it has the same vertices, and whatever follows from them (ADR 0097, the review's S2).
			double east = 0, north = 0;
			static double Fixed(float metres) => Math.Round(metres * (double)VertexUnits) / VertexUnits;
			OBBRenderer.PrimPass pass = null;
			pass = new OBBRenderer.PrimPass(renderer,
				(a, b, c, ua, ub, uc, sampler, emissive) => pending.Add(new SourceTriangle(Fixed(a.X) + east, Fixed(a.Y) + north, Fixed(a.Z), Fixed(b.X) + east, Fixed(b.Y) + north, Fixed(b.Z),
					Fixed(c.X) + east, Fixed(c.Y) + north, Fixed(c.Z), ua, ub, uc, sampler, emissive, foreign, owner, pass.VertexNormals)),
				DetailPixels, DetailPixels, regionBounded: true) {
				AllFacings = true,
				MeshDetail = MeshSimplifier.BakeDetail,
				AssetTriangleShare = limits.IsUnlimited ? int.MaxValue : limits.EmittedTriangles,
				Cell = limits.IsUnlimited ? voxel : 0,
				RegionMargin = (float)limits.ReadMarginFor(voxel),
				ReadEmissive = true,
				ReadNormals = true,
			};
			double occupancy = 0, spacing = voxel / 2;
			await OBBRenderer.ForEachRegionPrimAsync(prims, MaxPrimHeight(terrain), (_, _, _) => Task.CompletedTask, async (prim, pos, rot) => {
				pending.Clear();
				if (hood != null && hood.AboveAltitude(pos)) return;
				foreign = own.HasValue && prim.RegionId != own;
				owner = !foreign ? SourceTriangle.OwnBlock : hood?.OwnerOf(prim.RegionId, pos) ?? Neighbourhood.CodeAt(pos);
				pass.Unbounded = ownWhole && own.HasValue && !foreign;
				if (!OBBRenderer.TryPlace(prim, true, out var stored, out _)) return;
				pass.StoredFrame = prim.FrameOffset;
				(east, north) = (prim.FrameOffset.X, prim.FrameOffset.Y);
				await pass.AddAsync(prim, stored, rot, cancellationToken).ConfigureAwait(false);
				double points = 0;
				foreach (var t in pending)
					if (t.Normal(out _, out _, out _, out double area)) points += SurfaceLattice.Estimate(area, spacing);
				if (triangles.Count + pending.Count > limits.EmittedTriangles || occupancy + points > limits.OccupancyPoints) ++sources.BudgetOmitted;
				else {
					int before = triangles.Capacity;
					StructureLimits.Reserve(triangles, triangles.Count + pending.Count, limits.EmittedTriangles,
						holding == null ? null : capacity => holding(((long)before + capacity) * StructureLimits.BytesPerSourceTriangle + pass.TextureBytes));
					if (pending.Count > 0) sources.Prims.Add((triangles.Count, prim.Id));
					triangles.AddRange(pending);
					occupancy += points;
				}
				holding?.Invoke((long)triangles.Capacity * StructureLimits.BytesPerSourceTriangle + pass.TextureBytes);
				if (growing != null) await growing(triangles.Count, pass.TextureBytes).ConfigureAwait(false);
			}, cancellationToken).ConfigureAwait(false);
			sources.ShareOmitted = pass.ShareOmitted;
			sources.OccupancyPoints = occupancy;
			sources.AssetTriangles = pass.AssetTriangles;
			sources.DependsOnCell = pass.DependsOnCell;
			sources.TextureBytes = pass.TextureBytes;
			return sources;
		}

		/// <summary>
		/// A region tile's structure mesh from its sources, or null when nothing of it survives: the geometry (<see cref="Geometry"/>), then its
		/// texture (<see cref="Texture"/>) from a copy of the sources (production emits them again instead, see
		/// <see cref="RegionStructureBaker"/>). <paramref name="terrainAt"/> gives the terrain height at a point of the region square (clamped by
		/// the caller to [0, 255]). Throws <see cref="StructureLimitException"/> past a stop line.
		/// </summary>
		internal static StructureMesh BakeRegion(List<SourceTriangle> sources, Func<double, double, double> terrainAt, double waterHeight,
				CancellationToken cancellationToken, BakeMeasurement measurement = null) =>
			BakeRegion(sources, terrainAt, waterHeight, 0, StructureLimits.Production, cancellationToken, measurement);

		/// <param name="level">The coarsening level: the voxel is <see cref="RegionVoxel"/> x 2^level, at most <see cref="MaxRegionCoarsening"/>.</param>
		/// <param name="neighbours">The region's neighbour mask (<see cref="NeighbourBit"/>).</param>
		/// <param name="lighting">The region's lighting; null bakes unlit albedo (environments disabled).</param>
		/// <param name="world">The region's south-west corner in grid metres (its grid position times 256): the frame its lattices align to.</param>
		internal static StructureMesh BakeRegion(List<SourceTriangle> sources, Func<double, double, double> terrainAt, double waterHeight, int level,
				StructureLimits limits, CancellationToken cancellationToken, BakeMeasurement measurement = null, int neighbours = AllNeighbours,
				StructureLighting lighting = null, (double East, double North) world = default) {
			var copy = new List<SourceTriangle>(sources);
			var geometry = Geometry(sources, terrainAt, waterHeight, level, neighbours, limits, cancellationToken, measurement, world);
			if (geometry == null) return null;
			var index = new SourceIndex(copy, null, geometry.Voxel, cancellationToken);
			var tracer = new ShadowTracer(geometry.Grid, terrainAt, geometry.Voxel, index);
			return Texture(geometry, index, lighting?.Bind(tracer), limits, cancellationToken, measurement);
		}

		/// <summary>
		/// A region bake's geometry (ADR 0060, 0063): the decimated surface, the voxel grid after its flood (the shadow tracer's), the kept samples
		/// and the visibility rule, for its texture. The grid is released with this object.
		/// </summary>
		internal sealed class RegionGeometry {
			internal double Voxel { get; init; }
			internal int Level { get; init; }
			internal double[] Positions { get; init; }
			internal int[] Indices { get; init; }
			internal VoxelGrid Grid { get; init; }
			internal List<Sample> Samples { get; init; }
			/// <summary>The PBR faces' side table: a kept sample's <see cref="Sample.Pbr"/> is one more than its entry's index, 0 for a legacy face.</summary>
			internal List<PbrFaceShading> PbrFaces { get; init; }
			/// <summary>Whether a point of a source triangle (foreign or not) is visible: in a column the region draws, above the ground and water.</summary>
			internal Func<double, double, double, bool, bool> Visible { get; init; }
			/// <summary>Whether a point lies in the ground the region draws, no deeper than its structures go on under it (<see cref="BurialLayers"/>).</summary>
			internal Func<double, double, double, bool> Buried { get; init; }
			/// <summary>The terrain's height at a point where there is ground.</summary>
			internal Func<double, double, double> GroundAt { get; init; }
		}

		/// <summary>The region square's 3 x 3 block (0 west or south of it, 1 inside, 2 east or north) of a coordinate (metres).</summary>
		private static int Block(double coordinate) => coordinate < 0 ? 0 : coordinate < 256 ? 1 : 2;
		/// <summary>Whether the block (bx, by) is drawn by this region: its own square, or the void (no neighbour there).</summary>
		private static bool Draws(int neighbours, int bx, int by) => bx == 1 && by == 1 || (neighbours & NeighbourBit(bx - 1, by - 1)) == 0;
		/// <summary>Whether the block (bx, by) is a member region's: this region's square or a neighbour's.</summary>
		private static bool Member(int neighbours, int bx, int by) => bx == 1 && by == 1 || (neighbours & NeighbourBit(bx - 1, by - 1)) != 0;

		/// <summary>
		/// Voxels on each side of an edge between two member regions over which both bake the same solid (ADR 0063): no ground (the
		/// two terrains differ there), every prim occupies, every point of one is visible, and the solid is the occupied voxels alone (the flood
		/// sees each region's whole grid, which differs), so the marching-cubes cubes that straddle the edge and the samples that support them
		/// are the same in both. Four covers the cubes' corners, the support filter's reach and the samples' exterior tests.
		/// </summary>
		internal const int SeamBandVoxels = 4;

		/// <summary>
		/// The geometry of a region bake from its sources (consumed: the list is emptied once sampled, to free its memory before the surface work),
		/// or null when nothing of it survives (ADR 0060, 0063).
		/// <list type="bullet">
		/// <item><b>Seams.</b> Along an edge or corner with a member neighbour, the surface is meshed one cube past the edge from the same solid
		/// both regions bake there (<see cref="SeamBandVoxels"/>), then cut exactly at the edge: the two regions' rims are the same vertices.</item>
		/// <item><b>The void.</b> Over a void edge only the region's own prims occupy and sample, whole and closed however far they reach (owner,
		/// 2026-12-14): the grid grows past the margin to hold them, up to the neighbouring cell's far side, and the void has no ground.</item>
		/// </list>
		/// Every lattice aligns to the grid (<paramref name="world"/>), heights to whole voxels, so the solids neighbours bake agree.
		/// </summary>
		/// <param name="hood">The region's neighbourhood: a neighbour's ground under the margin over its square; null for the
		/// region's own terrain at its nearest edge.</param>
		/// <param name="counts">Receives what the bake counted (ADR 0091); null for nobody.</param>
		/// <param name="paint">What of the sources is painted into the ground picture (ADR 0097) and so not made solid; the bake tells it what can be seen
		/// (<see cref="GroundPaint.Show"/>), also when nothing solid is left. Null: nothing is.</param>
		internal static RegionGeometry Geometry(List<SourceTriangle> sources, Func<double, double, double> terrainAt, double waterHeight, int level, int neighbours,
				StructureLimits limits, CancellationToken cancellationToken, BakeMeasurement measurement = null, (double East, double North) world = default,
				Neighbourhood hood = null, BakeCounts counts = null, GroundPaint paint = null) {
			if (level is < 0 or > MaxRegionCoarsening) throw new ArgumentOutOfRangeException(nameof(level));
			if (sources.Count == 0) return null;
			counts ??= new BakeCounts();
			double v = RegionVoxel * (1 << level), margin = limits.MarginFor(v);
			int marginColumns = (int)Math.Round(margin / v), inner = (int)Math.Round(256 / v);
			double band = SeamBandVoxels * v;
			bool IsMember(int bx, int by) => Member(neighbours, bx, by);
			bool IsDrawn(int bx, int by) => Draws(neighbours, bx, by);
			// A point of a member block within the band of an edge whose other side is a member too.
			bool Band(double x, double y) {
				int bx = Block(x), by = Block(y);
				if (!IsMember(bx, by)) return false;
				return Math.Abs(x) < band && IsMember(x < 0 ? 1 : 0, by) || Math.Abs(x - 256) < band && IsMember(x < 256 ? 2 : 1, by)
					|| Math.Abs(y) < band && IsMember(bx, y < 0 ? 1 : 0) || Math.Abs(y - 256) < band && IsMember(bx, y < 256 ? 2 : 1);
			}
			static bool Overlaps(double min, double max, int block) => block == 0 ? min < 0 : block == 1 ? max >= 0 && min < 256 : max >= 256;

			// The grid's extent past the square on each side: the margin, or as far as the region's own prims reach over a void block there.
			int west = marginColumns, east = marginColumns, south = marginColumns, north = marginColumns;
			double lowestOpen = double.PositiveInfinity;
			foreach (var t in sources) {
				double minX = Math.Min(t.Ax, Math.Min(t.Bx, t.Cx)), maxX = Math.Max(t.Ax, Math.Max(t.Bx, t.Cx));
				double minY = Math.Min(t.Ay, Math.Min(t.By, t.Cy)), maxY = Math.Max(t.Ay, Math.Max(t.By, t.Cy)), minZ = Math.Min(t.Az, Math.Min(t.Bz, t.Cz));
				if (!double.IsFinite(minX + maxX + minY + maxY + minZ)) continue;
				// Content over the band or the void, where there is no ground, sets how deep the grid goes.
				if (Math.Abs(minX) < band || Math.Abs(maxX) < band || minX < 0 && maxX > 0 || Math.Abs(minX - 256) < band || Math.Abs(maxX - 256) < band || minX < 256 && maxX > 256
					|| Math.Abs(minY) < band || Math.Abs(maxY) < band || minY < 0 && maxY > 0 || Math.Abs(minY - 256) < band || Math.Abs(maxY - 256) < band || minY < 256 && maxY > 256)
					if (minX < 256 + margin && maxX > -margin && minY < 256 + margin && maxY > -margin) lowestOpen = Math.Min(lowestOpen, minZ);
				if (t.Foreign) continue;
				bool overVoid = false;
				for (int by = 0; by < 3 && !overVoid; ++by)
					for (int bx = 0; bx < 3 && !overVoid; ++bx) overVoid = !IsMember(bx, by) && Overlaps(minX, maxX, bx) && Overlaps(minY, maxY, by);
				if (!overVoid) continue;
				lowestOpen = Math.Min(lowestOpen, minZ);
				if (minX < -margin) west = Math.Max(west, (int)Math.Min(inner, Math.Ceiling(-minX / v) + 1));
				if (maxX > 256 + margin) east = Math.Max(east, (int)Math.Min(inner, Math.Ceiling((maxX - 256) / v) + 1));
				if (minY < -margin) south = Math.Max(south, (int)Math.Min(inner, Math.Ceiling(-minY / v) + 1));
				if (maxY > 256 + margin) north = Math.Max(north, (int)Math.Min(inner, Math.Ceiling((maxY - 256) / v) + 1));
			}
			// Whole bricks past the square on every side, so brick boundaries fall on a grid-wide lattice (16 voxels divide 256 m at every level)
			// and neighbours sort the same voxels into the same bricks.
			int Bricks(int columns) => (columns + VoxelGrid.BrickSide - 1) / VoxelGrid.BrickSide * VoxelGrid.BrickSide;
			west = Bricks(west); east = Bricks(east); south = Bricks(south); north = Bricks(north);
			int columnsX = west + inner + east, columnsY = south + inner + north;
			double originX = -west * v, originY = -south * v;
			long Padded(int n) => (n + VoxelGrid.BrickSide - 1) / VoxelGrid.BrickSide * (long)VoxelGrid.BrickSide;
			if (Padded(columnsX) * Padded(columnsY) * StructureLimits.BytesPerGridColumn > limits.GridBytes)
				throw new StructureLimitException($"the voxel grid's {columnsX} x {columnsY} columns pass its line of {limits.GridBytes} bytes");

			counts.RequireGrid(Padded(columnsX) * Padded(columnsY) * StructureLimits.BytesPerGridColumn);

			// The strips both neighbours flood alike: along each edge shared with a member, the margin's width on each side
			// and the edge's own length; within the band, away from the corners, the solid is the strip's.
			var strips = new List<(int I0, int J0, int NI, int NJ)>();
			sbyte Strip(bool shared, int i0, int j0, int ni, int nj) {
				if (!shared) return 0;
				strips.Add((i0, j0, ni, nj));
				return (sbyte)strips.Count;
			}
			sbyte westStrip = Strip(IsMember(0, 1), west - marginColumns, south, 2 * marginColumns, inner);
			sbyte eastStrip = Strip(IsMember(2, 1), west + inner - marginColumns, south, 2 * marginColumns, inner);
			sbyte southStrip = Strip(IsMember(1, 0), west, south - marginColumns, inner, 2 * marginColumns);
			sbyte northStrip = Strip(IsMember(1, 2), west, south + inner - marginColumns, inner, 2 * marginColumns);
			// The band's solid at a column: its edge's strip away from the corners, else (the corners) the occupied voxels alone.
			sbyte BandSolid(double x, double y) {
				bool alongY = Block(y) == 1 && Math.Abs(y) >= band && Math.Abs(y - 256) >= band;
				bool alongX = Block(x) == 1 && Math.Abs(x) >= band && Math.Abs(x - 256) >= band;
				if (Math.Abs(x) < band && alongY && westStrip > 0) return westStrip;
				if (Math.Abs(x - 256) < band && alongY && eastStrip > 0) return eastStrip;
				if (Math.Abs(y) < band && alongX && southStrip > 0) return southStrip;
				if (Math.Abs(y - 256) < band && alongX && northStrip > 0) return northStrip;
				return 0;
			}
			// The lines a face may lie in and be cut at, with a member on one side somewhere along them: their faces go to their owners.
			var xLines = new List<int>(); var yLines = new List<int>();
			if (IsMember(0, 0) || IsMember(0, 1) || IsMember(0, 2)) xLines.Add(west);
			if (IsMember(2, 0) || IsMember(2, 1) || IsMember(2, 2)) xLines.Add(west + inner);
			if (IsMember(0, 0) || IsMember(1, 0) || IsMember(2, 0)) yLines.Add(south);
			if (IsMember(0, 2) || IsMember(1, 2) || IsMember(2, 2)) yLines.Add(south + inner);

			var ground = new double[columnsX * columnsY];
			var bandColumn = new sbyte[columnsX * columnsY];
			double lowestGround = double.PositiveInfinity;
			for (int j = 0; j < columnsY; ++j) {
				cancellationToken.ThrowIfCancellationRequested();
				double cy = originY + (j + 0.5) * v;
				for (int i = 0; i < columnsX; ++i) {
					double cx = originX + (i + 0.5) * v;
					double g;
					bandColumn[j * columnsX + i] = -1;
					int bx = Block(cx), by = Block(cy);
					if (Band(cx, cy)) { g = double.NegativeInfinity; bandColumn[j * columnsX + i] = BandSolid(cx, cy); }
					else if (!IsMember(bx, by)) g = double.NegativeInfinity; // the void: no ground and no sea floor
					// The ground is the terrain alone (ADR 0068, superseding D15's water clip): what stands under the water is kept, so
					// the page's translucent water shows it; a generic client's opaque water still hides it.
					else if (hood?.GroundOf(bx, by) is { } owned) g = owned.Height(cx, cy);
					else g = terrainAt(Math.Clamp(cx, 0, 255), Math.Clamp(cy, 0, 255));
					ground[j * columnsX + i] = g;
					if (double.IsFinite(g)) lowestGround = Math.Min(lowestGround, g);
				}
			}
			if (!double.IsFinite(lowestGround)) lowestGround = waterHeight;
			bool Visible(double x, double y, double z, bool foreign) {
				if (Band(x, y)) return true;
				int bx = Block(x), by = Block(y);
				if (bx == 1 && by == 1) return z >= terrainAt(Math.Min(x, 255), Math.Min(y, 255)) - TerrainSlack;
				return !foreign && !IsMember(bx, by);
			}
			double OwnGround(double x, double y) => terrainAt(Math.Clamp(x, 0, 255), Math.Clamp(y, 0, 255));
			bool Buried(double x, double y, double z) => Block(x) == 1 && Block(y) == 1 && !Band(x, y) && OwnGround(x, y) - z is > TerrainSlack and var depth && depth <= (BurialLayers + 0.5) * v;
			// Over the void only the region's own prims occupy (ADR 0063), so another region's prim never closes or shapes what this one draws there.
			bool Occupies(double x, double y, bool foreign) => !foreign || IsMember(Block(x), Block(y));
			int BlockOfColumn(int c, int edge, int count) => c < edge ? 0 : c < edge + inner ? 1 : 2;
			bool DrawnColumn(int i, int j) => IsDrawn(BlockOfColumn(i, west, columnsX), BlockOfColumn(j, south, columnsY));
			// The solid counts in the columns this region draws and the bands it shares with its neighbours.
			// (The grid's columns padded to whole bricks past its far sides are air.)
			bool SolidColumn(int i, int j) => i < columnsX && j < columnsY && (DrawnColumn(i, j) || bandColumn[j * columnsX + i] >= 0);
			// A cube (by its highest corner) is meshed when any of its four columns is drawn; what lies past an edge is cut off after.
			bool Cube(int i, int j) {
				for (int dj = -1; dj <= 0; ++dj)
					for (int di = -1; di <= 0; ++di) {
						int ci = i + di, cj = j + dj;
						if (ci >= 0 && cj >= 0 && ci < columnsX && cj < columnsY && DrawnColumn(ci, cj)) return true;
					}
				return false;
			}
			// Heights on whole bricks of a grid-wide lattice, so neighbours' cubes share their corners and their bricks; no deeper than the height
			// line under the ground.
			double lowest = Math.Max(Math.Min(lowestGround, lowestOpen), lowestGround - limits.HeightAboveGround);
			if (double.IsFinite(lowestOpen)) counts.HeightReach = Math.Max(0, lowestGround - lowestOpen);
			double brick = VoxelGrid.BrickSide * v;
			double z0 = (Math.Floor((lowest - (1 + BurialLayers) * v) / brick)) * brick;
			return Surface(sources, v, level, originX, originY, columnsX, columnsY, ground, bandColumn, strips, xLines, yLines, z0, lowestGround + limits.HeightAboveGround,
				Visible, Buried, OwnGround, Occupies, SolidColumn, Cube, (x, y) => IsDrawn(Block(x), Block(y)), world, limits, cancellationToken, measurement, counts, paint);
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
		/// one at their mean position with their mean colour, a triangle that collapses or repeats an earlier one is dropped (next to a border
		/// only a repeat facing the same way),
		/// and the decimator makes a light pass at half a cell. Vertices on the node's square edges are pinned to their edge and cluster only
		/// with vertices on it, at the mean of the distinct rim positions in their cell (<see cref="RimVertices"/>), so the decimator keeps them
		/// and neighbouring parents share their edge bit for bit. A clustering that would pass the memory budget (the children's meshes counted)
		/// is done again with cells twice as large, until it fits; the mesh then carries the geometric error of its cell.
		/// It carries its children's errors too, when larger. Null when nothing is left.
		/// </summary>
		internal static StructureMesh BakeParent(IReadOnlyList<ParentPart> children, int zoom, CancellationToken cancellationToken, BakeMeasurement measurement = null) =>
			BakeParent(children, zoom, StructureLimits.Production, cancellationToken, measurement).Mesh;

		/// <param name="leaf">The voxel of the region tiles, metres (ADR 0093): the cell is this doubled per zoom.</param>
		internal static ParentBake BakeParent(IReadOnlyList<ParentPart> children, int zoom, StructureLimits limits, CancellationToken cancellationToken,
				BakeMeasurement measurement = null, double leaf = RegionVoxel) {
			double size = 256d * (1L << (zoom - 1));
			long childBytes = 0, childTriangles = 0;
			double childError = 0;
			foreach (var child in children) {
				childBytes += child.Mesh.Bytes();
				childTriangles += child.Mesh.TriangleCount;
				childError = Math.Max(childError, child.Mesh.Error);
			}
			string passed = null;
			for (double cell = VoxelAt(zoom, leaf); ; cell *= 2) {
				StructureMesh mesh;
				try {
					var clustered = Cluster(children, cell, size, limits.BudgetBytes - childBytes, limits.ParentClusters, limits.PackedClusters, cancellationToken, measurement);
					long texels = Math.Max(StructureAtlas.MinPage * StructureAtlas.MinPage,
						Math.Min(limits.AtlasTexels, (limits.BudgetBytes - childBytes - childTriangles * StructureLimits.BytesPerParentTriangle) / StructureAtlas.BytesPerTexel));
					mesh = clustered.Positions == null ? null : TextureParent(children, clustered.Positions, clustered.Indices, cell, texels, cancellationToken, measurement);
				}
				catch (StructureLimitException limit) when (cell * 4 <= size) {
					passed = limit.Message;
					continue;
				}
				double error = Math.Max(childError, cell > VoxelAt(zoom) ? CoarseningError(cell) : 0);
				if (mesh != null && error > 0) mesh = mesh.WithError(error);
				return new ParentBake(StructureLattice.Snap(mesh, StructureLattice.Step(zoom)), cell, passed);
			}
		}

		/// <summary>
		/// About what a parent's bake needs at its peak beside nothing else (ADR 0091), by the figures of its stop line: the children's meshes, a cluster
		/// for each of their vertices at most, their triangles in the clustering and in the transfer, and as many texels as they have.
		/// </summary>
		internal static long EstimateParentBytes(IReadOnlyList<ParentPart> children) {
			long bytes = 0;
			foreach (var child in children) {
				bytes += child.Mesh.Bytes() + (long)child.Mesh.VertexCount * StructureLimits.BytesPerCluster
					+ (long)child.Mesh.TriangleCount * (StructureLimits.BytesPerSurfaceTriangle + StructureLimits.BytesPerParentTriangle);
				foreach (var page in child.Mesh.Pages ?? []) bytes += (long)page.Width * page.Width * StructureAtlas.BytesPerTexel; // as squares, as the parent packs its own
			}
			return bytes;
		}

		private static (double[] Positions, int[] Indices) Cluster(IReadOnlyList<ParentPart> children, double cell, double size, long available, int maxClusters, int packedClusters,
				CancellationToken cancellationToken, BakeMeasurement measurement) {
			var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
			void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
			const double edge = 1e-6;
			var cells = new Dictionary<long, int>(Decimator.MixedKey.Instance);
			// Positions are summed in fixed point (2^-20 m), exactly, so a cluster's mean does not depend on the order of its members and two
			// neighbouring parents give identical positions to the vertices they share on their common edge.
			var sums = new List<Int128>();
			var counts = new List<int>();
			// The border lines a cluster lies on: x = 0 (1), x = size (2), y = 0 (4), y = size (8); 0 inside.
			var lines = new List<byte>();
			// A border cluster's representative (owner): the mean of the distinct positions of its rim members, the vertices
			// of the children's open edges along the border, which the neighbouring parent's children have too, bit for bit. A vertex on the
			// border off the rim (a face lying in the border plane is one region's only) joins the cluster but does not move it. A border cluster
			// with no rim member takes the mean of its members' distinct positions, so how often an atlas split a vertex at its chart seams does
			// not move it either (the grandparents' seam).
			var rimMembers = new Dictionary<int, HashSet<(Int128, Int128, Int128)>>();
			var borderMembers = new Dictionary<int, HashSet<(Int128, Int128, Int128)>>();
			var indices = new List<int>();
			// Each kept triangle's slot by its key, and how far up its child face points; both are dropped before decimation.
			var seen = new Dictionary<long, int>(Decimator.MixedKey.Instance);
			// Past 2^21 clusters (only without budgets, ADR 0091) a triangle does not fit the 63-bit key and has a table of its own.
			Dictionary<(int, int, int), int> seenWide = null;
			var up = new List<float>();
			long border = 0;
			void Check() {
				if (counts.Count >= maxClusters || (long)counts.Count * StructureLimits.BytesPerCluster + (long)(indices.Count / 3) * StructureLimits.BytesPerSurfaceTriangle
						+ border * StructureLimits.BytesPerBorderVertex > available)
					throw new StructureLimitException($"the parent's clustering at {cell} m passes the memory budget");
			}
			int Flag(double c) => Math.Abs(c) <= edge ? 1 : Math.Abs(c - size) <= edge ? 2 : 0;
			int ClusterOf(double x, double y, double z, bool rim) {
				// A border vertex keeps its border coordinate exactly and clusters only with vertices on the same border line.
				int fx = Flag(x), fy = Flag(y);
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
					counts.Add(0);
					lines.Add((byte)(fx | fy << 2));
					Check();
				}
				sums[3 * id] += Fixed(x); sums[3 * id + 1] += Fixed(y); sums[3 * id + 2] += Fixed(z);
				counts[id]++;
				if (rim || fx != 0 || fy != 0) {
					var sets = rim ? rimMembers : borderMembers;
					if (!sets.TryGetValue(id, out var members)) sets.Add(id, members = new());
					members.Add((Fixed(x), Fixed(y), Fixed(z)));
				}
				return id;
			}
			Span<int> corner = stackalloc int[3];
			foreach (var child in children) {
				var p = child.Mesh.Positions;
				var triangles = child.Mesh.Indices;
				var rim = RimVertices(child, size, edge, cancellationToken, out int onBorder);
				border += onBorder;
				Check();
				var local = new int[child.Mesh.VertexCount];
				Array.Fill(local, -1);
				for (int t = 0; t < triangles.Length; t += 3) {
					if ((t & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
					for (int k = 0; k < 3; ++k) {
						int v = triangles[t + k];
						if (local[v] < 0) local[v] = ClusterOf(p[3 * v] + child.East, p[3 * v + 1] + child.North, p[3 * v + 2], rim.Contains(v));
						corner[k] = local[v];
					}
					int a = corner[0], b = corner[1], d = corner[2];
					if (a == b || b == d || a == d) continue;
					// A repeat of an earlier triangle is dropped. Next to a border (an edge along a border line) only a repeat facing the same way
					// is: one facing the other way is kept, so a border edge keeps the parity of its uses and is open only where a child's rim is,
					// which the next level's rim test reads. Elsewhere the opposite copy is a fold or a sheet thinner than a
					// cell, and the double-sided material already shows its one copy from both sides; of the two, the copy whose
					// child face points further up is kept, whatever the order, so a thin roof seen from above shows its top, not its ceiling;
					// a vertical sheet keeps the first. Both keys name the same three vertices, and a vertex set is always on or off
					// a border, so the two kinds never meet.
					bool nearBorder = (lines[a] & lines[b]) != 0 || (lines[b] & lines[d]) != 0 || (lines[a] & lines[d]) != 0;
					var (r0, r1, r2) = nearBorder ? (a < b && a < d ? (a, b, d) : b < d ? (b, d, a) : (d, a, b))
						: (Math.Min(a, Math.Min(b, d)), a + b + d - Math.Min(a, Math.Min(b, d)) - Math.Max(a, Math.Max(b, d)), Math.Max(a, Math.Max(b, d)));
					float upward = Upward(p, triangles[t], triangles[t + 1], triangles[t + 2]);
					bool wide = Math.Max(r0, Math.Max(r1, r2)) >= packedClusters;
					if (wide ? (seenWide ??= new()).TryGetValue((r0, r1, r2), out int slot) : seen.TryGetValue((long)r0 << 42 | (long)r1 << 21 | (uint)r2, out slot)) {
						if (nearBorder || !(upward > up[slot]) || SameTurn(indices, 3 * slot, a, b, d)) continue;
						indices[3 * slot] = a; indices[3 * slot + 1] = b; indices[3 * slot + 2] = d;
						up[slot] = upward;
						continue;
					}
					if (wide) seenWide.Add((r0, r1, r2), indices.Count / 3);
					else seen.Add((long)r0 << 42 | (long)r1 << 21 | (uint)r2, indices.Count / 3);
					up.Add(upward);
					indices.Add(a); indices.Add(b); indices.Add(d);
					Check();
				}
			}
			seen = null;
			seenWide = null;
			up = null;
			cells = null;
			Done($"clustering at {cell} m ({counts.Count} clusters, {indices.Count / 3} triangles)");
			if (indices.Count == 0) return (null, null);
			var positions = new double[counts.Count * 3];
			for (int i = 0; i < counts.Count; ++i)
				for (int k = 0; k < 3; ++k) positions[3 * i + k] = (double)sums[3 * i + k] / counts[i] / FixedScale;
			foreach (var (id, members) in borderMembers)
				if (!rimMembers.ContainsKey(id)) rimMembers.Add(id, members);
			borderMembers = null;
			foreach (var (id, members) in rimMembers) {
				Int128 sx = 0, sy = 0, sz = 0;
				foreach (var (mx, my, mz) in members) { sx += mx; sy += my; sz += mz; }
				positions[3 * id] = (double)sx / members.Count / FixedScale;
				positions[3 * id + 1] = (double)sy / members.Count / FixedScale;
				positions[3 * id + 2] = (double)sz / members.Count / FixedScale;
			}
			rimMembers = null;
			var (finalPositions, finalIndices) = Decimator.Decimate(positions, indices, cell / 2, size, cancellationToken);
			Done($"decimation ({finalIndices.Length / 3} triangles)");
			return finalIndices.Length == 0 ? (null, null) : (finalPositions, finalIndices);
		}

		/// <summary>The z component of the unit normal of a child's triangle (0 for a degenerate one): how far up it faces.</summary>
		private static float Upward(double[] p, int i, int j, int k) {
			double ux = p[3 * j] - p[3 * i], uy = p[3 * j + 1] - p[3 * i + 1], uz = p[3 * j + 2] - p[3 * i + 2];
			double vx = p[3 * k] - p[3 * i], vy = p[3 * k + 1] - p[3 * i + 1], vz = p[3 * k + 2] - p[3 * i + 2];
			double nx = uy * vz - uz * vy, ny = uz * vx - ux * vz, nz = ux * vy - uy * vx, length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
			return length > 0 && double.IsFinite(length) ? (float)(nz / length) : 0;
		}

		/// <summary>Whether the triangle at <paramref name="at"/> is (a, b, d) turned the same way (a rotation of it).</summary>
		private static bool SameTurn(List<int> indices, int at, int a, int b, int d) {
			int x = indices[at], y = indices[at + 1], z = indices[at + 2];
			return (x, y, z) == (a, b, d) || (x, y, z) == (b, d, a) || (x, y, z) == (d, a, b);
		}

		/// <summary>
		/// The rim vertices of a parent's child on the parent's border lines: the ends of the child's open edges (used by
		/// one triangle, the mesh welded by position) that lie along one border line. The neighbouring parent's children have the same rim, bit
		/// for bit (regions cut at their shared edge give identical open rims; a parent keeps its own on its border). A face lying in the border
		/// plane is one side's only: its edges with that side's walls are not open, and its open edges are the other side's rim too.
		/// </summary>
		private static HashSet<int> RimVertices(ParentPart child, double size, double edge, CancellationToken cancellationToken, out int border) {
			var mesh = child.Mesh;
			var p = mesh.Positions;
			int Line(int v) {
				double x = p[3 * v] + child.East, y = p[3 * v + 1] + child.North;
				return (Math.Abs(x) <= edge ? 1 : 0) | (Math.Abs(x - size) <= edge ? 2 : 0) | (Math.Abs(y) <= edge ? 4 : 0) | (Math.Abs(y - size) <= edge ? 8 : 0);
			}
			// The border vertices only, welded by position (an atlas splits vertices along its chart seams): their memory is counted per border
			// vertex (StructureLimits.BytesPerBorderVertex).
			var weld = new Dictionary<(double, double, double), int>();
			var id = new Dictionary<int, int>();
			for (int v = 0; v < mesh.VertexCount; ++v)
				if (Line(v) != 0) {
					var key = (p[3 * v], p[3 * v + 1], p[3 * v + 2]);
					if (!weld.TryGetValue(key, out int w)) weld.Add(key, w = weld.Count);
					id.Add(v, w);
				}
			border = id.Count;
			var rim = new HashSet<int>();
			if (border == 0) return rim;
			weld = null;
			var uses = new Dictionary<(int, int), int>();
			var indices = mesh.Indices;
			for (int t = 0; t < indices.Length; t += 3) {
				if ((t & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				for (int k = 0; k < 3; ++k) {
					int a = indices[t + k], b = indices[t + (k + 1) % 3];
					if (!id.TryGetValue(a, out int wa) || !id.TryGetValue(b, out int wb) || (Line(a) & Line(b)) == 0) continue;
					var e = (Math.Min(wa, wb), Math.Max(wa, wb));
					uses[e] = uses.GetValueOrDefault(e) + 1;
				}
			}
			var rimIds = new HashSet<int>();
			foreach (var ((a, b), u) in uses)
				if (u == 1) { rimIds.Add(a); rimIds.Add(b); }
			foreach (var (v, w) in id)
				if (rimIds.Contains(w)) rim.Add(v);
			return rim;
		}

		/// <summary>
		/// A parent's texture (ADR 0063): the atlas of its clustered surface at its cell, each owned texel taking the colour of the child face its
		/// line along the texel's normal meets first within <see cref="TransferCage"/> cells either way (facing the same way), else of the closest
		/// child face: the child's texture, bilinear at the hit's texture coordinates, or its vertex colours, and with it the child's sun share
		/// (ADR 0087) read the same way. The children are lit already, so nothing is lit again. Texels twice as large are tried when the atlas passes <paramref name="maxTexels"/>.
		/// </summary>
		private static StructureMesh TextureParent(IReadOnlyList<ParentPart> children, double[] positions, int[] indices, double cell, long maxTexels,
				CancellationToken cancellationToken, BakeMeasurement measurement) {
			var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
			int total = 0;
			foreach (var child in children) total += child.Mesh.TriangleCount;
			var vertices = new double[(long)total * 9];
			var owner = new (int Child, int Triangle, int Page)[total];
			var normals = new Vec3[total];
			int at = 0;
			for (int c = 0; c < children.Count; ++c) {
				var mesh = children[c].Mesh;
				var pages = mesh.Textured ? mesh.TrianglePages() : null;
				for (int t = 0; t < mesh.TriangleCount; ++t, ++at) {
					for (int k = 0; k < 3; ++k) {
						int v = mesh.Indices[3 * t + k];
						vertices[9 * at + 3 * k] = mesh.Positions[3 * v] + children[c].East;
						vertices[9 * at + 3 * k + 1] = mesh.Positions[3 * v + 1] + children[c].North;
						vertices[9 * at + 3 * k + 2] = mesh.Positions[3 * v + 2];
					}
					owner[at] = (c, t, pages?[t] ?? 0);
					normals[at] = StructureAtlas.Normal(vertices, [3 * at, 3 * at + 1, 3 * at + 2], 0);
				}
			}
			var bvh = new TriangleBvh(vertices, cancellationToken);
			vertices = null;
			var hits = new List<(double T, int Index, double W0, double W1, double W2)>();
			int Colour(int triangle, Vec3 point, Vec3 normal) {
				hits.Clear();
				bvh.Hits(point, normal, -TransferCage * cell, TransferCage * cell, hits);
				hits.Sort((a, b) => { int d = Math.Abs(a.T).CompareTo(Math.Abs(b.T)); return d != 0 ? d : a.Index.CompareTo(b.Index); });
				foreach (var hit in hits) {
					if (!(normals[hit.Index].Dot(normal) > 0)) continue;
					var (c, t, page) = owner[hit.Index];
					return children[c].Mesh.ColourAt(t, page, hit.W0, hit.W1, hit.W2) | children[c].Mesh.SunAt(t, page, hit.W0, hit.W1, hit.W2) << 24;
				}
				int closest = bvh.Closest(point, out double w0, out double w1, out double w2);
				if (closest < 0) return FallbackGrey;
				var (cc, ct, cp) = owner[closest];
				return children[cc].Mesh.ColourAt(ct, cp, w0, w1, w2) | children[cc].Mesh.SunAt(ct, cp, w0, w1, w2) << 24;
			}
			for (int coarsening = 0; ; ++coarsening) {
				double texel = cell * (1 << coarsening);
				try {
					var mesh = StructureAtlas.Bake(positions, indices, texel, maxTexels, Colour, cancellationToken);
					if (clock != null) measurement.Phase($"texture ({texel} m texels, {mesh.Pages.Count} page(s))", clock.ElapsedMilliseconds);
					return mesh;
				}
				catch (StructureLimitException) when (coarsening < MaxTexelCoarsening) { }
			}
		}

		/// <summary>The fixed-point unit of a parent's position sums: 2^-20 m.</summary>
		private const double FixedScale = 1 << 20;
		private static Int128 Fixed(double value) => (Int128)Math.Round(value * FixedScale);

		/// <summary>A kept coloured sample: its point, colour, whether its face is emissive and, for a PBR face, one more than its entry's
		/// index in <see cref="RegionGeometry.PbrFaces"/> (the side table), and the smooth normal of a point the viewer shades smoothly (<see cref="SmoothNormals.PackCoarse"/>;
		/// 0: none). The emissive flag lies over the colour, so the sample is no larger for either.</summary>
		internal readonly record struct Sample(float X, float Y, float Z, int Packed, ushort Pbr, ushort Smooth) {
			internal Sample(float x, float y, float z, int rgb, bool emissive, ushort pbr = 0, ushort smooth = 0) : this(x, y, z, rgb & 0xFFFFFF | (emissive ? 1 << 24 : 0), pbr, smooth) { }
			internal int Rgb => Packed & 0xFFFFFF;
			internal bool Emissive => Packed >> 24 != 0;
		}

		private static RegionGeometry Surface(List<SourceTriangle> sources, double v, int level, double originX, double originY, int columnsX, int columnsY,
				double[] ground, sbyte[] bandSolid, List<(int I0, int J0, int NI, int NJ)> strips, List<int> xLines, List<int> yLines, double z0, double topLine,
				Func<double, double, double, bool, bool> keep, Func<double, double, double, bool> buried, Func<double, double, double> groundAt, Func<double, double, bool, bool> occupies,
				Func<int, int, bool> solidColumn, Func<int, int, bool> cube, Func<double, double, bool> drawn, (double East, double North) world,
				StructureLimits limits, CancellationToken cancellationToken, BakeMeasurement measurement, BakeCounts counts, GroundPaint paint) {
			var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
			void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
			double top = z0, farX = originX + columnsX * v, farY = originY + columnsY * v;
			// The grid's height from what lies over its columns only.
			foreach (var t in sources) {
				if (Math.Max(t.Ax, Math.Max(t.Bx, t.Cx)) < originX || Math.Min(t.Ax, Math.Min(t.Bx, t.Cx)) > farX
					|| Math.Max(t.Ay, Math.Max(t.By, t.Cy)) < originY || Math.Min(t.Ay, Math.Min(t.By, t.Cy)) > farY) continue;
				top = Math.Max(top, Math.Max(t.Az, Math.Max(t.Bz, t.Cz)));
			}
			counts.HeightReach = Math.Max(counts.HeightReach, top - (topLine - limits.HeightAboveGround));
			top = Math.Min(top, topLine);
			int layers = (int)Math.Ceiling((top - z0) / v) + 2;
			// A point of a level face at the very top comes out of the sums a hair over it at times. It is not above the content: left out, it is a hole in the highest roof.
			double ceiling = top + VoxelGrid.Quantum;
			long bricks = (long)((columnsX + VoxelGrid.BrickSide - 1) / VoxelGrid.BrickSide) * ((columnsY + VoxelGrid.BrickSide - 1) / VoxelGrid.BrickSide)
				* ((layers + VoxelGrid.BrickSide - 1) / VoxelGrid.BrickSide);
			static long Padded(int n) => (n + VoxelGrid.BrickSide - 1) / VoxelGrid.BrickSide * (long)VoxelGrid.BrickSide;
			long paddedLayers = Padded(layers);
			long gridBytes = Padded(columnsX) * Padded(columnsY) * StructureLimits.BytesPerGridColumn + bricks * StructureLimits.BytesPerGridBrick
				+ VoxelGrid.OwnerBytes(xLines.Count, yLines.Count, Padded(columnsX), Padded(columnsY), paddedLayers);
			// The strips' grids are counted with the grid: their columns and bricks; their mixed bricks share the brick line.
			foreach (var (_, _, ni, nj) in strips)
				gridBytes += Padded(ni) * Padded(nj) * StructureLimits.BytesPerGridColumn
					+ Padded(ni) / VoxelGrid.BrickSide * (Padded(nj) / VoxelGrid.BrickSide) * (paddedLayers / VoxelGrid.BrickSide) * StructureLimits.BytesPerGridBrick;
			counts.GridBytes = gridBytes;
			if (gridBytes > limits.GridBytes) throw new StructureLimitException($"the voxel grid's arrays ({gridBytes} bytes) pass their line of {limits.GridBytes} bytes");
			counts.RequireGrid(gridBytes);
			// The grid says what it holds as it grows; counts.MixedBricks are the bricks of the strips flooded until then.
			var grid = new VoxelGrid(v, originX, originY, columnsX, columnsY, z0, layers, ground, limits.MixedBricks, cancellationToken, limits.FloodStack,
				(bricks, stack) => counts.RequireFlood(counts.MixedBricks + bricks, stack)) { BurialLayers = BurialLayers };
			if (xLines.Count + yLines.Count > 0) grid.KeepOwners(xLines, yLines);

			// Occupancy at half a voxel, each point also marking the voxel half a voxel inward.
			double half = v / 2;
			var painted = paint == null ? null : new PaintedColumns(paint, grid, columnsX, columnsY);
			foreach (var t in sources) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!t.Normal(out double nx, out double ny, out double nz, out _)) continue;
				var mip = SurfaceLattice.Level(t, half);
				bool foreign = t.Foreign;
				byte owner = t.Owner;
				SurfaceLattice.Sample(t, half, (x, y, z, w0, w1, w2) => {
					// Content above the height stop line is dropped, so the grid keeps air over it for the flood.
					if (z > ceiling || !occupies(x, y, foreign) || !SurfaceLattice.Colour(t, mip, w0, w1, w2, out _)) return;
					if (painted != null && painted.Takes(x, y, z, nx, ny, nz, half, owner)) return;
					var (ax, ay, az) = grid.VoxelOf(x, y, z);
					grid.MarkOccupied(ax, ay, az, owner);
					var (bx, by, bz) = grid.VoxelOf(x - nx * half, y - ny * half, z - nz * half);
					grid.MarkOccupied(bx, by, bz, owner);
				}, cancellationToken, world.East, world.North);
			}
			painted?.Stand();
			Done("occupancy");
			// The seam bands' strips: each a grid of its own over the strip, holding this grid's occupancy and ground there
			// and flooded from its own sides and top. Both neighbours see the same prims and ground over a strip, so they flood it alike; enclosed
			// air there is filled as anywhere else, and only what crosses the strip's far sides is open there.
			if (bandSolid != null) {
				var stripGrids = new List<(VoxelGrid Grid, int I0, int J0)>();
				int bricksLeft = limits.MixedBricks - grid.MixedBricks;
				foreach (var (i0, j0, ni, nj) in strips) {
					var stripGround = new double[ni * nj];
					for (int j = 0; j < nj; ++j)
						for (int i = 0; i < ni; ++i) stripGround[j * ni + i] = ground[(j0 + j) * columnsX + i0 + i];
					var strip = new VoxelGrid(v, originX + i0 * v, originY + j0 * v, ni, nj, z0, layers, stripGround, Math.Max(0, bricksLeft), cancellationToken,
						limits.FloodStack, (bricks, stack) => counts.RequireFlood(counts.MixedBricks + grid.MixedBricks + bricks, stack));
					grid.CopyOccupiedInto(strip, i0, j0, cancellationToken);
					strip.Flood(cancellationToken);
					bricksLeft -= strip.MixedBricks;
					counts.MixedBricks += strip.MixedBricks;
					counts.FloodStack = Math.Max(counts.FloodStack, strip.PeakFloodStack);
					stripGrids.Add((strip, i0, j0));
				}
				grid.UseBandSolids(bandSolid, columnsX, stripGrids);
				Done($"strips ({strips.Count})");
			}
			grid.Flood(cancellationToken);
			grid.Bury(cancellationToken);
			// With as much again for the samples kept there: a few megabytes at most, one or two bricks deep under the lines where things enter the ground.
			counts.GridBytes += 2 * grid.BuriedBytes;
			counts.MixedBricks += grid.MixedBricks;
			counts.FloodStack = Math.Max(counts.FloodStack, grid.PeakFloodStack);
			paint?.Show(grid, cancellationToken);
			Done("flood");

			// Coloured samples at one voxel: visible, kept by the caller's test, and facing exterior air.
			var samples = new List<Sample>();
			var pbrFaces = new List<PbrFaceShading>();
			var pbrIndex = new Dictionary<PbrFaceShading, ushort>();
			foreach (var t in sources) {
				cancellationToken.ThrowIfCancellationRequested();
				if (!t.Normal(out double nx, out double ny, out double nz, out double area)) continue;
				var mip = SurfaceLattice.Level(t, v);
				bool foreign = t.Foreign, emissive = t.Emissive;
				var smooth = t.Smooth;
				// A PBR face's entry in the side table: the nearest-sample fallback of the transfer lights it as the face is lit. Past 65,534
				// distinct entries a face is kept as a legacy sample (code 0).
				ushort pbr = 0;
				if (t.Sampler?.Pbr is { } face) {
					if (!pbrIndex.TryGetValue(face, out pbr) && pbrFaces.Count < ushort.MaxValue - 1) { pbrFaces.Add(face); pbrIndex[face] = pbr = (ushort)pbrFaces.Count; }
				}
				bool Seen(double x, double y, double z, double w0, double w1, double w2, TextureMip level, out int rgb) {
					rgb = 0;
					if (z > ceiling || !keep(x, y, z, foreign) || paint != null && paint.Covers(new Vec3(x, y, z), new Vec3(nx, ny, nz)) || !SurfaceLattice.Colour(t, level, w0, w1, w2, out rgb)) return false;
					var (ax, ay, az) = grid.VoxelOf(x + nx * 0.75 * v, y + ny * 0.75 * v, z + nz * 0.75 * v);
					var (bx, by, bz) = grid.VoxelOf(x + nx * 1.5 * v, y + ny * 1.5 * v, z + nz * 1.5 * v);
					return grid.IsExterior(ax, ay, az) || grid.IsExterior(bx, by, bz);
				}
				// Under the ground a face supports the solid it bounds, as over it, and is nobody's nearest colour.
				bool SeenBuried(double x, double y, double z, double w0, double w1, double w2) {
					if (!buried(x, y, z) || paint != null && paint.Covers(new Vec3(x, y, z), new Vec3(nx, ny, nz)) || !SurfaceLattice.Colour(t, mip, w0, w1, w2, out _)) return false;
					var (ax, ay, az) = grid.VoxelOf(x + nx * 0.75 * v, y + ny * 0.75 * v, z + nz * 0.75 * v);
					var (bx, by, bz) = grid.VoxelOf(x + nx * 1.5 * v, y + ny * 1.5 * v, z + nz * 1.5 * v);
					return !grid.IsMeshed(ax, ay, az) || !grid.IsMeshed(bx, by, bz);
				}
				// Within a voxel of a face's rim, or on a face narrower than that, the occupancy's points, twice as close, may reach a layer of voxels that no sample does: that solid would have
				// no support, and a thin wall holes along its top. So the rim is looked at where those points were too, for its support alone.
				var fine = SurfaceLattice.Level(t, half);
				var (rimA, rimB, rimC) = RimWeights(t, area, v);
				SurfaceLattice.Sample(t, half, (x, y, z, w0, w1, w2) => {
					if ((w0 < rimA || w1 < rimB || w2 < rimC) && Seen(x, y, z, w0, w1, w2, fine, out _)) { var (sx, sy, sz) = grid.VoxelOf(x, y, z); grid.MarkSample(sx, sy, sz); }
				}, cancellationToken, world.East, world.North);
				SurfaceLattice.Sample(t, v, (x, y, z, w0, w1, w2) => {
					var (sx, sy, sz) = grid.VoxelOf(x, y, z);
					// What goes on under the paint is held by the painted surface over it.
					if (painted != null && nz > 0 && paint.LapAt(x, y, z) is > 0 and var lap && paint.Covers(new Vec3(x, y, z), new Vec3(nx, ny, nz)) && SurfaceLattice.Colour(t, mip, w0, w1, w2, out _)) {
						var (lx, ly, lz) = painted.LapVoxel(x, y, z, lap);
						grid.MarkSample(lx, ly, lz);
					}
					if (!Seen(x, y, z, w0, w1, w2, mip, out int rgb)) {
						if (SeenBuried(x, y, z, w0, w1, w2)) grid.MarkSample(sx, sy, sz);
						return;
					}
					if (!grid.Inside(sx, sy, sz)) return;
					if (samples.Count >= limits.KeptSamples) throw new StructureLimitException($"more than {limits.KeptSamples} kept surface samples");
					if (samples.Count == samples.Capacity) counts.RequireSamples(samples.Count + 1L);
					grid.MarkSample(sx, sy, sz);
					samples.Add(new Sample((float)x, (float)y, (float)z, rgb, emissive, pbr, smooth.TryAt(w0, w1, w2, out var normal) ? SmoothNormals.PackCoarse(normal) : (ushort)0));
				}, cancellationToken, world.East, world.North);
			}
			// The sources are spent: free them before the surface work.
			sources.Clear();
			sources.TrimExcess();
			samples.TrimExcess();
			counts.KeptSamples = samples.Count;
			Done($"samples (flood stack peak {grid.PeakFloodStack}, {grid.MixedBricks} mixed bricks)");
			if (measurement?.KeptSamples is { } report) {
				var kept = new float[samples.Count * 3];
				for (int i = 0; i < samples.Count; ++i) { kept[3 * i] = samples[i].X; kept[3 * i + 1] = samples[i].Y; kept[3 * i + 2] = samples[i].Z; }
				report(kept);
			}
			if (samples.Count == 0) return null;

			var (positions, indices) = counts.WithSurfaceLine(limits.SurfaceTriangles, line => MarchingCubes.Extract(grid, solidColumn, line, cancellationToken, cube));
			// The support filter: a triangle stays only with a kept sample in the 3 x 3 x 3 voxels round its centroid's voxel. It runs on the
			// cubes as meshed, before the cut at the edges, so two neighbours decide a cube they share alike.
			var supported = new List<int>(indices.Count);
			(double X, double Y, double Z) Middle(int i) {
				int a = indices[i], b = indices[i + 1], c = indices[i + 2];
				return ((positions[3 * a] + positions[3 * b] + positions[3 * c]) / 3, (positions[3 * a + 1] + positions[3 * b + 1] + positions[3 * c + 1]) / 3,
					(positions[3 * a + 2] + positions[3 * b + 2] + positions[3 * c + 2]) / 3);
			}
			bool FacesDown(int i) {
				int a = 3 * indices[i], b = 3 * indices[i + 1], c = 3 * indices[i + 2];
				double ux = positions[b] - positions[a], uy = positions[b + 1] - positions[a + 1], uz = positions[b + 2] - positions[a + 2];
				double wx = positions[c] - positions[a], wy = positions[c + 1] - positions[a + 1], wz = positions[c + 2] - positions[a + 2];
				double x = uy * wz - uz * wy, y = uz * wx - ux * wz, z = ux * wy - uy * wx;
				return z < 0 && z * z > 0.25 * (x * x + y * y + z * z);
			}
			bool HasSupport(int i) {
				var (x, y, z) = Middle(i);
				var (cx, cy, cz) = grid.VoxelOf(x, y, z);
				// What is buried is held by what stands over it too: a side that was filled down to the ground has no face of its own there, and would end at it.
				// Its underside is left out: nobody sees it, and it would close a thin wall into a sheet that simplification folds.
				int over = 1;
				if (grid.Inside(cx, cy, cz) && grid.IsGround(cx, cy, cz)) {
					if (FacesDown(i)) return false;
					over += BurialLayers;
				}
				for (int dz = -1; dz <= over; ++dz)
					for (int dy = -1; dy <= 1; ++dy)
						for (int dx = -1; dx <= 1; ++dx) if (grid.HasSample(cx + dx, cy + dy, cz + dz)) return true;
				return false;
			}
			// Whether an edge between two regions cuts through the triangle's cube, which is named by its highest corner's voxel.
			bool OnEdge(int i, out (int X, int Y, int Z) corner) {
				var (x, y, z) = Middle(i);
				corner = grid.VoxelOf(x + v / 2, y + v / 2, z + v / 2);
				return xLines.Contains(corner.X) || yLines.Contains(corner.Y);
			}
			// A cube that an edge cuts keeps all of its triangles or none, and so do the cubes a face in the edge's plane runs through. Otherwise the surface could end exactly in the
			// edge, on one side of it, and the two regions' rims would differ though they decided alike (ADR 0097, the review's S2).
			var whole = new HashSet<(int, int, int)>();
			var inPlane = new Dictionary<(int, int), List<(int, int, int)>>();
			var edgesOf = new Dictionary<(int, int, int), List<(int, int)>>();
			bool InPlane(int p, int q) {
				foreach (int line in xLines) if (originX + line * v is var x && positions[3 * p] == x && positions[3 * q] == x) return true;
				foreach (int line in yLines) if (originY + line * v is var y && positions[3 * p + 1] == y && positions[3 * q + 1] == y) return true;
				return false;
			}
			if (xLines.Count + yLines.Count > 0)
				for (int i = 0; i < indices.Count; i += 3) {
					if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
					if (!OnEdge(i, out var lined)) continue;
					if (HasSupport(i)) whole.Add(lined);
					for (int k = 0; k < 3; ++k) {
						int p = indices[i + k], q = indices[i + (k + 1) % 3];
						if (!InPlane(p, q)) continue;
						var key = (Math.Min(p, q), Math.Max(p, q));
						if (!inPlane.TryGetValue(key, out var cubes)) inPlane.Add(key, cubes = new(2));
						cubes.Add(lined);
						if (!edgesOf.TryGetValue(lined, out var edges)) edgesOf.Add(lined, edges = new(4));
						edges.Add(key);
					}
				}
			var reached = new Queue<(int, int, int)>(whole);
			while (reached.TryDequeue(out var from))
				foreach (var key in edgesOf.GetValueOrDefault(from) ?? [])
					foreach (var to in inPlane[key]) if (whole.Add(to)) reached.Enqueue(to);
			for (int i = 0; i < indices.Count; i += 3) {
				if ((i & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				if (!HasSupport(i) && !(whole.Count > 0 && OnEdge(i, out var lined) && whole.Contains(lined))) continue;
				supported.Add(indices[i]); supported.Add(indices[i + 1]); supported.Add(indices[i + 2]);
			}
			int meshed = indices.Count / 3;
			counts.SurfaceTriangles = meshed;
			indices = null;
			// A face lying in an edge's plane goes to the region that owns what fills its solid side: at each vertex, the
			// least owner of the occupied voxels on either side of the plane there (only the solid side is occupied), and the least of the three.
			int PlaneOwner(Vec3 a, Vec3 b, Vec3 c, int axis) {
				int least = byte.MaxValue;
				foreach (var p in (ReadOnlySpan<Vec3>)[a, b, c]) {
					var (ix, iy, iz) = grid.VoxelOf(p.X, p.Y, p.Z);
					least = Math.Min(least, axis == 0 ? grid.OwnerAt(0, ix, iy, iz) : grid.OwnerAt(1, iy, ix, iz));
				}
				return least == byte.MaxValue ? -1 : least;
			}
			var cut = counts.WithSurfaceLine(limits.SurfaceTriangles, line => EdgeCut.Cut(positions, supported, drawn, line, cancellationToken, PlaneOwner));
			supported = null;
			counts.SurfaceTriangles = Math.Max(meshed, cut.Count / 3);
			Done($"surface ({meshed} triangles, {cut.Count / 3} supported and cut at the edges, {grid.MixedBricks} mixed bricks)");
			if (cut.Count == 0) return null;
			var (finalPositions, finalIndices) = Decimator.Decimate(positions, cut, v / 2, 256, cancellationToken);
			Done($"decimation ({finalIndices.Length / 3} triangles)");
			if (finalIndices.Length == 0) return null;
			return new RegionGeometry { Voxel = v, Level = level, Positions = finalPositions, Indices = finalIndices, Grid = grid, Samples = samples, PbrFaces = pbrFaces, Visible = keep, Buried = buried, GroundAt = groundAt };
		}

		/// <summary>The barycentric weights of A, B and C under which a point of a source triangle lies within <paramref name="width"/> metres of the side opposite them.</summary>
		private static (double A, double B, double C) RimWeights(in SourceTriangle t, double area, double width) {
			static double Length(double x, double y, double z) => Math.Sqrt(x * x + y * y + z * z);
			double scale = width / (2 * area);
			return (scale * Length(t.Cx - t.Bx, t.Cy - t.By, t.Cz - t.Bz), scale * Length(t.Ax - t.Cx, t.Ay - t.Cy, t.Az - t.Cz), scale * Length(t.Bx - t.Ax, t.By - t.Ay, t.Bz - t.Az));
		}

		/// <summary>
		/// What the painted surfaces' points leave of the solid (ADR 0097). A painted point, or one of a side or an underside no higher, occupies nothing. Its column is
		/// remembered, and is filled down to the ground afterwards where something else stands: a voxel occupied in the paint's own layer, or in the one above when the sampling can have
		/// put the foot of what stands there. So a wall or a
		/// post on a painted floor still meets the ground, a room closed by its floor stays closed, and a slab leaves no edge behind.
		/// </summary>
		private sealed class PaintedColumns {
			/// <summary>The least upward part of the normal of a face that one layer of voxels closes: about 37 degrees.</summary>
			private const double Shallow = 0.8;
			private readonly GroundPaint _paint;
			private readonly VoxelGrid _grid;
			private readonly int _columnsX, _columnsY;
			private readonly float[] _height;
			private readonly byte[] _owner;

			internal PaintedColumns(GroundPaint paint, VoxelGrid grid, int columnsX, int columnsY) {
				_paint = paint; _grid = grid; _columnsX = columnsX; _columnsY = columnsY;
				_height = new float[columnsX * columnsY];
				_owner = new byte[_height.Length];
				Array.Fill(_height, float.NegativeInfinity);
				Array.Fill(_owner, byte.MaxValue);
			}

			private void Remember(double x, double y, double z, byte owner) {
				var (i, j, k) = _grid.VoxelOf(x, y, z);
				if (i < 0 || j < 0 || i >= _columnsX || j >= _columnsY || k < 0) return;
				int column = j * _columnsX + i;
				_height[column] = Math.Max(_height[column], (float)z);
				_owner[column] = Math.Min(_owner[column], owner);
			}

			/// <summary>Whether a point of a source face with unit normal (nx, ny, nz) is dealt with here: painted, or marked by the nearest layer alone. If not, it is the solid's as ever.</summary>
			internal bool Takes(double x, double y, double z, double nx, double ny, double nz, double half, byte owner) {
				if (_paint.Covers(new Vec3(x, y, z), new Vec3(nx, ny, nz))) {
					Remember(x, y, z, owner);
					Remember(x - nx * half, y - ny * half, z - nz * half, owner);
					if (nz > 0 && _paint.LapAt(x, y, z) is > 0 and var lap) {
						var (li, lj, lk) = LapVoxel(x, y, z, lap);
						_grid.MarkOccupied(li, lj, lk, owner);
					}
					return true;
				}
				if (!(nz > 0)) return false;
				if (_paint.IsFoot(x, y, z)) Remember(x, y, z, owner);
				// What goes through the ground is made of the nearest layer too, so that it comes out of the ground where it should, and goes on under it.
				// Only where it is shallow: there half a voxel of height moves the line it comes out along by metres. One layer of a steep face can miss a voxel, and the outside would flow in.
				if (nz > Shallow && _paint.IsThrough(x, y, z)) {
					var (ti, tj, tk) = _grid.VoxelOf(x - nx * half, y - ny * half, z - nz * half);
					_grid.MarkOccupied(ti, tj, tk, owner);
					return true;
				}
				// Next to the paint a surface is made of the layer half a voxel under it alone, which rounds its height to the nearest layer instead of up: the
				// edge a path rises over to become solid is one voxel high, not two.
				if (!_paint.IsLip(x, y, z)) return false;
				var (i, j, k) = _grid.VoxelOf(x - nx * half, y - ny * half, z - nz * half);
				if (!_grid.Inside(i, j, k) || _grid.Z0 + (k + 0.5) * _grid.Voxel < _paint.GroundAt(x, y)) return false;
				_grid.MarkOccupied(i, j, k, owner);
				return true;
			}

			/// <summary>The voxel of the solid that goes on under a painted point, <paramref name="lap"/> columns from where it turns solid: each a voxel lower than the last.</summary>
			internal (int X, int Y, int Z) LapVoxel(double x, double y, double z, int lap) => _grid.VoxelOf(x, y, z - (lap - 0.5) * _grid.Voxel);

			/// <summary>Fills what stands on paint down to the ground, once every other point is marked.</summary>
			internal void Stand() {
				for (int j = 0; j < _columnsY; ++j)
					for (int i = 0; i < _columnsX; ++i) {
						int column = j * _columnsX + i;
						if (!(_height[column] > float.NegativeInfinity)) continue;
						double x = _grid.OriginX + (i + 0.5) * _grid.Voxel, y = _grid.OriginY + (j + 0.5) * _grid.Voxel, ground = _paint.GroundAt(x, y);
						// The lowest point sampled of what stands on the paint lies up to half a voxel higher.
						int top = _grid.VoxelOf(x, y, _height[column]).Z, foot = _grid.VoxelOf(x, y, _height[column] + _grid.Voxel / 2 + 0.02).Z;
						if (!_grid.IsOccupied(i, j, top) && !(foot > top && _grid.IsOccupied(i, j, foot))) continue;
						// In the bands along an edge the grid has no ground, so the terrain says where to stop.
						for (int k = top; k >= 0 && _grid.Z0 + (k + 0.5) * _grid.Voxel >= ground; --k) _grid.MarkOccupied(i, j, k, _owner[column]);
					}
			}
		}

		/// <summary>The cage of the colour transfer (ADR 0063): how far along a texel's normal, each way, it looks for a source face, in voxels.</summary>
		internal const double TransferCage = 3;
		/// <summary>How many times an atlas that passes its texel line is made again with texels twice as large before the bake is coarsened.</summary>
		internal const int MaxTexelCoarsening = 3;

		/// <summary>
		/// A region bake's texture (ADR 0063): the atlas of its geometry at its voxel, each owned texel coloured from the source face its line
		/// along the texel's normal meets first within <see cref="TransferCage"/> voxels either way (facing the same way, visible, opaque),
		/// the nearest kept sample's colour when none; then lit by <paramref name="shade"/> (null: unlit albedo). <paramref name="sources"/> is
		/// the bake's sources emitted again, indexed (the same index the projectors' shadows read). Throws <see cref="StructureLimitException"/>
		/// when even coarser texels pass the line.
		/// </summary>
		internal static StructureMesh Texture(RegionGeometry geometry, SourceIndex sources, TexelShade shade, StructureLimits limits,
				CancellationToken cancellationToken, BakeMeasurement measurement = null, BakeCounts counts = null) {
			var clock = measurement?.Phase != null ? System.Diagnostics.Stopwatch.StartNew() : null;
			void Done(string phase) { if (clock != null) { measurement.Phase(phase, clock.ElapsedMilliseconds); clock.Restart(); } }
			double v = geometry.Voxel;
			var bvh = sources.Bvh;
			var index = new SampleIndex(geometry.Samples, v);
			Done($"transfer index ({sources.Count} sources)");
			var mips = new TextureMip[sources.Count];
			var mipKnown = new bool[sources.Count];
			for (int coarsening = 0; ; ++coarsening) {
				double texel = v * (1 << coarsening);
				Array.Clear(mipKnown);
				var hits = new List<(double T, int Index, double W0, double W1, double W2)>();
				var frames = new Dictionary<int, PbrTriangleFrame>();
				int Colour(int triangle, Vec3 point, Vec3 normal) {
					hits.Clear();
					bvh.Hits(point, normal, -TransferCage * v, TransferCage * v, hits);
					hits.Sort((a, b) => { int d = Math.Abs(a.T).CompareTo(Math.Abs(b.T)); return d != 0 ? d : a.Index.CompareTo(b.Index); });
					int rgb = -1;
					bool emissive = false;
					PbrTexel pbr = default;
					Vec3? shading = null;
					foreach (var hit in hits) {
						var source = sources[hit.Index];
						if (!(sources.Normal(hit.Index).Dot(normal) > 0)) continue;
						var at = point + normal * hit.T;
						// What is painted lies in the ground picture and colours no solid: without this a wall's foot took the colour of the paving before it.
						// Close under the ground a face still colours what is meshed there (a texel over the ground by it is the same face's).
						if (!geometry.Visible(at.X, at.Y, at.Z, source.Foreign) && !(Math.Abs(hit.T) <= 1.5 * v && geometry.Buried(at.X, at.Y, at.Z)) || sources.Paint != null && sources.Paint.Covers(at, sources.Normal(hit.Index)) && !(sources.Normal(hit.Index).Z > 0 && sources.Paint.LapAt(at.X, at.Y, at.Z) > 0)) continue;
						if (!mipKnown[hit.Index]) { mips[hit.Index] = SurfaceLattice.Level(source, texel); mipKnown[hit.Index] = true; }
						if (!SurfaceLattice.Colour(source, mips[hit.Index], hit.W0, hit.W1, hit.W2, out int found)) continue;
						rgb = found; emissive = source.Emissive;
						if (source.Smooth.TryAt(hit.W0, hit.W1, hit.W2, out var smooth)) shading = SmoothNormals.Shading(smooth, normal);
						if (source.Sampler?.Pbr is { } face) pbr = PbrSampleAt(face, frames, sources, hit.Index, hit.W0, hit.W2, texel);
						break;
					}
					if (rgb < 0) {
						int nearest = index.Nearest(point.X, point.Y, point.Z);
						if (nearest >= 0) {
							var kept = geometry.Samples[nearest];
							rgb = kept.Rgb; emissive = kept.Emissive;
							// Its normal comes with its colour: a crown's texels without a hit, a third of them, would otherwise be lit as facets among the smooth ones.
							if (kept.Smooth != 0) shading = SmoothNormals.Shading(SmoothNormals.UnpackCoarse(kept.Smooth), normal);
							if (kept.Pbr > 0) pbr = new PbrTexel(geometry.PbrFaces[kept.Pbr - 1], false, default, default);
						}
						else rgb = FallbackGrey;
					}
					if (shade == null) return rgb;
					// A buried texel is lit as at the ground over it: in the dark down there, it would darken the texels along the line where the structure comes out.
					if (geometry.Buried(point.X, point.Y, point.Z)) point = new Vec3(point.X, point.Y, geometry.GroundAt(point.X, point.Y) + TerrainSlack);
					return shade(rgb, emissive, point, normal, pbr, shading);
				}
				try {
					var mesh = StructureAtlas.Bake(geometry.Positions, geometry.Indices, texel, limits.AtlasTexels, Colour, cancellationToken, counts == null ? null : counts.RequireAtlas);
					Done($"texture ({texel} m texels, {mesh.Pages.Count} page(s))");
					if (counts != null) {
						counts.AtlasTexels = 0;
						// As squares, as the line counts them (a page stored as half a square was packed as a whole one).
						foreach (var page in mesh.Pages) counts.AtlasTexels += (long)page.Width * page.Width;
						counts.CoarserTexels = coarsening > 0;
					}
					if (coarsening > 0) LOG.Warn($"A structure atlas was made with {texel} m texels: at finer texels it passed its line of {limits.AtlasTexels} texels.");
					return StructureLattice.Snap(geometry.Level == 0 ? mesh : mesh.WithError(CoarseningError(v)), StructureLattice.Step(1));
				}
				catch (StructureLimitException) when (coarsening < MaxTexelCoarsening) { }
			}
		}

		/// <summary>
		/// The material sample of a texel whose hit is a PBR face: the face's side-table entry and, for a face with data textures, the hit
		/// fragment's own terms from the source triangle's tangent frame (built once per source and coarsening, its texture levels chosen for the texel's
		/// footprint as the base colour's are). <paramref name="w0"/> and <paramref name="w2"/> are the hit's barycentric weights of the source's first and third vertex.
		/// </summary>
		private static PbrTexel PbrSampleAt(PbrFaceShading face, Dictionary<int, PbrTriangleFrame> frames, SourceIndex sources, int index, double w0, double w2, double texel) {
			if (face.Data == null) return new PbrTexel(face, false, default, default);
			var normal = sources.Normal(index);
			if (!frames.TryGetValue(index, out var frame)) frames[index] = frame = FrameOf(face, sources[index], normal, texel);
			// The frame stores its vertices as A, C, B, and its weights are those of A and C.
			return new PbrTexel(face, true, frame.Evaluate(face, w0, w2), normal);
		}

		/// <summary>
		/// A source triangle's data-texture frame for the bake: the rasterizer's own factory, given the triangle laid out in its plane at one pixel per
		/// <paramref name="spacing"/> metres (so the levels are chosen as the footprint of a texel of this size).
		/// </summary>
		private static PbrTriangleFrame FrameOf(PbrFaceShading face, SourceTriangle t, Vec3 normal, double spacing) {
			var a = new Vec3(t.Ax, t.Ay, t.Az);
			var e1 = new Vec3(t.Bx - t.Ax, t.By - t.Ay, t.Bz - t.Az);
			double length = e1.Length;
			var u = length > 0 ? e1 * (1 / length) : new Vec3(1, 0, 0);
			var w = new Vec3(normal.Y * u.Z - normal.Z * u.Y, normal.Z * u.X - normal.X * u.Z, normal.X * u.Y - normal.Y * u.X);
			PbrTriangleFrame.Point At(double x, double y, double z) {
				var d = new Vec3(x, y, z) - a;
				// The rasterizer's image rows run down, which makes its area positive for the counter-clockwise front.
				return new PbrTriangleFrame.Point(d.Dot(u) / spacing, -d.Dot(w) / spacing);
			}
			var pa = At(t.Ax, t.Ay, t.Az); var pb = At(t.Cx, t.Cy, t.Cz); var pc = At(t.Bx, t.By, t.Bz);
			double area = (pb.X - pa.X) * (pc.Y - pa.Y) - (pb.Y - pa.Y) * (pc.X - pa.X);
			return PbrTriangleFrame.Create(face.Data, (t.Ax, t.Ay, t.Az), (t.Bx, t.By, t.Bz), (t.Cx, t.Cy, t.Cz),
				t.Sampler.NativeOf(t.Ua), t.Sampler.NativeOf(t.Ub), t.Sampler.NativeOf(t.Uc), normal, pa, pb, pc, area);
		}

		/// <summary>The kept samples by cells of two voxels, for each texel's fallback: the nearest within <see cref="ColourReach"/> voxels.</summary>
		private sealed class SampleIndex {
			private readonly List<Sample> _samples;
			private readonly double _cell;
			private readonly int _reach;
			private readonly (long Key, int Index)[] _keyed;
			private readonly Dictionary<long, (int Start, int Count)> _ranges = new(Decimator.MixedKey.Instance);
			private static long CellKey(long x, long y, long z) => (x & 0x1FFFFF) | (y & 0x1FFFFF) << 21 | (z & 0x1FFFFF) << 42;

			internal SampleIndex(List<Sample> samples, double v) {
				_samples = samples;
				_cell = 2 * v;
				_reach = (int)Math.Ceiling(ColourReach * v / _cell);
				_keyed = new (long, int)[samples.Count];
				for (int i = 0; i < samples.Count; ++i) {
					var s = samples[i];
					_keyed[i] = (CellKey((long)Math.Floor(s.X / _cell), (long)Math.Floor(s.Y / _cell), (long)Math.Floor(s.Z / _cell)), i);
				}
				Array.Sort(_keyed);
				for (int i = 0; i < _keyed.Length;) {
					int j = i;
					while (j < _keyed.Length && _keyed[j].Key == _keyed[i].Key) ++j;
					_ranges.Add(_keyed[i].Key, (i, j - i));
					i = j;
				}
			}

			/// <summary>The nearest sample's index (ties to the earlier one), or -1 when none is within reach.</summary>
			internal int Nearest(double px, double py, double pz) {
				long hx = (long)Math.Floor(px / _cell), hy = (long)Math.Floor(py / _cell), hz = (long)Math.Floor(pz / _cell);
				double best = double.PositiveInfinity;
				int bestIndex = -1;
				for (int r = 0; r <= _reach; ++r) {
					// A sample in shell r is at least (r - 1) cells away: stop once the best is nearer.
					if (r > 0 && best <= (r - 1) * _cell * ((r - 1) * _cell)) break;
					for (long dz = -r; dz <= r; ++dz)
						for (long dy = -r; dy <= r; ++dy)
							for (long dx = -r; dx <= r; ++dx) {
								if (Math.Max(Math.Abs(dx), Math.Max(Math.Abs(dy), Math.Abs(dz))) != r) continue;
								if (!_ranges.TryGetValue(CellKey(hx + dx, hy + dy, hz + dz), out var range)) continue;
								for (int k = range.Start; k < range.Start + range.Count; ++k) {
									int index = _keyed[k].Index;
									var s = _samples[index];
									double ex = s.X - px, ey = s.Y - py, ez = s.Z - pz, d = ex * ex + ey * ey + ez * ez;
									if (d < best || d == best && index < bestIndex) { best = d; bestIndex = index; }
								}
							}
				}
				return bestIndex;
			}
		}
	}
}
