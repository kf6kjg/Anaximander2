using System;
using System.Collections.Generic;
using System.Threading;
using Anaximander.Eep;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// The cut of a region's marching-cubes surface at the region square's edges (ADR 0063): a triangle that reaches a block the
	/// region does not draw (a neighbour's) is cut along the lines x = 0, x = 256, y = 0 and y = 256, and only its pieces in drawn blocks are
	/// kept. A cut point is computed from its edge's endpoints taken in a fixed order and lies exactly on its line, so two triangles sharing an
	/// edge get the same point, and two neighbours cutting the same cube get the same rim. A triangle lying in an edge's plane goes to the
	/// region that owns it.
	/// </summary>
	internal static class EdgeCut {
		/// <summary>
		/// The triangles of <paramref name="indices"/> cut at the edges, three indices per triangle; new vertices are appended to
		/// <paramref name="positions"/> (one per distinct point, shared with any existing vertex there). Throws
		/// <see cref="StructureLimitException"/> past <paramref name="maxTriangles"/>.
		/// </summary>
		/// <param name="drawn">Whether the block holding a point (metres east and north) is drawn.</param>
		/// <param name="planeOwner">For a triangle lying in an edge's plane (axis 0: x constant, 1: y constant), the block code
		/// (<see cref="Neighbourhood.Code"/>) of the region that owns it, or -1 when unknown; null: none known.</param>
		internal static List<int> Cut(List<double> positions, List<int> indices, Func<double, double, bool> drawn, int maxTriangles, CancellationToken cancellationToken,
				Func<Vec3, Vec3, Vec3, int, int> planeOwner = null) {
			var result = new List<int>(indices.Count);
			Dictionary<(double, double, double), int> onLine = null;
			int VertexAt(Vec3 p) {
				if (onLine == null) {
					// Existing vertices on a line, so a cut point there reuses them.
					onLine = new Dictionary<(double, double, double), int>();
					for (int i = 0; i < positions.Count / 3; ++i) {
						double x = positions[3 * i], y = positions[3 * i + 1];
						if (x == 0 || x == 256 || y == 0 || y == 256) onLine.TryAdd((x, y, positions[3 * i + 2]), i);
					}
				}
				var key = (p.X, p.Y, p.Z);
				if (onLine.TryGetValue(key, out int id)) return id;
				id = positions.Count / 3;
				positions.Add(p.X); positions.Add(p.Y); positions.Add(p.Z);
				onLine.Add(key, id);
				return id;
			}
			// A kept convex piece, fanned from its first corner (degenerate fans dropped).
			void Emit(List<(Vec3 P, int Id)> part) {
				int first = part[0].Id >= 0 ? part[0].Id : VertexAt(part[0].P);
				for (int k = 1; k + 1 < part.Count; ++k) {
					var (q1, i1) = part[k];
					var (q2, i2) = part[k + 1];
					var e1 = q1 - part[0].P; var e2 = q2 - part[0].P;
					var cross = new Vec3(e1.Y * e2.Z - e1.Z * e2.Y, e1.Z * e2.X - e1.X * e2.Z, e1.X * e2.Y - e1.Y * e2.X);
					if (!(cross.Dot(cross) > 1e-24)) continue;
					int v1 = i1 >= 0 ? i1 : VertexAt(q1), v2 = i2 >= 0 ? i2 : VertexAt(q2);
					if (first == v1 || v1 == v2 || first == v2) continue;
					result.Add(first); result.Add(v1); result.Add(v2);
				}
			}
			static int Block(double coordinate) => coordinate < 0 ? 0 : coordinate < 256 ? 1 : 2;
			static double Probe(int block) => block == 0 ? -1 : block == 1 ? 128 : 257;
			var polygon = new List<(Vec3 P, int Id)>(8);
			var middle = new List<(Vec3, int)>(8);
			var rest = new List<(Vec3, int)>(8);
			var columns = new List<(Vec3, int)>[3];
			for (int k = 0; k < 3; ++k) columns[k] = new List<(Vec3, int)>(8);
			var piece = new List<(Vec3, int)>[3];
			for (int k = 0; k < 3; ++k) piece[k] = new List<(Vec3, int)>(8);
			for (int t = 0; t < indices.Count; t += 3) {
				if ((t & 0x3FFF) == 0) cancellationToken.ThrowIfCancellationRequested();
				int a = indices[t], b = indices[t + 1], c = indices[t + 2];
				var pa = Point(positions, a); var pb = Point(positions, b); var pc = Point(positions, c);
				polygon.Clear();
				polygon.Add((pa, a)); polygon.Add((pb, b)); polygon.Add((pc, c));
				// A triangle lying in an edge's plane is on both sides of it: it goes to the region that owns it when that region is one of the two,
				// else to the side east or north of the edge, as the blocks' own rule would. Its pieces along the plane are cut at the other lines.
				int plane = pa.X == pb.X && pb.X == pc.X && (pa.X == 0 || pa.X == 256) ? 0 : pa.Y == pb.Y && pb.Y == pc.Y && (pa.Y == 0 || pa.Y == 256) ? 1 : -1;
				if (plane >= 0) {
					int low = (plane == 0 ? pa.X : pa.Y) == 0 ? 0 : 1;
					int owner = planeOwner?.Invoke(pa, pb, pc, plane) ?? -1;
					int other = 1 - plane;
					Split(polygon, other, 0, piece[0], middle);
					Split(middle, other, 256, piece[1], piece[2]);
					for (int k = 0; k < 3; ++k) {
						if (piece[k].Count < 3) continue;
						int across = owner == (plane == 0 ? Neighbourhood.Code(low, k) : Neighbourhood.Code(k, low)) ? low : low + 1;
						if (plane == 0 ? drawn(Probe(across), Probe(k)) : drawn(Probe(k), Probe(across))) Emit(piece[k]);
					}
				}
				else {
					// Whole when every block the triangle's corners span (across and along) is drawn; dropped when it lies in one block not drawn.
					int xs = 1 << Block(pa.X) | 1 << Block(pb.X) | 1 << Block(pc.X), ys = 1 << Block(pa.Y) | 1 << Block(pb.Y) | 1 << Block(pc.Y);
					bool all = true;
					for (int bx = 0; bx < 3; ++bx)
						for (int by = 0; by < 3; ++by)
							if ((xs >> bx & 1) != 0 && (ys >> by & 1) != 0 && !drawn(Probe(bx), Probe(by))) all = false;
					if (all) { result.Add(a); result.Add(b); result.Add(c); }
					else if ((xs & (xs - 1)) != 0 || (ys & (ys - 1)) != 0) {
						// Three slabs across x, then each into three along y.
						Split(polygon, 0, 0, columns[0], rest);
						Split(rest, 0, 256, columns[1], columns[2]);
						for (int sx = 0; sx < 3; ++sx) {
							if (columns[sx].Count < 3) continue;
							Split(columns[sx], 1, 0, piece[0], middle);
							Split(middle, 1, 256, piece[1], piece[2]);
							for (int sy = 0; sy < 3; ++sy) {
								var part = piece[sy];
								if (part.Count < 3) continue;
								Vec3 centre = default;
								foreach (var (p, _) in part) centre += p;
								centre *= 1d / part.Count;
								if (drawn(centre.X, centre.Y)) Emit(part);
							}
						}
					}
				}
				if (result.Count / 3 > maxTriangles) throw new StructureLimitException($"more than {maxTriangles} surface triangles before decimation");
			}
			return result;
		}

		private static Vec3 Point(List<double> positions, int index) => new(positions[3 * index], positions[3 * index + 1], positions[3 * index + 2]);

		private static double Coordinate(Vec3 p, int axis) => axis == 0 ? p.X : p.Y;

		/// <summary>Splits a convex polygon at the line where coordinate <paramref name="axis"/> is <paramref name="value"/>: the part at or below it, and
		/// the part at or above it (a corner on the line is in both).</summary>
		private static void Split(List<(Vec3 P, int Id)> polygon, int axis, double value, List<(Vec3, int)> below, List<(Vec3, int)> above) {
			below.Clear(); above.Clear();
			int n = polygon.Count;
			for (int k = 0; k < n; ++k) {
				var (p, id) = polygon[k];
				var q = polygon[(k + 1) % n].P;
				double dp = Coordinate(p, axis) - value, dq = Coordinate(q, axis) - value;
				if (dp <= 0) below.Add((p, id));
				if (dp >= 0) above.Add((p, id));
				if (dp < 0 && dq > 0 || dp > 0 && dq < 0) {
					var cut = Cross(p, q, axis, value);
					below.Add((cut, -1)); above.Add((cut, -1));
				}
			}
		}

		/// <summary>The point where segment pq crosses the line, from its endpoints in a fixed (lexicographic) order, exactly on the line.</summary>
		private static Vec3 Cross(Vec3 p, Vec3 q, int axis, double value) {
			if (q.X < p.X || q.X == p.X && (q.Y < p.Y || q.Y == p.Y && q.Z < p.Z)) (p, q) = (q, p);
			double s = (value - Coordinate(p, axis)) / (Coordinate(q, axis) - Coordinate(p, axis));
			var r = p + (q - p) * s;
			return axis == 0 ? new Vec3(value, r.Y, r.Z) : new Vec3(r.X, value, r.Z);
		}
	}
}
