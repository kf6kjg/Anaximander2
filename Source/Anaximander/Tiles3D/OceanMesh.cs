using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// The 3D ocean's geometry as the server ships it (ADR 0078; it began as the ring and far tiles of ADR 0070): one plain tile of flat
	/// water at <see cref="Height"/> metres, the simulator's default water height, outside every region. Its layout is the old far tile's: rectangles
	/// (runs of a row joined with the same run in the row above) over every 256 m cell within <see cref="FarReachCells"/> region widths of the
	/// regions' extent that is not a region, so the cells beside the regions, which the ring tiles used to cover, are in it. No texture, no ripple
	/// strength: the tile is one constant colour (the 2D far ocean tile's mean), and the page, which draws its own ocean, skips it.
	/// Positions are in the tile's own frame (metres east and north of its south-west corner).
	/// </summary>
	internal sealed class OceanMesh {
		/// <summary>The ocean's height in metres: the simulator's default water height, the level of the 2D void ocean's water (ADR 0066).</summary>
		internal const double Height = TileMesh.DefaultWaterHeight;
		/// <summary>How far the tile reaches past the grid's outermost region, in region widths (256 m): about 32 km, past where the default
		/// environment's haze has taken the water to the horizon's colour.</summary>
		internal const int FarReachCells = 128;

		/// <summary>The corners of every rectangle: metres east and north of <see cref="OriginEast"/> and <see cref="OriginNorth"/>.</summary>
		internal List<(double East, double North)> Vertices { get; } = new();
		internal List<int> Indices { get; } = new();
		/// <summary>Where the tile's south-west corner is in the grid frame, metres.</summary>
		internal double OriginEast { get; private init; }
		internal double OriginNorth { get; private init; }
		/// <summary>The tile's width and height in metres.</summary>
		internal double Width { get; private init; }
		internal double HeightAcross { get; private init; }

		private void AddQuad(double east0, double north0, double east1, double north1) {
			int first = Vertices.Count;
			foreach (var corner in new[] { (east0, north0), (east1, north0), (east1, north1), (east0, north1) }) Vertices.Add(corner);
			Indices.AddRange(new[] { first, first + 1, first + 2, first, first + 2, first + 3 });
		}

		/// <summary>
		/// The plain ocean tile: every 256 m cell within <see cref="FarReachCells"/> of the cells in <paramref name="regions"/> that is not itself one of
		/// them. Null when there are no regions. The tile's south-west corner is the corner of the lowest and westernmost cell reached.
		/// </summary>
		internal static OceanMesh Plain(IReadOnlySet<(int X, int Y)> regions) {
			if (regions.Count == 0) return null;
			int x0 = regions.Min(p => p.X) - FarReachCells, y0 = regions.Min(p => p.Y) - FarReachCells;
			int x1 = regions.Max(p => p.X) + FarReachCells, y1 = regions.Max(p => p.Y) + FarReachCells;
			int columns = x1 - x0 + 1, rows = y1 - y0 + 1;
			var mesh = new OceanMesh { OriginEast = x0 * 256d, OriginNorth = y0 * 256d, Width = columns * 256d, HeightAcross = rows * 256d };
			var open = new Dictionary<(int I0, int I1), int>();
			var rectangles = new List<(int I0, int I1, int J0, int J1)>();
			for (int j = 0; j < rows; ++j) {
				var next = new Dictionary<(int, int), int>();
				for (int i = 0; i < columns;) {
					if (regions.Contains((x0 + i, y0 + j))) { ++i; continue; }
					int start = i;
					while (i < columns && !regions.Contains((x0 + i, y0 + j))) ++i;
					var run = (start, i - 1);
					if (open.TryGetValue(run, out int r)) { rectangles[r] = rectangles[r] with { J1 = j }; next[run] = r; }
					else { rectangles.Add((start, i - 1, j, j)); next[run] = rectangles.Count - 1; }
				}
				open = next;
			}
			foreach (var (i0, i1, j0, j1) in rectangles) mesh.AddQuad(i0 * 256d, j0 * 256d, (i1 + 1) * 256d, (j1 + 1) * 256d);
			return mesh;
		}
	}
}
