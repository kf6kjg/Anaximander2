using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chattel.Stratus;

namespace Anaximander;

// Alpha-mask variants of a texture (ADR 0024/0027 and the step 5 material contract). A variant is built from a FULL-RESOLUTION
// decode through BoundedTextureDecoder (managed CoreJ2K, RGB under alpha 0 intact) and reduced over the original source texels
// by MaskVariantBuilder; averaged alpha, reduced decodes and Skia premultiplication are never involved. This partial reuses
// the cache's asset reader, read/decode deadline, stop token, shared decoder semaphore and waiter-based raw-persistence
// authority exactly as TextureCache.Sculpt.cs and TextureCache.Mesh.cs do. Only successes enter the bounded LRU; a missing
// asset, a decode failure, cancellation or timeout is never memoized.
//
// Durable store: the region scope (TextureCache.Region.cs) serves stored variants first and retains every variant a completed
// render used; MaskVariantCodec is the per-texture group payload (processed kind ProcessedKinds.MaskGroup).
public sealed partial class TextureCache {
    private readonly Dictionary<(Guid Id, byte Threshold), (MaskVariant Variant, LinkedListNode<(Guid Id, byte Threshold)> Node)> _masks = new();
    private readonly LinkedList<(Guid Id, byte Threshold)> _maskLru = new();
    // One flight per (asset, threshold). A flight whose last waiter leaves is cancelled and unpublished in the same critical
    // section, so a later caller starts a fresh one and never inherits that cancellation. Abandoned flights
    // stay in the running set until they finish, so disposal still drains them before the semaphore and stop source go away.
    private sealed class MaskFlight {
        internal Task<MaskVariant> Task;
        internal readonly List<CancellationToken> Waiters = new();
        internal readonly CancellationTokenSource Abandon = new();
    }
    private readonly Dictionary<(Guid Id, byte Threshold), MaskFlight> _maskFlights = new();
    private readonly HashSet<MaskFlight> _runningMaskFlights = new();
    private int _maskCapacity = 1024;

    /// <summary>Most mask variants kept in memory (least recently used evicted). Tests may lower it.</summary>
    internal int MaskCapacity {
        get { lock (_gate) return _maskCapacity; }
        set {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (_gate) {
                _maskCapacity = value;
                while (_masks.Count > _maskCapacity) { _masks.Remove(_maskLru.Last.Value); _maskLru.RemoveLast(); }
            }
        }
    }

    internal int CachedMaskCount { get { lock (_gate) return _masks.Count; } }

    /// <summary>Mask loads currently reading, decoding or reducing.</summary>
    internal int PendingMaskCount { get { lock (_gate) return _runningMaskFlights.Count; } }

    /// <summary>
    /// Completes when every mask load in flight at the call has finished. DisposeAsync cancels the loads through the
    /// shared stop token and FinishDisposalAsync awaits this before the decoder semaphore and stop source are disposed.
    /// </summary>
    internal Task DrainMasksAsync() {
        Task[] flights;
        lock (_gate) flights = _runningMaskFlights.Select(flight => flight.Task).ToArray();
        return Task.WhenAll(flights.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }

    /// <summary>
    /// The mask variant of <paramref name="id"/> for the effective alpha threshold (1..255: texels with alpha at or above it
    /// pass). Null when the asset is missing; a texture that cannot be decoded throws <see cref="TextureDecodeException"/>
    /// (the caller omits the face). Neither is remembered. Transport failures, the read/decode deadline and cancellation
    /// throw. Caller cancellation never cancels another waiter's shared work, and only a live waiter at the persistence
    /// boundary can authorize raw persistence of the asset.
    /// </summary>
    internal async Task<MaskVariant> GetMaskAsync(Guid id, byte threshold, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        if (threshold < 1) throw new ArgumentOutOfRangeException(nameof(threshold));
        MaskFlight flight;
        var key = (id, threshold);
        bool bake = AssetMisses.InBake; // Read on the caller's flow: the flight below runs without it.
        // Read on the caller's context: shared flights run without any ambient render scope.
        var scope = _regionScope.Value;
        // The private processed store first (like colors): a stored variant is served and registered as used, seeds the
        // memory LRU and never starts a flight or touches upstream. An absent threshold is a miss, not an omission.
        if (scope != null && scope.TryGetMask(id, threshold, out var stored)) {
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposal != null, this);
                RememberMask(id, stored);
            }
            return stored;
        }
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (id == Guid.Empty) return null;
            if (_masks.TryGetValue(key, out var cached)) {
                _maskLru.Remove(cached.Node); _maskLru.AddFirst(cached.Node);
                scope?.UseMask(id, cached.Variant);
                return cached.Variant;
            }
            if (!_maskFlights.TryGetValue(key, out flight)) {
                var created = flight = new MaskFlight();
                using (ExecutionContext.SuppressFlow()) created.Task = Task.Run(() => LoadMaskAsync(id, threshold, created, bake));
                _maskFlights.Add(key, created);
                _runningMaskFlights.Add(created);
                _ = created.Task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            flight.Waiters.Add(cancellationToken);
        }
        try {
            var variant = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Only a caller still waiting registers the variant as used by its render; a late read never does.
            if (variant != null) scope?.UseMask(id, variant);
            return variant;
        }
        finally {
            bool abandon;
            lock (_gate) {
                flight.Waiters.Remove(cancellationToken);
                abandon = flight.Waiters.Count == 0 && !flight.Task.IsCompleted;
                if (abandon && _maskFlights.TryGetValue(key, out var current) && current == flight) _maskFlights.Remove(key);
            }
            // Nobody can use the result or authorize its persistence any more: stop the work and free the decoder slot.
            if (abandon) flight.Abandon.Cancel();
        }
    }

    private async Task<MaskVariant> LoadMaskAsync(Guid id, byte threshold, MaskFlight flight, bool bake) {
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
            if (asset == null) return null; // Never memoize misses.
            await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
            MaskVariant variant;
            try {
                ct.ThrowIfCancellationRequested();
                try {
                    // Full resolution, as stored: the mask is reduced from the original texels, never from mips.
                    var decoded = BoundedTextureDecoder.Decode(asset, ct);
                    variant = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, threshold, ct);
                }
                catch (Exception error) when (error is not OutOfMemoryException && error is not OperationCanceledException) {
                    throw new TextureDecodeException(asset.Id, error);
                }
                ct.ThrowIfCancellationRequested();
                // Only a live caller may authorize raw persistence. A late read whose every waiter has cancelled
                // (or whose cache is stopping) may seed memory below but never reaches local storage.
                lock (_gate) {
                    ct.ThrowIfCancellationRequested();
                    if (waiters.Any(waiter => !waiter.IsCancellationRequested)) _persist?.Invoke(asset);
                }
            }
            finally { ReleaseDecoder(bake); }
            lock (_gate) {
                ct.ThrowIfCancellationRequested();
                RememberMask(id, variant);
            }
            return variant;
        }
        catch (OperationCanceledException error) when (!_stop.IsCancellationRequested && !flight.Abandon.IsCancellationRequested) {
            throw new TimeoutException($"Mask variant of texture {id} exceeded its {_readTimeout} read/decode deadline.", error);
        }
        finally {
            lock (_gate) {
                if (_maskFlights.TryGetValue((id, threshold), out var current) && current == flight) _maskFlights.Remove((id, threshold));
                _runningMaskFlights.Remove(flight);
            }
        }
    }

    // Called under _gate.
    private void RememberMask(Guid id, MaskVariant variant) {
        var key = (id, variant.Threshold);
        if (_masks.TryGetValue(key, out var existing)) { _maskLru.Remove(existing.Node); _masks.Remove(key); }
        _masks.Add(key, (variant, _maskLru.AddFirst(key)));
        while (_masks.Count > _maskCapacity) { _masks.Remove(_maskLru.Last.Value); _maskLru.RemoveLast(); }
    }
}
