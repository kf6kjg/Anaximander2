using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.Geometry;
using DataReader;
using Chattel.Stratus;
using LibreMetaverse;
using NUnit.Framework;
using SkiaSharp;
using UnitTests.Geometry;

namespace UnitTests.Rendering;

/// <summary>
/// Durable processed-store wiring for sculpt geometry, mesh geometry and alpha-mask variants (processor version 4): restart
/// reuse per kind through the production renderer, degradation of damaged/forged/old files, commit authority, variant
/// selection, retention across cache eviction, the group overflow rule and file determinism. Every version number comes from
/// <see cref="TextureCache.ProcessorVersion"/>.
/// </summary>
[TestFixture, Category("Rendering")]
public class ProcessedGeometryStoreTests {
    private const sbyte MeshAssetType = 49;
    private static readonly Guid Blank = Guid.Parse(Texture.BLANK_TEXTURE_ID);
    private static readonly SKColor Terrain = Texture.TERRAIN_TEXTURE_1_COLOR.ToSkia();

    [Flags] public enum Kinds { Color = 1, Sculpt = 2, Mesh = 4, Mask = 8, All = 15 }

    private static byte KindNumber(Kinds kind) => kind switch {
        Kinds.Color => ProcessedKinds.Color, Kinds.Sculpt => ProcessedKinds.SculptGroup,
        Kinds.Mesh => ProcessedKinds.MeshGroup, _ => ProcessedKinds.MaskGroup };

    private sealed class TempStore : IDisposable {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("anax-geometry-store-");
        internal readonly List<string> Warnings = new();
        internal readonly ProcessedRegionStore Store;
        internal TempStore() { Store = ProcessedRegionStore.TryOpen(_folder.FullName, Warnings.Add); }
        internal string Path(Guid region) => System.IO.Path.Combine(_folder.FullName, region.ToString("D") + ".region");
        internal HashSet<byte> KindsOf(Guid region) => Store.Load(region, TextureCache.ProcessorVersion).Keys.Select(k => k.Kind).ToHashSet();
        public void Dispose() { Store.Dispose(); _folder.Delete(true); }
    }

    private sealed class World {
        internal readonly SculptRenderTests.Assets Assets = new();
        internal readonly StratusAsset SculptMap, Mesh, MaskTexture, ColorTexture;
        internal World() {
            SculptMap = Assets.Add("sculpts/plane-16.jp2");
            Mesh = Assets.Add(MeshTestAssets.FixtureBytes("high-only.llmesh"), MeshAssetType);
            MaskTexture = Assets.Add("textures/alpha-mask.jp2");
            ColorTexture = Assets.Add("textures/asymmetric-repeat.jp2");
        }

        private static Primitive.TextureEntry Entry(Guid texture, Color4 color, Action<Primitive.TextureEntry> more = null) {
            var entry = new Primitive.TextureEntry(new UUID(texture)); entry.DefaultTexture.RGBA = color; more?.Invoke(entry); return entry;
        }

        internal Prim[] Prims(Kinds kinds) {
            var prims = new List<Prim>();
            if (kinds.HasFlag(Kinds.Color))
                prims.Add(ShapeRenderTests.Prim(PrimShape.Box, new Vector3(40, 40, 30), new Vector3(30, 30, 2), null, Entry(ColorTexture.Id, Color4.White)));
            if (kinds.HasFlag(Kinds.Mask)) {
                var entry = Entry(MaskTexture.Id, Color4.White, e => e.DefaultTexture.MaterialID = new UUID(MaterialBlobTests.Asymmetric));
                var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(200, 40, 30), new Vector3(30, 30, 2), null, entry);
                Fixtures.Set(prim, "Materials", MaterialBlobTests.Blob((MaterialBlobTests.Asymmetric, MaterialAlphaMode.Mask, 128)));
                prims.Add(prim);
            }
            if (kinds.HasFlag(Kinds.Sculpt)) {
                var prim = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(40, 200, 60), new Vector3(40, 40, 20), null, Entry(Blank, new Color4(1f, 0f, 0f, 1f)));
                Fixtures.Set(prim, "ExtraParams", SculptRenderTests.BuildExtraParams(SculptMap.Id, 3 | 0x40));
                prims.Add(prim);
            }
            if (kinds.HasFlag(Kinds.Mesh))
                prims.Add(MeshRenderTests.MeshPrim(Mesh.Id, 0, new Vector3(200, 200, 60), new Vector3(60, 60, 40),
                    entry: Entry(Blank, new Color4(0f, 1f, 0f, 1f), e => { e.CreateFace(1).RGBA = new Color4(1f, 0f, 0f, 1f); e.CreateFace(2).RGBA = new Color4(0f, 0f, 1f, 1f); })));
            return prims.ToArray();
        }
    }

    private static async Task<byte[]> Render(TextureCache cache, ProcessedRegionStore store, Guid region, Prim[] prims, bool commit = true, CancellationToken ct = default) {
        using var scope = cache.BeginRegion(store, region, ct);
        using var bitmap = new DirectBitmap(256, 256);
        await new OBBRenderer(Fixtures.Config("."), cache).RenderAsync(Fixtures.Terrain(), Vector2.Zero, prims, bitmap, ct);
        if (commit) scope.Commit(ct);
        return bitmap.Bitmap.Bytes;
    }

    private static int Drawn(byte[] pixels) {
        int count = 0; var terrain = (Terrain.Blue, Terrain.Green, Terrain.Red);
        for (int i = 0; i < pixels.Length; i += 4) if ((pixels[i], pixels[i + 1], pixels[i + 2]) != terrain) ++count;
        return count;
    }

    private static TextureCache Forbidden(out Func<int> reads) {
        int count = 0; reads = () => count;
        return new TextureCache((_, _) => { Interlocked.Increment(ref count); throw new IOException("the processed store must serve this"); });
    }

    // ---- Restart reuse per kind ----------------------------------------------------------------------------------------------------

    [TestCase(Kinds.Color)]
    [TestCase(Kinds.Sculpt)]
    [TestCase(Kinds.Mesh)]
    [TestCase(Kinds.Mask)]
    [TestCase(Kinds.All)]
    public async Task RestartReusesEveryKindWithIdenticalPixelsAndNoUpstreamRead(Kinds kinds) {
        using var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid(); var prims = world.Prims(kinds);
        byte[] first;
        await using (var cache = new TextureCache(world.Assets.Read)) first = await Render(cache, temp.Store, region, prims);
        Assert.That(Drawn(first), Is.GreaterThan(200), "the scene draws something for " + kinds);
        var expected = Enum.GetValues<Kinds>().Where(k => k != Kinds.All && kinds.HasFlag(k)).Select(KindNumber).ToHashSet();
        Assert.That(temp.KindsOf(region), Is.EqualTo(expected), "exactly the used kinds are stored");

        await using var restarted = Forbidden(out var reads);
        var second = await Render(restarted, temp.Store, region, prims);
        Assert.That(second, Is.EqualTo(first), "identical pixels");
        Assert.That(reads(), Is.Zero, "no asset read: every value came from the processed store");
        // A different region's scope has nothing stored and must reach upstream (and fail here).
        await using var other = Forbidden(out var otherReads);
        await Assert.ThrowsAsync<IOException>(async () => await Render(other, temp.Store, Guid.NewGuid(), prims, commit: false));
        Assert.That(otherReads(), Is.GreaterThan(0));
    }

    [Test]
    public async Task RestartReusesAPbrMaterialsStoredValuesAndItsBaseColourChainWithNoUpstreamRead() {
        // ADR 0083: kind 6 holds the material's checked values, never the document; its OPAQUE base colour chain is kind 5.
        using var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid();
        var material = PbrScene.Material(world.Assets, PbrScene.Json([0.9f, 0.6f, 0.2f, 1f], 1, 0.5f, baseTexture: world.ColorTexture.Id));
        var factors = PbrScene.Material(world.Assets, PbrScene.Json([0.3f, 0.6f, 0.25f, 1f], 0, 1));
        var prims = new[] { PbrScene.Panel(60, 60, material), PbrScene.Panel(160, 160, factors) };
        byte[] first;
        await using (var cache = new TextureCache(world.Assets.Read)) first = await Render(cache, temp.Store, region, prims);
        Assert.That(Drawn(first), Is.GreaterThan(400));
        Assert.That(temp.KindsOf(region), Is.EquivalentTo(new[] { ProcessedKinds.PbrMaterial, ProcessedKinds.TerrainDetail }));
        var stored = temp.Store.Load(region, TextureCache.ProcessorVersion).Where(p => p.Key.Kind == ProcessedKinds.PbrMaterial).ToList();
        Assert.That(stored.Select(p => p.Key.Id).ToHashSet(), Is.EquivalentTo(new[] { material, factors }));
        Assert.That(stored.All(p => p.Value.Length <= 100), Is.True, "about 100 bytes a material, never the document");
        await using var restarted = Forbidden(out var reads);
        Assert.That(await Render(restarted, temp.Store, region, prims), Is.EqualTo(first), "identical pixels");
        Assert.That(reads(), Is.Zero, "no asset read: the material values came from the processed store");
    }

    [Test]
    public async Task ASecondCommitFromStoredValuesAndAnIndependentFirstRenderAreByteIdentical() {
        using var a = new TempStore(); using var b = new TempStore(); var world = new World(); var region = Guid.NewGuid(); var prims = world.Prims(Kinds.All);
        await using (var cache = new TextureCache(world.Assets.Read)) await Render(cache, a.Store, region, prims);
        byte[] original = File.ReadAllBytes(a.Path(region));
        await using (var restarted = Forbidden(out _)) await Render(restarted, a.Store, region, prims);
        Assert.That(File.ReadAllBytes(a.Path(region)), Is.EqualTo(original), "re-encoding stored values changes nothing");
        // Same inputs in another store and in another prim order: the same bytes.
        await using (var cache = new TextureCache(world.Assets.Read)) await Render(cache, b.Store, region, prims.Reverse().ToArray());
        Assert.That(File.ReadAllBytes(b.Path(region)), Is.EqualTo(original), "deterministic regardless of draw order");
        Assert.That(TextureCache.ProcessorVersion, Is.GreaterThan(3), "the one bump that introduced kinds 2-4");
    }

    // ---- Damaged, forged and old files degrade to recompute ------------------------------------------------------------------------------

    private static async Task<(byte[] Pixels, int Reads)> RecomputedRender(TempStore temp, World world, Guid region, Prim[] prims) {
        int reads = 0;
        await using var cache = new TextureCache((id, ct) => { Interlocked.Increment(ref reads); return world.Assets.Read(id, ct); });
        var pixels = await Render(cache, temp.Store, region, prims);
        return (pixels, reads);
    }

    private static async Task<(TempStore Temp, World World, Guid Region, Prim[] Prims, byte[] Pixels)> Committed() {
        var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid(); var prims = world.Prims(Kinds.All);
        byte[] pixels;
        await using (var cache = new TextureCache(world.Assets.Read)) pixels = await Render(cache, temp.Store, region, prims);
        return (temp, world, region, prims, pixels);
    }

    [Test]
    public async Task AFlippedByteDiscardsTheFileAndTheRenderRecomputesEverythingIdentically() {
        var (temp, world, region, prims, pixels) = await Committed();
        using (temp) {
            var file = File.ReadAllBytes(temp.Path(region)); file[file.Length / 2] ^= 0x55; File.WriteAllBytes(temp.Path(region), file);
            var (again, reads) = await RecomputedRender(temp, world, region, prims);
            Assert.That(again, Is.EqualTo(pixels)); Assert.That(reads, Is.GreaterThan(0));
            Assert.That(temp.Warnings, Is.Not.Empty); Assert.That(temp.KindsOf(region), Has.Count.EqualTo(4), "the recomputed file replaced the damaged one");
        }
    }

    [Test]
    public async Task AVersionThreeFileAndAnyOlderOrNewerVersionAreIgnoredAndRecomputed() {
        var (temp, world, region, prims, pixels) = await Committed();
        using (temp) {
            var entries = temp.Store.Load(region, TextureCache.ProcessorVersion).ToDictionary(p => p.Key, p => p.Value);
            Assert.That(entries, Has.Count.GreaterThanOrEqualTo(4));
            foreach (int version in new[] { 3, TextureCache.ProcessorVersion - 1, TextureCache.ProcessorVersion + 1 }) {
                temp.Store.Commit(region, version, entries);
                Assert.That(temp.Store.Load(region, TextureCache.ProcessorVersion), Is.Empty, "version " + version);
                var (again, reads) = await RecomputedRender(temp, world, region, prims);
                Assert.That(again, Is.EqualTo(pixels), "version " + version); Assert.That(reads, Is.GreaterThan(0), "version " + version);
            }
        }
    }

    [TestCase("unknown kind")]
    [TestCase("sculpt group garbage")]
    [TestCase("mesh group garbage")]
    [TestCase("mask group garbage")]
    [TestCase("mask group forged coverage")]
    [TestCase("sculpt group inner payload")]
    [TestCase("mesh group trailing byte")]
    [TestCase("color summary garbage")]
    public async Task OneInvalidEntryDiscardsTheWholeLoadedFileSoNothingStaleIsUsedAndTheRenderRecomputes(string damage) {
        var (temp, world, region, prims, pixels) = await Committed();
        using (temp) {
            var entries = temp.Store.Load(region, TextureCache.ProcessorVersion).ToDictionary(p => p.Key, p => p.Value);
            ProcessedAssetKey Key(byte kind) => entries.Keys.First(k => k.Kind == kind);
            switch (damage) {
                case "unknown kind": entries[new ProcessedAssetKey(9, Guid.NewGuid())] = [1, 2, 3]; break;
                case "sculpt group garbage": entries[Key(ProcessedKinds.SculptGroup)] = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]; break;
                case "mesh group garbage": entries[Key(ProcessedKinds.MeshGroup)] = new byte[200]; break;
                case "mask group garbage": entries[Key(ProcessedKinds.MaskGroup)] = [.. "AXMK"u8.ToArray(), 1, 200]; break;
                case "mask group forged coverage": {
                    var key = Key(ProcessedKinds.MaskGroup); var bytes = (byte[])entries[key].Clone();
                    bytes[6 + 2 + 2 + 3] ^= 0x7f; entries[key] = bytes; break; // the 1x1 alpha no longer matches its finer levels
                }
                case "sculpt group inner payload": { var key = Key(ProcessedKinds.SculptGroup); var bytes = (byte[])entries[key].Clone(); bytes[6 + 7] ^= 0xff; entries[key] = bytes; break; }
                case "mesh group trailing byte": { var key = Key(ProcessedKinds.MeshGroup); entries[key] = [.. entries[key], 0]; break; }
                case "color summary garbage": entries[Key(ProcessedKinds.Color)] = new byte[40]; break;
            }
            temp.Store.Commit(region, TextureCache.ProcessorVersion, entries); // a valid file (right checksum) holding one bad entry
            Assert.That(temp.Store.Load(region, TextureCache.ProcessorVersion), Is.Not.Empty, "the store accepts the framing; the scope must reject the entry");
            var (again, reads) = await RecomputedRender(temp, world, region, prims);
            Assert.That(again, Is.EqualTo(pixels), damage);
            // Whole file discarded: every asset family was read again, not just the damaged one.
            Assert.That(reads, Is.GreaterThanOrEqualTo(4), damage + ": colors, sculpt map, mesh and mask texture are all recomputed");
            Assert.That(temp.KindsOf(region), Has.Count.EqualTo(4)); // rewritten valid
            await using var restarted = Forbidden(out var r2);
            Assert.That(await Render(restarted, temp.Store, region, prims, commit: false), Is.EqualTo(pixels)); Assert.That(r2(), Is.Zero);
        }
    }

    // ---- Authority ---------------------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task FailedAndCancelledRendersCommitNothingAndKeepThePreviousFile() {
        var (temp, world, region, prims, _) = await Committed();
        using (temp) {
            byte[] good = File.ReadAllBytes(temp.Path(region));
            // A failing upstream for a never stored sculpt: the render throws, nothing is committed.
            var other = world.Prims(Kinds.Sculpt); Fixtures.Set(other[0], "ExtraParams", SculptRenderTests.BuildExtraParams(Guid.NewGuid(), 3 | 0x40));
            await using (var failing = new TextureCache((_, _) => throw new IOException("down")))
                await Assert.ThrowsAsync<IOException>(async () => await Render(failing, temp.Store, region, other));
            Assert.That(File.ReadAllBytes(temp.Path(region)), Is.EqualTo(good));
            // A cancelled render cannot commit.
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await using (var cache = new TextureCache(world.Assets.Read)) {
                using var scope = cache.BeginRegion(temp.Store, region);
                Assert.Throws<OperationCanceledException>(() => scope.Commit(cancelled.Token));
            }
            Assert.That(File.ReadAllBytes(temp.Path(region)), Is.EqualTo(good));
            // A render without Commit (a scope that was only disposed) leaves the file alone.
            await using (var cache = new TextureCache(world.Assets.Read)) await Render(cache, temp.Store, region, world.Prims(Kinds.Sculpt), commit: false);
            Assert.That(File.ReadAllBytes(temp.Path(region)), Is.EqualTo(good));
        }
    }

    [Test]
    public async Task ALateReadAndACancelledCallerRegisterNothingForTheirScopeWhileASurvivingCallerOfAnotherScopeDoes() {
        using var temp = new TempStore(); var world = new World(); var regionA = Guid.NewGuid(); var regionB = Guid.NewGuid();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cache = new TextureCache(async (id, ct) => { entered.TrySetResult(); await gate.Task.WaitAsync(ct); return world.MaskTexture; });
        using var cancelA = new CancellationTokenSource();
        var a = Task.Run(async () => {
            using var scope = cache.BeginRegion(temp.Store, regionA);
            try { await cache.GetMaskAsync(world.MaskTexture.Id, 128, cancelA.Token); } catch (OperationCanceledException) { }
            scope.Commit();
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var b = Task.Run(async () => {
            using var scope = cache.BeginRegion(temp.Store, regionB);
            await cache.GetMaskAsync(world.MaskTexture.Id, 128);
            scope.Commit();
        });
        cancelA.Cancel(); await a;
        gate.SetResult(); await b;
        Assert.That(temp.KindsOf(regionA), Is.Empty, "the cancelled caller's render did not use the late result");
        Assert.That(temp.KindsOf(regionB), Is.EqualTo(new HashSet<byte> { ProcessedKinds.MaskGroup }));
    }

    [Test]
    public async Task MissesDecodeFailuresAndOmissionsNeverBecomeDurable() {
        using var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid();
        var corruptMap = world.Assets.Add([1, 2, 3, 4], 0); var corruptMask = world.Assets.Add([5, 6, 7], 0);
        var badMesh = world.Assets.Add(MeshTestAssets.FixtureBytes("invalid-index.llmesh"), MeshAssetType);
        Prim Sculpt(Guid asset) { var p = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(40, 200, 60), new Vector3(40, 40, 20), null, TextureEntryFor(Blank)); Fixtures.Set(p, "ExtraParams", SculptRenderTests.BuildExtraParams(asset, 3 | 0x40)); return p; }
        Prim Mask(Guid texture) {
            var entry = TextureEntryFor(texture, e => e.DefaultTexture.MaterialID = new UUID(MaterialBlobTests.Asymmetric));
            var p = ShapeRenderTests.Prim(PrimShape.Box, new Vector3(200, 40, 30), new Vector3(30, 30, 2), null, entry);
            Fixtures.Set(p, "Materials", MaterialBlobTests.Blob((MaterialBlobTests.Asymmetric, MaterialAlphaMode.Mask, 128))); return p;
        }
        var prims = new[] { Sculpt(Guid.NewGuid()), Sculpt(corruptMap.Id), Mask(Guid.NewGuid()), Mask(corruptMask.Id),
            MeshRenderTests.MeshPrim(badMesh.Id, 0, new Vector3(200, 200, 60), new Vector3(60, 60, 40)),
            MeshRenderTests.MeshPrim(Guid.NewGuid(), 0, new Vector3(100, 100, 60), new Vector3(60, 60, 40)) };
        await using (var cache = new TextureCache(world.Assets.Read)) {
            var pixels = await Render(cache, temp.Store, region, prims);
            Assert.That(Drawn(pixels), Is.Zero, "every one of these is omitted");
        }
        Assert.That(temp.KindsOf(region), Is.Empty, "no miss, failure or omission is stored as success");
    }

    private static Primitive.TextureEntry TextureEntryFor(Guid texture, Action<Primitive.TextureEntry> more = null) {
        var entry = new Primitive.TextureEntry(new UUID(texture)); entry.DefaultTexture.RGBA = Color4.White; more?.Invoke(entry); return entry;
    }

    // ---- Variant selection, retention and per-instance modifiers ---------------------------------------------------------------------

    private static GeometryMesh SculptMeshFor(SculptReference reference, int sides) =>
        SculptMesher.Build(reference, BoundedTextureDecoder.Decode(TextureDecodeTests.Asset("sculpts/plane-16.jp2")), sides, CancellationToken.None);

    [Test]
    public async Task OnlyTheRequestedSculptVariantIsServedAnAbsentOneIsAMissAndOnlyUsedVariantsAreRewritten() {
        using var temp = new TempStore(); var region = Guid.NewGuid(); var asset = Guid.NewGuid(); var reference = new SculptReference(asset, 3, false, true);
        int mapLoads = 0;
        Task<DecodedTexture> LoadMap(Guid _, CancellationToken __) { Interlocked.Increment(ref mapLoads); return Task.FromResult(BoundedTextureDecoder.Decode(TextureDecodeTests.Asset("sculpts/plane-16.jp2"))); }
        await using var cache = new TextureCache((_, _) => throw new IOException("unused"));
        var geometry = new AssetGeometryCache(LoadMap, null, scope: () => cache.CurrentScope);
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            Assert.That(await geometry.GetSculptAsync(reference, 4, default), Is.Not.Null); Assert.That(await geometry.GetSculptAsync(reference, 16, default), Is.Not.Null);
            scope.Commit();
        }
        Assert.That(mapLoads, Is.EqualTo(2));
        var restartedGeometry = new AssetGeometryCache(LoadMap, null, scope: () => cache.CurrentScope);
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            var four = await restartedGeometry.GetSculptAsync(reference, 4, default);
            Assert.That(mapLoads, Is.EqualTo(2), "stored variant: no map load");
            AssertSameMesh(SculptMeshFor(reference, 4), four);
            await restartedGeometry.GetSculptAsync(reference, 8, default);
            Assert.That(mapLoads, Is.EqualTo(3), "sides 8 was never stored: a miss, not an omission");
            await restartedGeometry.GetSculptAsync(reference, 4, default); Assert.That(mapLoads, Is.EqualTo(3));
            scope.Commit();
        }
        var group = SculptGeometryGroupCodec.Decode(temp.Store.Load(region, TextureCache.ProcessorVersion)[new ProcessedAssetKey(ProcessedKinds.SculptGroup, asset)]);
        Assert.That(group.Select(g => g.Key.Sides), Is.EqualTo(new[] { 4, 8 }), "exactly the variants this render used: 16 was not requested, so it is not carried over");
    }

    private static void AssertSameMesh(GeometryMesh expected, GeometryMesh actual) => GeometryGroupCodecTests.AssertSame(expected, actual);

    [Test]
    public async Task EvictionFromTheMemoryCachesCannotLoseAVariantTheRenderUsed() {
        using var temp = new TempStore(); var region = Guid.NewGuid();
        var world = new World(); var other = world.Assets.Add(MeshTestAssets.FixtureBytes("high-ring-low-solid.llmesh"), MeshAssetType);
        await using var cache = new TextureCache(world.Assets.Read) { MaskCapacity = 1 };
        var geometry = new AssetGeometryCache((_, _) => Task.FromResult<DecodedTexture>(null), (id, d, ct) => cache.GetMeshAsync(id, d, ct), capacity: 1, scope: () => cache.CurrentScope);
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            await geometry.GetMeshAsync(world.Mesh.Id, 3); await geometry.GetMeshAsync(other.Id, 3); await geometry.GetMeshAsync(world.Mesh.Id, 0);
            Assert.That(geometry.CachedCount, Is.EqualTo(1), "the LRU held only the last");
            await cache.GetMaskAsync(world.MaskTexture.Id, 100); await cache.GetMaskAsync(world.MaskTexture.Id, 200); await cache.GetMaskAsync(world.MaskTexture.Id, 50);
            Assert.That(cache.CachedMaskCount, Is.EqualTo(1));
            scope.Commit();
        }
        var entries = temp.Store.Load(region, TextureCache.ProcessorVersion);
        Assert.That(MeshGeometryGroupCodec.Decode(entries[new ProcessedAssetKey(ProcessedKinds.MeshGroup, world.Mesh.Id)]).Select(v => v.Detail), Is.EqualTo(new[] { 0, 3 }));
        Assert.That(MeshGeometryGroupCodec.Decode(entries[new ProcessedAssetKey(ProcessedKinds.MeshGroup, other.Id)]).Select(v => v.Detail), Is.EqualTo(new[] { 3 }));
        Assert.That(MaskVariantCodec.Decode(entries[new ProcessedAssetKey(ProcessedKinds.MaskGroup, world.MaskTexture.Id)]).Select(v => v.Threshold), Is.EqualTo(new byte[] { 50, 100, 200 }));
    }

    [Test]
    public async Task OnlyTheRequestedMaskThresholdIsServedFromAGroupAndAnAbsentOneReadsUpstreamOnce() {
        using var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid();
        await using (var first = new TextureCache(world.Assets.Read)) {
            using var scope = first.BeginRegion(temp.Store, region);
            await first.GetMaskAsync(world.MaskTexture.Id, 100); await first.GetMaskAsync(world.MaskTexture.Id, 200); scope.Commit();
        }
        int reads = 0;
        await using var restarted = new TextureCache((id, ct) => { Interlocked.Increment(ref reads); return world.Assets.Read(id, ct); });
        using (var scope = restarted.BeginRegion(temp.Store, region)) {
            var stored = await restarted.GetMaskAsync(world.MaskTexture.Id, 100);
            Assert.That(reads, Is.Zero); Assert.That(stored.Threshold, Is.EqualTo(100));
            Assert.That(restarted.CachedMaskCount, Is.EqualTo(1), "a store hit seeds the memory LRU");
            var absent = await restarted.GetMaskAsync(world.MaskTexture.Id, 150);
            Assert.That(reads, Is.EqualTo(1), "threshold 150 was not stored: a miss"); Assert.That(absent.Threshold, Is.EqualTo(150));
            scope.Commit();
        }
        Assert.That(MaskVariantCodec.Decode(temp.Store.Load(region, TextureCache.ProcessorVersion)[new ProcessedAssetKey(ProcessedKinds.MaskGroup, world.MaskTexture.Id)]).Select(v => v.Threshold),
            Is.EqualTo(new byte[] { 100, 150 }));
    }

    [Test]
    public async Task MeshMirrorAndInvertAreAppliedAfterLoadingAndNeverEnterTheStoredKey() {
        using var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid();
        Prim Instance(byte flags, Vector3 pos) => MeshRenderTests.MeshPrim(world.Mesh.Id, flags, pos, new Vector3(60, 60, 40),
            entry: TextureEntryFor(Blank, e => { e.DefaultTexture.RGBA = new Color4(0f, 1f, 0f, 1f); e.CreateFace(1).RGBA = new Color4(1f, 0f, 0f, 1f); e.CreateFace(2).RGBA = new Color4(0f, 0f, 1f, 1f); }));
        var prims = new[] { Instance(0, new Vector3(60, 128, 60)), Instance(0x80, new Vector3(128, 128, 60)), Instance(0x40, new Vector3(196, 128, 60)), Instance(0xC0, new Vector3(128, 200, 60)) };
        byte[] first;
        await using (var cache = new TextureCache(world.Assets.Read)) first = await Render(cache, temp.Store, region, prims);
        var entries = temp.Store.Load(region, TextureCache.ProcessorVersion);
        Assert.That(entries.Keys.Count(k => k.Kind == ProcessedKinds.MeshGroup), Is.EqualTo(1), "one group for the asset however many flag combinations used it");
        await using var restarted = Forbidden(out var reads);
        Assert.That(await Render(restarted, temp.Store, region, prims, commit: false), Is.EqualTo(first)); Assert.That(reads(), Is.Zero);
    }

    [Test]
    public async Task MemoryCacheHitsInALaterRegionAreRegisteredAsUsedSoThatRegionIsStoredToo() {
        using var temp = new TempStore(); var world = new World(); var regionA = Guid.NewGuid(); var regionB = Guid.NewGuid(); var sculpt = new SculptReference(world.SculptMap.Id, 3, false, true);
        await using var cache = new TextureCache(world.Assets.Read);
        var geometry = new AssetGeometryCache((id, ct) => cache.GetSculptMapAsync(id, ct), (id, d, ct) => cache.GetMeshAsync(id, d, ct), scope: () => cache.CurrentScope);
        async Task Use(Guid region) {
            using var scope = cache.BeginRegion(temp.Store, region);
            await geometry.GetSculptAsync(sculpt, 8, default); await geometry.GetMeshAsync(world.Mesh.Id, 3); await cache.GetMaskAsync(world.MaskTexture.Id, 128);
            scope.Commit();
        }
        await Use(regionA);
        int reads = world.Assets.Reads;
        await Use(regionB);
        Assert.That(world.Assets.Reads, Is.EqualTo(reads), "the second region was served entirely from the memory caches");
        Assert.That(temp.KindsOf(regionB), Is.EqualTo(new HashSet<byte> { ProcessedKinds.SculptGroup, ProcessedKinds.MeshGroup, ProcessedKinds.MaskGroup }));
        Assert.That(File.ReadAllBytes(temp.Path(regionB)).Length, Is.EqualTo(File.ReadAllBytes(temp.Path(regionA)).Length));
    }

    // ---- Overflow and limits -------------------------------------------------------------------------------------------------------------

    [Test]
    public async Task AMaskGroupBeyondSixteenVariantsIsDroppedWholeAndNeverWrittenPartialWhileOtherGroupsStay() {
        using var temp = new TempStore(); var world = new World(); var region = Guid.NewGuid();
        var second = world.Assets.Add("textures/fence-cutout.jp2");
        await using var cache = new TextureCache(world.Assets.Read);
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            for (int t = 1; t <= 17; ++t) await cache.GetMaskAsync(world.MaskTexture.Id, (byte)(t * 10));
            for (int t = 1; t <= 16; ++t) await cache.GetMaskAsync(second.Id, (byte)(t * 10));
            scope.Commit();
        }
        var entries = temp.Store.Load(region, TextureCache.ProcessorVersion);
        Assert.That(entries.Keys.Select(k => (k.Kind, k.Id)), Is.EqualTo(new[] { (ProcessedKinds.MaskGroup, second.Id) }), "the 17-variant group is dropped, the 16-variant one is kept");
        Assert.That(MaskVariantCodec.Decode(entries[new ProcessedAssetKey(ProcessedKinds.MaskGroup, second.Id)]), Has.Length.EqualTo(16));
        // Both still render from memory in this process: dropping affects only the next restart.
        Assert.That((await cache.GetMaskAsync(world.MaskTexture.Id, 170)).Threshold, Is.EqualTo(170));
    }

    private static GeometryMesh BigMesh(int vertices, int triangles) {
        var verts = Enumerable.Range(0, vertices).Select(i => new MeshVertex(new Vector3((i % 100) / 250f - .2f, (i / 100 % 100) / 250f - .2f, 0), Vector3.UnitZ, new Vector2(0, 0))).ToArray();
        var tris = Enumerable.Range(0, triangles).Select(i => new MeshTriangle(i % vertices, (i + 1) % vertices, (i + 2) % vertices, 0)).ToArray();
        return new GeometryMesh(System.Collections.Immutable.ImmutableArray.Create(verts), System.Collections.Immutable.ImmutableArray.Create(tris));
    }

    [Test]
    public void WhenTheFinishedEntriesWouldExceedTheStoresFileLimitWholeGroupsAreDroppedLargestFirstByIdAndTheCommitSurvives() {
        using var temp = new TempStore(); var region = Guid.NewGuid();
        var big = BigMesh(16000, 8000);
        int one = MeshGeometryGroupCodec.Encode([(3, big)]).Length;
        Assert.That(one, Is.GreaterThan(600_000).And.LessThan(1024 * 1024));
        int count = (RegionTable.MaxFileBytes / one) + 6;
        var ids = Enumerable.Range(0, count).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var cache = new TextureCache((_, _) => throw new IOException("unused"));
        using var scope = cache.BeginRegion(temp.Store, region);
        foreach (var id in ids) scope.Use(new AssetGeometryCache.Key(new SculptReference(id, AssetGeometryCache.MeshType, false, false), 3), big);
        // One color summary is never dropped by the geometry rule.
        var color = Texture.FromRgba(2, 2, new byte[16]); var colorId = Guid.NewGuid(); scope.Use(colorId, color);
        scope.Commit();
        long fileLength = new FileInfo(temp.Path(region)).Length;
        Assert.That(fileLength, Is.LessThanOrEqualTo(RegionTable.MaxFileBytes));
        var entries = temp.Store.Load(region, TextureCache.ProcessorVersion);
        Assert.That(entries.Count, Is.GreaterThan(1).And.LessThan(count + 1));
        Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.Color, colorId)), Is.True);
        var kept = entries.Keys.Where(k => k.Kind == ProcessedKinds.MeshGroup).Select(k => k.Id).ToHashSet();
        // Equal sizes tie-break by id ascending: the kept groups are exactly the highest ids.
        Assert.That(kept.SetEquals(ids.OrderByDescending(i => i).Take(kept.Count)), Is.True, "deterministic: the lowest ids went first");
        foreach (var key in entries.Keys.Where(k => k.Kind == ProcessedKinds.MeshGroup)) Assert.DoesNotThrow(() => MeshGeometryGroupCodec.Decode(entries[key]));
        Assert.That(kept.Count, Is.LessThan(count), "some groups were dropped");
        Assert.That(TextureCache.RegionScope.FileOverheadBytes + (long)entries.Count * TextureCache.RegionScope.IndexRowBytes + entries.Values.Sum(v => (long)v.Length), Is.EqualTo(fileLength),
            "the budget arithmetic equals the real file size");
    }

    [Test]
    public void ARegionWithManyDistinctPbrTexturesStillSavesAndDropsOnlyThePbrOnlyChains() {
        // Kind 5 holds a chain per distinct PBR texture (any number, up to about 22 KB each), so enough of them exceed the file limit. They are
        // droppable (the next render recomputes them); a terrain slot's chain, even one a PBR face also used, a colour and a material are never dropped.
        using var temp = new TempStore(); var region = Guid.NewGuid();
        var pixels = new byte[64 * 64 * 4];
        new Random(7).NextBytes(pixels);
        var chain = Texture.FromRgba(64, 64, pixels, default, 64, ignoreAlpha: true);
        int one = TextureSummaryCodec.EncodeDetail(chain).Length;
        int count = RegionTable.MaxFileBytes / one + 40;
        var ids = Enumerable.Range(0, count).Select(i => new Guid(i + 1, 0, 0, new byte[8])).ToArray();
        var terrainId = Guid.NewGuid(); var sharedId = Guid.NewGuid(); var colorId = Guid.NewGuid();
        var cache = new TextureCache((_, _) => throw new IOException("unused"));
        using (var scope = cache.BeginRegion(temp.Store, region)) {
            foreach (var id in ids) scope.UseDetail(id, chain, forPbr: true);
            scope.UseDetail(terrainId, chain);
            scope.UseDetail(sharedId, chain, forPbr: true); scope.UseDetail(sharedId, chain); // a PBR face and a terrain slot used it
            scope.Use(colorId, Texture.FromRgba(2, 2, new byte[16]));
            Assert.DoesNotThrow(() => scope.Commit(), "the commit survives");
        }
        long fileLength = new FileInfo(temp.Path(region)).Length;
        Assert.That(fileLength, Is.LessThanOrEqualTo(RegionTable.MaxFileBytes));
        var entries = temp.Store.Load(region, TextureCache.ProcessorVersion);
        Assert.That(entries, Is.Not.Null);
        Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.TerrainDetail, terrainId)), Is.True, "a terrain chain is kept");
        Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.TerrainDetail, sharedId)), Is.True, "a chain a terrain slot also used is kept");
        Assert.That(entries.ContainsKey(new ProcessedAssetKey(ProcessedKinds.Color, colorId)), Is.True);
        var kept = entries.Keys.Where(k => k.Kind == ProcessedKinds.TerrainDetail && ids.Contains(k.Id)).Select(k => k.Id).ToHashSet();
        Assert.That(kept.Count, Is.GreaterThan(1000).And.LessThan(count), "some PBR chains were dropped, most were kept");
        Assert.That(kept.SetEquals(ids.OrderByDescending(i => i).Take(kept.Count)), Is.True, "deterministic: equal sizes drop the lowest ids first");
        foreach (var id in kept.Take(5)) Assert.DoesNotThrow(() => TextureSummaryCodec.DecodeDetail(entries[new ProcessedAssetKey(ProcessedKinds.TerrainDetail, id)]));
    }

    [Test]
    public void TheBudgetConstantsMirrorTheRealRegionFileLayoutForAnyEntrySet() {
        using var memory = new MemoryStream(); var region = Guid.NewGuid();
        var entries = new Dictionary<ProcessedAssetKey, byte[]> {
            [new ProcessedAssetKey(1, Guid.NewGuid())] = new byte[100], [new ProcessedAssetKey(2, Guid.NewGuid())] = new byte[1], [new ProcessedAssetKey(4, Guid.NewGuid())] = [] };
        RegionTable.Write(memory, region, TextureCache.ProcessorVersion, entries, CancellationToken.None);
        Assert.That(memory.Length, Is.EqualTo(TextureCache.RegionScope.FileOverheadBytes + entries.Count * (long)TextureCache.RegionScope.IndexRowBytes + 101));
    }
}
