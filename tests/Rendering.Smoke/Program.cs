using Anaximander;
using Chattel;
using ChattelAssetTools;
using LibreMetaverse;
using SkiaSharp;
using UnitTests.Rendering;

static void Check(bool condition, string message) {
    if (!condition) throw new InvalidOperationException(message);
}
var workspace = Directory.CreateTempSubdirectory("anax-published-render-");
try {
    var storageConfig = new ChattelConfiguration(workspace.FullName);
    var asset = Fixtures.Asset();
    await new ChattelWriter(storageConfig).PutAssetAsync(asset);
    await using var textures = new TextureCache(new ChattelReader(storageConfig), new AssetStorageSimpleFolderTree(storageConfig));
    using (var decoded = asset.ToImage()) {
        for (int y = 0; y < 8; ++y)
        for (int x = 0; x < 8; ++x) {
            byte level = (byte)(x * 16 + y * 8);
            Check(decoded.GetPixel(x, y) == new SKColor(level, level, level), "JPEG 2000 pixel mismatch.");
        }
    }
    var sceneConfig = Fixtures.Config(Path.Combine(workspace.FullName, "scene"), 512);
    using (var bitmap = new DirectBitmap(512, 512)) {
        var renderer = new OBBRenderer(sceneConfig, textures);
        await renderer.RenderAsync(Fixtures.Terrain(), Vector2.Zero, new[] { Fixtures.LinkedPrim(asset.Id) }, bitmap);
        Check(bitmap.Bitmap.GetPixel(196, 256) == new SKColor(84, 0, 0), "Rotated linked prim pixel mismatch.");
        new TileImageWriter(sceneConfig).WriteTile(0, 0, 1, asset.Id, bitmap.Bitmap);
        Fixtures.Review("published-terrain-linked-prim.png", bitmap.Bitmap);
    }
    var zoomConfig = Fixtures.Config(Path.Combine(workspace.FullName, "zoom"), 8, maxZoom: 2);
    var writer = new TileImageWriter(zoomConfig);
    var coordinates = new[] { (0, 0, Guid.NewGuid()), (1, 0, Guid.NewGuid()), (0, 1, Guid.NewGuid()), (1, 1, Guid.NewGuid()) };
    var colors = new[] { SKColors.Blue, SKColors.Yellow, SKColors.Red, SKColors.Lime };
    using (var bitmap = new DirectBitmap(8, 8)) {
        for (int i = 0; i < 4; ++i) {
            bitmap.Bitmap.Erase(colors[i]);
            writer.WriteTile(coordinates[i].Item1, coordinates[i].Item2, 1, coordinates[i].Item3, bitmap.Bitmap);
        }
    }
    using (var generator = new SuperTileGenerator(zoomConfig, Fixtures.Map(coordinates))) {
        generator.PreloadTileTrees(new[] { coordinates[0].Item3 });
        generator.GeneratePreloadedTree();
    }
    using (var raw = writer.LoadRawTile(0, 0, 2))
    using (var expected = SKBitmap.Decode(Fixtures.Input("quadrants-expected.png"))) {
        for (int y = 0; y < 16; ++y)
        for (int x = 0; x < 16; ++x) Check(raw.GetPixel(x, y) == expected.GetPixel(x, y), "Zoom quadrant mismatch.");
        Fixtures.Review("published-zoom-raw.png", raw);
    }
    Console.WriteLine("PASS: published Linux renderer; persisted Chattel task read; 64 JP2 pixels; rotated linked prim; PNG output and all 256 north-up raw quadrant pixels.");
}
finally { workspace.Delete(true); }
