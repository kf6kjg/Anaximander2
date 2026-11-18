using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using InWorldz.Data.Assets.Stratus;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>Mask-variant loading through TextureCache: sharing, bounded LRU, failures, authority and shutdown.</summary>
[TestFixture, Category("Rendering")]
public class MaskCacheTests {
    private static StratusAsset Mask() => TextureDecodeTests.Asset("textures/alpha-mask.jp2");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Test]
    public async Task AVariantIsBuiltFromTheFullResolutionDecodeAndIsRememberedPerAssetAndThreshold() {
        var asset = Mask(); int reads = 0, writes = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); }, persist: _ => Interlocked.Increment(ref writes));
        var first = await cache.GetMaskAsync(asset.Id, 128);
        Assert.That(first.Threshold, Is.EqualTo(128));
        Assert.That(first.Coverage, Is.EqualTo(.5).Within(.5 / 255 + 1e-9));
        var decoded = BoundedTextureDecoder.Decode(asset);
        var direct = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, 128);
        Assert.That(first.Levels.Select(l => l.Pixels.ToArray()), Is.EqualTo(direct.Levels.Select(l => l.Pixels.ToArray())), "identical to a direct reduction of the original texels");
        Assert.That(await cache.GetMaskAsync(asset.Id, 128), Is.SameAs(first));
        Assert.That(reads, Is.EqualTo(1), "a memory hit performs no read, no decode, no persistence");
        Assert.That(writes, Is.EqualTo(1));
        // A different cutoff is a different variant: it decodes again, and the first is retained.
        var second = await cache.GetMaskAsync(asset.Id, 255);
        Assert.That(second.Coverage, Is.EqualTo(.25).Within(.5 / 255 + 1e-9));
        Assert.That(reads, Is.EqualTo(2)); Assert.That(cache.CachedMaskCount, Is.EqualTo(2));
        Assert.That(await cache.GetMaskAsync(asset.Id, 128), Is.SameAs(first));
        // A color request for the same asset is independent of mask variants.
        Assert.That(cache.CachedCount, Is.Zero);
        Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(4), "the shared decoder slot is released");
    }

    [Test]
    public async Task OverlappingCallersShareOneReadAndOneVariantDespiteOneCancellation() {
        var asset = Mask(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, writes = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); started.TrySetResult(); return completion.Task; },
            persist: _ => Interlocked.Increment(ref writes));
        using var cancelled = new CancellationTokenSource();
        var first = cache.GetMaskAsync(asset.Id, 128, cancelled.Token);
        await started.Task.WaitAsync(Wait);
        var others = Enumerable.Range(0, 16).Select(_ => cache.GetMaskAsync(asset.Id, 128)).ToArray();
        Assert.That(cache.PendingMaskCount, Is.EqualTo(1));
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await first);
        completion.SetResult(asset);
        var variants = await Task.WhenAll(others);
        Assert.That(variants.All(v => ReferenceEquals(v, variants[0])), Is.True);
        Assert.That(reads, Is.EqualTo(1));
        Assert.That(writes, Is.EqualTo(1), "a surviving caller authorizes the shared raw persistence");
        Assert.That(cache.PendingMaskCount, Is.Zero); Assert.That(cache.CachedMaskCount, Is.EqualTo(1));
    }

    [Test]
    public async Task WhenTheLastWaiterLeavesTheFlightIsCancelledNothingIsPersistedOrSeededAndANewCallerStartsAFreshRead() {
        var asset = Mask(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstReadToken = default; int reads = 0, writes = 0;
        await using var cache = new TextureCache(async (_, ct) => {
            if (Interlocked.Increment(ref reads) == 1) { firstReadToken = ct; started.TrySetResult(); await neverReleased.Task.WaitAsync(ct); }
            return asset;
        }, persist: _ => Interlocked.Increment(ref writes));
        using var cancelled = new CancellationTokenSource();
        var only = cache.GetMaskAsync(asset.Id, 128, cancelled.Token);
        await started.Task.WaitAsync(Wait);
        cancelled.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await only);
        Assert.That(firstReadToken.IsCancellationRequested, Is.True, "the last waiter leaving cancels the shared read");
        await cache.DrainMasksAsync().WaitAsync(Wait);
        Assert.That(cache.PendingMaskCount, Is.Zero); Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(4));
        Assert.That(writes, Is.Zero); Assert.That(cache.CachedMaskCount, Is.Zero, "an abandoned flight seeds nothing");
        // A new caller gets its own flight (and read), never the cancelled one, and authorizes its own persistence.
        Assert.That((await cache.GetMaskAsync(asset.Id, 128)).Coverage, Is.EqualTo(.5).Within(.01));
        Assert.That(reads, Is.EqualTo(2)); Assert.That(writes, Is.EqualTo(1));
    }

    [Test]
    public async Task AnAbandonedFlightDecodesNothingAndLeavesTheDecoderSlotFree() {
        var a = Mask(); var b = Mask(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cache = new TextureCache(async (id, ct) => { started.TrySetResult(); await release.Task.WaitAsync(ct); return id == a.Id ? a : b; }, maxDecoders: 1);
        using var cancelA = new CancellationTokenSource();
        var first = cache.GetMaskAsync(a.Id, 128, cancelA.Token);
        await started.Task.WaitAsync(Wait);
        cancelA.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await first);
        release.SetResult();
        await cache.DrainMasksAsync().WaitAsync(Wait);
        Assert.That(cache.CachedMaskCount, Is.Zero, "the cancelled flight stopped at its read and decoded nothing");
        Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(1));
    }

    [Test]
    public async Task ASurvivingWaiterAuthorizesPersistenceEvenWhenTheFirstCallerCancelled() {
        var asset = Mask(); var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        int writes = 0;
        await using var cache = new TextureCache((_, _) => { started.TrySetResult(); return completion.Task; }, persist: _ => Interlocked.Increment(ref writes));
        using var firstCancel = new CancellationTokenSource(); using var secondCancel = new CancellationTokenSource();
        var first = cache.GetMaskAsync(asset.Id, 128, firstCancel.Token);
        await started.Task.WaitAsync(Wait);
        var second = cache.GetMaskAsync(asset.Id, 128, secondCancel.Token);
        firstCancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await first);
        completion.SetResult(asset);
        Assert.That((await second).Coverage, Is.EqualTo(.5).Within(.01));
        Assert.That(writes, Is.EqualTo(1));
        // The reverse: both cancel before the read returns.
        var other = Mask(); var gate2 = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously); int writes2 = 0;
        await using var cache2 = new TextureCache((_, _) => gate2.Task, persist: _ => Interlocked.Increment(ref writes2));
        using var a = new CancellationTokenSource(); using var b = new CancellationTokenSource();
        var x = cache2.GetMaskAsync(other.Id, 1, a.Token); var y = cache2.GetMaskAsync(other.Id, 1, b.Token);
        a.Cancel(); b.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await x); await Assert.CatchAsync<OperationCanceledException>(async () => await y);
        gate2.SetResult(other); await cache2.DrainMasksAsync().WaitAsync(Wait);
        Assert.That(writes2, Is.Zero);
    }

    [Test]
    public async Task MissingCorruptAndTransportFailedAssetsAreNeverMemoizedAndAreRetried() {
        var asset = Mask(); int reads = 0, writes = 0;
        await using var cache = new TextureCache((_, _) => Task.FromResult<StratusAsset>(++reads switch {
            1 => null,
            2 => new StratusAsset { Id = asset.Id, Type = 0, Data = [1, 2, 3] },
            3 => throw new IOException("transport"),
            _ => asset
        }), persist: _ => Interlocked.Increment(ref writes));
        Assert.That(await cache.GetMaskAsync(asset.Id, 128), Is.Null, "missing");
        Assert.That(cache.CachedMaskCount, Is.Zero);
        await Assert.ThrowsAsync<TextureDecodeException>(async () => await cache.GetMaskAsync(asset.Id, 128));
        Assert.That(cache.CachedMaskCount, Is.Zero);
        Assert.That(writes, Is.Zero, "an undecodable asset is never persisted");
        await Assert.ThrowsAsync<IOException>(async () => await cache.GetMaskAsync(asset.Id, 128));
        Assert.That(cache.CachedMaskCount, Is.Zero);
        Assert.That((await cache.GetMaskAsync(asset.Id, 128)).Coverage, Is.EqualTo(.5).Within(.01));
        Assert.That(reads, Is.EqualTo(4)); Assert.That(writes, Is.EqualTo(1));
        Assert.That(cache.PendingMaskCount, Is.Zero);
        Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(4));
    }

    [Test]
    public async Task OverBoundTexturesAreDecodeFailuresNotSuccesses() {
        // A JPEG2000 stream of 4097x1 pixels exceeds the decoder's dimension bound.
        var huge = new StratusAsset { Id = Guid.NewGuid(), Type = 0, Data = Jpeg2000Streams.Build(new Jpeg2000Streams.Spec(4097, 1), _ => [0x80]) };
        await using var cache = new TextureCache((_, _) => Task.FromResult(huge));
        await Assert.ThrowsAsync<TextureDecodeException>(async () => await cache.GetMaskAsync(huge.Id, 128));
        Assert.That(cache.CachedMaskCount, Is.Zero);
    }

    [Test]
    public async Task TheMemoryCacheIsABoundedLeastRecentlyUsedSet() {
        var asset = Mask(); int reads = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(asset); }) { MaskCapacity = 2 };
        var first = await cache.GetMaskAsync(asset.Id, 10); var second = await cache.GetMaskAsync(asset.Id, 20);
        Assert.That(await cache.GetMaskAsync(asset.Id, 10), Is.SameAs(first), "touch the first so the second is least recent");
        await cache.GetMaskAsync(asset.Id, 30);
        Assert.That(cache.CachedMaskCount, Is.EqualTo(2));
        Assert.That(reads, Is.EqualTo(3));
        Assert.That(await cache.GetMaskAsync(asset.Id, 10), Is.SameAs(first), "retained"); Assert.That(reads, Is.EqualTo(3));
        var again = await cache.GetMaskAsync(asset.Id, 20);
        Assert.That(again, Is.Not.SameAs(second), "evicted, so rebuilt"); Assert.That(reads, Is.EqualTo(4));
        Assert.That(cache.CachedMaskCount, Is.EqualTo(2));
        // Lowering the capacity trims immediately; invalid capacities throw.
        cache.MaskCapacity = 1; Assert.That(cache.CachedMaskCount, Is.EqualTo(1));
        Assert.Throws<ArgumentOutOfRangeException>(() => cache.MaskCapacity = 0);
        // Distinct assets are distinct keys.
        var other = Mask(); await cache.GetMaskAsync(other.Id, 10); Assert.That(cache.CachedMaskCount, Is.EqualTo(1));
    }

    [Test]
    public async Task ThresholdZeroAndEmptyIdsAreRefusedWithoutAnyRead() {
        int reads = 0;
        await using var cache = new TextureCache((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult<StratusAsset>(null); });
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await cache.GetMaskAsync(Guid.NewGuid(), 0));
        Assert.That(await cache.GetMaskAsync(Guid.Empty, 128), Is.Null);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await cache.GetMaskAsync(Guid.NewGuid(), 128, cancelled.Token));
        Assert.That(reads, Is.Zero);
    }

    [Test]
    public async Task DeadlineAndShutdownNeverPersistAndDisposalDrainsInFlightMaskLoads() {
        var asset = Mask(); var late = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0, writes = 0;
        await using var cache = new TextureCache((_, _) => Interlocked.Increment(ref reads) == 1 ? late.Task : Task.FromResult(asset),
            readTimeout: TimeSpan.FromMilliseconds(100), persist: _ => Interlocked.Increment(ref writes));
        await Assert.ThrowsAsync<TimeoutException>(async () => await cache.GetMaskAsync(asset.Id, 128));
        Assert.That(cache.PendingMaskCount, Is.Zero);
        Assert.That((await cache.GetMaskAsync(asset.Id, 128)).Coverage, Is.EqualTo(.5).Within(.01));
        late.SetResult(asset);
        Assert.That(writes, Is.EqualTo(1), "only the healthy read persisted; the late response did not");

        var never = new TaskCompletionSource<StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
        int shutdownWrites = 0;
        var stopping = new TextureCache((_, _) => never.Task, persist: _ => Interlocked.Increment(ref shutdownWrites));
        var pending = stopping.GetMaskAsync(asset.Id, 128);
        Assert.That(stopping.PendingMaskCount, Is.EqualTo(1));
        await stopping.DisposeAsync().AsTask().WaitAsync(Wait); // FinishDisposalAsync awaits DrainMasksAsync
        Assert.That(stopping.PendingMaskCount, Is.Zero);
        await Assert.CatchAsync<OperationCanceledException>(async () => await pending);
        never.SetResult(asset);
        Assert.That(shutdownWrites, Is.Zero);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await stopping.GetMaskAsync(asset.Id, 128));
    }

    [Test]
    public async Task ManyThresholdsOfOneAssetSerializeThroughTheSingleSharedDecoderSlot() {
        // One decoder slot shared with every other asset decode: a mask load waits behind a held slot and then runs.
        var asset = Mask();
        await using var cache = new TextureCache((_, _) => Task.FromResult(asset), maxDecoders: 1);
        Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(1));
        var variants = await Task.WhenAll(Enumerable.Range(1, 6).Select(t => cache.GetMaskAsync(asset.Id, (byte)(t * 40))));
        Assert.That(variants.Select(v => v.Threshold), Is.EqualTo(new byte[] { 40, 80, 120, 160, 200, 240 }));
        Assert.That(cache.DecoderSlotsAvailable, Is.EqualTo(1), "every slot returned");
    }
}
