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
		private readonly Action<long, long> _holding;
		private bool _flooded;
		/// <summary>The mixed bricks from which the flood keeps a waiting voxel's brick and place apart (tests lower it).</summary>
		internal int PackedSlots { get; init; } = 1 << 19;
		private sbyte[] _band;                    // per padded column: -1 the grid's own solid, 0 the occupied voxels alone, k > 0 strip k - 1's (null: none)
		private bool[] _bandBrick;                // per brick column: holds a band column
		private List<(VoxelGrid Grid, int I0, int J0)> _strips;
		private List<(int Line, byte[] Owners)> _xLines, _yLines;

		/// <param name="columnsX">Columns along x (east); rounded up to whole bricks, the extra columns take the last real column's ground.</param>
		/// <param name="ground">The ground height (metres, the grid's own z frame) of each real column, x fastest.</param>
		/// <param name="z0">The height of the bottom of voxel layer 0.</param>
		/// <param name="layers">Voxel layers; rounded up to whole bricks.</param>
		/// <param name="maxMixedBricks">The stop line on mixed bricks: one more throws <see cref="StructureLimitException"/>.</param>
		/// <param name="maxFloodStack">The stop line on the flood's stack (a power of two; 0 for the production line).</param>
		/// <param name="holding">Called with the mixed bricks and the flood stack's entries, every <see cref="BricksPerCall"/> bricks and before the stack grows; it may
		/// throw. Null for none.</param>
		internal VoxelGrid(double voxel, double originX, double originY, int columnsX, int columnsY, double z0, int layers, double[] ground,
				int maxMixedBricks, CancellationToken cancellationToken, int maxFloodStack = 0, Action<long, long> holding = null) {
			if (!(voxel > 0) || columnsX < 1 || columnsY < 1 || layers < 1) throw new ArgumentOutOfRangeException(nameof(voxel));
			if (ground == null || ground.Length != (long)columnsX * columnsY) throw new ArgumentException("One ground height per column.", nameof(ground));
			Voxel = voxel; OriginX = originX; OriginY = originY; Z0 = z0;
			_bx = (columnsX + Mask) >> Shift; _by = (columnsY + Mask) >> Shift; _bz = (layers + Mask) >> Shift;
			_nx = _bx << Shift; _ny = _by << Shift; _nz = _bz << Shift;
			_maxMixed = maxMixedBricks;
			_holding = holding;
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

		/// <summary>The mixed bricks between two calls of the constructor's <c>holding</c>: 512 KiB of them.</summary>
		private const int BricksPerCall = 256;

		private int Allocate(int brick) {
			if (_flooded) throw new InvalidOperationException("The grid is already flooded.");
			if (_slotBrick.Count >= _maxMixed) throw new StructureLimitException($"more than {_maxMixed} mixed voxel bricks");
			int slot = _slotBrick.Count;
			if (slot % BricksPerCall == 0) _holding?.Invoke(slot + 1, 0);
			_slot[brick] = slot;
			_slotBrick.Add(brick);
			_occupied.Add(new ulong[Words]);
			_samples.Add(null);
			return slot;
		}

		/// <summary>
		/// The quantum (metres) a point is rounded to before it is sorted into a voxel: 2^-10 m. Content on a voxel boundary (whole and quarter metres are
		/// common) is not thrown to one side or the other by the rounding of the sums that lead to it, which differs between neighbouring regions' frames (ADR 0063). The prims' vertices
		/// themselves are the same in both since the review of ADR 0097 (<c>StructureBake.EmitAsync</c>).
		/// </summary>
		internal const double Quantum = 1d / 1024;

		/// <summary>The voxel holding a point (floor, after rounding to <see cref="Quantum"/>), possibly outside the grid.</summary>
		internal (int X, int Y, int Z) VoxelOf(double x, double y, double z) => (Index(x - OriginX), Index(y - OriginY), Index(z - Z0));

		private int Index(double offset) => (int)Math.Floor(Math.Round(offset / Quantum) * Quantum / Voxel);

		/// <summary>Marks a voxel occupied by a prim of the region with block code <paramref name="owner"/> (<see cref="Neighbourhood.Code"/>);
		/// outside the grid or in the ground it changes nothing.</summary>
		internal void MarkOccupied(int x, int y, int z, byte owner = SourceTriangle.OwnBlock) {
			if (!Inside(x, y, z)) return;
			if (IsGround(x, y, z)) {
				if (z >= _groundCount[y * _nx + x] - BurialLayers) Put(ref _buried, x, y, z);
				return;
			}
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) slot = Allocate(b);
			Set(_occupied[slot], Local(x, y, z));
			if (_xLines != null)
				foreach (var (line, owners) in _xLines)
					if (x == line - 1 || x == line) LowerOwner(owners, (long)z * _ny + y, owner);
			if (_yLines != null)
				foreach (var (line, owners) in _yLines)
					if (y == line - 1 || y == line) LowerOwner(owners, (long)z * _nx + x, owner);
		}

		/// <summary>
		/// The layers under the ground's top in which what occupies them is remembered (<see cref="IsBuried"/>), so that a surface that goes into the ground is meshed on under it. 0: none. The
		/// flood, the solid (<see cref="IsSolid"/>) and the shadows cast through it know nothing of them: there the ground is ground. To be set before any occupancy is marked.
		/// </summary>
		internal int BurialLayers { get; init; }
		/// <summary>The buried voxels, and the kept samples in bricks of ground alone, by brick: they lie along the lines where something enters the ground, so few bricks have any.</summary>
		private Dictionary<int, ulong[]> _buried, _groundSamples;

		/// <summary>What the buried voxels take, bytes: a brick's bits with their array and their entry in the dictionary.</summary>
		internal long BuriedBytes => (_buried?.Count ?? 0) * (Words * 8L + 24 + 48);

		private void Put(ref Dictionary<int, ulong[]> bits, int x, int y, int z) {
			bits ??= new();
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			if (!bits.TryGetValue(b, out var words)) bits.Add(b, words = new ulong[Words]);
			Set(words, Local(x, y, z));
		}

		/// <summary>Fills the buried layers under everything solid that reaches the ground, so what goes into it ends under it and not at it. After <see cref="Flood"/>. The bands along an
		/// edge have no ground, and their solid goes on down as it is.</summary>
		internal void Bury(CancellationToken cancellationToken) {
			if (BurialLayers == 0) return;
			for (int y = 0; y < _ny; ++y) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int x = 0; x < _nx; ++x) {
					int top = _groundCount[y * _nx + x];
					if (top == 0 || BandOf(x, y) >= 0) continue;
					bool above = IsSolid(x, y, top);
					for (int z = top - 1; z >= Math.Max(0, top - BurialLayers); --z) {
						if (above) Put(ref _buried, x, y, z);
						else above = IsBuried(x, y, z);
					}
				}
			}
		}

		/// <summary>Whether a voxel of the ground belongs to something that goes into it, near the ground's top.</summary>
		internal bool IsBuried(int x, int y, int z) =>
			_buried != null && Inside(x, y, z) && _buried.TryGetValue(Brick(x >> Shift, y >> Shift, z >> Shift), out var words) && Get(words, Local(x, y, z));

		/// <summary>The solid as it is meshed: the structure solid and what of it is buried.</summary>
		internal bool IsMeshed(int x, int y, int z) => IsSolid(x, y, z) || IsBuried(x, y, z);

		/// <summary>Lowers the 4-bit owner entry <paramref name="i"/> of <paramref name="owners"/> (15: none) to <paramref name="owner"/>.</summary>
		private static void LowerOwner(byte[] owners, long i, byte owner) {
			int shift = (int)(i & 1) * 4;
			int current = owners[i >> 1] >> shift & 0xF;
			if (owner < current) owners[i >> 1] = (byte)(owners[i >> 1] & ~(0xF << shift) | owner << shift);
		}

		/// <summary>Bytes of <see cref="KeepOwners"/>'s arrays for the given lines in a grid of the given padded size: half a byte per voxel of
		/// each line's plane.</summary>
		internal static long OwnerBytes(int xLines, int yLines, long paddedX, long paddedY, long paddedZ) =>
			xLines * ((paddedY * paddedZ + 1) / 2) + yLines * ((paddedX * paddedZ + 1) / 2);

		/// <summary>
		/// Keeps, for the occupied voxels on either side of the given column lines (<paramref name="xLines"/>: the boundary between columns c - 1
		/// and c along x; <paramref name="yLines"/> along y), the least block code of the regions whose prims occupy them:
		/// a face in a region edge's plane goes to that region. One 4-bit entry serves both sides of a line: a face in the plane has a solid,
		/// occupied voxel on one side only (both occupied, both are solid and there is no face). Before any occupancy is marked.
		/// </summary>
		internal void KeepOwners(IEnumerable<int> xLines, IEnumerable<int> yLines) {
			byte[] Fresh(long entries) { var a = new byte[(entries + 1) / 2]; Array.Fill(a, byte.MaxValue); return a; }
			_xLines = new(); _yLines = new();
			foreach (int line in xLines) _xLines.Add((line, Fresh((long)_ny * _nz)));
			foreach (int line in yLines) _yLines.Add((line, Fresh((long)_nx * _nz)));
		}

		/// <summary>The least owner block code of the occupied voxels on either side of the kept line <paramref name="line"/> (<paramref name="axis"/>
		/// 0: an x line, at <paramref name="along"/> = y; 1: a y line, at x) at layer <paramref name="z"/>, else <see cref="byte.MaxValue"/>.</summary>
		internal byte OwnerAt(int axis, int line, int along, int z) {
			var lines = axis == 0 ? _xLines : _yLines;
			if (lines == null || z < 0 || z >= _nz || along < 0 || along >= (axis == 0 ? _ny : _nx)) return byte.MaxValue;
			foreach (var (at, owners) in lines) {
				if (at != line) continue;
				long i = (long)z * (axis == 0 ? _ny : _nx) + along;
				int code = owners[i >> 1] >> (int)(i & 1) * 4 & 0xF;
				return code == 0xF ? byte.MaxValue : (byte)code;
			}
			return byte.MaxValue;
		}

		/// <summary>
		/// Marks in <paramref name="target"/> (a grid on the same voxel lattice and layers, its column (0, 0) at this grid's column (<paramref name="i0"/>,
		/// <paramref name="j0"/>)) every voxel occupied here that falls inside it.
		/// </summary>
		internal void CopyOccupiedInto(VoxelGrid target, int i0, int j0, CancellationToken cancellationToken) {
			if (target.Voxel != Voxel || target.Z0 != Z0) throw new ArgumentException("Not the same lattice.", nameof(target));
			for (int slot = 0; slot < _slotBrick.Count; ++slot) {
				if ((slot & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
				int b = _slotBrick[slot];
				int x0 = (b % _bx) << Shift, y0 = (b / _bx % _by) << Shift, z0 = (b / (_bx * _by)) << Shift;
				if (x0 + Side <= i0 || y0 + Side <= j0 || x0 >= i0 + target._nx || y0 >= j0 + target._ny) continue;
				var bits = _occupied[slot];
				for (int w = 0; w < Words; ++w) {
					ulong word = bits[w];
					while (word != 0) {
						int local = w * 64 + BitOperations.TrailingZeroCount(word);
						word &= word - 1;
						target.MarkOccupied(x0 + (local & Mask) - i0, y0 + (local >> Shift & Mask) - j0, z0 + (local >> (2 * Shift)));
					}
				}
			}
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
				if (_flooded) {
					if (_groundBrick[b] && BurialLayers > 0) Put(ref _groundSamples, x, y, z);
					return;
				}
				slot = Allocate(b);
			}
			(_samples[slot] ??= new ulong[Words])[Local(x, y, z) >> 6] |= 1UL << (Local(x, y, z) & 63);
		}

		internal bool HasSample(int x, int y, int z) {
			if (!Inside(x, y, z)) return false;
			int b = Brick(x >> Shift, y >> Shift, z >> Shift), slot = _slot[b];
			if (slot < 0) return _groundSamples != null && _groundSamples.TryGetValue(b, out var words) && Get(words, Local(x, y, z));
			return _samples[slot] is ulong[] bits && Get(bits, Local(x, y, z));
		}

		/// <summary>
		/// Sets the solid of the seam bands (ADR 0063), per real column (x fastest, <paramref name="columnsX"/> a row):
		/// -1 this grid's own; 0 the occupied voxels alone (enclosed air there is air, and the samples' exterior test is "not occupied"); k &gt; 0
		/// the solid of <paramref name="strips"/>[k - 1], a grid of the strip along a shared edge that both neighbours flood alike, its column
		/// (0, 0) at this grid's column (I0, J0).
		/// </summary>
		internal void UseBandSolids(sbyte[] columns, int columnsX, List<(VoxelGrid Grid, int I0, int J0)> strips) {
			_band = new sbyte[_nx * _ny];
			Array.Fill(_band, (sbyte)-1);
			_bandBrick = new bool[_bx * _by];
			for (int i = 0; i < columns.Length; ++i) {
				if (columns[i] < 0) continue;
				int x = i % columnsX, y = i / columnsX;
				_band[y * _nx + x] = columns[i];
				_bandBrick[(y >> Shift) * _bx + (x >> Shift)] = true;
			}
			_strips = strips;
		}

		private int BandOf(int x, int y) => _band == null ? -1 : _band[y * _nx + x];

		/// <summary>Exterior air after <see cref="Flood"/>. Outside the grid's columns or above it is exterior; below it is ground.</summary>
		internal bool IsExterior(int x, int y, int z) {
			if (z < 0) return false;
			if (x < 0 || y < 0 || x >= _nx || y >= _ny || z >= _nz) return true;
			int band = BandOf(x, y);
			if (band == 0) return !IsGround(x, y, z) && !IsOccupied(x, y, z);
			if (band > 0) { var (strip, i0, j0) = _strips[band - 1]; return strip.IsExterior(x - i0, y - j0, z); }
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) return !_groundBrick[b] && _airExterior[b];
			return Get(_exterior[slot], Local(x, y, z));
		}

		/// <summary>The structure solid: inside the grid, not ground and not exterior (occupied, or air the flood did not reach).</summary>
		internal bool IsSolid(int x, int y, int z) {
			if (!Inside(x, y, z)) return false;
			int band = BandOf(x, y);
			if (band == 0) return !IsGround(x, y, z) && IsOccupied(x, y, z);
			if (band > 0) { var (strip, i0, j0) = _strips[band - 1]; return strip.IsSolid(x - i0, y - j0, z); }
			int b = Brick(x >> Shift, y >> Shift, z >> Shift);
			int slot = _slot[b];
			if (slot < 0) return !_groundBrick[b] && !_airExterior[b];
			int local = Local(x, y, z);
			return !Get(_exterior[slot], local) && !IsGround(x, y, z);
		}

		/// <summary>
		/// Whether brick (<paramref name="bx"/>, <paramref name="by"/>, <paramref name="bz"/>) holds no structure solid at all: a uniform ground
		/// brick or a uniform air brick the flood reached (ADR 0063: a shadow ray crosses such a brick whole). Outside the grid it holds none.
		/// </summary>
		internal bool BrickHoldsNoSolid(int bx, int by, int bz) {
			if (bx < 0 || by < 0 || bz < 0 || bx >= _bx || by >= _by || bz >= _bz) return true;
			if (_bandBrick != null && _bandBrick[by * _bx + bx]) return false;
			int b = Brick(bx, by, bz);
			return _slot[b] < 0 && (_groundBrick[b] || _airExterior[b]);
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
			// A waiting voxel is its brick's slot and its place in the brick in one int; past 2^19 mixed bricks (only without budgets, ADR 0091) the place
			// has an array of its own.
			var stack = new int[4096];
			var places = slots > PackedSlots ? new ushort[4096] : null;
			int top = 0;
			var queue = new Queue<int>();
			void Push(int slot, int local) {
				if (top == stack.Length) {
					// A memory stop line: each air voxel is pushed at most once, but the stack may hold many at a time.
					if (top >= _maxFloodStack) throw new StructureLimitException($"more than {_maxFloodStack} voxels waiting in the exterior flood");
					int length = (int)Math.Min(stack.Length * 2L, _maxFloodStack);
					_holding?.Invoke(slots, length);
					Array.Resize(ref stack, length);
					if (places != null) Array.Resize(ref places, length);
				}
				if (places == null) stack[top++] = slot << (3 * Shift) | local;
				else { places[top] = (ushort)local; stack[top++] = slot; }
				if (top > PeakFloodStack) PeakFloodStack = top;
			}
			// Marks a mixed brick's voxel exterior when it is air and not yet reached.
			void Reach(int slot, int local) {
				var ext = _exterior[slot];
				if (Get(ext, local)) return;
				int x = ox[slot] + (local & Mask), y = oy[slot] + (local >> Shift & Mask), z = oz[slot] + (local >> (2 * Shift));
				if (Get(_occupied[slot], local) || IsGround(x, y, z)) return;
				Set(ext, local);
				Push(slot, local);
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
					int slot = places == null ? item >> (3 * Shift) : item, local = places == null ? item & (Side * Side * Side - 1) : places[top];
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
							if (lx == 0 || ly == 0 || lz == 0 || lx == Mask || ly == Mask) Push(nslot, local);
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
				int bz = b / (_bx * _by), by = b / _bx % _by, bx = b % _bx;
				if (!solid && _bandBrick != null && _bandBrick[by * _bx + bx]) solid = slot >= 0 || BandStripSolid(bx, by, bz);
				solid |= _buried != null && _buried.ContainsKey(b);
				if (!solid) continue;
				for (int dz = 0; dz < 2; ++dz)
					for (int dy = 0; dy < 2; ++dy)
						for (int dx = 0; dx < 2; ++dx)
							if (bx + dx < _bx && by + dy < _by && bz + dz < _bz) candidate[Brick(bx + dx, by + dy, bz + dz)] = true;
			}
			for (int b = 0; b < _slot.Length; ++b)
				if (candidate[b]) yield return (b % _bx, b / _bx % _by, b / (_bx * _by));
		}

		/// <summary>Whether a strip mapped onto brick (bx, by, bz)'s band columns may hold solid there (brick by brick: at least, never less).</summary>
		private bool BandStripSolid(int bx, int by, int bz) {
			int x0 = bx << Shift, y0 = by << Shift, z0 = bz << Shift;
			for (int k = 0; k < _strips.Count; ++k) {
				var (strip, i0, j0) = _strips[k];
				if (strip.AnySolid(x0 - i0, y0 - j0, z0, x0 - i0 + Mask, y0 - j0 + Mask, z0 + Mask)) return true;
			}
			return false;
		}

		/// <summary>Whether any brick overlapping voxels [x0, x1] x [y0, y1] x [z0, z1] may hold a solid voxel.</summary>
		private bool AnySolid(int x0, int y0, int z0, int x1, int y1, int z1) {
			int bx0 = Math.Max(0, x0 >> Shift), by0 = Math.Max(0, y0 >> Shift), bz0 = Math.Max(0, z0 >> Shift);
			int bx1 = Math.Min(_bx - 1, x1 >> Shift), by1 = Math.Min(_by - 1, y1 >> Shift), bz1 = Math.Min(_bz - 1, z1 >> Shift);
			if (x1 < 0 || y1 < 0 || z1 < 0) return false;
			for (int bz = bz0; bz <= bz1; ++bz)
				for (int by = by0; by <= by1; ++by)
					for (int bx = bx0; bx <= bx1; ++bx) {
						int b = Brick(bx, by, bz), slot = _slot[b];
						if (slot >= 0 ? HasSolid(slot) : !_groundBrick[b] && !_airExterior[b]) return true;
					}
			return false;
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
