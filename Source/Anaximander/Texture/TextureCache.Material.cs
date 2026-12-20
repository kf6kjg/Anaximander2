using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander;

/// <summary>How a material asset read came out (ADR 0083).</summary>
internal enum PbrMaterialStatus {
    /// <summary>The asset is Halcyon's canonical material document and <see cref="PbrMaterialResult.Values"/> holds it.</summary>
    Ok,
    /// <summary>The asset store has no such asset. Never memoized: a later read may find it.</summary>
    Missing,
    /// <summary>The asset is not a material (another asset type), or it is not Halcyon's canonical form: the face that names it is omitted.</summary>
    Malformed,
}

internal readonly record struct PbrMaterialResult(PbrMaterialStatus Status, PbrMaterialValues Values, string Reason);

// Material assets (type 57) are small glTF documents, read through the cache's own asset reader, deadline and stop token exactly like the
// default day cycle (ADR 0066) and never decoded as a texture. The reader accepts only Halcyon's canonical form (PbrMaterialDocument).
// Durable store: the region scope serves a stored checked material first and retains every material a completed render used
// (processed kind ProcessedKinds.PbrMaterial); a bounded LRU keeps checked materials in memory. Only Ok results are kept anywhere; the raw
// document is never persisted.
public sealed partial class TextureCache {
    private readonly Dictionary<Guid, (PbrMaterialValues Values, LinkedListNode<Guid> Node)> _materials = new();
    private readonly LinkedList<Guid> _materialLru = new();
    private int _materialCapacity = 1024;

    /// <summary>Most checked materials kept in memory (least recently used evicted; each a few hundred bytes). Tests may lower it.</summary>
    internal int MaterialCapacity {
        get { lock (_gate) return _materialCapacity; }
        set {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (_gate) {
                _materialCapacity = value;
                while (_materials.Count > _materialCapacity) { _materials.Remove(_materialLru.Last.Value); _materialLru.RemoveLast(); }
            }
        }
    }

    internal int CachedMaterialCount { get { lock (_gate) return _materials.Count; } }

    /// <summary>
    /// Reads and checks a PBR material asset. A missing asset is <see cref="PbrMaterialStatus.Missing"/>; an asset of another type, or one that
    /// is not Halcyon's canonical document, is <see cref="PbrMaterialStatus.Malformed"/> with a fixed reason. Transport failures, the read
    /// deadline (<see cref="TimeoutException"/>) and cancellation throw, as for every asset (ADR 0024). A checked material comes from the
    /// calling render's processed store or memory first; one read here is kept in memory and, once the caller has it, registered with the
    /// caller's region scope. Neither a miss nor a malformed asset is kept. The values returned are shared: callers never change them
    /// (<see cref="PbrMaterialMerge.Apply"/> copies).
    /// </summary>
    internal async Task<PbrMaterialResult> GetMaterialAsync(Guid id, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        if (id == Guid.Empty) return new PbrMaterialResult(PbrMaterialStatus.Missing, null, "the material id is null");
        var scope = _regionScope.Value;
        if (scope != null && scope.TryGetMaterial(id, out var stored)) {
            lock (_gate) {
                ObjectDisposedException.ThrowIf(_disposal != null, this);
                RememberMaterial(id, stored);
            }
            return new PbrMaterialResult(PbrMaterialStatus.Ok, stored, null);
        }
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_materials.TryGetValue(id, out var cached)) {
                _materialLru.Remove(cached.Node); _materialLru.AddFirst(cached.Node);
                scope?.UseMaterial(id, cached.Values);
                return new PbrMaterialResult(PbrMaterialStatus.Ok, cached.Values, null);
            }
        }
        var asset = await GetAssetBytesIfPresentAsync(id, cancellationToken).ConfigureAwait(false);
        if (asset is not { } found) return new PbrMaterialResult(PbrMaterialStatus.Missing, null, "the asset store has no such asset");
        if (found.Type != PbrMaterialDocument.AssetType) return new PbrMaterialResult(PbrMaterialStatus.Malformed, null, "the asset is not a material");
        if (!PbrMaterialDocument.TryRead(found.Bytes, out var values, out var reason)) return new PbrMaterialResult(PbrMaterialStatus.Malformed, null, reason);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            RememberMaterial(id, values);
        }
        // Only a caller still waiting registers the material as used by its render.
        scope?.UseMaterial(id, values);
        return new PbrMaterialResult(PbrMaterialStatus.Ok, values, null);
    }

    // Called under _gate.
    private void RememberMaterial(Guid id, PbrMaterialValues values) {
        if (_materials.TryGetValue(id, out var existing)) { _materialLru.Remove(existing.Node); _materials.Remove(id); }
        _materials.Add(id, (values, _materialLru.AddFirst(id)));
        while (_materials.Count > _materialCapacity) { _materials.Remove(_materialLru.Last.Value); _materialLru.RemoveLast(); }
    }
}
