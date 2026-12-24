using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Tiles3D;
using Anaximander.Tiles3D.Structures;
using DataReader;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0091 as amended 2026-12-22: with a cell size, a region whose 3D structures need more memory than the machine or container could ever give is skipped, by its own counts and not
/// by the estimate, and everything that fits waits. The memory is an injected figure. (Not parallel: it reads the log.)
/// </summary>
[TestFixture, Category("Rendering"), NonParallelizable]
public class BakeMemoryTests {
    private static readonly Guid RegionId = Guid.Parse("7b2c0a41-2f43-4c8e-9d55-0a1b2c3d4e5f"), OtherId = Guid.Parse("0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f");
    private static readonly Prim[] Small = [StructureBakeTests.Box(new Vector3(100, 100, 24), new Vector3(6, 6, 8))];
    /// <summary>Stacked sheets: a surface that needs several times the memory of the small box.</summary>
    private static readonly Prim[] Large = [.. Enumerable.Range(0, 8).Select(i => StructureBakeTests.Box(new Vector3(128, 128, 30 + 10 * i), new Vector3(70, 70, 2)))];
    private const long Plenty = 1L << 40;

    private long _total;
    private List<string> _warnings;
    private DirectoryInfo _folder;
    private ProcessedRegionStore _store;
    private TextureCache _cache;
    private MemoryGate _gate;
    private log4net.Appender.MemoryAppender _log;
    private log4net.Core.Level _rootLevel;
    private bool _configured;

    private static log4net.Repository.Hierarchy.Hierarchy Repository => (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository(typeof(RegionStructureBaker).Assembly);

    [SetUp]
    public void Setup() {
        _total = Plenty;
        _warnings = new();
        _folder = Directory.CreateTempSubdirectory("anax-bake-memory-");
        _store = ProcessedRegionStore.TryOpen(Path.Combine(_folder.FullName, "processed"), message => Assert.Fail(message));
        _cache = new TextureCache(new SculptRenderTests.Assets().Read);
        _gate = new MemoryGate(() => _total, warn: _warnings.Add, total: () => _total);
        var repository = Repository;
        (_rootLevel, _configured) = (repository.Root.Level, repository.Configured);
        _log = new();
        _log.ActivateOptions();
        repository.Root.AddAppender(_log); repository.Root.Level = log4net.Core.Level.Warn; repository.Configured = true; repository.RaiseConfigurationChanged(EventArgs.Empty);
    }

    [TearDown]
    public async Task Delete() {
        Repository.Root.RemoveAppender(_log); Repository.Root.Level = _rootLevel; Repository.Configured = _configured;
        await _cache.DisposeAsync();
        _store.Dispose();
        _folder.Delete(true);
    }

    /// <summary>Sets the machine's memory so that a bake may need at most <paramref name="bytes"/>.</summary>
    private void Limit(long bytes) => _total = (long)Math.Ceiling(bytes / MemoryGate.Share);
    /// <summary>The warnings logged since the last call, the gate's own among them.</summary>
    private string[] Warnings() {
        var all = _log.GetEvents().Where(e => e.Level >= log4net.Core.Level.Warn).Select(e => e.RenderedMessage).Concat(_warnings).ToArray();
        _log.Clear(); _warnings.Clear();
        return all;
    }

    private RegionStructureBaker Baker(string cell = "1") {
        var config = Fixtures.Config(".");
        config.MapTileInfo.DetailCellSize = cell;
        return new RegionStructureBaker(new OBBRenderer(config, _cache), _store, TimeSpan.FromMinutes(5), drapeSize: 16) { Memory = _gate };
    }
    private RegionTilesetOutput Output() => new(_folder.FullName, 2, 16) {
        ParentLimits = StructureLimits.Unlimited, Detail = DetailCell.TryParse("1", out var cell) ? cell : default, Memory = _gate };
    private static Terrain Land(double height = 20) => Fixtures.Terrain((_, _) => height);

    /// <summary>One region's update as the program makes it: staged, then committed. Whether it was staged.</summary>
    private static async Task<bool> Update(RegionTilesetOutput output, RegionStructureBaker baker, IReadOnlyList<Prim> prims, Terrain terrain = null, int x = 0, Guid? region = null,
            CancellationToken cancellationToken = default, BakeMeasurement measurement = null, bool commit = true) {
        var id = region ?? RegionId;
        output.BeginUpdate();
        bool staged = await output.StageRegionAsync(x, 0, id.ToString(), async ct => {
            var bake = await baker.BakeRegionAsync(id, x, 0, terrain ?? Land(), prims, StructureBake.AllNeighbours, new Vector2(x, 0), null, [], output.IsPublishedStructure, output.IsPublishedTerrain, ct,
                measurement, publishedPlants: output.IsPublishedPlants, keepsStructures: () => output.HasStructures(x, 0));
            return (bake.Drape, bake.Terrain, bake.Structure, bake.Environment);
        }, cancellationToken);
        if (commit) output.Commit(new HashSet<(int, int)> { (x, 0) }, true, false, null, CancellationToken.None);
        return staged;
    }

    /// <summary>The published index, read from disk, with every file it names there and whole.</summary>
    private Dictionary<NodeKey, TileEntry> Published() {
        string folder = Path.Combine(_folder.FullName, "3d");
        var nodes = Tileset.Read(File.ReadAllBytes(Path.Combine(folder, "tileset.json")));
        foreach (var entry in nodes.Values)
            foreach (string name in new[] { entry.Name, entry.Structure }.Where(n => n != null))
                Assert.That(Tileset.Hash(File.ReadAllBytes(Path.Combine(folder, name))), Is.EqualTo(Tileset.HashOf(name)));
        return nodes;
    }
    private static readonly NodeKey Leaf = new(1, 0, 0), Parent = new(2, 0, 0);

    private static void IsOneSkip(string[] warnings, Guid region, long limit, string gets) {
        Assert.That(warnings, Has.Length.EqualTo(1), string.Join("\n", warnings));
        Assert.That(warnings[0], Does.Contain(region.ToString()).And.Contains("skipped: it needs at least ").And.Contains($"at most {MemoryGate.Text(limit)} here").And.Contains(gets));
    }

    /// <summary>What a bake of <paramref name="prims"/> is expected to need, and what it needs by its counts, bytes.</summary>
    private async Task<(long Estimate, long Counted, byte[] Content)> Needs(Prim[] prims) {
        var config = Fixtures.Config(".");
        config.MapTileInfo.DetailCellSize = "1";
        var renderer = new OBBRenderer(config, _cache);
        var limits = StructureLimits.Unlimited;
        async Task<StructureSources> Emit() => await StructureBake.EmitAsync(renderer, Land(), prims, 1, limits, CancellationToken.None);
        var sources = await Emit();
        long estimate = BakeCounts.Estimate(sources.Triangles.Count, sources.OccupancyPoints, BakeCounts.EstimateGridBytes(sources.Triangles, 20, 1, limits)).PeakBytes();
        var counts = new BakeCounts { Sources = sources.Triangles.Count };
        var geometry = StructureBake.Geometry(sources.Triangles, (_, _) => 20, 0, 2, StructureBake.AllNeighbours, limits, CancellationToken.None, counts: counts);
        var mesh = StructureBake.Texture(geometry, new SourceIndex((await Emit()).Triangles, null, 1, CancellationToken.None), null, limits, CancellationToken.None, counts: counts);
        return (estimate, counts.PeakBytes(), Glb.WriteStructure(mesh));
    }

    [Test]
    public async Task ARegionIsSkippedByItsCountsAndNeverByTheEstimate() {
        var (estimate, counted, content) = await Needs(Large);
        Assert.That(estimate, Is.GreaterThan(1.5 * counted));
        Limit(counted);
        Assert.That(_gate.Limit, Is.EqualTo(counted).Within(1));
        Assert.That(await Update(Output(), Baker(), Large), Is.True);
        Assert.That(Warnings(), Is.Empty, "the estimate passes the limit, the counts do not");
        Assert.That(File.ReadAllBytes(Path.Combine(_folder.FullName, "3d", Published()[Leaf].Structure)), Is.EqualTo(content), "as with all the memory in the world");
        // Under it, wherever it falls, a bake either stops with a need over the limit or is that same bake; more memory never turns a bake into a skip.
        bool fits = false;
        var stops = new HashSet<string>();
        foreach (double limit in Enumerable.Range(0, 40).Select(i => (1 << 20) * Math.Pow(1.3, i)).TakeWhile(l => l < counted).Append(counted - 100_000)) {
            Limit((long)limit);
            string last = "";
            var measurement = new BakeMeasurement { Phase = (name, _) => last = name.Split(' ')[0] };
            try {
                var bake = await Baker().BakeRegionAsync(RegionId, 0, 0, Land(), Large, StructureBake.AllNeighbours, Vector2.Zero, null, [], _ => false, _ => false, CancellationToken.None, measurement,
                    keepsStructures: () => true);
                bake.Drape.Dispose();
                Assert.That(Glb.WriteStructure(bake.Structure.Mesh), Is.EqualTo(content));
                fits = true;
            }
            catch (BakeMemoryException e) {
                Assert.That(fits, Is.False, $"{limit} bytes");
                Assert.That((e.Need > e.Limit, e.Need <= counted, e.Limit), Is.EqualTo((true, true, _gate.Limit)), $"{e.Need} of {counted}");
                stops.Add(last);
            }
            Assert.That(_gate.State, Is.EqualTo((0L, 0)));
        }
        TestContext.Out.WriteLine($"estimate {estimate}, counted {counted}; stopped after: {string.Join(", ", stops)}");
        Assert.That(stops, Is.SupersetOf(new[] { "emit", "occupancy", "samples" }), "before the grid, in the flood and in the surface");
    }

    [Test]
    public async Task TheAtlasIsCountedBeforeItIsPainted() {
        // The surface needs more than the atlas in an ordinary region, so the texture is asked alone.
        var config = Fixtures.Config(".");
        config.MapTileInfo.DetailCellSize = "1";
        var limits = StructureLimits.Unlimited;
        async Task<List<SourceTriangle>> Emit() => (await StructureBake.EmitAsync(new OBBRenderer(config, _cache), Land(), Large, 1, limits, CancellationToken.None)).Triangles;
        var geometry = StructureBake.Geometry(await Emit(), (_, _) => 20, 0, 2, StructureBake.AllNeighbours, limits, CancellationToken.None);
        var index = new SourceIndex(await Emit(), null, 1, CancellationToken.None);
        int painted = 0;
        TexelShade shade = (rgb, _, _, _, _, _) => { ++painted; return rgb; };
        long before = new BakeCounts { KeptSamples = geometry.Samples.Count }.PeakBytes(), texels = 100_000;
        var refused = Assert.Throws<BakeMemoryException>(() => StructureBake.Texture(geometry, index, shade, limits, CancellationToken.None,
            counts: new BakeCounts { KeptSamples = geometry.Samples.Count, MemoryLimit = before + texels * StructureAtlas.BytesPerTexel }));
        Assert.That((refused.Need > refused.Limit, painted), Is.EqualTo((true, 0)), "and never with larger texels instead");
        Assert.That(StructureBake.Texture(geometry, index, shade, limits, CancellationToken.None, counts: new BakeCounts { MemoryLimit = Plenty }).Pages, Is.Not.Empty);
        Assert.That(painted, Is.GreaterThan(50_000));
    }

    [Test]
    public async Task ASkippedRegionKeepsItsPublishedTileItsRecordAndItsParentsAndIsTriedAgain() {
        var output = Output(); var baker = Baker();
        Assert.That(await Update(output, baker, Small), Is.True);
        var before = Published();
        var record = File.ReadAllText(Path.Combine(_folder.FullName, "processed", $"{RegionId:D}.structure3d"));
        Assert.That((before[Leaf].Structure, before[Parent].Structure), Is.Not.EqualTo(((string)null, (string)null)));
        // Edited into something the machine cannot bake, twice, and by a new process too.
        Limit(6 << 20);
        for (int run = 1; run <= 3; ++run) {
            if (run == 3) { output = Output(); baker = Baker(); }
            int baked = baker.Baked;
            Assert.That(await Update(output, baker, Large, Land(21)), Is.False);
            Assert.That(baker.Baked, Is.EqualTo(baked + 1), "tried again");
            IsOneSkip(Warnings(), RegionId, _gate.Limit, "Its published 3D tile is kept");
            Assert.That(Published(), Is.EqualTo(before), "the region's tile and its parent's");
            Assert.That(File.ReadAllText(Path.Combine(_folder.FullName, "processed", $"{RegionId:D}.structure3d")), Is.EqualTo(record), "which is still what the record says");
            Assert.That(_gate.State, Is.EqualTo((0L, 0)));
        }
        // Edited back, the kept tile is reused without a bake, whatever the memory.
        int before3 = baker.Baked;
        Assert.That(await Update(output, baker, Small), Is.True);
        Assert.That((baker.Baked, Warnings().Length), Is.EqualTo((before3, 0)));
        Assert.That(Published(), Is.EqualTo(before));
        // With more memory the large one is baked, and its parents show it.
        _total = Plenty;
        Assert.That(await Update(output, baker, Large, Land(21)), Is.True);
        var after = Published();
        Assert.That(after[Leaf].Structure, Is.Not.Null.And.Not.EqualTo(before[Leaf].Structure));
        Assert.That(after[Parent].Structure, Is.Not.Null.And.Not.EqualTo(before[Parent].Structure));
        Assert.That(_store.LoadStructureRecord(RegionId).Name, Is.EqualTo(after[Leaf].Structure));
        Assert.That(Warnings(), Is.Empty);
    }

    [Test]
    public async Task ASkippedRegionWithoutPublishedStructuresShowsItsTerrainAndIsTriedAgain() {
        var output = Output(); var baker = Baker();
        Limit(6 << 20);
        string terrain = null;
        for (int run = 1; run <= 2; ++run) {
            Assert.That(await Update(output, baker, Large), Is.True);
            Assert.That(baker.Baked, Is.EqualTo(run), "not reused: a skipped bake is not a finished one");
            IsOneSkip(Warnings(), RegionId, _gate.Limit, "shows its terrain and water without them");
            var nodes = Published();
            Assert.That((nodes[Leaf].Structure, nodes[Parent].Structure, nodes.Count), Is.EqualTo(((string)null, (string)null, 2)));
            Assert.That(nodes[Leaf].Name, Is.EqualTo(terrain ??= nodes[Leaf].Name));
            Assert.That(_store.LoadStructureRecord(RegionId), Is.Null);
        }
        // The land follows its edits while the structures stay out.
        Assert.That(await Update(output, baker, Large, Land(22)), Is.True);
        Assert.That(Published()[Leaf].Name, Is.Not.EqualTo(terrain));
        Assert.That(Published()[Leaf].MaxUp, Is.EqualTo(22).Within(0.1));
        // With the memory, or with less in it, it is baked.
        _total = Plenty;
        Assert.That(await Update(output, baker, Large), Is.True);
        Assert.That((Published()[Leaf].Structure != null, Published()[Parent].Structure != null, Published()[Leaf].Name), Is.EqualTo((true, true, terrain)));
        // A published tile that is damaged is not kept: the region gets its terrain again.
        File.WriteAllText(Path.Combine(_folder.FullName, "3d", Published()[Leaf].Structure), "damaged");
        Limit(6 << 20);
        Warnings();
        Assert.That(await Update(output, baker, Large, Land(23)), Is.True);
        IsOneSkip(Warnings(), RegionId, _gate.Limit, "shows its terrain and water without them");
        Assert.That(Published()[Leaf].Structure, Is.Null);
    }

    [Test]
    public async Task ARegionThatMovedOntoAnothersPlaceDoesNotKeepTheOthersTile() {
        var output = Output(); var baker = Baker();
        await Update(output, baker, Small, region: OtherId);
        await Update(Output(), baker, Small, x: 4);
        output = Output();
        await Update(output, baker, Small, region: OtherId);
        Limit(6 << 20);
        Warnings();
        Assert.That(await Update(output, baker, Large), Is.True);
        IsOneSkip(Warnings(), RegionId, _gate.Limit, "shows its terrain and water without them");
        Assert.That(Published()[Leaf].Structure, Is.Null);
    }

    [Test]
    public async Task ARegionThatFitsOnceOthersFinishWaitsAndIsNotSkipped() {
        var output = Output();
        Limit(200 << 20);
        using var other = _gate.Open("another render");
        await other.ReserveAsync(190 << 20, CancellationToken.None);
        var update = Task.Run(() => Update(output, Baker(), Small));
        for (int i = 0; i < 1000 && _gate.State.Waiting == 0 && !update.IsCompleted; ++i) await Task.Delay(10);
        Assert.That((_gate.State.Waiting, update.IsCompleted), Is.EqualTo((1, false)));
        other.Dispose();
        Assert.That(await update.WaitAsync(TimeSpan.FromSeconds(60)), Is.True);
        Assert.That(Published()[Leaf].Structure, Is.Not.Null);
        Assert.That(Warnings(), Is.Empty);
        Assert.That(_gate.State, Is.EqualTo((0L, 0)));
        // Little free at the moment, because of other programs, is not a reason either: it runs alone.
        var tight = new MemoryGate(() => 1 << 20, warn: _warnings.Add, total: () => Plenty);
        var config = Fixtures.Config(".");
        config.MapTileInfo.DetailCellSize = "1";
        var baker = new RegionStructureBaker(new OBBRenderer(config, _cache), null, TimeSpan.FromMinutes(5)) { Memory = tight };
        Assert.That((await baker.BakeAsync(RegionId, 0, 0, Land(), Large, _ => false, CancellationToken.None)).Mesh, Is.Not.Null);
        Assert.That(Warnings().Single(), Does.Contain("runs while everything else waits"));
    }

    [Test]
    public async Task CancellationIsNeverTakenForASkip() {
        var output = Output(); var baker = Baker();
        await Update(output, baker, Small);
        var before = Published();
        Limit(6 << 20);
        // While it waits for memory, and in the middle of a bake that would have been skipped later.
        using (var other = _gate.Open("another render")) {
            await other.ReserveAsync(6 << 20, CancellationToken.None);
            using var cancel = new CancellationTokenSource();
            var update = Task.Run(() => Update(output, baker, Large, cancellationToken: cancel.Token, commit: false));
            for (int i = 0; i < 1000 && _gate.State.Waiting == 0 && !update.IsCompleted; ++i) await Task.Delay(10);
            Assert.That(_gate.State.Waiting, Is.EqualTo(1));
            cancel.Cancel();
            await Assert.CatchAsync<OperationCanceledException>(async () => await update.WaitAsync(TimeSpan.FromSeconds(60)));
        }
        using (var cancel = new CancellationTokenSource())
            await Assert.CatchAsync<OperationCanceledException>(() => Update(output, baker, Large, cancellationToken: cancel.Token, commit: false,
                measurement: new BakeMeasurement { Phase = (name, _) => { if (name.StartsWith("emit")) cancel.Cancel(); } }));
        Assert.That(Warnings(), Is.Empty);
        Assert.That(_gate.State, Is.EqualTo((0L, 0)));
        Assert.That(RegionStructureBaker.Slots.CurrentCount, Is.EqualTo(RegionStructureBaker.MaxConcurrentBakes));
        output.Commit(new HashSet<(int, int)> { (0, 0) }, true, false, null, CancellationToken.None);
        Assert.That(Published(), Is.EqualTo(before));
    }

    [Test]
    public async Task AutoHasItsOwnBudgetsAndNoLimitOfTheMachine() {
        _total = 1;
        var structure = await Baker("auto").BakeAsync(RegionId, 0, 0, Land(), Small, _ => false, CancellationToken.None);
        Assert.That(structure.Mesh, Is.Not.Null);
        Assert.That(Warnings(), Is.Empty);
    }

    [Test]
    public void TheLimitIsAShareOfWhatTheMachineHasNotOfWhatIsFree() {
        Assert.That(new MemoryGate(() => 10, total: () => 1000).Limit, Is.EqualTo(750));
        Assert.That(new MemoryGate(() => 10, total: () => 0).Limit, Is.EqualTo(long.MaxValue), "not known");
        Assert.That(new MemoryGate(() => 10).Limit, Is.EqualTo((long)(0.75 * MemoryGate.MeasureTotal())).And.GreaterThan(0));
        Assert.That(MemoryGate.MeasureTotal(), Is.GreaterThanOrEqualTo(MemoryGate.MeasureAvailable()));
    }
}
