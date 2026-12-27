using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DataReader {
    /// <summary>
    /// What was read of a region, for the regions around it that need the same rows (ADR 0100). A region is drawn from its own rows and those of its eight neighbours, so without this every
    /// region is read up to nine times in a run. Only while a <see cref="Scope"/> is open, and only for the regions it names; otherwise every read asks the database.
    /// </summary>
    public sealed class SharedRows {
        internal SharedRows() { }
        private volatile Scope _scope;

        /// <summary>
        /// Opens a scope for the regions that are about to be read, each of which must be reported by <see cref="Scope.Done"/>. A region's rows are kept until the last reader that needs them is done, so
        /// readers taken in order of place keep the fewest. One scope at a time.
        /// </summary>
        /// <param name="capacity">About how many bytes may be kept; what is read past it is read again by the next reader.</param>
        internal Scope Open(IEnumerable<Region> readers, CancellationToken cancellationToken, long capacity = Scope.DefaultCapacity) {
            var scope = new Scope(this, readers, capacity, cancellationToken);
            if (Interlocked.CompareExchange(ref _scope, scope, null) == null) return scope;
            scope.Discard();
            throw new InvalidOperationException("Rows are already being shared.");
        }

        /// <summary>The rows of one kind of one region. What is returned may be shared: the caller copies what it changes.</summary>
        /// <param name="weigh">About how many bytes a result holds; negative for one that is not to be kept.</param>
        internal Task<T> ReadAsync<T>(Region region, Func<CancellationToken, Task<T>> load, Func<T, long> weigh, CancellationToken cancellationToken) =>
            _scope is { } scope ? scope.ReadAsync(region.Id, load, weigh, cancellationToken) : load(cancellationToken);

        public sealed class Scope : IAsyncDisposable {
            internal const long DefaultCapacity = 256L << 20;
            private sealed class Entry { internal Task Load; internal long Weight; }

            private readonly SharedRows _owner;
            private readonly long _capacity;
            private readonly CancellationTokenSource _stop;
            private readonly object _gate = new();
            private readonly Dictionary<Guid, Guid[]> _needs = new();
            private readonly Dictionary<Guid, int> _uses = new();
            private readonly Dictionary<(Guid Region, Type Kind), Entry> _entries = new();
            private readonly HashSet<Task> _running = new();
            private long _held;

            internal Scope(SharedRows owner, IEnumerable<Region> readers, long capacity, CancellationToken cancellationToken) {
                _owner = owner;
                _capacity = capacity;
                _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                foreach (var reader in readers) {
                    var needs = (reader._adjacentRegions ?? []).Select(near => near.Id).Append(reader.Id).ToArray();
                    if (!_needs.TryAdd(reader.Id, needs)) continue;
                    foreach (var id in needs) _uses[id] = _uses.GetValueOrDefault(id) + 1;
                }
            }

            /// <summary>Tests only: how many results are kept, and about how many bytes they hold.</summary>
            internal (int Entries, long Bytes) Held { get { lock (_gate) return (_entries.Count, _held); } }

            /// <summary>A reader needs nothing more. Rows that no other reader needs are let go. Calling it again changes nothing.</summary>
            public void Done(Guid reader) {
                lock (_gate) {
                    if (!_needs.Remove(reader, out var needs)) return;
                    foreach (var id in needs) {
                        if (--_uses[id] > 0) continue;
                        _uses.Remove(id);
                        foreach (var key in _entries.Keys.Where(key => key.Region == id).ToArray()) Drop(key);
                    }
                }
            }

            internal async Task<T> ReadAsync<T>(Guid region, Func<CancellationToken, Task<T>> load, Func<T, long> weigh, CancellationToken cancellationToken) {
                cancellationToken.ThrowIfCancellationRequested();
                Task<T> rows = null;
                lock (_gate) {
                    if (_uses.ContainsKey(region)) {
                        var key = (region, typeof(T));
                        if (_entries.TryGetValue(key, out var known)) rows = (Task<T>)known.Load;
                        else {
                            // Under the scope's own token: a reader that gives up must not fail the others.
                            var entry = new Entry();
                            _entries.Add(key, entry);
                            entry.Load = rows = Task.Run(() => LoadAsync(key, entry, load, weigh));
                            _running.Add(rows);
                            rows.ContinueWith(done => { lock (_gate) _running.Remove(done); }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                        }
                    }
                }
                return await (rows?.WaitAsync(cancellationToken) ?? load(cancellationToken)).ConfigureAwait(false);
            }

            // Kept or let go before any reader sees the result, so that nobody is given a failure that is over.
            private async Task<T> LoadAsync<T>((Guid, Type) key, Entry entry, Func<CancellationToken, Task<T>> load, Func<T, long> weigh) {
                long weight = -1;
                try {
                    var rows = await load(_stop.Token).ConfigureAwait(false);
                    weight = weigh(rows);
                    return rows;
                }
                finally {
                    lock (_gate) {
                        if (_entries.TryGetValue(key, out var current) && current == entry) {
                            if (weight < 0 || _held + weight > _capacity) _entries.Remove(key);
                            else { entry.Weight = weight; _held += weight; }
                        }
                    }
                }
            }

            private void Drop((Guid, Type) key) { if (_entries.Remove(key, out var entry)) _held -= entry.Weight; }

            internal void Discard() => _stop.Dispose();

            /// <summary>Ends the sharing, and the reads that still run.</summary>
            public async ValueTask DisposeAsync() {
                if (Interlocked.CompareExchange(ref _owner._scope, null, this) != this) return;
                Task[] running;
                lock (_gate) { _needs.Clear(); _uses.Clear(); _entries.Clear(); _held = 0; running = _running.ToArray(); }
                await _stop.CancelAsync().ConfigureAwait(false);
                // Whoever waited for one has its error.
                await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                _stop.Dispose();
            }
        }
    }
}
