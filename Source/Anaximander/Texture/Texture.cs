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
using System.Collections.Immutable;
using System.Threading;
using Chattel.Stratus;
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
		internal ImmutableArray<TextureMip> Levels { get; }

		public Texture(Color? color = null, double? opaqueShare = null) {
			AverageColor = color ?? BLANK_TEXTURE_COLOR;
			OpaqueShare = opaqueShare ?? (AverageColor.A >= OpaqueAlpha ? 1d : 0d);
			ValidateCoverage(OpaqueShare);
			Levels = ImmutableArray.Create(new TextureMip(1, 1, ImmutableArray.Create(
				AverageColor.R, AverageColor.G, AverageColor.B, AverageColor.A)));
		}

		/// <param name="maximumAxis">The chain's cap per axis: 32 for every texture (ADR 0027), 64 for a terrain slot's detail (ADR 0065).</param>
		internal Texture(ImmutableArray<TextureMip> levels, double opaqueShare, int maximumAxis = TextureMipBuilder.MaximumAxis) {
			TextureMipBuilder.ValidateLevels(levels, maximumAxis);
			ValidateCoverage(opaqueShare);
			Levels = levels; OpaqueShare = opaqueShare;
			var pixel = levels[0].Pixels;
			AverageColor = Color.FromArgb(pixel[3], pixel[0], pixel[1], pixel[2]);
		}

		private static void ValidateCoverage(double coverage) {
			if (!double.IsFinite(coverage) || coverage < 0 || coverage > 1)
				throw new InvalidDataException("Invalid texture coverage.");
		}

		public static Texture FromAsset(StratusAsset asset, CancellationToken cancellationToken = default) => FromAsset(asset, cancellationToken, TextureMipBuilder.MaximumAxis);

		/// <summary>As <see cref="FromAsset(StratusAsset, CancellationToken)"/>, with the mip cap per axis: 32 (ADR 0027) or 64 for a terrain slot (ADR 0065).</summary>
		/// <param name="ignoreAlpha">Plain area averages with every texel opaque (a terrain slot's detail chain, ADR 0065); else alpha-weighted.</param>
		internal static Texture FromAsset(StratusAsset asset, CancellationToken cancellationToken, int maximumAxis, bool ignoreAlpha = false) {
			try {
				var decoded = BoundedTextureDecoder.Decode(asset, cancellationToken);
				return FromRgba(decoded.Width, decoded.Height, decoded.Rgba, cancellationToken, maximumAxis, ignoreAlpha);
			}
			catch (Exception error) when (error is not OutOfMemoryException && error is not OperationCanceledException) {
				throw new TextureDecodeException(asset.Id, error);
			}
		}

		public static Color ComputeAverageColor(SKBitmap bitmap) => FromBitmap(bitmap).AverageColor;

		internal static Texture FromBitmap(SKBitmap bitmap, CancellationToken cancellationToken = default) {
			long pixels = (long)bitmap.Width * bitmap.Height;
			if (pixels < 1 || pixels > TextureMipBuilder.MaximumSourcePixels
				|| bitmap.Width > TextureMipBuilder.MaximumSourceAxis || bitmap.Height > TextureMipBuilder.MaximumSourceAxis)
				throw new InvalidDataException("Decoded texture exceeds processing bounds.");
			var rgba = new byte[checked((int)pixels * 4)];
			// The unpremultiplied value, regardless of storage type: through the pixel memory for the 32-bit types (ADR 0085), else through
			// Skia's GetPixel (kept here only, for the other colour types a caller may hand in; it takes no global lock).
			var direct = PixelAccess.CanRead(bitmap) ? new PixelAccess(bitmap) : (PixelAccess?)null;
			int width = bitmap.Width, height = bitmap.Height;
			for (int y = 0; y < height; ++y) {
				cancellationToken.ThrowIfCancellationRequested();
				for (int x = 0; x < width; ++x) {
					var pixel = direct is { } access ? access.Get(x, y) : bitmap.GetPixel(x, y);
					int offset = (y * width + x) * 4;
					rgba[offset] = pixel.Red; rgba[offset + 1] = pixel.Green;
					rgba[offset + 2] = pixel.Blue; rgba[offset + 3] = pixel.Alpha;
				}
			}
			return FromRgba(bitmap.Width, bitmap.Height, rgba, cancellationToken);
		}

		internal static Texture FromRgba(int width, int height, ReadOnlySpan<byte> rgba, CancellationToken cancellationToken = default,
				int maximumAxis = TextureMipBuilder.MaximumAxis, bool ignoreAlpha = false) {
			var result = TextureMipBuilder.Build(width, height, rgba, cancellationToken, maximumAxis, ignoreAlpha);
			return new Texture(result.Levels, result.OpaqueShare, maximumAxis);
		}

	}

	public sealed class TextureDecodeException : IOException {
		public TextureDecodeException(Guid id, Exception inner)
			: base($"Cannot decode texture {id}.", inner) { }
	}
}
