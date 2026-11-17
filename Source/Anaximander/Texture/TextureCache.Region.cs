using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Anaximander;

public sealed partial class TextureCache {
    internal const int ProcessorVersion = 1;
    private readonly AsyncLocal<RegionScope> _regionScope = new();

    // The calling render owns this scope. Shared background operations never add
    // entries; only a successfully completed caller wait can register a used value.
    internal RegionScope BeginRegion(ProcessedRegionStore store, Guid region, CancellationToken ct = default) {
        ct.ThrowIfCancellationRequested();
        var scope = new RegionScope(this, store, region, _regionScope.Value, ct);
        _regionScope.Value = scope;
        return scope;
    }

    internal sealed class RegionScope : IDisposable {
        private readonly TextureCache _owner;
        private readonly ProcessedRegionStore _store;
        private readonly Guid _region;
        private readonly RegionScope _previous;
        private readonly Dictionary<Guid, Texture> _loaded = new();
        private readonly Dictionary<ProcessedAssetKey, byte[]> _used = new();
        private bool _disposed;

        internal RegionScope(TextureCache owner, ProcessedRegionStore store, Guid region, RegionScope previous, CancellationToken ct) {
            _owner = owner; _store = store; _region = region; _previous = previous;
            if (store == null) return;
            try {
                foreach (var pair in store.Load(region, ProcessorVersion, ct)) {
                    if (pair.Key.Kind != 1) throw new InvalidDataException("Unknown processed asset kind.");
                    _loaded.Add(pair.Key.Id, TextureSummaryCodec.Decode(pair.Value));
                }
            }
            catch (InvalidDataException) {
                _loaded.Clear();
                log4net.LogManager.GetLogger(typeof(TextureCache)).Warn($"Ignoring invalid processed texture summaries for {region}.");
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
            var key = new ProcessedAssetKey(1, id);
            lock (_used) {
                if (!_disposed && !_used.ContainsKey(key)) _used.Add(key, TextureSummaryCodec.Encode(texture));
            }
        }

        // Called only after the public region image/lookup have finished successfully.
        // Dispose alone never commits; failure and cancellation retain the old file.
        internal void Commit(CancellationToken ct = default) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();
            lock (_used) _store?.Commit(_region, ProcessorVersion, _used, ct);
        }

        public void Dispose() {
            if (_disposed) return;
            lock (_used) { _disposed = true; _loaded.Clear(); _used.Clear(); }
            _owner._regionScope.Value = _previous;
        }
    }
}
