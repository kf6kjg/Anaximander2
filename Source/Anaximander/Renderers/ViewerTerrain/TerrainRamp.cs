// TerrainRamp.cs
//
// The viewer's terrain alpha ramp as an analytic fit (ADR 0065). The viewer blends its four detail textures
// through a 256 x 256 single-channel ramp image sampled at (composition, row noise): each row falls from 254/255 to about 2/255 across the
// composition axis, where and how sharply varying from row to row. The image was read for fitting only; nothing of it is carried here
// except these 29 fitted numbers.
//
// ramp(x, r) = LO + (HI - LO) (1 - w^A)^B, with w = x + sum over k = 1..3 of c_k(r) sin(pi k x) / (pi k), clamped to [0, 1], where c_k is a
// Chebyshev series of degree 8 in 2r - 1. Error against the image over its 65,536 texels (1/255 units): RMS 6.94, mean absolute 5.39, 95th
// percentile 13.7, largest 34.1.
//
// Like the viewer's image, the fit is sampled bilinearly with clamp from a 256 x 256 table of its values at the texel centres; the table is
// built at first use and is never stored or shipped.

using System;

namespace Anaximander.ViewerTerrain {
	internal static class TerrainRamp {
		internal const int Size = 256;
		/// <summary>The ramp's value at the start (composition 0) and the end (composition 1) of every row.</summary>
		internal const double High = 254d / 255d, Low = 2d / 255d;
		private const double ExponentA = 3.473977, ExponentB = 2.132937;
		private static readonly double[,] Warp = {
			{ 0.4774, -0.1784, -0.1290, -0.0279, 0.1110, -0.0488, -0.0297, 0.1449, 0.0469 },
			{ 0.1866, -0.3590, -0.1816, 0.1663, 0.1112, -0.0079, 0.2107, 0.1682, -0.1238 },
			{ 0.0234, -0.2660, -0.0812, -0.0391, -0.0576, 0.1758, 0.2107, -0.0467, -0.1670 },
		};
		private static readonly double[] Table = BuildTable();

		/// <summary>The fitted ramp at composition coordinate <paramref name="x"/> and row <paramref name="r"/>, both 0 to 1.</summary>
		internal static double Fit(double x, double r) {
			double z = 2 * r - 1, w = x;
			for (int k = 0; k < Warp.GetLength(0); ++k) {
				// Chebyshev series by Clenshaw's recurrence.
				double b1 = 0, b2 = 0;
				for (int n = Warp.GetLength(1) - 1; n >= 1; --n) { double b0 = 2 * z * b1 - b2 + Warp[k, n]; b2 = b1; b1 = b0; }
				double c = z * b1 - b2 + Warp[k, 0];
				w += c * Math.Sin(Math.PI * (k + 1) * x) / (Math.PI * (k + 1));
			}
			w = Math.Clamp(w, 0, 1);
			return Low + (High - Low) * Math.Pow(1 - Math.Pow(w, ExponentA), ExponentB);
		}

		private static double[] BuildTable() {
			var table = new double[Size * Size];
			for (int row = 0; row < Size; ++row)
				for (int column = 0; column < Size; ++column)
					table[row * Size + column] = Fit((column + 0.5) / Size, (row + 0.5) / Size);
			return table;
		}

		/// <summary>The ramp as the viewer samples its image: bilinear between texel centres, clamped at the edges (s along the composition, t the row).</summary>
		internal static double Sample(double s, double t) {
			double u = Math.Clamp(s * Size - 0.5, 0, Size - 1), v = Math.Clamp(t * Size - 0.5, 0, Size - 1);
			int x0 = Math.Min((int)u, Size - 2), y0 = Math.Min((int)v, Size - 2);
			double ax = u - x0, ay = v - y0;
			int i = y0 * Size + x0;
			double top = Table[i] + (Table[i + 1] - Table[i]) * ax;
			double bottom = Table[i + Size] + (Table[i + Size + 1] - Table[i + Size]) * ax;
			return top + (bottom - top) * ay;
		}

		/// <summary>
		/// The weights of the four detail textures at composition <paramref name="composition"/> (0 to 3) and ramp row <paramref name="row"/>
		/// (0 to 1), as the viewer's <c>mix(mix(t3, t2, a2), mix(t1, t0, a1), aFinal)</c> with a1, a2 and aFinal read at the composition, the
		/// composition less 2 and less 1. They sum to 1.
		/// </summary>
		internal static (double W0, double W1, double W2, double W3) Weights(double composition, double row) {
			double a1 = Sample(composition, row), a2 = Sample(composition - 2, row), final = Sample(composition - 1, row);
			return (a1 * final, (1 - a1) * final, a2 * (1 - final), (1 - a2) * (1 - final));
		}
	}
}
