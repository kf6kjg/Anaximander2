// TerrainComposition.cs
//
// The viewer's legacy terrain composition for one region (ADR 0065), written from Firestorm's LLVLComposition::generateHeights and
// LLSurfacePatch::eval: on the region's 1 m lattice, comp = clamp((h + twiddle - start) 4 / range, 0, 3), where start and range are the
// bilinear of the four corners' elevation 1 (start height) and elevation 2 (height RANGE, not a high height), and twiddle is the noise of
// the grid position; and the ramp row r = clamp(0.75 noise2(g / 155 m) + 0.5, 0, 1). Single precision throughout, as the viewer computes.
// The noise is a function of global grid metres only, so it continues across region edges.

using System;
using System.Threading;
using DataReader;
using LibreMetaverse;

namespace Anaximander.ViewerTerrain {
	internal sealed class TerrainComposition {
		/// <summary>The version of this pass's output for the same input (composition, ramp, detail sampling), part of an enabled drape's reuse key.</summary>
		internal const int Version = 1;
		internal const int Size = 256;
		private const float InverseWidth = 1f / Size;
		private const float XyScaleInverse = 1f / 4.9215f;
		private const float LowFrequency = 0.2222222222f;
		private const float RowScaleInverse = 1f / (4.9215f * 7f) * 0.2222222222f;

		private readonly float[] _composition = new float[Size * Size];
		private readonly float[] _row = new float[Size * Size];

		private TerrainComposition() { }

		/// <summary>The viewer's height noise at a grid position (metres), about -12 to 12 m: the composition's "twiddle".</summary>
		internal static float Twiddle(double gridX, double gridY) {
			float x = (float)gridX * XyScaleInverse, y = (float)gridY * XyScaleInverse;
			float twiddle = ViewerNoise.Noise2(x * LowFrequency, y * LowFrequency) * 6.5f;
			// turbulence2(v, 2): the octave at frequency 2, halved, then the one at frequency 1.
			float turbulence = 0f + ViewerNoise.Noise2(2f * x, 2f * y) / 2f;
			turbulence += ViewerNoise.Noise2(x, y);
			twiddle += turbulence * (1.5f * 1.5f);
			return twiddle * 2f;
		}

		/// <summary>The viewer's ramp row at a grid position (metres), 0 to 1.</summary>
		internal static float RampRow(double gridX, double gridY) {
			float x = (float)gridX * RowScaleInverse % 256f, y = (float)gridY * RowScaleInverse % 256f;
			return Math.Clamp(ViewerNoise.Noise2(x, y) * 0.75f + 0.5f, 0f, 1f);
		}

		/// <summary>
		/// The bilinear of the four corners at east fraction <paramref name="x"/> and north fraction <paramref name="y"/>. Halcyon's handshake
		/// sends corners 00, 01, 10, 11 as SW, NW, SE, NE; the viewer files them as its SW, SE, NW, NE and its bilinear weights the second by
		/// the north fraction and the third by the east one, so the two swaps cancel and this is the geographic bilinear.
		/// </summary>
		internal static float Corners(float sw, float se, float nw, float ne, float x, float y) {
			float inverseX = 1f - x, inverseY = 1f - y;
			return inverseX * inverseY * sw + x * inverseY * se + inverseX * y * nw + x * y * ne;
		}

		/// <summary>The composition at one lattice point from its height, start, range and twiddle: 0 to 3 (a NaN, from a zero range, is 0).</summary>
		internal static float Composition(float height, float twiddle, float start, float range) {
			float scaled = (height + twiddle - start) * 4f / range;
			if (float.IsNaN(scaled)) return 0f;
			return Math.Min(3f, Math.Max(0f, scaled));
		}

		/// <summary>The region's lattices: <paramref name="location"/> is its grid location (region units).</summary>
		internal static TerrainComposition Build(Terrain terrain, Vector2 location, CancellationToken cancellationToken) {
			var result = new TerrainComposition();
			double originX = location.X * 256d, originY = location.Y * 256d;
			float swStart = (float)terrain.ElevationSWLow, seStart = (float)terrain.ElevationSELow, nwStart = (float)terrain.ElevationNWLow, neStart = (float)terrain.ElevationNELow;
			float swRange = (float)terrain.ElevationSWHigh, seRange = (float)terrain.ElevationSEHigh, nwRange = (float)terrain.ElevationNWHigh, neRange = (float)terrain.ElevationNEHigh;
			for (int j = 0; j < Size; ++j) {
				cancellationToken.ThrowIfCancellationRequested();
				float y = j * InverseWidth;
				for (int i = 0; i < Size; ++i) {
					float x = i * InverseWidth;
					float start = Corners(swStart, seStart, nwStart, neStart, x, y);
					float range = Corners(swRange, seRange, nwRange, neRange, x, y);
					float height = (float)terrain.GetBlendedHeight(i, j);
					double gridX = originX + i, gridY = originY + j;
					result._composition[j * Size + i] = Composition(height, Twiddle(gridX, gridY), start, range);
					result._row[j * Size + i] = RampRow(gridX, gridY);
				}
			}
			return result;
		}

		/// <summary>The lattice value at point (<paramref name="i"/>, <paramref name="j"/>): tests only.</summary>
		internal (float Composition, float Row) Lattice(int i, int j) => (_composition[j * Size + i], _row[j * Size + i]);

		/// <summary>
		/// The composition and ramp row at region position (<paramref name="x"/>, <paramref name="y"/>) metres, 0 to 255 (east, north): bilinear
		/// between the four lattice points round it, the last index clamped at 255 as the terrain heights are.
		/// </summary>
		internal (double Composition, double Row) At(double x, double y) {
			int x0 = (int)x, y0 = (int)y, x1 = Math.Min(x0 + 1, Size - 1), y1 = Math.Min(y0 + 1, Size - 1);
			double dx = x - x0, dy = y - y0;
			int a = y0 * Size + x0, b = y0 * Size + x1, c = y1 * Size + x0, d = y1 * Size + x1;
			double w00 = (1 - dx) * (1 - dy), w10 = dx * (1 - dy), w01 = (1 - dx) * dy, w11 = dx * dy;
			return (_composition[a] * w00 + _composition[b] * w10 + _composition[c] * w01 + _composition[d] * w11,
				_row[a] * w00 + _row[b] * w10 + _row[c] * w01 + _row[d] * w11);
		}
	}
}
