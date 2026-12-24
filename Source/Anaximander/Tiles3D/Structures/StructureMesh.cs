using System;
using System.Collections.Generic;
using Anaximander.Eep;
using Anaximander.Geometry;
using Vector3 = LibreMetaverse.Vector3;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// A tile's structure content (ADR 0060, 0063): vertices in the tile's own frame (metres east, north and up from its south-west corner at
	/// height 0) and triangles counter-clockwise seen from outside, coloured either by a texture atlas (what a bake makes: texture coordinates
	/// per vertex, the triangles grouped by page, <see cref="PageTriangles"/> per page) or by one RGB colour per vertex (ADR 0060's contents, which
	/// a parent can still read, and test fixtures). Doubles until the glTF writer stores float32.
	/// </summary>
	internal sealed class StructureMesh {
		/// <summary>A vertex-coloured mesh.</summary>
		internal StructureMesh(double[] positions, byte[] colors, int[] indices) {
			if (positions == null || colors == null || indices == null) throw new ArgumentNullException(nameof(positions));
			if (positions.Length % 3 != 0 || colors.Length != positions.Length || indices.Length % 3 != 0)
				throw new ArgumentException("Positions, colours and indices must come in threes and match.");
			Positions = positions; _colors = colors; Indices = indices;
		}

		/// <summary>A textured mesh: <paramref name="uvs"/> two per vertex, the first <paramref name="pageTriangles"/>[0] triangles on page 0 and so on.</summary>
		internal StructureMesh(double[] positions, int[] indices, double[] uvs, int[] pageTriangles, IReadOnlyList<AtlasPage> pages) {
			if (positions == null || indices == null || uvs == null || pageTriangles == null || pages == null) throw new ArgumentNullException(nameof(positions));
			if (positions.Length % 3 != 0 || indices.Length % 3 != 0 || uvs.Length != positions.Length / 3 * 2 || pageTriangles.Length != pages.Count)
				throw new ArgumentException("Positions, texture coordinates, indices and pages must match.");
			long total = 0;
			foreach (int count in pageTriangles) { if (count < 0) throw new ArgumentException("A page's triangles."); total += count; }
			if (total != indices.Length / 3) throw new ArgumentException("Every triangle is on one page.");
			Positions = positions; Indices = indices; Uvs = uvs; PageTriangles = pageTriangles; Pages = pages;
		}

		/// <summary>The same content with another geometric error.</summary>
		internal StructureMesh WithError(double error) =>
			Pages == null ? new StructureMesh(Positions, _colors, Indices) { Error = error, Step = Step } : new StructureMesh(Positions, Indices, Uvs, PageTriangles, Pages) { Error = error, Step = Step };

		/// <summary>The same content with its vertices moved to <paramref name="positions"/>, which lie on the lattice of <paramref name="step"/>.</summary>
		internal StructureMesh WithPositions(double[] positions, double step) =>
			Pages == null ? new StructureMesh(positions, _colors, Indices) { Error = Error, Step = step } : new StructureMesh(positions, Indices, Uvs, PageTriangles, Pages) { Error = Error, Step = step };

		/// <summary>The step of the lattice every vertex lies on, metres (<see cref="StructureLattice"/>, ADR 0096); 0 when they lie on none, as in a file from before it.</summary>
		internal double Step { get; init; }

		/// <summary>East, north, up per vertex.</summary>
		internal double[] Positions { get; }
		internal int[] Indices { get; }
		/// <summary>Texture coordinates (u, v in 0..1, v = 0 at a page's first row) per vertex of a textured mesh; null for a vertex-coloured one.</summary>
		internal double[] Uvs { get; }
		/// <summary>The number of triangles on each page, in page order; null for a vertex-coloured mesh.</summary>
		internal int[] PageTriangles { get; }
		internal IReadOnlyList<AtlasPage> Pages { get; }
		internal bool Textured => Pages != null;

		private byte[] _colors;
		/// <summary>
		/// Red, green, blue per vertex: a vertex-coloured mesh's own, or a textured mesh's texture at each vertex (bilinear), which tests and
		/// summaries read.
		/// </summary>
		internal byte[] Colors => _colors ??= SampleVertices();

		private byte[] SampleVertices() {
			var colors = new byte[Positions.Length];
			int triangle = 0;
			for (int page = 0; page < Pages.Count; ++page)
				for (int t = 0; t < PageTriangles[page]; ++t, ++triangle)
					for (int k = 0; k < 3; ++k) {
						int v = Indices[3 * triangle + k];
						int rgb = Pages[page].Sample(Uvs[2 * v], Uvs[2 * v + 1]);
						colors[3 * v] = (byte)(rgb >> 16); colors[3 * v + 1] = (byte)(rgb >> 8); colors[3 * v + 2] = (byte)rgb;
					}
			return colors;
		}

		/// <summary>The page of each triangle of a textured mesh.</summary>
		internal int[] TrianglePages() {
			var pages = new int[TriangleCount];
			int triangle = 0;
			for (int page = 0; page < PageTriangles.Length; ++page)
				for (int t = 0; t < PageTriangles[page]; ++t) pages[triangle++] = page;
			return pages;
		}

		/// <summary>The sun share (0..255, ADR 0087) at barycentric weights of triangle <paramref name="t"/> on page <paramref name="page"/>: 0 for a
		/// vertex-coloured mesh and a page without one.</summary>
		internal byte SunAt(int t, int page, double w0, double w1, double w2) {
			if (Pages == null || Pages[page].Sun == null) return 0;
			int a = Indices[3 * t], b = Indices[3 * t + 1], c = Indices[3 * t + 2];
			return Pages[page].SampleSun(w0 * Uvs[2 * a] + w1 * Uvs[2 * b] + w2 * Uvs[2 * c], w0 * Uvs[2 * a + 1] + w1 * Uvs[2 * b + 1] + w2 * Uvs[2 * c + 1]);
		}

		/// <summary>The colour (0xRRGGBB) at barycentric weights of triangle <paramref name="t"/> (on page <paramref name="page"/> when textured).</summary>
		internal int ColourAt(int t, int page, double w0, double w1, double w2) {
			int a = Indices[3 * t], b = Indices[3 * t + 1], c = Indices[3 * t + 2];
			if (Pages != null)
				return Pages[page].Sample(w0 * Uvs[2 * a] + w1 * Uvs[2 * b] + w2 * Uvs[2 * c], w0 * Uvs[2 * a + 1] + w1 * Uvs[2 * b + 1] + w2 * Uvs[2 * c + 1]);
			int rgb = 0;
			for (int k = 0; k < 3; ++k)
				rgb = rgb << 8 | (int)Math.Clamp(Math.Round(w0 * _colors[3 * a + k] + w1 * _colors[3 * b + k] + w2 * _colors[3 * c + k]), 0, 255);
			return rgb;
		}

		/// <summary>The bytes this content holds in memory (positions, colours or texture coordinates and pages, indices).</summary>
		internal long Bytes() {
			long bytes = (long)Positions.Length * 8 + (long)Indices.Length * 4 + (long)VertexCount * 4;
			if (Pages == null) return bytes + Positions.Length;
			bytes += (long)Uvs.Length * 8;
			foreach (var page in Pages) bytes += page.Rgb.Length + (page.Sun?.Length ?? 0);
			return bytes;
		}

		/// <summary>
		/// The geometric error, in metres, that a coarser bake gives this content: 0 when it was made at its zoom's own voxel or
		/// cell from children made at theirs; otherwise <see cref="StructureBake.CoarseningError"/> of the coarsest voxel or cell in it. Stored in
		/// the content file, so a reused or kept content keeps it.
		/// </summary>
		internal double Error { get; init; }
		internal int VertexCount => Positions.Length / 3;
		internal int TriangleCount => Indices.Length / 3;

		/// <summary>
		/// The extent of every vertex as the content file stores it (float32), east and north (a node's box is fitted to its
		/// contents), with the lowest and highest Up; the square's corner and (0, 0) for an empty mesh.
		/// </summary>
		internal StructureBounds Bounds() {
			if (VertexCount == 0) return new StructureBounds(new Extent(0, 0, 0, 0), 0, 0);
			double minX = double.PositiveInfinity, minY = minX, maxX = double.NegativeInfinity, maxY = maxX;
			for (int i = 0; i < Positions.Length; i += 3) {
				double x = (float)Positions[i], y = (float)Positions[i + 1];
				minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
			}
			var (low, high) = HeightRange();
			return new StructureBounds(new Extent(minX, minY, maxX, maxY), low, high);
		}

		/// <summary>The lowest and highest Up of every vertex as the content file stores it (float32); (0, 0) for an empty mesh.</summary>
		internal (double Min, double Max) HeightRange() {
			if (VertexCount == 0) return (0, 0);
			double min = double.PositiveInfinity, max = double.NegativeInfinity;
			// As written (float32 accessors), so a fresh bake and its file read back give the same range and the same index bytes.
			for (int i = 2; i < Positions.Length; i += 3) { double z = (float)Positions[i]; min = Math.Min(min, z); max = Math.Max(max, z); }
			return (min, max);
		}
	}

	/// <summary>A structure content's extent (<see cref="StructureMesh.Bounds"/>): east and north in its node's frame, and its height range.</summary>
	internal readonly record struct StructureBounds(Extent Reach, double MinUp, double MaxUp);

	/// <summary>
	/// One source triangle of a bake in the tile's frame (metres east, north, up). A region bake's triangles carry the face's texture sampler and
	/// texture coordinates; a parent's come from a child's published structure and carry its vertex colours instead (no sampler).
	/// </summary>
	internal readonly struct SourceTriangle {
		internal SourceTriangle(double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz,
				TextureCoordinate ua, TextureCoordinate ub, TextureCoordinate uc, FaceTextureSampler sampler, bool emissive = false, bool foreign = false,
				byte owner = OwnBlock, (Vector3 A, Vector3 B, Vector3 C) normals = default) {
			Ax = ax; Ay = ay; Az = az; Bx = bx; By = by; Bz = bz; Cx = cx; Cy = cy; Cz = cz; Ua = ua; Ub = ub; Uc = uc; Sampler = sampler;
			ColorA = ColorB = ColorC = 0; Emissive = emissive; Foreign = foreign; Owner = owner;
			if (sampler == null || normals == default || !Normal(out double nx, out double ny, out double nz, out _)) return;
			(ColorA, ColorB, ColorC) = SmoothNormals.Of(normals, new Vec3(nx, ny, nz));
		}

		internal SourceTriangle(double ax, double ay, double az, double bx, double by, double bz, double cx, double cy, double cz,
				int colorA, int colorB, int colorC) {
			Ax = ax; Ay = ay; Az = az; Bx = bx; By = by; Bz = bz; Cx = cx; Cy = cy; Cz = cz; Ua = Ub = Uc = default; Sampler = null;
			ColorA = colorA; ColorB = colorB; ColorC = colorC; Emissive = false; Foreign = false; Owner = OwnBlock;
		}

		/// <summary>The block code (<see cref="Neighbourhood.Code"/>) of the tile's own region.</summary>
		internal const byte OwnBlock = 4;

		internal readonly double Ax, Ay, Az, Bx, By, Bz, Cx, Cy, Cz;
		internal readonly TextureCoordinate Ua, Ub, Uc;
		internal readonly FaceTextureSampler Sampler;
		/// <summary>0xRRGGBB per vertex when there is no sampler. With one, the packed vertex normals of a triangle the viewer shades smoothly
		/// (<see cref="Smooth"/>), or 0: they share the room, so a source is no larger for them.</summary>
		internal readonly int ColorA, ColorB, ColorC;
		/// <summary>The face is fullbright or glows (the 2D rule, ADR 0049): baked unshaded (ADR 0063).</summary>
		internal readonly bool Emissive;
		/// <summary>The prim is another region's (ADR 0063): it is not drawn over this region's void edges.</summary>
		internal readonly bool Foreign;
		/// <summary>The block code (<see cref="Neighbourhood.Code"/>) of the region that owns the prim: a face lying in a
		/// region edge's plane goes to it.</summary>
		internal readonly byte Owner;

		/// <summary>The vertex normals the triangle is lit with; the default for a flat face and for a triangle without a sampler.</summary>
		internal SmoothNormals Smooth => Sampler == null ? default : new SmoothNormals(ColorA, ColorB, ColorC);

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
