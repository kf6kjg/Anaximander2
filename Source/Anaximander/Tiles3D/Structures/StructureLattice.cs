using System;
using System.Collections.Generic;
using System.IO;

namespace Anaximander.Tiles3D.Structures {
	/// <summary>
	/// The lattice a structure content's vertices are stored on (ADR 0096, <c>KHR_mesh_quantization</c>): 1/128 m in a region tile and twice as much per zoom level,
	/// a 32nd of the tile's finest cell. Its points are the same places in every tile of a zoom, because the step divides a region's 256 m and a point is rounded by
	/// a rule that does not depend on where the tile lies. So two tiles that had the same point on their common edge still have it, bit for bit.
	/// </summary>
	internal static class StructureLattice {
		/// <summary>The step of a zoom's tiles, metres.</summary>
		internal static double Step(int zoom) => Math.Pow(2, zoom - 8);

		/// <summary>The steps one box of vertices can span on an axis: 512 m in a region tile, twice its side.</summary>
		private const int Reach = ushort.MaxValue;
		/// <summary>The most vertices of a primitive: 16-bit indices, whose last value WebGL reads as a restart.</summary>
		internal const int MaxVertices = ushort.MaxValue;

		/// <summary>The mesh with every vertex on the lattice of <paramref name="step"/> and no triangle larger than a box holds; a mesh that is there already is returned as it is.</summary>
		internal static StructureMesh Snap(StructureMesh mesh, double step) {
			if (mesh == null || mesh.Step == step) return mesh;
			var positions = new double[mesh.Positions.Length];
			for (int i = 0; i < positions.Length; ++i) {
				double at = Math.Floor(mesh.Positions[i] / step + 0.5);
				// Beyond 2^30 steps nothing is a place on a map.
				positions[i] = Math.Abs(at) <= 1 << 30 ? at * step : throw new InvalidDataException("A vertex is not finite.");
			}
			return Split(mesh.WithPositions(positions, step));
		}

		/// <summary>
		/// The mesh with every side longer than <see cref="Reach"/> steps on an axis halved until none is, the longest of a triangle first (a mega prim over the void is decimated to a few triangles). Where a side is halved depends on
		/// its two ends alone, so the triangles on both sides of it, or in two tiles, still meet.
		/// </summary>
		private static StructureMesh Split(StructureMesh mesh) {
			double most = Reach * mesh.Step;
			static double Length(IReadOnlyList<double> p, int a, int b) =>
				Math.Max(Math.Abs(p[3 * a] - p[3 * b]), Math.Max(Math.Abs(p[3 * a + 1] - p[3 * b + 1]), Math.Abs(p[3 * a + 2] - p[3 * b + 2])));
			bool any = false;
			for (int i = 0; i < mesh.Indices.Length && !any; ++i) any = Length(mesh.Positions, mesh.Indices[i], mesh.Indices[i % 3 == 2 ? i - 2 : i + 1]) > most;
			if (!any) return mesh;
			var positions = new List<double>(mesh.Positions);
			var uvs = mesh.Textured ? new List<double>(mesh.Uvs) : null;
			var colours = mesh.Textured ? null : new List<byte>(mesh.Colors);
			var middles = new Dictionary<(int, int), int>();
			int Middle(int a, int b) {
				var key = (Math.Min(a, b), Math.Max(a, b));
				if (middles.TryGetValue(key, out int known)) return known;
				int id = positions.Count / 3;
				for (int axis = 0; axis < 3; ++axis) positions.Add(Math.Floor((positions[3 * a + axis] + positions[3 * b + axis]) / (2 * mesh.Step)) * mesh.Step);
				if (uvs != null) for (int k = 0; k < 2; ++k) uvs.Add((uvs[2 * a + k] + uvs[2 * b + k]) / 2);
				else for (int k = 0; k < 3; ++k) colours.Add((byte)((colours[3 * a + k] + colours[3 * b + k] + 1) / 2));
				middles.Add(key, id);
				return id;
			}
			var indices = new List<int>();
			var waiting = new Stack<(int A, int B, int C)>();
			int triangle = 0;
			var pages = mesh.Textured ? new int[mesh.PageTriangles.Length] : null;
			for (int page = 0; page < (pages?.Length ?? 1); ++page) {
				int before = indices.Count;
				for (int n = pages == null ? mesh.TriangleCount : mesh.PageTriangles[page]; n > 0; --n, ++triangle) {
					waiting.Push((mesh.Indices[3 * triangle], mesh.Indices[3 * triangle + 1], mesh.Indices[3 * triangle + 2]));
					while (waiting.TryPop(out var t)) {
						double ab = Length(positions, t.A, t.B), bc = Length(positions, t.B, t.C), ca = Length(positions, t.C, t.A), longest = Math.Max(ab, Math.Max(bc, ca));
						if (!(longest > most)) { indices.AddRange([t.A, t.B, t.C]); continue; }
						// Its longest side to the front.
						if (ab < longest) t = bc == longest ? (t.B, t.C, t.A) : (t.C, t.A, t.B);
						int middle = Middle(t.A, t.B);
						waiting.Push((middle, t.B, t.C)); waiting.Push((t.A, middle, t.C));
					}
				}
				if (pages != null) pages[page] = (indices.Count - before) / 3;
			}
			return pages == null ? new StructureMesh([.. positions], [.. colours], [.. indices]) { Error = mesh.Error, Step = mesh.Step }
				: new StructureMesh([.. positions], [.. indices], [.. uvs], pages, mesh.Pages) { Error = mesh.Error, Step = mesh.Step };
		}

		/// <summary>Part of a page's triangles with vertices of its own: <see cref="Vertices"/> are the mesh's, in the order of their first use.</summary>
		internal sealed class Part {
			internal int Page;
			internal readonly List<int> Vertices = new();
			internal readonly List<ushort> Indices = new();
		}

		/// <summary>The parts whose vertices one 16-bit frame holds: <see cref="Low"/> is its corner in steps (east, north, up).</summary>
		internal sealed class Box {
			internal readonly int[] Low = [int.MaxValue, int.MaxValue, int.MaxValue], High = [int.MinValue, int.MinValue, int.MinValue];
			internal readonly List<Part> Parts = new();
			internal readonly Dictionary<int, int> Known = new(); // the mesh's vertex -> its index in the last part
		}

		/// <summary>
		/// A textured mesh on a lattice, cut into boxes and parts: every triangle, in the mesh's order, joins the first box it fits and the box's last part, or a new part
		/// when its page changes or the part is full. A tile has one box unless something stands more than <see cref="Reach"/> steps from the rest (a skybox).
		/// </summary>
		internal static List<Box> Cut(StructureMesh mesh) {
			if (!(mesh.Step > 0)) throw new ArgumentException("The mesh is on no lattice.", nameof(mesh));
			var boxes = new List<Box>();
			int count = mesh.VertexCount, triangle = 0;
			Span<int> low = stackalloc int[3], high = stackalloc int[3];
			for (int page = 0; page < mesh.PageTriangles.Length; ++page)
				for (int n = 0; n < mesh.PageTriangles[page]; ++n, ++triangle) {
					low.Fill(int.MaxValue); high.Fill(int.MinValue);
					for (int k = 0; k < 3; ++k) {
						int vertex = mesh.Indices[3 * triangle + k];
						if ((uint)vertex >= (uint)count) throw new InvalidDataException("An index is out of range.");
						for (int axis = 0; axis < 3; ++axis) {
							int at = (int)(mesh.Positions[3 * vertex + axis] / mesh.Step);
							low[axis] = Math.Min(low[axis], at); high[axis] = Math.Max(high[axis], at);
						}
					}
					Box box = null;
					foreach (var other in boxes) if (Fits(other, low, high)) { box = other; break; }
					if (box == null) {
						boxes.Add(box = new Box());
						if (!Fits(box, low, high)) throw new InvalidDataException("A triangle is too large for its tile's lattice.");
					}
					for (int axis = 0; axis < 3; ++axis) { box.Low[axis] = Math.Min(box.Low[axis], low[axis]); box.High[axis] = Math.Max(box.High[axis], high[axis]); }
					var part = box.Parts.Count == 0 ? null : box.Parts[^1];
					if (part == null || part.Page != page || part.Vertices.Count + New(box, mesh.Indices, triangle) > MaxVertices) {
						box.Parts.Add(part = new Part { Page = page });
						box.Known.Clear();
					}
					for (int k = 0; k < 3; ++k) {
						int vertex = mesh.Indices[3 * triangle + k];
						if (!box.Known.TryGetValue(vertex, out int index)) { box.Known.Add(vertex, index = part.Vertices.Count); part.Vertices.Add(vertex); }
						part.Indices.Add((ushort)index);
					}
				}
			return boxes;
		}

		private static bool Fits(Box box, ReadOnlySpan<int> low, ReadOnlySpan<int> high) {
			for (int axis = 0; axis < 3; ++axis)
				if ((long)Math.Max(box.High[axis], high[axis]) - Math.Min(box.Low[axis], low[axis]) > Reach) return false;
			return true;
		}

		private static int New(Box box, int[] indices, int triangle) {
			int found = 0;
			for (int k = 0; k < 3; ++k) if (!box.Known.ContainsKey(indices[3 * triangle + k])) ++found;
			return found;
		}
	}
}
