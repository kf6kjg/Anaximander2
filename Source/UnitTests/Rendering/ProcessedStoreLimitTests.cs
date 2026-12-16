using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering"), NonParallelizable] // captures log4net output on the shared repository
[TestFixture, Category("Rendering")]
public class ProcessedStoreLimitTests {
    private sealed class TempStore : IDisposable {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("anax-store-limits-");
        internal readonly ProcessedRegionStore Store;
        internal TempStore() { Store = ProcessedRegionStore.TryOpen(_folder.FullName, _ => { }); }
        internal string Path(Guid region) => System.IO.Path.Combine(_folder.FullName, region.ToString("D") + ".region");
        internal IReadOnlyDictionary<ProcessedAssetKey, byte[]> Entries(Guid region) => Store.Load(region, TextureCache.ProcessorVersion);
        public void Dispose() { Store.Dispose(); _folder.Delete(true); }
    }

    // Same capture technique as MeshRenderTests.CaptureWarnings: the production assembly's repository, raised to Warn for the scope.
    private sealed class LogCapture : IDisposable {
        private readonly log4net.Repository.Hierarchy.Hierarchy _repository = (log4net.Repository.Hierarchy.Hierarchy)log4net.LogManager.GetRepository(typeof(TextureCache).Assembly);
        private readonly log4net.Repository.Hierarchy.Logger _logger = (log4net.Repository.Hierarchy.Logger)log4net.LogManager.GetLogger(typeof(TextureCache).Assembly, typeof(TextureCache)).Logger;
        private readonly log4net.Appender.MemoryAppender _appender = new();
        private readonly log4net.Core.Level _level, _rootLevel; private readonly bool _configured;
        internal LogCapture() {
            _level = _logger.Level; _rootLevel = _repository.Root.Level; _configured = _repository.Configured;
            _logger.Level = log4net.Core.Level.Warn;
            _appender.ActivateOptions(); _repository.Root.AddAppender(_appender); _repository.Root.Level = log4net.Core.Level.Warn;
            _repository.Configured = true; _repository.RaiseConfigurationChanged(EventArgs.Empty);
        }
        internal IEnumerable<string> Warnings => _appender.GetEvents().Select(e => e.RenderedMessage);
        public void Dispose() { _repository.Root.RemoveAppender(_appender); _repository.Root.Level = _rootLevel; _logger.Level = _level; _repository.Configured = _configured; }
    }

    private static Guid Id(int i) => new(i + 1, 0, 0, new byte[8]);
    private static AssetGeometryCache.Key MeshKey(Guid id, int detail) => new(new SculptReference(id, AssetGeometryCache.MeshType, false, false), detail);
    private static TextureCache NoUpstream() => new((_, _) => throw new IOException("unused"));

    private static MaskVariant Tiny(byte threshold = 1) => MaskVariantBuilder.Build(1, 1, [1, 2, 3, 255], threshold);

    // ---- F2: an encode failure drops that group whole and never fails the commit ----------------------------------------------------

    [Test]
    public async Task AnInvalidGroupValueIsDroppedWholeWithAWarningAndTheCommitStillWritesEverythingElse() {
        using var temp = new TempStore(); using var log = new LogCapture(); var region = Guid.NewGuid();
        await using var cache = NoUpstream();
        var good = MaskVariantBuilder.Build(4, 4, MaskVariantTests.Decode("textures/alpha-mask.jp2").Rgba, 128);
        var brokenChain = good with { Levels = good.Levels.RemoveAt(0) };                                                 // InvalidDataException from the chain check
        var rgbUnderZero = new MaskVariant(1, ImmutableArray.Create(new TextureMip(1, 1, ImmutableArray.Create<byte>(9, 9, 9, 0)))); // InvalidDataException from the mask rule
        var live = GeometryGroupCodecTests.Mesh(3, "high-only.llmesh");
        var outside = new GeometryMesh(ImmutableArray.CreateRange(live.Vertices.Select(v => v with { Position = v.Position * 3f })), live.Triangles); // ArgumentException
        var sculptOutside = GeometryGroupCodecTests.Sculpt(8);
        sculptOutside = new GeometryMesh(ImmutableArray.CreateRange(sculptOutside.Vertices.Select(v => v with { UV = new Vector2(7, 7) })), sculptOutside.Triangles);
        Guid goodMask = Id(1), badChain = Id(2), badRgb = Id(3), goodMesh = Id(4), badMesh = Id(5), badSculpt = Id(6);
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            scope.UseMask(badChain, brokenChain); scope.UseMask(goodMask, good); scope.UseMask(badRgb, rgbUnderZero);
            scope.Use(MeshKey(goodMesh, 3), live); scope.Use(MeshKey(badMesh, 3), outside);
            scope.Use(new AssetGeometryCache.Key(new SculptReference(badSculpt, 3, false, true), 8), sculptOutside);
            Assert.DoesNotThrow(() => scope.Commit(), "no group can make Commit throw");
        }
        var entries = temp.Entries(region);
        Assert.That(entries.Keys.Select(k => (k.Kind, k.Id)).OrderBy(k => k.Kind).ThenBy(k => k.Id),
            Is.EqualTo(new[] { (ProcessedKinds.MeshGroup, goodMesh), (ProcessedKinds.MaskGroup, goodMask) }.OrderBy(k => k.Item1).ThenBy(k => k.Item2)));
        var warnings = log.Warnings.ToList();
        foreach (var bad in new[] { badChain, badRgb, badMesh, badSculpt }) Assert.That(warnings.Any(w => w.Contains(bad.ToString())), Is.True, "a warning names " + bad);
    }

    // ---- F4: one sort, one pass; boundaries; order; colors never dropped ---------------------------------------------------------------

    [Test]
    public async Task TheEntryCountLimitIs65536ExactlyAndExcessGroupsAreDroppedInASinglePass() {
        await using var cache = NoUpstream();
        var tiny = Tiny();
        foreach (var (count, expectedKept) in new[] { (65_536, 65_536), (65_537, 65_536) }) {
            using var temp = new TempStore(); var region = Guid.NewGuid();
            using (var scope = cache.BeginRegion(temp.Store, region)) {
                for (int i = 0; i < count; ++i) scope.UseMask(Id(i), tiny);
                scope.Commit();
            }
            var entries = temp.Entries(region);
            Assert.That(entries.Count, Is.EqualTo(expectedKept), "count " + count);
            if (count == 65_537) Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.MaskGroup, Id(0))), Is.False, "equal sizes: the lowest id is dropped first");
            else Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.MaskGroup, Id(0))), Is.True, "at the limit nothing is dropped");
        }
        // Far over the limit: the old per-removal O(n) recount would take minutes here; one pass takes well under a second.
        using var big = new TempStore(); var bigRegion = Guid.NewGuid();
        using (var scope = cache.BeginRegion(big.Store, bigRegion)) {
            for (int i = 0; i < 140_000; ++i) scope.UseMask(Id(i), tiny);
            var watch = Stopwatch.StartNew();
            scope.Commit();
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(30)), "commit of 140,000 groups");
        }
        Assert.That(big.Entries(bigRegion), Has.Count.EqualTo(65_536));
    }

    [Test]
    public async Task GroupsAreDroppedLargestFirstThenByKindAndIdAndColorSummariesAreNeverDropped() {
        using var temp = new TempStore(); var region = Guid.NewGuid();
        await using var cache = NoUpstream();
        var small = Tiny(); var rgba = new byte[16 * 4]; new Random(3).NextBytes(rgba); for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        var large = MaskVariantBuilder.Build(4, 4, rgba, 128);
        var color = Texture.FromRgba(1, 1, [1, 2, 3, 255]);
        const int colors = 65_000, larges = 1_000, smalls = 1_500;
        var sizes = new Dictionary<Guid, int>();
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            for (int i = 0; i < colors; ++i) scope.Use(Id(1_000_000 + i), color);
            for (int i = 0; i < larges + smalls; ++i) {
                var variant = i % 5 < 2 ? large : small; // interleave so id order and size order differ
                scope.UseMask(Id(i), variant); sizes[Id(i)] = MaskVariantCodec.Encode([variant]).Length;
            }
            scope.Commit();
        }
        var entries = temp.Entries(region);
        Assert.That(entries.Count, Is.EqualTo(65_536));
        Assert.That(entries.Keys.Count(k => k.Kind == ProcessedKinds.Color), Is.EqualTo(colors), "no color summary is ever dropped");
        int drop = colors + sizes.Count - 65_536;
        var expectedDropped = sizes.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Take(drop).Select(p => p.Key).ToHashSet();
        var actualDropped = sizes.Keys.Where(id => !entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.MaskGroup, id))).ToHashSet();
        Assert.That(actualDropped.SetEquals(expectedDropped), Is.True, "largest first, then ascending id");
        Assert.That(sizes.Values.Distinct().Count(), Is.EqualTo(2));
        Assert.That(actualDropped.Count(id => sizes[id] == sizes.Values.Max()), Is.EqualTo(Math.Min(drop, sizes.Values.Count(v => v == sizes.Values.Max()))), "every large group went before any small one");
    }

    // The four terrain detail chains (kind 5, ADR 0065) are exempt as colours are, although they are the largest entries.
    [Test]
    public async Task TerrainDetailChainsAreNeverDroppedForTheLimitsEvenWhenTheyAreTheLargestEntries() {
        using var temp = new TempStore(); var region = Guid.NewGuid();
        await using var cache = NoUpstream();
        var rgba = new byte[64 * 64 * 4]; new Random(5).NextBytes(rgba); for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        var detail = Anaximander.ViewerTerrain.TerrainDetail.FromRgba(64, 64, rgba);
        var tiny = Tiny();
        Assert.That(TextureSummaryCodec.EncodeDetail(detail).Length, Is.GreaterThan(MaskVariantCodec.Encode([tiny]).Length * 100), "the chains are the largest");
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            for (int i = 0; i < 4; ++i) scope.UseDetail(Id(1_000_000 + i), detail);
            for (int i = 0; i < 65_536; ++i) scope.UseMask(Id(i), tiny);
            scope.Commit();
        }
        var entries = temp.Entries(region);
        Assert.That(entries.Count, Is.EqualTo(65_536));
        Assert.That(entries.Keys.Count(k => k.Kind == ProcessedKinds.TerrainDetail), Is.EqualTo(4), "no terrain detail chain is dropped");
        Assert.That(Enumerable.Range(0, 4).All(i => !entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.MaskGroup, Id(i)))), Is.True,
            "four mask groups (equal sizes: the lowest ids) went instead");
    }

    [Test]
    public async Task TheRetainedValueCapStopsRegisteringBeyondItOnceWarnsAndNeverAffectsWhatWasRegistered() {
        using var temp = new TempStore(); using var log = new LogCapture(); var region = Guid.NewGuid();
        await using var cache = NoUpstream();
        var mesh = GeometryGroupCodecTests.Mesh(3, "high-only.llmesh");
        long one = 32L * mesh.Vertices.Length + 13L * mesh.Triangles.Length + 16;
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            Assert.That(scope.RetainedByteLimit, Is.EqualTo(128L * 1024 * 1024));
            scope.RetainedByteLimit = one * 2 + 10;
            for (int i = 0; i < 5; ++i) scope.Use(MeshKey(Id(i), 3), mesh);
            scope.Use(MeshKey(Id(0), 3), mesh); // already registered: not counted twice
            scope.Commit();
        }
        Assert.That(temp.Entries(region).Keys.Select(k => k.Id), Is.EqualTo(new[] { Id(0), Id(1) }), "the first two fit; the rest are used but not stored");
        Assert.That(log.Warnings.Count(w => w.Contains("retains more processed values")), Is.EqualTo(1), "reported once");
    }

    // ---- F7: geometry shared flights --------------------------------------------------------------------------------------------------------

    [TestCase("sculpt")]
    [TestCase("mesh")]
    public async Task ASharedGeometryFlightRegistersAndPersistsOnlyForTheSurvivingCaller(string kind) {
        using var temp = new TempStore(); var world = new World(); var regionA = Guid.NewGuid(); var regionB = Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int persisted = 0;
        await using var cache = new TextureCache(async (id, ct) => { await gate.Task.WaitAsync(ct); return world.Assets.Map[id]; }, persist: _ => Interlocked.Increment(ref persisted));
        var geometry = new AssetGeometryCache((id, ct) => cache.GetSculptMapAsync(id, ct), (id, d, ct) => cache.GetMeshAsync(id, d, ct), scope: () => cache.CurrentScope);
        var sculpt = new SculptReference(world.SculptMap.Id, 3, false, true);
        // Each call runs synchronously up to its flight registration, so both callers are waiting on ONE flight before anyone cancels.
        async Task<GeometryMesh> Caller(Guid region, CancellationToken ct) {
            using var scope = cache.BeginRegion(temp.Store, region);
            GeometryMesh result = null;
            try { result = kind == "sculpt" ? await geometry.GetSculptAsync(sculpt, 8, ct) : await geometry.GetMeshAsync(world.Mesh.Id, 3, ct); }
            catch (OperationCanceledException) { }
            scope.Commit();
            return result;
        }
        using var cancelA = new CancellationTokenSource();
        var a = Caller(regionA, cancelA.Token); var b = Caller(regionB, default);
        Assert.That(geometry.PendingCount, Is.EqualTo(1), "one shared geometry flight for both callers");
        cancelA.Cancel();
        Assert.That(await a, Is.Null);
        Assert.That(persisted, Is.Zero);
        gate.SetResult();
        Assert.That(await b, Is.Not.Null);
        await (kind == "sculpt" ? cache.DrainSculptsAsync() : cache.DrainMeshesAsync());
        Assert.That(persisted, Is.EqualTo(1), "only the surviving caller authorized raw persistence, once");
        byte expectedKind = kind == "sculpt" ? ProcessedKinds.SculptGroup : ProcessedKinds.MeshGroup;
        Assert.That(temp.Entries(regionA), Is.Empty, "the cancelled caller's render registered nothing");
        Assert.That(temp.Entries(regionB).Keys.Select(k => k.Kind), Is.EqualTo(new[] { expectedKind }));
        // The survivor's value was remembered by the shared memory cache.
        Assert.That(geometry.CachedCount, Is.EqualTo(1));
    }

    [TestCase("sculpt")]
    [TestCase("mesh")]
    public async Task WhenEveryCallerOfASharedGeometryFlightCancelsNothingIsRegisteredOrPersisted(string kind) {
        using var temp = new TempStore(); var world = new World(); var regionA = Guid.NewGuid(); var regionB = Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); int persisted = 0;
        await using var cache = new TextureCache(async (id, ct) => { await gate.Task.WaitAsync(CancellationToken.None); return world.Assets.Map[id]; }, persist: _ => Interlocked.Increment(ref persisted));
        var geometry = new AssetGeometryCache((id, ct) => cache.GetSculptMapAsync(id, ct), (id, d, ct) => cache.GetMeshAsync(id, d, ct), scope: () => cache.CurrentScope);
        var sculpt = new SculptReference(world.SculptMap.Id, 3, false, true);
        async Task Caller(Guid region, CancellationToken ct) {
            using var scope = cache.BeginRegion(temp.Store, region);
            try { _ = kind == "sculpt" ? await geometry.GetSculptAsync(sculpt, 8, ct) : await geometry.GetMeshAsync(world.Mesh.Id, 3, ct); }
            catch (OperationCanceledException) { }
            scope.Commit();
        }
        using var cancelA = new CancellationTokenSource(); using var cancelB = new CancellationTokenSource();
        var a = Caller(regionA, cancelA.Token); var b = Caller(regionB, cancelB.Token);
        cancelA.Cancel(); cancelB.Cancel(); await a; await b;
        gate.SetResult();
        await (kind == "sculpt" ? cache.DrainSculptsAsync() : cache.DrainMeshesAsync());
        Assert.That(persisted, Is.Zero, "no live waiter at the persistence boundary");
        Assert.That(temp.Entries(regionA), Is.Empty); Assert.That(temp.Entries(regionB), Is.Empty);
    }

    private sealed class World {
        internal readonly SculptRenderTests.Assets Assets = new();
        internal readonly StratusAsset SculptMap, Mesh;
        internal World() { SculptMap = Assets.Add("sculpts/plane-16.jp2"); Mesh = Assets.Add(MeshTestAssets.FixtureBytes("high-only.llmesh"), 49); }
    }
}
