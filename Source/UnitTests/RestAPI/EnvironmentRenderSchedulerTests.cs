using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander;
using NUnit.Framework;
using RestApi;

namespace UnitTests;

/// <summary>A clock that only moves when a test advances it; timers fire in due order during Advance.</summary>
internal sealed class ManualClock : TimeProvider {
    private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object state) : ITimer {
        public DateTimeOffset? Due;
        public void Fire() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) {
            lock (owner._gate) { Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime; if (Due == null) owner._timers.Remove(this); else if (!owner._timers.Contains(this)) owner._timers.Add(this); }
            return true;
        }
        public void Dispose() { lock (owner._gate) owner._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private readonly object _gate = new();
    private DateTimeOffset _now = new(2026, 11, 29, 0, 0, 0, TimeSpan.Zero);
    private readonly List<ManualTimer> _timers = new();
    public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }
    public int ActiveTimers { get { lock (_gate) return _timers.Count; } }
    /// <summary>The earliest due time of the armed timers, or null. A test that advances the clock past a timer armed on another thread waits for
    /// this first: a timer armed after an Advance is due relative to the moved clock, not to when its wait was computed.</summary>
    public DateTimeOffset? NextDue { get { lock (_gate) return _timers.Count == 0 ? null : _timers.Min(t => t.Due); } }
    public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period) {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }
    public void Advance(TimeSpan by) {
        DateTimeOffset target; lock (_gate) target = _now + by;
        while (true) {
            ManualTimer next;
            lock (_gate) {
                next = _timers.Where(t => t.Due <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next == null) { _now = target; return; }
                if (next.Due > _now) _now = next.Due.Value;
                next.Due = null; _timers.Remove(next);
            }
            next.Fire();
        }
    }
}

[TestFixture]
public class EnvironmentRenderSchedulerTests {
    private static readonly Guid Region = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Other = Guid.Parse("66666666-2222-3333-4444-555555555555");
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(600);
    private static readonly ChangeCategory[] EnvOnly = { ChangeCategory.Environment };

    private sealed class Harness : IAsyncDisposable {
        public readonly ManualClock Clock = new();
        public readonly CancellationTokenSource Stop = new();
        public readonly List<Guid> Rendered = new();
        public readonly List<string> Errors = new();
        public readonly HashSet<Guid> Known = new() { Region, Other };
        public Func<Guid, CancellationToken, Task> Behaviour = (_, _) => Task.CompletedTask;
        public readonly EnvironmentRenderScheduler Scheduler;
        public Harness(int delaySeconds = 600, bool enabled = true) {
            Scheduler = new EnvironmentRenderScheduler(TimeSpan.FromSeconds(delaySeconds), enabled, id => Known.Contains(id),
                async (id, ct) => { lock (Rendered) Rendered.Add(id); await Behaviour(id, ct); }, Stop.Token, Clock,
                (message, error) => { lock (Errors) Errors.Add(message + " " + error.GetType().Name); });
        }
        public int Count { get { lock (Rendered) return Rendered.Count; } }
        public int ErrorCount { get { lock (Errors) return Errors.Count; } }
        public Task Notify(Guid id, params ChangeCategory[] changes) => Scheduler.NotifyAsync(id, changes, CancellationToken.None);
        public ValueTask DisposeAsync() { Stop.Cancel(); return Scheduler.DisposeAsync(); }
    }

    private static async Task Until(Func<bool> condition) {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(2, deadline.Token);
    }
    /// <summary>Waits until the only armed timer is due at <paramref name="due"/>: a window armed on another thread is in place before the test moves
    /// the clock, and it starts where the scheduler says it does.</summary>
    private static async Task FollowUpArmed(Harness h, DateTimeOffset due) {
        await Until(() => h.Clock.ActiveTimers == 1);
        Assert.That(h.Clock.NextDue, Is.EqualTo(due));
    }
    private static async Task Settled(Harness h, int renders) {
        await Until(() => h.Count == renders && h.Scheduler.PendingRegions == 0);
        await Task.Delay(30); // let a wrongly scheduled extra render show up
        Assert.That(h.Count, Is.EqualTo(renders));
    }

    [Test]
    public async Task EnvironmentOnlyStartsAWindowAndRendersOnceWhenItEnds() {
        await using var h = new Harness();
        await h.Notify(Region, EnvOnly);
        Assert.That(h.Count, Is.Zero); Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(1));
        h.Clock.Advance(Window - TimeSpan.FromSeconds(1));
        await Task.Delay(30); Assert.That(h.Count, Is.Zero);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await Settled(h, 1);
        Assert.That(h.Rendered, Is.EqualTo(new[] { Region }));
    }

    [Test]
    public async Task ABurstOfFiftyCollapsesToOneRenderAndNeverExtendsTheWindow() {
        await using var h = new Harness();
        await h.Notify(Region, EnvOnly);
        for (int i = 0; i < 49; i++) { h.Clock.Advance(TimeSpan.FromSeconds(12)); await h.Notify(Region, EnvOnly); } // last at t=588
        Assert.That(h.Count, Is.Zero);
        h.Clock.Advance(TimeSpan.FromSeconds(12)); // t=600: exactly one window after the first notification
        await Settled(h, 1);
        h.Clock.Advance(TimeSpan.FromDays(1));
        await Task.Delay(30); Assert.That(h.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task ContinuousNotificationsStillRenderEveryWindow() {
        await using var h = new Harness();
        for (int window = 1; window <= 3; window++) {
            await h.Notify(Region, EnvOnly);
            for (int i = 0; i < 59; i++) { h.Clock.Advance(TimeSpan.FromSeconds(10)); await h.Notify(Region, EnvOnly); }
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            await Settled(h, window);
        }
    }

    [Test]
    public async Task ANotificationAfterTheWindowEndedStartsANewWindow() {
        await using var h = new Harness();
        await h.Notify(Region, EnvOnly);
        h.Clock.Advance(Window); await Settled(h, 1);
        await h.Notify(Region, EnvOnly);
        Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(1));
        h.Clock.Advance(Window - TimeSpan.FromSeconds(1)); await Task.Delay(30); Assert.That(h.Count, Is.EqualTo(1));
        h.Clock.Advance(TimeSpan.FromSeconds(1)); await Settled(h, 2);
    }

    [Test]
    public async Task ANotificationWhileTheWindowRenderRunsGetsItsOwnWindowFromItsArrival() {
        await using var h = new Harness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Behaviour = async (_, ct) => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        await h.Notify(Region, EnvOnly);
        h.Clock.Advance(Window); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Clock.Advance(TimeSpan.FromSeconds(100));
        var arrival = h.Clock.GetUtcNow();
        await h.Notify(Region, EnvOnly); await h.Notify(Region, EnvOnly); // coalesce into one follow-up
        h.Clock.Advance(TimeSpan.FromSeconds(50));
        h.Behaviour = (_, _) => Task.CompletedTask;
        release.SetResult();
        // The follow-up window is armed by the render's continuation on the thread pool. Count and PendingRegions are already 1 here, so wait for
        // the timer itself, due one window after the notification's arrival: advancing the clock before it is armed would arm it relative to
        // the moved clock (the flake of a full run under load).
        await FollowUpArmed(h, arrival + Window);
        Assert.That(h.Count, Is.EqualTo(1)); Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(1));
        h.Clock.Advance(Window - TimeSpan.FromSeconds(51)); await Task.Delay(30); Assert.That(h.Count, Is.EqualTo(1));
        h.Clock.Advance(TimeSpan.FromSeconds(1)); await Settled(h, 2);
    }

    [Test]
    public async Task EnvironmentWithAnotherCategoryRendersAtOnceAndCancelsThePendingWindow() {
        await using var h = new Harness();
        await h.Notify(Region, EnvOnly);
        await h.Notify(Region, ChangeCategory.Environment, ChangeCategory.Prim);
        Assert.That(h.Count, Is.EqualTo(1)); Assert.That(h.Scheduler.PendingRegions, Is.Zero);
        h.Clock.Advance(TimeSpan.FromDays(1));
        await Task.Delay(30); Assert.That(h.Count, Is.EqualTo(1));
    }

    [Test]
    public async Task AFailedImmediateRenderLeavesThePendingWindowInPlace() {
        await using var h = new Harness();
        await h.Notify(Region, EnvOnly);
        h.Behaviour = (_, _) => Task.FromException(new InvalidOperationException("boom"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Notify(Region, ChangeCategory.Prim));
        Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(1));
        h.Behaviour = (_, _) => Task.CompletedTask;
        h.Clock.Advance(Window); await Settled(h, 2);
    }

    [TestCase(ChangeCategory.Prim)] [TestCase(ChangeCategory.RegionStart)] [TestCase(ChangeCategory.RegionStop)]
    [TestCase(ChangeCategory.TerrainElevation)] [TestCase(ChangeCategory.TerrainTexture)]
    public async Task OtherCategoriesRenderImmediatelyAndSchedulesNothing(ChangeCategory category) {
        await using var h = new Harness();
        await h.Notify(Region, category);
        Assert.That(h.Count, Is.EqualTo(1)); Assert.That(h.Scheduler.PendingRegions, Is.Zero); Assert.That(h.Clock.ActiveTimers, Is.Zero);
    }

    [Test]
    public async Task ZeroDelayRendersEnvironmentOnlyImmediatelyAsBefore() {
        await using var h = new Harness(delaySeconds: 0);
        await h.Notify(Region, EnvOnly);
        Assert.That(h.Count, Is.EqualTo(1)); Assert.That(h.Scheduler.PendingRegions, Is.Zero);
        await using var disabled = new Harness(delaySeconds: 0, enabled: false);
        await disabled.Notify(Region, EnvOnly);
        Assert.That(disabled.Count, Is.EqualTo(1), "0 keeps the previous behaviour exactly, including with environment rendering off");
    }

    [Test]
    public async Task EnvironmentRenderingOffAcceptsWithoutSchedulingOrRendering() {
        await using var h = new Harness(enabled: false);
        await h.Notify(Region, EnvOnly);
        Assert.That(h.Scheduler.PendingRegions, Is.Zero); Assert.That(h.Clock.ActiveTimers, Is.Zero);
        h.Clock.Advance(TimeSpan.FromDays(1)); await Task.Delay(30);
        Assert.That(h.Count, Is.Zero);
        await h.Notify(Region, ChangeCategory.Environment, ChangeCategory.Prim);
        Assert.That(h.Count, Is.EqualTo(1), "other categories still render");
    }

    [Test]
    public async Task UnknownRegionsUseTheImmediatePathAndNeverAccumulateTimers() {
        await using var h = new Harness();
        for (int i = 0; i < 200; i++) await h.Notify(Guid.NewGuid(), EnvOnly);
        Assert.That(h.Count, Is.EqualTo(200)); Assert.That(h.Scheduler.PendingRegions, Is.Zero); Assert.That(h.Clock.ActiveTimers, Is.Zero);
        h.Behaviour = (_, _) => Task.FromException(new InvalidOperationException("Unknown region notification."));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Notify(Guid.NewGuid(), EnvOnly));
    }

    [Test]
    public async Task OneEntryPerKnownRegionHoweverManyNotifications() {
        await using var h = new Harness();
        for (int i = 0; i < 100; i++) { await h.Notify(Region, EnvOnly); await h.Notify(Other, EnvOnly); }
        Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(2)); Assert.That(h.Clock.ActiveTimers, Is.EqualTo(2));
        h.Clock.Advance(Window); await Settled(h, 2);
    }

    [Test]
    public async Task WindowRendersWaitBehindABusyUpdatePathWithoutBeingDropped() {
        await using var h = new Harness();
        var gate = new SemaphoreSlim(0); // stands in for the coordinator's gate while another update is running
        h.Behaviour = async (_, ct) => await gate.WaitAsync(ct);
        await h.Notify(Region, EnvOnly); await h.Notify(Other, EnvOnly);
        h.Clock.Advance(Window);
        await Until(() => h.Count == 2);
        Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(2)); Assert.That(h.ErrorCount, Is.Zero);
        var arrival = h.Clock.GetUtcNow();
        await h.Notify(Region, EnvOnly); await h.Notify(Region, EnvOnly);
        Assert.That(h.Scheduler.PendingRegions, Is.EqualTo(2), "still one entry per region");
        h.Behaviour = (_, _) => Task.CompletedTask;
        gate.Release(2);
        await Until(() => h.Scheduler.PendingRegions == 1); // Region's follow-up window remains
        await FollowUpArmed(h, arrival + Window);           // and its timer is armed before the clock moves
        h.Clock.Advance(Window); await Settled(h, 3);
    }

    [Test]
    public async Task ARenderFailureIsLoggedAndTheNextWindowStillRenders() {
        await using var h = new Harness();
        h.Behaviour = (_, _) => Task.FromException(new InvalidOperationException("boom"));
        await h.Notify(Region, EnvOnly);
        h.Clock.Advance(Window);
        await Until(() => h.ErrorCount == 1 && h.Scheduler.PendingRegions == 0);
        Assert.That(h.Errors[0], Does.Contain("InvalidOperationException"));
        h.Behaviour = (_, _) => Task.CompletedTask;
        await h.Notify(Region, EnvOnly);
        h.Clock.Advance(Window); await Settled(h, 2);
        Assert.That(h.ErrorCount, Is.EqualTo(1));
    }

    [Test]
    public async Task ShutdownCancelsPendingWindowsAndRendersNothing() {
        var h = new Harness();
        await h.Notify(Region, EnvOnly); await h.Notify(Other, EnvOnly);
        await h.Scheduler.DisposeAsync();
        Assert.That(h.Scheduler.PendingRegions, Is.Zero);
        h.Clock.Advance(TimeSpan.FromDays(1)); await Task.Delay(30);
        Assert.That(h.Count, Is.Zero); Assert.That(h.ErrorCount, Is.Zero);
        await h.Notify(Region, EnvOnly); // after disposal: accepted, nothing scheduled
        Assert.That(h.Scheduler.PendingRegions, Is.Zero); Assert.That(h.Clock.ActiveTimers, Is.Zero);
        await h.DisposeAsync();
    }

    [Test]
    public async Task ShutdownCancelsTheApplicationTokenAndAwaitsARunningWindowRender() {
        var h = new Harness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool unwound = false;
        h.Behaviour = async (_, ct) => {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { await Task.Delay(50); unwound = true; }
        };
        await h.Notify(Region, EnvOnly); h.Clock.Advance(Window);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        h.Stop.Cancel(); // the application's shutdown token, as in Program
        await h.Scheduler.DisposeAsync();
        Assert.That(unwound, Is.True, "disposal returned only after the render finished unwinding");
        Assert.That(h.ErrorCount, Is.Zero, "cancellation is not a failure");
    }

    [Test]
    public async Task DisposalCancelsARunningWindowRenderEvenWithoutTheApplicationToken() {
        var h = new Harness();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Behaviour = async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); };
        await h.Notify(Region, EnvOnly); h.Clock.Advance(Window);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await h.Scheduler.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(h.ErrorCount, Is.Zero);
    }

    [Test]
    public async Task ShutdownTokenCancelsWindowsBeforeDisposal() {
        await using var h = new Harness();
        await h.Notify(Region, EnvOnly);
        h.Stop.Cancel();
        await Until(() => h.Scheduler.PendingRegions == 0);
        h.Clock.Advance(Window); await Task.Delay(30);
        Assert.That(h.Count, Is.Zero); Assert.That(h.ErrorCount, Is.Zero);
    }

    // ADR 0100: a forced update does not wait, and leaves no window behind to draw the same region again.
    [Test]
    public async Task ARenderNowRunsAtOnceAndSatisfiesAnOpenWindow() {
        await using var harness = new Harness();
        await harness.Notify(Region, EnvOnly);
        int now = 0;
        await harness.Scheduler.RenderNowAsync(Region, (_, _) => { ++now; return Task.CompletedTask; }, CancellationToken.None);
        await Until(() => harness.Scheduler.PendingRegions == 0);
        harness.Clock.Advance(Window);
        Assert.That((now, harness.Count), Is.EqualTo((1, 0)));
    }
}
