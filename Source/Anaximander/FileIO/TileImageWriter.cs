// TileImageWriter.cs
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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Anaximander.Configuration;
using SkiaSharp;

namespace Anaximander {
	public class TileImageWriter {
		private static readonly log4net.ILog LOG = log4net.LogManager.GetLogger(typeof(TileImageWriter));
		private readonly ImageFormats _imageFormat;
		private readonly DirectoryInfo _tileFolder;
		private readonly DirectoryInfo _reverseLookupFolder;
		private readonly DirectoryInfo _rawImageFolder;
		private readonly string _tileNameFormat;
		private readonly string _oceanTileName;
		private readonly int _pixelSize;

		public TileImageWriter(AppConfiguration config) {
			var tile = config.MapTileInfo;
			string format = tile.ImageFormat;
			if (!Enum.TryParse(format, true, out _imageFormat) || !Enum.IsDefined(_imageFormat))
				throw new ArgumentException($"Invalid image format '{format}'. Expected JPEG or PNG.");
			_tileNameFormat = tile.TileNameFormat;
			_oceanTileName = tile.OceanTileName;
			_pixelSize = tile.PixelScale;
			if (_pixelSize < 1) throw new ArgumentOutOfRangeException("PixelScale");
			_tileFolder = Directory.CreateDirectory(config.Folders.MapTilePath);
			_reverseLookupFolder = Directory.CreateDirectory(Path.Combine(_tileFolder.FullName, Constants.ReverseLookupPath));
			_rawImageFolder = Directory.CreateDirectory(Path.Combine(_tileFolder.FullName, Constants.RawImagePath,
				"png-v1", _pixelSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));

		}

		/// <summary>The output folder (MapTilePath), full path.</summary>
		internal string TileFolder => _tileFolder.FullName;

		/// <summary>The public file name (no folder) of a tile in the configured naming scheme and format.</summary>
		internal string TileFileName(int x, int y, int zoom) => PrepareTileFilename(x, y, zoom);

		/// <summary>The public file name of the ocean tile.</summary>
		internal string OceanTileFileName => PrepareTileFilename(_oceanTileName);

		/// <summary>The configured naming scheme and image format ("PNG" or "JPEG"), as the ocean ring's manifest records them (ADR 0051).</summary>
		internal string TileNameFormat => _tileNameFormat;
		internal string ImageFormatName => _imageFormat == ImageFormats.PNG ? "PNG" : "JPEG";

		/// <summary>The file name a naming scheme and format give a tile, or null when the scheme is not a valid one (exactly one each of
		/// <c>{X}</c>, <c>{Y}</c>, <c>{Z}</c>, no other braces, no directory separators or NUL, as configuration validation requires) or the
		/// format is neither PNG nor JPEG.</summary>
		internal static string SchemeFileName(string tileNameFormat, string imageFormat, int x, int y, int zoom) {
			if (string.IsNullOrWhiteSpace(tileNameFormat) || tileNameFormat.IndexOfAny(new[] { '/', '\\', '\0', '\n', '\r' }) >= 0) return null;
			string rest = tileNameFormat;
			foreach (string token in new[] { "{X}", "{Y}", "{Z}" }) {
				int first = rest.IndexOf(token, StringComparison.Ordinal);
				if (first < 0 || rest.IndexOf(token, first + 1, StringComparison.Ordinal) >= 0) return null;
				rest = rest.Replace(token, "");
			}
			if (rest.Contains('{') || rest.Contains('}')) return null;
			string extension = imageFormat == "PNG" ? ".png" : imageFormat == "JPEG" ? ".jpg" : null;
			if (extension == null) return null;
			return tileNameFormat.Replace("{X}", x.ToString(System.Globalization.CultureInfo.InvariantCulture))
				.Replace("{Y}", y.ToString(System.Globalization.CultureInfo.InvariantCulture))
				.Replace("{Z}", zoom.ToString(System.Globalization.CultureInfo.InvariantCulture)) + extension;
		}

		/// <summary>The zlib level of PNG files drawn by the ocean features while environments are enabled (ring tiles, the far ocean tile, zoom
		/// tiles and their caches; ADR 0051 amendment): textured water barely compresses, and level 1 with the Sub filter encodes about 4.5 times faster
		/// than Skia's default for 3 to 6 % more bytes. Classic output keeps Skia's default encoder byte for byte.</summary>
		internal const int FastPngLevel = 1;

		public DateTimeOffset? GetTileModDate(int x, int y, int zoom) {
			var path = TilePath(x, y, zoom);
			return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
		}

		public void WriteTile(int x, int y, int zoom, Guid regionId, SKBitmap bitmap, CancellationToken cancellationToken = default, bool fastPng = false) {
			WriteImage(TilePath(x, y, zoom), bitmap,
				_imageFormat == ImageFormats.PNG ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, cancellationToken, fastPng);
			WriteLookup(x, y, zoom, regionId, cancellationToken);
		}

		/// <summary>
		/// Writes a region's placeholder, drawn or supplied, unless the tile holds the same bytes already (ADR 0100). Whether it was written, and so whether what is composed
		/// from it changed. Supplied bytes and the public naming are preserved.
		/// </summary>
		internal bool WritePlaceholder(int x, int y, Guid regionId, byte[] bytes, CancellationToken cancellationToken) {
			bool written = AtomicFile.WriteIfDifferent(TilePath(x, y, 1), bytes, cancellationToken);
			WriteLookup(x, y, 1, regionId, cancellationToken);
			return written;
		}

		/// <summary>A tile's bytes in the configured format.</summary>
		internal byte[] Encode(SKBitmap bitmap, bool fastPng = false) {
			using var encoded = new MemoryStream();
			EncodeTo(encoded, bitmap, _imageFormat == ImageFormats.PNG ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, fastPng);
			return encoded.ToArray();
		}

		/// <summary>The size and time of a base tile's file, or null when there is none.</summary>
		internal Reuse.FileStamp? StampOf(int x, int y) => Reuse.FileStamp.Of(TilePath(x, y, 1));

		/// <summary>Whether a zoom tile and its lossless cache are both there.</summary>
		internal bool HasZoomTile(int x, int y, int zoom) => Reuse.FileStamp.Of(TilePath(x, y, zoom)) != null && Reuse.FileStamp.Of(RawPath(x, y, zoom)) != null;

		/// <summary>Writes a region's <c>by_uuid</c> file unless it says the same already.</summary>
		internal void WriteLookup(int x, int y, int zoom, Guid id, CancellationToken cancellationToken) {
			if (zoom != 1 || id == Guid.Empty) return;
			AtomicFile.WriteIfDifferent(Path.Combine(_reverseLookupFolder.FullName, id.ToString()), Encoding.UTF8.GetBytes($"{x},{y}"), cancellationToken);
		}

		public void WriteRawTile(int x, int y, int zoom, SKBitmap bitmap, CancellationToken cancellationToken = default, bool fastPng = false) {
			if (bitmap.Width != _pixelSize * 2 || bitmap.Height != _pixelSize * 2)
				throw new InvalidDataException("Raw zoom cache dimensions differ from twice PixelScale.");
			WriteImage(RawPath(x, y, zoom), bitmap, SKEncodedImageFormat.Png, cancellationToken, fastPng);
		}

		/// <summary>Writes the ocean tile unless it holds the same bytes already.</summary>
		public void WriteOceanTile(SKBitmap bitmap, CancellationToken cancellationToken = default, bool fastPng = false) =>
			AtomicFile.WriteIfDifferent(Path.Combine(_tileFolder.FullName, PrepareTileFilename(_oceanTileName)), Encode(bitmap, fastPng), cancellationToken);

		private static void WriteImage(string path, SKBitmap bitmap, SKEncodedImageFormat format, CancellationToken cancellationToken, bool fastPng = false) {
			AtomicFile.Write(path, output => EncodeTo(output, bitmap, format, fastPng), cancellationToken);
		}

		private static void EncodeTo(Stream output, SKBitmap bitmap, SKEncodedImageFormat format, bool fastPng) {
			if (fastPng && format == SKEncodedImageFormat.Png) {
				using var pixmap = bitmap.PeekPixels() ?? throw new InvalidDataException("Cannot read the tile's pixels.");
				using var fast = pixmap.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.Sub, FastPngLevel))
					?? throw new InvalidDataException("Skia cannot encode PNG.");
				fast.SaveTo(output);
				return;
			}
			using var image = SKImage.FromBitmap(bitmap);
			using var encoded = image.Encode(format, format == SKEncodedImageFormat.Jpeg ? 75 : 100)
				?? throw new InvalidDataException($"Skia cannot encode {format}.");
			encoded.SaveTo(output);
		}

		private string TilePath(int x, int y, int zoom) => Path.Combine(_tileFolder.FullName, PrepareTileFilename(x, y, zoom));
		private string RawPath(int x, int y, int zoom) => Path.Combine(_rawImageFolder.FullName, $"{TileTreeNode.MakeId(x, y, zoom)}.png");
		private string PrepareTileFilename(int x, int y, int zoom) => PrepareTileFilename(_tileNameFormat
			.Replace("{X}", x.ToString()).Replace("{Y}", y.ToString()).Replace("{Z}", zoom.ToString()));
		private string PrepareTileFilename(string name) => name + (_imageFormat == ImageFormats.PNG ? ".png" : ".jpg");

		public SKBitmap LoadTile(int x, int y, int zoom) => Imaging.Decode(TilePath(x, y, zoom));
		public SKBitmap LoadRawTile(int x, int y, int zoom) {
			string path = RawPath(x, y, zoom);
			if (!File.Exists(path)) return null;
			// Check actual encoding, not only the extension. Legacy TIFF is never probed.
			using var stream = File.OpenRead(path);
			Span<byte> signature = stackalloc byte[8];
			stream.ReadExactly(signature);
			if (!signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
				throw new InvalidDataException($"Raw cache is not PNG: {path}");
			stream.Position = 0;
			var bitmap = SKBitmap.Decode(stream) ?? throw new InvalidDataException($"Corrupt raw cache: {path}");
			if (bitmap.Width == _pixelSize * 2 && bitmap.Height == _pixelSize * 2) return bitmap;
			bitmap.Dispose();
			throw new InvalidDataException($"Raw cache dimensions differ: {path}");
		}

        /// <param name="keepBase">Base (zoom 1) positions that are not regions but must be kept: the ocean ring's positions while environments
        /// are enabled (ADR 0051), whose files the ring's own ownership rules manage, ours or an operator's.</param>
        public void RemoveDeadTiles(DataReader.RDBMap map, IEnumerable<string> superTiles, CancellationToken cancellationToken = default,
                IReadOnlySet<(int X, int Y)> keepBase = null) {
            cancellationToken.ThrowIfCancellationRequested();
            using var authoritative = map.AcquireCleanupLease();
            var live = new HashSet<string>(superTiles);
            string pattern = Regex.Escape(PrepareTileFilename(_tileNameFormat));
            foreach (string axis in new[] { "X", "Y", "Z" }) pattern = pattern.Replace(Regex.Escape("{" + axis + "}"), "(?<" + axis + ">[0-9]+)");
            var names = new Regex("^" + pattern + "\\z", RegexOptions.CultureInvariant);
            foreach (string path in Directory.EnumerateFiles(_tileFolder.FullName)) {
                cancellationToken.ThrowIfCancellationRequested();
                var match = names.Match(Path.GetFileName(path));
                if (!match.Success || !int.TryParse(match.Groups["X"].Value, out int x)
                    || !int.TryParse(match.Groups["Y"].Value, out int y) || !int.TryParse(match.Groups["Z"].Value, out int z)) continue;
                if (z == 1 ? map.GetRegionByLocation(x, y) == null && keepBase?.Contains((x, y)) != true : z > 1 && !live.Contains(TileTreeNode.MakeId(x, y, z))) File.Delete(path);
            }
            foreach (string path in Directory.EnumerateFiles(_reverseLookupFolder.FullName)) {
                cancellationToken.ThrowIfCancellationRequested();
                if (Guid.TryParseExact(Path.GetFileName(path), "D", out var id) && map.GetRegionByUUID(id) == null) File.Delete(path);
            }
            foreach (string path in Directory.EnumerateFiles(_rawImageFolder.FullName)) {
                cancellationToken.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (Regex.IsMatch(name, @"^[0-9]+-[0-9]+-[0-9]+\.png\z") && !live.Contains(Path.GetFileNameWithoutExtension(name))) File.Delete(path);
            }
        }
    }
}
