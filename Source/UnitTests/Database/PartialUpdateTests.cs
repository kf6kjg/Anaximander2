using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Reuse;
using DataReader;
using NUnit.Framework;
using Tomlyn;

namespace UnitTests.Database;

/// <summary>ADR 0100 against real rows: which objects are scripted, what a notification draws, and the application's two ways to run.</summary>
public partial class DatabaseTests {
    [Test]
    public async Task ALinksetWithAScriptInAnyPrimIsScriptedWhole() {
        Guid door = Guid.NewGuid(), frame = Guid.NewGuid(), handle = Guid.NewGuid(), wall = Guid.NewGuid(), physical = Guid.NewGuid(), high = Guid.NewGuid();
        await AddPrim(door, door, 1, 2); await AddPrim(frame, door, 2, 3, child: true); await AddPrim(handle, door, 3, 0.1, child: true);
        await AddPrim(wall, wall, 1, 4); await AddPrim(physical, physical, 1, 2, flags: 1); await AddPrim(high, high, 1, 2, altitude: 900);
        await Execute(_local, "DROP TABLE IF EXISTS primitems");
        var region = new RDBMap(_config).GetRegionByUUID(_localId);
        var unread = await region.GetScriptedObjectsAsync(default);
        Assert.That((unread.Linksets.Count, unread.OwnPrims.Count, unread.Failure.Contains("1146")), Is.EqualTo((0, 0, true)), "what cannot be read counts as unscripted");
        await Execute(_local, File.ReadAllText(Fixture("primitems.sql")));
        await Execute(_remote, File.ReadAllText(Fixture("primitems.sql")));
        try {
            string script = Guid.NewGuid().ToString();
            await AddItem(handle, script, assetType: 10); await AddItem(handle, script, assetType: 10); // two, in a prim too small to draw
            await AddItem(wall, script, assetType: 7); // a notecard
            await AddItem(physical, script, assetType: 10); await AddItem(high, script, assetType: 10);
            var scripted = await region.GetScriptedObjectsAsync(default);
            Assert.That(scripted.Failure, Is.Null);
            Assert.That(scripted.Linksets, Is.EquivalentTo(new[] { door, physical, high }));
            Assert.That(scripted.OwnPrims, Is.EqualTo(new[] { door, frame, handle, physical, high }.Order()), "whatever a script may have made of them");
            // The neighbour sees them as scripted too, and none as its own.
            var beside = await new RDBMap(_config).GetRegionByUUID(_remoteId).GetScriptedObjectsAsync(default);
            Assert.That((beside.Linksets.SetEquals(scripted.Linksets), beside.OwnPrims.Count, beside.Failure), Is.EqualTo((true, 0, (string)null)));
            await Assert.CatchAsync<OperationCanceledException>(() => region.GetScriptedObjectsAsync(new CancellationToken(true)));
        }
        finally { foreach (string route in new[] { _local, _remote }) await Execute(route, "DROP TABLE IF EXISTS primitems"); }
    }

    [Test]
    public async Task SharedRowsAreTheRowsEachRegionWouldReadForItself() {
        Guid lamp = Guid.NewGuid(), wall = Guid.NewGuid();
        await AddPrim(lamp, lamp, 1, 2); await AddPrim(wall, wall, 1, 4);
        await Execute(_local, "UPDATE primshapes SET ExtraParams=@light WHERE UUID=@id", ("light", Reuse.ReuseScene.Light()), ("id", lamp.ToString()));
        byte[] heights = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, heights); await SeedTerrain(_remote, _remoteId, heights);
        var map = new RDBMap(_config);
        async Task<string> Rows(Guid id) {
            var region = map.GetRegionByUUID(id);
            var prims = await region.GetPrimsAsync(); var lights = await region.GetLightPrimsAsync(); var ground = await region.GetTerrainAsync();
            return string.Join("; ", prims.Select(p => $"{p.Id} {p.RegionId} {p.GroupPosition} {p.StoredGroupPosition} {p.FrameOffset}")
                .Concat(lights.Lights.Select(l => $"{l.Id} {l.GroupPosition}")).Append($"{ground.WaterHeight} {ground.GetBlendedHeight(7, 9)}"));
        }
        string local = await Rows(_localId), remote = await Rows(_remoteId);
        Assert.That(local, Does.Contain(lamp.ToString())); Assert.That(remote, Does.Contain(lamp.ToString()), "beside it");
        await using (var shared = map.ShareRows([_localId, _remoteId], default)) {
            for (int pass = 0; pass < 2; ++pass) {
                Assert.That(await Rows(_localId), Is.EqualTo(local)); Assert.That(await Rows(_remoteId), Is.EqualTo(remote));
            }
            await Execute(_local, "UPDATE prims SET GroupPositionX=GroupPositionX+3 WHERE UUID=@id", ("id", lamp.ToString()));
            Assert.That(await Rows(_remoteId), Is.EqualTo(remote), "one answer for the whole run");
            shared.Done(_localId); shared.Done(_remoteId);
            Assert.That(shared.Held, Is.EqualTo((0, 0L)));
            Assert.That(await Rows(_remoteId), Is.Not.EqualTo(remote), "done: the database is asked");
        }
        Assert.That(await Rows(_localId), Is.Not.EqualTo(local));
    }

    /// <summary>The 2D parts of a running server over the fixture's databases.</summary>
    private sealed class LiveMapParts : IAsyncDisposable {
        internal readonly RDBMap Map;
        internal readonly TileImageWriter Writer;
        internal readonly TextureCache Textures = new(new Chattel.ChattelReader(new Chattel.ChattelConfiguration((string)null)));
        internal readonly TileGenerator Generator;
        internal readonly RegionUpdater Regions;
        internal readonly MapUpdateCoordinator Updates;
        internal readonly MapPass Pass;
        internal readonly List<Guid> Asked = new();
        internal Action<Guid> BeforeRegion = _ => { }, AfterRegion = _ => { };
        internal Action BeforeCommit = () => { };
        internal LiveMapParts(Anaximander.Configuration.AppConfiguration config) {
            Map = new RDBMap(config); Writer = new TileImageWriter(config); Generator = new TileGenerator(config, Textures);
            var ring = new OceanRingOutput(Writer, (_, _, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), config.MapTileInfo.PixelScale);
            Regions = new RegionUpdater(config, Map, Writer, Generator, Textures, null, () => false, ring, null, null, new ReuseRecords(config.Folders.MapTilePath, _ => { }, "secret"), null) {
                Accessible = (_, _) => Task.FromResult(true),
            };
            void Cleanup(CancellationToken ct) {
                using var lease = Map.AcquireCleanupLease();
                Regions.RemoveStale(MapUpdateCoordinator.RegionPositions(Map.GetRegionUUIDs().Select(id => Map.GetRegionByUUID(id).Location)), ct);
            }
            Pass = new MapPass(config, Map, Writer, Generator, ring, null, Regions, () => false, Cleanup);
            Updates = new MapUpdateCoordinator(config, Map, Writer, async (id, force, ct) => {
                Asked.Add(id); BeforeRegion(id);
                bool written = await Regions.UpdateAsync(id, force, ct);
                AfterRegion(id);
                return written;
            }, ct => { Cleanup(ct); BeforeCommit(); }, ring: ring, beginUpdate: Regions.BeginRun, beginOutput: Regions.BeginOutput, committed: Regions.Commit);
        }
        public async ValueTask DisposeAsync() { Generator.Dispose(); await Textures.DisposeAsync(); }
    }

    private string PartialTile(int x, int y, int z = 1) => Path.Combine(_output.FullName, $"map-{z}-{x}-{y}-objects.png");

    [Test]
    public async Task ANotificationDrawsWhatChangedAroundItAndAFailedOneIsMadeUpFor() {
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _offlineId.ToString()));
        byte[] heights = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, heights); await SeedTerrain(_remote, _remoteId, heights);
        await Execute(_local, File.ReadAllText(Fixture("primitems.sql"))); await Execute(_remote, File.ReadAllText(Fixture("primitems.sql")));
        try {
            Guid door = Guid.NewGuid(), house = Guid.NewGuid();
            await AddPrim(door, door, 1, 2, altitude: 200); await AddItem(door, Guid.NewGuid().ToString(), assetType: 10);
            await AddPrim(house, house, 1, 6, altitude: 200);
            _config.MapTileInfo.PixelScale = 8;
            await using var live = new LiveMapParts(_config);
            Assert.That((await live.Pass.RunAsync(false, default)).Written, Has.Count.EqualTo(2));
            Dictionary<string, (DateTime, byte[])> Tiles() => Directory.GetFiles(_output.FullName, "*.png", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.GetLastWriteTimeUtc(f), File.ReadAllBytes(f)));
            string[] Written(Dictionary<string, (DateTime, byte[])> before) => Tiles().Where(t => !before.TryGetValue(t.Key, out var old) || old.Item1 != t.Value.Item1).Select(t => Path.GetFileName(t.Key)).Where(n => n.StartsWith("map-")).Order().ToArray();
            string[] around = ["map-1-1000-1000-objects.png", "map-2-1000-1000-objects.png", "map-3-1000-1000-objects.png"];

            // Nothing changed, as when a region restarts: the region and its neighbour are looked at, and nothing is written.
            var before = Tiles();
            await live.Updates.UpdateAsync(_localId, default);
            Assert.That(live.Asked, Is.EquivalentTo(new[] { _localId, _remoteId }));
            Assert.That(Written(before), Is.Empty);
            Assert.That(live.Regions.LoadGrid(), Is.Not.Null);

            // A door that swings, many times.
            for (int i = 1; i <= 4; ++i) {
                await Execute(_local, "UPDATE prims SET GroupPositionX=@x WHERE UUID=@id", ("x", 100 + i % 2), ("id", door.ToString()));
                await live.Updates.UpdateAsync(_localId, default);
            }
            Assert.That(Written(before), Is.Empty);

            // Somebody moves the house by a hand's breadth: drawn, with the tiles above it, and the neighbour is left alone. The door is where it is now.
            await Execute(_local, "UPDATE prims SET GroupPositionX=100.1 WHERE UUID=@id", ("id", house.ToString()));
            await live.Updates.UpdateAsync(_localId, default);
            Assert.That(Written(before), Is.EqualTo(around));

            // Forced: both regions, whatever they were drawn from.
            before = Tiles();
            await live.Updates.UpdateAsync(_localId, force: true, default);
            Assert.That(Written(before), Is.EqualTo(new[] { around[0], "map-1-1001-1000-objects.png", around[1], around[2] }));
            Assert.That(Tiles().OrderBy(t => t.Key).Select(t => t.Value.Item2), Is.EqualTo(before.OrderBy(t => t.Key).Select(t => t.Value.Item2)), "and they come out the same");

            // An update that fails after its region was drawn: the region is up to date for the next one, which still has to compose what lies above it.
            foreach (string where in new[] { "after the region", "at the end" }) {
                before = Tiles();
                await Execute(_local, "UPDATE prims SET GroupPositionX=GroupPositionX-30 WHERE UUID=@id", ("id", house.ToString()));
                if (where == "after the region") live.AfterRegion = id => { if (id == _localId) throw new IOException("disk full"); };
                else live.BeforeCommit = () => throw new IOException("disk full");
                await Assert.ThrowsAsync<IOException>(() => live.Updates.UpdateAsync(_localId, default));
                live.AfterRegion = _ => { }; live.BeforeCommit = () => { };
                Assert.That(live.Regions.LoadGrid(), Is.Null, "a process that starts now composes every zoom tile");
                before = Tiles().ToDictionary(t => t.Key, t => t.Value);
                await live.Updates.UpdateAsync(_remoteId, default);
                Assert.That(Written(before), Is.EqualTo(around[1..]), where);
                Assert.That(live.Regions.LoadGrid(), Is.Not.Null);
                await SameAsAFullRun();
            }

            // A forced update that fails draws again without comparing when it is retried, even by a plain notification.
            live.BeforeCommit = () => throw new IOException("disk full");
            await Assert.ThrowsAsync<IOException>(() => live.Updates.UpdateAsync(_localId, force: true, default));
            live.BeforeCommit = () => { };
            before = Tiles();
            await live.Updates.UpdateAsync(_remoteId, default);
            Assert.That(Written(before), Does.Contain(around[0]).And.Contain("map-1-1001-1000-objects.png"));
            before = Tiles();
            await live.Updates.UpdateAsync(_remoteId, default);
            Assert.That(Written(before), Is.Empty, "and only once");
            // So does one that fails before it knows where the region is.
            await Execute(_core, "RENAME TABLE estate_map TO estate_map_away");
            await Assert.CatchAsync<DatabaseException>(() => live.Updates.UpdateAsync(_localId, force: true, default));
            await Execute(_core, "RENAME TABLE estate_map_away TO estate_map");
            await live.Updates.UpdateAsync(_remoteId, default);
            Assert.That(Written(before), Does.Contain(around[0]));
            before = Tiles();

            // A read that fails draws nothing and loses nothing.
            await Execute(_local, "UPDATE terrain SET Heightfield=@bad WHERE RegionUUID=@id", ("id", _localId.ToString()), ("bad", new byte[] { 1, 2 }));
            await Assert.ThrowsAsync<InvalidDataException>(() => live.Updates.UpdateAsync(_localId, default));
            Assert.That(Written(before), Is.Empty);
            var other = new byte[heights.Length]; for (int i = 0; i < other.Length; i += 8) BitConverter.GetBytes(60d).CopyTo(other, i);
            await Execute(_local, "UPDATE terrain SET Heightfield=@good WHERE RegionUUID=@id", ("id", _localId.ToString()), ("good", other));
            await live.Updates.UpdateAsync(_remoteId, default);
            Assert.That(Written(before), Is.EqualTo(around), "the neighbourhood of the failed notification is still owed");

            // A region that moves takes its tile, its record and both ancestor chains with it.
            await Execute(_core, "UPDATE regions SET locX=1010 WHERE uuid=@id", ("id", _localId.ToString()));
            await live.Updates.UpdateAsync(_remoteId, default);
            Assert.That(File.Exists(PartialTile(1000, 1000)), Is.False);
            Assert.That(Directory.GetFiles(Path.Combine(_output.FullName, ReuseRecords.FolderName)).Select(Path.GetFileName), Is.EquivalentTo(new[] { "1001-1000.record", "1010-1000.record", "grid.record" }));
            await SameAsAFullRun();
        }
        finally { foreach (string route in new[] { _local, _remote }) await Execute(route, "DROP TABLE IF EXISTS primitems"); }

        async Task SameAsAFullRun() {
            var folder = Directory.CreateTempSubdirectory("anax-full-run-");
            string output = _config.Folders.MapTilePath;
            try {
                _config.Folders.MapTilePath = folder.FullName;
                await using (var scratch = new LiveMapParts(_config)) await scratch.Pass.RunAsync(true, default);
                var expected = Directory.GetFiles(folder.FullName, "*.png", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(folder.FullName, f), File.ReadAllBytes);
                var actual = Directory.GetFiles(output, "*.png", SearchOption.AllDirectories).ToDictionary(f => Path.GetRelativePath(output, f), File.ReadAllBytes);
                Assert.That(actual.Keys, Is.EquivalentTo(expected.Keys));
                foreach (var (name, bytes) in expected) Assert.That(actual[name], Is.EqualTo(bytes), name);
            }
            finally { _config.Folders.MapTilePath = output; folder.Delete(true); }
        }
    }

    [Test]
    public async Task TheApplicationKeepsWhatIsUnchangedInBatchAndServerAndDrawsWhatIsForced() {
        await Execute(_core, "DELETE FROM estate_map WHERE RegionID=@id", ("id", _offlineId.ToString()));
        byte[] heights = File.ReadAllBytes(Rendering.Fixtures.Input("terrain.f64le"));
        await SeedTerrain(_local, _localId, heights); await SeedTerrain(_remote, _remoteId, heights);
        string maps = Path.Combine(_output.FullName, "maps");
        _config.Folders.MapTilePath = maps; _config.MapTileInfo.PixelScale = 8; _config.Startup.ServerMode = false;
        _config.Server.ListenAddress = "127.0.0.1"; _config.Server.Port = 0; _config.Server.APIKeys = "fixture-force-key";
        string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
        string app = Environment.GetEnvironmentVariable("ANAX_PROCESS_APP_DLL") ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "Anaximander", configuration, "Anaximander.dll"));
        string log = Path.Combine(_output.FullName, "console.xml");
        File.WriteAllText(log, "<log4net><appender name='Console' type='log4net.Appender.ConsoleAppender'><layout type='log4net.Layout.PatternLayout'><conversionPattern value='%message%newline'/></layout></appender><root><level value='INFO'/><appender-ref ref='Console'/></root></log4net>");
        string Toml(string name, Action change) { change(); string path = Path.Combine(_output.FullName, name); File.WriteAllText(path, TomlSerializer.Serialize(_config)); return path; }
        Dictionary<string, DateTime> Times() => Directory.GetFiles(maps, "*", SearchOption.AllDirectories).Where(f => !f.Contains("/.anaximander")).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        async Task<string> Batch(string toml, int code = 0) {
            await using var batch = new ChildApplication(app, toml, log, _output.FullName);
            Assert.That(await batch.Exit(), Is.EqualTo(code), batch.Output);
            return batch.Output;
        }

        string partial = Toml("partial.toml", () => { });
        Assert.That(await Batch(partial), Does.Contain("2 region(s) to draw"));
        Assert.That(Directory.Exists(Path.Combine(maps, "raw")), Is.True, "a batch keeps the lossless zoom cache");
        var times = Times();
        Assert.That(await Batch(partial), Does.Contain("2 unchanged"));
        Assert.That(Times(), Is.EquivalentTo(times));
        Assert.That(await Batch(Toml("full.toml", () => _config.Startup.Update = "full")), Does.Contain("2 region(s) to draw"));

        times = Times();
        await using var server = new ChildApplication(app, Toml("server.toml", () => { _config.Startup.Update = "partial"; _config.Startup.ServerMode = true; }), log, _output.FullName);
        using var client = new HttpClient { BaseAddress = await server.Listening(), Timeout = ChildApplication.Patience };
        Assert.That(server.Output, Does.Contain("2 unchanged"));
        Assert.That(await Batch(partial, code: 2), Does.Contain("is using the map output directory"));
        Assert.That(Times(), Is.EquivalentTo(times), "neither the server's start nor the refused batch wrote anything");
        client.DefaultRequestHeaders.Add("Authorization", "fixture-force-key");
        async Task Post(string query, HttpStatusCode expected = HttpStatusCode.NoContent) {
            using var response = await client.PostAsync($"updateregion/{_localId}{query}", new StringContent("{\"changes\":[\"RegionStart\"]}", Encoding.UTF8, "application/json"));
            Assert.That(response.StatusCode, Is.EqualTo(expected), server.Output);
        }
        await Post("");
        Assert.That(Times(), Is.EquivalentTo(times), "a region that starts again unchanged is not drawn");
        await Post("?force=maybe", HttpStatusCode.BadRequest);
        await Post("?force=true");
        Assert.That(Times()[Path.Combine(maps, "map-1-1000-1000-objects.png")], Is.GreaterThan(times[Path.Combine(maps, "map-1-1000-1000-objects.png")]));
    }
}
