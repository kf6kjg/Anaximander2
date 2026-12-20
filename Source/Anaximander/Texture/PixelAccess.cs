using System;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace Anaximander {
	/// <summary>
	/// Reads and writes the pixels of a 32-bit Skia bitmap through its pixel memory (ADR 0085), with exactly the results of
	/// <see cref="SKBitmap.GetPixel"/> and <see cref="SKBitmap.SetPixel"/>, which must not be used in the renderer: each <c>SetPixel</c> creates and
	/// disposes a canvas and a paint, whose handles SkiaSharp registers under one process-wide lock, so every render in the process waits on it.
	/// <list type="bullet">
	/// <item><b>Colour types.</b> <see cref="SKColorType.Bgra8888"/> (every renderer bitmap, <see cref="DirectBitmap"/>) and
	/// <see cref="SKColorType.Rgba8888"/>, any row stride (<see cref="SKBitmap.RowBytes"/>). Reads accept premultiplied, unpremultiplied and opaque
	/// alpha types; writes only premultiplied (Skia's <c>SetPixel</c> on the others does not store the colour as given). Any other bitmap is refused
	/// (<see cref="CanRead"/>, <see cref="CanWrite"/>).</item>
	/// <item><b>A read</b> is what <c>GetPixel</c> returns: for a premultiplied bitmap Skia's own unpremultiply (<c>SkUnPreMultiply</c>: a scale
	/// <c>round((255 &lt;&lt; 24) / a)</c> per alpha, <c>(scale * c + 2^23) &gt;&gt; 24</c> per channel in 32-bit arithmetic, alpha 0 giving 0),
	/// otherwise the stored bytes.</item>
	/// <item><b>A write replaces the pixel</b>, as <c>SetPixel</c> does (no blending): the colour premultiplied as <c>(c * a + 127) / 255</c>.</item>
	/// </list>
	/// Both are proved for every (channel, alpha) pair on each supported colour and alpha type against Skia itself (<c>PixelAccessTests</c>).
	/// A row span is valid only while the bitmap lives and must not be kept across an <c>await</c>; after writing, call <see cref="Changed"/> once
	/// (<see cref="SKBitmap.NotifyPixelsChanged"/>). Distinct pixels may be read and written from several threads at once.
	/// </summary>
	internal readonly struct PixelAccess {
		private static readonly uint[] Scales = BuildScales();

		private readonly SKBitmap _bitmap;
		private readonly int _rowBytes;
		private readonly bool _rgba;
		private readonly bool _premultiplied;

		internal int Width { get; }
		internal int Height { get; }

		/// <summary>Whether <see cref="PixelAccess"/> can read this bitmap's pixels.</summary>
		internal static bool CanRead(SKBitmap bitmap) =>
			bitmap != null && bitmap.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888
				&& bitmap.AlphaType is SKAlphaType.Premul or SKAlphaType.Unpremul or SKAlphaType.Opaque;

		/// <summary>Whether <see cref="PixelAccess"/> can write this bitmap's pixels: a premultiplied 32-bit one.</summary>
		internal static bool CanWrite(SKBitmap bitmap) => CanRead(bitmap) && bitmap.AlphaType == SKAlphaType.Premul;

		/// <param name="write">The caller writes: the bitmap must be premultiplied.</param>
		internal PixelAccess(SKBitmap bitmap, bool write = false) {
			ArgumentNullException.ThrowIfNull(bitmap);
			if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Direct pixel access assumes a little-endian machine.");
			if (write ? !CanWrite(bitmap) : !CanRead(bitmap))
				throw new NotSupportedException($"Direct pixel access does not {(write ? "write" : "read")} {bitmap.ColorType} {bitmap.AlphaType} bitmaps.");
			if (bitmap.GetPixels() == IntPtr.Zero) throw new InvalidOperationException("The bitmap has no pixels.");
			_bitmap = bitmap;
			var info = bitmap.Info;
			Width = info.Width;
			Height = info.Height;
			_rowBytes = bitmap.RowBytes;
			_rgba = info.ColorType == SKColorType.Rgba8888;
			_premultiplied = info.AlphaType == SKAlphaType.Premul;
		}

		/// <summary>Row <paramref name="y"/>'s stored pixel values. Valid only while the bitmap lives; never across an <c>await</c>.</summary>
		internal Span<uint> Row(int y) {
			if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
			return MemoryMarshal.Cast<byte, uint>(_bitmap.GetPixelSpan().Slice(y * _rowBytes, Width * 4));
		}

		/// <summary>The colour <see cref="SKBitmap.GetPixel"/> returns for a stored value of this bitmap.</summary>
		internal SKColor Read(uint stored) {
			if (_rgba) stored = SwapRedBlue(stored);
			return _premultiplied ? Unpremultiply(stored) : (SKColor)stored;
		}

		/// <summary>The value <see cref="SKBitmap.SetPixel"/> stores for <paramref name="color"/> in this (premultiplied) bitmap.</summary>
		internal uint Write(SKColor color) {
			uint stored = Premultiply(color);
			return _rgba ? SwapRedBlue(stored) : stored;
		}

		/// <summary>One pixel, as <see cref="SKBitmap.GetPixel"/>. A pass over many pixels should take <see cref="Row"/> once per row instead.</summary>
		internal SKColor Get(int x, int y) {
			if ((uint)x >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(x));
			return Read(Row(y)[x]);
		}

		/// <summary>Replaces one pixel, as <see cref="SKBitmap.SetPixel"/>.</summary>
		internal void Set(int x, int y, SKColor color) {
			if ((uint)x >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(x));
			Row(y)[x] = Write(color);
		}

		/// <summary>
		/// A new bitmap of the same <see cref="SKBitmap.Info"/> holding a copy of <paramref name="bitmap"/>'s pixel bytes, row by row (honouring
		/// <see cref="SKBitmap.RowBytes"/>). The caller disposes it. <see cref="SKBitmap.Copy()"/> is not used: it passes <c>ToShader()</c> to a paint
		/// and never disposes it, so every copy sends one <see cref="SKShader"/> to the finalizer (ADR 0017). Returns null when the copy cannot be allocated.
		/// </summary>
		internal static SKBitmap Copy(SKBitmap bitmap) {
			ArgumentNullException.ThrowIfNull(bitmap);
			var info = bitmap.Info;
			if (bitmap.GetPixels() == IntPtr.Zero) throw new InvalidOperationException("The bitmap has no pixels.");
			var copy = new SKBitmap();
			try {
				if (!copy.TryAllocPixels(info)) { copy.Dispose(); return null; }
				var from = bitmap.GetPixelSpan();
				var to = copy.GetPixelSpan();
				int rowLength = info.Width * info.BytesPerPixel, fromStride = bitmap.RowBytes, toStride = copy.RowBytes;
				for (int y = 0; y < info.Height; ++y) from.Slice(y * fromStride, rowLength).CopyTo(to.Slice(y * toStride, rowLength));
				copy.NotifyPixelsChanged();
				return copy;
			}
			catch {
				copy.Dispose();
				throw;
			}
		}

		/// <summary>Tells Skia the pixels were written (once, after a pass).</summary>
		internal void Changed() => _bitmap.NotifyPixelsChanged();

		/// <summary>Skia's premultiplied BGRA value (0xAARRGGBB, little-endian BGRA bytes) of an unpremultiplied colour.</summary>
		internal static uint Premultiply(SKColor color) {
			uint a = color.Alpha;
			if (a == 255) return (uint)color;
			return a << 24 | (color.Red * a + 127) / 255 << 16 | (color.Green * a + 127) / 255 << 8 | (color.Blue * a + 127) / 255;
		}

		/// <summary>Skia's unpremultiplied colour of a premultiplied BGRA value (<c>SkUnPreMultiply::PMColorToColor</c>), for any stored bytes.</summary>
		internal static SKColor Unpremultiply(uint stored) {
			uint a = stored >> 24;
			if (a == 255) return (SKColor)stored;
			uint scale = Scales[a];
			unchecked {
				uint r = (scale * ((stored >> 16) & 255) + (1u << 23)) >> 24;
				uint g = (scale * ((stored >> 8) & 255) + (1u << 23)) >> 24;
				uint b = (scale * (stored & 255) + (1u << 23)) >> 24;
				return (SKColor)(a << 24 | r << 16 | g << 8 | b);
			}
		}

		private static uint SwapRedBlue(uint value) => (value & 0xFF00FF00u) | (value >> 16 & 0xFFu) | (value & 0xFFu) << 16;

		private static uint[] BuildScales() {
			var scales = new uint[256];
			for (uint a = 1; a < 256; ++a) scales[a] = ((255u << 24) + (a >> 1)) / a;
			return scales;
		}
	}
}
