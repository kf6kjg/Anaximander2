using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Chattel.Stratus;

namespace Anaximander;

/// <summary>How a face reads its picture: alpha-weighted (ADR 0027), by an alpha mask at a threshold (ADR 0030), or with alpha ignored (a PBR face, ADR 0083).</summary>
internal enum TextureChain : byte { Color, Mask, Opaque }

/// <summary>One stored picture as a face reads it.</summary>
internal readonly record struct TextureSource(Guid Id, TextureChain Chain, byte Threshold = 0);

/// <summary>
/// A picture's levels up to a size a face asked for (ADR 0093), the same numbers as its ordinary chain where that has them: every level is an exact area
/// mean of the source, so nothing depends on how large a chain happens to be in memory.
/// </summary>
/// <param name="Whole">The finest level is the source's own resolution (rounded down to powers of two): there is no finer one to ask for.</param>
internal sealed record SharpTexture(Texture Texture, bool Whole) {
    internal long Bytes { get; } = Texture.Levels.Sum(level => (long)level.Pixels.Length);

    /// <summary>The levels a face needs that wants at least this many texels along each axis, or null when finer ones than these would have to be read.</summary>
    internal Texture For(int width, int height) {
        var levels = Texture.Levels;
        var top = levels[^1];
        if (!Whole && (top.Width < width || top.Height < height)) return null;
        int last = 0;
        while (last < levels.Length - 1 && (levels[last].Width < Math.Min(width, top.Width) || levels[last].Height < Math.Min(height, top.Height))) ++last;
        return last == levels.Length - 1 ? Texture : new Texture(levels.RemoveRange(last + 1, levels.Length - last - 1), Texture.OpaqueShare, TextureMipBuilder.MaximumSourceAxis);
    }
}

// Finer chains than ADR 0027's 32 (or 64) texels a side, for faces that need them at a cell size (ADR 0093). A chain is read again from the asset only as
// large as a face needs it, and kept in an LRU bounded by its bytes; what a render holds beyond that it counts itself (PrimPass.TextureBytes) and asks the
// memory gate for. Nothing goes to the processed store, whose format knows the ordinary chains alone. The read runs on the caller's flow, under the cache's
// read deadline and the shared decoder slots; the ordinary chain's own read has already decided what is persisted. A miss or a failure is never kept.
public sealed partial class TextureCache {
    /// <summary>The smallest chain read, so that a picture on faces of several sizes is not decoded once for each.</summary>
    private const int SmallestSharpAxis = 128;
    private readonly Dictionary<TextureSource, (SharpTexture Texture, LinkedListNode<TextureSource> Node)> _sharp = new();
    private readonly LinkedList<TextureSource> _sharpLru = new();
    private readonly HashSet<Task> _runningSharp = new();
    private long _sharpBytes, _sharpByteLimit = 256L << 20;

    /// <summary>Most bytes of finer chains kept (least recently used evicted). Tests may lower it.</summary>
    internal long SharpByteLimit { get { lock (_gate) return _sharpByteLimit; } set { lock (_gate) { _sharpByteLimit = value; TrimSharp(); } } }
    /// <summary>Tests: the finer chains kept, their bytes, and how many were decoded so far.</summary>
    internal (int Count, long Bytes, int Decoded) SharpCached { get { lock (_gate) return (_sharp.Count, _sharpBytes, _sharpDecoded); } }
    private int _sharpDecoded;

    /// <summary>
    /// A chain of <paramref name="source"/> with at least this many texels along each axis, or all the source has; null when the asset is missing.
    /// <see cref="TextureDecodeException"/> when it cannot be decoded; the read deadline gives a <see cref="TimeoutException"/>.
    /// </summary>
    internal async Task<SharpTexture> GetSharpAsync(TextureSource source, int width, int height, CancellationToken cancellationToken) {
        cancellationToken.ThrowIfCancellationRequested();
        bool bake = AssetMisses.InBake;
        Task<SharpTexture> load;
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (_sharp.TryGetValue(source, out var known) && known.Texture.For(width, height) != null) {
                _sharpLru.Remove(known.Node); _sharpLru.AddFirst(known.Node);
                return known.Texture;
            }
            load = LoadSharpAsync(source, width, height, bake, cancellationToken);
            _runningSharp.Add(load);
        }
        try { return await load.ConfigureAwait(false); }
        finally { lock (_gate) _runningSharp.Remove(load); }
    }

    private async Task<SharpTexture> LoadSharpAsync(TextureSource source, int width, int height, bool bake, CancellationToken cancellationToken) {
        await Task.Yield();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        deadline.CancelAfter(_readTimeout);
        var ct = deadline.Token;
        try {
            Task<StratusAsset> read = Task.Run(() => _read(source.Id, ct));
            _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            var asset = await read.WaitAsync(ct).ConfigureAwait(false);
            if (asset == null) return null;
            await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
            SharpTexture result;
            try { result = BuildSharp(source, asset, width, height, ct); }
            finally { ReleaseDecoder(bake); }
            lock (_gate) {
                ct.ThrowIfCancellationRequested();
                ++_sharpDecoded;
                if (_sharp.Remove(source, out var old)) { _sharpLru.Remove(old.Node); _sharpBytes -= old.Texture.Bytes; }
                _sharp.Add(source, (result, _sharpLru.AddFirst(source)));
                _sharpBytes += result.Bytes;
                TrimSharp();
            }
            return result;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested && !_stop.IsCancellationRequested) {
            throw new TimeoutException($"Texture {source.Id} exceeded its {_readTimeout} read/decode deadline.", error);
        }
    }

    private static SharpTexture BuildSharp(TextureSource source, StratusAsset asset, int width, int height, CancellationToken ct) {
        try {
            var decoded = BoundedTextureDecoder.Decode(asset, ct);
            var whole = TextureMipBuilder.FinestLevel(decoded.Width, decoded.Height, TextureMipBuilder.MaximumSourceAxis);
            int axis = SmallestSharpAxis;
            (int Width, int Height) finest;
            while ((finest = TextureMipBuilder.FinestLevel(decoded.Width, decoded.Height, axis)) != whole && (finest.Width < width || finest.Height < height)) axis *= 2;
            Texture texture;
            if (source.Chain == TextureChain.Mask) {
                var mask = MaskVariantBuilder.Build(decoded.Width, decoded.Height, decoded.Rgba, source.Threshold, ct, maximumAxis: axis);
                texture = new Texture(mask.Levels, mask.Coverage, axis);
            }
            else texture = Texture.FromRgba(decoded.Width, decoded.Height, decoded.Rgba, ct, axis, ignoreAlpha: source.Chain == TextureChain.Opaque);
            return new SharpTexture(texture, finest == whole);
        }
        catch (Exception error) when (error is not OutOfMemoryException && error is not OperationCanceledException) {
            throw new TextureDecodeException(asset.Id, error);
        }
    }

    // Called under _gate.
    private void TrimSharp() {
        while (_sharpBytes > _sharpByteLimit) {
            _sharp.Remove(_sharpLru.Last.Value, out var last);
            _sharpLru.RemoveLast();
            _sharpBytes -= last.Texture.Bytes;
        }
    }

    /// <summary>Completes when every finer chain in flight at the call has been read (disposal drains them before the decoders go).</summary>
    internal Task DrainSharpAsync() {
        Task[] loads;
        lock (_gate) loads = _runningSharp.ToArray();
        return Task.WhenAll(loads.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }
}
