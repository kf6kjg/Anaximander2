using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using Anaximander.ViewerTerrain;
using Chattel.Stratus;
using NUnit.Framework;
using SkiaSharp;

namespace UnitTests.Rendering;

/// <summary>Terrain detail chains (ADR 0065): the 64-per-axis cap for the terrain slots only, the cache's flight rules, and processed kind 5.</summary>
[TestFixture, Category("Rendering")]
public class TerrainDetailCacheTests {
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private static StratusAsset Picture() => TextureDecodeTests.Asset("textures/hidden-picture.jp2"); // 64 x 64

    private static StratusAsset Jpeg(int size, int seed) {
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var random = new Random(seed);
        for (int y = 0; y < size; ++y) for (int x = 0; x < size; ++x) bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)(x * 255 / size), (byte)(y * 255 / size), 255));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return new StratusAsset { Id = Guid.NewGuid(), Type = 19, Data = data.ToArray() };
    }

    [Test]
    public async Task ATerrainSlotKeepsMipsTo64WhilePrimTexturesKeep32() {
        var asset = Jpeg(512, 3); int reads = 0, writes = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); }, persist: _ => Interlocked.Increment(ref writes));
        var detail = await cache.GetTerrainDetailAsync(asset.Id, Color.Red);
        Assert.That(detail.Levels.Select(l => l.Width), Is.EqualTo(new[] { 1, 2, 4, 8, 16, 32, 64 }));
        var summary = await cache.GetAsync(asset.Id);
        Assert.That(summary.Levels.Select(l => l.Width), Is.EqualTo(new[] { 1, 2, 4, 8, 16, 32 }), "prim textures are unchanged (ADR 0027)");
        // The shared levels are the same area averages; the 32 level is the 64 level reduced, so it matches the summary's 32 level to rounding.
        Assert.That(detail.Levels[5].Pixels.Zip(summary.Levels[5].Pixels, (a, b) => Math.Abs(a - b)).Max(), Is.LessThanOrEqualTo(1));
        Assert.That(new[] { detail.AverageColor.R - summary.AverageColor.R, detail.AverageColor.G - summary.AverageColor.G, detail.AverageColor.B - summary.AverageColor.B },
            Is.All.InRange(-1, 1), "the same mean to rounding");
        Assert.That(await cache.GetTerrainDetailAsync(asset.Id, Color.Red), Is.SameAs(detail), "remembered");
        Assert.That((reads, writes), Is.EqualTo((2, 2)), "one read for each kind; the detail hit reads nothing");
        Assert.That((cache.CachedDetailCount, cache.CachedCount), Is.EqualTo((1, 1)));
        Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(4));
    }

    [Test]
    public async Task AMissIsTheFallbackColourAndIsNeverRemembered() {
        int reads = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult<StratusAsset>(null); });
        var id = Guid.NewGuid();
        var first = await cache.GetTerrainDetailAsync(id, Color.FromArgb(165, 137, 118));
        Assert.That(first.Levels, Has.Length.EqualTo(1));
        Assert.That(first.AverageColor, Is.EqualTo(Color.FromArgb(165, 137, 118)));
        await cache.GetTerrainDetailAsync(id, Color.Blue);
        Assert.That((reads, cache.CachedDetailCount), Is.EqualTo((2, 0)));
        Assert.That((await cache.GetTerrainDetailAsync(Guid.Empty, Color.Green)).AverageColor, Is.EqualTo(Color.Green));
        Assert.That(reads, Is.EqualTo(2), "an empty id reads nothing");
    }

    [Test]
    public async Task ACorruptTextureThrowsAndIsRetried() {
        var asset = Picture(); int reads = 0;
        await using var cache = new TextureCache((_, _) => Task.FromResult(++reads == 1 ? new StratusAsset { Id = asset.Id, Type = 0, Data = [1, 2, 3] } : asset));
        await Assert.ThrowsAsync<TextureDecodeException>(async () => await cache.GetTerrainDetailAsync(asset.Id, Color.Red));
        Assert.That(cache.CachedDetailCount, Is.Zero);
        Assert.That((await cache.GetTerrainDetailAsync(asset.Id, Color.Red)).Levels[^1].Width, Is.EqualTo(64));
        Assert.That(reads, Is.EqualTo(2));
    }

    [Test]
    public async Task OverlappingCallersShareOneReadAndOnlyALiveWaiterPersists() {
        var asset = Picture(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, writes = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); started.TrySetResult(); return completion.Task; },
            persist: _ => Interlocked.Increment(ref writes));
        using var cancelled = new CancellationTokenSource();
        var first = cache.GetTerrainDetailAsync(asset.Id, Color.Red, cancelled.Token);
        await started.Task.WaitAsync(Wait);
        var others = Enumerable.Range(0, 8).Select(_ => cache.GetTerrainDetailAsync(asset.Id, Color.Red)).ToArray();
        Assert.That(cache.PendingDetailCount, Is.EqualTo(1));
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await first);
        completion.SetResult(asset);
        var details = await Task.WhenAll(others);
        Assert.That(details.All(d => ReferenceEquals(d, details[0])), Is.True);
        Assert.That((reads, writes), Is.EqualTo((1, 1)));

        // Every waiter leaves before the read returns: the flight is abandoned, nothing is persisted or remembered.
        var other = Picture(); var gate = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously); int writes2 = 0;
        await using var cache2 = new TextureCache((_, _) => gate.Task, persist: _ => Interlocked.Increment(ref writes2));
        using var a = new CancellationTokenSource(); using var b = new CancellationTokenSource();
        var x = cache2.GetTerrainDetailAsync(other.Id, Color.Red, a.Token); var y = cache2.GetTerrainDetailAsync(other.Id, Color.Red, b.Token);
        a.Cancel(); b.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await x); await Assert.CatchAsync<OperationCanceledException>(async () => await y);
        gate.SetResult(other); await cache2.DrainDetailsAsync().WaitAsync(Wait);
        Assert.That((writes2, cache2.CachedDetailCount, cache2.PendingDetailCount), Is.EqualTo((0, 0, 0)));
    }

    [Test]
    public async Task DisposalDrainsAFlightInProgress() {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cache = new TextureCache(async (_, ct) => { started.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return null; });
        var pending = cache.GetTerrainDetailAsync(Guid.NewGuid(), Color.Red);
        await started.Task.WaitAsync(Wait);
        await cache.DisposeAsync().AsTask().WaitAsync(Wait);
        Assert.That(cache.PendingDetailCount, Is.Zero);
        await Assert.CatchAsync<Exception>(async () => await pending);
    }

    // ---- Codec and store -------------------------------------------------------------------------------------------------------------

    [Test]
    public void TheDetailCodecRoundTripsAndIsBounded() {
        var texture = TerrainDetail.FromAsset(Picture(), CancellationToken.None);
        var bytes = TextureSummaryCodec.EncodeDetail(texture);
        Assert.That(bytes.Length, Is.EqualTo(TextureSummaryCodec.MaximumDetailBytes), "a 64 x 64 chain is the largest payload");
        var decoded = TextureSummaryCodec.DecodeDetail(bytes);
        Assert.That(decoded.Levels.Select(l => l.Pixels.ToArray()), Is.EqualTo(texture.Levels.Select(l => l.Pixels.ToArray())));
        Assert.That(decoded.OpaqueShare, Is.EqualTo(texture.OpaqueShare));
        // Kinds do not cross: the colour summary codec refuses a detail payload and a 64 level, and the other way round.
        Assert.Throws<InvalidDataException>(() => TextureSummaryCodec.Decode(bytes));
        Assert.Throws<InvalidDataException>(() => TextureSummaryCodec.Encode(texture));
        Assert.Throws<InvalidDataException>(() => TextureSummaryCodec.DecodeDetail(TextureSummaryCodec.Encode(Texture.FromAsset(Picture()))));
        // A forged extent above 64 or a broken chain is refused.
        var forged = (byte[])bytes.Clone(); forged[13 + (2 + 4) + (2 + 16) + (2 + 64) + (2 + 256) + (2 + 1024) + (2 + 4096)] = 128; // the 64 level's width
        Assert.Throws<InvalidDataException>(() => TextureSummaryCodec.DecodeDetail(forged));
        var chain = (byte[])bytes.Clone(); chain[13 + 2 + 4] = 4; // the 2 x 2 level claims 4 x 2
        Assert.Throws<InvalidDataException>(() => TextureSummaryCodec.DecodeDetail(chain));
    }

    [Test]
    public async Task ARegionFileServesStoredChainsAndAnInvalidOneRecomputesEverything() {
        var folder = Directory.CreateTempSubdirectory("anax-terrain-detail-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            var asset = Picture(); var region = Guid.NewGuid(); int reads = 0;
            await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); });
            Texture first;
            using (var scope = cache.BeginRegion(store, region)) {
                first = await cache.GetTerrainDetailAsync(asset.Id, Color.Red);
                scope.Commit();
            }
            var stored = store.Load(region, TextureCache.ProcessorVersion);
            Assert.That(stored.Keys.Select(k => (k.Kind, k.Id)), Is.EqualTo(new[] { (ProcessedKinds.TerrainDetail, asset.Id) }));
            Assert.That(stored.Values.Single(), Is.EqualTo(TextureSummaryCodec.EncodeDetail(first)));

            // A fresh cache serves it from the file without a read.
            await using var fresh = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); });
            using (var scope = fresh.BeginRegion(store, region)) {
                var served = await fresh.GetTerrainDetailAsync(asset.Id, Color.Red);
                Assert.That(served.Levels.Select(l => l.Pixels.ToArray()), Is.EqualTo(first.Levels.Select(l => l.Pixels.ToArray())));
                Assert.That(reads, Is.EqualTo(1));
                scope.Commit();
            }
            Assert.That(store.Load(region, TextureCache.ProcessorVersion).Values.Single(), Is.EqualTo(TextureSummaryCodec.EncodeDetail(first)), "retained when served");

            // An invalid chain discards the whole file: the render recomputes, it never fails.
            var bad = TextureSummaryCodec.EncodeDetail(first); bad[12] = 9;
            store.Commit(region, TextureCache.ProcessorVersion, new Dictionary<ProcessedAssetKey, byte[]> { [new(ProcessedKinds.TerrainDetail, asset.Id)] = bad });
            await using var third = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); });
            using (third.BeginRegion(store, region)) Assert.That((await third.GetTerrainDetailAsync(asset.Id, Color.Red)).Levels[^1].Width, Is.EqualTo(64));
            Assert.That(reads, Is.EqualTo(2));
        }
        finally { folder.Delete(true); }
    }
}
