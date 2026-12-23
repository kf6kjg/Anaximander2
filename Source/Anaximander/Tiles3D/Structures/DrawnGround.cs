using System;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// The ground a region tile shows, for what lies close to it (ADR 0097): over the region's square and its member neighbours', the terrain's blended height
	/// (the height field the tile's mesh is made from, and the bake's own ground) and the mesh itself, which leaves samples out and may pass up to
	/// <see cref="TileMesh.BaseMaxError"/> over or under that height. Metres east and north in the region's frame; the void has no ground. Two neighbours
	/// that know each other's terrain get the same answer at the same place. A block's mesh is made when it is first asked for; one thread at a time.
	/// </summary>
	internal sealed class DrawnGround {
		private readonly Func<double, double, double> _own;
		private readonly double _water;
		private readonly int _neighbours;
		private readonly Neighbourhood _hood;
		private readonly MeshSurface[] _meshes = new MeshSurface[9];

		/// <param name="own">The region's terrain height at a point of its square, metres in [0, 255].</param>
		/// <param name="neighbours">The region's neighbour mask (<see cref="StructureBake.NeighbourBit"/>).</param>
		/// <param name="hood">The adjacent regions' terrains; null, or a member whose terrain is not known: the region's own at its nearest edge, as the bake takes it.</param>
		internal DrawnGround(Func<double, double, double> own, double water, int neighbours, Neighbourhood hood) {
			_own = own ?? throw new ArgumentNullException(nameof(own));
			_water = water; _neighbours = neighbours; _hood = hood;
		}

		/// <summary>Whether there is ground at a point: over the region's square or a member region's.</summary>
		internal bool Has(double x, double y) {
			int bx = Neighbourhood.BlockOf(x), by = Neighbourhood.BlockOf(y);
			return bx == 1 && by == 1 || (_neighbours & StructureBake.NeighbourBit(bx - 1, by - 1)) != 0;
		}

		/// <summary>The terrain's blended height at a point that <see cref="Has"/> ground.</summary>
		internal double Height(double x, double y) => Height(Neighbourhood.BlockOf(x), Neighbourhood.BlockOf(y), x, y);
		private double Height(int bx, int by, double x, double y) {
			double height = (bx != 1 || by != 1) && _hood?.GroundOf(bx, by) is { } owned ? owned.Height(x, y) : _own(Math.Clamp(x, 0, 255), Math.Clamp(y, 0, 255));
			return double.IsFinite(height) ? height : 0;
		}

		/// <summary>The higher of the terrain and the mesh drawn for it at a point that <see cref="Has"/> ground, with the terrain and the water height there.</summary>
		internal double Drawn(double x, double y, out double terrain, out double water) {
			int bx = Neighbourhood.BlockOf(x), by = Neighbourhood.BlockOf(y), code = Neighbourhood.Code(bx, by);
			double east = (bx - 1) * 256d, north = (by - 1) * 256d;
			water = (bx != 1 || by != 1) && _hood?.GroundOf(bx, by) is { } owned ? owned.Water : _water;
			terrain = Height(bx, by, x, y);
			var mesh = _meshes[code] ??= new MeshSurface((sx, sy) => Height(bx, by, east + sx, north + sy));
			return Math.Max(terrain, mesh.At(x - east, y - north));
		}

		/// <summary>
		/// The surface of a region tile's simplified terrain mesh (<see cref="TileMesh.ForRegion"/>) as heights at every whole metre and at every square's middle.
		/// The mesh's edges run along the grid's lines and the squares' diagonals, so between those points it is linear and nothing is lost.
		/// </summary>
		private sealed class MeshSurface {
			private const int Size = TileMesh.GridSize;
			private readonly float[] _corner = new float[Size * Size], _middle = new float[(Size - 1) * (Size - 1)];

			internal MeshSurface(Func<int, int, double> height) {
				var heights = new double[Size * Size];
				for (int y = 0; y < Size; ++y)
					for (int x = 0; x < Size; ++x) heights[y * Size + x] = height(Math.Min(x, 255), Math.Min(y, 255));
				foreach (var (a, b, c) in Rtin.Triangulate(heights, Size, TileMesh.BaseMaxError)) {
					// In half metres, so that a square's middle is a whole number too, at odd coordinates.
					int ax = a % Size * 2, ay = a / Size * 2, bx = b % Size * 2, by = b / Size * 2, cx = c % Size * 2, cy = c / Size * 2;
					long area = (long)(bx - ax) * (cy - ay) - (long)(by - ay) * (cx - ax);
					for (int y = Math.Min(ay, Math.Min(by, cy)); y <= Math.Max(ay, Math.Max(by, cy)); ++y)
						for (int x = Math.Min(ax, Math.Min(bx, cx)); x <= Math.Max(ax, Math.Max(bx, cx)); ++x) {
							if (((x ^ y) & 1) != 0) continue;
							long wb = (long)(x - ax) * (cy - ay) - (long)(y - ay) * (cx - ax), wc = (long)(bx - ax) * (y - ay) - (long)(by - ay) * (x - ax);
							if (wb < 0 || wc < 0 || wb + wc > area) continue;
							double z = heights[a] + (double)wb / area * (heights[b] - heights[a]) + (double)wc / area * (heights[c] - heights[a]);
							if ((x & 1) == 0) _corner[y / 2 * Size + x / 2] = (float)z;
							else _middle[y / 2 * (Size - 1) + x / 2] = (float)z;
						}
				}
			}

			/// <summary>The height at a point of the region's own square, metres in [0, 256].</summary>
			internal double At(double x, double y) {
				int ix = Math.Clamp((int)Math.Floor(x), 0, Size - 2), iy = Math.Clamp((int)Math.Floor(y), 0, Size - 2);
				double fx = Math.Clamp(x - ix, 0, 1), fy = Math.Clamp(y - iy, 0, 1);
				int corner = iy * Size + ix;
				double sw = _corner[corner], se = _corner[corner + 1], nw = _corner[corner + Size], ne = _corner[corner + Size + 1], middle = _middle[iy * (Size - 1) + ix];
				// The quarter of the square the point lies in, from its side to the middle.
				static double Quarter(double from, double to, double middle, double along, double inward) => from + (to - from) * along + (2 * middle - from - to) * inward;
				if (fy <= fx) return fy <= 1 - fx ? Quarter(sw, se, middle, fx, fy) : Quarter(se, ne, middle, fy, 1 - fx);
				return fy <= 1 - fx ? Quarter(sw, nw, middle, fy, fx) : Quarter(nw, ne, middle, fx, 1 - fy);
			}
		}
	}
}
