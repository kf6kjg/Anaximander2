using System;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Anaximander.Tiles3D {
	/// <summary>
	/// A water tile's three values a texel (ADR 0068, 0087), row-major from the north: the bed's depth code, the surface's sun lit share and the bed's sun
	/// share. The file holds them in the smallest pictures a card keeps at one byte a value (ADR 0094): the depth as a grey PNG, and the shares together in a
	/// second one, grey for one share and RGB (red and green used) for two. A share that is 0 or 255 in every texel has no picture; the file states it once.
	/// </summary>
	internal sealed class WaterProperty {
		internal WaterProperty(int width, int height, byte[] depth, byte[] lit, byte[] sun = null) {
			int count = checked(width * height);
			if (width < 1 || height < 1 || depth?.Length != count || lit?.Length != count || sun != null && sun.Length != count)
				throw new ArgumentException("A water property is width x height bytes each of depth, lit share and sun share.");
			Width = width; Height = height; Depth = depth; Lit = lit; Sun = sun ?? new byte[count];
		}

		internal int Width { get; }
		internal int Height { get; }
		internal byte[] Depth { get; }
		internal byte[] Lit { get; }
		internal byte[] Sun { get; }

		/// <summary>The red, green and blue of an opaque picture as depth, lit share and sun share (a parent's composed picture).</summary>
		internal static WaterProperty Of(SKBitmap picture) {
			int width = picture.Width, height = picture.Height;
			byte[] depth = new byte[width * height], lit = new byte[depth.Length], sun = new byte[depth.Length];
			var pixels = new PixelAccess(picture);
			for (int y = 0; y < height; ++y) {
				var row = pixels.Row(y);
				for (int x = 0; x < width; ++x) {
					var c = pixels.Read(row[x]);
					int i = y * width + x;
					depth[i] = c.Red; lit[i] = c.Green; sun[i] = c.Blue;
				}
			}
			return new WaterProperty(width, height, depth, lit, sun);
		}

		/// <summary>The values as one opaque picture (the inverse of <see cref="Of"/>), in the format a decoded property image has.</summary>
		internal SKBitmap ToPicture() {
			var picture = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul));
			var pixels = new PixelAccess(picture, write: true);
			for (int y = 0; y < Height; ++y) {
				var row = pixels.Row(y);
				for (int x = 0; x < Width; ++x) {
					int i = y * Width + x;
					row[x] = pixels.Write(new SKColor(Depth[i], Lit[i], Sun[i], 255));
				}
			}
			pixels.Changed();
			return picture;
		}

		/// <summary>The value every texel has when it is 0 or 255, which a shader reads from a constant exactly as from a picture; null otherwise.</summary>
		internal static byte? Constant(byte[] values) {
			byte first = values[0];
			return first is 0 or 255 && values.AsSpan().IndexOfAnyExcept(first) < 0 ? first : null;
		}

		/// <summary>One value a texel as an 8-bit grey PNG.</summary>
		internal static byte[] EncodeGrey(int width, int height, byte[] values) {
			using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Gray8, SKAlphaType.Opaque));
			Marshal.Copy(values, 0, bitmap.GetPixels(), values.Length);
			return Encode(bitmap);
		}

		/// <summary>Two values a texel as the red and green of an 8-bit RGB PNG (blue 0): PNG has no two-channel form without alpha.</summary>
		internal static byte[] EncodePair(int width, int height, byte[] red, byte[] green) {
			using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque));
			var pixels = new byte[red.Length * 4];
			for (int i = 0; i < red.Length; ++i) { pixels[4 * i] = red[i]; pixels[4 * i + 1] = green[i]; pixels[4 * i + 3] = 255; }
			Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
			return Encode(bitmap);
		}

		private static byte[] Encode(SKBitmap bitmap) {
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(SKEncodedImageFormat.Png, 100) ?? throw new InvalidDataException("Skia cannot encode PNG.");
			return encoded.ToArray();
		}
	}
}
