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
using System.Threading.Tasks;
using Nini.Config;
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
		private readonly ParallelOptions PARALLELISM_OPTIONS;

		public TileImageWriter(IConfigSource config) {
			var tile = config.Configs["MapTileInfo"];
			string format = tile?.GetString("ImageFormat", Constants.ImageFormat.ToString()) ?? Constants.ImageFormat.ToString();
			if (!Enum.TryParse(format, true, out _imageFormat) || !Enum.IsDefined(_imageFormat))
				throw new ArgumentException($"Invalid image format '{format}'. Expected JPEG or PNG.");
			_tileNameFormat = tile?.GetString("TileNameFormat", Constants.TileNameFormat) ?? Constants.TileNameFormat;
			_oceanTileName = tile?.GetString("OceanTileName", Constants.OceanTileName) ?? Constants.OceanTileName;
			_pixelSize = tile?.GetInt("PixelScale", Constants.PixelScale) ?? Constants.PixelScale;
			if (_pixelSize < 1) throw new ArgumentOutOfRangeException("PixelScale");
			_tileFolder = Directory.CreateDirectory(config.Configs["Folders"]?.GetString("MapTilePath", Constants.MapTilePath) ?? Constants.MapTilePath);
			_reverseLookupFolder = Directory.CreateDirectory(Path.Combine(_tileFolder.FullName, Constants.ReverseLookupPath));
			if (config.Configs["Startup"]?.GetBoolean("ServerMode", Constants.KeepRunningDefault) ?? Constants.KeepRunningDefault)
				_rawImageFolder = Directory.CreateDirectory(Path.Combine(_tileFolder.FullName, Constants.RawImagePath,
					"png-v1", _pixelSize.ToString(System.Globalization.CultureInfo.InvariantCulture)));
			PARALLELISM_OPTIONS = new ParallelOptions {
				MaxDegreeOfParallelism = config.Configs["Startup"]?.GetInt("MaxParallelism", Constants.MaxDegreeParallism) ?? Constants.MaxDegreeParallism
			};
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

		// This really doesn't belong here, but where should it be?
		public void RemoveDeadTiles(DataReader.RDBMap rdbMap, IEnumerable<string> superTiles) {
            using var authoritative = rdbMap.AcquireCleanupLease();
			LOG.Info("Checking for base region tiles that need to be removed.");

			var files = Directory.EnumerateFiles(_tileFolder.FullName);

			var order = string.Join(string.Empty, _tileNameFormat.Split('{')
				.Where(str => str.Contains("}"))
				.Select(str => str[0])
			);
			var pattern = Regex.Escape(PrepareTileFilename(_tileNameFormat));
			foreach (var token in new[] { "{X}", "{Y}", "{Z}" }) pattern = pattern.Replace(Regex.Escape(token), "([0-9]+)");
			var region_tile_regex = new Regex("/" + pattern + "$");

			var counter = 0;

			Parallel.ForEach(files, PARALLELISM_OPTIONS, (filename) => {
				var oldPriority = Thread.CurrentThread.Priority;
				Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;

				var match = region_tile_regex.Match(filename);

				if (!match.Success) {
					return;
				}

				int x, y, z;
				switch (order) {
					case "XYZ":
						x = int.Parse(match.Groups[1].Value);
						y = int.Parse(match.Groups[2].Value);
						z = int.Parse(match.Groups[3].Value);
						break;
					case "XZY":
						x = int.Parse(match.Groups[1].Value);
						z = int.Parse(match.Groups[2].Value);
						y = int.Parse(match.Groups[3].Value);
						break;
					case "YXZ":
						y = int.Parse(match.Groups[1].Value);
						x = int.Parse(match.Groups[2].Value);
						z = int.Parse(match.Groups[3].Value);
						break;
					case "YZX":
						y = int.Parse(match.Groups[1].Value);
						z = int.Parse(match.Groups[2].Value);
						x = int.Parse(match.Groups[3].Value);
						break;
					case "ZXY":
						z = int.Parse(match.Groups[1].Value);
						x = int.Parse(match.Groups[2].Value);
						y = int.Parse(match.Groups[3].Value);
						break;
					//case "ZYX":
					default:
						z = int.Parse(match.Groups[1].Value);
						y = int.Parse(match.Groups[2].Value);
						x = int.Parse(match.Groups[3].Value);
						break;
				}

				// Delete all region tiles for regions that have been explicitly removed from the DB.  For the new guy: this does not remove regions that are simply just offline.
				if (z == 1) {
					DataReader.Region region = null;

					try {
						region = rdbMap.GetRegionByLocation(x, y);
					}
					catch (KeyNotFoundException) {
						// Don't care
					}

					if (region == null) {
						// Remove the region tile.
						try {
							File.Delete(filename);
							counter++;
						}
						catch (IOException) {
							// File was in use.  Skip for now.
							LOG.Warn($"Attempted removal of {filename} failed as file was in-use.");
						}
					}
				}
				else {
					// Check the super tiles for posible removals.  Not a high likelyhood on a growing grid, but will happen in all other cases.
					var key = TileTreeNode.MakeId(x, y, z);
					if (!superTiles.Contains(key)) {
						try {
							File.Delete(filename);
							counter++;
						}
						catch (IOException) {
							// File was in use.  Skip for now.
							LOG.Warn($"Attempted removal of {filename} failed as file was in-use.");
						}
					}
				}

				Thread.CurrentThread.Priority = oldPriority;
			});

			if (counter > 0) {
				LOG.Info($"Deleted {counter} region tiles for removed regions and consequent super tiles.");
			}


			// Go clean up the uuid reverse lookup folder.
			if (_reverseLookupFolder != null) {
				counter = 0;

				var uuid_regex = new Regex("/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$");
				files = Directory.EnumerateFiles(_reverseLookupFolder.FullName);
				Parallel.ForEach(files, PARALLELISM_OPTIONS, (filename) => {
					var match = uuid_regex.Match(filename);

					if (!match.Success) {
						return;
					}

					// Delete all uuid lookup files for regions that have been explicitly removed from the DB.  For the new guy: this does not remove regions that are simply just offline.
					var uuid = Guid.Parse(match.Value.Substring(1));
					if (!rdbMap.GetRegionUUIDs().Contains(uuid)) {
						// Remove the file.
						try {
							File.Delete(filename);
							counter++;
						}
						catch (IOException) {
							// File was in use.  Skip for now.
							LOG.Warn($"Attempted removal of {filename} failed as file was in-use.");
						}
					}
				});

				if (counter > 0) {
					LOG.Info($"Deleted {counter} uuid lookup files for removed regions.");
				}
			}

			// Go clean up the raw image folder.
			if (_rawImageFolder != null) {
				counter = 0;

				var raw_image_regex = new Regex(@"/([0-9]+-[0-9]+-[0-9]+)\.png$");
				files = Directory.EnumerateFiles(_rawImageFolder.FullName);
				Parallel.ForEach(files, PARALLELISM_OPTIONS, (filename) => {
					var match = raw_image_regex.Match(filename);

					if (!match.Success) {
						return;
					}

					// Delete all uuid lookup files for regions that have been explicitly removed from the DB.  For the new guy: this does not remove regions that are simply just offline.
					var key = match.Groups[1].Value;
					if (!superTiles.Contains(key)) {
						// Remove the file.
						try {
							File.Delete(filename);
							counter++;
						}
						catch (IOException) {
							// File was in use.  Skip for now.
							LOG.Warn($"Attempted removal of {filename} failed as file was in-use.");
						}
					}
				});

				if (counter > 0) {
					LOG.Info($"Deleted {counter} raw image files for removed super tiles.");
				}
			}
		}

	}
}
