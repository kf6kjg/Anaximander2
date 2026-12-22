using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Anaximander.Geometry;

namespace Anaximander;

/// <summary>Processed-store entry kinds. One kind per immutable-asset family; every group value holds the used variants of one asset.</summary>
internal static class ProcessedKinds {
    /// <summary>Color texture summary (mip chain), keyed by texture id. Unchanged since processor version 2.</summary>
    internal const byte Color = 1;
    /// <summary>Sculpt geometry group (<see cref="SculptGeometryGroupCodec"/>), keyed by sculpt asset id.</summary>
    internal const byte SculptGroup = 2;
    /// <summary>Mesh geometry group (<see cref="MeshGeometryGroupCodec"/>), keyed by mesh asset id.</summary>
    internal const byte MeshGroup = 3;
    /// <summary>Alpha-mask variant group (<see cref="MaskVariantCodec"/>), keyed by texture id.</summary>
    internal const byte MaskGroup = 4;
    /// <summary>A terrain slot's detail chain (mips up to 64 per axis, <see cref="TextureSummaryCodec.EncodeDetail"/>), keyed by texture id (ADR 0065).</summary>
    internal const byte TerrainDetail = 5;
    /// <summary>
    /// A checked PBR material's values (<see cref="PbrMaterialCodec"/>, about 50 to 100 bytes), keyed by the material's asset id (ADR 0083).
    /// Never the document: only what <see cref="PbrMaterialDocument.TryRead"/> accepted.
    /// </summary>
    internal const byte PbrMaterial = 6;
}

public sealed partial class TextureCache {
    // Version 4: sculpt, mesh and mask-variant groups (kinds 2-4) joined the color summaries (kind 1). Version 5: the terrain
    // slots' detail chains, mips up to 64 per axis (kind 5, ADR 0065). Version 6: the checked PBR materials (kind 6,
    // ADR 0083); a PBR face's OPAQUE base colour reuses the kind 5 chains. Older files are ignored and recomputed, as for
    // every version change.
    internal const int ProcessorVersion = 6;
    /// <summary>
    /// The version of what the stored texture, geometry and mask values are (kinds 1 to 5), which the 3D structure reuse key names (ADR 0060).
    /// Raise it with <see cref="ProcessorVersion"/> whenever any of those values changes. Version 6 added kind 6 alone, which only a
    /// PBR face reads and the key's conditional PBR terms cover (ADR 0083), so it stays 5 and no region without a PBR face is
    /// baked again.
    /// </summary>
    internal const int ProcessedValuesVersion = 5;
    private readonly AsyncLocal<RegionScope> _regionScope = new();

    /// <summary>The calling render's region scope, or null. Read on the caller's context, never from shared background work.</summary>
    internal RegionScope CurrentScope => _regionScope.Value;

    // The calling render owns this scope. Shared background operations never add
    // entries; only a successfully completed caller wait can register a used value.
    internal RegionScope BeginRegion(ProcessedRegionStore store, Guid region, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var scope = new RegionScope(this, store, region, _regionScope.Value, ct);
        _regionScope.Value = scope;
        return scope;
    }

    /// <summary>
    /// Per-render view of the private processed store. It seeds from the region file (every entry validated; any invalid
    /// entry discards the whole file, so a render recomputes and never throws), serves requests before the in-memory cache
    /// reads upstream, and retains EVERY value the render used (immutable objects, so cache eviction cannot lose one).
    /// Commit writes exactly those used values: colors, plus one group per sculpt, mesh and mask-variant asset.
    /// <para>
    /// Memory bound. Loaded: the constructor decodes every entry of the region file, at most
    /// <see cref="RegionTable.MaxFileBytes"/> (32 MiB) of payload, to about 1.1x that in objects, held for the render. Retained: every
    /// DISTINCT value the render used, each bounded by its codec (sculpt variant at most about 20 KB, simplified mesh at most
    /// 630,800 bytes, mask variant at most 5,472 bytes), with the number of distinct assets bounded by the region's prims. Because
    /// sub-pixel sculpts and meshes cost no triangle share, that is not bounded by the share, so the estimated retained bytes are
    /// capped at <see cref="RetainedByteLimit"/> (128 MiB, four times the file limit): beyond it a value is simply not registered,
    /// so it is not stored this time and is recomputed next time. The cap is above what any committed file can hold, so it never
    /// changes a stored result that would otherwise have fit.
    /// </para>
    /// </summary>
    internal sealed class RegionScope : IDisposable, IGeometryScope {
        // Mirrors of RegionTable's private layout constants, verified against a real write by a unit test.
        internal const int FileOverheadBytes = 36 + 32, IndexRowBytes = 25, MaxEntries = 65_536;

        private readonly TextureCache _owner;
        private readonly ProcessedRegionStore _store;
        private readonly Guid _region;
        private readonly RegionScope _previous;
        private readonly Dictionary<Guid, Texture> _loaded = new();
        private readonly Dictionary<Guid, Texture> _loadedDetails = new();
        private readonly Dictionary<AssetGeometryCache.Key, GeometryMesh> _loadedGeometry = new();
        private readonly Dictionary<(Guid Id, byte Threshold), MaskVariant> _loadedMasks = new();
        private readonly Dictionary<Guid, PbrMaterialValues> _loadedMaterials = new();
        private readonly Dictionary<ProcessedAssetKey, byte[]> _used = new();
        private readonly Dictionary<AssetGeometryCache.Key, GeometryMesh> _usedGeometry = new();
        private readonly Dictionary<(Guid Id, byte Threshold), MaskVariant> _usedMasks = new();
        private bool _disposed;
        private long _retainedBytes;
        private bool _retainedLimitReported;

        /// <summary>Most estimated bytes of geometry and mask values this scope retains for commit. Tests may lower it.</summary>
        internal long RetainedByteLimit { get; set; } = 128L * 1024 * 1024;

        internal RegionScope(TextureCache owner, ProcessedRegionStore store, Guid region, RegionScope previous, CancellationToken ct) {
            _owner = owner; _store = store; _region = region; _previous = previous;
            if (store == null) return;
            try {
                foreach (var pair in store.Load(region, ProcessorVersion, ct)) {
                    switch (pair.Key.Kind) {
                        case ProcessedKinds.Color:
                            _loaded.Add(pair.Key.Id, TextureSummaryCodec.Decode(pair.Value));
                            break;
                        case ProcessedKinds.SculptGroup:
                            foreach (var (key, mesh) in SculptGeometryGroupCodec.Decode(pair.Value))
                                _loadedGeometry.Add(new AssetGeometryCache.Key(new SculptReference(pair.Key.Id, key.Type, key.Mirror, key.Invert), key.Sides), mesh);
                            break;
                        case ProcessedKinds.MeshGroup:
                            foreach (var (detail, mesh) in MeshGeometryGroupCodec.Decode(pair.Value))
                                _loadedGeometry.Add(new AssetGeometryCache.Key(new SculptReference(pair.Key.Id, AssetGeometryCache.MeshType, false, false), detail), mesh);
                            break;
                        case ProcessedKinds.MaskGroup:
                            foreach (var variant in MaskVariantCodec.Decode(pair.Value)) _loadedMasks.Add((pair.Key.Id, variant.Threshold), variant);
                            break;
                        case ProcessedKinds.TerrainDetail:
                            _loadedDetails.Add(pair.Key.Id, TextureSummaryCodec.DecodeDetail(pair.Value));
                            break;
                        case ProcessedKinds.PbrMaterial:
                            _loadedMaterials.Add(pair.Key.Id, PbrMaterialCodec.Decode(pair.Value));
                            break;
                        default: throw new InvalidDataException("Unknown processed asset kind.");
                    }
                }
            }
            catch (InvalidDataException) {
                // One bad entry makes the whole file untrustworthy: recompute everything, exactly as for colors.
                _loaded.Clear(); _loadedGeometry.Clear(); _loadedMasks.Clear(); _loadedDetails.Clear(); _loadedMaterials.Clear();
                log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Ignoring invalid processed texture and geometry data for {region}.");
            }
        }

        internal bool TryGet(Guid id, out Texture texture) {
            texture = null;
            if (_disposed || id == Guid.Empty || !_loaded.TryGetValue(id, out texture)) return false;
            Use(id, texture);
            return true;
        }

        internal void Use(Guid id, Texture texture) {
            if (_disposed || _store == null || id == Guid.Empty) return;
            var key = new ProcessedAssetKey(ProcessedKinds.Color, id);
            lock (_used) {
                if (_disposed || _used.ContainsKey(key)) return;
                // A value that cannot be encoded is not stored; it never fails the render that produced it.
                try { _used.Add(key, TextureSummaryCodec.Encode(texture)); }
                catch (InvalidDataException error) { log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Not storing color summary {id} for region {_region}: {error.Message}"); }
            }
        }

        // ---- Terrain detail chains (ADR 0065) -------------------------------------------------------------------------------------

        /// <summary>A stored terrain detail chain for the id (and registers its use), or false.</summary>
        internal bool TryGetDetail(Guid id, out Texture texture, bool forPbr = false) {
            texture = null;
            if (_disposed || id == Guid.Empty || !_loadedDetails.TryGetValue(id, out texture)) return false;
            UseDetail(id, texture, forPbr);
            return true;
        }

        // Kind 5 holds a terrain slot's chain (a legacy slot's, or a texture of a PBR terrain material set, ADR 0086: at most 16 a region, never dropped) and, since ADR 0083, one chain per distinct PBR base colour or
        // data texture (any number, droppable). An id any terrain slot used stays exempt even when a PBR face used it too.
        private readonly HashSet<Guid> _terrainDetails = new(), _pbrDetails = new();

        /// <summary>True when kind 5 entry <paramref name="id"/> was used by PBR faces only: the store may drop it, and the next render recomputes it.</summary>
        internal bool IsPbrOnlyDetail(Guid id) { lock (_used) return _pbrDetails.Contains(id) && !_terrainDetails.Contains(id); }

        internal void UseDetail(Guid id, Texture texture, bool forPbr = false) {
            if (_disposed || _store == null || id == Guid.Empty) return;
            var key = new ProcessedAssetKey(ProcessedKinds.TerrainDetail, id);
            lock (_used) {
                if (_disposed) return;
                (forPbr ? _pbrDetails : _terrainDetails).Add(id);
                if (_used.ContainsKey(key)) return;
                try { _used.Add(key, TextureSummaryCodec.EncodeDetail(texture)); }
                catch (InvalidDataException error) { log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Not storing terrain detail {id} for region {_region}: {error.Message}"); }
            }
        }

        // ---- Checked PBR materials (ADR 0083) ----------------------------------------------------------------------------------------

        /// <summary>A stored checked material for the id (and registers its use), or false. The value is shared: callers never change it.</summary>
        internal bool TryGetMaterial(Guid id, out PbrMaterialValues values) {
            values = null;
            if (_disposed || id == Guid.Empty || !_loadedMaterials.TryGetValue(id, out values)) return false;
            UseMaterial(id, values);
            return true;
        }

        internal void UseMaterial(Guid id, PbrMaterialValues values) {
            if (_disposed || _store == null || values == null || id == Guid.Empty) return;
            var key = new ProcessedAssetKey(ProcessedKinds.PbrMaterial, id);
            lock (_used) {
                if (_disposed || _used.ContainsKey(key)) return;
                try { _used.Add(key, PbrMaterialCodec.Encode(values)); }
                catch (Exception error) when (error is InvalidDataException or OverflowException) {
                    log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Not storing PBR material {id} for region {_region}: {error.Message}");
                }
            }
        }

        // ---- Geometry (sculpt and mesh variants), used through AssetGeometryCache ----------------------------------------------

        /// <summary>A stored variant for the key (and registers its use), or false: an absent variant is a miss, not an omission.</summary>
        public bool TryGet(AssetGeometryCache.Key key, out GeometryMesh mesh) {
            mesh = null;
            if (_disposed || key.Reference.Asset == Guid.Empty || !_loadedGeometry.TryGetValue(key, out mesh)) return false;
            Use(key, mesh);
            return true;
        }

        public void Use(AssetGeometryCache.Key key, GeometryMesh mesh) {
            if (_disposed || _store == null || mesh == null || key.Reference.Asset == Guid.Empty) return;
            // Past the stored format's bounds (unlimited detail only, ADR 0091): used, and computed again next time.
            if (!MeshLimits.WithinStoredBounds(mesh)) return;
            lock (_used) {
                if (_disposed || _usedGeometry.ContainsKey(key) || !Reserve(32L * mesh.Vertices.Length + 13L * mesh.Triangles.Length + 16)) return;
                _usedGeometry.Add(key, mesh);
            }
        }

        // Called under _used. False (once reported) when retaining one more value would pass RetainedByteLimit.
        private bool Reserve(long bytes) {
            if (_retainedBytes + bytes <= RetainedByteLimit) { _retainedBytes += bytes; return true; }
            if (!_retainedLimitReported) {
                _retainedLimitReported = true;
                log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Region {_region} retains more processed values than the {RetainedByteLimit} byte limit; the rest are used but not stored.");
            }
            return false;
        }

        // ---- Mask variants ------------------------------------------------------------------------------------------------------

        internal bool TryGetMask(Guid id, byte threshold, out MaskVariant variant) {
            variant = null;
            if (_disposed || id == Guid.Empty || !_loadedMasks.TryGetValue((id, threshold), out variant)) return false;
            UseMask(id, variant);
            return true;
        }

        internal void UseMask(Guid id, MaskVariant variant) {
            if (_disposed || _store == null || variant == null || id == Guid.Empty) return;
            lock (_used) {
                if (_disposed || _usedMasks.ContainsKey((id, variant.Threshold))) return;
                long bytes = 16; foreach (var level in variant.Levels) bytes += level.Pixels.Length + 2;
                if (Reserve(bytes)) _usedMasks.Add((id, variant.Threshold), variant);
            }
        }

        // Called only after the public region image/lookup have finished successfully.
        // Dispose alone never commits; failure and cancellation retain the old file.
        internal void Commit(CancellationToken ct = default) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            lock (_used) {
                if (_store == null) return;
                _store.Commit(_region, ProcessorVersion, BuildEntries(ct), ct);
            }
        }

        // Everything used, in deterministic order. Colors are never dropped here. A group that cannot be encoded within its own
        // bounds (more variants than the group maximum, a payload over the store's per-value cap, a mesh outside its invariants)
        // is omitted whole and recomputed next time: a partial or invalid group is never written. If the finished entry set
        // would exceed the store's file or entry limits, whole geometry/mask groups are dropped, largest first (ties by kind
        // and id), until it fits; the whole commit is never lost to a limit that groups alone can resolve.
        internal IReadOnlyDictionary<ProcessedAssetKey, byte[]> BuildEntries(CancellationToken ct) {
            var log = log4net.LogManager.GetLogger(typeof(TextureCache));
            var entries = new Dictionary<ProcessedAssetKey, byte[]>(_used);
            void Add(byte kind, Guid id, Func<byte[]> encode, string what) {
                ct.ThrowIfCancellationRequested();
                try { entries[new ProcessedAssetKey(kind, id)] = encode(); }
                // Every encoder rejects with ArgumentException (bounds) or InvalidDataException (structure). Either drops THAT group whole;
                // Commit can never fail because of a group. Cancellation and out-of-memory still propagate.
                catch (Exception error) when (error is ArgumentException or InvalidDataException) { log.Warn($"Not storing {what} {id} for region {_region}: {error.Message}"); }
            }
            foreach (var group in _usedGeometry.GroupBy(pair => pair.Key.Reference.Asset).OrderBy(group => group.Key)) {
                bool mesh = group.First().Key.Reference.Type == AssetGeometryCache.MeshType;
                if (mesh) {
                    var variants = group.Select(pair => (Detail: pair.Key.Sides, Mesh: pair.Value)).OrderBy(v => v.Detail).ToArray();
                    Add(ProcessedKinds.MeshGroup, group.Key, () => MeshGeometryGroupCodec.Encode(variants), "mesh geometry");
                }
                else {
                    var variants = group.Select(pair => (Key: new SculptVariantKey(pair.Key.Reference.Type, pair.Key.Reference.Mirror, pair.Key.Reference.Invert, pair.Key.Sides), Mesh: pair.Value))
                        .OrderBy(v => v.Key).ToArray();
                    Add(ProcessedKinds.SculptGroup, group.Key, () => SculptGeometryGroupCodec.Encode(variants), "sculpt geometry");
                }
            }
            foreach (var group in _usedMasks.GroupBy(pair => pair.Key.Id).OrderBy(group => group.Key)) {
                var variants = group.Select(pair => pair.Value).OrderBy(v => v.Threshold).ToArray();
                Add(ProcessedKinds.MaskGroup, group.Key, () => MaskVariantCodec.Encode(variants), "mask variants");
            }
            FitToStoreLimits(entries, log);
            return entries;
        }

        // One sort in the documented order, then a single pass with running totals: O(n log n) however many entries exceed the limit.
        private void FitToStoreLimits(Dictionary<ProcessedAssetKey, byte[]> entries, log4net.ILog log) {
            long total = FileOverheadBytes + (long)entries.Count * IndexRowBytes; int count = entries.Count;
            foreach (var value in entries.Values) total += value.Length;
            if (total <= RegionTable.MaxFileBytes && count <= MaxEntries) return;
            // Colours, a terrain slot's detail chain (at most four per region) and checked materials (a few dozen bytes each) are never dropped; geometry
            // and mask groups are, and so is a detail chain only PBR faces used (one per distinct PBR texture, each up to about 22 KB: review R2).
            var order = entries.Where(pair => pair.Key.Kind is not (ProcessedKinds.Color or ProcessedKinds.PbrMaterial)
                    && (pair.Key.Kind != ProcessedKinds.TerrainDetail || IsPbrOnlyDetail(pair.Key.Id)))
                .OrderByDescending(pair => pair.Value.Length).ThenBy(pair => pair.Key.Kind).ThenBy(pair => pair.Key.Id)
                .Select(pair => (pair.Key, pair.Value.Length)).ToArray();
            int dropped = 0;
            foreach (var (key, length) in order) {
                if (total <= RegionTable.MaxFileBytes && count <= MaxEntries) break;
                entries.Remove(key); total -= length + IndexRowBytes; --count; ++dropped;
                if (dropped <= 20) log.Warn($"Dropping stored {(key.Kind == ProcessedKinds.SculptGroup ? "sculpt" : key.Kind == ProcessedKinds.MeshGroup ? "mesh" : key.Kind == ProcessedKinds.TerrainDetail ? "PBR texture chain" : "mask")} group {key.Id} for region {_region}: the region file limits would be exceeded.");
            }
            if (dropped > 20) log.Warn($"Dropped {dropped} stored groups in total for region {_region}: the region file limits would be exceeded.");
        }

        public void Dispose() {
            if (_disposed) return;
            lock (_used) { _disposed = true; _loaded.Clear(); _loadedDetails.Clear(); _loadedMaterials.Clear(); _loadedGeometry.Clear(); _loadedMasks.Clear(); _used.Clear(); _usedGeometry.Clear(); _usedMasks.Clear(); }
            _owner._regionScope.Value = _previous;
        }
    }
}
