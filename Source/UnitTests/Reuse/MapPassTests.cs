using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Reuse;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;
using UnitTests.Rendering;

namespace UnitTests.Reuse;

/// <summary>ADR 0100: a pass draws what changed and leaves the same files as one that draws everything.</summary>
[TestFixture, Category("Rendering")]
public class MapPassTests {
    private static readonly Guid House = Guid.NewGuid(), Door = Guid.NewGuid();

    private ReuseScene _scene;
    private SceneRegion _west, _east, _far;
    [SetUp] public void Create() {
        _scene = new ReuseScene();
        _west = _scene.Add(1000, 1000); _east = _scene.Add(1001, 1000); _far = _scene.Add(1006, 1003);
        _west.Prims.Add(() => ReuseScene.Box(House, 100, 100));
    }
    [TearDown] public void Remove() => _scene.Dispose();

    private static Guid[] Drawn(MapPass.Result result) => result.Regions.Where(r => r.Verdict == RegionVerdict.Draw).Select(r => r.Region).ToArray();
    private async Task SameAsFromScratch(string why = null) => Assert.That(_scene.Tiles(), Is.EquivalentTo(await _scene.FromScratchAsync()), why);

    [TestCase("PNG", false, false), TestCase("JPEG", false, false), TestCase("PNG", true, false), TestCase("JPEG", true, false), TestCase("PNG", true, true), TestCase("JPEG", false, true)]
    public async Task APartialRunLeavesTheFilesAFullRunWouldAndASecondDrawsNothing(string format, bool environment, bool tiles3D) {
        (_scene.Format, _scene.Environment, _scene.Tiles3D) = (format, environment, tiles3D);
        Assert.That(Drawn(await _scene.RunAsync()), Has.Length.EqualTo(3), "a first run finds no records");
        await SameAsFromScratch();
        var stamps = Stamps();

        var idle = await _scene.RunAsync();
        Assert.That(Drawn(idle), Is.Empty);
        Assert.That(idle.Regions.Select(r => r.Verdict), Is.All.EqualTo(RegionVerdict.Unchanged));
        Assert.That(idle.Written, Is.Empty);
        Assert.That(idle.ZoomRebuilt, Is.False);
        if (tiles3D) Assert.That((idle.Tiles3D.Written, idle.Tiles3D.Composed), Is.EqualTo((0, 0)));
        Assert.That(Stamps(), Is.EquivalentTo(stamps), "no published file is written again");

        _far.Prims.Add(() => ReuseScene.Box(Guid.Empty, 30, 200));
        _far.Terrain = () => Fixtures.Terrain((x, y) => 20 + (x > 128 ? 5 : 0));
        var changed = await _scene.RunAsync();
        Assert.That(Drawn(changed), Is.EqualTo(new[] { _far.Id }));
        Assert.That(changed.ZoomRebuilt, Is.False);
        await SameAsFromScratch();
        Assert.That(_scene.Warnings, Is.Empty);
    }

    private Dictionary<string, DateTime> Stamps() => _scene.Tiles().Keys.ToDictionary(name => name, name => File.GetLastWriteTimeUtc(Path.Combine(_scene.Maps, name)));

    // A 3D bake takes seconds, so the steps at which the 3D tiles are in the same state as the 2D ones run without them.
    [TestCase(false, "ocean tile", "regions", "region", "region 2", "ring", "zoom", "cleanup", "3D", "grid record"), TestCase(true, "region 2", "3D", "grid record")]
    public async Task ARunStoppedAtAnyStepIsRepairedByTheNext(bool tiles3D, params string[] stops) {
        (_scene.Environment, _scene.Tiles3D) = (!tiles3D, tiles3D);
        if (tiles3D) _scene.Regions.Remove(_east);
        await _scene.RunAsync();
        int edit = 0;
        foreach (string stop in stops) {
            // An edit to two regions, one that left and one that came, so that every step has something to do.
            float x = 40 + ++edit * 12;
            _west.Prims[0] = () => ReuseScene.Box(House, x, 100);
            _far.Terrain = () => Fixtures.Terrain((px, _) => 20 + px * x / 5000);
            _east.At = _east.At == (1001, 1000) ? (1003, 1001) : (1001, 1000);
            int regions = 0;
            await Assert.ThrowsAsync<IOException>(() => _scene.RunAsync(step: name => {
                if (name == "region" && ++regions == 2) name = "region 2";
                if (name == stop) throw new IOException("stopped");
            }), stop);
            await _scene.RunAsync();
            await SameAsFromScratch("stopped before " + stop);
            Assert.That((await _scene.RunAsync()).Written, Is.Empty, "and then nothing is left to do: " + stop);
        }
    }

    [Test]
    public async Task MovedRemovedOfflineAndUnlocatedRegionsAreHandledAsInAFullRun() {
        (_scene.Environment, _scene.Tiles3D) = (true, true);
        await _scene.RunAsync();
        // Moved: drawn where it is now, gone from where it was.
        _far.At = (1010, 1010);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        await SameAsFromScratch("moved");
        Assert.That(Directory.GetFiles(_scene.Records).Select(Path.GetFileName), Is.EquivalentTo(new[] { "1000-1000.record", "1001-1000.record", "1010-1010.record", "grid.record" }));
        // Two that change places are both drawn.
        (_west.At, _far.At) = (_far.At, _west.At);
        Assert.That(Drawn(await _scene.RunAsync()), Is.SupersetOf(new[] { _west.Id, _far.Id }));
        await SameAsFromScratch("swapped");
        // Offline: its last tile and its record stay, and it is not drawn when it comes back as it was.
        var before = _scene.Tiles();
        _far.Online = false;
        Assert.That((await _scene.RunAsync()).Written, Is.Empty);
        Assert.That(_scene.Tiles(), Is.EquivalentTo(before));
        _far.Online = true;
        Assert.That(Drawn(await _scene.RunAsync()), Is.Empty);
        // A position nobody knows: nothing is removed.
        _far.At = null; _scene.CleanupAllowed = false;
        await _scene.RunAsync();
        Assert.That(before.Keys, Is.SubsetOf(_scene.Tiles().Keys.Concat(before.Keys.Where(name => name.StartsWith("3d")))));
        // Removed.
        _scene.Regions.Remove(_far); _scene.CleanupAllowed = true;
        await _scene.RunAsync();
        await SameAsFromScratch("removed");
    }

    [Test]
    public async Task APlaceholderIsWrittenOnceAndTheRegionIsDrawnWhenItAnswersAgain() {
        _scene.Configure = config => { config.DefaultTiles.CrashedRegion = "color"; config.DefaultTiles.OfflineRegion = "color"; config.DefaultTiles.OfflineRegionRed = 200; };
        await _scene.RunAsync();
        _far.Answers = false;
        Assert.That((await _scene.RunAsync()).Written, Is.EqualTo(new[] { (1006, 1003) }));
        Assert.That(File.Exists(Path.Combine(_scene.Records, "1006-1003.record")), Is.False, "a placeholder has no record");
        await SameAsFromScratch("crashed");
        Assert.That((await _scene.RunAsync()).Written, Is.Empty, "the same placeholder is not written twice");
        _far.Online = false;
        Assert.That((await _scene.RunAsync()).Written, Is.EqualTo(new[] { (1006, 1003) }));
        await SameAsFromScratch("offline");
        _far.Online = _far.Answers = true;
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        await SameAsFromScratch("back");
    }

    [Test]
    public async Task ATileThatWasDeletedReplacedOrDamagedIsMadeAgain() {
        _scene.Tiles3D = true;
        await _scene.RunAsync();
        string tile = Path.Combine(_scene.Maps, "map-1-1006-1003-objects.png");
        File.Delete(tile);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        File.WriteAllText(tile, "something else");
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        string terrain = Directory.GetFiles(Path.Combine(_scene.Maps, "3d"), "1-1006-1003-*.glb").First();
        File.WriteAllText(terrain, "damaged");
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        // A zoom tile, a zoom cache and a 3D parent need no region drawn.
        File.Delete(Path.Combine(_scene.Maps, "map-2-1006-1002-objects.png"));
        Assert.That((await _scene.RunAsync()).ZoomRebuilt, Is.True);
        File.Delete(Directory.GetFiles(Path.Combine(_scene.Maps, "raw"), "3-*.png", SearchOption.AllDirectories).First());
        Assert.That((await _scene.RunAsync()).ZoomRebuilt, Is.True);
        File.Delete(Directory.GetFiles(Path.Combine(_scene.Maps, "3d"), "2-1006-1002-*.glb").First());
        var parent = await _scene.RunAsync();
        Assert.That(Drawn(parent), Is.Empty);
        Assert.That(parent.Tiles3D.Composed, Is.GreaterThan(0));
        await SameAsFromScratch();
    }

    [Test]
    public async Task AFullRunNewCodeAndChangedSettingsDrawEverythingOnce() {
        _scene.Tiles3D = true;
        await _scene.RunAsync();
        var full = await _scene.RunAsync(full: true);
        Assert.That(full.Written, Has.Count.EqualTo(3));
        Assert.That(full.ZoomRebuilt, Is.True);
        Assert.That(full.Tiles3D.Written, Is.EqualTo(3));
        await SameAsFromScratch("full");
        foreach (var (what, change) in new (string, Action)[] {
            ("rebuilt", () => _scene.Code = "code 2"),
            ("format", () => _scene.Format = "JPEG"),
            ("environment", () => _scene.Environment = true),
            ("cell size", () => _scene.Configure = config => config.MapTileInfo.DetailCellSize = "0.5"),
        }) {
            change();
            var result = await _scene.RunAsync();
            Assert.That(Drawn(result), Has.Length.EqualTo(3), what);
            Assert.That(result.ZoomRebuilt, Is.True, what);
            Assert.That((await _scene.RunAsync()).Written, Is.Empty, what);
        }
    }

    /// <summary>With a processed store a bake can be handed back. It is only where nothing changed: whatever changes the 2D tile's inputs bakes the 3D tile as well.</summary>
    [Test]
    public async Task WhateverDrawsThe2DTileBakesThe3DOneToo() {
        _scene.Tiles3D = _scene.Processed = true;
        async Task<(int Drawn, int Baked)> RunAsync(Action<string> step = null) {
            await using var session = new ReuseScene.Session(_scene, step: step);
            Assert.That(session.Store, Is.Not.Null);
            var result = await session.Pass.RunAsync(false, default);
            return (Drawn(result).Length, session.Baker.Baked);
        }
        Assert.That(await RunAsync(), Is.EqualTo((3, 3)));
        Assert.That(await RunAsync(), Is.EqualTo((0, 0)));
        var missing = Guid.NewGuid();
        Chattel.Stratus.StratusAsset found = null;
        _scene.Read = (id, _) => Task.FromResult(id == missing ? found : null);
        foreach (var (what, regions, change) in new (string, int, Action)[] {
            ("other code, which no version kept by hand tells of", 3, () => _scene.Code = "code 2"),
            ("the 2D size", 3, () => _scene.Configure = config => config.MapTileInfo.PixelScale = 32),
            ("the 2D format", 3, () => _scene.Format = "JPEG"),
            ("an object", 1, () => _far.Prims.Add(() => ReuseScene.Box(Door, 128, 128, texture: missing))),
            ("an asset that appears", 1, () => found = Fixtures.Asset(missing)),
        }) {
            change();
            Assert.That(await RunAsync(), Is.EqualTo((regions, regions)), what);
            Assert.That(await RunAsync(), Is.EqualTo((0, 0)), what);
        }
        // What is left of the size and format before is not looked at.
        async Task SameTiles() => Assert.That(await _scene.FromScratchAsync(), Is.SubsetOf(_scene.Tiles()));
        await SameTiles();
        // Nothing changed, only a file or a record is gone: the same bake is taken again.
        File.Delete(Path.Combine(_scene.Maps, "map-1-1006-1003-objects.jpg"));
        Assert.That(await RunAsync(), Is.EqualTo((1, 0)), "a lost 2D tile");
        Directory.Delete(_scene.Records, true);
        Assert.That(await RunAsync(), Is.EqualTo((3, 0)), "lost records");
        await SameTiles();
    }

    [Test]
    public async Task TurningThe3DTilesOffAndOnKeepsNothingThatIsMissing() {
        await _scene.RunAsync();
        _scene.Tiles3D = true;
        Assert.That(Drawn(await _scene.RunAsync()), Has.Length.EqualTo(3));
        await SameAsFromScratch();
    }

    [Test]
    public async Task AFailed3DCommitIsMadeUpForByTheNextRunWithoutDrawing() {
        _scene.Tiles3D = true;
        await _scene.RunAsync();
        _far.Prims.Add(() => ReuseScene.Box(House, 60, 60));
        await using (var session = new ReuseScene.Session(_scene)) {
            session.Tileset.BeforeIndexReplaced = _ => throw new IOException("disk full");
            Assert.That((await session.Pass.RunAsync(false, default)).Tiles3D.Failed, Is.True);
        }
        var next = await _scene.RunAsync();
        Assert.That(Drawn(next), Is.Empty);
        Assert.That(next.Tiles3D.Written, Is.EqualTo(1));
        await SameAsFromScratch();
    }

    [Test]
    public async Task ANeighboursEditNearTheBorderDrawsBothRegionsAndOneFarFromItOnlyItsOwn() {
        _east.Prims.Add(() => ReuseScene.Box(House, 200, 100));
        await _scene.RunAsync();
        _east.Prims[0] = () => ReuseScene.Box(House, 210, 100);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _east.Id }));
        _east.Prims[0] = () => ReuseScene.Box(House, 3, 100);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EquivalentTo(new[] { _east.Id, _west.Id }));
        await SameAsFromScratch();
    }

    // ---- What scripts do ----------------------------------------------------------------------------------------------------------

    [Test]
    public async Task ADoorThatOpensAndClosesIsNeverDrawnButAFerryIs() {
        _west.ScriptedLinksets.Add(Door);
        _west.Prims.Add(() => ReuseScene.Box(Door, 60, 60, width: 2, depth: 0.2f, height: 3));
        await _scene.RunAsync();
        for (int i = 0; i < 6; ++i) {
            bool open = i % 2 == 0;
            _west.Prims[1] = () => open ? ReuseScene.Box(Door, 59, 61, width: 0.2f, depth: 2, height: 3) : ReuseScene.Box(Door, 60, 60, width: 2, depth: 0.2f, height: 3);
            var result = await _scene.RunAsync();
            Assert.That(result.Written, Is.Empty);
            Assert.That(result.Regions.Single(r => r.Region == _west.Id).Verdict, Is.EqualTo(open ? RegionVerdict.Skipped : RegionVerdict.Unchanged));
        }
        _west.Prims[1] = () => ReuseScene.Box(Door, 60, 60, width: 10, depth: 40);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _west.Id }));
        _west.Prims[1] = () => ReuseScene.Box(Door, 160, 60, width: 10, depth: 40);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _west.Id }), "a ferry at another dock");
        await SameAsFromScratch();
    }

    [Test]
    public async Task EachKindOfChangeIsDrawnOrSkippedAsTheRulesSay() {
        _scene.Environment = true;
        _west.ScriptedLinksets.Add(Door);
        _west.Prims.Add(() => ReuseScene.Box(Door, 60, 60, width: 2, depth: 2, extra: ReuseScene.Light()));
        await _scene.RunAsync();
        async Task Expect(string what, RegionVerdict verdict, Action change) {
            change();
            Assert.That((await _scene.RunAsync()).Regions.Single(r => r.Region == _west.Id).Verdict, Is.EqualTo(verdict), what);
            await _scene.RunAsync(full: true);
        }
        await Expect("a hair's breadth of an unscripted prim", RegionVerdict.Draw, () => _west.Prims[0] = () => ReuseScene.Box(House, 100.01f, 100));
        await Expect("a scripted lamp goes out", RegionVerdict.Skipped, () => _west.Prims[1] = () => ReuseScene.Box(Door, 60, 60, width: 2, depth: 2, extra: ReuseScene.Light(0)));
        await Expect("a scripted prim moves a little", RegionVerdict.Skipped, () => _west.Prims[1] = () => ReuseScene.Box(Door, 60.5f, 60, width: 2, depth: 2));
        await Expect("a scripted prim is added", RegionVerdict.Draw, () => { var small = Guid.NewGuid(); _west.ScriptedLinksets.Add(small); _west.Prims.Add(() => ReuseScene.Box(small, 9, 9, width: 1.1f, depth: 1.1f)); });
        await Expect("and removed", RegionVerdict.Draw, () => _west.Prims.RemoveAt(2));
        await Expect("an object gets its first script", RegionVerdict.Draw, () => _west.ScriptedLinksets.Add(House));
        await Expect("and loses its last", RegionVerdict.Draw, () => _west.ScriptedLinksets.Remove(House));
        await Expect("the ground", RegionVerdict.Draw, () => _west.Terrain = () => Fixtures.Terrain((x, y) => 20 + (x + y) / 64d + (x == 7 && y == 7 ? 0.01 : 0)));
        await Expect("the sky", RegionVerdict.Draw, () => _west.Frame = TestFrames.Moonlit());
        _scene.Configure = config => config.Startup.ScriptedRedrawThreshold = 0;
        await Expect("a scripted light, with the threshold at 0", RegionVerdict.Draw, () => _west.Prims[1] = () => ReuseScene.Box(Door, 60.5f, 60, width: 2, depth: 2, extra: ReuseScene.Light()));
    }

    [Test]
    public async Task ARegionDrawnOverTheOceanRingByAStoppedRunIsNotLeftThere() {
        _scene.Environment = true;
        await _scene.RunAsync();
        async Task Stop() => await Assert.ThrowsAsync<IOException>(() => _scene.RunAsync(step: name => { if (name == "ring") throw new IOException("stopped"); }));
        // It came, and was gone before the ring was looked at.
        _far.At = (1002, 1000);
        await Stop();
        _far.At = (1006, 1003);
        await _scene.RunAsync();
        await SameAsFromScratch();
        // It came, and stopped answering: its tile is its own, not the ocean's.
        _far.At = (1002, 1000);
        await Stop();
        byte[] tile = File.ReadAllBytes(Path.Combine(_scene.Maps, "map-1-1002-1000-objects.png"));
        _far.Online = false;
        await _scene.RunAsync();
        Assert.That(File.ReadAllBytes(Path.Combine(_scene.Maps, "map-1-1002-1000-objects.png")), Is.EqualTo(tile));
    }

    // ---- Missing assets -----------------------------------------------------------------------------------------------------------

    [Test]
    public async Task AnAssetThatCannotBeDecodedIsNoReasonToDrawUntilItCan() {
        var damaged = Guid.NewGuid();
        var good = Fixtures.Asset(damaged);
        var found = new Chattel.Stratus.StratusAsset { Id = damaged, Type = good.Type, Data = good.Data[..(good.Data.Length / 8)] };
        _scene.Read = (id, _) => Task.FromResult(id == damaged ? found : null);
        _west.Prims.Add(() => ReuseScene.Box(Door, 150, 150, width: 30, depth: 30, texture: damaged));
        await _scene.RunAsync();
        Assert.That(Drawn(await _scene.RunAsync()), Is.Empty);
        found = good;
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _west.Id }));
        await SameAsFromScratch();
    }

    [TestCase(false), TestCase(true)]
    public async Task AMissingAssetIsAskedForOnceARunAndDrawnWhenItAppears(bool tiles3D) {
        _scene.Tiles3D = tiles3D;
        var missing = Guid.NewGuid();
        var reads = new List<Guid>();
        Chattel.Stratus.StratusAsset found = null;
        _scene.Read = (id, _) => { lock (reads) reads.Add(id); return Task.FromResult(id == missing ? found : null); };
        foreach (var region in new[] { _west, _far }) region.Prims.Add(() => ReuseScene.Box(Door, 150, 150, width: 30, depth: 30, texture: missing));
        await _scene.RunAsync();
        reads.Clear();
        Assert.That(Drawn(await _scene.RunAsync()), Is.Empty, "still missing");
        Assert.That(reads.Count(id => id == missing), Is.EqualTo(1), "both regions take one answer");
        found = Fixtures.Asset(missing);
        Assert.That(Drawn(await _scene.RunAsync()), Is.EquivalentTo(new[] { _west.Id, _far.Id }));
        await SameAsFromScratch();
        Assert.That(Drawn(await _scene.RunAsync()), Is.Empty);
    }

    [Test]
    public async Task ACheckThatDoesNotEndAndTooManyMissesDrawAgain() {
        _scene.Configure = config => config.MapTileInfo.RenderTimeoutSeconds = 20;
        var missing = Guid.NewGuid();
        _far.Prims.Add(() => ReuseScene.Box(Door, 150, 150, width: 30, depth: 30, texture: missing));
        await _scene.RunAsync();
        // The read outlasts the check's deadline and ends in the render that follows.
        _scene.Configure = config => config.MapTileInfo.RenderTimeoutSeconds = 4;
        int asked = 0;
        _scene.Read = async (id, ct) => { if (id == missing && Interlocked.Increment(ref asked) == 1) await Task.Delay(TimeSpan.FromSeconds(5), ct); return null; };
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        _scene.Read = null;
        Assert.That(Drawn(await _scene.RunAsync()), Is.Empty);
        for (int i = 0; i <= AssetMisses.MaxRecorded; ++i) {
            var texture = Guid.NewGuid(); float x = 10 + i % 16 * 14, y = 10 + i / 16 * 14;
            _far.Prims.Add(() => ReuseScene.Box(Door, x, y, texture: texture));
        }
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }));
        Assert.That(Drawn(await _scene.RunAsync()), Is.EqualTo(new[] { _far.Id }), "more than can be recorded");
    }

    [Test]
    public async Task RecordsThatCannotBeReadCostADrawingAndOneWarning() {
        await _scene.RunAsync();
        foreach (string file in Directory.GetFiles(_scene.Records)) File.WriteAllBytes(file, File.ReadAllBytes(file)[..^1]);
        Assert.That(Drawn(await _scene.RunAsync()), Has.Length.EqualTo(3));
        Assert.That(_scene.Warnings, Has.Count.EqualTo(1));
        _scene.Secret = "another database";
        Assert.That(Drawn(await _scene.RunAsync()), Has.Length.EqualTo(3));
        Assert.That(_scene.Warnings, Has.Count.EqualTo(2));
        await SameAsFromScratch();
    }
}
