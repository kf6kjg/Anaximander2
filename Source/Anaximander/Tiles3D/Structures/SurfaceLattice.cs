using System;
using System.Threading;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// Points on a triangle at a fixed spacing, and their colour (ADR 0060). The lattice lies on the triangle's dominant projection plane with a
	/// step of s·sqrt(|n_dominant|), which gives about one point per s² of true area at any slope; a triangle that holds no lattice point but has
	/// at least 0.15 s² of area gets its centroid. The colour comes from the face's texture at the mip the sampler selects for the spacing, with
	/// the combined face and texture alpha of ADR 0024 and 0030: at least <see cref="AlphaCut"/> is surface, anything less is nothing.
	/// </summary>
	internal static class SurfaceLattice {
		/// <summary>The smallest combined alpha (of 255) that a 3D sample counts as surface.</summary>
		internal const int AlphaCut = 128;

		internal delegate void Visit(double x, double y, double z, double w0, double w1, double w2);

		/// <summary>An upper estimate of the points <see cref="Sample"/> gives for a triangle of this area at this spacing.</summary>
		internal static double Estimate(double area, double spacing) => area / (spacing * spacing) + 1;

		/// <summary>Calls <paramref name="visit"/> with every lattice point of <paramref name="t"/> at spacing <paramref name="s"/> and its barycentric weights.</summary>
		/// <param name="offsetX">Metres east of the triangle's frame in the frame the lattice aligns to (a region bake's grid position times 256,
		/// ADR 0063: neighbours' lattices then coincide); 0 aligns it to the triangle's own frame.</param>
		internal static void Sample(SourceTriangle t, double s, Visit visit, CancellationToken cancellationToken, double offsetX = 0, double offsetY = 0) {
			if (!t.Normal(out double nx, out double ny, out double nz, out double area)) return;
			double ax = Math.Abs(nx), ay = Math.Abs(ny), az = Math.Abs(nz);
			int axis = ax >= ay && ax >= az ? 0 : ay >= az ? 1 : 2;
			double dominant = axis == 0 ? ax : axis == 1 ? ay : az;
			double h = s * Math.Sqrt(dominant);
			// Project on the dominant plane: (u, v) are the other two axes, in increasing order.
			double P(int vertex, int component) => (vertex, component) switch {
				(0, 0) => t.Ax + offsetX, (0, 1) => t.Ay + offsetY, (0, _) => t.Az,
				(1, 0) => t.Bx + offsetX, (1, 1) => t.By + offsetY, (1, _) => t.Bz,
				(_, 0) => t.Cx + offsetX, (_, 1) => t.Cy + offsetY, _ => t.Cz,
			};
			int iu = axis == 0 ? 1 : 0, iv = axis == 2 ? 1 : 2;
			double p0u = P(0, iu), p0v = P(0, iv), p1u = P(1, iu), p1v = P(1, iv), p2u = P(2, iu), p2v = P(2, iv);
			double d = (p1u - p0u) * (p2v - p0v) - (p2u - p0u) * (p1v - p0v);
			if (Math.Abs(d) < 1e-15) return;
			double minU = Math.Min(p0u, Math.Min(p1u, p2u)), maxU = Math.Max(p0u, Math.Max(p1u, p2u));
			double minV = Math.Min(p0v, Math.Min(p1v, p2v)), maxV = Math.Max(p0v, Math.Max(p1v, p2v));
			long i0 = (long)Math.Ceiling(minU / h - 0.5), i1 = (long)Math.Floor(maxU / h - 0.5);
			long j0 = (long)Math.Ceiling(minV / h - 0.5), j1 = (long)Math.Floor(maxV / h - 0.5);
			// A point is worked out in the lattice's frame and then moved into the triangle's, which is exact for whole regions, so neighbours get the same point (ADR 0097).
			double ax0 = P(0, 0), ax1 = P(1, 0), ax2 = P(2, 0), ay0 = P(0, 1), ay1 = P(1, 1), ay2 = P(2, 1);
			const double eps = 1e-9;
			int count = 0;
			for (long i = i0; i <= i1; ++i) {
				cancellationToken.ThrowIfCancellationRequested();
				double u = (i + 0.5) * h;
				for (long j = j0; j <= j1; ++j) {
					double v = (j + 0.5) * h;
					double w1 = ((u - p0u) * (p2v - p0v) - (p2u - p0u) * (v - p0v)) / d;
					double w2 = ((p1u - p0u) * (v - p0v) - (u - p0u) * (p1v - p0v)) / d;
					double w0 = 1 - w1 - w2;
					if (w0 < -eps || w1 < -eps || w2 < -eps) continue;
					visit(w0 * ax0 + w1 * ax1 + w2 * ax2 - offsetX, w0 * ay0 + w1 * ay1 + w2 * ay2 - offsetY, w0 * t.Az + w1 * t.Bz + w2 * t.Cz, w0, w1, w2);
					++count;
				}
			}
			if (count == 0 && area > 0.15 * s * s)
				visit((ax0 + ax1 + ax2) / 3 - offsetX, (ay0 + ay1 + ay2) / 3 - offsetY, (t.Az + t.Bz + t.Cz) / 3, 1 / 3d, 1 / 3d, 1 / 3d);
		}

		/// <summary>
		/// The mip whose texel is about one spacing wide on this triangle (texel derivatives per metre along two in-plane orthonormal directions,
		/// then <see cref="FaceTextureSampler.SelectLevel"/>), or null for a triangle without a sampler or with degenerate texture coordinates.
		/// </summary>
		internal static TextureMip Level(SourceTriangle t, double s) {
			if (t.Sampler == null) return null;
			double e1x = t.Bx - t.Ax, e1y = t.By - t.Ay, e1z = t.Bz - t.Az, e2x = t.Cx - t.Ax, e2y = t.Cy - t.Ay, e2z = t.Cz - t.Az;
			double l1 = Math.Sqrt(e1x * e1x + e1y * e1y + e1z * e1z);
			double nx = e1y * e2z - e1z * e2y, ny = e1z * e2x - e1x * e2z, nz = e1x * e2y - e1y * e2x;
			double nl = Math.Sqrt(nx * nx + ny * ny + nz * nz);
			if (!(l1 > 1e-12) || !(nl > 1e-12)) return null;
			double ux = e1x / l1, uy = e1y / l1, uz = e1z / l1;
			double vx = ny / nl * uz - nz / nl * uy, vy = nz / nl * ux - nx / nl * uz, vz = nx / nl * uy - ny / nl * ux;
			double p = e2x * ux + e2y * uy + e2z * uz, q = e2x * vx + e2y * vy + e2z * vz;
			if (Math.Abs(q) < 1e-12) return null;
			double dU1 = t.Ub.U - t.Ua.U, dU2 = t.Uc.U - t.Ua.U, dV1 = t.Ub.V - t.Ua.V, dV2 = t.Uc.V - t.Ua.V;
			double guX = dU1 / l1, guY = (dU2 - p * guX) / q, gvX = dV1 / l1, gvY = (dV2 - p * gvX) / q;
			if (!double.IsFinite(guX) || !double.IsFinite(guY) || !double.IsFinite(gvX) || !double.IsFinite(gvY)) return null;
			return t.Sampler.SelectLevel(guX * s, guY * s, gvX * s, gvY * s);
		}

		/// <summary>
		/// The colour (0xRRGGBB) of a point of <paramref name="t"/>: from its texture at <paramref name="level"/> when it has a sampler, false when
		/// the combined alpha is under <see cref="AlphaCut"/>; else the barycentric blend of its vertex colours.
		/// </summary>
		internal static bool Colour(SourceTriangle t, TextureMip level, double w0, double w1, double w2, out int rgb) {
			if (t.Sampler == null) {
				int Channel(int shift) => (int)Math.Clamp(Math.Round(w0 * ((t.ColorA >> shift) & 255) + w1 * ((t.ColorB >> shift) & 255) + w2 * ((t.ColorC >> shift) & 255)), 0, 255);
				rgb = Channel(16) << 16 | Channel(8) << 8 | Channel(0);
				return true;
			}
			double u = w0 * t.Ua.U + w1 * t.Ub.U + w2 * t.Uc.U, v = w0 * t.Ua.V + w1 * t.Ub.V + w2 * t.Uc.V;
			var c = t.Sampler.Sample(level, u, v);
			rgb = c.Red << 16 | c.Green << 8 | c.Blue;
			return c.Alpha >= AlphaCut;
		}
	}
}
