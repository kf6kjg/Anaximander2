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

		/// <summary>The mesh with every vertex on the lattice of <paramref name="step"/>; a mesh that is there already is returned as it is.</summary>
		internal static StructureMesh Snap(StructureMesh mesh, double step) {
			if (mesh == null || mesh.Step == step) return mesh;
			var positions = new double[mesh.Positions.Length];
			for (int i = 0; i < positions.Length; ++i) {
				double at = Math.Floor(mesh.Positions[i] / step + 0.5);
				// Beyond 2^30 steps nothing is a place on a map.
				positions[i] = Math.Abs(at) <= 1 << 30 ? at * step : throw new InvalidDataException("A vertex is not finite.");
			}
			return mesh.WithPositions(positions, step);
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
