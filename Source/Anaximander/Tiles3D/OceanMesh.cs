using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.Eep;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// The 3D ocean's geometry (ADR 0070): flat water at <see cref="Height"/> metres, the simulator's default water height, outside every
	/// region. It is written as separate tiles of the tileset, children of the root beside the region tree: one ring tile for each position the 2D
	/// ocean ring draws (ADR 0051), 256 m square, showing that ring tile's picture, and one far tile for everything else, rectangles out to
	/// <see cref="FarReachCells"/> region widths past the grid, showing the repeating far tile. Positions are in the tile's own frame (metres east
	/// and north of its south-west corner); texture coordinates follow the pictures (row 0 north, one picture per 256 m).
	/// <para>
	/// Each vertex carries the page's ripple strength (<see cref="Ripple"/>): 1 at a region's edge, falling to 0 at 256 m from every region by the
	/// ring's own weight (<see cref="OceanRing.Weight"/>), 0 on the far tile. The page's shader flattens the waves by it, so ripples are strongest near
	/// coasts and fade into open sea as the 2D ring does; a generic client ignores it.
	/// </para>
	/// </summary>
	internal sealed class OceanMesh {
		/// <summary>The ocean's height in metres: the simulator's default water height, the level of the 2D void ocean's water (ADR 0066).</summary>
		internal const double Height = TileMesh.DefaultWaterHeight;
		/// <summary>How far the far tile reaches past the grid's outermost ring, in region widths (256 m): about 32 km, past where the default
		/// environment's haze has taken the water to the horizon's colour.</summary>
		internal const int FarReachCells = 128;
		/// <summary>The ring tile's vertex spacing in metres (the ripple strength is interpolated between vertices).</summary>
		internal const int RingStep = 16;
		/// <summary>The marker attribute's value for ocean water is <c>OceanMarker + ripple strength</c> (region water has 1).</summary>
		internal const double OceanMarker = 2;

		internal List<TileVertex> Vertices { get; } = new();
		/// <summary>Each vertex's ripple strength, 0 to 1.</summary>
		internal List<float> Ripple { get; } = new();
		internal List<int> Indices { get; } = new();
		/// <summary>Where the tile's south-west corner is in the grid frame, metres.</summary>
		internal double OriginEast { get; private init; }
		internal double OriginNorth { get; private init; }
		/// <summary>The tile's width and height in metres.</summary>
		internal double Width { get; private init; }
		internal double HeightAcross { get; private init; }

		private void AddQuad(double east0, double north0, double east1, double north1, float ripple) {
			int first = Vertices.Count;
			foreach (var (east, north) in new[] { (east0, north0), (east1, north0), (east1, north1), (east0, north1) }) {
				Vertices.Add(new TileVertex(east, north, Height, east / 256, 1 - north / 256));
				Ripple.Add(ripple);
			}
			Indices.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
		}

		/// <summary>The positions of a ring tile's neighbouring regions from its neighbour mask (<see cref="OceanRingOutput.Mask"/>).</summary>
		internal static (int X, int Y)[] NeighboursOf((int X, int Y) tile, int mask) {
			var found = new List<(int, int)>();
			int bit = 0;
			for (int dy = -1; dy <= 1; ++dy)
				for (int dx = -1; dx <= 1; ++dx) {
					if (dx == 0 && dy == 0) continue;
					if ((mask & (1 << bit)) != 0) found.Add((tile.X + dx, tile.Y + dy));
					++bit;
				}
			return found.ToArray();
		}

		/// <summary>
		/// The ring tile at grid position <paramref name="tile"/> next to the regions in <paramref name="mask"/>: a 256 m square split into
		/// <see cref="RingStep"/> m cells, the ripple strength at each vertex the ring's own weight at that point (1 minus <see cref="OceanRing.Weight"/>
		/// of its distance to the nearest neighbouring region).
		/// </summary>
		internal static OceanMesh Ring((int X, int Y) tile, int mask) {
			var neighbours = NeighboursOf(tile, mask);
			var mesh = new OceanMesh { OriginEast = tile.X * 256d, OriginNorth = tile.Y * 256d, Width = 256, HeightAcross = 256 };
			int n = 256 / RingStep;
			for (int j = 0; j <= n; ++j)
				for (int i = 0; i <= n; ++i) {
					double east = i * RingStep, north = j * RingStep;
					double weight = neighbours.Length == 0 ? 1 : OceanRing.Weight(OceanRing.Distance(mesh.OriginEast + east, mesh.OriginNorth + north, neighbours));
					mesh.Vertices.Add(new TileVertex(east, north, Height, east / 256, 1 - north / 256));
					mesh.Ripple.Add((float)(1 - weight));
				}
			for (int j = 0; j < n; ++j)
				for (int i = 0; i < n; ++i) {
					int a = j * (n + 1) + i, b = a + 1, c = a + n + 1, d = c + 1;
					mesh.Indices.AddRange(new[] { a, b, d, a, d, c });
				}
			return mesh;
		}

		/// <summary>
		/// The far tile: every 256 m cell within <see cref="FarReachCells"/> of the cells in <paramref name="occupied"/> (the regions and the ring
		/// tiles that are drawn) that is not itself one of them, as rectangles (runs of a row joined with the same run in the row above). Ripple 0.
		/// Null when there is nothing occupied. The tile's south-west corner is the corner of the lowest and westernmost cell reached.
		/// </summary>
		internal static OceanMesh Far(IReadOnlySet<(int X, int Y)> occupied) {
			if (occupied.Count == 0) return null;
			int x0 = occupied.Min(p => p.X) - FarReachCells, y0 = occupied.Min(p => p.Y) - FarReachCells;
			int x1 = occupied.Max(p => p.X) + FarReachCells, y1 = occupied.Max(p => p.Y) + FarReachCells;
			int columns = x1 - x0 + 1, rows = y1 - y0 + 1;
			var mesh = new OceanMesh { OriginEast = x0 * 256d, OriginNorth = y0 * 256d, Width = columns * 256d, HeightAcross = rows * 256d };
			var open = new Dictionary<(int I0, int I1), int>();
			var rectangles = new List<(int I0, int I1, int J0, int J1)>();
			for (int j = 0; j < rows; ++j) {
				var next = new Dictionary<(int, int), int>();
				for (int i = 0; i < columns;) {
					if (occupied.Contains((x0 + i, y0 + j))) { ++i; continue; }
					int start = i;
					while (i < columns && !occupied.Contains((x0 + i, y0 + j))) ++i;
					var run = (start, i - 1);
					if (open.TryGetValue(run, out int r)) { rectangles[r] = rectangles[r] with { J1 = j }; next[run] = r; }
					else { rectangles.Add((start, i - 1, j, j)); next[run] = rectangles.Count - 1; }
				}
				open = next;
			}
			foreach (var (i0, i1, j0, j1) in rectangles) mesh.AddQuad(i0 * 256d, j0 * 256d, (i1 + 1) * 256d, (j1 + 1) * 256d, 0);
			return mesh;
		}
	}
}
