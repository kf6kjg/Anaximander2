using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Eep;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using CoreJ2K.Skia;

namespace UnitTests.Rendering;

/// <summary>
/// The scenes of ADR 0097: paths, plazas, rugs, kerbs, steps and what stands on them. Only types that the build before it had, so that the same file writes both
/// sides of a comparison.
/// </summary>
internal static class GroundPaintScenes {
    internal static readonly Guid West = Guid.Parse("9a1d5b0e-0001-4c1e-8a55-1f2e3d4c5b6a"), East = Guid.Parse("9a1d5b0e-0002-4c1e-8a55-1f2e3d4c5b6a");
    internal const float Ground = 22, Water = 20;

    /// <summary>The scenes' pictures: a path whose two long sides fade out, paving, a rug with a soft fringe, grass, boards and render.</summary>
    internal sealed class Pictures {
        internal readonly SculptRenderTests.Assets Assets = new();
        internal readonly Guid Path, Paving, Rug, Grass, Boards, Render;

        internal Pictures(int size = 128) {
            var grain = new Random(7);
            byte Of(double v) => (byte)Math.Clamp(v + grain.Next(-9, 10), 0, 255);
            Guid Add(Func<double, double, SKColor> colour) {
                using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
                for (int y = 0; y < size; ++y) for (int x = 0; x < size; ++x) bitmap.SetPixel(x, y, colour((x + 0.5) / size, (y + 0.5) / size));
                // The same ids in every run: they are in the reuse keys.
                var asset = Assets.Add(Plants.PlantFixtures.Codestream(bitmap.EncodeToJ2KLossless()));
                Assets.Map.Remove(asset.Id);
                asset.Id = new Guid(0x70616e74, 0, (short)Assets.Map.Count, new byte[8]);
                Assets.Map[asset.Id] = asset;
                return asset.Id;
            }
            // Opaque over the middle half, then down to nothing at the sides, with a ragged line.
            Path = Add((u, v) => {
                double edge = Math.Min(v, 1 - v) + 0.03 * Math.Sin(u * 2 * Math.PI * 3) + 0.02 * Math.Sin(u * 2 * Math.PI * 7);
                return new SKColor(Of(176), Of(146), Of(104), (byte)Math.Clamp((edge - 0.02) / 0.23 * 255, 0, 255));
            });
            Paving = Add((u, v) => { bool joint = u % 0.25 < 0.02 || v % 0.25 < 0.02; double c = joint ? 90 : 165 + 14 * ((int)(u * 4) + (int)(v * 4) & 1); return new SKColor(Of(c), Of(c - 6), Of(c - 14)); });
            Rug = Add((u, v) => {
                double edge = Math.Min(Math.Min(u, 1 - u), Math.Min(v, 1 - v));
                bool band = edge < 0.16; bool diamond = Math.Abs(u - 0.5) + Math.Abs(v - 0.5) < 0.25;
                return new SKColor(Of(band ? 150 : diamond ? 210 : 120), Of(band ? 40 : diamond ? 170 : 24), Of(band ? 50 : diamond ? 70 : 34), (byte)Math.Clamp(edge / 0.05 * 255, 0, 255));
            });
            Grass = Add((u, v) => new SKColor(Of(82), Of(116), Of(54)));
            Boards = Add((u, v) => { double c = u % 0.2 < 0.015 ? 60 : 128 + 8 * Math.Sin(v * 40 + (int)(u * 5) * 2); return new SKColor(Of(c), Of(c * 0.72), Of(c * 0.45)); });
            Render = Add((u, v) => new SKColor(Of(206), Of(198), Of(182)));
        }
    }

    internal static Terrain Land(Func<double, double, double> height, Pictures pictures = null) {
        var terrain = Fixtures.Terrain((x, y) => height(x, y), Water);
        if (pictures != null) for (int i = 1; i <= 4; ++i) Fixtures.Set(terrain, $"TerrainTexture{i}", pictures.Grass);
        return terrain;
    }

    internal static Primitive.TextureEntry Entry(Guid texture, double repeatU = 1, double repeatV = 1, Color4? tint = null) {
        var entry = new Primitive.TextureEntry(new UUID(texture));
        entry.DefaultTexture.RGBA = tint ?? new Color4(1f, 1f, 1f, 1f);
        entry.DefaultTexture.RepeatU = (float)repeatU; entry.DefaultTexture.RepeatV = (float)repeatV;
        return entry;
    }

    /// <summary>A box of a region by its middle.</summary>
    internal static Prim Box(double x, double y, double z, double sizeX, double sizeY, double sizeZ, Primitive.TextureEntry entry, Quaternion? rotation = null, Guid? region = null) {
        var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3((float)x, (float)y, (float)z), new Vector3((float)sizeX, (float)sizeY, (float)sizeZ), rotation, entry);
        Fixtures.Set(prim, "RegionId", (Guid?)(region ?? West));
        return prim;
    }

    /// <summary>A box whose top's middle line runs from one point to another; its texture's V runs across it and its U repeats every <paramref name="repeat"/> metres.</summary>
    internal static Prim Strip(Vector3 from, Vector3 to, double width, double thickness, Guid texture, double repeat = 6, Guid? region = null) {
        var along = to - from;
        float length = along.Length(), flat = MathF.Sqrt(along.X * along.X + along.Y * along.Y);
        // The right factor turns first: up about y, then round z.
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Atan2(along.Y, along.X)) * Quaternion.CreateFromAxisAngle(Vector3.UnitY, -MathF.Atan2(along.Z, flat));
        var up = Vector3.UnitZ * rotation;
        var middle = (from + to) * 0.5f - up * (float)(thickness / 2);
        return Box(middle.X, middle.Y, middle.Z, length, width, thickness, Entry(texture, Math.Max(1, length / repeat), 1), rotation, region);
    }

    /// <summary>A prim as its eastern neighbour reads it.</summary>
    internal static Prim Seen(Prim prim, float east) {
        var copy = ShapeRenderTests.Prim(prim.Shape, prim.GroupPosition.Value, prim.Scale, prim.Rotation, new Primitive.TextureEntry(prim.Texture, 0, prim.Texture.Length));
        Fixtures.Set(copy, "RegionId", prim.RegionId);
        if (prim.ExtraParams != null) Fixtures.Set(copy, "ExtraParams", prim.ExtraParams);
        copy.Offset(new Vector2(east, 0));
        return copy;
    }

    /// <summary>The western region's land: flat at 22 m but for bumps of 15 cm (x 14 to 66, y 150 to 200), a slope of 1 in 8 (x 90 to 150, y 150 to 190), and a pond at (200, 60), 2 m deep.</summary>
    internal static double WestHeight(double x, double y) {
        double Edge(double c, double from, double to) => Math.Clamp(Math.Min(c - from, to - c) / 4, 0, 1);
        double bumps = 0.15 * Math.Sin(x * 1.1) * Math.Cos(y * 0.9 + x * 0.3) * Edge(x, 14, 66) * Edge(y, 150, 200);
        double slope = Math.Clamp((y - 150) / 8, 0, 5) * Math.Clamp((Math.Min(x - 84, 156 - x)) / 6, 0, 1) * Math.Clamp((236 - y) / 20, 0, 1);
        double d = Math.Sqrt((x - 200) * (x - 200) + (y - 60) * (y - 60));
        return Ground + bumps + slope - 4 * Math.Clamp((26 - d) / 12, 0, 1);
    }

    /// <summary>Where the western region's scenes are, for the cameras: name, and the point looked at.</summary>
    internal static readonly (string Name, double X, double Y)[] Sites = [("path-on-grass", 40, 30), ("path-onto-bridge", 112, 40), ("plaza-kerbs-steps", 60, 95), ("rug-on-slab", 115, 95), ("path-under-water", 200, 60), ("path-over-bumps", 40, 175), ("path-on-slope", 120, 170)];

    internal static List<Prim> WestPrims(Pictures p) {
        var prims = new List<Prim>();
        void Add(params Prim[] more) => prims.AddRange(more);
        Prim Of(double x, double y, double z, double sx, double sy, double sz, Guid texture, double metres = 4) => Box(x, y, z, sx, sy, sz, Entry(texture, Math.Max(1, sx / metres), Math.Max(1, Math.Max(sy, sz) / metres)));
        // A soft path on flat grass, with a bench and two posts on it.
        Add(Strip(new(14, 26, 22.12f), new(66, 34, 22.12f), 5, 0.2, p.Path), Of(40, 30.4, 22.5, 2.5, 0.6, 0.8, p.Boards), Of(30, 27.6, 23.2, 0.3, 0.3, 2.4, p.Boards), Of(50, 32.6, 23.2, 0.3, 0.3, 2.4, p.Boards));
        // A path that rises onto a bridge, down again, and one that runs under it.
        Add(Strip(new(80, 40, 22.05f), new(94, 40, 22.05f), 4, 0.2, p.Path), Strip(new(94, 40, 22.05f), new(106, 40, 25.05f), 4, 0.3, p.Path), Strip(new(106, 40, 25.05f), new(118, 40, 25.05f), 4, 0.3, p.Path),
            Strip(new(118, 40, 25.05f), new(130, 40, 22.05f), 4, 0.3, p.Path), Strip(new(130, 40, 22.05f), new(144, 40, 22.05f), 4, 0.2, p.Path), Strip(new(112, 20, 22.06f), new(112, 60, 22.06f), 4, 0.2, p.Path));
        // A plaza: paving 0.15 m high, a kerb 0.2 m high along its south and one 0.45 m high along its west, and five steps of 0.17 m up to a terrace on its north.
        Add(Of(60, 90, 21.95, 24, 24, 0.4, p.Paving), Of(60, 77.85, 21.9, 24, 0.3, 0.6, p.Render), Of(47.85, 90, 22.0, 0.3, 24, 0.9, p.Render));
        for (int i = 0; i < 5; ++i) Add(Of(60, 102.2 + 0.4 * i, 22 + 0.085 * (i + 1), 8, 0.4, 0.17 * (i + 1), p.Render));
        Add(Of(60, 108, 22.425, 14, 8, 0.85, p.Paving), Of(60, 90, 23, 1.6, 1.6, 1.8, p.Render));
        // A rug on a floor slab, with a table and a post at each corner of the slab.
        Add(Of(115, 95, 22, 12, 10, 0.2, p.Boards), Strip(new(111.5f, 95, 22.13f), new(118.5f, 95, 22.13f), 4.5, 0.03, p.Rug, 7), Of(115, 95, 22.85, 1.8, 0.9, 0.08, p.Boards));
        foreach (var (x, y) in new[] { (109.3, 90.3), (120.7, 90.3), (109.3, 99.7), (120.7, 99.7) }) Add(Of(x, y, 23.5, 0.3, 0.3, 3, p.Render));
        foreach (var (x, y) in new[] { (114.3, 94.7), (115.7, 94.7), (114.3, 95.3), (115.7, 95.3) }) Add(Of(x, y, 22.45, 0.12, 0.12, 0.75, p.Boards));
        // A closed house on its floor and an open one.
        foreach (double x in new[] { 150.0, 172 }) {
            Add(Of(x, 100, 22.05, 10, 8, 0.2, p.Paving), Of(x, 100, 25.65, 11, 9, 0.3, p.Boards), Of(x - 4.85, 100, 23.8, 0.3, 8, 3.4, p.Render), Of(x + 4.85, 100, 23.8, 0.3, 8, 3.4, p.Render), Of(x, 103.85, 23.8, 9.4, 0.3, 3.4, p.Render));
            if (x == 150) Add(Of(x, 96.15, 23.8, 9.4, 0.3, 3.4, p.Render));
        }
        // A path through the pond, along its bed.
        Add(Strip(new(170, 60, 22.08f), new(174, 60, 22.08f), 4, 0.2, p.Path), Strip(new(174, 60, 22.08f), new(186, 60, 18.08f), 4, 0.2, p.Path), Strip(new(186, 60, 18.08f), new(214, 60, 18.08f), 4, 0.2, p.Path),
            Strip(new(214, 60, 18.08f), new(226, 60, 22.08f), 4, 0.2, p.Path), Strip(new(226, 60, 22.08f), new(234, 60, 22.08f), 4, 0.2, p.Path));
        // Over the bumps, up the slope, and across the edge into the eastern neighbour.
        Add(Strip(new(12, 175, 22.17f), new(68, 175, 22.17f), 4, 0.3, p.Path), Strip(new(120, 146, 22.1f), new(120, 150, 22.1f), 4, 0.2, p.Path), Strip(new(120, 150, 22.1f), new(120, 190, 27.1f), 4, 0.2, p.Path));
        Add(Strip(new(236, 215, 22.1f), new(290, 215, 22.1f), 5, 0.2, p.Path));
        return prims;
    }

    /// <summary>A town of paths and plazas: a 24 m grid of soft paths, a plaza in every other square with kerbs, planters and a house, and a slab with a rug in the rest.</summary>
    internal static List<Prim> TownPrims(Pictures p, Guid region) {
        var prims = new List<Prim>();
        void Of(double x, double y, double z, double sx, double sy, double sz, Guid texture) => prims.Add(Box(x, y, z, sx, sy, sz, Entry(texture, Math.Max(1, sx / 4), Math.Max(1, Math.Max(sy, sz) / 4)), region: region));
        for (int i = 0; i <= 10; ++i) {
            float at = 8 + 24 * i;
            prims.Add(Strip(new(4, at, 22.08f), new(252, at, 22.08f), 4, 0.2, p.Path, region: region));
            prims.Add(Strip(new(at, 4, 22.1f), new(at, 252, 22.1f), 4, 0.2, p.Path, region: region));
        }
        for (int j = 0; j < 10; ++j)
            for (int i = 0; i < 10; ++i) {
                double x = 20 + 24 * i, y = 20 + 24 * j;
                if ((i + j) % 2 == 0) {
                    Of(x, y, 22, 17, 17, 0.3, p.Paving);
                    Of(x, y - 8.35, 22.1, 17, 0.3, 0.5, p.Render); Of(x - 8.35, y, 22.1, 0.3, 17, 0.5, p.Render);
                    for (int k = 0; k < 4; ++k) Of(x + (k % 2 * 2 - 1) * 5.5, y + (k / 2 * 2 - 1) * 5.5, 22.5, 1.6, 1.6, 0.9, p.Render);
                    Of(x, y, 24.4, 5, 5, 4.5, p.Render); Of(x, y, 26.8, 6, 6, 0.3, p.Boards);
                }
                else {
                    Of(x, y, 22, 14, 12, 0.24, p.Boards);
                    prims.Add(Strip(new((float)x - 4, (float)y, 22.15f), new((float)x + 4, (float)y, 22.15f), 5, 0.03, p.Rug, 8, region));
                    Of(x, y, 22.9, 2, 1, 0.1, p.Boards); Of(x, y, 22.5, 0.4, 0.4, 0.8, p.Boards);
                }
            }
        return prims;
    }

    /// <summary>What the grid writer bakes: each region's land, its own prims and its neighbour's that reach it.</summary>
    internal static Dictionary<(int X, int Y), (Guid Id, Terrain Terrain, List<Prim> Prims)> Grid(Pictures p) {
        var west = WestPrims(p); var town = TownPrims(p, East);
        return new() {
            [(1000, 1000)] = (West, Land(WestHeight, p), [.. west, .. town.Where(t => t.GroupPosition.Value.X < 40).Select(t => Seen(t, 256))]),
            [(1001, 1000)] = (East, Land((_, _) => Ground, p), [.. town, .. west.Where(t => t.GroupPosition.Value.X > 216).Select(t => Seen(t, -256))]),
        };
    }

    internal static string Hash(byte[] bytes) => bytes == null ? "none" : Convert.ToHexStringLower(SHA256.HashData(bytes))[..16];
}

/// <summary>Writes ADR 0097's scenes and the figures of its comparisons; run on this build and on the one before it. Skipped without its variables.</summary>
[TestFixture, Category("Rendering"), Explicit("writes files for a comparison")]
public class GroundPaintWriter {
    /// <summary>
    /// The two regions of <see cref="GroundPaintScenes.Grid"/> with their parents, lit, into the folder <c>ANAX_PAINT_GRID</c> names, at the cell size <c>ANAX_PAINT_CELL</c> gives
    /// (auto when unset); <c>ANAX_PAINT_REGION</c> bakes one of them only (0 or 1), for its memory. Prints what each holds.
    /// </summary>
    [Test]
    public async Task WriteTheGrid() {
        string target = System.Environment.GetEnvironmentVariable("ANAX_PAINT_GRID"), cell = System.Environment.GetEnvironmentVariable("ANAX_PAINT_CELL") ?? "auto", only = System.Environment.GetEnvironmentVariable("ANAX_PAINT_REGION");
        if (string.IsNullOrEmpty(target)) Assert.Ignore("ANAX_PAINT_GRID names no folder.");
        var pictures = new GroundPaintScenes.Pictures();
        var regions = GroundPaintScenes.Grid(pictures);
        await using var cache = new TextureCache(pictures.Assets.Read);
        var config = EnvironmentScene.Config();
        config.MapTileInfo.DetailCellSize = cell;
        var renderer = new OBBRenderer(config, cache) { DrawWaterSurface = false };
        var baker = new RegionStructureBaker(renderer, null, TimeSpan.FromMinutes(20));
        var field = EnvironmentField.Uniform(EnvironmentShadowTests.SunAt(42, 30));
        var output = new RegionTilesetOutput(target, 6, 512) { Textures = BasisTextures.Shared, LookSalt = LookSalt.FromConfiguration("seed", "rdb") };
        int at = 0;
        foreach (var (place, region) in regions) {
            if (only != null && only != $"{at++}") continue;
            int dx = place.X == 1000 ? 1 : -1;
            var other = regions[(place.X + dx, place.Y)];
            var hood = Neighbourhood.Of(region.Id, region.Terrain, [new AdjacentTerrain(other.Id, dx, 0, other.Terrain)]);
            var bake = await baker.BakeRegionAsync(region.Id, place.X, place.Y, region.Terrain, region.Prims, StructureBake.NeighbourBit(dx, 0), new Vector2(place.X, place.Y), field, [], _ => false, _ => false,
                CancellationToken.None, hood: hood);
            var mesh = bake.Structure.Mesh;
            TestContext.Out.WriteLine($"{place} at {cell}: {region.Prims.Count} prims, {mesh?.TriangleCount ?? 0} triangles, {mesh?.Pages.Sum(p => (long)p.Width * p.Height) ?? 0} texels in {mesh?.Pages.Count ?? 0} page(s)");
            using (bake.Drape) {
                output.StageRegion(place.X, place.Y, bake.Terrain, bake.Drape.Bitmap, bake.Structure, CancellationToken.None, field, bake.Drape.Water);
                using var image = SKImage.FromBitmap(bake.Drape.Water?.Bed ?? bake.Drape.Bitmap);
                using var png = image.Encode(SKEncodedImageFormat.Png, 100);
                File.WriteAllBytes(Path.Combine(target, $"drape-{place.X}-{place.Y}.png"), png.ToArray());
            }
        }
        if (only == null) output.Commit(regions.Keys.ToHashSet(), true, true, null, CancellationToken.None);
        foreach (string file in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Order()) TestContext.Out.WriteLine($"{Path.GetFileName(file)} {new FileInfo(file).Length}");
        if (File.Exists("/proc/self/status")) TestContext.Out.WriteLine(File.ReadLines("/proc/self/status").First(l => l.StartsWith("VmHWM")));
    }
}
