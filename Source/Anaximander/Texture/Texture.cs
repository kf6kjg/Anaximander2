// Texture.cs
//
// Author:
//       Ricky Curtice <ricky@rwcproductions.com>
//
// Copyright (c) 2016 Richard Curtice
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

using System;
using System.Drawing;
using System.IO;
using ChattelAssetTools;
using InWorldz.Data.Assets.Stratus;
using SkiaSharp;

namespace Anaximander {
	/// <summary>Immutable color and visibility summary of a decoded texture.</summary>
	public sealed class Texture {
		private const byte OpaqueAlpha = 250; // The first 8-bit alpha at or above 0.98.

		public static readonly string BLANK_TEXTURE_ID = "5748decc-f629-461c-9a36-a35a221fe21f";
		public static readonly Color BLANK_TEXTURE_COLOR = Color.White;

		// some hardcoded terrain UUIDs that work with SL 1.20 (the four default textures and "Blank").
		// The color-values were chosen by someone in old OpenSim code because they "look right"
		public static readonly string TERRAIN_TEXTURE_1_ID = "0bc58228-74a0-7e83-89bc-5c23464bcec5";
		public static readonly string TERRAIN_TEXTURE_2_ID = "63338ede-0037-c4fd-855b-015d77112fc8";
		public static readonly string TERRAIN_TEXTURE_3_ID = "303cd381-8560-7579-23f1-f0a880799740";
		public static readonly string TERRAIN_TEXTURE_4_ID = "53a2f406-4895-1d13-d541-d2e3b86bc19c";
		public static readonly Color TERRAIN_TEXTURE_1_COLOR = Color.FromArgb(165, 137, 118);
		public static readonly Color TERRAIN_TEXTURE_2_COLOR = Color.FromArgb(69, 89, 49);
		public static readonly Color TERRAIN_TEXTURE_3_COLOR = Color.FromArgb(162, 154, 141);
		public static readonly Color TERRAIN_TEXTURE_4_COLOR = Color.FromArgb(200, 200, 200);

		public static readonly Texture DEFAULT = new Texture();

		public Color AverageColor { get; }
		public double OpaqueShare { get; }

		public Texture(Color? color = null, double? opaqueShare = null) {
			AverageColor = color ?? BLANK_TEXTURE_COLOR;
			OpaqueShare = opaqueShare ?? (AverageColor.A >= OpaqueAlpha ? 1d : 0d);
			if (!double.IsFinite(OpaqueShare) || OpaqueShare < 0 || OpaqueShare > 1)
				throw new ArgumentOutOfRangeException(nameof(opaqueShare));
		}

		public static Texture FromAsset(StratusAsset asset) {
			try {
				// Reject corrupt/unsupported signatures before the permissive codec entry point.
				var bytes = asset.Data ?? Array.Empty<byte>();
				bool jpeg2000 = bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0x4f && bytes[2] == 0xff && bytes[3] == 0x51;
				bool jp2 = bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0, 12, 106, 80, 32, 32, 13, 10, 135, 10 });
				bool jpeg = bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;
				if (!((asset.Type == 0 && (jpeg2000 || jp2)) || (asset.Type == 19 && jpeg)))
					throw new InvalidDataException("Unsupported or corrupt texture encoding/type.");
				using var bitmap = asset.ToImage(); // AssetTools transfers ownership.
				if (bitmap == null) throw new InvalidDataException("Empty or unsupported image asset.");
				return FromBitmap(bitmap);
			}
			catch (Exception error) when (error is not OutOfMemoryException && error is not OperationCanceledException) {
				throw new TextureDecodeException(asset.Id, error);
			}
		}

		public static Color ComputeAverageColor(SKBitmap bitmap) => FromBitmap(bitmap).AverageColor;

		internal static Texture FromBitmap(SKBitmap bitmap) {
			long count = (long)bitmap.Width * bitmap.Height;
			if (count == 0) throw new InvalidDataException("Empty decoded image.");

			long r = 0, g = 0, b = 0, alpha = 0, opaque = 0;
			for (int y = 0; y < bitmap.Height; ++y)
				for (int x = 0; x < bitmap.Width; ++x) {
					var pixel = bitmap.GetPixel(x, y); // Skia returns unpremultiplied RGBA channels.
					int a = pixel.Alpha;
					r += pixel.Red * a;
					g += pixel.Green * a;
					b += pixel.Blue * a;
					alpha += a;
					if (a >= OpaqueAlpha) ++opaque;
				}

			// Average premultiplied channels over the whole image, then restore straight RGB.
			var color = alpha == 0 ? Color.FromArgb(0, 0, 0, 0)
				: Color.FromArgb((int)(alpha / count), (int)(r / alpha), (int)(g / alpha), (int)(b / alpha));
			return new Texture(color, (double)opaque / count);
		}
	}

	public sealed class TextureDecodeException : IOException {
		public TextureDecodeException(Guid id, Exception inner)
			: base($"Cannot decode texture {id}.", inner) { }
	}
}
