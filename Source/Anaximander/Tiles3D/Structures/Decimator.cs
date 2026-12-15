using System;
using System.Collections.Generic;
using System.Threading;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// Error-bounded edge-collapse decimation by quadric error metrics (Garland and Heckbert 1997), written for ADR 0060. Each vertex carries the
	/// area-weighted sum of its original triangles' plane quadrics; an open boundary edge adds a heavily weighted plane through it at right angles
	/// to its triangle, so a hole or tile edge keeps its outline. A collapse is taken, cheapest first, only when its mean squared distance to the
	/// accumulated planes is at most T² and its new position is within 2T of every plane of the triangles it moves. Vertices on the tile's
	/// square edges never move, so neighbouring tiles keep their shared seam. A collapse that would break the surface's manifold structure (the
	/// link condition), flip or flatten a triangle, or join two boundary vertices across the surface is refused. There is no triangle target:
	/// the tolerance alone decides how far it goes.
	/// </summary>
	internal static class Decimator {
		private const double BoundaryWeight = 16;

		/// <summary>
		/// Decimates the triangle mesh (<paramref name="positions"/> x, y, z per vertex; <paramref name="indices"/> three per triangle, counter-clockwise
		/// from outside) to tolerance <paramref name="tolerance"/> metres. Vertices with x or y within 1e-6 of 0 or <paramref name="size"/> are locked.
		/// Returns the compacted mesh in the original vertex and triangle order; <paramref name="origins"/>, when given, receives each kept vertex's
		/// input index.
		/// </summary>
		internal static (double[] Positions, int[] Indices) Decimate(IReadOnlyList<double> positions, IReadOnlyList<int> indices, double tolerance, double size,
				CancellationToken cancellationToken, List<int> origins = null) {
			int n = positions.Count / 3, m = indices.Count / 3;
			var p = new double[n * 3];
			for (int i = 0; i < p.Length; ++i) p[i] = positions[i];
			var tri = new int[m * 3];
			for (int i = 0; i < tri.Length; ++i) tri[i] = indices[i];
			var alive = new bool[m];
			var q = new double[n * 10];
			var weight = new double[n];
			var locked = new bool[n];
			var boundary = new bool[n];
			var removed = new bool[n];
			var version = new int[n];
			// Corner lists: the triangles around each vertex, as a linked list of corners (3 per triangle).
			var first = new int[n];
			var next = new int[m * 3];
			Array.Fill(first, -1);
			const double edge = 1e-6;
			for (int v = 0; v < n; ++v) {
				double x = p[3 * v], y = p[3 * v + 1];
				locked[v] = Math.Abs(x) <= edge || Math.Abs(y) <= edge || Math.Abs(x - size) <= edge || Math.Abs(y - size) <= edge;
			}
			var edgeUse = new Dictionary<long, int>(MixedKey.Instance);
			long Key(int a, int b) => a < b ? (long)a << 32 | (uint)b : (long)b << 32 | (uint)a;
			for (int t = 0; t < m; ++t) {
				if ((t & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
				int a = tri[3 * t], b = tri[3 * t + 1], c = tri[3 * t + 2];
				if (a == b || b == c || a == c) continue;
				alive[t] = true;
				for (int k = 0; k < 3; ++k) { int corner = 3 * t + k; next[corner] = first[tri[corner]]; first[tri[corner]] = corner; }
				if (!Plane(p, a, b, c, out double nx, out double ny, out double nz, out double d, out double area)) continue;
				foreach (int v in (ReadOnlySpan<int>)[a, b, c]) { AddPlane(q, v, nx, ny, nz, d, area); weight[v] += area; }
				foreach (var (u, w) in (ReadOnlySpan<(int, int)>)[(a, b), (b, c), (c, a)]) {
					long key = Key(u, w);
					edgeUse[key] = edgeUse.TryGetValue(key, out int used) ? used + 1 : 1;
				}
			}
			// Boundary planes: through each edge used once, at right angles to its triangle.
			for (int t = 0; t < m; ++t) {
				if (!alive[t]) continue;
				int a = tri[3 * t], b = tri[3 * t + 1], c = tri[3 * t + 2];
				if (!Plane(p, a, b, c, out double nx, out double ny, out double nz, out _, out _)) continue;
				foreach (var (u, w) in (ReadOnlySpan<(int, int)>)[(a, b), (b, c), (c, a)]) {
					if (edgeUse[Key(u, w)] != 1) continue;
					boundary[u] = boundary[w] = true;
					double ex = p[3 * w] - p[3 * u], ey = p[3 * w + 1] - p[3 * u + 1], ez = p[3 * w + 2] - p[3 * u + 2];
					double length2 = ex * ex + ey * ey + ez * ez;
					double mx = ey * nz - ez * ny, my = ez * nx - ex * nz, mz = ex * ny - ey * nx;
					double ml = Math.Sqrt(mx * mx + my * my + mz * mz);
					if (!(ml > 1e-12)) continue;
					mx /= ml; my /= ml; mz /= ml;
					double md = -(mx * p[3 * u] + my * p[3 * u + 1] + mz * p[3 * u + 2]);
					AddPlane(q, u, mx, my, mz, md, BoundaryWeight * length2);
					AddPlane(q, w, mx, my, mz, md, BoundaryWeight * length2);
				}
			}
			edgeUse = null;

			double limit = tolerance * tolerance;
			// Cheapest first; among equal costs (a flat region is all zero) the shortest edge first, so a flat region coarsens evenly instead of
			// fanning into one vertex. The heap's own order is deterministic for the same sequence of operations.
			// An entry holds only the edge and both versions: while the versions stand, its position is recomputed exactly at the pop.
			var heap = new PriorityQueue<(int A, int B, int VA, int VB), (double Cost, double Length)>();
			var scratch = new double[10];
			var neighbours = new List<int>();
			var mark = new int[n];
			var markStamp = new int[n];
			int stamp = 0;
			int MarkOf(int v) => markStamp[v] == stamp ? mark[v] : 0;
			void SetMark(int v, int value) { markStamp[v] = stamp; mark[v] = value; }

			void Neighbours(int v, List<int> into) {
				into.Clear();
				++stamp;
				for (int corner = first[v]; corner >= 0; corner = next[corner]) {
					int t = corner / 3;
					if (!alive[t]) continue;
					for (int k = 0; k < 3; ++k) { int w = tri[3 * t + k]; if (w != v && MarkOf(w) == 0) { SetMark(w, 1); into.Add(w); } }
				}
			}

			void Consider(int a, int b) {
				if (!Best(a, b, out double normalized, out _, out _, out _)) return;
				double ex = p[3 * b] - p[3 * a], ey = p[3 * b + 1] - p[3 * a + 1], ez = p[3 * b + 2] - p[3 * a + 2];
				heap.Enqueue((a, b, version[a], version[b]), (normalized, ex * ex + ey * ey + ez * ez));
			}

			// The collapse position of edge ab and its area-normalized cost; false when it is not allowed or over the tolerance.
			bool Best(int a, int b, out double normalized, out double bx, out double by, out double bz) {
				normalized = 0; bx = by = bz = 0;
				if (locked[a] && locked[b]) return false;
				for (int k = 0; k < 10; ++k) scratch[k] = q[10 * a + k] + q[10 * b + k];
				double w = weight[a] + weight[b];
				if (!(w > 0)) return false;
				double bestCost = double.PositiveInfinity, cx = 0, cy = 0, cz = 0;
				void Try(double x, double y, double z) {
					double cost = Evaluate(scratch, x, y, z);
					if (cost < bestCost) { bestCost = cost; cx = x; cy = y; cz = z; }
				}
				if (locked[a]) Try(p[3 * a], p[3 * a + 1], p[3 * a + 2]);
				else if (locked[b]) Try(p[3 * b], p[3 * b + 1], p[3 * b + 2]);
				else {
					if (Optimum(scratch, out double ox, out double oy, out double oz)) {
						// Only inside the edge's box grown by 2T: an optimum far away is a near-singular quadric's artefact.
						double grow = 2 * tolerance;
						bool near = true;
						for (int k = 0; k < 3 && near; ++k) {
							double o = k == 0 ? ox : k == 1 ? oy : oz, lo = Math.Min(p[3 * a + k], p[3 * b + k]) - grow, hi = Math.Max(p[3 * a + k], p[3 * b + k]) + grow;
							near = o >= lo && o <= hi;
						}
						if (near) Try(ox, oy, oz);
					}
					Try(p[3 * a], p[3 * a + 1], p[3 * a + 2]);
					Try(p[3 * b], p[3 * b + 1], p[3 * b + 2]);
					Try((p[3 * a] + p[3 * b]) / 2, (p[3 * a + 1] + p[3 * b + 1]) / 2, (p[3 * a + 2] + p[3 * b + 2]) / 2);
				}
				normalized = Math.Max(0, bestCost) / w;
				bx = cx; by = cy; bz = cz;
				return normalized <= limit;
			}

			for (int v = 0; v < n; ++v) {
				if ((v & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
				Neighbours(v, neighbours);
				foreach (int w in neighbours) if (v < w) Consider(v, w);
			}

			int steps = 0;
			var ring = new List<int>();
			while (heap.TryDequeue(out var e, out _)) {
				if ((++steps & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
				int a = e.A, b = e.B;
				if (removed[a] || removed[b] || version[a] != e.VA || version[b] != e.VB) continue;
				if (!Best(a, b, out _, out double x, out double y, out double z) || !CanCollapse(a, b, x, y, z)) continue;
				// Keep the locked vertex (if any), else the lower index; the other is merged into it.
				int keep = locked[b] ? b : locked[a] ? a : Math.Min(a, b), gone = keep == a ? b : a;
				for (int corner = first[gone]; corner >= 0; corner = next[corner]) {
					int t = corner / 3;
					if (!alive[t]) continue;
					if (tri[3 * t] == keep || tri[3 * t + 1] == keep || tri[3 * t + 2] == keep) alive[t] = false;
					else tri[corner] = keep;
				}
				// The kept vertex's corner list: its own and the merged vertex's live corners, dead ones dropped so lists stay short.
				int head = -1;
				foreach (int from in (ReadOnlySpan<int>)[first[keep], first[gone]])
					for (int corner = from; corner >= 0;) {
						int following = next[corner];
						if (alive[corner / 3]) { next[corner] = head; head = corner; }
						corner = following;
					}
				first[keep] = head;
				first[gone] = -1;
				removed[gone] = true;
				p[3 * keep] = x; p[3 * keep + 1] = y; p[3 * keep + 2] = z;
				for (int k = 0; k < 10; ++k) q[10 * keep + k] += q[10 * gone + k];
				weight[keep] += weight[gone];
				boundary[keep] |= boundary[gone];
				++version[keep];
				Neighbours(keep, ring);
				foreach (int w in ring) Consider(keep, w);
			}

			bool CanCollapse(int a, int b, double x, double y, double z) {
				// The link condition: the vertices adjacent to both are exactly the far corners of the triangles on edge ab.
				++stamp;
				int shared = 0, around = 0;
				for (int corner = first[a]; corner >= 0; corner = next[corner]) {
					int t = corner / 3;
					if (!alive[t]) continue;
					for (int k = 0; k < 3; ++k) { int w = tri[3 * t + k]; if (w != a && MarkOf(w) == 0) { SetMark(w, 1); ++around; } }
				}
				if (MarkOf(b) != 1) return false;
				int common = 0;
				for (int corner = first[b]; corner >= 0; corner = next[corner]) {
					int t = corner / 3;
					if (!alive[t]) continue;
					bool onEdge = tri[3 * t] == a || tri[3 * t + 1] == a || tri[3 * t + 2] == a;
					for (int k = 0; k < 3; ++k) {
						int w = tri[3 * t + k];
						if (w == b || w == a) continue;
						if (onEdge) ++shared;
						int m = MarkOf(w);
						if (m == 0) { SetMark(w, 3); ++around; }
						else if (m == 1) { SetMark(w, 2); ++common; }
					}
				}
				if (shared is < 1 or > 2 || common != shared) return false;
				// A closed piece must keep at least four vertices (a tetrahedron does not collapse to a double triangle).
				if (shared == 2 && around - 1 < 3) return false;
				// Two boundary vertices joined across the surface (not along a boundary edge) would pinch it.
				if (boundary[a] && boundary[b] && shared != 1) return false;
				// A tile edge's vertices and the edges between them are its seam with the neighbour, who has the same ones (ADR 0063):
				// no collapse may join two vertices on one tile edge line that were not joined, or put a moved vertex on a line it was not on.
				int keep = locked[b] ? b : locked[a] ? a : Math.Min(a, b);
				bool Joined(int w) { int m = MarkOf(w); return keep == a ? m is 1 or 2 : m is 2 or 3; }
				// Every moved triangle keeps its facing and some area, and the new point stays near its current plane.
				foreach (int v in (ReadOnlySpan<int>)[a, b])
					for (int corner = first[v]; corner >= 0; corner = next[corner]) {
						int t = corner / 3;
						if (!alive[t]) continue;
						int i0 = tri[3 * t], i1 = tri[3 * t + 1], i2 = tri[3 * t + 2];
						if ((i0 == a || i1 == a || i2 == a) && (i0 == b || i1 == b || i2 == b)) continue;
						if (!Plane(p, i0, i1, i2, out double nx, out double ny, out double nz, out double d, out double area)) return false;
						if (Math.Abs(nx * x + ny * y + nz * z + d) > 2 * tolerance) return false;
						int k = corner - 3 * t;
						double sx = p[3 * i0], sy = p[3 * i0 + 1], sz = p[3 * i0 + 2], tx = p[3 * i1], ty = p[3 * i1 + 1], tz = p[3 * i1 + 2], ux = p[3 * i2], uy = p[3 * i2 + 1], uz = p[3 * i2 + 2];
						if (k == 0) { sx = x; sy = y; sz = z; } else if (k == 1) { tx = x; ty = y; tz = z; } else { ux = x; uy = y; uz = z; }
						double e1x = tx - sx, e1y = ty - sy, e1z = tz - sz, e2x = ux - sx, e2y = uy - sy, e2z = uz - sz;
						double cx = e1y * e2z - e1z * e2y, cy = e1z * e2x - e1x * e2z, cz = e1x * e2y - e1y * e2x;
						double length = Math.Sqrt(cx * cx + cy * cy + cz * cz);
						if (!(length > 1e-10)) return false;
						if ((cx * nx + cy * ny + cz * nz) / length <= 0) return false;
						foreach (int o in (ReadOnlySpan<int>)[i0, i1, i2]) {
							if (o == v || !OnCommonLine(x, y, p[3 * o], p[3 * o + 1])) continue;
							if (!locked[keep] || !Joined(o)) return false;
						}
					}
				return true;
			}

			bool OnCommonLine(double x0, double y0, double x1, double y1) =>
				Math.Abs(x0) <= edge && Math.Abs(x1) <= edge || Math.Abs(x0 - size) <= edge && Math.Abs(x1 - size) <= edge
				|| Math.Abs(y0) <= edge && Math.Abs(y1) <= edge || Math.Abs(y0 - size) <= edge && Math.Abs(y1 - size) <= edge;

			// Compact in the original order.
			var map = new int[n];
			Array.Fill(map, -1);
			var outPositions = new List<double>();
			var outIndices = new List<int>();
			for (int t = 0; t < m; ++t) {
				if (!alive[t]) continue;
				for (int k = 0; k < 3; ++k) {
					int v = tri[3 * t + k];
					if (map[v] < 0) {
						map[v] = outPositions.Count / 3;
						origins?.Add(v);
						outPositions.Add(p[3 * v]); outPositions.Add(p[3 * v + 1]); outPositions.Add(p[3 * v + 2]);
					}
					outIndices.Add(map[v]);
				}
			}
			return (outPositions.ToArray(), outIndices.ToArray());
		}

		/// <summary>A hash for (a &lt;&lt; 32 | b) edge keys: the default long hash (a ^ b) collides for nearby vertex indices.</summary>
		internal sealed class MixedKey : IEqualityComparer<long> {
			internal static readonly MixedKey Instance = new();
			public bool Equals(long x, long y) => x == y;
			public int GetHashCode(long key) => (int)((ulong)key * 0x9E3779B97F4A7C15UL >> 32);
		}

		private static bool Plane(double[] p, int a, int b, int c, out double nx, out double ny, out double nz, out double d, out double area) {
			double e1x = p[3 * b] - p[3 * a], e1y = p[3 * b + 1] - p[3 * a + 1], e1z = p[3 * b + 2] - p[3 * a + 2];
			double e2x = p[3 * c] - p[3 * a], e2y = p[3 * c + 1] - p[3 * a + 1], e2z = p[3 * c + 2] - p[3 * a + 2];
			nx = e1y * e2z - e1z * e2y; ny = e1z * e2x - e1x * e2z; nz = e1x * e2y - e1y * e2x;
			double length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
			area = length / 2;
			if (!(length > 1e-12)) { nx = ny = nz = d = 0; return false; }
			nx /= length; ny /= length; nz /= length;
			d = -(nx * p[3 * a] + ny * p[3 * a + 1] + nz * p[3 * a + 2]);
			return true;
		}

		private static void AddPlane(double[] q, int v, double a, double b, double c, double d, double w) {
			int o = 10 * v;
			q[o] += w * a * a; q[o + 1] += w * a * b; q[o + 2] += w * a * c; q[o + 3] += w * a * d;
			q[o + 4] += w * b * b; q[o + 5] += w * b * c; q[o + 6] += w * b * d;
			q[o + 7] += w * c * c; q[o + 8] += w * c * d; q[o + 9] += w * d * d;
		}

		private static double Evaluate(double[] q, double x, double y, double z) =>
			q[0] * x * x + 2 * q[1] * x * y + 2 * q[2] * x * z + 2 * q[3] * x
			+ q[4] * y * y + 2 * q[5] * y * z + 2 * q[6] * y
			+ q[7] * z * z + 2 * q[8] * z + q[9];

		/// <summary>The point minimizing the quadric, when its 3x3 part is well conditioned.</summary>
		private static bool Optimum(double[] q, out double x, out double y, out double z) {
			double a = q[0], b = q[1], c = q[2], d = q[4], e = q[5], f = q[7];
			double c00 = d * f - e * e, c01 = c * e - b * f, c02 = b * e - c * d;
			double det = a * c00 + b * c01 + c * c02;
			double scale = Math.Abs(a) + Math.Abs(d) + Math.Abs(f);
			x = y = z = 0;
			if (!(scale > 0) || Math.Abs(det) < 1e-9 * scale * scale * scale) return false;
			double c11 = a * f - c * c, c12 = b * c - a * e, c22 = a * d - b * b;
			double rx = -q[3], ry = -q[6], rz = -q[8];
			x = (c00 * rx + c01 * ry + c02 * rz) / det;
			y = (c01 * rx + c11 * ry + c12 * rz) / det;
			z = (c02 * rx + c12 * ry + c22 * rz) / det;
			return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
		}
	}
}
