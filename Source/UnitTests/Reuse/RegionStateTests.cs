using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Anaximander;
using Anaximander.Configuration;
using Anaximander.Eep;
using Anaximander.Reuse;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Eep;
using UnitTests.Rendering;

namespace UnitTests.Reuse;

/// <summary>ADR 0100: every single input of a region's tiles changes a digest, and the right one.</summary>
[TestFixture]
public class RegionStateTests {
    private static readonly Guid Region = Guid.NewGuid(), Neighbour = Guid.NewGuid(), Object = Guid.NewGuid();
    private static readonly byte[] Shared = RegionState.Common("code", w => ConfigurationKey.Write(w, new AppConfiguration(), true, "png"), TestSalt.Value);

    private static Prim Prim(Action<Prim> edit = null) {
        var prim = ReuseScene.Box(Object, 100, 100, extra: [0]);
        Fixtures.Set(prim, "RegionId", Region);
        edit?.Invoke(prim);
        return prim;
    }

    private static RegionRows Rows(Prim prim = null, bool scripted = false, Terrain terrain = null) => new(terrain ?? Fixtures.Terrain(), [prim ?? Prim()], EnvironmentField.Uniform(EnvironmentFrame.Default),
        [], null, [], scripted ? new ScriptedObjects(new HashSet<Guid> { Object }, [Object]) : ScriptedObjects.None);

    private static RegionState State(RegionRows rows, Guid? region = null, int x = 1000, int y = 1000, int neighbours = 0, byte[] common = null) =>
        RegionState.Of(region ?? Region, x, y, neighbours, rows, common ?? Shared, CancellationToken.None);

    /// <summary>Which digests differ: L, M and S.</summary>
    private static string Changed(RegionState a, RegionState b) =>
        (a.Look.SequenceEqual(b.Look) ? "" : "L") + (a.Main.SequenceEqual(b.Main) ? "" : "M") + (a.Scripted.SequenceEqual(b.Scripted) ? "" : "S");

    private static object Other(object value, Type type) {
        type = Nullable.GetUnderlyingType(type) ?? type;
        return true switch {
            _ when type == typeof(Guid) => Guid.NewGuid(),
            _ when type == typeof(int) => (value as int? ?? 0) + 1,
            _ when type == typeof(double) => (double)value + 0.001,
            _ when type == typeof(Vector3) => (value as Vector3? ?? Vector3.Zero) + new Vector3(0, 0.001f, 0),
            _ when type == typeof(Quaternion) => new Quaternion(0, 0, 0.001f, 1),
            _ when type == typeof(byte[]) => ((byte[])value ?? []).Append((byte)1).ToArray(),
            _ when type.IsPrimitive => Convert.ChangeType(Convert.ToInt64(value) + 1, type),
            _ => throw new NotSupportedException(type.Name),
        };
    }

    [Test]
    public void EveryFieldOfAPrimIsInTheDigestOfItsKind() {
        var covered = new[] { "Id", "ObjectFlags", "State", "PCode", "Position", "GroupPosition", "Rotation", "RootRotation", "Scale", "Texture", "ExtraParams", "Materials" };
        var otherwise = new Dictionary<string, string> {
            ["LinksetId"] = "says which digest", ["Name"] = "not drawn", ["RegionId"] = "own or foreign, below", ["Shape"] = "field by field, below", ["Pose"] = "below",
            ["StoredGroupPosition"] = "with an offset, below", ["FrameOffset"] = "says that a prim is stored elsewhere",
            ["IsPlant"] = "PCode", ["IsTree"] = "PCode", ["IsGrass"] = "PCode", ["IsNeverDrawn"] = "PCode", ["OnlyWhenPosed"] = "Scale and PCode",
            ["RootExtraParams"] = "Pose", ["InAnimatedLinkset"] = "Pose", ["Animation"] = "Pose",
        };
        Assert.That(typeof(Prim).GetProperties().Select(p => p.Name), Is.EquivalentTo(covered.Concat(otherwise.Keys)), "a new field has to be placed here, and in the digest if the renderer reads it");
        foreach (bool scripted in new[] { false, true }) {
            var before = State(Rows(scripted: scripted));
            string expected = scripted ? "S" : "M";
            Assert.That(Changed(before, State(Rows(scripted: scripted))), Is.Empty, "the same rows read again");
            foreach (string name in covered) {
                var property = typeof(Prim).GetProperty(name);
                var prim = Prim(p => property.SetValue(p, Other(property.GetValue(p), property.PropertyType)));
                Assert.That(Changed(before, State(Rows(prim, scripted))), Is.EqualTo(expected), name);
            }
            foreach (var field in typeof(PrimShape).GetProperties().Where(p => p.CanWrite && !p.GetMethod.IsStatic)) {
                var shape = PrimShape.Box with { };
                field.SetValue(shape, Other(field.GetValue(shape), field.PropertyType));
                Assert.That(Changed(before, State(Rows(Prim(p => Fixtures.Set(p, "Shape", shape)), scripted))), Is.EqualTo(expected), "Shape." + field.Name);
            }
            Assert.That(Changed(before, State(Rows(Prim(p => Fixtures.Set(p, "Shape", null)), scripted))), Is.EqualTo(expected), "no shape");
            Assert.That(Changed(before, State(Rows(Prim(p => Fixtures.Set(p, "RegionId", Neighbour)), scripted))), Is.EqualTo(expected), "whose it is");
            Assert.That(Changed(before, State(Rows(Prim(p => p.Pose = Anaximander.Geometry.AnimeshPose.NotDrawn), scripted))), Is.EqualTo(expected), "its pose");
            var shifted = Prim(p => p.Offset(new Vector2(256, 0)));
            var stored = Prim(p => { Fixtures.Set(p, "GroupPosition", p.GroupPosition.Value + new Vector3(256, 0, 0)); p.Offset(Vector2.Zero); });
            Assert.That(Changed(State(Rows(shifted, scripted)), State(Rows(stored, scripted))), Is.EqualTo(expected), "where it is stored");
        }
    }

    [Test]
    public void EveryFieldOfTheTerrainIsInADigest() {
        var before = State(Rows());
        foreach (var property in typeof(Terrain).GetProperties()) {
            var terrain = Fixtures.Terrain();
            property.SetValue(terrain, Other(property.GetValue(terrain), property.PropertyType));
            Assert.That(Changed(before, State(Rows(terrain: terrain))), Is.EqualTo(property.Name is "WaterHeight" or "TerrainHeightMin" ? "M" : "L"), property.Name);
        }
        Assert.That(Changed(before, State(Rows(terrain: Fixtures.Terrain((x, y) => x == 255 && y == 255 ? 20.0001 : 20)))), Is.EqualTo("M"), "one height");
    }

    [Test]
    public void EveryOtherRowIsInADigest() {
        Assert.That(typeof(RegionRows).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public).Max(c => c.GetParameters().Length), Is.EqualTo(7), "a new row has to be tested here");
        var rows = Rows(); var before = State(rows);
        var frame = TestFrames.Moonlit();
        Assert.That(Changed(before, State(rows with { Environment = EnvironmentField.Uniform(frame) })), Is.EqualTo("L"));
        Assert.That(Changed(before, State(rows with { Environment = null })), Is.EqualTo("L"));
        var set = new ViewerTerrainSet(Guid.NewGuid());
        Assert.That(Changed(before, State(rows with { TerrainMaterials = set.Value })), Is.EqualTo("L"));
        Assert.That(Changed(State(rows with { TerrainMaterials = set.Value }), State(rows with { TerrainMaterials = set.Value with { Overrides = [1] } })), Is.EqualTo("L"));
        // The 3D bake's: a neighbour's ground at the border.
        var adjacent = new AdjacentTerrain(Neighbour, 1, 0, Fixtures.Terrain());
        var beside = State(rows with { Adjacent = [adjacent] });
        Assert.That(Changed(before, beside), Is.EqualTo("M"));
        Assert.That(Changed(beside, State(rows with { Adjacent = [adjacent with { Terrain = Fixtures.Terrain((x, y) => x == 0 && y == 9 ? 21 : 20) }] })), Is.EqualTo("M"));
        Assert.That(Changed(before, State(rows with { Adjacent = null })), Is.EqualTo("M"));
        // Lights, by who can change them.
        PrimLight Lamp(float intensity) => ReuseScene.LightOf(Prim(p => Fixtures.Set(p, "ExtraParams", ReuseScene.Light(intensity))));
        Assert.That(Changed(before, State(rows with { Lights = [Lamp(1)] })), Is.EqualTo("M"));
        Assert.That(Changed(State(rows with { Lights = [Lamp(1)] }), State(rows with { Lights = [Lamp(0.5f)] })), Is.EqualTo("M"));
        var scripted = Rows(scripted: true);
        Assert.That(Changed(State(scripted with { Lights = [Lamp(1)] }), State(scripted with { Lights = [Lamp(0.5f)] })), Is.EqualTo("S"));
        // Scripts: which own prims there are, and a linkset that changes sides.
        Assert.That(Changed(before, State(scripted)), Is.EqualTo("MS"));
        Assert.That(Changed(State(scripted), State(scripted with { Scripted = scripted.Scripted with { OwnPrims = [Object, Guid.NewGuid()] } })), Is.EqualTo("M"));
        // A neighbour's scripted object counts by what it changes here, not by whether it is there: a chairlift passes the border all day.
        Prim Boat(float x, float turn = 0) => Prim(p => {
            Fixtures.Set(p, "RegionId", Neighbour); Fixtures.Set(p, "GroupPosition", new Vector3(x, 100, 24)); Fixtures.Set(p, "Rotation", Quaternion.CreateFromAxisAngle(Vector3.UnitZ, turn));
        });
        RegionRows Beside(params Prim[] prims) => scripted with { Prims = prims, Scripted = scripted.Scripted with { OwnPrims = [] } };
        Assert.That(Changed(State(Beside()), State(Beside(Boat(260)))), Is.EqualTo("S"), "over the border");
        Assert.That(Changed(State(Beside()), State(Beside(Boat(266)))), Is.EqualTo("S"), "beside it");
        Assert.That(Changed(State(Beside(Boat(260))), State(Beside(Boat(261, turn: 1)))), Is.EqualTo("S"), "one that swings there");
    }

    [Test]
    public void AnObjectPosedOutsideItsRegionIsInADigest() {
        Prim Posed(Action<Prim> edit = null) => Prim(p => { p.Pose = Anaximander.Geometry.AnimeshPose.Elsewhere; Fixtures.Set(p, "GroupPosition", new Vector3(-90, 100, 24)); edit?.Invoke(p); });
        var before = State(Rows(Posed()));
        Assert.That(Changed(before, State(Rows(Posed()))), Is.Empty);
        Assert.That(Changed(before, State(Rows(Posed(p => Fixtures.Set(p, "Texture", new byte[] { 1 }))))), Is.EqualTo("M"));
        Assert.That(Changed(before, State(Rows(Posed(p => Fixtures.Set(p, "RootExtraParams", new byte[] { 1 }))))), Is.EqualTo("M"));
        Assert.That(Changed(before, State(Rows(Posed(p => Fixtures.Set(p, "Animation", new LinksetAnimation(LinksetAnimationStatus.One, Guid.NewGuid())))))), Is.EqualTo("M"));
    }

    [Test]
    public void PlaceNeighboursAndWhatAllRegionsShareAreInADigest() {
        var rows = Rows(); var before = State(rows);
        Assert.That(Changed(before, State(rows, region: Guid.NewGuid())), Is.EqualTo("M"));
        Assert.That(Changed(before, State(rows, x: 1001)), Is.EqualTo("M"));
        Assert.That(Changed(before, State(rows, y: 1001)), Is.EqualTo("M"));
        Assert.That(Changed(before, State(rows, neighbours: 1)), Is.EqualTo("M"));
        foreach (var common in new[] {
            RegionState.Common("other code", w => ConfigurationKey.Write(w, new AppConfiguration(), true, "png"), TestSalt.Value),
            RegionState.Common("code", w => ConfigurationKey.Write(w, new AppConfiguration(), true, "png"), TestSalt.Other),
            RegionState.Common("code", w => ConfigurationKey.Write(w, new AppConfiguration(), true, "png"), null),
        }) Assert.That(Changed(before, State(rows, common: common)), Is.EqualTo("L"));
    }

    [Test]
    public void EverySettingIsInTheKeyOrNamedWithTheReasonWhyNot() {
        static byte[] Key(AppConfiguration config, bool environment = true, string pictures = "png") => RegionState.Digest("test", w => ConfigurationKey.Write(w, config, environment, pictures));
        var folder = Directory.CreateTempSubdirectory("anax-settings-");
        try {
            string overlay = Path.Combine(folder.FullName, "overlay.png");
            File.WriteAllText(overlay, "one");
            var seen = new List<string>();
            foreach (var section in typeof(AppConfiguration).GetProperties()) {
                if (section.Name == "Upstreams") { seen.Add("Upstreams.*"); continue; }
                foreach (var option in section.PropertyType.GetProperties().Where(p => p.CanWrite)) {
                    string name = $"{section.Name}.{option.Name}";
                    if (!ConfigurationKey.Drawn.Contains(name)) {
                        string reason = ConfigurationKey.NotDrawn.ContainsKey(name) ? name : section.Name + ".*";
                        Assert.That(ConfigurationKey.NotDrawn, Does.ContainKey(reason), $"{name} has to be written to the key, or named with the reason why it is not");
                        seen.Add(reason);
                        continue;
                    }
                    seen.Add(name);
                    if (name == "Environment.Enabled") { Assert.That(Key(new(), environment: false), Is.Not.EqualTo(Key(new()))); continue; }
                    var changed = new AppConfiguration();
                    object at = section.GetValue(changed);
                    option.SetValue(at, option.Name switch {
                        "ImageFormat" => "PNG", "DetailCellSize" => "0.5", "TileNameFormat" => "x{X}y{Y}z{Z}", "WaterOverlay" => overlay,
                        _ => option.GetValue(at) switch { bool flag => !flag, int number => number + 1, _ => throw new AssertionException("no other value known for " + name) },
                    });
                    Assert.That(Key(changed), Is.Not.EqualTo(Key(new())), name);
                    if (name != "MapTileInfo.WaterOverlay") continue;
                    var first = Key(changed);
                    File.WriteAllText(overlay, "two");
                    Assert.That(Key(changed), Is.Not.EqualTo(first), "the overlay's content counts");
                }
            }
            Assert.That(seen.Distinct(), Is.EquivalentTo(ConfigurationKey.Drawn.Concat(ConfigurationKey.NotDrawn.Keys)), "no setting is named that does not exist");
            Assert.That(Key(new(), pictures: "ktx2"), Is.Not.EqualTo(Key(new())));
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public void TheCodeIsKnownByItsAssembliesAndLibraries() {
        string code = CodeIdentity.Current;
        foreach (string part in new[] { "Anaximander ", "DataReader ", "Configuration ", "SkiaSharp ", "skia-native ", "CoreJ2K", "executor cpu" }) Assert.That(code, Does.Contain(part));
        Assert.That(code, Does.Contain(typeof(OBBRenderer).Assembly.ManifestModule.ModuleVersionId.ToString("N")));
    }

    [Test]
    public void ANeighboursPrimCountsOnlyWhereTheBakesReadIt() {
        var before = State(Rows());
        Prim Beyond(float x) => ReuseScene.Box(Guid.NewGuid(), x, 100, width: 4, depth: 4);
        RegionRows With(Prim prim) { Fixtures.Set(prim, "RegionId", Neighbour); var rows = Rows(); return rows with { Prims = [.. rows.Prims, prim] }; }
        Assert.That(Changed(before, State(With(Beyond(400)))), Is.Empty);
        Assert.That(Changed(before, State(With(Beyond((float)(256 + RegionState.Margin))))), Is.EqualTo("M"));
        Assert.That(Changed(before, State(With(Beyond(255)))), Is.EqualTo("M"));
    }
}

internal sealed class ViewerTerrainSet(Guid material) {
    internal Anaximander.ViewerTerrain.TerrainMaterialSet Value { get; } = new(Guid.NewGuid(), [material, material, material, material], null, null);
}

/// <summary>ADR 0100: a sketch's distance follows the size of a change.</summary>
[TestFixture]
public class ChangeSketchTests {
    private static ChangeSketch Of(params Prim[] prims) { var sketch = new ChangeSketch(); foreach (var prim in prims) sketch.AddPrim(prim); return sketch; }
    private static readonly Guid Id = Guid.NewGuid();
    private static double Percent(ChangeSketch a, ChangeSketch b) { Assert.That(a.Distance(b), Is.EqualTo(b.Distance(a))); return a.Distance(b) * 100; }

    [Test]
    public void TheScoreGrowsWithTheChange() {
        var chair = ReuseScene.Box(Id, 100, 100, width: 1, depth: 1, height: 1);
        double nudge = Percent(Of(chair), Of(ReuseScene.Box(Id, 100.1f, 100, width: 1, depth: 1, height: 1)));
        double door = Percent(Of(ReuseScene.Box(Id, 100, 100, width: 2, depth: 0.2f, height: 3)), Of(ReuseScene.Box(Id, 99, 101, width: 0.2f, depth: 2, height: 3)));
        double tint = Percent(Of(ReuseScene.Box(Id, 100, 100, width: 10, depth: 1)), Of(ReuseScene.Box(Id, 100, 100, width: 10, depth: 1, tint: new Color4(0, 0, 1, 1))));
        double house = Percent(Of(), Of(ReuseScene.Box(Id, 104, 104)));
        double repainted = Percent(Of(ReuseScene.Box(Id, 104, 104)), Of(ReuseScene.Box(Id, 104, 104, tint: new Color4(0, 0, 1, 1))));
        double ferry = Percent(Of(ReuseScene.Box(Id, 60, 60, width: 10, depth: 40)), Of(ReuseScene.Box(Id, 160, 60, width: 10, depth: 40)));
        Assert.That(nudge, Is.LessThan(0.001));
        Assert.That(door, Is.GreaterThan(0).And.LessThan(0.02));
        Assert.That(tint, Is.InRange(0.001, 0.05));
        Assert.That(house, Is.EqualTo(100 / 65536d * 100).Within(0.03));
        Assert.That(repainted, Is.InRange(0.05, 0.3));
        Assert.That(ferry, Is.EqualTo(800 / 65536d * 100).Within(0.3));
    }

    [Test]
    public void ReshapedGroundCountsByItsAreaAndNothingPassesAHundredPercent() {
        ChangeSketch Ground(Func<double, double, double> height) { var sketch = new ChangeSketch(); sketch.AddGround(height, 20); return sketch; }
        Assert.That(Percent(Ground((_, _) => 20), Ground((x, y) => x < 128 && y < 128 ? 40 : 20)), Is.EqualTo(25).Within(0.001));
        Assert.That(Percent(Ground((_, _) => 20), Ground((_, _) => 4000)), Is.EqualTo(100));
        Assert.That(Percent(Ground((_, _) => 20), Ground((_, _) => double.NaN)), Is.EqualTo(100));
    }

    [Test]
    public void ALampThatIsSwitchedDoesNotRepaintItself() {
        var on = ReuseScene.Light(); var off = ReuseScene.Light(0);
        Assert.That(ChangeSketch.WithoutLight(on), Is.EqualTo(ChangeSketch.WithoutLight(off)));
        Assert.That(Percent(Of(ReuseScene.Box(Id, 100, 100, extra: on)), Of(ReuseScene.Box(Id, 100, 100, extra: off))), Is.Zero);
        Assert.That(ChangeSketch.WithoutLight([3, 1, 2]), Is.EqualTo(new byte[] { 3, 1, 2 }), "broken framing is kept as it is");
    }
}

/// <summary>ADR 0100: the private records.</summary>
[TestFixture]
public class ReuseRecordsTests {
    private DirectoryInfo _folder;
    private readonly List<string> _warnings = new();
    [SetUp] public void Create() { _folder = Directory.CreateTempSubdirectory("anax-records-"); _warnings.Clear(); }
    [TearDown] public void Remove() => _folder.Delete(true);
    private ReuseRecords Store(string secret = "secret") => new(_folder.FullName, _warnings.Add, secret);

    private static RegionRecord Record(Guid asset) {
        byte[] Digest(byte value) => Enumerable.Repeat(value, 32).ToArray();
        var sketch = new ChangeSketch(); sketch.AddPrim(ReuseScene.Box(Guid.NewGuid(), 10, 10));
        var bounds = new StructureBounds(new Anaximander.Tiles3D.Extent(1, 2, 3, 4), 5, 6);
        return new RegionRecord(new RegionState(Digest(1), Digest(2), Digest(3), sketch, new ChangeSketch()), new FileStamp(123, 456), [new AssetMiss(AssetMissKind.Mask, asset, 7)],
            new RegionContents("terrain", "structure", bounds, 0.5, null, null));
    }

    [Test]
    public void ARecordComesBackAsItWasAndTellsNothingToAReader() {
        var asset = Guid.NewGuid(); var record = Record(asset);
        Store().SaveRegion(3, 4, record, default);
        var read = Store().LoadRegion(3, 4);
        Assert.That(read.State.Look, Is.EqualTo(record.State.Look)); Assert.That(read.State.Main, Is.EqualTo(record.State.Main)); Assert.That(read.State.Scripted, Is.EqualTo(record.State.Scripted));
        Assert.That(read.State.MainSketch.Values.ToArray(), Is.EqualTo(record.State.MainSketch.Values.ToArray()));
        Assert.That(read.Tile, Is.EqualTo(record.Tile)); Assert.That(read.Misses, Is.EqualTo(record.Misses)); Assert.That(read.Contents, Is.EqualTo(record.Contents));
        string path = Path.Combine(_folder.FullName, ReuseRecords.FolderName, "3-4.record");
        byte[] file = File.ReadAllBytes(path);
        Assert.That(file.AsSpan().IndexOf(asset.ToByteArray()), Is.Negative);
        Assert.That(System.Text.Encoding.Latin1.GetString(file), Does.Not.Contain(asset.ToString()).And.Not.Contain("structure"));
        if (!OperatingSystem.IsWindows())
            Assert.That(File.GetUnixFileMode(Path.GetDirectoryName(path)), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void ARecordThatIsAlteredForeignOrAnotherRegionsIsNoRecordAndSaysSoOnce() {
        Store().SaveRegion(3, 4, Record(Guid.NewGuid()), default);
        string folder = Path.Combine(_folder.FullName, ReuseRecords.FolderName), path = Path.Combine(folder, "3-4.record");
        var store = Store();
        Assert.That(store.LoadRegion(9, 9), Is.Null);
        Assert.That(_warnings, Is.Empty, "no record is no fault");
        File.Copy(path, Path.Combine(folder, "5-6.record"));
        Assert.That(store.LoadRegion(5, 6), Is.Null, "another region's");
        byte[] good = File.ReadAllBytes(path);
        foreach (int at in new[] { 0, 10, 15, 30, good.Length - 1 }) {
            byte[] bad = [.. good]; bad[at] ^= 1; File.WriteAllBytes(path, bad);
            Assert.That(store.LoadRegion(3, 4), Is.Null, $"byte {at}");
        }
        File.WriteAllBytes(path, []);
        Assert.That(store.LoadRegion(3, 4), Is.Null);
        Assert.That(_warnings, Has.Count.EqualTo(1));
        File.WriteAllBytes(path, good);
        Assert.That(Store("another secret").LoadRegion(3, 4), Is.Null);
        Assert.That(Store().LoadRegion(3, 4), Is.Not.Null);
    }

    [Test]
    public void StaleRecordsGoAndForeignFilesStay() {
        var store = Store();
        foreach (var (x, y) in new[] { (1, 1), (2, 2) }) store.SaveRegion(x, y, Record(Guid.NewGuid()), default);
        store.SaveGrid(new GridRecord(new byte[32], new HashSet<(int, int)> { (1, 1), (2, 2) }), default);
        string foreign = Path.Combine(store.Folder, "02-2.record"); File.WriteAllText(foreign, "not ours");
        store.RemoveExcept(new HashSet<(int, int)> { (1, 1) }, default);
        Assert.That(Directory.GetFiles(store.Folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "1-1.record", "grid.record", "02-2.record" }));
        Assert.That(store.LoadGrid().Leaves, Is.EquivalentTo(new[] { (1, 1), (2, 2) }));
        store.RemoveGrid();
        Assert.That(store.LoadGrid(), Is.Null);
    }
}
