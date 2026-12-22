using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Anaximander.Geometry;
using Chattel.Stratus;

namespace Anaximander;

// What an animated object is posed from (ADR 0092): its rigged meshes (type 49, read again with their skins) and one frame of an animation (type 20). Both follow the mesh
// path's rules: the cache's reader, its read deadline, stop token and decoder slots, limits and cancellation inside the work, no memory of a miss, a damaged asset or a
// failure, and raw persistence only on the word of a caller still waiting. A read runs on its caller's flow, so its one waiter is that caller. What is remembered depends on
// the asset alone and is bounded by its triangles, or its joints, and its count; a pose is never remembered, nothing of either goes to the processed store.
public sealed partial class TextureCache {
    /// <summary>Asset type of an animation (LibreMetaverse AssetType.Animation).</summary>
    internal const sbyte AnimationAssetType = 20;
    /// <summary>The most triangles of rigged meshes remembered: sixteen of the largest, some 150 MB, twice what the 3D bake's meshes have. Then the most entries.</summary>
    internal const int RigCacheTriangles = 2 * AssetGeometryCache.BakeTierTriangles, RigCacheEntries = 256;
    /// <summary>The most joints of rigs remembered without their meshes, under half a kilobyte each, so that posing what lies far from a region reads no mesh again.</summary>
    internal const int RigCacheJoints = 65536;

    /// <summary>Answers by asset id, the least recently used forgotten past a count or a weight. Under <see cref="_gate"/>.</summary>
    private sealed class RigMemory(int entries, long most, Func<RiggedMeshResult, long> weigh) {
        private readonly Dictionary<Guid, (RiggedMeshResult Result, LinkedListNode<Guid> Node)> _known = new();
        private readonly LinkedList<Guid> _lru = new();
        internal int Count => _known.Count;
        internal long Weight { get; private set; }
        internal bool Holds(Guid id) => _known.ContainsKey(id);
        internal bool TryGet(Guid id, out RiggedMeshResult result) {
            bool found = _known.TryGetValue(id, out var known);
            if (found) { _lru.Remove(known.Node); _lru.AddFirst(known.Node); }
            result = known.Result;
            return found;
        }
        internal void Add(Guid id, RiggedMeshResult result) {
            if (_known.ContainsKey(id)) return;
            _known.Add(id, (result, _lru.AddFirst(id)));
            Weight += weigh(result);
            while (_known.Count > entries || Weight > most && _known.Count > 1) {
                var last = _lru.Last.Value;
                Weight -= weigh(_known[last].Result);
                _known.Remove(last); _lru.RemoveLast();
            }
        }
        internal void Clear() { _known.Clear(); _lru.Clear(); Weight = 0; }
    }

    private readonly RigMemory _rigs = new(RigCacheEntries, RigCacheTriangles, result => result.Mesh?.Mesh.Triangles.Length ?? 0);
    private readonly RigMemory _rigSkins = new(RigCacheJoints, RigCacheJoints, result => result.Rig?.Skin.JointNames.Length ?? 0);
    private readonly Dictionary<Guid, AnimationFrame> _animations = new();
    private readonly HashSet<Task> _runningRigs = new();

    /// <summary>Tests only: rigged meshes remembered, and their triangles.</summary>
    internal (int Count, long Triangles) RigsCached { get { lock (_gate) return (_rigs.Count, _rigs.Weight); } }

    /// <summary>Whether the rigged mesh is remembered now, so that asking for it reads nothing.</summary>
    internal bool HoldsRiggedMesh(Guid id) { lock (_gate) return _rigs.Holds(id); }

    /// <summary>As <see cref="GetRiggedMeshAsync"/>, for a caller that needs the <see cref="RiggedMeshResult.Rig"/> and not the mesh, which is null in the answer.</summary>
    internal async Task<RiggedMeshResult> GetRigAsync(Guid id, CancellationToken cancellationToken = default) {
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_rigSkins.TryGet(id, out var known)) return known;
        }
        return await GetRiggedMeshAsync(id, cancellationToken).ConfigureAwait(false) is { } result ? result with { Mesh = null } : null;
    }

    /// <summary>
    /// A mesh asset as a mesh of an animated object, or null when there is no such mesh asset. A damaged rig is reported and forgotten; a mesh without a skin is remembered as
    /// one. Transport failures, the read deadline and cancellation throw.
    /// </summary>
    internal Task<RiggedMeshResult> GetRiggedMeshAsync(Guid id, CancellationToken cancellationToken = default) {
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_rigs.TryGet(id, out var known)) return Task.FromResult(known);
        }
        return ReadRigAsync(id, MeshAssetType, "Rigged mesh", (bytes, ct) => MeshAssetParser.ParseRigged(bytes, MeshLimits, ct), RiggedMeshResult.Damaged, result => {
            if (result.Status == RigStatus.Damaged) return false;
            if (result.Detail != null) return true;
            _rigs.Add(id, result); _rigSkins.Add(id, result with { Mesh = null });
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// The frame of an animation asset the map shows (<see cref="KeyframeAnimation"/>), or null when there is no such animation asset. An unusable one says why and is
    /// forgotten.
    /// </summary>
    internal Task<AnimationFrame> GetAnimationFrameAsync(Guid id, AvatarSkeleton skeleton, CancellationToken cancellationToken = default) {
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_animations.TryGetValue(id, out var known)) return Task.FromResult(known);
        }
        return ReadRigAsync(id, AnimationAssetType, "Animation", (bytes, ct) => KeyframeAnimation.ReadLoopStart(bytes, skeleton, MeshLimits, ct), AnimationFrame.Unusable, frame => {
            if (frame.Failure != null) return false;
            if (_animations.Count >= RigCacheEntries) _animations.Clear();
            _animations[id] = frame;
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Reads one asset and works on it in a decoder slot. <paramref name="remember"/> runs under the cache's lock for a caller that is still waiting, and says whether the
    /// asset was usable and so may be stored locally. A defect that hostile bytes find in the work is answered by <paramref name="unusable"/>, never with a failed tile.
    /// </summary>
    private async Task<T> ReadRigAsync<T>(Guid id, sbyte type, string what, Func<byte[], CancellationToken, T> work, Func<string, T> unusable, Func<T, bool> remember,
            CancellationToken cancellationToken) where T : class {
        cancellationToken.ThrowIfCancellationRequested();
        if (id == Guid.Empty) return null;
        bool bake = AssetMisses.InBake;
        Task<T> load;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            load = LoadAsync();
            _runningRigs.Add(load);
        }
        try { return await load.ConfigureAwait(false); }
        finally { lock (_gate) _runningRigs.Remove(load); }

        async Task<T> LoadAsync() {
            await Task.Yield();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            deadline.CancelAfter(_readTimeout);
            var ct = deadline.Token;
            try {
                Task<StratusAsset> read = Task.Run(() => _read(id, ct));
                _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                var asset = await read.WaitAsync(ct).ConfigureAwait(false);
                if (asset == null || asset.Type != type || asset.Data == null || asset.Data.Length == 0) return null;
                await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
                try {
                    T result;
                    try { result = work(asset.Data, ct); }
                    catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException) {
                        log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"{what} {id} could not be processed.", error);
                        return unusable("it could not be processed");
                    }
                    lock (_gate) {
                        ct.ThrowIfCancellationRequested();
                        if (remember(result)) _persist?.Invoke(asset);
                    }
                    return result;
                }
                finally { ReleaseDecoder(bake); }
            }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && !_stop.IsCancellationRequested) {
                throw new TimeoutException($"{what} {id} exceeded its {_readTimeout} read/decode deadline.", error);
            }
        }
    }

    /// <summary>Completes when every rigged mesh and animation read in flight at the call has finished (disposal drains them before the decoders go).</summary>
    internal Task DrainRigsAsync() {
        Task[] loads;
        lock (_gate) loads = _runningRigs.ToArray();
        return Task.WhenAll(loads.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }
}
