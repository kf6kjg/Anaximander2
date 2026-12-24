using System;
using Anaximander.Eep;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// The 3D shadow test of ADR 0063: whether a ray or segment from a receiver is blocked. Only the test is new; the light it shades is the one
	/// renderer's (<see cref="LightGrade"/>, <see cref="SceneLights"/>, <see cref="Projector"/>). Pure and deterministic: doubles, fixed step
	/// order, no state after construction, so any number of threads may ask it. Every walk has a hard bound on its steps.
	/// <list type="bullet">
	/// <item><b>Sun.</b> The structure solid of the bake's voxel grid (<see cref="VoxelGrid.IsSolid"/>: occupied and enclosed voxels; ground
	/// voxels never block), walked voxel by voxel (Amanatides and Woo) on integer voxel state, crossing bricks that hold no solid whole, until the
	/// ray leaves the grid; then the terrain. For a structure receiver the ray's leading run of solid voxels within
	/// <see cref="LeadingSkipVoxels"/> voxels is its own body and does not count, so a texel is never shadowed by its own surface.</item>
	/// <item><b>Projectors.</b> ADR 0047's casters and rules: the bake's source triangles (<see cref="SourceIndex.ProjectorBlocks"/>: facing the
	/// projector, past its shadow near plane, not its own prim, opaque texels only), then the terrain over the whole segment to the projector's
	/// origin, as the 2D <see cref="TerrainCaster"/> does.</item>
	/// <item><b>Terrain.</b> The terrain's blended height under the ray (the 3D mesh's own ground) above the ray, sampled every
	/// <see cref="TerrainStep"/> metres of the ray over the region square and over each neighbour's square whose terrain is known
	/// (a neighbour's terrain casts); the void has no ground and no sea floor (owner, 2026-12-14), so a ray over it passes. A sun ray is
	/// tested for <see cref="MaxTerrainReach"/> metres horizontally, as far as the 2D height field reaches; 4 m cells whose highest sample is below the ray
	/// are skipped. Water never blocks light.</item>
	/// <item><b>Under water</b> (ADR 0087). A receiver below its region's water height is lit by the sun bent at the flat surface
	/// (<see cref="Underwater.Refract"/>), so its shadow ray is bent too (<see cref="SunBlockedBent"/>): along the refracted direction up to the plane
	/// of the water's top, then on along the air direction. Both legs meet the structure solid and the terrain as a straight ray does; water never blocks
	/// light, it bends it. A receiver at or above the water height, and every receiver of a region asked with no water height, is traced straight, as
	/// before.</item>
	/// </list>
	/// A structure texel is offset one voxel along its face normal first (the epsilon). A drape receiver is tested against the terrain from
	/// itself, as the 2D height shadow and <see cref="TerrainCaster"/> ask it, and against the structures from at most
	/// <see cref="StructureBake.RegionVoxel"/> above it (straight up for the sun, along its normal for a projector), so a coarsened bake does not
	/// shorten terrain shadows. Direction components under <see cref="TinyComponent"/> are taken as zero.
	/// </summary>
	internal sealed class ShadowTracer : IDrapeShadows {
		/// <summary>Metres between terrain samples along a ray.</summary>
		internal const double TerrainStep = 0.25;
		/// <summary>The longest stretch of a sun ray tested against the terrain, metres measured horizontally (a region's width, as the 2D height
		/// field's reach; measured along the ray, it cut the shadows of tall terrain short under a high sun).</summary>
		internal const double MaxTerrainReach = 256;
		/// <summary>How far along a structure receiver's ray (in voxels) a leading run of solid counts as its own body.</summary>
		internal const double LeadingSkipVoxels = 2;
		/// <summary>A direction component smaller than this (in magnitude) is taken as zero, so a walk never divides by a vanishing one.</summary>
		internal const double TinyComponent = 1e-12;
		/// <summary>A segment must pass this far below the terrain to count as blocked (rounding only, as <see cref="TerrainCaster.Tolerance"/>).</summary>
		private const double TerrainTolerance = 1e-6;
		private const int CellMetres = 4;

		private readonly VoxelGrid _grid;
		private readonly SourceIndex _casters;
		private readonly Func<double, double, double> _terrain;
		private readonly Neighbourhood _hood;
		/// <summary>The terrain's extent: the square [<see cref="_low"/>, <see cref="_high"/>]² (the region's, or its 3 x 3 blocks'), in cells.</summary>
		private readonly double _low, _high;
		private readonly int _cells;
		private readonly double[] _cellTop;
		private readonly double _top;
		private readonly bool _structures;

		/// <summary>The voxel (metres) the receivers are offset by.</summary>
		internal double Epsilon { get; }

		/// <param name="grid">The bake's voxel grid after its flood, or null (no structures: the terrain alone).</param>
		/// <param name="terrain">The terrain height at a point of the region square (metres east and north in [0, 255]).</param>
		/// <param name="voxel">The bake's voxel, metres (the receivers' offset).</param>
		/// <param name="casters">The bake's source triangles, the projectors' casters; null when there are none.</param>
		/// <param name="hood">The region's neighbourhood: the neighbours' terrains cast too; null for the region's own terrain only.</param>
		internal ShadowTracer(VoxelGrid grid, Func<double, double, double> terrain, double voxel, SourceIndex casters = null, Neighbourhood hood = null)
			: this(grid, casters, terrain, hood, voxel, BuildCellTops(terrain, hood), structures: false) { }

		private ShadowTracer(VoxelGrid grid, SourceIndex casters, Func<double, double, double> terrain, Neighbourhood hood, double voxel, double[] cellTop,
				bool structures) {
			_grid = grid;
			_casters = casters;
			_terrain = terrain ?? throw new ArgumentNullException(nameof(terrain));
			_hood = hood;
			(_low, _high) = hood == null ? (0d, 256d) : (-256d, 512d);
			_cells = (int)(_high - _low) / CellMetres;
			if (!(voxel > 0)) throw new ArgumentOutOfRangeException(nameof(voxel));
			Epsilon = voxel;
			_cellTop = cellTop;
			double top = double.NegativeInfinity;
			foreach (double h in cellTop) top = Math.Max(top, h);
			_top = top;
			_structures = structures;
		}

		/// <summary>The same tracer for structure receivers: a sun ray's leading run of its own solid does not count.</summary>
		internal ShadowTracer ForStructures() => new(_grid, _casters, _terrain, _hood, Epsilon, _cellTop, structures: true);

		private static double[] BuildCellTops(Func<double, double, double> terrain, Neighbourhood hood) {
			// The blended height is bilinear between whole-metre samples, so a cell's highest point is its highest sample, borders included. A
			// block's samples run to its own 255, so each block's cells are taken within it.
			int low = hood == null ? 0 : -256, blocks = hood == null ? 1 : 3, perBlock = 256 / CellMetres, cells = blocks * perBlock;
			var tops = new double[cells * cells];
			Array.Fill(tops, double.NegativeInfinity);
			for (int cy = 0; cy < cells; ++cy)
				for (int cx = 0; cx < cells; ++cx) {
					int x0 = low + cx * CellMetres, y0 = low + cy * CellMetres;
					int bx0 = (int)Math.Floor(x0 / 256d) * 256, by0 = (int)Math.Floor(y0 / 256d) * 256;
					double top = double.NegativeInfinity;
					for (int y = y0; y <= Math.Min(by0 + 255, y0 + CellMetres); ++y)
						for (int x = x0; x <= Math.Min(bx0 + 255, x0 + CellMetres); ++x)
							if (TryHeight(terrain, hood, x, y, out double h)) top = Math.Max(top, h);
					tops[cy * cells + cx] = top;
				}
			return tops;
		}

		private static bool TryHeight(Func<double, double, double> terrain, Neighbourhood hood, double x, double y, out double height) {
			if (hood != null) return hood.TryHeight(x, y, out height);
			height = terrain(Math.Clamp(x, 0, 255), Math.Clamp(y, 0, 255));
			if (!double.IsFinite(height)) height = 0;
			return true;
		}

		private static double Snap(double component) => Math.Abs(component) < TinyComponent ? 0 : component;

		/// <summary>The sun's (or moon's) share at a receiver with unit normal <paramref name="normal"/>: 1 lit, 0 shadowed. A face turned away
		/// from the light gets no direct light whatever this says, so it is not traced. A receiver under the water that is given a
		/// <paramref name="spread"/> (ADR 0087) takes the share of the spread's rays that reach the sun, so its shadow's edge is soft: 0 to 1;
		/// a ray along which the face turns from the light counts as blocked. <paramref name="alsoBlocked"/> adds another caster to every ray (the
		/// plants): it is asked the ray's origin and its under-water direction (null for a straight ray), and not for a ray the structures block.</summary>
		/// <param name="shading">The normal the receiver is lit with when it is not its face's: it says whether the face gets direct light at all, while the ray still
		/// starts off the face along <paramref name="normal"/>.</param>
		internal double SunVisibility(Vec3 point, Vec3 normal, Vec3 toLight, double waterHeight = double.NegativeInfinity, SunSpread spread = null,
				Func<Vec3, Vec3?, bool> alsoBlocked = null, Vec3? shading = null) {
			var lit = shading ?? normal;
			// A submerged texel (below its region's water height) is lit and shadowed by the refracted sun (ADR 0087): a face counts as turned toward it
			// by n . l_r, and the ray is bent at the water's top.
			var toward = toLight;
			bool submerged = false;
			if (point.Z < waterHeight && Underwater.Refract(toLight) is { } water) { toward = water.Direction; submerged = true; }
			if (!(lit.Dot(toward) > 0) || !(toLight.Z > 0)) return 1;
			var origin = point + normal * Epsilon;
			if (submerged && spread != null) {
				int open = 0;
				for (int i = 0; i < spread.Count; ++i) {
					var under = spread[i];
					if (lit.Dot(under) > 0 && !SunBlockedBent(origin, toLight, waterHeight, under) && !(alsoBlocked?.Invoke(origin, under) ?? false)) ++open;
				}
				return (double)open / spread.Count;
			}
			return SunBlockedBent(origin, toLight, waterHeight) || (alsoBlocked?.Invoke(origin, null) ?? false) ? 0 : 1;
		}

		/// <summary>
		/// Whether the sun ray from a receiver at <paramref name="origin"/> is blocked when the water's top lies at <paramref name="waterHeight"/>
		/// (ADR 0087): from an origin below it, the leg under water along the refracted direction (<see cref="Underwater.Refract"/> of the air direction
		/// <paramref name="toLight"/>, or <paramref name="under"/> when given: a ray of a <see cref="SunSpread"/>) up to the plane of the top, then the
		/// leg through the air along <paramref name="toLight"/> from the point where the first leg reaches it. An origin at or above the water, or a sun
		/// that is not up, gives the straight ray (<see cref="SunBlocked"/>). The air leg is nobody's own body: no leading run of solid is skipped on it.
		/// </summary>
		internal bool SunBlockedBent(Vec3 origin, Vec3 toLight, double waterHeight, Vec3? under = null) =>
			VoxelsBlockBent(origin, toLight, waterHeight, under) || TerrainBlocksBent(origin, toLight, waterHeight, under);

		/// <summary>The structure solid along the bent sun ray from <paramref name="origin"/> (see <see cref="SunBlockedBent"/>); straight when the origin is not under the water.</summary>
		private bool VoxelsBlockBent(Vec3 origin, Vec3 toLight, double waterHeight, Vec3? under = null) {
			if (!(origin.Z < waterHeight) || Underwater.Refract(toLight) is not { } water) return VoxelsBlock(origin, toLight, double.PositiveInfinity);
			var direction = under ?? water.Direction;
			double legLength = (waterHeight - origin.Z) / direction.Z;
			return VoxelsBlock(origin, direction, legLength)
				|| VoxelsBlock(origin + direction * legLength, toLight, double.PositiveInfinity, ownBody: false);
		}

		/// <summary>The terrain along the bent sun ray from <paramref name="origin"/> (see <see cref="SunBlockedBent"/>); straight when the origin is not under the water.</summary>
		private bool TerrainBlocksBent(Vec3 origin, Vec3 toLight, double waterHeight, Vec3? under = null) {
			if (!(origin.Z < waterHeight) || Underwater.Refract(toLight) is not { } water) return TerrainBlocks(origin, toLight, SunReach(toLight));
			var direction = under ?? water.Direction;
			double legLength = (waterHeight - origin.Z) / direction.Z;
			return TerrainBlocks(origin, direction, Math.Min(legLength, SunReach(direction)))
				|| TerrainBlocks(origin + direction * legLength, toLight, SunReach(toLight));
		}

		/// <summary>Whether the sun ray from <paramref name="origin"/> along unit <paramref name="toLight"/> meets the structure solid or the terrain.</summary>
		internal bool SunBlocked(Vec3 origin, Vec3 toLight) =>
			VoxelsBlock(origin, toLight, double.PositiveInfinity) || TerrainBlocks(origin, toLight, SunReach(toLight));

		/// <summary>The length of a sun ray along unit <paramref name="toLight"/> that reaches <see cref="MaxTerrainReach"/> metres horizontally
		/// (unbounded for a vertical ray, which the terrain's top ends).</summary>
		private static double SunReach(Vec3 toLight) {
			double dx = Snap(toLight.X), dy = Snap(toLight.Y), h = Math.Sqrt(dx * dx + dy * dy);
			return h > 0 ? MaxTerrainReach / h : double.PositiveInfinity;
		}

		/// <summary>
		/// A projector's diffuse share at a receiver (ADR 0047's light, ADR 0063's shadow): 1 when nothing casts on the segment from the receiver
		/// (offset one voxel along its normal) to the projector's origin, else 0. The casters are the bake's source triangles under ADR 0047's
		/// rules (<see cref="SourceIndex.ProjectorBlocks"/>) and the terrain over the whole segment.
		/// </summary>
		internal double ProjectorVisibility(Projector projector, Vec3 point, Vec3 normal) {
			var origin = point + normal * Epsilon;
			var toward = projector.Origin - origin;
			double distance = toward.Length;
			if (!(distance > 1e-9) || !double.IsFinite(distance)) return 1;
			var direction = toward * (1 / distance);
			if (_casters != null && _casters.ProjectorBlocks(projector, origin, direction, distance)) return 0;
			return TerrainBlocks(origin, direction, distance) ? 0 : 1;
		}

		/// <summary>
		/// The lift of a drape receiver for the structure casters only: the bake's voxel, at most <see cref="StructureBake.RegionVoxel"/>,
		/// so a coarsened bake does not raise the ground's receivers by metres. The terrain is tested from the receiver itself.
		/// </summary>
		internal double DrapeLift => Math.Min(Epsilon, StructureBake.RegionVoxel);

		/// <summary>
		/// Whether the sun ray from a drape receiver at <paramref name="ground"/> (a point of the 3D ground) is blocked: the voxel
		/// walk from <see cref="DrapeLift"/> straight up, the terrain from the receiver itself, as the 2D height shadow asks it (the walk starts one
		/// <see cref="TerrainStep"/> out, and a slope turned from the light is dark from its normal anyway).
		/// </summary>
		internal bool DrapeSunBlocked(Vec3 ground, Vec3 toLight, double waterHeight = double.NegativeInfinity, Vec3? under = null) =>
			VoxelsBlockBent(new Vec3(ground.X, ground.Y, ground.Z + DrapeLift), toLight, waterHeight, under) || TerrainBlocksBent(ground, toLight, waterHeight, under);

		/// <summary>
		/// A projector's diffuse share at a drape receiver: the source triangles from the receiver lifted <see cref="DrapeLift"/>
		/// along its normal, the terrain from the receiver itself, as the 2D <see cref="TerrainCaster"/> asks it.
		/// </summary>
		internal double DrapeProjectorVisibility(Projector projector, Vec3 point, Vec3 normal) {
			if (_casters != null) {
				var origin = point + normal * DrapeLift;
				var toward = projector.Origin - origin;
				double distance = toward.Length;
				if (distance > 1e-9 && double.IsFinite(distance) && _casters.ProjectorBlocks(projector, origin, toward * (1 / distance), distance)) return 0;
			}
			var segment = projector.Origin - point;
			double length = segment.Length;
			if (!(length > 1e-9) || !double.IsFinite(length)) return 1;
			return TerrainBlocks(point, segment * (1 / length), length) ? 0 : 1;
		}

		private bool VoxelsBlock(Vec3 origin, Vec3 direction, double length, bool ownBody = true) {
			if (_grid == null) return false;
			double v = _grid.Voxel;
			int nx = _grid.SizeX, ny = _grid.SizeY, nz = _grid.SizeZ;
			// Grid units: voxel (i, j, k) spans [i, i + 1) and so on.
			double ox = (origin.X - _grid.OriginX) / v, oy = (origin.Y - _grid.OriginY) / v, oz = (origin.Z - _grid.Z0) / v;
			double dx = Snap(direction.X), dy = Snap(direction.Y), dz = Snap(direction.Z);
			if (dx == 0 && dy == 0 && dz == 0) return false;
			double end = double.IsFinite(length) ? length / v : double.PositiveInfinity;
			// Clip to the grid's box.
			double t0 = 0, t1 = end;
			if (!Slab(ox, dx, nx, ref t0, ref t1) || !Slab(oy, dy, ny, ref t0, ref t1) || !Slab(oz, dz, nz, ref t0, ref t1)) return false;
			if (!double.IsFinite(t1)) return false;
			// Integer voxel state from here on: the indices only ever step, and each crossing parameter comes from an index, never from a
			// position re-floored, so the walk cannot stall or go back at a brick boundary.
			int x = Math.Clamp((int)Math.Floor(ox + dx * t0), 0, nx - 1), y = Math.Clamp((int)Math.Floor(oy + dy * t0), 0, ny - 1);
			int z = Math.Clamp((int)Math.Floor(oz + dz * t0), 0, nz - 1);
			int stepX = Math.Sign(dx), stepY = Math.Sign(dy), stepZ = Math.Sign(dz);
			double deltaX = stepX == 0 ? double.PositiveInfinity : 1 / Math.Abs(dx), deltaY = stepY == 0 ? double.PositiveInfinity : 1 / Math.Abs(dy);
			double deltaZ = stepZ == 0 ? double.PositiveInfinity : 1 / Math.Abs(dz);
			double Crossing(int index, int step, double o, double d) => step == 0 ? double.PositiveInfinity : ((step > 0 ? index + 1 : index) - o) / d;
			double nextX = Crossing(x, stepX, ox, dx), nextY = Crossing(y, stepY, oy, dy), nextZ = Crossing(z, stepZ, oz, dz);
			int side = VoxelGrid.BrickSide;
			double skip = _structures ? LeadingSkipVoxels : 0;
			bool leaving = _structures && ownBody; // Still in the receiver's own leading solid (not on a bent ray's second leg).
			double t = t0;
			// Every pass moves at least one index one voxel on, toward the grid's far side: this bounds the walk whatever the rounding.
			long bound = (long)nx + ny + nz + 2;
			for (long steps = 0; steps < bound; ++steps) {
				int bx = x / side, by = y / side, bz = z / side;
				if (_grid.BrickHoldsNoSolid(bx, by, bz)) {
					leaving = false;
					// Cross the whole brick: the axis (or axes) leaving it first moves to the next brick's boundary voxel, the others step their
					// voxel crossings up to that point.
					double exitX = stepX == 0 ? double.PositiveInfinity : ((stepX > 0 ? (bx + 1) * side : bx * side) - ox) / dx;
					double exitY = stepY == 0 ? double.PositiveInfinity : ((stepY > 0 ? (by + 1) * side : by * side) - oy) / dy;
					double exitZ = stepZ == 0 ? double.PositiveInfinity : ((stepZ > 0 ? (bz + 1) * side : bz * side) - oz) / dz;
					double exit = Math.Min(exitX, Math.Min(exitY, exitZ));
					if (exit >= t1) return false;
					if (exitX == exit) { x = stepX > 0 ? (bx + 1) * side : bx * side - 1; nextX = Crossing(x, stepX, ox, dx); }
					else while (nextX < exit) { x += stepX; nextX += deltaX; }
					if (exitY == exit) { y = stepY > 0 ? (by + 1) * side : by * side - 1; nextY = Crossing(y, stepY, oy, dy); }
					else while (nextY < exit) { y += stepY; nextY += deltaY; }
					if (exitZ == exit) { z = stepZ > 0 ? (bz + 1) * side : bz * side - 1; nextZ = Crossing(z, stepZ, oz, dz); }
					else while (nextZ < exit) { z += stepZ; nextZ += deltaZ; }
					t = Math.Max(t, exit);
					if (x < 0 || y < 0 || z < 0 || x >= nx || y >= ny || z >= nz) return false;
					continue;
				}
				// Voxel by voxel inside this brick.
				if (_grid.IsSolid(x, y, z)) {
					if (!(leaving && t <= skip)) return true;
				}
				else leaving = false;
				double next = Math.Min(nextX, Math.Min(nextY, nextZ));
				if (next >= t1) return false;
				if (nextX == next) { x += stepX; nextX += deltaX; }
				else if (nextY == next) { y += stepY; nextY += deltaY; }
				else { z += stepZ; nextZ += deltaZ; }
				t = Math.Max(t, next);
				if (x < 0 || y < 0 || z < 0 || x >= nx || y >= ny || z >= nz) return false;
			}
			return false;
		}

		/// <summary>Narrows [t0, t1] to where o + d t lies in [0, size); false when that is empty.</summary>
		private static bool Slab(double o, double d, double size, ref double t0, ref double t1) {
			if (d == 0) return o >= 0 && o < size;
			double a = (0 - o) / d, b = (size - o) / d;
			if (a > b) (a, b) = (b, a);
			t0 = Math.Max(t0, a); t1 = Math.Min(t1, b);
			return t0 < t1;
		}

		/// <summary>The ray parameter at which o + d t leaves [low, high) along one axis.</summary>
		private static double Exit(double o, double d, double low, double high) => d > 0 ? (high - o) / d : d < 0 ? (low - o) / d : double.PositiveInfinity;

		/// <summary>
		/// Whether the terrain blocks the ray from <paramref name="origin"/> along unit <paramref name="direction"/> within <paramref name="length"/>
		/// metres: samples at whole multiples of <see cref="TerrainStep"/> of the ray, only where the ray is over the region square.
		/// </summary>
		private bool TerrainBlocks(Vec3 origin, Vec3 direction, double length) {
			double dx = Snap(direction.X), dy = Snap(direction.Y), dz = direction.Z;
			// The stretch over the terrain's extent: outside it there is no ground at all.
			double t0 = 0, t1 = length;
			if (!Over(origin.X, dx, _low, _high, ref t0, ref t1) || !Over(origin.Y, dy, _low, _high, ref t0, ref t1)) return false;
			if (!double.IsFinite(t1)) return false;
			double h = Math.Sqrt(dx * dx + dy * dy);
			long k = Math.Max(1, (long)Math.Ceiling(t0 / TerrainStep)), last = (long)Math.Floor(t1 / TerrainStep);
			while (k <= last) {
				double t = k * TerrainStep;
				double x = origin.X + dx * t, y = origin.Y + dy * t, z = origin.Z + dz * t;
				if (dz >= 0 && z > _top) return false;
				int cx = Math.Clamp((int)Math.Floor((x - _low) / CellMetres), 0, _cells - 1), cy = Math.Clamp((int)Math.Floor((y - _low) / CellMetres), 0, _cells - 1);
				// The ray's stretch over this 4 m cell: when its lowest point there is above the cell's highest sample, skip the cell.
				double cellX = _low + cx * CellMetres, cellY = _low + cy * CellMetres;
				double exit = h == 0 ? t1 - t : Math.Min(Exit(x, dx, cellX, cellX + CellMetres), Exit(y, dy, cellY, cellY + CellMetres));
				double cellEnd = Math.Min(t1, t + exit);
				double lowest = Math.Min(z, origin.Z + dz * cellEnd);
				if (lowest > _cellTop[cy * _cells + cx]) {
					// Next sample past the cell, on the same fixed lattice of t.
					k = Math.Max(k + 1, (long)Math.Floor(cellEnd / TerrainStep) + 1);
					continue;
				}
				if (TryHeight(_terrain, _hood, x, y, out double ground) && ground > z + TerrainTolerance) return true;
				++k;
			}
			return false;
		}

		/// <summary>Narrows [t0, t1] to where o + d t lies in [low, high]; false when that is empty.</summary>
		private static bool Over(double o, double d, double low, double high, ref double t0, ref double t1) {
			if (d == 0) return o >= low && o <= high;
			double a = (low - o) / d, b = (high - o) / d;
			if (a > b) (a, b) = (b, a);
			t0 = Math.Max(t0, a); t1 = Math.Min(t1, b);
			return t0 <= t1;
		}

		/// <summary>The drape's sun shadow toward <paramref name="toLight"/> (<see cref="IDrapeShadows"/>).</summary>
		public ISunShadow Sun(Vec3 toLight, int width, int height, double waterHeight = double.NegativeInfinity, Func<int, int, SunSpread> spreadAt = null) =>
			new DrapeSun(this, toLight, width, height, waterHeight, spreadAt);

		/// <summary>A projector's shadow on the drape's receivers (<see cref="IDrapeShadows"/>).</summary>
		public IProjectorShadow Projector(Projector projector) => new DrapeProjectorShadow(this, projector);

		/// <summary>A projector's traced shadow for this tracer's receivers.</summary>
		internal IProjectorShadow ProjectorShadowOf(Projector projector) => new ProjectorShadow(this, projector);

		private sealed class ProjectorShadow(ShadowTracer tracer, Projector projector) : IProjectorShadow {
			public double Visibility(Vec3 point, Vec3 normal) => tracer.ProjectorVisibility(projector, point, normal);
		}

		private sealed class DrapeProjectorShadow(ShadowTracer tracer, Projector projector) : IProjectorShadow {
			public double Visibility(Vec3 point, Vec3 normal) => tracer.DrapeProjectorVisibility(projector, point, normal);
		}

		/// <summary>
		/// The drape's sun shadow: drape pixel column c lies at the terrain sample <c>255 c / (W - 1)</c> (the mesh's texture coordinate rule,
		/// ADR 0058), so a receiver at a height on a pixel is traced from that point of the 3D ground (<see cref="DrapeSunBlocked"/>: the terrain
		/// from the receiver itself, the structures from <see cref="DrapeLift"/> above it). The bed of a submerged pixel and the water
		/// surface above it are asked separately (<see cref="ISunShadow.TracesFromBed"/>). Given the region's water height, a bed under it is traced along
		/// the bent ray (ADR 0087).
		/// </summary>
		private sealed class DrapeSun(ShadowTracer tracer, Vec3 toLight, int width, int height, double waterHeight, Func<int, int, SunSpread> spreadAt) : IBentSunShadow {
			public bool TracesFromBed => true;

			public double Occlusion(int x, int y, double receiver) => Occlusion(x, y, receiver, null);

			/// <summary>The share of the sun blocked at a pixel, 0 to 1. A bed under the water that has a spread (ADR 0087) takes the share of
			/// the spread's bent rays that are blocked, <paramref name="alsoBlocked"/> (the plants) added to each; every other receiver is 0 or 1 along
			/// the one ray.</summary>
			public double Occlusion(int x, int y, double receiver, Func<Vec3, Vec3?, bool> alsoBlocked) {
				if (!double.IsFinite(receiver) || !(toLight.Z > 0)) return 0;
				int south = height - 1 - y;
				var (east, north) = DrapeSample(x, south, width, height);
				var ground = new Vec3(east, north, receiver);
				// A receiver under the water (the bed of a submerged texel, asked from the bed itself) is lit by the bent sun (ADR 0087), its edges softened
				// by the waves; the water's own surface, asked at the water height, and every receiver above it are traced straight.
				// Under it by more than the shared threshold: flat land at the water's height is not under water.
				double water = Underwater.IsSubmerged(waterHeight, receiver) ? waterHeight : double.NegativeInfinity;
				if (receiver < water && spreadAt?.Invoke(x, y) is { } spread) {
					int blocked = 0;
					for (int i = 0; i < spread.Count; ++i) {
						var under = spread[i];
						if (tracer.DrapeSunBlocked(ground, toLight, water, under) || (alsoBlocked?.Invoke(ground, under) ?? false)) ++blocked;
					}
					return (double)blocked / spread.Count;
				}
				return tracer.DrapeSunBlocked(ground, toLight, water) || (alsoBlocked?.Invoke(ground, null) ?? false) ? 1 : 0;
			}
		}

		/// <summary>The terrain sample (metres east and north) of drape pixel column <paramref name="column"/> and row <paramref name="north"/>
		/// counted from the south: <c>255 c / (W - 1)</c> (ADR 0058's texture coordinate rule; the sample itself at 256 pixels).</summary>
		internal static (double East, double North) DrapeSample(int column, int north, int width, int height) =>
			(width == 256 ? column : 255d * column / (width - 1), height == 256 ? north : 255d * north / (height - 1));
	}
}
