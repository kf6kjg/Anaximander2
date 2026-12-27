using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering {
	[TestFixture, Category("Rendering")]
	public class OutputTests {
		[Test]
		public void AtomicFailureCancellationAndCopyKeepPreviousFilesAndUnrelatedTemps() {
			var directory = Directory.CreateTempSubdirectory("anax-atomic-");
			try {
				string file = Path.Combine(directory.FullName, "tile.png"); File.WriteAllText(file, "last good");
				string unrelated = Path.Combine(directory.FullName, ".anax-unrelated.tmp"); File.WriteAllText(unrelated, "owner");
				Assert.Throws<IOException>(() => AtomicFile.Write(file, stream => { stream.WriteByte(42); throw new IOException("injected"); }));
				Assert.That(File.ReadAllText(file), Is.EqualTo("last good"));
				using var cancelled = new CancellationTokenSource();
				Assert.Catch<OperationCanceledException>(() => AtomicFile.Write(file, stream => { stream.WriteByte(42); cancelled.Cancel(); }, cancelled.Token));
				Assert.That(File.ReadAllText(file), Is.EqualTo("last good"));
				Assert.That(Directory.GetFiles(directory.FullName, "*.tmp"), Is.EqualTo(new[] { unrelated }));
				var writer = new TileImageWriter(Fixtures.Config(directory.FullName));
				using var bitmap = new DirectBitmap(256, 256); bitmap.Bitmap.Erase(SKColors.Green);
				Guid id = Guid.NewGuid(); writer.WriteTile(1, 2, 1, id, bitmap.Bitmap);
				var tile = Path.Combine(directory.FullName, "map-1-1-2-objects.png");
				byte[] previous = File.ReadAllBytes(tile);
				Assert.That(writer.WritePlaceholder(1, 2, id, previous, default), Is.False, "a placeholder that is there already is left alone");
				Assert.That(File.ReadAllBytes(tile), Is.EqualTo(previous));
				Assert.That(File.ReadAllText(Path.Combine(directory.FullName, "by_uuid", id.ToString())), Is.EqualTo("1,2"));
				// A reader holding the old inode keeps its complete version across replacement.
				using var old = new FileStream(tile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				bitmap.Bitmap.Erase(SKColors.Blue); writer.WriteTile(1, 2, 1, id, bitmap.Bitmap);
				using var held = SKBitmap.Decode(old); Assert.That(held.GetPixel(5, 5), Is.EqualTo(SKColors.Green));
				using var current = writer.LoadTile(1, 2, 1); Assert.That(current.GetPixel(5, 5), Is.EqualTo(SKColors.Blue));
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public async Task ConcurrentPublicReadersSeeCompleteOldOrNewImages() {
			var directory = Directory.CreateTempSubdirectory("anax-readers-");
			try {
				var writer = new TileImageWriter(Fixtures.Config(directory.FullName));
				using var first = new DirectBitmap(256, 256); first.Bitmap.Erase(SKColors.Red);
				writer.WriteTile(0, 0, 1, Guid.Empty, first.Bitmap);
				var writes = Task.Run(() => {
					using var image = new DirectBitmap(256, 256);
					for (int i = 0; i < 40; ++i) { image.Bitmap.Erase(i % 2 == 0 ? SKColors.Blue : SKColors.Red); writer.WriteTile(0, 0, 1, Guid.Empty, image.Bitmap); }
				});
				for (int i = 0; i < 100; ++i) {
					using var image = writer.LoadTile(0, 0, 1);
					Assert.That(image.GetPixel(0, 0), Is.EqualTo(SKColors.Red).Or.EqualTo(SKColors.Blue));
					Assert.That(image.GetPixel(255, 255), Is.EqualTo(image.GetPixel(0, 0)));
				}
				await writes;
				Assert.That(Directory.GetFiles(directory.FullName, ".anax-*.tmp"), Is.Empty);
			}
			finally { directory.Delete(true); }
		}

		[TestCase("PNG", ".png", 0)]
		[TestCase("JPEG", ".jpg", 3)]
		public void PublicNamesDimensionsAndFlatColorsArePreserved(string format, string extension, int tolerance) {
			var directory = Directory.CreateTempSubdirectory("anax-format-");
			try {
				var writer = new TileImageWriter(Fixtures.Config(directory.FullName, format: format));
				using var bitmap = new DirectBitmap(256, 256); bitmap.Bitmap.Erase(new SKColor(12, 80, 190));
				writer.WriteTile(100, 200, 1, Guid.NewGuid(), bitmap.Bitmap); writer.WriteOceanTile(bitmap.Bitmap);
				Assert.That(File.Exists(Path.Combine(directory.FullName, "map-1-100-200-objects" + extension)), Is.True);
				Assert.That(File.Exists(Path.Combine(directory.FullName, "ocean" + extension)), Is.True);
				using var loaded = writer.LoadTile(100, 200, 1);
				Assert.That((loaded.Width, loaded.Height), Is.EqualTo((256, 256)));
				var color = loaded.GetPixel(128, 128);
				Assert.That(color.Red, Is.EqualTo(12).Within(tolerance));
				Assert.That(color.Green, Is.EqualTo(80).Within(tolerance));
				Assert.That(color.Blue, Is.EqualTo(190).Within(tolerance));
			}
			finally { directory.Delete(true); }
		}

		[Test]
		public void PngCacheIsLosslessAndTiffEncodingIsUnavailable() {
			var directory = Directory.CreateTempSubdirectory("anax-cache-format-");
			try {
				var writer = new TileImageWriter(Fixtures.Config(directory.FullName, 8));
				using var bitmap = new DirectBitmap(16, 16);
				for (int y = 0; y < 16; ++y)
					for (int x = 0; x < 16; ++x) bitmap.Bitmap.SetPixel(x, y, new SKColor((byte)(x * 16), (byte)(y * 16), 127, 128));
				using (var image = SKImage.FromBitmap(bitmap.Bitmap)) {
					Assert.That(Enum.TryParse<SKEncodedImageFormat>("Tiff", true, out _), Is.False,
						"If Skia adds TIFF, reevaluate this decision; the selected version has no TIFF encoder format.");
				}
				writer.WriteRawTile(0, 0, 2, bitmap.Bitmap);
				using var loaded = writer.LoadRawTile(0, 0, 2);
				for (int y = 0; y < 16; ++y)
					for (int x = 0; x < 16; ++x) Assert.That(loaded.GetPixel(x, y), Is.EqualTo(bitmap.Bitmap.GetPixel(x, y)));
				string path = Path.Combine(directory.FullName, "raw", "png-v1", "8", "2-0-0.png");
				File.WriteAllBytes(path, new byte[] { 73, 73, 42, 0, 0, 0, 0, 0 }); // TIFF magic under a .png name.
				Assert.Throws<InvalidDataException>(() => writer.LoadRawTile(0, 0, 2));
			}
			finally { directory.Delete(true); }
		}

        [TestCase("JPEG")]
        [TestCase("PNG")]
        public void RebuiltAncestorsPreserveLosslessSiblingQuadrants(string format) {
            var directory = Directory.CreateTempSubdirectory("anax-sibling-");
            try {
                var config = Fixtures.Config(directory.FullName, 8, maxZoom: 3, format: format);
                var writer = new TileImageWriter(config);
                var first = Guid.NewGuid(); var sibling = Guid.NewGuid();
                var map = Fixtures.Map((0, 0, first), (2, 2, sibling));
                using var image = new SKBitmap(8, 8);
                image.Erase(SKColors.Red); writer.WriteTile(0, 0, 1, first, image);
                for (int x = 0; x < 8; x++) for (int y = 0; y < 8; y++) image.SetPixel(x, y, (x + y) % 2 == 0 ? SKColors.Yellow : SKColors.Magenta);
                writer.WriteTile(2, 2, 1, sibling, image);
                using (var full = new SuperTileGenerator(config, map)) { full.PreloadTileTrees(map.GetRegionUUIDs(), true); full.GeneratePreloadedTree(); }
                using var before = writer.LoadRawTile(0, 0, 3);
                image.Erase(SKColors.Lime); writer.WriteTile(0, 0, 1, first, image);
                using (var update = new SuperTileGenerator(config, map)) update.RegenerateAncestors(new[] { new LibreMetaverse.Vector2(0, 0) }, default);
                using var after = writer.LoadRawTile(0, 0, 3);
                for (int x = 8; x < 16; x++) for (int y = 0; y < 8; y++)
                    Assert.That(after.GetPixel(x, y), Is.EqualTo(before.GetPixel(x, y)), $"Unchanged sibling at {x},{y} must not undergo JPEG re-encoding.");
                Assert.That(after.GetPixel(1, 14), Is.Not.EqualTo(before.GetPixel(1, 14)));
            } finally { directory.Delete(true); }
        }

		[Test]
		public void ZoomQuadrantsPartialUpdatesAndOldCacheRegenerationPreserveOtherRegions() {
			var directory = Directory.CreateTempSubdirectory("anax-zoom-");
			try {
				var config = Fixtures.Config(directory.FullName, 8, maxZoom: 3);
				var writer = new TileImageWriter(config);
				var points = new[] { (0, 0, Guid.NewGuid()), (1, 0, Guid.NewGuid()), (0, 1, Guid.NewGuid()), (1, 1, Guid.NewGuid()),
					(2, 2, Guid.NewGuid()) };
				var map = Fixtures.Map(points);
				SKColor[] colors = { SKColors.Blue, SKColors.Yellow, SKColors.Red, SKColors.Lime, SKColors.Magenta };
				using var tile = new DirectBitmap(8, 8);
				for (int i = 0; i < points.Length; ++i) {
					tile.Bitmap.Erase(colors[i]); writer.WriteTile(points[i].Item1, points[i].Item2, 1, points[i].Item3, tile.Bitmap);
				}
				string oldCache = Path.Combine(directory.FullName, "raw", "3-0-0.tiff");
				File.WriteAllText(oldCache, "legacy TIFF sentinel");
				using var generator = new SuperTileGenerator(config, map);
				// First partial request has no versioned cache: reconstruct all known zoom children.
				generator.PreloadTileTrees(new[] { points[0].Item3 }); generator.GeneratePreloadedTree();
				using (var zoom = writer.LoadTile(0, 0, 2)) {
					Assert.That(zoom.GetPixel(1, 1), Is.EqualTo(SKColors.Red));
					Assert.That(zoom.GetPixel(6, 1), Is.EqualTo(SKColors.Lime));
					Assert.That(zoom.GetPixel(1, 6), Is.EqualTo(SKColors.Blue));
					Assert.That(zoom.GetPixel(6, 6), Is.EqualTo(SKColors.Yellow));
					Fixtures.Review("zoom-quadrants.png", zoom);
				}
				using (var raw = writer.LoadRawTile(0, 0, 2))
				using (var expected = SKBitmap.Decode(Fixtures.Input("quadrants-expected.png"))) {
					Fixtures.Review("zoom-raw.png", raw);
					for (int y = 0; y < 16; ++y)
						for (int x = 0; x < 16; ++x) Assert.That(raw.GetPixel(x, y), Is.EqualTo(expected.GetPixel(x, y)));
				}
				tile.Bitmap.Erase(SKColors.Cyan); writer.WriteTile(0, 0, 1, points[0].Item3, tile.Bitmap);
				generator.PreloadTileTrees(new[] { points[0].Item3 }); generator.GeneratePreloadedTree();
				using (var raw = writer.LoadRawTile(0, 0, 3)) {
					Assert.That(raw.GetPixel(10, 6), Is.EqualTo(SKColors.Magenta)); // untouched distant child
					Assert.That(raw.GetPixel(1, 14), Is.EqualTo(SKColors.Cyan));
					Fixtures.Review("zoom-partial-raw.png", raw);
				}
				// A corrupt new parent cache also triggers reconstruction, never a TIFF read/deletion.
				string newCache = Path.Combine(directory.FullName, "raw", "png-v1", "8", "3-0-0.png");
				File.WriteAllText(newCache, "bad PNG header with enough bytes");
				generator.PreloadTileTrees(new[] { points[0].Item3 }); generator.GeneratePreloadedTree();
				using var repaired = writer.LoadRawTile(0, 0, 3);
				Assert.That(repaired.GetPixel(10, 6), Is.EqualTo(SKColors.Magenta));
				Assert.That(File.ReadAllText(oldCache), Is.EqualTo("legacy TIFF sentinel"));
				// A missing base tile aborts a rebuild rather than replacing its parent with ocean.
				File.Delete(newCache); File.Delete(Path.Combine(directory.FullName, "map-1-2-2-objects.png"));
				byte[] parentBefore = File.ReadAllBytes(Path.Combine(directory.FullName, "map-3-0-0-objects.png"));
				generator.PreloadTileTrees(new[] { points[0].Item3 });
				Assert.Throws<InvalidDataException>(() => generator.GeneratePreloadedTree());
				Assert.That(File.ReadAllBytes(Path.Combine(directory.FullName, "map-3-0-0-objects.png")), Is.EqualTo(parentBefore));
			}
			finally { directory.Delete(true); }
		}
	}
}
