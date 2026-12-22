using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using NUnit.Framework;

namespace UnitTests.Rendering;

/// <summary>
/// ADR 0091's admission by memory, with a fake figure of what is available: 1,000 bytes, of which 750 may be promised.
/// </summary>
[TestFixture]
public class MemoryGateTests {
    private long _available;
    private List<string> _info, _warnings;
    private MemoryGate _gate;

    [SetUp]
    public void Setup() {
        _available = 1000; _info = new(); _warnings = new();
        _gate = new MemoryGate(() => _available, _info.Add, _warnings.Add);
    }

    private static Task Ask(MemoryGate.Lease lease, long bytes) => lease.ReserveAsync(bytes, CancellationToken.None);

    [Test]
    public async Task WorkThatFitsRunsAtOnceAndWorkThatDoesNotWaitsUntilMemoryComesBack() {
        var first = _gate.Open("first"); var second = _gate.Open("second"); var third = _gate.Open("third");
        Assert.That(Ask(first, 400).IsCompletedSuccessfully);
        Assert.That(Ask(second, 350).IsCompletedSuccessfully, "exactly the 750 that may be promised");
        var waiting = Ask(third, 100);
        Assert.That(waiting.IsCompleted, Is.False);
        Assert.That(_gate.State, Is.EqualTo((750L, 1)));
        Assert.That(_info, Has.Count.EqualTo(1).And.Some.Contains("third waits for memory"));
        second.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(_gate.State, Is.EqualTo((500L, 0)));
        // A lease only grows, and asking for what it holds is free.
        Assert.That(Ask(first, 10).IsCompletedSuccessfully);
        Assert.That(_gate.State.Held, Is.EqualTo(500));
        first.Dispose(); first.Dispose(); third.Dispose();
        Assert.That(_gate.State, Is.EqualTo((0L, 0)));
        Assert.That(_warnings, Is.Empty);
        Assert.Throws<ObjectDisposedException>(() => Ask(first, 1));
    }

    [Test]
    public async Task ALonePieceOfWorkAlwaysRunsWhateverItNeeds() {
        var small = _gate.Open("small"); var huge = _gate.Open("huge");
        Assert.That(Ask(small, 1).IsCompletedSuccessfully);
        var waiting = Ask(huge, 1_000_000);
        Assert.That(waiting.IsCompleted, Is.False, "not beside other work");
        small.Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(_warnings, Has.Count.EqualTo(1).And.Some.Contains("huge needs about"));
        // Even with nothing measured as available.
        _available = 0;
        huge.Dispose();
        using var other = _gate.Open("other");
        Assert.That(Ask(other, 5).IsCompletedSuccessfully);
    }

    [Test]
    public async Task NewWorkIsServedInOrderSoALargeRequestIsNotPassedForEver() {
        var running = _gate.Open("running"); var large = _gate.Open("large"); var late = _gate.Open("late");
        await Ask(running, 300);
        var first = Ask(large, 700);
        var second = Ask(late, 100);
        Assert.That((first.IsCompleted, second.IsCompleted), Is.EqualTo((false, false)), "the small one would fit but came later");
        running.Dispose();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(second.IsCompleted, Is.False);
        large.Dispose();
        await second.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task HoldersThatAllWaitCannotBlockEachOther() {
        var older = _gate.Open("older"); var younger = _gate.Open("younger"); var fresh = _gate.Open("fresh");
        await Ask(older, 300); await Ask(younger, 300);
        var youngerGrows = Ask(younger, 700);
        Assert.That(youngerGrows.IsCompleted, Is.False, "the older one still runs");
        var olderGrows = Ask(older, 600);
        Assert.That(olderGrows.IsCompleted, Is.True, "both hold memory and wait: the oldest goes on, over the line");
        Assert.That(_warnings, Has.Count.EqualTo(1));
        var newcomer = Ask(fresh, 1);
        Assert.That(newcomer.IsCompleted, Is.False, "nothing new starts while a holder waits");
        older.Dispose();
        await youngerGrows.WaitAsync(TimeSpan.FromSeconds(10));
        await newcomer.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(_gate.State, Is.EqualTo((701L, 0)));
    }

    [Test]
    public async Task ACancelledWaitLeavesTheQueueAndLetsTheNextOneGo() {
        var running = _gate.Open("running"); var stuck = _gate.Open("stuck"); var next = _gate.Open("next");
        await Ask(running, 300);
        using var cancel = new CancellationTokenSource();
        var waiting = stuck.ReserveAsync(700, cancel.Token);
        var behind = Ask(next, 100);
        Assert.Throws<InvalidOperationException>(() => Ask(stuck, 800), "one raise at a time");
        cancel.Cancel();
        await Assert.CatchAsync<OperationCanceledException>(async () => await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        await behind.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(_gate.State, Is.EqualTo((400L, 0)));
        await Assert.CatchAsync<OperationCanceledException>(() => stuck.ReserveAsync(1, cancel.Token));
    }

    [Test]
    public async Task ManyConcurrentWorkersNeverHoldMoreThanMayBePromised() {
        long most = 0;
        await Parallel.ForEachAsync(System.Linq.Enumerable.Range(0, 400), new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, ct) => {
            using var lease = _gate.Open($"worker {i}");
            await lease.ReserveAsync(100 + i % 5 * 50, ct);
            lock (_gate) most = Math.Max(most, _gate.State.Held);
            await Task.Yield();
        }).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.That(most, Is.LessThanOrEqualTo(750).And.GreaterThan(0));
        Assert.That(_gate.State, Is.EqualTo((0L, 0)));
        Assert.That(_warnings, Is.Empty);
    }

    [Test]
    public void TheMeasuredFigureComesFromTheSystemWithinTheRuntimesLimit() {
        Assert.That(MemoryGate.ParseAvailable("MemAvailable:   87051264 kB"), Is.EqualTo(87051264L * 1024));
        Assert.That(MemoryGate.ParseAvailable("MemFree:        1000 kB"), Is.Null);
        Assert.That(MemoryGate.ParseAvailable("MemAvailable: lots"), Is.Null);
        long measured = MemoryGate.MeasureAvailable();
        Assert.That(measured, Is.GreaterThan(0));
        Assert.That(measured, Is.LessThanOrEqualTo(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes));
        Assert.That((MemoryGate.Text(5L << 30), MemoryGate.Text(300L << 20)), Is.EqualTo(("5.0 GiB", "300 MiB")));
    }
}
