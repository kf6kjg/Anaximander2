using System;
using System.Drawing;
using System.IO;
using SkiaSharp;

namespace Anaximander {
	internal static class Imaging {
		internal static readonly SKSamplingOptions Sampling = new(SKFilterMode.Linear, SKMipmapMode.None);
		/// <summary>Linear with mip levels: a reduction by more than 2 averages the source texels it covers (a 4:1 reduction is the 4 x 4 mean).</summary>
		internal static readonly SKSamplingOptions AreaSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
		public static SKColor ToSkia(this Color c) => new(c.R, c.G, c.B, c.A);
		public static Color ToDrawing(this SKColor c) => Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue);
		public static SKBitmap Decode(string path) => SKBitmap.Decode(path)
			?? throw new InvalidDataException($"Cannot decode image '{path}'.");
		public static SKBitmap Resize(SKBitmap original, int width, int height) {
			var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
			try {
				using var canvas = new SKCanvas(bitmap);
				using var image = SKImage.FromBitmap(original);
				using var paint = new SKPaint { BlendMode = SKBlendMode.Src };
				canvas.DrawImage(image, new SKRect(0, 0, width, height), Sampling, paint);
				return bitmap;
			}
			catch { bitmap.Dispose(); throw; }
		}
		public static void Composite(SKBitmap target, SKBitmap source, SKRect rectangle, SKBlendMode blend = SKBlendMode.SrcOver) {
			using var canvas = new SKCanvas(target);
			using var image = SKImage.FromBitmap(source);
			using var paint = new SKPaint { BlendMode = blend };
			canvas.DrawImage(image, rectangle, Sampling, paint);
		}
	}
}
