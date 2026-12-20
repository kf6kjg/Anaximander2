using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chattel.Stratus;

namespace Anaximander;

// Terrain detail chains (ADR 0065): a terrain slot's texture with mips up to 64 per axis, for the environments-enabled
// terrain pass's detail textures. Prim textures keep their 32-per-axis summaries in the main LRU; a texture used both ways is decoded once
// for each. This partial reuses the cache's asset reader, read/decode deadline, stop token, shared decoder semaphore (and the 3D bake's
// share of it) and waiter-based raw-persistence authority exactly as TextureCache.Mask.cs does. Only successes enter the bounded LRU; a
// missing asset, a decode failure, cancellation or timeout is never memoized.
//
// Durable store: the region scope (TextureCache.Region.cs) serves stored chains first and retains every chain a completed render used
// (processed kind ProcessedKinds.TerrainDetail).
public sealed partial class TextureCache {
    private readonly Dictionary<Guid, (Texture Texture, LinkedListNode<Guid> Node)> _details = new();
    private readonly LinkedList<Guid> _detailLru = new();
    // One flight per asset. A flight whose last waiter leaves is cancelled and unpublished in the same critical section, so a later caller
    // starts a fresh one and never inherits that cancellation. Abandoned flights stay in the running set until they finish, so disposal
    // still drains them before the semaphore and stop source go away.
    private sealed class DetailFlight {
        internal Task<Texture> Task;
        internal readonly List<CancellationToken> Waiters = new();
        internal readonly CancellationTokenSource Abandon = new();
    }
    private readonly Dictionary<Guid, DetailFlight> _detailFlights = new();
    private readonly HashSet<DetailFlight> _runningDetailFlights = new();
    private int _detailCapacity = 256;

    /// <summary>Most terrain detail chains kept in memory (least recently used evicted; each at most about 22 KB). Tests may lower it.</summary>
    internal int DetailCapacity {
        get { lock (_gate) return _detailCapacity; }
        set {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (_gate) {
                _detailCapacity = value;
                while (_details.Count > _detailCapacity) { _details.Remove(_detailLru.Last.Value); _detailLru.RemoveLast(); }
            }
        }
    }

    internal int CachedDetailCount { get { lock (_gate) return _details.Count; } }

    /// <summary>Terrain detail loads currently reading or decoding.</summary>
    internal int PendingDetailCount { get { lock (_gate) return _runningDetailFlights.Count; } }

    /// <summary>Completes when every terrain detail load in flight at the call has finished (disposal awaits it).</summary>
    internal Task DrainDetailsAsync() {
        Task[] flights;
        lock (_gate) flights = _runningDetailFlights.Select(flight => flight.Task).ToArray();
        return Task.WhenAll(flights.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }

    /// <summary>
    /// The detail chain of terrain texture <paramref name="id"/>, or a 1 x 1 <paramref name="fallback"/> when the id is empty or the asset is
    /// missing (noted for the 3D bake's reuse record, as <see cref="GetAsync"/> does). A texture that cannot be decoded throws
    /// <see cref="TextureDecodeException"/>. Neither is remembered. Transport failures, the read/decode deadline and cancellation throw.
    /// Caller cancellation never cancels another waiter's shared work, and only a live waiter at the persistence boundary can authorize raw
    /// persistence of the asset.
    /// </summary>
    internal async Task<Texture> GetTerrainDetailAsync(Guid id, Color fallback, CancellationToken cancellationToken = default) {
        var texture = await GetTerrainDetailIfPresentAsync(id, cancellationToken).ConfigureAwait(false);
        if (texture != null) return texture;
        AssetMisses.Note(AssetMissKind.Texture, id);
        return new Texture(fallback);
    }

    /// <summary>
    /// As <see cref="GetTerrainDetailAsync"/>, but null when the id is null or the asset is missing (nothing is noted: the caller notes its own
    /// miss). The same alpha-ignored chain is a PBR <c>OPAQUE</c> face's base colour (ADR 0083), whose texture alpha the viewer
    /// ignores entirely, and a PBR data texture's chain (metallic-roughness, emissive, normal). <paramref name="forPbr"/> says a PBR face asks:
    /// the stored chain is then droppable under the store's limits, which a terrain slot's never is.
    /// </summary>
    internal async Task<Texture> GetTerrainDetailIfPresentAsync(Guid id, CancellationToken cancellationToken, bool forPbr = false) {
        cancellationToken.ThrowIfCancellationRequested();
        DetailFlight flight;
        bool bake = AssetMisses.InBake; // Read on the caller's flow: the flight below runs without it.
        var scope = _regionScope.Value;
        if (scope != null && scope.TryGetDetail(id, out var stored, forPbr)) {
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposal != null, this);
                RememberDetail(id, stored);
            }
            return stored;
        }
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (id == Guid.Empty) return null;
            if (_details.TryGetValue(id, out var cached)) {
                _detailLru.Remove(cached.Node); _detailLru.AddFirst(cached.Node);
                scope?.UseDetail(id, cached.Texture, forPbr);
                return cached.Texture;
            }
            if (!_detailFlights.TryGetValue(id, out flight)) {
                var created = flight = new DetailFlight();
                using (ExecutionContext.SuppressFlow()) created.Task = Task.Run(() => LoadDetailAsync(id, created, bake));
                _detailFlights.Add(id, created);
                _runningDetailFlights.Add(created);
                _ = created.Task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            flight.Waiters.Add(cancellationToken);
        }
        try {
            var texture = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Only a caller still waiting registers the chain as used by its render; a late read never does.
            if (texture != null) scope?.UseDetail(id, texture, forPbr);
            return texture;
        }
        finally {
            bool abandon;
            lock (_gate) {
                flight.Waiters.Remove(cancellationToken);
                abandon = flight.Waiters.Count == 0 && !flight.Task.IsCompleted;
                if (abandon && _detailFlights.TryGetValue(id, out var current) && current == flight) _detailFlights.Remove(id);
            }
            // Nobody can use the result or authorize its persistence any more: stop the work and free the decoder slot.
            if (abandon) flight.Abandon.Cancel();
        }
    }

    private async Task<Texture> LoadDetailAsync(Guid id, DetailFlight flight, bool bake) {
        var waiters = flight.Waiters;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, flight.Abandon.Token);
        deadline.CancelAfter(_readTimeout);
        var ct = deadline.Token;
        try {
            Task<StratusAsset> read = Task.Run(() => _read(id, ct));
            _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            var asset = await read.WaitAsync(ct).ConfigureAwait(false);
            if (asset == null) return null; // Never memoize misses or the caller's fallback.
            await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
            Texture texture;
            try {
                ct.ThrowIfCancellationRequested();
                texture = ViewerTerrain.TerrainDetail.FromAsset(asset, ct);
                ct.ThrowIfCancellationRequested();
                // Only a live caller may authorize raw persistence. A late read whose every waiter has cancelled (or whose cache is
                // stopping) may seed memory below but never reaches local storage.
                lock (_gate) {
                    ct.ThrowIfCancellationRequested();
                    if (waiters.Any(waiter => !waiter.IsCancellationRequested)) _persist?.Invoke(asset);
                }
            }
            finally { ReleaseDecoder(bake); }
            lock (_gate) {
                ct.ThrowIfCancellationRequested();
                RememberDetail(id, texture);
            }
            return texture;
        }
        catch (OperationCanceledException error) when (!_stop.IsCancellationRequested && !flight.Abandon.IsCancellationRequested) {
            throw new TimeoutException($"Terrain detail of texture {id} exceeded its {_readTimeout} read/decode deadline.", error);
        }
        finally {
            lock (_gate) {
                if (_detailFlights.TryGetValue(id, out var current) && current == flight) _detailFlights.Remove(id);
                _runningDetailFlights.Remove(flight);
            }
        }
    }

    // Called under _gate.
    private void RememberDetail(Guid id, Texture texture) {
        if (_details.TryGetValue(id, out var existing)) { _detailLru.Remove(existing.Node); _details.Remove(id); }
        _details.Add(id, (texture, _detailLru.AddFirst(id)));
        while (_details.Count > _detailCapacity) { _details.Remove(_detailLru.Last.Value); _detailLru.RemoveLast(); }
    }
}
