using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Configuration;
using Anaximander.Eep;
using Anaximander.Geometry;
using Anaximander.Reuse;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using SkiaSharp;
using UnitTests.Eep;
using UnitTests.Rendering;

namespace UnitTests.Reuse;

/// <summary>What the database would say of one region. Everything is made anew for each read, as rows are.</summary>
internal sealed class SceneRegion {
    internal Guid Id = Guid.NewGuid();
    internal (int X, int Y)? At;
    internal bool Online = true, Answers = true;
    internal Func<Terrain> Terrain = () => Fixtures.Terrain((x, y) => 20 + (x + y) / 64d);
    internal readonly List<Func<Prim>> Prims = new();
    internal EnvironmentFrame Frame = EnvironmentFrame.Default;
    internal readonly HashSet<Guid> ScriptedLinksets = new();
}

/// <summary>A small grid whose rows come from memory, over a map folder that outlives each <see cref="Session"/>, as it outlives a process.</summary>
internal sealed class ReuseScene : IDisposable {
    internal readonly DirectoryInfo Folder = Directory.CreateTempSubdirectory("anax-reuse-");
    internal readonly List<SceneRegion> Regions = new();
    internal readonly SculptRenderTests.Assets Assets = new();
    internal readonly List<string> Warnings = new();
    internal string Code = "code 1", Format = "PNG", Secret = "server=somewhere;password=secret";
    internal bool Environment, Tiles3D, CleanupAllowed = true;
    /// <summary>Whether there is a processed store (<c>Folders.ProcessedDataPath</c>), which can hand a 3D bake back. Its folder outlives the sessions too.</summary>
    internal bool Processed;
    internal Action<AppConfiguration> Configure;
    internal Func<Guid, CancellationToken, Task<Chattel.Stratus.StratusAsset>> Read;

    internal string Maps => Path.Combine(Folder.FullName, "maps");
    internal string Records => Path.Combine(Maps, ReuseRecords.FolderName);
    public void Dispose() => Folder.Delete(true);

    internal SceneRegion Add(int x, int y) { var region = new SceneRegion { At = (x, y) }; Regions.Add(region); return region; }

    internal AppConfiguration Config(string maps = null) {
        var config = Fixtures.Config(maps ?? Maps, 16, 3, server: false, Format);
        config.Startup.MaxParallelism = 2;
        config.Tiles3D.Enabled = Tiles3D;
        config.Environment.Enabled = Environment;
        Configure?.Invoke(config);
        return config;
    }

    /// <summary>One process: runs the first pass.</summary>
    internal async Task<MapPass.Result> RunAsync(bool full = false, Action<string> step = null, string maps = null, CancellationToken ct = default) {
        await using var session = new Session(this, maps, step);
        return await session.Pass.RunAsync(full, ct);
    }

    /// <summary>The tiles a new installation would draw of the same grid, for a comparison.</summary>
    internal async Task<Dictionary<string, string>> FromScratchAsync() {
        string maps = Path.Combine(Folder.FullName, "scratch-" + Guid.NewGuid().ToString("N"));
        await RunAsync(full: true, maps: maps);
        return Tiles(maps);
    }

    /// <summary>Every published file but the private ones, by a hash of its content. 3D files nobody names any more are left out.</summary>
    internal Dictionary<string, string> Tiles(string maps = null) {
        maps ??= Maps;
        string index = Path.Combine(maps, "3d", "tileset.json");
        string named = File.Exists(index) ? File.ReadAllText(index) : "";
        return Directory.EnumerateFiles(maps, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(maps, path))
            .Where(name => !Path.GetFileName(name).StartsWith('.') && !name.StartsWith(ReuseRecords.FolderName))
            .Where(name => !name.StartsWith("3d") || name.EndsWith("tileset.json") || named.Contains(Path.GetFileName(name)))
            .ToDictionary(name => name, name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(maps, name)))));
    }

    private RDBMap Map() => new(Regions.Select(r => new Region(null) {
        Id = r.Id, Location = r.At is { } at ? new Vector2(at.X, at.Y) : null, Size = new Vector2(256, 256), Name = r.Online ? "region" : null,
    }), CleanupAllowed);

    internal RegionRows Rows(Guid id) {
        var region = Regions.Single(r => r.Id == id);
        var prims = region.Prims.Select(make => make()).ToList();
        foreach (var prim in prims) Fixtures.Set(prim, "RegionId", region.Id);
        var adjacent = new List<AdjacentTerrain>();
        var scripts = new HashSet<Guid>(region.ScriptedLinksets);
        foreach (var other in Regions.Where(r => r != region && r.At is { } p && Math.Abs(p.X - region.At.Value.X) <= 1 && Math.Abs(p.Y - region.At.Value.Y) <= 1)) {
            var (dx, dy) = (other.At.Value.X - region.At.Value.X, other.At.Value.Y - region.At.Value.Y);
            foreach (var make in other.Prims) {
                var prim = make();
                Fixtures.Set(prim, "RegionId", other.Id);
                prim.Offset(new Vector2(dx * 256, dy * 256));
                prims.Add(prim);
            }
            adjacent.Add(new AdjacentTerrain(other.Id, dx, dy, other.Terrain()));
            scripts.UnionWith(other.ScriptedLinksets);
        }
        var own = prims.Where(p => p.RegionId == region.Id && scripts.Contains(p.LinksetId)).Select(p => p.Id).Order().ToArray();
        var environment = Environment ? EnvironmentField.Uniform(region.Frame) : null;
        var lights = Environment ? prims.Where(p => ExtraParams.TryReadLight(p.ExtraParams, out _, out _)).Select(LightOf).ToArray() : null;
        return new RegionRows(region.Terrain(), prims, environment, lights, null, Tiles3D ? adjacent : null, new ScriptedObjects(scripts, own));
    }

    internal static PrimLight LightOf(Prim prim) => new(prim.Id, prim.GroupPosition.Value, prim.Position ?? Vector3.Zero, prim.RootRotation, prim.ExtraParams, prim.Rotation, prim.Scale) { LinksetId = prim.LinksetId };

    /// <summary>A box; <paramref name="id"/> is also its linkset.</summary>
    internal static Prim Box(Guid id, float x, float y, float z = 24, float width = 10, float depth = 10, float height = 8, Color4? tint = null, Guid? texture = null, byte[] extra = null) {
        var entry = new Primitive.TextureEntry(new UUID(texture ?? Guid.Parse(Texture.BLANK_TEXTURE_ID)));
        entry.DefaultTexture.RGBA = tint ?? new Color4(0.8f, 0.2f, 0.1f, 1);
        var prim = Prim.FromSnapshot(id, new Vector3(x, y, z), Vector3.Zero, Quaternion.Identity, null, new Vector3(width, depth, height), PrimShape.Box, entry.GetBytes(), extra, null);
        Fixtures.Set(prim, "LinksetId", id);
        return prim;
    }

    /// <summary>Extra parameters with one light entry.</summary>
    internal static byte[] Light(float intensity = 1, float radius = 10) {
        var data = new byte[1 + 6 + 16];
        data[0] = 1;
        BitConverter.GetBytes((ushort)ExtraParams.LightKind).CopyTo(data, 1);
        BitConverter.GetBytes(16u).CopyTo(data, 3);
        data[7] = data[8] = data[9] = 255; data[10] = (byte)(intensity * 255);
        BitConverter.GetBytes(radius).CopyTo(data, 11); BitConverter.GetBytes(0f).CopyTo(data, 15); BitConverter.GetBytes(0.75f).CopyTo(data, 19);
        return data;
    }

    /// <summary>The objects of one process.</summary>
    internal sealed class Session : IAsyncDisposable {
        internal readonly AppConfiguration Config;
        internal readonly RDBMap Map;
        internal readonly TextureCache Textures;
        internal readonly ProcessedRegionStore Store;
        internal readonly RegionStructureBaker Baker;
        internal readonly TileGenerator Generator;
        internal readonly TileImageWriter Writer;
        internal readonly RegionTilesetOutput Tileset;
        internal readonly RegionUpdater Updater;
        internal readonly ReuseRecords Records;
        internal readonly OceanRingOutput Ring;
        internal readonly MapPass Pass;

        internal Session(ReuseScene scene, string maps = null, Action<string> step = null) {
            Config = scene.Config(maps);
            Directory.CreateDirectory(Config.Folders.MapTilePath);
            Map = scene.Map();
            Textures = new TextureCache(async (id, ct) => scene.Read != null ? await scene.Read(id, ct) : await scene.Assets.Read(id, ct));
            Generator = new TileGenerator(Config, Textures);
            Generator.RegionRenderer.RowSource = (region, _) => Task.FromResult(scene.Rows(region.Id));
            Writer = new TileImageWriter(Config);
            Ring = new OceanRingOutput(Writer, (tile, near, ct) => Generator.RenderRingTileAsync(tile, near, ct), ct => Generator.RingKeyAsync(ct), Config.MapTileInfo.PixelScale, 2);
            if (scene.Processed && maps == null) Store = ProcessedRegionStore.TryOpen(Path.Combine(scene.Folder.FullName, "processed"), scene.Warnings.Add);
            if (scene.Tiles3D) {
                Tileset = new RegionTilesetOutput(Config.Folders.MapTilePath, Config.TileZooming.HighestZoomLevel, Config.MapTileInfo.PixelScale, TimeSpan.FromHours(1)) {
                    StructureDeadline = TimeSpan.FromMinutes(5), LookSalt = TestSalt.Value, GridDefault = () => Generator.RegionRenderer.CurrentDefaultFrame, Ocean = () => scene.Environment ? Ring.ThreeDInput() : null,
                };
                Baker = new RegionStructureBaker(Generator.RegionRenderer, Store, TimeSpan.FromMinutes(5)) { LookSalt = TestSalt.Value, PlantPixelScale = Config.MapTileInfo.PixelScale };
            }
            Records = new ReuseRecords(Config.Folders.MapTilePath, scene.Warnings.Add, scene.Secret);
            Updater = new RegionUpdater(Config, Map, Writer, Generator, Textures, Store, () => scene.Environment, Ring, Tileset, Baker, Records, scene.Tiles3D ? TestSalt.Value : null) {
                Accessible = (region, _) => Task.FromResult(scene.Regions.Single(r => r.Id == region.Id).Answers), Code = scene.Code,
            };
            Pass = new MapPass(Config, Map, Writer, Generator, Ring, Tileset, Updater, () => scene.Environment,
                ct => { using var lease = Map.AcquireCleanupLease(); Updater.RemoveStale(MapUpdateCoordinator.RegionPositions(Map.GetRegionUUIDs().Select(id => Map.GetRegionByUUID(id).Location)), ct); }) { Step = step };
        }

        public async ValueTask DisposeAsync() { Generator.Dispose(); await Textures.DisposeAsync(); Store?.Dispose(); }
    }
}
