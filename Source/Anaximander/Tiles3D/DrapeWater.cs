using System;
using SkiaSharp;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// What a region drape drawn with environments adds for the 3D page's view-dependent water (ADR 0068), texel for texel with the drape
	/// (image row 0 north): the <b>bed</b> picture (the drape itself on land; under water the lit bed before any water fog, D's lighting with the
	/// sun's share, point lights and projectors, then the display step), and per texel the water's depth (<see cref="Eep.WaterView.DepthCode"/> in the
	/// tile's <see cref="Range"/>, 0 on land), the surface's sun lit share (0..255, 0 on land) and the bed's own sun share. Owned by the drape's <see cref="DirectBitmap"/> and disposed with it.
	/// </summary>
	internal sealed class DrapeWater : IDisposable {
		internal int Width { get; }
		internal int Height { get; }
		/// <summary>Encoded lit bed colours of submerged texels while the drape is drawn; then the displayed bed picture.</summary>
		internal SKColor[] LitBed { get; }
		internal bool[] Submerged { get; }
		internal byte[] Depth { get; }
		/// <summary>The depth range <see cref="Depth"/>'s codes are in (<see cref="Eep.WaterView.DepthRangeOf"/>): 64 m, or the region's deepest bed where that
		/// is deeper, which the tile then states.</summary>
		internal double Range { get; set; } = Eep.WaterView.DepthRange;
		internal byte[] Lit { get; }
		/// <summary>The bed's sun share per texel (ADR 0087: <see cref="Eep.Underwater.SunShare"/>, 0..255, 0 on land): the property image's
		/// blue channel, which the page's caustic gain multiplies.</summary>
		internal byte[] Sun { get; }
		/// <summary>The displayed bed picture, set when the drape is finished.</summary>
		internal SKBitmap Bed { get; set; }
		/// <summary>What lies across each edge (east, west, north, south) at its 257 samples, for the water's side panes (ADR 0068):
		/// the adjacent region's terrain or water, whichever is higher, or <see cref="TileMesh.DefaultWaterHeight"/> where no region
		/// is known (the planned grid-wide ocean's level). Null: no panes (no neighbourhood was read).</summary>
		internal double[][] Across { get; set; }

		/// <summary>The <see cref="Across"/> samples of a region's neighbourhood; null without one.</summary>
		internal static double[][] AcrossOf(Structures.Neighbourhood hood) {
			if (hood == null) return null;
			var across = new double[4][];
			for (int edge = 0; edge < 4; ++edge) {
				var (bx, by) = edge switch { 0 => (2, 1), 1 => (0, 1), 2 => (1, 2), _ => (1, 0) };
				var ground = hood.GroundOf(bx, by);
				across[edge] = new double[TileMesh.GridSize];
				for (int s = 0; s < TileMesh.GridSize; ++s) {
					if (ground is not { } g) { across[edge][s] = TileMesh.DefaultWaterHeight; continue; }
					// Just across the edge: the neighbour's own square clamps the point to its nearest sample.
					var (x, y) = edge switch { 0 => (256.0, (double)s), 1 => (-1.0, (double)s), 2 => ((double)s, 256.0), _ => ((double)s, -1.0) };
					double height = g.Height(x, Math.Clamp(y, -1, 256));
					across[edge][s] = Math.Max(double.IsFinite(height) ? height : g.Water, g.Water);
				}
			}
			return across;
		}

		internal DrapeWater(int width, int height) {
			Width = width; Height = height;
			int count = checked(width * height);
			LitBed = new SKColor[count]; Submerged = new bool[count]; Depth = new byte[count]; Lit = new byte[count]; Sun = new byte[count];
		}

		/// <summary>Whether any texel is under the water.</summary>
		internal bool Any => Array.IndexOf(Submerged, true) >= 0;

		public void Dispose() { Bed?.Dispose(); Bed = null; }
	}
}
