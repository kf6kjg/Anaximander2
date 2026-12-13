using System;
using System.Buffers;
using System.Collections.Generic;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// Right-triangulated irregular network (RTIN) simplification of a square height grid, written from the published algorithm: W. Evans,
	/// D. Kirkpatrick and G. Townsend, "Right-Triangulated Irregular Networks", Algorithmica 30(2), 2001.
	/// <para>
	/// The grid has 2^k + 1 samples per side. Its square is two right isosceles triangles; every triangle splits at the midpoint of its
	/// hypotenuse into two smaller ones, down to triangles of one grid cell. A triangle's own error is the largest vertical distance between a
	/// sample it covers (inside or on its edges) and its plane through its three corners. The error stored at a hypotenuse midpoint is the
	/// largest of the own errors of the two triangles sharing that hypotenuse and of every error stored at their children's midpoints, and a
	/// triangle is split while the error at its midpoint exceeds the tolerance. So every sample of the grid lies within the tolerance of the
	/// emitted triangle covering it, and splitting one triangle always splits its hypotenuse neighbour: the mesh has no cracks.
	/// </para>
	/// <para>
	/// NaN marks an empty sample (no content there). A triangle covering both empty and present samples is always split, down to single cells,
	/// and only triangles whose three corners are present are emitted. Heights stay doubles.
	/// </para>
	/// </summary>
	internal static class Rtin {
		/// <summary>True when <paramref name="size"/> is 2^k + 1 with 1 &lt;= k &lt;= 15.</summary>
		internal static bool IsValidSize(int size) => size >= 3 && size <= 32769 && ((size - 1) & (size - 2)) == 0;

		/// <summary>
		/// Triangles (grid indices y * size + x, counter-clockwise seen from above with x east and y north) approximating
		/// <paramref name="heights"/> within <paramref name="maxError"/>.
		/// </summary>
		internal static List<(int A, int B, int C)> Triangulate(double[] heights, int size, double maxError) {
			if (!IsValidSize(size)) throw new ArgumentOutOfRangeException(nameof(size));
			if (heights == null || heights.Length != size * size) throw new ArgumentException("The grid must hold size * size heights.", nameof(heights));
			// A finite tolerance: an infinite one would never split a triangle that covers empty samples.
			if (!double.IsFinite(maxError) || maxError < 0) throw new ArgumentOutOfRangeException(nameof(maxError));
			double[] errors = ArrayPool<double>.Shared.Rent(size * size);
			try {
				var hierarchy = new Hierarchy(heights, size, errors);
				var triangles = new List<(int, int, int)>();
				hierarchy.Measure();
				foreach (var root in hierarchy.Roots()) hierarchy.Emit(root, maxError, triangles);
				return triangles;
			}
			finally { ArrayPool<double>.Shared.Return(errors); }
		}

		/// <summary>
		/// A triangle of the hierarchy: the right angle at the apex (Px, Py), the hypotenuse from (Lx, Ly) to (Rx, Ry). Integer grid coordinates.
		/// </summary>
		private readonly record struct Triangle(int Lx, int Ly, int Rx, int Ry, int Px, int Py) {
			internal int Mx => (Lx + Rx) / 2;
			internal int My => (Ly + Ry) / 2;
			/// <summary>Whether the hypotenuse midpoint is a grid sample; only one-cell triangles have none, and they never split.</summary>
			internal bool Splits => ((Lx + Rx) & 1) == 0 && ((Ly + Ry) & 1) == 0;
			/// <summary>The two halves, each with its right angle at this triangle's hypotenuse midpoint.</summary>
			internal Triangle First => new(Px, Py, Lx, Ly, Mx, My);
			internal Triangle Second => new(Rx, Ry, Px, Py, Mx, My);
			/// <summary>The triangle on the other side of the hypotenuse: the apex mirrored through the midpoint.</summary>
			internal Triangle Across => new(Rx, Ry, Lx, Ly, 2 * Mx - Px, 2 * My - Py);
		}

		private sealed class Hierarchy(double[] heights, int size, double[] errors) {
			private const double Unknown = -1;
			private readonly int _last = size - 1;

			internal IEnumerable<Triangle> Roots() {
				// The diagonal from the south-west corner to the north-east one; the south-east half first, then the north-west half.
				yield return new Triangle(0, 0, _last, _last, _last, 0);
				yield return new Triangle(_last, _last, 0, 0, 0, _last);
			}

			private bool Inside(int x, int y) => x >= 0 && y >= 0 && x <= _last && y <= _last;
			private double Height(int x, int y) => heights[y * size + x];

			/// <summary>Fills the error at every hypotenuse midpoint of the hierarchy.</summary>
			internal void Measure() {
				Array.Fill(errors, Unknown, 0, size * size);
				foreach (var root in Roots()) Error(root);
			}

			/// <summary>
			/// The error stored at <paramref name="t"/>'s hypotenuse midpoint, computed once: the larger of the own errors of the triangles on both
			/// sides of the hypotenuse and of the errors at all their children's midpoints (computed first, recursively).
			/// </summary>
			private double Error(Triangle t) {
				int m = t.My * size + t.Mx;
				if (errors[m] != Unknown) return errors[m];
				double error = Own(t);
				if (t.First.Splits) error = Math.Max(error, Math.Max(Error(t.First), Error(t.Second)));
				var across = t.Across;
				if (Inside(across.Px, across.Py)) {
					error = Math.Max(error, Own(across));
					if (across.First.Splits) error = Math.Max(error, Math.Max(Error(across.First), Error(across.Second)));
				}
				errors[m] = error;
				return error;
			}

			/// <summary>
			/// A triangle's own error: infinite when the samples it covers mix empty and present ones, zero when all are empty, else the largest
			/// vertical distance between a covered sample and the triangle's plane.
			/// </summary>
			private double Own(Triangle t) {
				// Position within the triangle from its apex along its two legs, which are perpendicular and equally long. Their squared length
				// is a power of two, so the weights below are exact; whether a sample is covered is decided in integers.
				int ux = t.Lx - t.Px, uy = t.Ly - t.Py, vx = t.Rx - t.Px, vy = t.Ry - t.Py;
				long leg = (long)ux * ux + (long)uy * uy;
				double l = Height(t.Lx, t.Ly), r = Height(t.Rx, t.Ry), p = Height(t.Px, t.Py);
				int west = Math.Min(t.Px, Math.Min(t.Lx, t.Rx)), east = Math.Max(t.Px, Math.Max(t.Lx, t.Rx));
				int south = Math.Min(t.Py, Math.Min(t.Ly, t.Ry)), north = Math.Max(t.Py, Math.Max(t.Ly, t.Ry));
				bool empty = false, present = false;
				double worst = 0;
				for (int y = south; y <= north; ++y)
					for (int x = west; x <= east; ++x) {
						long along = (long)(x - t.Px) * ux + (long)(y - t.Py) * uy, across = (long)(x - t.Px) * vx + (long)(y - t.Py) * vy;
						if (along < 0 || across < 0 || along + across > leg) continue;
						double h = Height(x, y);
						if (double.IsNaN(h)) { empty = true; continue; }
						present = true;
						if (empty) continue;
						double plane = p + (double)along / leg * (l - p) + (double)across / leg * (r - p);
						worst = Math.Max(worst, Math.Abs(h - plane));
					}
				if (empty) return present ? double.PositiveInfinity : 0;
				return worst;
			}

			internal void Emit(Triangle t, double maxError, List<(int, int, int)> triangles) {
				if (t.Splits && errors[t.My * size + t.Mx] > maxError) {
					Emit(t.First, maxError, triangles);
					Emit(t.Second, maxError, triangles);
					return;
				}
				if (double.IsNaN(Height(t.Lx, t.Ly)) || double.IsNaN(Height(t.Rx, t.Ry)) || double.IsNaN(Height(t.Px, t.Py))) return;
				int l = t.Ly * size + t.Lx, r = t.Ry * size + t.Rx, p = t.Py * size + t.Px;
				// Counter-clockwise in (x east, y north): the turn from the left corner to the right one to the apex is positive.
				long turn = (long)(t.Rx - t.Lx) * (t.Py - t.Ly) - (long)(t.Ry - t.Ly) * (t.Px - t.Lx);
				triangles.Add(turn >= 0 ? (l, r, p) : (l, p, r));
			}
		}
	}
}
