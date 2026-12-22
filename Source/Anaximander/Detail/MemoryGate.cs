using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander;

/// <summary>
/// Admission by memory when a cell size is asked for (ADR 0091). Work without a detail budget asks here before it takes memory, and waits while other work
/// holds what it needs, so a large render costs concurrency and never quality.
/// <list type="bullet">
/// <item>Each piece of work holds one <see cref="Lease"/> and raises it as it learns what it needs. A raise that fits in <see cref="Share"/> of the
/// memory available now is granted at once.</item>
/// <item>Work that already holds memory is served before work that holds none, oldest first, and while any of it waits nothing new starts. New work is
/// served in the order it asked.</item>
/// <item>When every lease that holds memory is itself waiting, the oldest is granted whatever it asks: a lone piece of work always runs, and the
/// waits can never form a circle. Work that needs more than the memory available is named in a warning, unless it says so itself.</item>
/// </list>
/// What is available now decides who waits. What a piece of work could ever have is <see cref="Limit"/>, which does not depend on the moment: a region's 3D bake that
/// needs more gives up (<see cref="BakeMemoryException"/>). The gate itself refuses nothing.
/// Thread-safe. While it holds a lease, work must not wait for anything that another lease's holder has, except through this gate.
/// </summary>
internal sealed class MemoryGate {
    /// <summary>The part of the available memory that may be promised: the estimates leave small things out, and the collector needs room.</summary>
    internal const double Share = 0.75;

    private sealed record Waiter(Lease Lease, long Total, TaskCompletionSource Granted);

    private readonly object _sync = new();
    private readonly Func<long> _available, _total;
    private readonly Action<string> _info, _warn;
    private readonly List<Lease> _open = new();
    private readonly List<Waiter> _waiting = new();

    /// <param name="available">The memory this process may use in all, what it already uses included; <see cref="MeasureAvailable"/> when null.</param>
    /// <param name="total">The memory this process could have with everything else idle; <see cref="MeasureTotal"/> when null.</param>
    internal MemoryGate(Func<long> available = null, Action<string> info = null, Action<string> warn = null, Func<long> total = null) {
        _available = available ?? MeasureAvailable;
        _total = total ?? MeasureTotal;
        _info = info; _warn = warn;
    }

    /// <summary>
    /// The most one piece of work could ever be promised: <see cref="Share"/> of the memory the machine or the container has, whatever is in use now. No limit when
    /// that is not known.
    /// </summary>
    internal long Limit => _total() is > 0 and var total ? (long)(Share * total) : long.MaxValue;

    /// <summary>Tests: the memory promised now, and how many requests wait.</summary>
    internal (long Held, int Waiting) State { get { lock (_sync) return (Held(), _waiting.Count); } }

    /// <summary>A lease that holds nothing yet.</summary>
    /// <param name="what">What it is for, in log lines.</param>
    internal Lease Open(string what) {
        lock (_sync) {
            var lease = new Lease(this, what);
            _open.Add(lease);
            return lease;
        }
    }

    internal sealed class Lease : IDisposable {
        private readonly MemoryGate _gate;
        internal readonly string What;
        // Changed only under the gate's lock.
        internal long Held;
        internal bool Closed, Reported;

        internal Lease(MemoryGate gate, string what) { _gate = gate; What = what; }

        /// <summary>
        /// Raises the lease to <paramref name="bytes"/> in all, waiting until the gate grants it; asking for no more than it holds returns at once.
        /// One raise of a lease may wait at a time.
        /// </summary>
        /// <param name="announced">The holder says itself that there may not be enough: the gate does not warn when it lets it run alone.</param>
        internal Task ReserveAsync(long bytes, CancellationToken cancellationToken, bool announced = false) => _gate.ReserveAsync(this, bytes, announced, cancellationToken);

        public void Dispose() => _gate.Close(this);
    }

    private Task ReserveAsync(Lease lease, long bytes, bool announced, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_sync) {
            ObjectDisposedException.ThrowIf(lease.Closed, lease);
            lease.Reported |= announced;
            if (bytes <= lease.Held) return Task.CompletedTask;
            if (_waiting.Exists(w => w.Lease == lease)) throw new InvalidOperationException("The lease is already waiting.");
            waiter = new Waiter(lease, bytes, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _waiting.Add(waiter);
            Serve();
            if (waiter.Granted.Task.IsCompleted) return Task.CompletedTask;
            _info?.Invoke($"{lease.What} waits for memory: it needs about {Text(bytes)}, and other work holds {Text(Held() - lease.Held)} of the {Text(Capacity())} that may be used.");
        }
        return WaitAsync(waiter, cancellationToken);
    }

    private async Task WaitAsync(Waiter waiter, CancellationToken cancellationToken) {
        using var registration = cancellationToken.Register(() => {
            lock (_sync) {
                if (!_waiting.Remove(waiter)) return;
                Serve();
            }
            waiter.Granted.TrySetCanceled(cancellationToken);
        });
        await waiter.Granted.Task.ConfigureAwait(false);
    }

    private void Close(Lease lease) {
        lock (_sync) {
            if (lease.Closed) return;
            lease.Closed = true;
            lease.Held = 0;
            _open.Remove(lease);
            Serve();
        }
    }

    private long Held() => _open.Sum(lease => lease.Held);

    private long Capacity() => (long)(Share * Math.Max(0, _available()));

    // Under _sync: grants whatever may be granted now, in the order the class comment gives.
    private void Serve() {
        while (_waiting.Count > 0) {
            long held = Held(), capacity = Capacity();
            // _open is in order of opening, so the holders that wait come oldest first.
            var raising = _open.Where(lease => lease.Held > 0).Select(lease => _waiting.Find(w => w.Lease == lease)).Where(w => w != null).ToList();
            var candidates = raising.Count > 0 ? raising : _waiting.Take(1).ToList();
            var next = candidates.Find(w => w.Total - w.Lease.Held <= capacity - held);
            if (next == null) {
                if (_open.Exists(lease => lease.Held > 0 && !_waiting.Exists(w => w.Lease == lease))) return; // Something runs and will give its memory back.
                next = candidates[0];
                if (!next.Lease.Reported) {
                    next.Lease.Reported = true;
                    _warn?.Invoke($"{next.Lease.What} needs about {Text(next.Total)}, more than the {Text(capacity)} that may be used; it runs while everything else waits.");
                }
            }
            next.Lease.Held = next.Total;
            _waiting.Remove(next);
            next.Granted.TrySetResult();
        }
    }

    /// <summary>A byte count for log lines, in GiB or MiB.</summary>
    internal static string Text(long bytes) => bytes >= 1L << 30
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)(1L << 30):0.0} GiB")
        : string.Create(CultureInfo.InvariantCulture, $"{Math.Max(0, bytes) >> 20} MiB");

    /// <summary>
    /// The memory this process may use now: what the system has free plus what the process already holds, and never more than the runtime's own limit
    /// (physical memory, or a container's limit). Read at each decision, so other programs' use counts.
    /// </summary>
    internal static long MeasureAvailable() {
        long limit = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (!OperatingSystem.IsLinux()) return limit;
        try {
            foreach (string line in File.ReadLines("/proc/meminfo"))
                if (ParseAvailable(line) is long free) return limit > 0 ? Math.Min(limit, free + Environment.WorkingSet) : free + Environment.WorkingSet;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return limit;
    }

    /// <summary>The memory this process could have with nothing else running: the runtime's own limit, which is the physical memory or, in a container with a memory
    /// limit, what the runtime takes of it for the managed heap (75 percent unless configured). Swap does not count.</summary>
    internal static long MeasureTotal() => GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;

    /// <summary>The bytes of a <c>/proc/meminfo</c> <c>MemAvailable</c> line, or null for any other line.</summary>
    internal static long? ParseAvailable(string line) {
        const string name = "MemAvailable:";
        if (!line.StartsWith(name, StringComparison.Ordinal)) return null;
        var parts = line[name.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && parts[1] == "kB" && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long kilobytes)
            ? kilobytes * 1024 : null;
    }
}
