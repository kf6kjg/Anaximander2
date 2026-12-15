using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>A bake passed a stop line that depends only on its input (ADR 0060); the tile's structure content is omitted.</summary>
	internal sealed class StructureLimitException(string message) : Exception(message);

	/// <summary>
	/// The voxel solid of one bake (ADR 0060): a grid of <c>Voxel</c>-metre cells over a square of columns, stored as 16³ bricks. A brick that is
	/// all air or all ground is one value; only a mixed brick (one holding occupancy or the ground surface) holds bit planes, so memory follows
	/// the surface rather than the volume. Ground is every voxel whose centre is under its column's ground height. Exterior is air (neither
	/// occupied nor ground) 6-connected to the grid's top or its four sides; the flood moves through all-air bricks whole.
	/// </summary>
	internal sealed class VoxelGrid {
		private const int Shift = 4, Side = 1 << Shift, Mask = Side - 1, Words = Side * Side * Side / 64;

		private readonly int _nx, _ny, _nz, _bx, _by, _bz;
		private readonly int[] _groundCount;
		private readonly int[] _slot;            // per brick: index into the plane lists, or -1 for a uniform brick
		private readonly bool[] _groundBrick;    // per uniform brick: all ground (else all air)
		private readonly bool[] _airExterior;    // per uniform air brick: reached by the flood
		private readonly List<ulong[]> _occupied = new(), _exterior = new(), _samples = new();
		private readonly List<int> _slotBrick = new();
		private readonly int _maxMixed;
		private readonly int _maxFloodStack;
		private bool _flooded;

		/// <param name="columnsX">Columns along x (east); rounded up to whole bricks, the extra columns take the last real column's ground.</param>
		/// <param name="ground">The ground height (metres, the grid's own z frame) of each real column, x fastest.</param>
		/// <param name="z0">The height of the bottom of voxel layer 0.</param>
		/// <param name="layers">Voxel layers; rounded up to whole bricks.</param>
		/// <param name="maxMixedBricks">The stop line on mixed bricks: one more throws <see cref="StructureLimitException"/>.</param>
		/// <param name="maxFloodStack">The stop line on the flood's stack (a power of two; 0 for the production line).</param>
		internal VoxelGrid(double voxel, double originX, double originY, int columnsX, int columnsY, double z0, int layers, double[] ground,
				int maxMixedBricks, CancellationToken cancellationToken, int maxFloodStack = 0) {
			if (!(voxel > 0) || columnsX < 1 || columnsY < 1 || layers < 1) throw new ArgumentOutOfRangeException(nameof(voxel));
			if (ground == null || ground.Length != (long)columnsX * columnsY) throw new ArgumentException("One ground height per column.", nameof(ground));
			Voxel = voxel; OriginX = originX; OriginY = originY; Z0 = z0;
			_bx = (columnsX + Mask) >> Shift; _by = (columnsY + Mask) >> Shift; _bz = (layers + Mask) >> Shift;
			_nx = _bx << Shift; _ny = _by << Shift; _nz = _bz << Shift;
			_maxMixed = maxMixedBricks;
			_maxFloodStack = maxFloodStack > 0 ? maxFloodStack : StructureLimits.Production.FloodStack;
			_groundCount = new int[_nx * _ny];
			for (int y = 0; y < _ny; ++y) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int x = 0; x < _nx; ++x) {
					double g = ground[Math.Min(y, columnsY - 1) * columnsX + Math.Min(x, columnsX - 1)];
					// Voxel k is ground when its centre z0 + (k + 0.5) v is under g.
					double count = double.IsFinite(g) ? Math.Ceiling((g - z0) / voxel - 0.5) : 0;
					_groundCount[y * _nx + x] = (int)Math.Clamp(count, 0, _nz);
				}
			}
			long bricks = (long)_bx * _by * _bz;
			if (bricks > int.MaxValue / 2) throw new StructureLimitException("the voxel grid is too large");
			_slot = new int[bricks];
			_groundBrick = new bool[bricks];
			_airExterior = new bool[bricks];
			Array.Fill(_slot, -1);
			// Classify each brick by the ground counts of its columns: under all of them ground, over all of them air, else mixed.
			for (int by = 0; by < _by; ++by)
				for (int bx = 0; bx < _bx; ++bx) {
					cancellationToken.ThrowIfCancellationRequested();
					int min = int.MaxValue, max = int.MinValue;
					for (int y = by << Shift; y < (by + 1) << Shift; ++y)
						for (int x = bx << Shift; x < (bx + 1) << Shift; ++x) { int c = _groundCount[y * _nx + x]; min = Math.Min(min, c); max = Math.Max(max, c); }
					for (int bz = 0; bz < _bz; ++bz) {
						int b = Brick(bx, by, bz);
						if (min >= (bz + 1) << Shift) _groundBrick[b] = true;
						else if (max > bz << Shift) Allocate(b);
					}
				}
		}

		internal double Voxel { get; }
		internal double OriginX { get; }
		internal double OriginY { get; }
		internal double Z0 { get; }
		internal int SizeX => _nx;
		internal int SizeY => _ny;
		internal int SizeZ => _nz;
		internal int MixedBricks => _slotBrick.Count;
		/// <summary>Measurement: the most voxels the exterior flood held waiting at once.</summary>
		internal int PeakFloodStack { get; private set; }

		private int Brick(int bx, int by, int bz) => bx + _bx * (by + _by * bz);
		private static int Local(int x, int y, int z) => (x & Mask) | (y & Mask) << Shift | (z & Mask) << (2 * Shift);
		private static bool Get(ulong[] bits, int i) => (bits[i >> 6] >> (i & 63) & 1) != 0;
		private static void Set(ulong[] bits, int i) => bits[i >> 6] |= 1UL << (i & 63);
		internal bool Inside(int x, int y, int z) => x >= 0 && y >= 0 && z >= 0 && x < _nx && y < _ny && z < _nz;
		internal bool IsGround(int x, int y, int z) => z < _groundCount[y * _nx + x];

		private int Allocate(int brick) {
			if (_flooded) throw new InvalidOperationException("The grid is already flooded.");
			if (_slotBrick.Count >= _maxMixed) throw new StructureLimitException($"more than {_maxMixed} mixed voxel bricks");
			int slot = _slotBrick.Count;
			_slot[brick] = slot;
			_slotBrick.Add(brick);
			_occupied.Add(new ulong[Words]);
			_samples.Add(null);
			return slot;
		}

		/// <summary>The voxel holding a point (floor), possibly outside the grid.</summary>
		internal (int X, int Y, int Z) VoxelOf(double x, double y, double z) =>
			((int)Math.Floor((x - OriginX) / Voxel), (int)Math.Floor((y - OriginY) / Voxel), (int)Math.Floor((z - Z0) / Voxel));

		/// <summary>Marks a voxel occupied; outside the grid or in the ground it changes nothing.</summary>
		internal void MarkOccupied(int x, int y, int z) {
			if (!Inside(x, y, z) || IsGround(x, y, z)) return;
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) slot = Allocate(b);
			Set(_occupied[slot], Local(x, y, z));
		}

		internal bool IsOccupied(int x, int y, int z) {
			if (!Inside(x, y, z)) return false;
			int slot = _slot[Brick(x >> Shift, y >> Shift, z >> Shift)];
			return slot >= 0 && Get(_occupied[slot], Local(x, y, z));
		}

		/// <summary>Marks that a kept sample lies in a voxel (the support filter); outside the grid it changes nothing.</summary>
		internal void MarkSample(int x, int y, int z) {
			if (!Inside(x, y, z)) return;
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) {
				// A kept sample is exterior-visible next to occupied voxels, so its own brick is nearly always mixed already.
				if (_flooded) return;
				slot = Allocate(b);
			}
			(_samples[slot] ??= new ulong[Words])[Local(x, y, z) >> 6] |= 1UL << (Local(x, y, z) & 63);
		}

		internal bool HasSample(int x, int y, int z) {
			if (!Inside(x, y, z)) return false;
			int slot = _slot[Brick(x >> Shift, y >> Shift, z >> Shift)];
			return slot >= 0 && _samples[slot] is ulong[] bits && Get(bits, Local(x, y, z));
		}

		/// <summary>Exterior air after <see cref="Flood"/>. Outside the grid's columns or above it is exterior; below it is ground.</summary>
		internal bool IsExterior(int x, int y, int z) {
			if (z < 0) return false;
			if (x < 0 || y < 0 || x >= _nx || y >= _ny || z >= _nz) return true;
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) return !_groundBrick[b] && _airExterior[b];
			return Get(_exterior[slot], Local(x, y, z));
		}

		/// <summary>The structure solid: inside the grid, not ground and not exterior (occupied, or air the flood did not reach).</summary>
		internal bool IsSolid(int x, int y, int z) {
			if (!Inside(x, y, z)) return false;
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) return !_groundBrick[b] && !_airExterior[b];
			int local = Local(x, y, z);
			return !Get(_exterior[slot], local) && !IsGround(x, y, z);
		}

		private bool AirInSlot(int slot, int x, int y, int z) => !Get(_occupied[slot], Local(x, y, z)) && !IsGround(x, y, z);

		/// <summary>
		/// Floods the exterior from the grid's top and four sides, voxel by voxel through mixed bricks and brick by brick through all-air ones.
		/// A mixed brick holding only ground and air under an exterior all-air brick has every air voxel reached at once (its air columns all
		/// open upward into that brick).
		/// </summary>
		internal void Flood(CancellationToken cancellationToken) {
			if (_flooded) throw new InvalidOperationException("The grid is already flooded.");
			cancellationToken.ThrowIfCancellationRequested();
			_flooded = true;
			foreach (var _ in _slotBrick) _exterior.Add(new ulong[Words]);
			int slots = _slotBrick.Count;
			var ox = new int[slots]; var oy = new int[slots]; var oz = new int[slots];
			var occupiedAny = new bool[slots];
			for (int slot = 0; slot < slots; ++slot) {
				int b = _slotBrick[slot];
				ox[slot] = (b % _bx) << Shift; oy[slot] = (b / _bx % _by) << Shift; oz[slot] = (b / (_bx * _by)) << Shift;
				foreach (ulong word in _occupied[slot]) if (word != 0) { occupiedAny[slot] = true; break; }
			}
			var stack = new int[4096];
			int top = 0;
			var queue = new Queue<int>();
			void Push(int item) {
				if (top == stack.Length) {
					// A memory stop line: each air voxel is pushed at most once, but the stack may hold many at a time.
					if (top >= _maxFloodStack) throw new StructureLimitException($"more than {_maxFloodStack} voxels waiting in the exterior flood");
					Array.Resize(ref stack, Math.Min(stack.Length * 2, _maxFloodStack));
				}
				stack[top++] = item;
				if (top > PeakFloodStack) PeakFloodStack = top;
			}
			// Marks a mixed brick's voxel exterior when it is air and not yet reached.
			void Reach(int slot, int local) {
				var ext = _exterior[slot];
				if (Get(ext, local)) return;
				int x = ox[slot] + (local & Mask), y = oy[slot] + (local >> Shift & Mask), z = oz[slot] + (local >> (2 * Shift));
				if (Get(_occupied[slot], local) || IsGround(x, y, z)) return;
				Set(ext, local);
				Push(slot << (3 * Shift) | local);
			}
			void ReachBrick(int b) {
				if (_groundBrick[b] || _airExterior[b]) return;
				_airExterior[b] = true;
				queue.Enqueue(b);
			}
			// Seeds: every air voxel on the grid's top layer and its four sides.
			for (int bz = 0; bz < _bz; ++bz)
				for (int by = 0; by < _by; ++by)
					for (int bx = 0; bx < _bx; ++bx) {
						bool topBrick = bz == _bz - 1, side = bx == 0 || by == 0 || bx == _bx - 1 || by == _by - 1;
						if (!topBrick && !side) continue;
						int b = Brick(bx, by, bz), slot = _slot[b];
						if (slot < 0) { ReachBrick(b); continue; }
						for (int local = 0; local < Side * Side * Side; ++local) {
							int x = ox[slot] + (local & Mask), y = oy[slot] + (local >> Shift & Mask), z = oz[slot] + (local >> (2 * Shift));
							if (z == _nz - 1 || x == 0 || y == 0 || x == _nx - 1 || y == _ny - 1) Reach(slot, local);
						}
					}
			ReadOnlySpan<(int X, int Y, int Z)> steps = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];
			long work = 0;
			while (top > 0 || queue.Count > 0) {
				if ((++work & 0xFFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				// All-air bricks first: they reach whole ground-and-air bricks at once, which the voxel flood would otherwise walk one by one.
				if (queue.Count == 0) {
					int item = stack[--top];
					int slot = item >> (3 * Shift), local = item & (Side * Side * Side - 1);
					int lx = local & Mask, ly = local >> Shift & Mask, lz = local >> (2 * Shift);
					foreach (var (sx, sy, sz) in steps) {
						int nx = lx + sx, ny = ly + sy, nz = lz + sz;
						if ((uint)nx < Side && (uint)ny < Side && (uint)nz < Side) { Reach(slot, nx | ny << Shift | nz << (2 * Shift)); continue; }
						int gx = ox[slot] + nx, gy = oy[slot] + ny, gz = oz[slot] + nz;
						if (!Inside(gx, gy, gz)) continue;
						int n = Brick(gx >> Shift, gy >> Shift, gz >> Shift), nslot = _slot[n];
						if (nslot < 0) ReachBrick(n);
						else Reach(nslot, Local(gx, gy, gz));
					}
					continue;
				}
				// An all-air exterior brick: every neighbour's touching face is reached.
				int brick = queue.Dequeue();
				int bz2 = brick / (_bx * _by), by2 = brick / _bx % _by, bx2 = brick % _bx;
				foreach (var (sx, sy, sz) in steps) {
					int nbx = bx2 + sx, nby = by2 + sy, nbz = bz2 + sz;
					if (nbx < 0 || nby < 0 || nbz < 0 || nbx >= _bx || nby >= _by || nbz >= _bz) continue;
					int n = Brick(nbx, nby, nbz), nslot = _slot[n];
					if (nslot < 0) { ReachBrick(n); continue; }
					if (sz < 0 && !occupiedAny[nslot]) {
						// Ground and air only, under exterior air: all its air is exterior. Its side and bottom faces spill on.
						var ext = _exterior[nslot];
						for (int local = 0; local < Side * Side * Side; ++local) {
							if (Get(ext, local)) continue;
							int lx = local & Mask, ly = local >> Shift & Mask, lz = local >> (2 * Shift);
							if (IsGround(ox[nslot] + lx, oy[nslot] + ly, oz[nslot] + lz)) continue;
							Set(ext, local);
							if (lx == 0 || ly == 0 || lz == 0 || lx == Mask || ly == Mask) Push(nslot << (3 * Shift) | local);
						}
						continue;
					}
					for (int a = 0; a < Side; ++a)
						for (int c = 0; c < Side; ++c) {
							// The face of brick n that touches the all-air brick.
							int lx = sx > 0 ? 0 : sx < 0 ? Mask : a, ly = sy > 0 ? 0 : sy < 0 ? Mask : (sx != 0 ? a : c), lz = sz > 0 ? 0 : sz < 0 ? Mask : c;
							Reach(nslot, lx | ly << Shift | lz << (2 * Shift));
						}
				}
			}
		}

		/// <summary>
		/// The bricks whose 16³ cubes (each cube indexed by its highest corner) may cross the solid's surface, in increasing brick order: every
		/// brick holding a solid voxel and the bricks one step above it on any axis.
		/// </summary>
		internal IEnumerable<(int X, int Y, int Z)> SurfaceBricks(CancellationToken cancellationToken) {
			var candidate = new bool[_slot.Length];
			for (int b = 0; b < _slot.Length; ++b) {
				if ((b & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
				int slot = _slot[b];
				bool solid = slot >= 0 ? HasSolid(slot) : !_groundBrick[b] && !_airExterior[b];
				if (!solid) continue;
				int bz = b / (_bx * _by), by = b / _bx % _by, bx = b % _bx;
				for (int dz = 0; dz < 2; ++dz)
					for (int dy = 0; dy < 2; ++dy)
						for (int dx = 0; dx < 2; ++dx)
							if (bx + dx < _bx && by + dy < _by && bz + dz < _bz) candidate[Brick(bx + dx, by + dy, bz + dz)] = true;
			}
			for (int b = 0; b < _slot.Length; ++b)
				if (candidate[b]) yield return (b % _bx, b / _bx % _by, b / (_bx * _by));
		}

		/// <summary>Whether a mixed brick holds a solid voxel: occupied, or air the flood did not reach (never ground).</summary>
		private bool HasSolid(int slot) {
			var occupied = _occupied[slot];
			foreach (ulong word in occupied) if (word != 0) return true;
			var ext = _exterior[slot];
			int b = _slotBrick[slot];
			int x0 = (b % _bx) << Shift, y0 = (b / _bx % _by) << Shift, z0 = (b / (_bx * _by)) << Shift;
			for (int local = 0; local < Side * Side * Side; ++local)
				if (!Get(ext, local) && !IsGround(x0 + (local & Mask), y0 + (local >> Shift & Mask), z0 + (local >> (2 * Shift)))) return true;
			return false;
		}

		/// <summary>Brick side in voxels.</summary>
		internal static int BrickSide => Side;
	}
}
