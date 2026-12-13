using System;
using System.Collections.Generic;
using DataReader;

namespace Anaximander.Tiles3D {
	/// <summary>One vertex in a tile's own frame: metres east, north and up from its south-west corner at height 0, and its drape coordinates.</summary>
	internal readonly record struct TileVertex(double East, double North, double Up, double U, double V);

	/// <summary>
	/// A tile's geometry (ADR 0058): one vertex list shared by the terrain primitive (the simplified surface and its skirts) and, in a region tile,
	/// the water primitive (one quad at the water height). Everything is double until the glTF writer stores float32.
	/// </summary>
	internal sealed class TileMesh {
		/// <summary>Samples per grid side: 2^8 + 1, one per metre in a region and its 257th repeating the 256th.</summary>
		internal const int GridSize = 257;
		/// <summary>The largest vertical error a region tile's simplified terrain may have, in metres; a parent at zoom z allows 2^(z-1) times it.</summary>
		internal const double BaseMaxError = 0.25;
		/// <summary>How far below the lowest point of the surface the skirts hang, in metres.</summary>
		internal const double SkirtDrop = 1.0;

		internal List<TileVertex> Vertices { get; } = new();
		internal List<int> Terrain { get; } = new();
		internal List<int> Water { get; } = new();
		/// <summary>The tile's width in metres (256 * 2^(zoom-1)).</summary>
		internal double Size { get; }

		internal TileMesh(double size) {
			if (!(size > 0) || !double.IsFinite(size)) throw new ArgumentOutOfRangeException(nameof(size));
			Size = size;
		}

		/// <summary>The maximum vertical error allowed at a zoom level.</summary>
		internal static double MaxError(int zoom) => BaseMaxError * Math.Pow(2, zoom - 1);

		/// <summary>The lowest and highest Up of every vertex; (0, 0) for an empty mesh.</summary>
		internal (double Min, double Max) HeightRange() {
			if (Vertices.Count == 0) return (0, 0);
			double min = double.PositiveInfinity, max = double.NegativeInfinity;
			foreach (var v in Vertices) { min = Math.Min(min, v.Up); max = Math.Max(max, v.Up); }
			return (min, max);
		}

		/// <summary>
		/// The drape coordinate of height sample <paramref name="sample"/> (0..256, the 257th repeating the 256th) in a drape
		/// <paramref name="pixels"/> wide: the centre of the pixel the tile renderer draws that sample at (sample s at column s * (W-1) / 255),
		/// as a fraction of the width.
		/// </summary>
		internal static double DrapeCoordinate(double sample, int pixels) => (Math.Min(sample, 255) * (pixels - 1) / 255 + 0.5) / pixels;

		/// <summary>
		/// A region tile: the terrain's 256 x 256 heights as a 257-sample grid (the last row and column repeat the 256th, so the mesh reaches the
		/// region's edge), simplified within <see cref="BaseMaxError"/>, with skirts; and the water quad at the region's water height. Drape
		/// coordinates follow the renderer's pixel for each sample in a <paramref name="drapeWidth"/> x <paramref name="drapeHeight"/> drape
		/// (u east, v down from the north edge).
		/// </summary>
		internal static TileMesh ForRegion(Terrain terrain, int drapeWidth, int drapeHeight) {
			if (drapeWidth < 2 || drapeHeight < 2) throw new ArgumentOutOfRangeException(nameof(drapeWidth));
			if (terrain == null) throw new ArgumentNullException(nameof(terrain));
			var heights = new double[GridSize * GridSize];
			for (int y = 0; y < GridSize; ++y)
				for (int x = 0; x < GridSize; ++x)
					heights[y * GridSize + x] = terrain.GetBlendedHeight(Math.Min(x, 255), Math.Min(y, 255));
			var mesh = new TileMesh(256);
			(double, double) Uv(double east, double north) => (DrapeCoordinate(east, drapeWidth), 1 - DrapeCoordinate(north, drapeHeight));
			mesh.AddSurface(heights, 1, BaseMaxError, Uv);
			mesh.AddWater(terrain.WaterHeight, Uv);
			return mesh;
		}

		/// <summary>
		/// Adds the simplified surface of a <see cref="GridSize"/> grid (NaN = no content) whose samples are <paramref name="spacing"/> metres
		/// apart, starting at the tile's south-west corner, and skirts below every boundary edge of what was emitted.
		/// </summary>
		/// <param name="uv">The drape coordinates of a point (metres east, north); null maps the tile's square onto the unit square.</param>
		internal void AddSurface(double[] heights, double spacing, double maxError, Func<double, double, (double U, double V)> uv = null) {
			uv ??= (east, north) => (east / Size, 1 - north / Size);
			var triangles = Rtin.Triangulate(heights, GridSize, maxError);
			if (triangles.Count == 0) return;
			var index = new Dictionary<int, int>();
			double lowest = double.PositiveInfinity;
			int Vertex(int grid) {
				if (index.TryGetValue(grid, out int found)) return found;
				int x = grid % GridSize, y = grid / GridSize;
				double east = x * spacing, north = y * spacing, up = heights[grid];
				lowest = Math.Min(lowest, up);
				var (u, v) = uv(east, north);
				Vertices.Add(new TileVertex(east, north, up, u, v));
				index.Add(grid, Vertices.Count - 1);
				return Vertices.Count - 1;
			}
			// An edge used by exactly one emitted triangle is a boundary, kept in that triangle's direction.
			var edges = new Dictionary<(int, int), (int From, int To)>();
			void Edge(int from, int to) {
				var key = from < to ? (from, to) : (to, from);
				if (!edges.Remove(key)) edges.Add(key, (from, to));
			}
			foreach (var (a, b, c) in triangles) {
				Terrain.Add(Vertex(a)); Terrain.Add(Vertex(b)); Terrain.Add(Vertex(c));
				Edge(a, b); Edge(b, c); Edge(c, a);
			}
			double skirt = lowest - SkirtDrop;
			var below = new Dictionary<int, int>();
			int Below(int grid) {
				if (below.TryGetValue(grid, out int found)) return found;
				var top = Vertices[index[grid]];
				Vertices.Add(top with { Up = skirt });
				below.Add(grid, Vertices.Count - 1);
				return Vertices.Count - 1;
			}
			// Sorted so the same grid always gives the same bytes.
			var boundary = new List<(int From, int To)>(edges.Values);
			boundary.Sort();
			foreach (var (from, to) in boundary) {
				// The surface runs counter-clockwise, so the outside of a boundary edge from -> to is on its right; the wall faces outward.
				int topFrom = index[from], topTo = index[to], lowFrom = Below(from), lowTo = Below(to);
				Terrain.Add(topTo); Terrain.Add(topFrom); Terrain.Add(lowFrom);
				Terrain.Add(topTo); Terrain.Add(lowFrom); Terrain.Add(lowTo);
			}
		}

		/// <summary>Adds the water quad over the whole tile at <paramref name="height"/> metres.</summary>
		internal void AddWater(double height, Func<double, double, (double U, double V)> uv = null) {
			if (!double.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(height));
			uv ??= (east, north) => (east / Size, 1 - north / Size);
			int first = Vertices.Count;
			foreach (var (east, north) in new[] { (0d, 0d), (Size, 0d), (Size, Size), (0d, Size) }) {
				var (u, v) = uv(east, north);
				Vertices.Add(new TileVertex(east, north, height, u, v));
			}
			Water.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
		}

		/// <summary>
		/// Samples a published child's visible surface (the highest of its terrain and water triangles; skirts are vertical and add nothing) into
		/// <paramref name="grid"/> (<see cref="GridSize"/> per side, <paramref name="spacing"/> metres apart): the child's south-west corner is at
		/// (<paramref name="offsetEast"/>, <paramref name="offsetNorth"/>) metres of the grid. Samples it does not cover are left as they are.
		/// </summary>
		internal static void SampleSurface(GlbContent child, double[] grid, double spacing, double offsetEast, double offsetNorth) {
			const double inside = -1e-9;
			foreach (var indices in child.Primitives) {
				for (int t = 0; t + 2 < indices.Length; t += 3) {
					var (ax, ay, az) = child.Point(indices[t]);
					var (bx, by, bz) = child.Point(indices[t + 1]);
					var (cx, cy, cz) = child.Point(indices[t + 2]);
					ax += offsetEast; bx += offsetEast; cx += offsetEast; ay += offsetNorth; by += offsetNorth; cy += offsetNorth;
					double area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
					if (Math.Abs(area) < 1e-9) continue; // A skirt wall or a degenerate triangle.
					int i0 = Math.Max(0, (int)Math.Ceiling(Math.Min(ax, Math.Min(bx, cx)) / spacing - 1e-6));
					int i1 = Math.Min(GridSize - 1, (int)Math.Floor(Math.Max(ax, Math.Max(bx, cx)) / spacing + 1e-6));
					int j0 = Math.Max(0, (int)Math.Ceiling(Math.Min(ay, Math.Min(by, cy)) / spacing - 1e-6));
					int j1 = Math.Min(GridSize - 1, (int)Math.Floor(Math.Max(ay, Math.Max(by, cy)) / spacing + 1e-6));
					for (int j = j0; j <= j1; ++j)
						for (int i = i0; i <= i1; ++i) {
							double px = i * spacing, py = j * spacing;
							double wa = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area;
							double wb = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area;
							double wc = 1 - wa - wb;
							if (wa < inside || wb < inside || wc < inside) continue;
							double z = wa * az + wb * bz + wc * cz;
							int k = j * GridSize + i;
							if (double.IsNaN(grid[k]) || z > grid[k]) grid[k] = z;
						}
				}
			}
		}
	}
}
