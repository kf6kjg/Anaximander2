using System;
using System.Collections.Generic;
using System.Threading;
using Anaximander.Eep;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A bounding-volume hierarchy over triangles for the atlas's transfer bake (ADR 0063): every hit of a line segment, and the closest point.
	/// Built deterministically (median split on the longest centroid axis, ties by triangle index; leaves of at most <see cref="LeafSize"/>), so
	/// queries return the same answer for the same input. Immutable after construction.
	/// </summary>
	internal sealed class TriangleBvh {
		internal const int LeafSize = 4;
		/// <summary>
		/// Memory per triangle (bytes) for the stop lines: its vertex copy (72), its index (4), the build's sort scratch (16, released after the
		/// build) and its share of the nodes (bounds 48 and children 8 per node; never more nodes than triangles, about 0.8 per triangle at most
		/// for large counts): 148.
		/// </summary>
		internal const int BytesPerTriangle = 148;
		/// <summary>The bytes the arrays of a hierarchy over <paramref name="count"/> triangles hold at their peak (tests: within the line).</summary>
		internal static long Bytes(int count) => count * (72L + 4 + 16) + (count == 0 ? 0 : Nodes(count) * 56L);

		private readonly double[] _v; // 9 per triangle
		private readonly int[] _order;
		// Per node: bounds (6), then first/count for a leaf or left/right child with count -1.
		private readonly double[] _bounds;
		private readonly (int A, int B)[] _nodes;
		private int _nodeCount;

		internal int Count { get; }
		/// <summary>The hierarchy's nodes (tests: the memory per triangle).</summary>
		internal int NodeCount => _nodeCount;

		/// <param name="vertices">Nine coordinates per triangle (a, b, c; x, y, z each).</param>
		internal TriangleBvh(double[] vertices, CancellationToken cancellationToken) {
			_v = vertices ?? throw new ArgumentNullException(nameof(vertices));
			if (vertices.Length % 9 != 0) throw new ArgumentException("Nine coordinates per triangle.", nameof(vertices));
			Count = vertices.Length / 9;
			_order = new int[Count];
			for (int i = 0; i < Count; ++i) _order[i] = i;
			int nodes = Count == 0 ? 0 : Nodes(Count);
			_bounds = new double[6 * nodes];
			_nodes = new (int, int)[nodes];
			if (Count == 0) return;
			var scratch = new (double Key, int Index)[Count];
			Build(0, Count, scratch, cancellationToken);
		}

		/// <summary>The nodes of a hierarchy over <paramref name="count"/> triangles (the build halves until a leaf holds at most four).</summary>
		internal static int Nodes(int count) => count <= LeafSize ? 1 : 1 + Nodes(count / 2) + Nodes(count - count / 2);

		internal (Vec3 A, Vec3 B, Vec3 C) Triangle(int index) {
			int o = 9 * index;
			return (new Vec3(_v[o], _v[o + 1], _v[o + 2]), new Vec3(_v[o + 3], _v[o + 4], _v[o + 5]), new Vec3(_v[o + 6], _v[o + 7], _v[o + 8]));
		}

		private sealed class KeyOrder : IComparer<(double Key, int Index)> {
			internal static readonly KeyOrder Instance = new();
			public int Compare((double Key, int Index) p, (double Key, int Index) q) => p.Key != q.Key ? p.Key.CompareTo(q.Key) : p.Index.CompareTo(q.Index);
		}

		private int Build(int start, int count, (double Key, int Index)[] scratch, CancellationToken cancellationToken) {
			cancellationToken.ThrowIfCancellationRequested();
			int node = _nodeCount++;
			double minX = double.PositiveInfinity, minY = minX, minZ = minX, maxX = double.NegativeInfinity, maxY = maxX, maxZ = maxX;
			double cminX = minX, cminY = minX, cminZ = minX, cmaxX = maxX, cmaxY = maxX, cmaxZ = maxX;
			for (int i = start; i < start + count; ++i) {
				int o = 9 * _order[i];
				for (int k = 0; k < 9; k += 3) {
					minX = Math.Min(minX, _v[o + k]); maxX = Math.Max(maxX, _v[o + k]);
					minY = Math.Min(minY, _v[o + k + 1]); maxY = Math.Max(maxY, _v[o + k + 1]);
					minZ = Math.Min(minZ, _v[o + k + 2]); maxZ = Math.Max(maxZ, _v[o + k + 2]);
				}
				double cx = (_v[o] + _v[o + 3] + _v[o + 6]) / 3, cy = (_v[o + 1] + _v[o + 4] + _v[o + 7]) / 3, cz = (_v[o + 2] + _v[o + 5] + _v[o + 8]) / 3;
				cminX = Math.Min(cminX, cx); cmaxX = Math.Max(cmaxX, cx); cminY = Math.Min(cminY, cy); cmaxY = Math.Max(cmaxY, cy);
				cminZ = Math.Min(cminZ, cz); cmaxZ = Math.Max(cmaxZ, cz);
			}
			int b = 6 * node;
			_bounds[b] = minX; _bounds[b + 1] = minY; _bounds[b + 2] = minZ; _bounds[b + 3] = maxX; _bounds[b + 4] = maxY; _bounds[b + 5] = maxZ;
			if (count <= LeafSize) { _nodes[node] = (start, count); return node; }
			double ex = cmaxX - cminX, ey = cmaxY - cminY, ez = cmaxZ - cminZ;
			int axis = ex >= ey && ex >= ez ? 0 : ey >= ez ? 1 : 2;
			// Sort by centroid along the axis, ties by triangle index: a total order, so the build does not depend on the sort's internals.
			for (int i = start; i < start + count; ++i) {
				int o = 9 * _order[i] + axis;
				scratch[i] = (_v[o] + _v[o + 3] + _v[o + 6], _order[i]);
			}
			Array.Sort(scratch, start, count, KeyOrder.Instance);
			for (int i = start; i < start + count; ++i) _order[i] = scratch[i].Index;
			int half = count / 2;
			int left = Build(start, half, scratch, cancellationToken);
			int right = Build(start + half, count - half, scratch, cancellationToken);
			_nodes[node] = (left, -1 - right);
			return node;
		}

		private bool RayBox(int node, double ox, double oy, double oz, double ix, double iy, double iz, double t0, double t1) {
			int b = 6 * node;
			for (int k = 0; k < 3; ++k) {
				double o = k == 0 ? ox : k == 1 ? oy : oz, inv = k == 0 ? ix : k == 1 ? iy : iz;
				double lo = _bounds[b + k], hi = _bounds[b + 3 + k];
				if (double.IsInfinity(inv)) { if (o < lo || o > hi) return false; continue; }
				double a = (lo - o) * inv, c = (hi - o) * inv;
				if (a > c) (a, c) = (c, a);
				t0 = Math.Max(t0, a); t1 = Math.Min(t1, c);
				if (t0 > t1) return false;
			}
			return true;
		}

		/// <summary>Adds every triangle the segment <c>origin + direction t</c>, t in [<paramref name="t0"/>, <paramref name="t1"/>], meets (either side),
		/// with t and the barycentric weights of the hit, to <paramref name="hits"/> (unordered).</summary>
		internal void Hits(Vec3 origin, Vec3 direction, double t0, double t1, List<(double T, int Index, double W0, double W1, double W2)> hits) {
			if (Count == 0) return;
			double ix = 1 / direction.X, iy = 1 / direction.Y, iz = 1 / direction.Z;
			var stack = new Stack<int>();
			stack.Push(0);
			while (stack.Count > 0) {
				int node = stack.Pop();
				if (!RayBox(node, origin.X, origin.Y, origin.Z, ix, iy, iz, t0, t1)) continue;
				var (a, b) = _nodes[node];
				if (b >= 0) {
					for (int i = a; i < a + b; ++i) {
						int t = _order[i];
						if (Intersect(t, origin, direction, out double hit, out double w0, out double w1, out double w2) && hit >= t0 && hit <= t1) hits.Add((hit, t, w0, w1, w2));
					}
					continue;
				}
				stack.Push(-1 - b);
				stack.Push(a);
			}
		}

		/// <summary>Möller and Trumbore's two-sided ray and triangle test.</summary>
		private bool Intersect(int index, Vec3 origin, Vec3 d, out double t, out double w0, out double w1, out double w2) {
			int o = 9 * index;
			double e1x = _v[o + 3] - _v[o], e1y = _v[o + 4] - _v[o + 1], e1z = _v[o + 5] - _v[o + 2];
			double e2x = _v[o + 6] - _v[o], e2y = _v[o + 7] - _v[o + 1], e2z = _v[o + 8] - _v[o + 2];
			double px = d.Y * e2z - d.Z * e2y, py = d.Z * e2x - d.X * e2z, pz = d.X * e2y - d.Y * e2x;
			double det = e1x * px + e1y * py + e1z * pz;
			t = w0 = w1 = w2 = 0;
			if (Math.Abs(det) < 1e-14) return false;
			double inv = 1 / det;
			double sx = origin.X - _v[o], sy = origin.Y - _v[o + 1], sz = origin.Z - _v[o + 2];
			double u = (sx * px + sy * py + sz * pz) * inv;
			if (u < -1e-9 || u > 1 + 1e-9) return false;
			double qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x;
			double v = (d.X * qx + d.Y * qy + d.Z * qz) * inv;
			if (v < -1e-9 || u + v > 1 + 1e-9) return false;
			t = (e2x * qx + e2y * qy + e2z * qz) * inv;
			w1 = u; w2 = v; w0 = 1 - u - v;
			return double.IsFinite(t);
		}

		/// <summary>The triangle closest to <paramref name="point"/> (ties to the lower index) with the barycentric weights of its closest point,
		/// or -1 when there is none.</summary>
		internal int Closest(Vec3 point, out double w0, out double w1, out double w2) {
			w0 = w1 = w2 = 0;
			if (Count == 0) return -1;
			double best = double.PositiveInfinity;
			int bestIndex = -1;
			var stack = new Stack<int>();
			stack.Push(0);
			while (stack.Count > 0) {
				int node = stack.Pop();
				if (BoxDistance2(node, point) > best) continue;
				var (a, b) = _nodes[node];
				if (b >= 0) {
					for (int i = a; i < a + b; ++i) {
						int t = _order[i];
						var (pa, pb, pc) = Triangle(t);
						var (q, u0, u1, u2) = ClosestOnTriangle(point, pa, pb, pc);
						double d = (q - point).Dot(q - point);
						if (d < best || d == best && t < bestIndex) { best = d; bestIndex = t; w0 = u0; w1 = u1; w2 = u2; }
					}
					continue;
				}
				int left = a, right = -1 - b;
				// Nearer child last, so it is searched first.
				if (BoxDistance2(left, point) <= BoxDistance2(right, point)) { stack.Push(right); stack.Push(left); }
				else { stack.Push(left); stack.Push(right); }
			}
			return bestIndex;
		}

		private double BoxDistance2(int node, Vec3 p) {
			int b = 6 * node;
			double dx = Math.Max(0, Math.Max(_bounds[b] - p.X, p.X - _bounds[b + 3]));
			double dy = Math.Max(0, Math.Max(_bounds[b + 1] - p.Y, p.Y - _bounds[b + 4]));
			double dz = Math.Max(0, Math.Max(_bounds[b + 2] - p.Z, p.Z - _bounds[b + 5]));
			return dx * dx + dy * dy + dz * dz;
		}

		/// <summary>The closest point of triangle (a, b, c) to p and its barycentric weights (Ericson, Real-Time Collision Detection, 5.1.5).</summary>
		internal static (Vec3 Point, double W0, double W1, double W2) ClosestOnTriangle(Vec3 p, Vec3 a, Vec3 b, Vec3 c) {
			var ab = b - a; var ac = c - a; var ap = p - a;
			double d1 = ab.Dot(ap), d2 = ac.Dot(ap);
			if (d1 <= 0 && d2 <= 0) return (a, 1, 0, 0);
			var bp = p - b;
			double d3 = ab.Dot(bp), d4 = ac.Dot(bp);
			if (d3 >= 0 && d4 <= d3) return (b, 0, 1, 0);
			double vc = d1 * d4 - d3 * d2;
			if (vc <= 0 && d1 >= 0 && d3 <= 0) { double v = d1 / (d1 - d3); return (a + ab * v, 1 - v, v, 0); }
			var cp = p - c;
			double d5 = ab.Dot(cp), d6 = ac.Dot(cp);
			if (d6 >= 0 && d5 <= d6) return (c, 0, 0, 1);
			double vb = d5 * d2 - d1 * d6;
			if (vb <= 0 && d2 >= 0 && d6 <= 0) { double w = d2 / (d2 - d6); return (a + ac * w, 1 - w, 0, w); }
			double va = d3 * d6 - d5 * d4;
			if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
				double w = (d4 - d3) / (d4 - d3 + (d5 - d6));
				return (b + (c - b) * w, 0, 1 - w, w);
			}
			double denom = 1 / (va + vb + vc);
			double vv = vb * denom, ww = vc * denom;
			if (!double.IsFinite(vv) || !double.IsFinite(ww)) return (a, 1, 0, 0);
			return (a + ab * vv + ac * ww, 1 - vv - ww, vv, ww);
		}
	}
}
