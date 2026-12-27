using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RestApi;

namespace Anaximander;

// ADR 0037. In server mode a notification whose only category is Environment is accepted and rendered
// after a fixed coalescing window instead of immediately. Everything else renders at once, as before.
// Rendering always goes through the supplied delegate (MapUpdateCoordinator.UpdateAsync), whose own
// gate keeps window renders and HTTP-worker renders from overlapping. Disposal cancels and awaits every
// window, so the caller can release renderer and output ownership afterwards (ADR 0018).
internal sealed class EnvironmentRenderScheduler : IAsyncDisposable {
    private sealed class Entry(CancellationTokenSource cts) {
        public readonly CancellationTokenSource Cts = cts;
        public Task Task = Task.CompletedTask;
        // Fired: the window ended and its render is queued or running; Cancel can no longer stop it.
        public bool Fired;
        // A notification arrived while Fired. It needs another window that starts at DirtySince.
        public bool Dirty;
        public DateTimeOffset DirtySince;
    }

    private readonly TimeSpan _delay;
    private readonly Func<bool> _environmentEnabled;
    private readonly Func<Guid, bool> _isKnown;
    private readonly Func<Guid, CancellationToken, Task> _render;
    private readonly CancellationToken _shutdown;
    private readonly TimeProvider _clock;
    private readonly Action<string, Exception> _logError;
    private readonly object _lock = new();
    // At most one entry per known region id: notifications for ids that are not known never reach this table.
    private readonly Dictionary<Guid, Entry> _entries = new();
    private bool _disposed;

    public EnvironmentRenderScheduler(TimeSpan delay, bool environmentEnabled, Func<Guid, bool> isKnown,
        Func<Guid, CancellationToken, Task> render, CancellationToken shutdown, TimeProvider clock = null,
        Action<string, Exception> logError = null)
        : this(delay, () => environmentEnabled, isKnown, render, shutdown, clock, logError) { }

    /// <param name="environmentEnabled">The resolved [Environment] Enabled (ADR 0048), read on each notification: an <c>auto</c> setting can resolve later.</param>
    public EnvironmentRenderScheduler(TimeSpan delay, Func<bool> environmentEnabled, Func<Guid, bool> isKnown,
        Func<Guid, CancellationToken, Task> render, CancellationToken shutdown, TimeProvider clock = null,
        Action<string, Exception> logError = null) {
        if (delay < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        _delay = delay;
        _environmentEnabled = environmentEnabled ?? throw new ArgumentNullException(nameof(environmentEnabled));
        _isKnown = isKnown ?? throw new ArgumentNullException(nameof(isKnown));
        _render = render ?? throw new ArgumentNullException(nameof(render));
        _shutdown = shutdown;
        _clock = clock ?? TimeProvider.System;
        _logError = logError ?? ((message, error) => Log.Error(message, error));
    }

    private static readonly log4net.ILog Log = log4net.LogManager.GetLogger(typeof(EnvironmentRenderScheduler));

    /// <summary>Number of regions with a window open or a window render outstanding.</summary>
    public int PendingRegions { get { lock (_lock) return _entries.Count; } }

    /// <summary>
    /// The update handler. Returns when an immediate render has completed, or at once when the notification
    /// was accepted for a later window render or needs no render.
    /// </summary>
    public async Task NotifyAsync(Guid id, IReadOnlyCollection<ChangeCategory> changes, CancellationToken ct) {
        bool environmentOnly = changes.Count > 0 && changes.All(c => c == ChangeCategory.Environment);
        if (environmentOnly && _delay > TimeSpan.Zero) {
            // With environment rendering off the picture cannot change; accept without rendering.
            if (!_environmentEnabled()) return;
            // An unknown id keeps the existing path, which refreshes membership and either renders a new
            // region or fails; it must not create a timer.
            if (_isKnown(id)) { Schedule(id); return; }
        }
        await _render(id, ct).ConfigureAwait(false);
        // The render above read the current environment, so it satisfies a window that has not yet fired.
        Satisfy(id);
    }

    /// <summary>
    /// A notification that asked for its region to be drawn whatever it says changed (ADR 0100): <paramref name="render"/> runs at once, without the delay, and satisfies an open window.
    /// </summary>
    public async Task RenderNowAsync(Guid id, Func<Guid, CancellationToken, Task> render, CancellationToken ct) {
        await render(id, ct).ConfigureAwait(false);
        Satisfy(id);
    }

    private void Schedule(Guid id) {
        lock (_lock) {
            if (_disposed) return;
            if (_entries.TryGetValue(id, out var existing)) {
                // Coalesce. An open window is never extended; only a notification after the window
                // ended (its render is queued or running, so it may predate the change) asks for another.
                if (existing.Fired && !existing.Dirty) { existing.Dirty = true; existing.DirtySince = _clock.GetUtcNow(); }
                return;
            }
            var entry = new Entry(CancellationTokenSource.CreateLinkedTokenSource(_shutdown));
            _entries[id] = entry;
            entry.Task = RunAsync(id, entry);
        }
    }

    private void Satisfy(Guid id) {
        Entry cancel = null;
        lock (_lock) {
            if (!_entries.TryGetValue(id, out var entry)) return;
            if (entry.Fired) entry.Dirty = false;
            else { _entries.Remove(id); cancel = entry; }
        }
        // Outside the lock: cancellation may run the window's continuation synchronously.
        try { cancel?.Cts.Cancel(); } catch (AggregateException) { }
    }

    private async Task RunAsync(Guid id, Entry entry) {
        try {
            var wait = _delay;
            while (true) {
                await Task.Delay(wait, _clock, entry.Cts.Token).ConfigureAwait(false);
                lock (_lock) {
                    if (!_entries.TryGetValue(id, out var current) || current != entry || entry.Cts.IsCancellationRequested) return;
                    entry.Fired = true; entry.Dirty = false;
                }
                try { await _render(id, entry.Cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (entry.Cts.IsCancellationRequested) { return; }
                catch (Exception error) {
                    // Not retried: the next Environment notification, or any other update of this region, renders it.
                    _logError("Delayed environment render failed for a region; the picture is unchanged until its next update.", error);
                }
                lock (_lock) {
                    if (!entry.Dirty || _disposed || entry.Cts.IsCancellationRequested) return;
                    wait = entry.DirtySince + _delay - _clock.GetUtcNow();
                    if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
                    entry.Fired = false; entry.Dirty = false;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _logError("Environment render window failed unexpectedly.", error); }
        finally {
            lock (_lock) { if (_entries.TryGetValue(id, out var current) && current == entry) _entries.Remove(id); }
            entry.Cts.Dispose();
        }
    }

    public async ValueTask DisposeAsync() {
        Entry[] entries;
        lock (_lock) {
            if (_disposed) return;
            _disposed = true;
            entries = _entries.Values.ToArray();
        }
        foreach (var entry in entries) {
            try { entry.Cts.Cancel(); } catch (ObjectDisposedException) { } catch (AggregateException) { }
        }
        // Never release renderer ownership while an accepted window render still runs.
        await Task.WhenAll(entries.Select(e => e.Task)).ConfigureAwait(false);
    }
}
