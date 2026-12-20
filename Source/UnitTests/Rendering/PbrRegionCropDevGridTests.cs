using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Configuration;
using Anaximander.Eep;
using Chattel;
using DataReader;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

/// <summary>
/// A development tool, not a check (part 3): renders one dev-grid region's 2D tile at a high resolution through the production path
/// (<see cref="OBBRenderer.RenderTileFromAsync"/>: the region's own environment frame, lights and terrain) and saves a crop around every PBR prim,
/// so a face's relief can be compared with a viewer shot without running the whole grid at that resolution. Explicit and read-only: it needs a
/// configured grid (<c>ANAX_CONFIG</c> names the configuration file, read by the application's loader and never printed), reads rows with SELECT and
/// assets with the cache's no-write rule. Writes under <c>ANAX_CROP_DIR</c>: <c>region-crop.png</c> (the PBR prims' bounding box with a margin) and
/// <c>prim-NN.png</c> (each prim's 8 m square), and prints the prims' positions (never an id or a field of the artist's data).
/// Run: <c>ANAX_CONFIG=PATH ANAX_CROP_DIR=DIR ANAX_REGION=1010,1020 ANAX_PIXELS=4096 mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj --filter "TestCategory=DevGridCrop"</c>.
/// </summary>
[Category("DevGridCrop"), Explicit("reads a real grid; needs ANAX_CONFIG and ANAX_CROP_DIR")]
public class PbrRegionCropDevGridTests {
    [Test]
    public async Task RendersARegionAtAHighResolutionAndCropsItsPbrPrims() {
        string path = Environment.GetEnvironmentVariable("ANAX_CONFIG"), outDir = Environment.GetEnvironmentVariable("ANAX_CROP_DIR");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(outDir)) Assert.Ignore("ANAX_CONFIG and ANAX_CROP_DIR must be set.");
        var coordinates = (Environment.GetEnvironmentVariable("ANAX_REGION") ?? "1010,1020").Split(',').Select(int.Parse).ToArray();
        int pixels = int.Parse(Environment.GetEnvironmentVariable("ANAX_PIXELS") ?? "4096");
        Directory.CreateDirectory(outDir);
        var config = ConfigurationLoader.Load(Array.Empty<string>());
        config.AssetsRead.DatabaseFolderPath = null;
        config.Environment.Enabled = true;

        var servers = new List<IEnumerable<IAssetServer>>();
        var byName = new Dictionary<string, IAssetServer>();
        foreach (var group in config.AssetsRead.GetServerGroups()) {
            var list = new List<IAssetServer>();
            foreach (string item in group) {
                string name = item.Trim();
                var source = config.Upstreams[name];
                if (!byName.TryGetValue(name, out var server)) byName[name] = server = new AssetServerWHIP(name, source.Host, source.Port, source.Password);
                list.Add(server);
            }
            servers.Add(list);
        }
        var chattelConfig = new ChattelConfiguration(null, servers) { ReadGroupTimeout = TimeSpan.FromSeconds(config.AssetsRead.ReadGroupTimeoutSeconds) };
        var storage = new AssetStorageSimpleFolderTree(chattelConfig);
        var reader = new ChattelReader(chattelConfig, storage);
        await using var cache = new TextureCache(reader, storage, config.AssetsRead.DecodedColorCacheEntries,
            TimeSpan.FromSeconds(config.AssetsRead.ReadTimeoutSeconds), config.AssetsRead.MaxConcurrentTextureDecodes);

        var map = new RDBMap(config);
        var region = map.GetRegionByLocation(coordinates[0], coordinates[1]) ?? throw new InvalidOperationException("no such region");
        var renderer = new OBBRenderer(config, cache, EnvironmentSwitch.FromSetting(true));
        var prims = await region.GetPrimsAsync();
        var terrain = await region.GetTerrainAsync();
        var spots = new List<(float X, float Y, float Z, float Size)>();
        await OBBRenderer.ForEachRegionPrimAsync(prims, Anaximander.Tiles3D.Structures.StructureBake.MaxPrimHeight(terrain), (_, _, _) => Task.CompletedTask, (prim, pos, rot) => {
            Anaximander.Geometry.ExtraParams.TryRead(prim.ExtraParams, out _, out _, out _, out var faces);
            if (faces != null && faces.Count > 0) spots.Add((pos.X, pos.Y, pos.Z, Math.Max(prim.Scale.X, prim.Scale.Y)));
            return Task.CompletedTask;
        }, CancellationToken.None);
        spots = spots.OrderBy(s => s.X).ThenBy(s => s.Y).ToList();
        TestContext.Out.WriteLine($"{spots.Count} PBR prims in region {coordinates[0]},{coordinates[1]}");
        for (int i = 0; i < spots.Count; ++i) TestContext.Out.WriteLine($"prim {i:D2}: x {spots[i].X:F2} y {spots[i].Y:F2} z {spots[i].Z:F2} size {spots[i].Size:F2}");

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var bitmap = new DirectBitmap(pixels, pixels);
        if (Environment.GetEnvironmentVariable("ANAX_ONLY") is { Length: > 0 } only) {
            // ANAX_ONLY=x,y,r draws only the prims within r metres of (x, y): the terrain and the sky are the region's own, the cost is lower.
            var q = only.Split(',').Select(double.Parse).ToArray();
            var near = new List<DataReader.Prim>();
            await OBBRenderer.ForEachRegionPrimAsync(prims, Anaximander.Tiles3D.Structures.StructureBake.MaxPrimHeight(terrain), (_, _, _) => Task.CompletedTask, (prim, pos, rot) => {
                if (Math.Abs(pos.X - q[0]) <= q[2] && Math.Abs(pos.Y - q[1]) <= q[2]) near.Add(prim);
                return Task.CompletedTask;
            }, CancellationToken.None);
            var field = await renderer.ResolveEnvironmentFieldAsync(region, CancellationToken.None);
            var lights = await renderer.ResolveFieldLightsAsync(region, field, CancellationToken.None);
            await renderer.RenderAsync(terrain, region.Location.Value, near, bitmap, CancellationToken.None, field, lights);
        }
        else await renderer.RenderTileFromAsync(region, bitmap);
        TestContext.Out.WriteLine($"rendered {pixels} px in {watch.Elapsed.TotalSeconds:F1} s");

        double scale = pixels / 256.0;
        void Save(SKBitmap source, string name) {
            using var image = SKImage.FromBitmap(source);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var file = File.Create(Path.Combine(outDir, name));
            data.SaveTo(file);
        }
        SKBitmap Crop(double x0, double y0, double x1, double y1) {
            int left = Math.Max(0, (int)Math.Floor(x0 * scale)), right = Math.Min(pixels, (int)Math.Ceiling(x1 * scale));
            int top = Math.Max(0, (int)Math.Floor((256 - y1) * scale)), bottom = Math.Min(pixels, (int)Math.Ceiling((256 - y0) * scale));
            var piece = new SKBitmap(right - left, bottom - top);
            using var canvas = new SKCanvas(piece);
            canvas.DrawBitmap(bitmap.Bitmap, new SKRect(left, top, right, bottom), new SKRect(0, 0, right - left, bottom - top));
            return piece;
        }
        if (spots.Count > 0) {
            using (var all = Crop(spots.Min(s => s.X) - 6, spots.Min(s => s.Y) - 6, spots.Max(s => s.X) + 6, spots.Max(s => s.Y) + 6)) Save(all, "region-crop.png");
            for (int i = 0; i < spots.Count; ++i) {
                var s = spots[i];
                using var piece = Crop(s.X - 4, s.Y - 4, s.X + 4, s.Y + 4);
                Save(piece, $"prim-{i:D2}.png");
            }
        }
    }
}
