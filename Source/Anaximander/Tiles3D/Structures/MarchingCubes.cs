using System;
using System.Collections.Generic;
using System.Threading;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// The surface of a binary voxel solid by marching cubes (ADR 0060), with tables generated here rather than copied. On each cube face the
	/// surface cuts off every maximal run of inside corners, so an ambiguous face (two diagonal inside corners) separates them; the rule depends
	/// only on the face's own corners, so the two cubes sharing a face always agree and the surface is closed. Each face segment runs with the
	/// inside on its left seen from outside the cube; the segments of a cube chain into loops, and each loop is fanned into triangles wound
	/// counter-clockwise seen from outside the solid. A vertex is the midpoint of its cube edge (the field is 0 or 1).
	/// </summary>
	internal static class MarchingCubes {
		/// <summary>The 12 cube edges: the lower corner (bit 0 x, bit 1 y, bit 2 z) and the axis.</summary>
		internal static readonly (int Corner, int Axis)[] Edges;
		/// <summary>Per corner configuration (bit c set = corner c inside), the edges of its triangles, three per triangle.</summary>
		internal static readonly int[][] Table;

		static MarchingCubes() {
			var edges = new List<(int, int)>();
			var index = new int[8, 3];
			for (int axis = 0; axis < 3; ++axis)
				for (int corner = 0; corner < 8; ++corner)
					if ((corner >> axis & 1) == 0) { index[corner, axis] = edges.Count; edges.Add((corner, axis)); }
			Edges = edges.ToArray();
			int EdgeBetween(int p, int q) {
				int diff = p ^ q, axis = diff == 1 ? 0 : diff == 2 ? 1 : 2;
				return index[Math.Min(p, q), axis];
			}
			Table = new int[256][];
			for (int config = 0; config < 256; ++config) {
				var next = new int[12];
				Array.Fill(next, -1);
				for (int axis = 0; axis < 3; ++axis)
					for (int side = 0; side < 2; ++side) {
						int b = (axis + 1) % 3, c = (axis + 2) % 3;
						// Counter-clockwise seen from outside the cube: (b, c) = (0,0),(1,0),(1,1),(0,1) about +axis, the reverse about -axis.
						var square = side == 1 ? new[] { (0, 0), (1, 0), (1, 1), (0, 1) } : new[] { (0, 0), (0, 1), (1, 1), (1, 0) };
						var cycle = new int[4];
						var inside = new bool[4];
						for (int k = 0; k < 4; ++k) {
							cycle[k] = side << axis | square[k].Item1 << b | square[k].Item2 << c;
							inside[k] = (config >> cycle[k] & 1) != 0;
						}
						if (inside[0] == inside[1] && inside[1] == inside[2] && inside[2] == inside[3]) continue;
						// Each maximal run of inside corners: from the edge leaving its last corner to the edge entering its first.
						for (int first = 0; first < 4; ++first) {
							if (!inside[first] || inside[(first + 3) % 4]) continue;
							int last = first;
							while (inside[(last + 1) % 4]) last = (last + 1) % 4;
							int from = EdgeBetween(cycle[last], cycle[(last + 1) % 4]), to = EdgeBetween(cycle[(first + 3) % 4], cycle[first]);
							if (next[from] != -1) throw new InvalidOperationException("Marching cubes table construction failed.");
							next[from] = to;
						}
					}
				var triangles = new List<int>();
				var done = new bool[12];
				for (int start = 0; start < 12; ++start) {
					if (next[start] < 0 || done[start]) continue;
					var loop = new List<int>();
					for (int e = start; !done[e]; e = next[e]) {
						if (next[e] < 0) throw new InvalidOperationException("Marching cubes table construction failed.");
						done[e] = true;
						loop.Add(e);
					}
					// The chained loop runs clockwise seen from outside the solid: reverse it in the fan.
					for (int i = 1; i + 1 < loop.Count; ++i) { triangles.Add(loop[0]); triangles.Add(loop[i + 1]); triangles.Add(loop[i]); }
				}
				Table[config] = triangles.ToArray();
			}
		}

		/// <summary>
		/// The surface of <paramref name="grid"/>'s structure solid restricted to columns [x0, x1) x [y0, y1): positions (x, y, z in the grid's
		/// frame, three per vertex) and triangle indices. Throws <see cref="StructureLimitException"/> past <paramref name="maxTriangles"/>.
		/// </summary>
		internal static (List<double> Positions, List<int> Indices) Extract(VoxelGrid grid, int x0, int y0, int x1, int y1, int maxTriangles,
				CancellationToken cancellationToken) =>
			Extract(grid, (i, j) => i >= x0 && i < x1 && j >= y0 && j < y1, maxTriangles, cancellationToken);

		/// <summary>As the rectangle overload, restricted to the columns (i, j) where <paramref name="column"/> holds (ADR 0063: a region's square,
		/// its void margins and the bands it shares with its neighbours); a voxel of any other column is air, so the surface closes there. When
		/// <paramref name="cube"/> is given, only the cubes whose highest corner's column it holds are meshed.</summary>
		internal static (List<double> Positions, List<int> Indices) Extract(VoxelGrid grid, Func<int, int, bool> column, int maxTriangles,
				CancellationToken cancellationToken, Func<int, int, bool> cube = null) {
			var drawn = new bool[grid.SizeX * grid.SizeY];
			var meshed = cube == null ? null : new bool[grid.SizeX * grid.SizeY];
			for (int j = 0; j < grid.SizeY; ++j)
				for (int i = 0; i < grid.SizeX; ++i) {
					drawn[j * grid.SizeX + i] = column(i, j);
					if (meshed != null) meshed[j * grid.SizeX + i] = cube(i, j);
				}
			int side = VoxelGrid.BrickSide, span = side + 1;
			var positions = new List<double>();
			var indices = new List<int>();
			var vertices = new Dictionary<long, int>(Decimator.MixedKey.Instance);
			var solid = new bool[span * span * span];
			long nx = grid.SizeX, ny = grid.SizeY;
			double v = grid.Voxel;
			int Vertex(int gx, int gy, int gz, int axis) {
				long key = ((gz * ny + gy) * nx + gx) * 3 + axis;
				if (vertices.TryGetValue(key, out int found)) return found;
				int id = positions.Count / 3;
				positions.Add(grid.OriginX + (gx + 0.5 + (axis == 0 ? 0.5 : 0)) * v);
				positions.Add(grid.OriginY + (gy + 0.5 + (axis == 1 ? 0.5 : 0)) * v);
				positions.Add(grid.Z0 + (gz + 0.5 + (axis == 2 ? 0.5 : 0)) * v);
				vertices.Add(key, id);
				return id;
			}
			foreach (var (bx, by, bz) in grid.SurfaceBricks(cancellationToken)) {
				cancellationToken.ThrowIfCancellationRequested();
				// Voxels from one before the brick to its last: the corners of the cubes whose highest corner is in the brick.
				int ox = bx * side - 1, oy = by * side - 1, oz = bz * side - 1;
				int count = 0;
				for (int k = 0; k < span; ++k)
					for (int j = 0; j < span; ++j)
						for (int i = 0; i < span; ++i) {
							int gx = ox + i, gy = oy + j, gz = oz + k;
							bool s = gx >= 0 && gx < grid.SizeX && gy >= 0 && gy < grid.SizeY && drawn[gy * grid.SizeX + gx] && grid.IsMeshed(gx, gy, gz);
							solid[i + span * (j + span * k)] = s;
							if (s) ++count;
						}
				if (count == 0 || count == solid.Length) continue;
				for (int k = 0; k < side; ++k)
					for (int j = 0; j < side; ++j)
						for (int i = 0; i < side; ++i) {
							if (meshed != null && !meshed[(oy + j + 1) * grid.SizeX + ox + i + 1]) continue;
							int config = 0;
							for (int corner = 0; corner < 8; ++corner)
								if (solid[i + (corner & 1) + span * (j + (corner >> 1 & 1) + span * (k + (corner >> 2 & 1)))]) config |= 1 << corner;
							var table = Table[config];
							if (table.Length == 0) continue;
							if (indices.Count / 3 + table.Length / 3 > maxTriangles)
								throw new StructureLimitException($"more than {maxTriangles} surface triangles before decimation");
							foreach (int e in table) {
								var (corner, axis) = Edges[e];
								indices.Add(Vertex(ox + i + (corner & 1), oy + j + (corner >> 1 & 1), oz + k + (corner >> 2 & 1), axis));
							}
						}
			}
			return (positions, indices);
		}
	}
}
