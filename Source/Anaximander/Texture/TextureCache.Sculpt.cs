using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using Chattel.Stratus;

namespace Anaximander;

// Sculpt maps are coordinate data, not color. This partial reuses the cache's asset reader, read/decode
// deadline, stop token and raw-persistence authority rules, but never produces or retains a Texture,
// color mip or processed summary. Misses, malformed maps and failures are never memoized.
public sealed partial class TextureCache {
    private readonly Dictionary<Guid, (Task<DecodedTexture> Task, List<CancellationToken> Waiters)> _sculptFlights = new();

    /// <summary>Free slots in the decoder semaphore that color and sculpt decodes share (test observation).</summary>
    internal int DecoderSlotsAvailable => _decoders.CurrentCount;

    /// <summary>Sculpt loads currently reading or decoding.</summary>
    internal int PendingSculptCount { get { lock (_gate) return _sculptFlights.Count; } }

    /// <summary>
    /// Completes when every sculpt load that was in flight at the call has finished (successfully or not).
    /// DisposeAsync cancels the loads through the shared stop token and FinishDisposalAsync awaits this before
    /// the decoder semaphore and stop source are disposed, so disposal never races a running sculpt load.
    /// </summary>
    internal Task DrainSculptsAsync() {
        Task[] flights;
        lock (_gate) flights = _sculptFlights.Values.Select(flight => flight.Task).ToArray();
        return Task.WhenAll(flights.Select(async task => { try { await task.ConfigureAwait(false); } catch { /* observed by callers */ } }));
    }

    /// <summary>
    /// Reads and fully decodes an 8-bit RGB(A) JPEG 2000 sculpt map as owned, unassociated, top-row-first RGBA.
    /// Returns null when the asset is missing or is not a usable sculpt map (wrong asset type, unrecognizable or
    /// invalid stream, gray/other component counts, dimensions outside the decoder limits). A cut or damaged
    /// codestream that still has a valid header decodes as a success (ADR 0028). Transport
    /// failures, the read/decode deadline and cancellation throw. Caller cancellation does not
    /// cancel other callers' shared work, and only a live waiter can authorize raw persistence.
    /// </summary>
    internal async Task<DecodedTexture> GetSculptMapAsync(Guid id, CancellationToken cancellationToken = default) {
        cancellationToken.ThrowIfCancellationRequested();
        Task<DecodedTexture> operation;
        List<CancellationToken> waiters;
        bool bake = AssetMisses.InBake; // Read on the caller's flow: the flight below runs without it.
        lock (_gate) {
            ObjectDisposedException.ThrowIf(_disposal != null, this);
            if (id == Guid.Empty) return null;
            if (!_sculptFlights.TryGetValue(id, out var flight)) {
                waiters = new List<CancellationToken>();
                using (ExecutionContext.SuppressFlow()) operation = Task.Run(() => LoadSculptAsync(id, waiters, bake));
                _sculptFlights.Add(id, (operation, waiters));
                _ = operation.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else (operation, waiters) = flight;
            waiters.Add(cancellationToken);
        }
        try {
            var map = await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return map;
        }
        finally { lock (_gate) waiters.Remove(cancellationToken); }
    }

    private async Task<DecodedTexture> LoadSculptAsync(Guid id, List<CancellationToken> waiters, bool bake) {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        deadline.CancelAfter(_readTimeout);
        var ct = deadline.Token;
        try {
            Task<StratusAsset> read = Task.Run(() => _read(id, ct));
            _ = read.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            var asset = await read.WaitAsync(ct).ConfigureAwait(false);
            if (asset == null) return null; // Never memoize misses.
            if (!HasSculptMapShape(asset)) return null;
            await AcquireDecoderAsync(bake, ct).ConfigureAwait(false);
            try {
                ct.ThrowIfCancellationRequested();
                DecodedTexture map;
                try { map = BoundedTextureDecoder.Decode(asset, ct); }
                catch (InvalidDataException error) {
                    log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Sculpt map {id} cannot be decoded; omitting the sculpt without caching the failure.", error);
                    return null;
                }
                ct.ThrowIfCancellationRequested();
                // Only a live caller may authorize raw persistence. A late read whose every waiter has
                // cancelled (or whose cache is stopping) is discarded and never reaches local storage.
                lock (_gate) {
                    ct.ThrowIfCancellationRequested();
                    if (waiters.Any(waiter => !waiter.IsCancellationRequested)) _persist?.Invoke(asset);
                }
                return map;
            }
            finally { ReleaseDecoder(bake); }
        }
        catch (OperationCanceledException error) when (!_stop.IsCancellationRequested) {
            throw new TimeoutException($"Sculpt map {id} exceeded its {_readTimeout} read/decode deadline.", error);
        }
        finally { lock (_gate) _sculptFlights.Remove(id); }
    }

    // Cheap checks before spending a decoder slot. Only JPEG 2000 texture assets (type 0) can be sculpt
    // maps, with three (RGB) or four (RGBA) components. The decoder locates the codestream (a bare stream, or
    // the possibly cut jp2c payload of a JP2) and this reads only its SOC/SIZ component count. Structural
    // validity, bit depth and size limits are enforced by BoundedTextureDecoder.Decode, which also requires
    // the JP2 wrapper and codestream headers to agree.
    private static bool HasSculptMapShape(StratusAsset asset) {
        if (asset.Type != 0 || asset.Data == null || asset.Data.Length == 0) return false;
        ReadOnlySpan<byte> bytes = asset.Data;
        if (!BoundedTextureDecoder.TryLocateCodestream(bytes, out int start, out int length)) return false;
        var stream = bytes.Slice(start, length);
        ReadOnlySpan<byte> marker = [0xff, 0x4f, 0xff, 0x51]; // SOC + SIZ
        if (stream.Length < 4 + 38 + 2 || !stream.StartsWith(marker)) return false;
        int components = (stream[2 + 38] << 8) | stream[2 + 39];
        return components is 3 or 4;
    }
}
