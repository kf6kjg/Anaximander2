using System;
using System.Collections.Generic;
using System.IO;
using Anaximander;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class RasterBudgetTests {
    [TestCase(false)]
    [TestCase(true)]
    public void TriangleAndPixelWorkBudgetsAbortBeforePublicAndProcessedPublication(bool pixelBudget) {
        var folder = Directory.CreateTempSubdirectory("anax-raster-budget-");
        try {
            var config = Fixtures.Config(Path.Combine(folder.FullName, "maps"), 8);
            var writer = new TileImageWriter(config); var region = Guid.NewGuid();
            using var store = ProcessedRegionStore.TryOpen(Path.Combine(folder.FullName, "processed"), _ => { });
            using var old = new SKBitmap(8, 8); old.Erase(SKColors.Green);
            writer.WriteTile(0, 0, 1, region, old);
            store.Commit(region, TextureCache.ProcessorVersion, new Dictionary<ProcessedAssetKey, byte[]>());
            string publicPath = Path.Combine(config.Folders.MapTilePath, "map-1-0-0-objects.png");
            string lookupPath = Path.Combine(config.Folders.MapTilePath, "by_uuid", region.ToString());
            string regionPath = Path.Combine(folder.FullName, "processed", region + ".region");
            byte[] image = File.ReadAllBytes(publicPath), lookup = File.ReadAllBytes(lookupPath), processed = File.ReadAllBytes(regionPath);
            var rasterizer = new SurfaceRasterizer(256, 256);
            float edge = pixelBudget ? 256 : 1;
            var a = new Vector3(0, 0, 30); var b = new Vector3(edge, 0, 30); var c = new Vector3(0, edge, 30);
            int expectedLimit = pixelBudget ? 4096 : 262144;
            for (int i = 0; i < expectedLimit; ++i) rasterizer.AddTriangle(a, b, c, SKColors.Red);
            Assert.Throws<InvalidOperationException>(() => rasterizer.AddTriangle(a, b, c, SKColors.Red));
            Assert.That(File.ReadAllBytes(publicPath), Is.EqualTo(image));
            Assert.That(File.ReadAllBytes(lookupPath), Is.EqualTo(lookup));
            Assert.That(File.ReadAllBytes(regionPath), Is.EqualTo(processed));
        }
        finally { folder.Delete(true); }
    }
}
