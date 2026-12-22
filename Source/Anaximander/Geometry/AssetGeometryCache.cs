using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.Geometry;

/// <summary>
/// The calling render's view of the private processed store for geometry. A stored variant is served (and registered as used)
/// before the cache misses to an upstream read; a variant produced by a flight is registered only for a caller that is still
/// waiting. Only the memory-hit <c>Use</c> is called under the cache's lock; <c>TryGet</c> and the post-flight <c>Use</c> run outside
/// it. The lock order is always the cache's lock, then the scope's, so an implementation must not call back into the cache.
/// </summary>
internal interface IGeometryScope {
    /// <summary>A stored variant for the key, registering its use; false is a miss (an absent variant is never an omission).</summary>
    bool TryGet(AssetGeometryCache.Key key, out GeometryMesh mesh);
    /// <summary>Registers a variant a completed render used.</summary>
    void Use(AssetGeometryCache.Key key, GeometryMesh mesh);
}

/// <summary>
/// Bounded LRU of immutable sculpt and mesh geometry. Sculpt keys are asset id plus type/mirror/invert plus grid detail
/// (<see cref="SculptMesher.DetailSides"/>); mesh keys (sculpt type 5) are the asset id plus the quantized simplification
/// detail (<see cref="MeshSimplifier.DetailTriangles"/>), with mirror/invert normalized away because those modifiers are
/// applied per prim instance (<see cref="MeshGeometryBuilder.ApplyModifiers"/>) and never mutate a cached mesh. One load
/// and mesh build per key is in flight. Only successful meshes are retained: missing, malformed, unsupported,
/// cancelled and failed loads are never memoized, so the next caller retries from scratch.
/// </summary>
internal sealed class AssetGeometryCache {
    internal const int DefaultCapacity = 256;

    /// <summary>
    /// Cache identity: the sculpt reference and the quantized detail. For types 1-4 the detail is the grid sides per axis; for a
    /// mesh (type 5, flags always false) it is the index into <see cref="MeshSimplifier.DetailTriangles"/>.
    /// </summary>
    internal readonly record struct Key(SculptReference Reference, int Sides);

    // Live and Abandoned change only under _gate. A flight is abandoned, and unpublished from _flights, in the
    // same critical section that drops its last waiter, so a joiner either finds a flight that still has a
    // waiter or starts a fresh one; it can never inherit a cancellation that is about to be issued.
    private sealed class Flight {
        internal readonly CancellationTokenSource Cancellation = new();
        internal Task<GeometryMesh> Task;
        internal int Live;
        internal bool Abandoned;
    }

    private readonly object _gate = new();
    private readonly Dictionary<Key, (GeometryMesh Mesh, LinkedListNode<Key> Node)> _meshes = new();
    private readonly LinkedList<Key> _lru = new();
    private readonly Dictionary<Key, Flight> _flights = new();
    private readonly Func<Guid, CancellationToken, Task<DecodedTexture>> _loadMap;
    private readonly Func<Guid, int, CancellationToken, Task<GeometryMesh>> _loadMesh;
    private readonly int _capacity;
    private readonly Func<IGeometryScope> _scope;

    /// <param name="loadMap">
    /// Returns the decoded sculpt map, null when the asset is missing or not a usable map, and throws for
    /// transport, deadline or deployment failures. Its token is cancelled when every waiter has left.
    /// </param>
    internal AssetGeometryCache(Func<Guid, CancellationToken, Task<DecodedTexture>> loadMap, int capacity = DefaultCapacity)
        : this(loadMap, null, capacity) { }

    /// <param name="loadMesh">
    /// Returns the simplified mesh for an asset at a mesh detail index, null when the asset is missing or unusable, and throws
    /// for transport and deadline failures. Its token is cancelled when every waiter has left. Null disables mesh requests.
    /// </param>
    internal AssetGeometryCache(Func<Guid, CancellationToken, Task<DecodedTexture>> loadMap,
            Func<Guid, int, CancellationToken, Task<GeometryMesh>> loadMesh, int capacity = DefaultCapacity,
            Func<IGeometryScope> scope = null) {
        ArgumentNullException.ThrowIfNull(loadMap);
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity));
        _loadMap = loadMap; _loadMesh = loadMesh; _capacity = capacity; _scope = scope;
    }

    internal int CachedCount { get { lock (_gate) return _meshes.Count; } }
    internal int PendingCount { get { lock (_gate) return _flights.Count; } }

    /// <summary>Test seam: runs after the last waiter left (flight already abandoned) and before it is cancelled.</summary>
    internal Action<SculptReference> AfterLastWaiterLeft;

    /// <summary>The mesh for a sculpt reference at a quantized grid detail, or null when the sculpt must be omitted.</summary>
    internal Task<GeometryMesh> GetSculptAsync(SculptReference reference, CancellationToken cancellationToken = default) =>
        GetSculptAsync(reference, SculptMesher.MaximumSides, cancellationToken);

    /// <inheritdoc cref="GetSculptAsync(SculptReference, CancellationToken)"/>
    internal async Task<GeometryMesh> GetSculptAsync(SculptReference reference, int sides, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SculptMesher.IsDetail(sides)) throw new ArgumentOutOfRangeException(nameof(sides));
        // Mesh references (type 5) have their own entry point (GetMeshAsync); unknown types are never guessed to be planes.
        if (reference.Type is < SculptMesher.Sphere or > SculptMesher.Cylinder || reference.Asset == Guid.Empty) return null;

        return await GetAsync(new Key(reference, sides), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The simplified high-LOD mesh of a type 5 sculpt reference at a quantized detail (<see cref="MeshSimplifier.DetailForFootprint"/>),
    /// or null when the prim must be omitted. The same immutable instance is returned for every flag combination.
    /// </summary>
    internal async Task<GeometryMesh> GetMeshAsync(Guid asset, int detail, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)detail > (uint)MeshSimplifier.BakeDetail) throw new ArgumentOutOfRangeException(nameof(detail));
        if (asset == Guid.Empty || _loadMesh == null) return null;
        return await GetAsync(new Key(new SculptReference(asset, MeshType, false, false), detail), cancellationToken).ConfigureAwait(false);
    }

    internal const byte MeshType = 5;

    private async Task<GeometryMesh> GetAsync(Key key, CancellationToken cancellationToken) {
        // Read on the caller's context: shared flights below run without any ambient render scope. The 3D bake's mesh tier is never stored
        // with the region (ADR 0060): it may exceed the stored payload's bounds, and 2D never reads it. Neither is the sculpt grid of unlimited
        // detail, which the stored format does not know (ADR 0091).
        bool unstored = key.Reference.Type == MeshType ? key.Sides == MeshSimplifier.BakeDetail : key.Sides == SculptMesher.FinestSides;
        var scope = unstored ? null : _scope?.Invoke();
        if (scope != null && scope.TryGet(key, out var stored)) {
            lock (_gate) Remember(key, stored);
            return stored;
        }
        Flight flight;
        bool bake = AssetMisses.InBake; // Read on the caller's flow: the flight below runs without it.
        lock (_gate) {
            if (Touch(key, out var cachedMesh)) {
                scope?.Use(key, cachedMesh);
                return cachedMesh;
            }
            if (!_flights.TryGetValue(key, out flight)) {
                flight = new Flight();
                var started = flight;
                // Start outside the caller's execution context so no ambient scope leaks into shared work.
                using (ExecutionContext.SuppressFlow()) started.Task = Task.Run(() => LoadAsync(key, started, bake));
                _flights[key] = started;
                _ = started.Task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            ++flight.Live;
        }

        // The last waiter to leave abandons and cancels shared work nobody can use any more. A concurrent
        // caller keeps it alive; a caller arriving after the abandonment starts a fresh flight.
        var waiter = new Waiter(key, flight);
        using var registration = cancellationToken.Register(() => Leave(waiter, cancelIfLast: true));
        try {
            var mesh = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Only a caller still waiting registers the value as used by its render; a late read never does.
            if (mesh != null) scope?.Use(key, mesh);
            // Missing or unusable: the 3D bake's reuse record lists the read, to repeat it before a reuse (ADR 0060).
            else if (key.Reference.Type == MeshType) AssetMisses.Note(AssetMissKind.Mesh, key.Reference.Asset, key.Sides);
            else AssetMisses.Note(AssetMissKind.Sculpt, key.Reference.Asset,
                AssetMiss.SculptArg(key.Reference.Type, key.Reference.Mirror, key.Reference.Invert, key.Sides));
            return mesh;
        }
        finally { Leave(waiter, cancelIfLast: !flight.Task.IsCompleted); }
    }

    private sealed class Waiter(Key key, Flight flight) {
        internal readonly Key Key = key;
        internal readonly Flight Flight = flight;
        internal int Left;
    }

    private void Leave(Waiter waiter, bool cancelIfLast) {
        if (Interlocked.Exchange(ref waiter.Left, 1) != 0) return;
        bool abandon;
        lock (_gate) {
            abandon = --waiter.Flight.Live == 0 && cancelIfLast;
            if (abandon) {
                waiter.Flight.Abandoned = true;
                if (_flights.TryGetValue(waiter.Key, out var current) && current == waiter.Flight) _flights.Remove(waiter.Key);
            }
        }
        if (!abandon) return;
        AfterLastWaiterLeft?.Invoke(waiter.Key.Reference);
        waiter.Flight.Cancellation.Cancel();
    }

    private async Task<GeometryMesh> LoadAsync(Key key, Flight flight, bool bake) {
        if (bake) AssetMisses.MarkBakeRead();
        try {
            GeometryMesh mesh;
            if (key.Reference.Type == MeshType) mesh = await _loadMesh(key.Reference.Asset, key.Sides, flight.Cancellation.Token).ConfigureAwait(false);
            else {
                var map = await _loadMap(key.Reference.Asset, flight.Cancellation.Token).ConfigureAwait(false);
                if (map == null) return null;
                mesh = SculptMesher.Build(key.Reference, map, key.Sides, flight.Cancellation.Token);
            }
            if (mesh == null) return null;
            flight.Cancellation.Token.ThrowIfCancellationRequested();
            lock (_gate) Remember(key, mesh);
            return mesh;
        }
        finally {
            lock (_gate) if (_flights.TryGetValue(key, out var current) && current == flight) _flights.Remove(key);
        }
    }

    /// <summary>
    /// The 3D bake's mesh tier (ADR 0060) is kept apart from the 2D entries, bounded by its total triangles rather than a count:
    /// a bake-tier mesh can be up to the parser's 131,072 triangles, so it never evicts 2D entries and its retention stays bounded.
    /// </summary>
    internal const int BakeTierTriangles = 1_048_576;
    private readonly Dictionary<Key, (GeometryMesh Mesh, LinkedListNode<Key> Node)> _bakeMeshes = new();
    private readonly LinkedList<Key> _bakeLru = new();
    private long _bakeTriangles;

    private static bool IsBakeTier(Key key) => key.Reference.Type == MeshType && key.Sides == MeshSimplifier.BakeDetail;

    /// <summary>Tests only: the bake-tier entries and their triangles.</summary>
    internal (int Count, long Triangles) BakeTierCached { get { lock (_gate) return (_bakeMeshes.Count, _bakeTriangles); } }

    // Called under _gate: a cached mesh, moved to the front of its LRU.
    private bool Touch(Key key, out GeometryMesh mesh) {
        var (meshes, lru) = IsBakeTier(key) ? (_bakeMeshes, _bakeLru) : (_meshes, _lru);
        if (!meshes.TryGetValue(key, out var cached)) { mesh = null; return false; }
        lru.Remove(cached.Node); lru.AddFirst(cached.Node);
        mesh = cached.Mesh;
        return true;
    }

    // Called under _gate.
    private void Remember(Key key, GeometryMesh mesh) {
        if (IsBakeTier(key)) {
            if (_bakeMeshes.Remove(key, out var old)) { _bakeLru.Remove(old.Node); _bakeTriangles -= old.Mesh.Triangles.Length; }
            if (mesh.Triangles.Length > BakeTierTriangles) return;
            _bakeMeshes.Add(key, (mesh, _bakeLru.AddFirst(key)));
            _bakeTriangles += mesh.Triangles.Length;
            while (_bakeTriangles > BakeTierTriangles) {
                var last = _bakeLru.Last.Value;
                _bakeTriangles -= _bakeMeshes[last].Mesh.Triangles.Length;
                _bakeMeshes.Remove(last); _bakeLru.RemoveLast();
            }
            return;
        }
        if (_meshes.Remove(key, out var existing)) _lru.Remove(existing.Node);
        _meshes.Add(key, (mesh, _lru.AddFirst(key)));
        if (_meshes.Count > _capacity) { _meshes.Remove(_lru.Last.Value); _lru.RemoveLast(); }
    }
}
