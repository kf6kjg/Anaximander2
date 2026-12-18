using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chattel.Stratus;

namespace Anaximander;

// A Linden plant's species picture for the 3D plant content (ADR 0080): the species texture's alpha-mask chain reduced from a
// full-resolution decode, as the 2D mask variants are (MaskVariantBuilder), but kept to PlantPictureAxis texels a side instead of the 2D chain's 32
// (ADR 0027). The 2D chain is the wrong source for a picture shipped to a viewer: at 32 texels a leaf is a few blotches, and its first level is the
// 1x1 mean (the bug ADR 0082 fixed, where every shipped species texture was one texel). Nothing here touches the 2D mask variants, their memory
// LRU or the processed store, so 2D output and the stored variants are unchanged. Nothing is persisted to local storage (the 2D pass's own read of
// the same asset decides that). Successes are kept in a small table for the process (there are 27 species); a miss, a decode failure, cancellation
// or a timeout is never kept. The read runs on the caller's flow: its cancellation stops it.
public sealed partial class TextureCache {
    /// <summary>Most plant pictures kept (the 27 species at a cutoff or two); the table is cleared when it is full.</summary>
    private const int PlantPictureCapacity = 64;
    private readonly Dictionary<(Guid Id, byte Threshold), MaskVariant> _plantPictures = new();
    private readonly HashSet<Task> _runningPlantPictures = new();

    /// <summary>
    /// The alpha-mask chain of <paramref name="id"/> at the effective <paramref name="threshold"/> with its finest level at most
    /// <see cref="TextureMipBuilder.PlantPictureAxis"/> texels a side (finer sources are area-reduced with exact coverage, coarser ones kept as
    /// they are); levels coarsest first, as every chain. Null when the asset is missing; <see cref="TextureDecodeException"/> when it cannot be
    /// decoded; the cache's read deadline gives a <see cref="TimeoutException"/>.
    /// </summary>
    internal async Task<MaskVariant> GetPlantPictureAsync(Guid id, byte threshold, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        if (threshold < 1) throw new ArgumentOutOfRangeException(nameof(threshold));
        if (id == Guid.Empty) return null;
        bool bake = AssetMisses.InBake;
        Task<MaskVariant> load;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_plantPictures.TryGetValue((id, threshold), out var known)) return known;
            load = LoadPlantPictureAsync(id, threshold, bake, cancellationToken);
            _runningPlantPictures.Add(load);
        }
        try { return await load.ConfigureAwait(false); }
        finally { lock (_gate) _runningPlantPictures.Remove(load); }
    }

    private async Task<MaskVariant> LoadPlantPictureAsync(Guid id, byte threshold, bool bake, CancellationToken cancellationToken) {
        await Task.Yield();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        deadline.CancelAfter(_readTimeout);
        var ct = deadline.Token;
        try {
            Task<StratusAsset> read = Task.Run(() => _read(id, ct));
            _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var asset = await read.WaitAsync(ct).ConfigureAwait(false);
            if (asset == null) return null;
            await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
            MaskVariant variant;
            try {
                ct.ThrowIfCancellationRequested();
                try {
                    var decoded = BoundedTextureDecoder.Decode(asset, ct);
                    variant = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, threshold, ct, maximumAxis: TextureMipBuilder.PlantPictureAxis);
                }
                catch (Exception error) when (error is not OutOfMemoryException && error is not OperationCanceledException) {
                    throw new TextureDecodeException(asset.Id, error);
                }
            }
            finally { ReleaseDecoder(bake); }
            lock (_gate) {
                ct.ThrowIfCancellationRequested();
                if (_plantPictures.Count >= PlantPictureCapacity) _plantPictures.Clear();
                _plantPictures[(id, threshold)] = variant;
            }
            return variant;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && !_stop.IsCancellationRequested) {
            throw new TimeoutException($"Plant picture of texture {id} exceeded its {_readTimeout} read/decode deadline.", error);
        }
    }

    /// <summary>Completes when every plant picture load in flight at the call has finished (disposal drains them before the decoders go).</summary>
    internal Task DrainPlantPicturesAsync() {
        Task[] loads;
        lock (_gate) loads = _runningPlantPictures.ToArray();
        return Task.WhenAll(loads.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }
}
