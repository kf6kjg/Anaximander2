using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Rendering;

[TestFixture, Category("Rendering")]
public class RegionReuseTests {
    [Test]
    public async Task RestartReusesOnlySuccessfulValuesUsedByLastCompletedRender() {
        var folder = Directory.CreateTempSubdirectory("anax-region-reuse-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            var region = Guid.NewGuid(); var asset = Fixtures.Asset(); var stale = Fixtures.Asset();
            await using (var first = new TextureCache((id, _) => Task.FromResult(id == asset.Id ? asset : stale))) {
                using (var scope = first.BeginRegion(store, region)) {
                    await first.GetAsync(asset.Id); await first.GetAsync(stale.Id); scope.Commit();
                }
                using (var scope = first.BeginRegion(store, region)) {
                    await first.GetAsync(asset.Id); scope.Commit();
                }
            }
            int reads = 0;
            await using (var restarted = new TextureCache((_, _) => { ++reads; throw new IOException("upstream unavailable"); })) {
                using var scope = restarted.BeginRegion(store, region);
                Assert.That((await restarted.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84));
                Assert.That(reads, Is.Zero);
                await Assert.ThrowsAsync<IOException>(async () => await restarted.GetAsync(stale.Id));
            }
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public async Task FailedCancelledAndLateWaitsHaveNoRegionCommitAuthority() {
        var folder = Directory.CreateTempSubdirectory("anax-region-authority-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            var region = Guid.NewGuid(); var asset = Fixtures.Asset();
            await using (var initial = new TextureCache((_, _) => Task.FromResult(asset))) {
                using var scope = initial.BeginRegion(store, region); await initial.GetAsync(asset.Id); scope.Commit();
            }
            string path = Path.Combine(folder.FullName, region.ToString("D") + ".region");
            byte[] good = File.ReadAllBytes(path);
            var late = new TaskCompletionSource<InWorldz.Data.Assets.Stratus.StratusAsset>(TaskCreationOptions.RunContinuationsAsynchronously);
            int rawWrites = 0;
            await using var cache = new TextureCache((_, _) => late.Task, persist: _ => ++rawWrites);
            var lateId = Guid.NewGuid();
            using (var scope = cache.BeginRegion(store, region)) {
                using var cancelled = new CancellationTokenSource();
                var wait = cache.GetAsync(lateId, cancellationToken: cancelled.Token); cancelled.Cancel();
                await Assert.CatchAsync<OperationCanceledException>(async () => await wait);
                Assert.Throws<OperationCanceledException>(() => scope.Commit(cancelled.Token));
            }
            late.SetResult(Fixtures.Asset(lateId));
            // Drain the already authorized operation without adding a fresh live
            // waiter that could itself authorize persistence of this late read.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (cache.PendingCount != 0) await Task.Delay(10, deadline.Token);
            Assert.That(rawWrites, Is.Zero);
            await cache.GetAsync(lateId);
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(good));
            Assert.That(store.Load(region, TextureCache.ProcessorVersion).Count, Is.EqualTo(1));
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public async Task DiskHitsSeedTheSharedBoundedCacheForOtherRegions() {
        var folder = Directory.CreateTempSubdirectory("anax-cross-region-reuse-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            var firstRegion = Guid.NewGuid(); var secondRegion = Guid.NewGuid(); var asset = Fixtures.Asset();
            await using (var cache = new TextureCache((_, _) => Task.FromResult(asset))) {
                using var scope = cache.BeginRegion(store, firstRegion); await cache.GetAsync(asset.Id); scope.Commit();
            }
            await using (var restarted = new TextureCache((_, _) => throw new IOException("must reuse memory"))) {
                using (var scope = restarted.BeginRegion(store, firstRegion)) await restarted.GetAsync(asset.Id);
                using (var scope = restarted.BeginRegion(store, secondRegion)) {
                    Assert.That((await restarted.GetAsync(asset.Id)).AverageColor.R, Is.EqualTo(84)); scope.Commit();
                }
            }
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public async Task MissesAndDecodeFailuresNeverBecomeDurableSuccess() {
        var folder = Directory.CreateTempSubdirectory("anax-region-miss-");
        try {
            using var store = ProcessedRegionStore.TryOpen(folder.FullName, _ => { });
            var region = Guid.NewGuid();
            await using var missing = new TextureCache((_, _) => Task.FromResult<InWorldz.Data.Assets.Stratus.StratusAsset>(null));
            using (var scope = missing.BeginRegion(store, region)) {
                await missing.GetAsync(Guid.NewGuid()); scope.Commit();
            }
            Assert.That(store.Load(region, TextureCache.ProcessorVersion), Is.Empty);
            var corruptId = Guid.NewGuid();
            int corruptReads = 0;
            await using (var corrupt = new TextureCache((_, _) => {
                ++corruptReads;
                return Task.FromResult(new InWorldz.Data.Assets.Stratus.StratusAsset { Id = corruptId, Type = 0, Data = new byte[] { 1, 2, 3 } });
            })) {
                using var scope = corrupt.BeginRegion(store, region);
                await Assert.ThrowsAsync<TextureDecodeException>(async () => await corrupt.GetAsync(corruptId));
                scope.Commit();
            }
            await using (var restarted = new TextureCache((_, _) => { ++corruptReads; return Task.FromResult<InWorldz.Data.Assets.Stratus.StratusAsset>(null); })) {
                using var scope = restarted.BeginRegion(store, region);
                await restarted.GetAsync(corruptId);
            }
            Assert.That(corruptReads, Is.EqualTo(2));
            Assert.That(store.Load(region, TextureCache.ProcessorVersion), Is.Empty);
        }
        finally { folder.Delete(true); }
    }

    [Test]
    public async Task ActivePersistenceDrainsBeforePrivateAndOutputLeasesCanBeReacquired() {
        var folder = Directory.CreateTempSubdirectory("anax-drain-leases-");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var config = Fixtures.Config(Path.Combine(folder.FullName, "maps"));
        string privatePath = Path.Combine(folder.FullName, "processed");
        var store = ProcessedRegionStore.TryOpen(privatePath, _ => { });
        var output = Application.AcquireOutputLease(config);
        var asset = Fixtures.Asset();
        var cache = new TextureCache((_, _) => Task.FromResult(asset), persist: _ => {
            entered.SetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Controlled persistence gate timed out.");
        });
        Task draining = null;
        try {
            var read = cache.GetAsync(asset.Id);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var disposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            draining = Task.Run(async () => {
                disposalStarted.SetResult();
                try { await cache.DisposeAsync(); }
                finally { store.Dispose(); output.Dispose(); }
            });
            await disposalStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(draining.IsCompleted, Is.False);
            Assert.That(ProcessedRegionStore.TryOpen(privatePath, _ => { }), Is.Null);
            Assert.Throws<IOException>(() => Application.AcquireOutputLease(config));
            release.Set();
            try { await read; } catch (OperationCanceledException) { }
            await draining.WaitAsync(TimeSpan.FromSeconds(5));
            using var newStore = ProcessedRegionStore.TryOpen(privatePath, _ => { });
            using var newOutput = Application.AcquireOutputLease(config);
            Assert.That(newStore, Is.Not.Null);
        }
        finally {
            release.Set();
            if (draining != null) await draining;
            await cache.DisposeAsync(); store.Dispose(); output.Dispose(); folder.Delete(true);
        }
    }
}
