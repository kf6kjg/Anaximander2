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
			if (config.Startup.ServerMode)
				_rawImageFolder = Directory.CreateDirectory(Path.Combine(_tileFolder.FullName, Constants.RawImagePath,
					"png-v1", _pixelSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));

		}

		/// <summary>The output folder (MapTilePath), full path.</summary>
		internal string TileFolder => _tileFolder.FullName;

		/// <summary>The public file name (no folder) of a tile in the configured naming scheme and format.</summary>
		internal string TileFileName(int x, int y, int zoom) => PrepareTileFilename(x, y, zoom);

		/// <summary>The public file name of the ocean tile.</summary>
		internal string OceanTileFileName => PrepareTileFilename(_oceanTileName);

		/// <summary>
		/// The coordinates the reverse lookups (<c>by_uuid</c>) name: where this application last wrote each region's base tile. Read before a
		/// startup renders, they tell which base tiles at positions no region holds any more were region tiles of ours (ADR 0051). Files that are
		/// not a GUID name holding exactly <c>X,Y</c> within the grid are ignored.
		/// </summary>
		internal HashSet<(int X, int Y)> RegionLookupPositions() {
			var positions = new HashSet<(int X, int Y)>();
			foreach (string path in Directory.EnumerateFiles(_reverseLookupFolder.FullName)) {
				if (!Guid.TryParseExact(Path.GetFileName(path), "D", out _)) continue;
				string text;
				try { text = File.ReadAllText(path, Encoding.UTF8); }
				catch (IOException) { continue; }
				catch (UnauthorizedAccessException) { continue; }
				var parts = text.Trim().Split(',');
				if (parts.Length == 2 && int.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int x)
					&& int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int y)
					&& x <= Eep.OceanRing.MaxCoordinate && y <= Eep.OceanRing.MaxCoordinate) positions.Add((x, y));
			}
			return positions;
		}

		public DateTimeOffset? GetTileModDate(int x, int y, int zoom) {
			var path = TilePath(x, y, zoom);
			return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
		}

		public void WriteTile(int x, int y, int zoom, Guid regionId, SKBitmap bitmap, CancellationToken cancellationToken = default) {
			WriteImage(TilePath(x, y, zoom), bitmap,
				_imageFormat == ImageFormats.PNG ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, cancellationToken);
			WriteLookup(x, y, zoom, regionId, cancellationToken);
		}

		public void WriteTile(int x, int y, int zoom, Guid regionId, string file, CancellationToken cancellationToken = default) {
			// Preserve supplied placeholder bytes and public naming, but publish the copy atomically.
			AtomicFile.Write(TilePath(x, y, zoom), output => {
				using var input = File.OpenRead(file);
				input.CopyTo(output);
			}, cancellationToken);
			WriteLookup(x, y, zoom, regionId, cancellationToken);
		}

		private void WriteLookup(int x, int y, int zoom, Guid id, CancellationToken cancellationToken) {
			if (zoom != 1 || id == Guid.Empty) return;
			byte[] bytes = Encoding.UTF8.GetBytes($"{x},{y}");
			AtomicFile.Write(Path.Combine(_reverseLookupFolder.FullName, id.ToString()),
				stream => stream.Write(bytes), cancellationToken);
		}

		public void WriteRawTile(int x, int y, int zoom, SKBitmap bitmap, CancellationToken cancellationToken = default) {
			if (_rawImageFolder == null) throw new InvalidOperationException("Raw caches require server mode.");
			if (bitmap.Width != _pixelSize * 2 || bitmap.Height != _pixelSize * 2)
				throw new InvalidDataException("Raw zoom cache dimensions differ from twice PixelScale.");
			WriteImage(RawPath(x, y, zoom), bitmap, SKEncodedImageFormat.Png, cancellationToken);
		}

		public void WriteOceanTile(SKBitmap bitmap, CancellationToken cancellationToken = default) =>
			WriteImage(Path.Combine(_tileFolder.FullName, PrepareTileFilename(_oceanTileName)), bitmap,
				_imageFormat == ImageFormats.PNG ? SKEncodedImageFormat.Png : SKEncodedImageFormat.Jpeg, cancellationToken);

		private static void WriteImage(string path, SKBitmap bitmap, SKEncodedImageFormat format, CancellationToken cancellationToken) {
			AtomicFile.Write(path, output => {
				using var image = SKImage.FromBitmap(bitmap);
				using var encoded = image.Encode(format, format == SKEncodedImageFormat.Jpeg ? 75 : 100)
					?? throw new InvalidDataException($"Skia cannot encode {format}.");
				encoded.SaveTo(output);
			}, cancellationToken);
		}

		private string TilePath(int x, int y, int zoom) => Path.Combine(_tileFolder.FullName, PrepareTileFilename(x, y, zoom));
		private string RawPath(int x, int y, int zoom) => Path.Combine(_rawImageFolder.FullName, $"{TileTreeNode.MakeId(x, y, zoom)}.png");
		private string PrepareTileFilename(int x, int y, int zoom) => PrepareTileFilename(_tileNameFormat
			.Replace("{X}", x.ToString()).Replace("{Y}", y.ToString()).Replace("{Z}", zoom.ToString()));
		private string PrepareTileFilename(string name) => name + (_imageFormat == ImageFormats.PNG ? ".png" : ".jpg");

		public SKBitmap LoadTile(int x, int y, int zoom) => Imaging.Decode(TilePath(x, y, zoom));
		public SKBitmap LoadRawTile(int x, int y, int zoom) {
			if (_rawImageFolder == null) return null;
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
            if (_rawImageFolder != null)
                foreach (string path in Directory.EnumerateFiles(_rawImageFolder.FullName)) {
                    cancellationToken.ThrowIfCancellationRequested();
                    string name = Path.GetFileName(path);
                    if (Regex.IsMatch(name, @"^[0-9]+-[0-9]+-[0-9]+\.png\z") && !live.Contains(Path.GetFileNameWithoutExtension(name))) File.Delete(path);
                }
        }
    }
}
