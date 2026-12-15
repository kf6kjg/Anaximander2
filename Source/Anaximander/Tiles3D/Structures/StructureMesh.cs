using System;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A tile's structure content (ADR 0060): vertices in the tile's own frame (metres east, north and up from its south-west corner at height 0),
	/// one RGB colour per vertex and triangles counter-clockwise seen from outside. Doubles until the glTF writer stores float32.
	/// </summary>
	internal sealed class StructureMesh {
		internal StructureMesh(double[] positions, byte[] colors, int[] indices) {
			if (positions == null || colors == null || indices == null) throw new ArgumentNullException(nameof(positions));
			if (positions.Length % 3 != 0 || colors.Length != positions.Length || indices.Length % 3 != 0)
				throw new ArgumentException("Positions, colours and indices must come in threes and match.");
			Positions = positions; Colors = colors; Indices = indices;
		}

		/// <summary>East, north, up per vertex.</summary>
		internal double[] Positions { get; }
		/// <summary>Red, green, blue per vertex.</summary>
		internal byte[] Colors { get; }
		internal int[] Indices { get; }
		/// <summary>
		/// The geometric error, in metres, that a coarser bake gives this content: 0 when it was made at its zoom's own voxel or
		/// cell from children made at theirs; otherwise <see cref="StructureBake.CoarseningError"/> of the coarsest voxel or cell in it. Stored in
		/// the content file, so a reused or kept content keeps it.
		/// </summary>
		internal double Error { get; init; }
		internal int VertexCount => Positions.Length / 3;
		internal int TriangleCount => Indices.Length / 3;

		/// <summary>The lowest and highest Up of every vertex as the content file stores it (float32); (0, 0) for an empty mesh.</summary>
		internal (double Min, double Max) HeightRange() {
			if (VertexCount == 0) return (0, 0);
			double min = double.PositiveInfinity, max = double.NegativeInfinity;
			// As written (float32 accessors), so a fresh bake and its file read back give the same range and the same index bytes.
			for (int i = 2; i < Positions.Length; i += 3) { double z = (float)Positions[i]; min = Math.Min(min, z); max = Math.Max(max, z); }
			return (min, max);
		}
	}

	/// <summary>
	/// One source triangle of a bake in the tile's frame (metres east, north, up). A region bake's triangles carry the face's texture sampler and
	/// texture coordinates; a parent's come from a child's published structure and carry its vertex colours instead (no sampler).
	/// </summary>
	internal readonly struct SourceTriangle {
		internal SourceTriangle(double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz,
				TextureCoordinate ua, TextureCoordinate ub, TextureCoordinate uc, FaceTextureSampler sampler) {
			Ax = ax; Ay = ay; Az = az; Bx = bx; By = by; Bz = bz; Cx = cx; Cy = cy; Cz = cz; Ua = ua; Ub = ub; Uc = uc; Sampler = sampler;
			ColorA = ColorB = ColorC = 0;
		}

		internal SourceTriangle(double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz,
				int colorA, int colorB, int colorC) {
			Ax = ax; Ay = ay; Az = az; Bx = bx; By = by; Bz = bz; Cx = cx; Cy = cy; Cz = cz; Ua = Ub = Uc = default; Sampler = null;
			ColorA = colorA; ColorB = colorB; ColorC = colorC;
		}

		internal readonly double Ax, Ay, Az, Bx, By, Bz, Cx, Cy, Cz;
		internal readonly TextureCoordinate Ua, Ub, Uc;
		internal readonly FaceTextureSampler Sampler;
		/// <summary>0xRRGGBB per vertex, used when there is no sampler.</summary>
		internal readonly int ColorA, ColorB, ColorC;

		/// <summary>The area, and the unit normal (counter-clockwise front); false for a degenerate triangle.</summary>
		internal bool Normal(out double nx, out double ny, out double nz, out double area) {
			double e1x = Bx - Ax, e1y = By - Ay, e1z = Bz - Az, e2x = Cx - Ax, e2y = Cy - Ay, e2z = Cz - Az;
			nx = e1y * e2z - e1z * e2y; ny = e1z * e2x - e1x * e2z; nz = e1x * e2y - e1y * e2x;
			double length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
			area = length / 2;
			if (!(length > 1e-12) || !double.IsFinite(length)) { nx = ny = nz = 0; return false; }
			nx /= length; ny /= length; nz /= length;
			return true;
		}
	}
}
