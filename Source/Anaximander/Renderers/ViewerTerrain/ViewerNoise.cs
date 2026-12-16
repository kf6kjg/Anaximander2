// ViewerNoise.cs
//
// The two-dimensional gradient noise the viewer's legacy terrain uses for its composition and ramp row (ADR 0065): Ken Perlin's
// reference noise, written from the algorithm. Its permutation and gradients are drawn from glibc's rand() after srand(42), in the reference
// order (per index one 1D, two 2D and three 3D draws, then a shuffle), so the pattern is the Linux viewer's. Everything is
// single precision, as the viewer computes it, including the lattice set-up at v + 4096.

using System;

namespace Anaximander.ViewerTerrain {
	internal static class ViewerNoise {
		private const int B = 256, Mask = 0xff;
		private const float Offset = 4096f;
		private static readonly int[] Permutation = new int[B + B + 2];
		private static readonly float[] Gradients = new float[(B + B + 2) * 2];

		static ViewerNoise() {
			var random = new GlibcRandom(42);
			float Draw() => (float)((random.Next() % (B + B)) - B) / B;
			int i;
			for (i = 0; i < B; ++i) {
				Permutation[i] = i;
				Draw(); // the 1D table, unused here
				float gx = Draw(), gy = Draw();
				float scale = 1f / (float)Math.Sqrt(gx * gx + gy * gy);
				Gradients[2 * i] = gx * scale; Gradients[2 * i + 1] = gy * scale;
				Draw(); Draw(); Draw(); // the 3D table, unused here
			}
			while (--i > 0) {
				int k = Permutation[i], j = random.Next() % B;
				Permutation[i] = Permutation[j];
				Permutation[j] = k;
			}
			for (i = 0; i < B + 2; ++i) {
				Permutation[B + i] = Permutation[i];
				Gradients[2 * (B + i)] = Gradients[2 * i]; Gradients[2 * (B + i) + 1] = Gradients[2 * i + 1];
			}
		}

		/// <summary>Tests only: the permutation entry at <paramref name="index"/> (0 to 513).</summary>
		internal static int PermutationAt(int index) => Permutation[index];
		/// <summary>Tests only: the 2D gradient at <paramref name="index"/> (0 to 513).</summary>
		internal static (float X, float Y) GradientAt(int index) => (Gradients[2 * index], Gradients[2 * index + 1]);

		private static void Setup(float v, out int b0, out int b1, out float r0, out float r1) {
			float t = v + Offset;
			int whole = (int)t;
			b0 = whole & Mask;
			b1 = (b0 + 1) & Mask;
			r0 = t - whole;
			r1 = r0 - 1f;
		}

		private static float At(float rx, float ry, int q) => rx * Gradients[2 * q] + ry * Gradients[2 * q + 1];

		/// <summary>The noise at (<paramref name="x"/>, <paramref name="y"/>), about -0.7 to 0.7; periodic in 256 on both axes.</summary>
		internal static float Noise2(float x, float y) {
			Setup(x, out int bx0, out int bx1, out float rx0, out float rx1);
			Setup(y, out int by0, out int by1, out float ry0, out float ry1);
			int i = Permutation[bx0], j = Permutation[bx1];
			int b00 = Permutation[i + by0], b10 = Permutation[j + by0], b01 = Permutation[i + by1], b11 = Permutation[j + by1];
			float sx = rx0 * rx0 * (3f - 2f * rx0);
			float sy = ry0 * ry0 * (3f - 2f * ry0);
			float u = At(rx0, ry0, b00), v = At(rx1, ry0, b10);
			float a = u + sx * (v - u);
			u = At(rx0, ry1, b01); v = At(rx1, ry1, b11);
			float b = u + sx * (v - u);
			return a + sy * (b - a);
		}
	}
}
