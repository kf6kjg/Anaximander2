using System;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// The 3D page's water normal map (ADR 0068): generated here, from code only, never a region's custom map or any asset. It is the same
	/// kind of thing as the simulator's code-made default (a tileable field of small waves), written fresh: periodic value noise in four octaves
	/// (lattices of 4, 8, 16 and 32 cells across the tile, amplitudes halving), its central-difference slopes scaled to an RMS slope of
	/// <see cref="RmsSlope"/>, stored as a tangent-space normal <c>(n + 1) / 2</c> in 8-bit RGB (x east, y north with image row 0 the north edge,
	/// z up). Deterministic: the same bytes every time, published once under its content name (<see cref="Tileset.WaterNormalNameFor"/>).
	/// </summary>
	internal static class WaterNormalTexture {
		internal const int Size = 256;
		internal const double RmsSlope = 0.15;
		private static readonly int[] Lattices = { 4, 8, 16, 32 };

		private static readonly Lazy<byte[]> Png = new(Encode);

		/// <summary>The map's PNG bytes.</summary>
		internal static byte[] Bytes => Png.Value;

		/// <summary>The map as RGB bytes, row-major from the north row.</summary>
		internal static byte[] Rgb() {
			var height = new double[Size * Size];
			double amplitude = 1;
			for (int o = 0; o < Lattices.Length; ++o, amplitude *= 0.5) {
				int cells = Lattices[o];
				double step = (double)Size / cells;
				for (int row = 0; row < Size; ++row)
					for (int column = 0; column < Size; ++column) {
						double gx = column / step, gy = row / step;
						int x0 = (int)Math.Floor(gx), y0 = (int)Math.Floor(gy);
						double fx = Smooth(gx - x0), fy = Smooth(gy - y0);
						double Value(int x, int y) => Lattice(o, ((x % cells) + cells) % cells, ((y % cells) + cells) % cells);
						double top = Value(x0, y0) + (Value(x0 + 1, y0) - Value(x0, y0)) * fx;
						double bottom = Value(x0, y0 + 1) + (Value(x0 + 1, y0 + 1) - Value(x0, y0 + 1)) * fx;
						height[row * Size + column] += amplitude * (top + (bottom - top) * fy);
					}
			}
			var slopeEast = new double[Size * Size];
			var slopeNorth = new double[Size * Size];
			double sum = 0;
			for (int row = 0; row < Size; ++row)
				for (int column = 0; column < Size; ++column) {
					double H(int c, int r) => height[((r + Size) % Size) * Size + (c + Size) % Size];
					double east = (H(column + 1, row) - H(column - 1, row)) / 2;
					// Row 0 is north: north is the decreasing row.
					double north = (H(column, row - 1) - H(column, row + 1)) / 2;
					slopeEast[row * Size + column] = east;
					slopeNorth[row * Size + column] = north;
					sum += east * east + north * north;
				}
			double scale = sum > 0 ? RmsSlope / Math.Sqrt(sum / (Size * Size)) : 0;
			var rgb = new byte[Size * Size * 3];
			for (int i = 0; i < Size * Size; ++i) {
				double nx = -slopeEast[i] * scale, ny = -slopeNorth[i] * scale, nz = 1;
				double length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
				rgb[3 * i] = Byte(nx / length); rgb[3 * i + 1] = Byte(ny / length); rgb[3 * i + 2] = Byte(nz / length);
			}
			return rgb;
		}

		private static byte Byte(double n) => (byte)Math.Clamp((int)Math.Round((n + 1) * 127.5, MidpointRounding.AwayFromZero), 0, 255);

		private static double Smooth(double t) => t * t * t * (t * (t * 6 - 15) + 10);

		/// <summary>A lattice value in -1..1 from an integer hash of the octave and cell (a fixed mixing function, no random generator).</summary>
		private static double Lattice(int octave, int x, int y) {
			ulong h = 0x9E3779B97F4A7C15UL * (ulong)(octave + 1) ^ (ulong)x * 0xBF58476D1CE4E5B9UL ^ (ulong)y * 0x94D049BB133111EBUL;
			h ^= h >> 30; h *= 0xBF58476D1CE4E5B9UL; h ^= h >> 27; h *= 0x94D049BB133111EBUL; h ^= h >> 31;
			return (h >> 11) * (2.0 / (1UL << 53)) - 1;
		}

		private static byte[] Encode() {
			var rgb = Rgb();
			using var bitmap = new SKBitmap(new SKImageInfo(Size, Size, SKColorType.Rgba8888, SKAlphaType.Opaque));
			var pixels = new byte[Size * Size * 4];
			for (int i = 0; i < Size * Size; ++i) { pixels[4 * i] = rgb[3 * i]; pixels[4 * i + 1] = rgb[3 * i + 1]; pixels[4 * i + 2] = rgb[3 * i + 2]; pixels[4 * i + 3] = 255; }
			Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("Skia cannot encode PNG.");
			return encoded.ToArray();
		}
	}
}
