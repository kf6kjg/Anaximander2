using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Geometry;
using Chattel.Stratus;

namespace Anaximander;

// Mesh assets (type 49) are geometry, not color. This partial reuses the cache's asset reader, read/decode deadline,
// stop token, decoder semaphore and raw-persistence authority rules exactly as TextureCache.Sculpt.cs does, but never
// produces or retains a Texture or processed color summary. Parsing, inflating and simplification run inside one
// decoder slot, with cancellation and limits checked inside the work. Misses, malformed, unsupported, over-limit and
// failed meshes are never memoized and never persisted.
public sealed partial class TextureCache {
    /// <summary>Asset type of an uploaded mesh (LibreMetaverse AssetType.Mesh). The sculpt entry's type 5 is a different number.</summary>
    internal const sbyte MeshAssetType = 49;

    // One flight per (asset, detail). A flight whose last waiter leaves is cancelled and unpublished in the same critical
    // section, so a later caller starts a fresh one and can never inherit that cancellation. Abandoned flights stay in the
    // running set until they finish, so disposal still drains them before the semaphore and stop source go away.
    private sealed class MeshFlight {
        internal Task<GeometryMesh> Task;
        internal readonly List<CancellationToken> Waiters = new();
        internal readonly CancellationTokenSource Abandon = new();
    }

    private readonly Dictionary<(Guid Id, int Detail), MeshFlight> _meshFlights = new();
    private readonly HashSet<MeshFlight> _runningMeshFlights = new();

    /// <summary>Limits for mesh parsing and simplification: the ones without an output budget with a cell size asked for (ADR 0091), set once before the
    /// first read. Tests may lower them (never above the contract maxima).</summary>
    internal MeshLimits MeshLimits { get; set; } = MeshLimits.Default;

    /// <summary>Mesh loads currently reading, parsing or simplifying (including abandoned ones still winding down).</summary>
    internal int PendingMeshCount { get { lock (_gate) return _runningMeshFlights.Count; } }

    /// <summary>
    /// Completes when every mesh load that was in flight at the call has finished. DisposeAsync cancels the loads through
    /// the shared stop token and FinishDisposalAsync awaits this before the decoder semaphore and stop source are disposed.
    /// </summary>
    internal Task DrainMeshesAsync() {
        Task[] flights;
        lock (_gate) flights = _runningMeshFlights.Select(flight => flight.Task).ToArray();
        return Task.WhenAll(flights.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }

    /// <summary>
    /// Reads a mesh asset and returns its simplified high LOD at a quantized detail
    /// (<see cref="MeshSimplifier.DetailForFootprint"/>), or null when the asset is missing, not a mesh, or invalid,
    /// unsupported, over a limit or not boundable. A null is never remembered. Transport failures, the read/decode
    /// deadline and cancellation throw. Caller cancellation does not cancel other callers' shared work; when the LAST waiter
    /// leaves, the flight is cancelled and unpublished. Only a live waiter at the persistence boundary can
    /// authorize raw persistence of the asset.
    /// </summary>
    internal async Task<GeometryMesh> GetMeshAsync(Guid id, int detail, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)detail > (uint)MeshSimplifier.BakeDetail) throw new ArgumentOutOfRangeException(nameof(detail));
        MeshFlight flight;
        var key = (id, detail);
        bool bake = AssetMisses.InBake; // Read on the caller's flow: the flight below runs without it.
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (id == Guid.Empty) return null;
            if (!_meshFlights.TryGetValue(key, out flight)) {
                var created = flight = new MeshFlight();
                var limits = MeshLimits;
                using (ExecutionContext.SuppressFlow()) created.Task = Task.Run(() => LoadMeshAsync(id, detail, limits, created, bake));
                _meshFlights.Add(key, created);
                _runningMeshFlights.Add(created);
                _ = created.Task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            flight.Waiters.Add(cancellationToken);
        }
        try {
            var mesh = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return mesh;
        }
        finally {
            bool abandon;
            lock (_gate) {
                flight.Waiters.Remove(cancellationToken);
                abandon = flight.Waiters.Count == 0 && !flight.Task.IsCompleted;
                if (abandon && _meshFlights.TryGetValue(key, out var current) && current == flight) _meshFlights.Remove(key);
            }
            // Nobody can use the result or authorize its persistence any more: stop the work and free the decoder slot.
            if (abandon) flight.Abandon.Cancel();
        }
    }

    private async Task<GeometryMesh> LoadMeshAsync(Guid id, int detail, MeshLimits limits, MeshFlight flight, bool bake) {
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
            if (asset.Type != MeshAssetType || asset.Data == null || asset.Data.Length == 0 || asset.Data.Length > limits.MaxAssetBytes) return null;
            await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
            try {
                ct.ThrowIfCancellationRequested();
                var log = log4net.LogManager.GetLogger(typeof(TextureCache));
                GeometryMesh mesh;
                try {
                    var parsed = MeshAssetParser.Parse(asset.Data, limits, ct);
                    if (!parsed.Ok) {
                        log.Warn($"Mesh {id} was rejected ({parsed.Status}: {parsed.Detail}); omitting the prim without caching the failure.");
                        return null;
                    }
                    var simplified = MeshSimplifier.Simplify(parsed.Mesh, detail, limits, ct, out var status);
                    if (simplified == null) {
                        log.Warn($"Mesh {id} cannot be bounded ({status}); omitting the prim without caching the failure.");
                        return null;
                    }
                    mesh = MeshGeometryBuilder.Build(simplified);
                }
                catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException) {
                    // Hostile bytes must never fail a whole tile through an unforeseen defect in the parser: omit and log.
                    log.Warn($"Mesh {id} could not be processed; omitting the prim without caching the failure.", error);
                    return null;
                }
                ct.ThrowIfCancellationRequested();
                // Only a live caller may authorize raw persistence. A late read whose every waiter has
                // cancelled (or whose cache is stopping) is discarded and never reaches local storage.
                lock (_gate) {
                    ct.ThrowIfCancellationRequested();
                    if (waiters.Any(waiter => !waiter.IsCancellationRequested)) _persist?.Invoke(asset);
                }
                return mesh;
            }
            finally { ReleaseDecoder(bake); }
        }
        catch (OperationCanceledException error) when (!_stop.IsCancellationRequested && !flight.Abandon.IsCancellationRequested) {
            throw new TimeoutException($"Mesh {id} exceeded its {_readTimeout} read/decode deadline.", error);
        }
        finally {
            lock (_gate) {
                if (_meshFlights.TryGetValue((id, detail), out var current) && current == flight) _meshFlights.Remove((id, detail));
                _runningMeshFlights.Remove(flight);
            }
        }
    }
}
