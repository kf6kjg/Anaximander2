using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Anaximander;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	/// <summary>
	/// ADR 0085: the direct pixel helper gives exactly Skia's <c>GetPixel</c> and <c>SetPixel</c> results, proved for every (channel, alpha) pair on
	/// every colour and alpha type it supports, and <c>SetPixel</c> never comes back into the application (<c>GetPixel</c> only where listed).
	/// </summary>
	[TestFixture, Category("Rendering")]
	public class PixelAccessTests {
		private static readonly SKColorType[] ColorTypes = { SKColorType.Bgra8888, SKColorType.Rgba8888 };

		// Every (channel, alpha) pair: row = alpha, column = channel, with the other two channels varied so no channel is tested only as a copy of another.
		private static SKColor Colour(int channel, int alpha) => new((byte)channel, (byte)(255 - channel), (byte)(channel * 7 + alpha), (byte)alpha);

		[Test]
		public void AWriteStoresExactlyWhatSkiaSetPixelStores([ValueSource(nameof(ColorTypes))] SKColorType type) {
			using var skia = new SKBitmap(new SKImageInfo(256, 256, type, SKAlphaType.Premul));
			using var direct = new SKBitmap(new SKImageInfo(256, 256, type, SKAlphaType.Premul));
			skia.Erase(new SKColor(0, 0, 255)); direct.Erase(new SKColor(0, 0, 255)); // A write replaces the pixel: the old colour must not show.
			var pixels = new PixelAccess(direct, write: true);
			for (int a = 0; a < 256; ++a) {
				var row = pixels.Row(a);
				for (int c = 0; c < 256; ++c) {
					skia.SetPixel(c, a, Colour(c, a));
					row[c] = pixels.Write(Colour(c, a));
				}
			}
			pixels.Changed();
			Assert.That(direct.GetPixelSpan().SequenceEqual(skia.GetPixelSpan()), Is.True, "every stored byte is Skia's");
			pixels.Set(3, 5, new SKColor(0xFF, 0, 0, 0x80));
			Assert.That(direct.GetPixelSpan().Slice(5 * direct.RowBytes + 12, 4).ToArray(),
				Is.EqualTo(type == SKColorType.Bgra8888 ? new byte[] { 0, 0, 128, 128 } : new byte[] { 128, 0, 0, 128 }), "#80FF0000 over anything is premultiplied red, nothing blended");
		}

		[Test]
		public void AReadReturnsExactlyWhatSkiaGetPixelReturns([ValueSource(nameof(ColorTypes))] SKColorType type,
				[Values(SKAlphaType.Premul, SKAlphaType.Unpremul, SKAlphaType.Opaque)] SKAlphaType alpha) {
			using var bitmap = new SKBitmap(new SKImageInfo(256, 256, type, alpha));
			var bytes = bitmap.GetPixelSpan();
			int rowBytes = bitmap.RowBytes;
			// Every stored (channel, alpha) pair, premultiplied or not, including channels above their alpha (not valid premultiplied data, still read).
			for (int a = 0; a < 256; ++a)
				for (int c = 0; c < 256; ++c) {
					int o = a * rowBytes + c * 4;
					bytes[o] = (byte)c; bytes[o + 1] = (byte)(255 - c); bytes[o + 2] = (byte)(c ^ a); bytes[o + 3] = (byte)a;
				}
			bitmap.NotifyPixelsChanged();
			var pixels = new PixelAccess(bitmap);
			int wrong = 0;
			string first = null;
			for (int a = 0; a < 256; ++a) {
				var row = pixels.Row(a);
				for (int c = 0; c < 256; ++c) {
					var expected = bitmap.GetPixel(c, a);
					if (pixels.Read(row[c]) == expected && pixels.Get(c, a) == expected) continue;
					wrong++;
					first ??= $"channel {c}, alpha {a}: {pixels.Read(row[c])} instead of {expected}";
				}
			}
			Assert.That(wrong, Is.Zero, first);
		}

		[Test]
		public void PaddedRowsAreHonoured() {
			var info = new SKImageInfo(5, 3, SKColorType.Bgra8888, SKAlphaType.Premul);
			using var skia = new SKBitmap();
			using var direct = new SKBitmap();
			Assert.That(skia.TryAllocPixels(info, 32) && direct.TryAllocPixels(info, 32), Is.True);
			skia.Erase(SKColors.Transparent); direct.Erase(SKColors.Transparent);
			var pixels = new PixelAccess(direct, write: true);
			for (int y = 0; y < 3; ++y)
				for (int x = 0; x < 5; ++x) {
					var colour = new SKColor((byte)(40 * x), (byte)(70 * y), 200, (byte)(60 + 40 * x + 10 * y));
					skia.SetPixel(x, y, colour);
					pixels.Set(x, y, colour);
				}
			pixels.Changed();
			for (int y = 0; y < 3; ++y)
				for (int x = 0; x < 5; ++x) Assert.That(pixels.Get(x, y), Is.EqualTo(skia.GetPixel(x, y)), $"{x},{y}");
		}

		[Test]
		public void ACopyHasSkiasBytes([ValueSource(nameof(ColorTypes))] SKColorType type,
				[Values(SKAlphaType.Premul, SKAlphaType.Unpremul, SKAlphaType.Opaque)] SKAlphaType alpha, [Values(0, 24)] int padding) {
			var info = new SKImageInfo(37, 11, type, alpha);
			using var source = new SKBitmap();
			Assert.That(source.TryAllocPixels(info, info.RowBytes + padding), Is.True);
			var bytes = source.GetPixelSpan();
			bytes.Fill(0xEE); // the padding holds something else
			var random = new Random(7);
			for (int y = 0; y < info.Height; ++y)
				for (int x = 0; x < info.Width; ++x) {
					int o = y * source.RowBytes + x * 4;
					byte a = (byte)(x % 5 == 0 ? 0 : x % 5 == 1 ? 255 : random.Next(256));
					// Valid data for the alpha type: premultiplied channels never exceed alpha.
					bytes[o] = (byte)(alpha == SKAlphaType.Premul ? random.Next(a + 1) : random.Next(256));
					bytes[o + 1] = (byte)(alpha == SKAlphaType.Premul ? random.Next(a + 1) : random.Next(256));
					bytes[o + 2] = (byte)(alpha == SKAlphaType.Premul ? random.Next(a + 1) : random.Next(256));
					bytes[o + 3] = alpha == SKAlphaType.Opaque ? (byte)255 : a;
				}
			source.NotifyPixelsChanged();
			using var skia = source.Copy();
			using var mine = PixelAccess.Copy(source);
			Assert.That(mine.Info, Is.EqualTo(skia.Info));
			Assert.That(mine.RowBytes, Is.EqualTo(skia.RowBytes));
			if (alpha == SKAlphaType.Unpremul) {
				// Skia's copy of an unpremultiplied bitmap goes through a premultiplied draw and loses bits; no renderer bitmap is one. Ours is exact.
				for (int y = 0; y < info.Height; ++y)
					Assert.That(mine.GetPixelSpan().Slice(y * mine.RowBytes, info.Width * 4).SequenceEqual(source.GetPixelSpan().Slice(y * source.RowBytes, info.Width * 4)), Is.True, $"row {y}");
			}
			else Assert.That(mine.GetPixelSpan().SequenceEqual(skia.GetPixelSpan()), Is.True, "every byte is Skia's copy's");
			var before = source.GetPixelSpan().Slice(0, 4).ToArray();
			mine.GetPixelSpan()[0] ^= 0xFF;
			Assert.That(source.GetPixelSpan().Slice(0, 4).ToArray(), Is.EqualTo(before), "the copy is its own memory");
		}

		[Test]
		public void OtherBitmapsAreRefused() {
			using var gray = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Gray8, SKAlphaType.Opaque));
			using var unpremul = new SKBitmap(new SKImageInfo(4, 4, SKColorType.Bgra8888, SKAlphaType.Unpremul));
			Assert.That(PixelAccess.CanRead(gray), Is.False);
			Assert.Throws<NotSupportedException>(() => new PixelAccess(gray));
			Assert.That(PixelAccess.CanRead(unpremul), Is.True);
			Assert.That(PixelAccess.CanWrite(unpremul), Is.False, "Skia's SetPixel does not store an unpremultiplied colour as given");
			Assert.Throws<NotSupportedException>(() => new PixelAccess(unpremul, write: true));
		}

		/// <summary>The only <c>GetPixel</c> left in the application: <see cref="Texture"/>'s reader, for colour types the helper does not read.</summary>
		private static readonly Dictionary<string, int> AllowedGetPixel = new() { ["Texture/Texture.cs"] = 1 };

		/// <summary>The only <c>.Copy()</c> left in the application, a PBR material's, not a bitmap's.</summary>
		private static readonly Dictionary<string, int> AllowedCopy = new() { ["Pbr/PbrMaterialValues.cs"] = 1 };

		[Test]
		public void SetPixelNeverComesBackAndGetPixelOnlyWhereKept() {
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Anaximander.slnx"))) dir = dir.Parent;
			Assert.That(dir, Is.Not.Null, "the repository root");
			string source = Path.Combine(dir.FullName, "Source", "Anaximander");
			var setPixel = new List<string>();
			var getPixel = new Dictionary<string, int>();
			var copies = new Dictionary<string, int>();
			foreach (string path in Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)) {
				string relative = Path.GetRelativePath(source, path).Replace('\\', '/');
				if (relative.StartsWith("obj/") || relative.StartsWith("bin/")) continue;
				string text = File.ReadAllText(path);
				if (Regex.IsMatch(text, @"\bSetPixel\s*\(")) setPixel.Add(relative);
				int gets = Regex.Matches(text, @"\.GetPixel\s*\(").Count;
				if (gets > 0) getPixel[relative] = gets;
				// SKBitmap.Copy() (with or without a colour type), outside comments.
				string code = string.Join('\n', text.Split('\n').Where(line => !line.TrimStart().StartsWith("//")));
				int copiesHere = Regex.Matches(code, @"\.Copy\(\s*(SKColorType\.\w+\s*)?\)").Count;
				if (copiesHere > 0) copies[relative] = copiesHere;
			}
			Assert.That(setPixel, Is.Empty, "SKBitmap.SetPixel takes SkiaSharp's process-wide handle lock per pixel: use PixelAccess (ADR 0085)");
			Assert.That(getPixel, Is.EquivalentTo(AllowedGetPixel), "SKBitmap.GetPixel only where ADR 0085 kept it: use PixelAccess");
			Assert.That(copies, Is.EquivalentTo(AllowedCopy), "SKBitmap.Copy() sends an undisposed SKShader to the finalizer each call (ADR 0017): use PixelAccess.Copy");
		}
	}
}
