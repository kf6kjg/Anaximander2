using System;
using System.Collections.Generic;
using System.Linq;
using DataReader;

namespace Anaximander.Tiles3D {
	/// <summary>One vertex in a tile's own frame: metres east, north and up from its south-west corner at height 0, and its drape coordinates.</summary>
	internal readonly record struct TileVertex(double East, double North, double Up, double U, double V);

	/// <summary>One skirt vertex in a tile's own frame (ADR 0075): metres east, north and up from the tile's south-west corner, the drape coordinate of the
	/// edge point it hangs from (the same at the top and the bottom of a column), and its depth in metres below that column's edge top (0 at the top).</summary>
	internal readonly record struct SkirtVertex(double East, double North, double Up, double U, double V, double Depth);

	/// <summary>
	/// A tile's geometry (ADR 0058): one vertex list shared by the terrain primitive (the simplified surface) and, in a region tile, the water
	/// primitive (one quad at the water height), and the skirts' own vertex list (ADR 0075). Everything is double until the glTF
	/// writer stores float32.
	/// </summary>
	internal sealed class TileMesh {
		/// <summary>Samples per grid side: 2^8 + 1, one per metre in a region and its 257th repeating the 256th.</summary>
		internal const int GridSize = 257;
		/// <summary>The largest vertical error a region tile's simplified terrain may have, in metres; a parent at zoom z allows 2^(z-1) times it.</summary>
		internal const double BaseMaxError = 0.25;
		/// <summary>The height skirts hang to where the terrain is above it, in metres (ADR 0070): the bottom edges of neighbouring regions
		/// and levels line up there. Where the terrain at an edge vertex drops below it (the simulator stores negative terrain: console commands, a
		/// float RAW import and a lowered area are unclamped) that vertex's skirt follows the terrain, <see cref="SkirtBelow"/> lower.</summary>
		internal const double SkirtFloor = 0.0;
		/// <summary>How far under its own edge vertex a skirt hangs where that is lower than <see cref="SkirtFloor"/>, in metres.</summary>
		internal const double SkirtBelow = 1.0;

		/// <summary>The height one skirt vertex hangs to, per vertex and not per region (owner, 2026-12-16): <c>min(0, top - 1)</c> for an edge vertex
		/// whose terrain is at <paramref name="top"/>.</summary>
		internal static double SkirtBottom(double top) => Math.Min(SkirtFloor, top - SkirtBelow);

		internal List<TileVertex> Vertices { get; } = new();
		internal List<int> Terrain { get; } = new();
		/// <summary>The skirts' own vertices (ADR 0075), a top and a bottom for each edge point, and their triangles (indices into <see cref="SkirtVertices"/>).</summary>
		internal List<SkirtVertex> SkirtVertices { get; } = new();
		internal List<int> Skirt { get; } = new();
		internal List<int> Water { get; } = new();
		/// <summary>The water's side panes (ADR 0068): vertical fillers where the water stands above what lies across a
		/// region edge, their texture coordinates in the depth ramp (<see cref="PaneRamp"/>).</summary>
		internal List<int> Panes { get; } = new();
		/// <summary>The tile's width in metres (256 * 2^(zoom-1)).</summary>
		internal double Size { get; }

		internal TileMesh(double size) {
			if (!(size > 0) || !double.IsFinite(size)) throw new ArgumentOutOfRangeException(nameof(size));
			Size = size;
		}

		/// <summary>The maximum vertical error allowed at a zoom level.</summary>
		internal static double MaxError(int zoom) => BaseMaxError * Math.Pow(2, zoom - 1);

		/// <summary>The lowest and highest Up of every vertex, skirts included; (0, 0) for an empty mesh.</summary>
		internal (double Min, double Max) HeightRange() {
			if (Vertices.Count == 0) return (0, 0);
			double min = double.PositiveInfinity, max = double.NegativeInfinity;
			foreach (var v in Vertices) { min = Math.Min(min, v.Up); max = Math.Max(max, v.Up); }
			foreach (var v in SkirtVertices) { min = Math.Min(min, v.Up); max = Math.Max(max, v.Up); }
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
			var heights = RegionHeights(terrain);
			var mesh = new TileMesh(256);
			(double, double) Uv(double east, double north) => (DrapeCoordinate(east, drapeWidth), 1 - DrapeCoordinate(north, drapeHeight));
			mesh.AddSurface(heights, 1, BaseMaxError, Uv);
			mesh.AddWater(terrain.WaterHeight, Uv);
			return mesh;
		}

		/// <summary>A region's terrain as the <see cref="GridSize"/> grid its tile is made from (the last row and column repeat the 256th).</summary>
		internal static double[] RegionHeights(Terrain terrain) {
			var heights = new double[GridSize * GridSize];
			for (int y = 0; y < GridSize; ++y)
				for (int x = 0; x < GridSize; ++x)
					heights[y * GridSize + x] = terrain.GetBlendedHeight(Math.Min(x, 255), Math.Min(y, 255));
			return heights;
		}

		/// <summary>
		/// Adds the simplified surface of a <see cref="GridSize"/> grid (NaN = no content) whose samples are <paramref name="spacing"/> metres
		/// apart, starting at the tile's south-west corner, and skirts below every boundary edge of what was emitted (ADR 0075: their own vertices).
		/// </summary>
		/// <param name="uv">The drape coordinates of a point (metres east, north); null maps the tile's square onto the unit square.</param>
		internal void AddSurface(double[] heights, double spacing, double maxError, Func<double, double, (double U, double V)> uv = null) {
			uv ??= (east, north) => (east / Size, 1 - north / Size);
			var triangles = Rtin.Triangulate(heights, GridSize, maxError);
			if (triangles.Count == 0) return;
			var index = new Dictionary<int, int>();
			int Vertex(int grid) {
				if (index.TryGetValue(grid, out int found)) return found;
				int x = grid % GridSize, y = grid / GridSize;
				double east = x * spacing, north = y * spacing, up = heights[grid];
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
			// Sorted so the same grid always gives the same bytes.
			var boundary = new List<(int From, int To)>(edges.Values);
			boundary.Sort();
			// The surface runs counter-clockwise, so the outside of a boundary edge from -> to is on its right; the wall faces outward.
			// A top and bottom pair at a surface vertex is shared by the walls that meet there, so a staircase boundary costs one pair per vertex.
			var shared = new Dictionary<(double, double), int>();
			foreach (var (from, to) in boundary) AddWall(Vertices[index[from]], Vertices[index[to]], uv, shared);
		}

		/// <summary>
		/// Adds the skirt under the surface edge <paramref name="from"/> to <paramref name="to"/> (ADR 0075, partly superseding ADR 0074): one quad, whose
		/// top is the surface edge and whose bottom hangs to <see cref="SkirtBottom"/> of each end's own top, so a wall always has height. Every vertex
		/// carries the drape coordinate of the edge point (the same at the top and the bottom: the page reads the edge's colour from it) and its depth
		/// below its column's top. The depth is linear in the wall's plane, so interpolating it across the quad is exact. The ends are shared with the
		/// walls that meet there, so a staircase boundary costs one top and one bottom per surface vertex.
		/// </summary>
		private void AddWall(TileVertex from, TileVertex to, Func<double, double, (double U, double V)> uv, Dictionary<(double, double), int> shared) {
			int Column(TileVertex v) {
				if (shared.TryGetValue((v.East, v.North), out int known)) return known;
				var (u, w) = uv(v.East, v.North);
				int top = SkirtVertices.Count;
				SkirtVertices.Add(new SkirtVertex(v.East, v.North, v.Up, u, w, 0));
				SkirtVertices.Add(new SkirtVertex(v.East, v.North, SkirtBottom(v.Up), u, w, v.Up - SkirtBottom(v.Up)));
				shared[(v.East, v.North)] = top;
				return top;
			}
			int fromTop = Column(from), toTop = Column(to), fromLow = fromTop + 1, toLow = toTop + 1;
			// The winding of the quad this replaces: the outside is on the right of from -> to.
			Skirt.Add(toTop); Skirt.Add(fromTop); Skirt.Add(fromLow);
			Skirt.Add(toTop); Skirt.Add(fromLow); Skirt.Add(toLow);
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

		/// <summary>Adds a water rectangle (a parent's water at one child's height) from (<paramref name="east0"/>, <paramref name="north0"/>)
		/// to (<paramref name="east1"/>, <paramref name="north1"/>) metres, with the tile's default drape coordinates.</summary>
		internal void AddWaterRectangle(double east0, double north0, double east1, double north1, double height) {
			if (!double.IsFinite(height)) throw new ArgumentOutOfRangeException(nameof(height));
			int first = Vertices.Count;
			foreach (var (east, north) in new[] { (east0, north0), (east1, north0), (east1, north1), (east0, north1) })
				Vertices.Add(new TileVertex(east, north, height, east / Size, 1 - north / Size));
			Water.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
		}

		/// <summary>The water height the simulator gives a region by default, and the planned grid-wide ocean's: the level across an edge
		/// with no region.</summary>
		internal const double DefaultWaterHeight = 20;
		/// <summary>The smallest drop, in metres, from a region's water to what lies across its edge that gets a pane (one drape texel, 0.25 m): a
		/// smaller step is left open.</summary>
		internal const double PaneThreshold = 0.25;

		/// <summary>
		/// Adds the panes along one straight edge: at each point the water at <paramref name=water/> stands
		/// over <paramref name=floor/>, the higher of this side's terrain and what lies across the edge (the neighbour's terrain or water, or
		/// <see cref="DefaultWaterHeight"/> over the void). A segment gets a pane where the drop at either end passes <see cref="PaneThreshold"/>;
		/// a pane spans from the water down to the floor, never above the water. Each vertex's texture coordinate is (<paramref name="u"/>, its
		/// depth below the water in the ramp, <see cref="PaneRamp.V"/>). Returns how many segments were added.
		/// </summary>
		internal int AddPanes(IReadOnlyList<(double East, double North)> points, IReadOnlyList<double> floor, double water, double u) {
			if (points.Count != floor.Count) throw new ArgumentException("One floor per point.", nameof(floor));
			if (!double.IsFinite(water)) return 0;
			double Bottom(int k) => double.IsFinite(floor[k]) ? Math.Min(floor[k], water) : water;
			bool Open(int k) => water - Bottom(k) > PaneThreshold;
			int added = 0;
			for (int k = 0; k + 1 < points.Count;) {
				if (!Open(k) && !Open(k + 1)) { ++k; continue; }
				// A run of open segments, k0 .. k1 (points), drawn as one strip of top and bottom vertices.
				int k0 = k;
				while (k + 1 < points.Count && (Open(k) || Open(k + 1))) ++k;
				int first = Vertices.Count;
				for (int p = k0; p <= k; ++p) {
					double bottom = Bottom(p);
					Vertices.Add(new TileVertex(points[p].East, points[p].North, water, u, PaneRamp.V(0)));
					Vertices.Add(new TileVertex(points[p].East, points[p].North, bottom, u, PaneRamp.V(water - bottom)));
				}
				for (int p = 0; p < k - k0; ++p) {
					int top0 = first + 2 * p, low0 = top0 + 1, top1 = top0 + 2, low1 = top0 + 3;
					Panes.AddRange(new[] { top0, low0, low1, top0, low1, top1 });
					++added;
				}
			}
			return added;
		}

		/// <summary>
		/// A region tile's panes: along each edge, the region's water at <paramref name="water"/> over the higher of its own
		/// terrain (<paramref name="heights"/>, the <see cref="GridSize"/> grid of <see cref="ForRegion"/>) and <paramref name="across"/>, what lies
		/// across the edge at each of its 257 samples (east, west, north, south; <see cref="DrapeWater.Across"/>).
		/// </summary>
		internal int AddRegionPanes(double[] heights, double water, double[][] across, double u) {
			if (across == null) return 0;
			if (across.Length != 4 || across.Any(a => a?.Length != GridSize)) throw new ArgumentException("Four edges of 257 samples.", nameof(across));
			int added = 0;
			for (int edge = 0; edge < 4; ++edge) {
				var points = new List<(double, double)>(GridSize);
				var floor = new List<double>(GridSize);
				for (int s = 0; s < GridSize; ++s) {
					var (x, y) = edge switch { 0 => (GridSize - 1, s), 1 => (0, s), 2 => (s, GridSize - 1), _ => (s, 0) };
					points.Add((x, y));
					floor.Add(Math.Max(heights[y * GridSize + x], across[edge][s]));
				}
				added += AddPanes(points, floor, water, u);
			}
			return added;
		}

		/// <summary>
		/// Marks the region cells (256 m squares of a parent <paramref name="cells"/> wide) whose centre lies under one of a child's water triangles
		/// with that triangle's height (the highest when several), the child's south-west corner at (<paramref name="offsetEast"/>,
		/// <paramref name="offsetNorth"/>) metres.
		/// </summary>
		internal static void MarkWater(GlbContent child, double[] cellHeights, int cells, double offsetEast, double offsetNorth) {
			if (!child.HasWater) return;
			var indices = child.WaterIndices;
			(double, double, double) P(int i) => (child.WaterPositions[i * 3] + offsetEast, -(double)child.WaterPositions[i * 3 + 2] + offsetNorth, child.WaterPositions[i * 3 + 1]);
			for (int t = 0; t + 2 < indices.Length; t += 3) {
				var (ax, ay, az) = P(indices[t]);
				var (bx, by, bz) = P(indices[t + 1]);
				var (cx, cy, cz) = P(indices[t + 2]);
				double area = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);
				if (Math.Abs(area) < 1e-9) continue;
				int i0 = Math.Max(0, (int)Math.Floor(Math.Min(ax, Math.Min(bx, cx)) / 256)), i1 = Math.Min(cells - 1, (int)Math.Floor(Math.Max(ax, Math.Max(bx, cx)) / 256));
				int j0 = Math.Max(0, (int)Math.Floor(Math.Min(ay, Math.Min(by, cy)) / 256)), j1 = Math.Min(cells - 1, (int)Math.Floor(Math.Max(ay, Math.Max(by, cy)) / 256));
				for (int j = j0; j <= j1; ++j)
					for (int i = i0; i <= i1; ++i) {
						double px = i * 256 + 128, py = j * 256 + 128;
						double wa = ((bx - px) * (cy - py) - (by - py) * (cx - px)) / area;
						double wb = ((cx - px) * (ay - py) - (cy - py) * (ax - px)) / area;
						double wc = 1 - wa - wb;
						if (wa < 0 || wb < 0 || wc < 0) continue;
						double z = wa * az + wb * bz + wc * cz;
						int k = j * cells + i;
						if (double.IsNaN(cellHeights[k]) || z > cellHeights[k]) cellHeights[k] = z;
					}
			}
		}

		/// <summary>Adds the water rectangles of marked cells (<see cref="MarkWater"/>): runs of equal height along each row, joined with the run of
		/// the same columns and height in the row below. Returns how many were added.</summary>
		internal int AddWaterCells(double[] cellHeights, int cells) {
			var open = new Dictionary<(int I0, int I1, double Height), int>();
			var rectangles = new List<(int I0, int I1, int J0, int J1, double Height)>();
			for (int j = 0; j < cells; ++j) {
				var next = new Dictionary<(int, int, double), int>();
				for (int i = 0; i < cells;) {
					double h = cellHeights[j * cells + i];
					if (double.IsNaN(h)) { ++i; continue; }
					int i0 = i;
					while (i < cells && cellHeights[j * cells + i] == h) ++i;
					var run = (i0, i - 1, h);
					if (open.TryGetValue(run, out int r)) { rectangles[r] = rectangles[r] with { J1 = j }; next[run] = r; }
					else { rectangles.Add((i0, i - 1, j, j, h)); next[run] = rectangles.Count - 1; }
				}
				open = next;
			}
			foreach (var (i0, i1, j0, j1, height) in rectangles) AddWaterRectangle(i0 * 256d, j0 * 256d, (i1 + 1) * 256d, (j1 + 1) * 256d, height);
			return rectangles.Count;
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
