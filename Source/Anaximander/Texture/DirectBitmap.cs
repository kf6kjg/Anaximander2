// DirectBitmap.cs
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
using SkiaSharp;

namespace Anaximander {
	/// <summary>Owns a Skia BGRA premultiplied pixel buffer. No pinned managed memory.</summary>
	public sealed class DirectBitmap : IDisposable {
		public SKBitmap Bitmap { get; }
		public int Width => Bitmap.Width;
		public int Height => Bitmap.Height;
		public bool Disposed { get; private set; }
		/// <summary>A 3D region drape's water data (ADR 0068), disposed with this bitmap; null otherwise.</summary>
		internal Tiles3D.DrapeWater Water { get; set; }
		public DirectBitmap(int width, int height) {
			if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width));
			Bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
			Bitmap.Erase(SKColors.Transparent);
		}
		public void Dispose() {
			if (Disposed) return;
			Disposed = true;
			Water?.Dispose();
			Bitmap.Dispose();
		}
	}
}
