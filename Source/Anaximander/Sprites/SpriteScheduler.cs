using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Anaximander.Sprites;

internal sealed record SpriteRequest(uint GridX, uint GridY, string Linkset, string Revision) {
    internal (uint, uint) Region => (GridX, GridY);
}
internal sealed record SpriteResult(int Status, SpriteImage Image = null, int Retry = 0) {
    // A source read failure or missed deadline: never cached, and the linkset may try again after TransientRetry.
    internal const int Transient = 503;
    internal static readonly TimeSpan TransientRetry = TimeSpan.FromMinutes(1);
}

internal sealed class SpriteScheduler {
    private readonly object _gate = new();
    private readonly List<(uint, uint)> _regions = new();
    private readonly Dictionary<SpriteRequest, DateTimeOffset> _pending = new();
    private readonly Dictionary<(uint, uint), DateTimeOffset> _regionNext = new();
    private readonly Dictionary<((uint, uint), string), DateTimeOffset> _linkNext = new();
    private readonly Dictionary<SpriteRequest, (DateTimeOffset Until, SpriteResult Result)> _cache = new();
    private readonly TimeProvider _clock;
    private DateTimeOffset _next;
    private SpriteRequest _active;
    internal int Starts { get; private set; }
    internal SpriteScheduler(TimeProvider clock) => _clock = clock;

    internal SpriteResult Request(SpriteRequest request) {
        lock (_gate) {
            var now = _clock.GetUtcNow();
            Prune(now);
            if (_cache.TryGetValue(request, out var hit)) return hit.Result;
            if (_active == request) return new(202, Retry: 1);
            if (_pending.ContainsKey(request)) {
                _pending[request] = now.AddSeconds(15);
                return new(202, Retry: 1);
            }
            // A new appearance replaces pending work for the old revision before any source read.
            foreach (var key in _pending.Keys.Where(k => k.Region == request.Region && k.Linkset == request.Linkset).ToArray())
                _pending.Remove(key);
            var limit = NextLocal(request);
            if (limit > now) return new(429, Retry: (int)Math.Ceiling((limit - now).TotalSeconds));
            if (_pending.Count >= 8) return new(429, Retry: 10);
            _pending.Add(request, now.AddSeconds(15));
            if (!_regions.Contains(request.Region)) _regions.Add(request.Region);
            return new(202, Retry: 1);
        }
    }

    private DateTimeOffset NextLocal(SpriteRequest request) => new(Math.Max(
        _regionNext.GetValueOrDefault(request.Region).UtcTicks,
        _linkNext.GetValueOrDefault((request.Region, request.Linkset)).UtcTicks), TimeSpan.Zero);

    internal SpriteRequest Take() {
        lock (_gate) {
            var now = _clock.GetUtcNow();
            Prune(now);
            if (_active != null || now < _next) return null;
            foreach (var region in _regions.ToArray()) {
                var request = _pending.Keys.FirstOrDefault(k => k.Region == region && NextLocal(k) <= now);
                if (request == null) continue;
                _regions.Remove(region);
                _regions.Add(region);
                _pending.Remove(request);
                _next = now.AddSeconds(10);
                _regionNext[region] = now.AddMinutes(1);
                _linkNext[(region, request.Linkset)] = now.AddMinutes(15);
                Starts++;
                return _active = request;
            }
            return null;
        }
    }

    private void Prune(DateTimeOffset now) {
        foreach (var key in _pending.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) _pending.Remove(key);
        _regions.RemoveAll(r => !_pending.Keys.Any(k => k.Region == r));
        foreach (var key in _cache.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray()) _cache.Remove(key);
        foreach (var key in _regionNext.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) _regionNext.Remove(key);
        foreach (var key in _linkNext.Where(p => p.Value <= now).Select(p => p.Key).ToArray()) _linkNext.Remove(key);
    }

    internal void Finish(SpriteRequest request, SpriteResult result) {
        lock (_gate) {
            if (_active != request) throw new InvalidOperationException();
            _active = null;
            if (result.Status == SpriteResult.Transient) {
                // Shorten the linkset's wait instead of caching a failure that a later attempt could avoid.
                _linkNext[(request.Region, request.Linkset)] = _clock.GetUtcNow() + SpriteResult.TransientRetry;
                return;
            }
            if (_cache.Count >= 128) _cache.Remove(_cache.MinBy(p => p.Value.Until).Key);
            _cache[request] = (_clock.GetUtcNow().AddMinutes(15), result);
        }
    }
}
