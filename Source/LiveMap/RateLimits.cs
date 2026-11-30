using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>
    /// The relay's message-rate checks on a producer (protocol.md, "Messages and frames" and Limits): averaged over any 10 s at most
    /// 10 000 / (frame_interval_ms x frames_per_message) + 2 data messages that carry frames, and at most 20 data messages in any second (close 4004).
    /// </summary>
    public sealed class ProducerRateLimiter
    {
        private readonly Queue<(long T, double Product)> _withFrames = new Queue<(long, double)>();
        private readonly Queue<long> _all = new Queue<long>();

        public Violation OnDataMessage(long nowMs, RegionData d)
        {
            while (_all.Count > 0 && nowMs - _all.Peek() >= 1000) { _all.Dequeue(); }
            while (_withFrames.Count > 0 && nowMs - _withFrames.Peek().T >= 10_000) { _withFrames.Dequeue(); }

            _all.Enqueue(nowMs);
            if (_all.Count > Limits.MaxDataMessagesPerSecond)
            {
                return Violation.RateLimit("rate-per-second", "more than 20 data messages in a second");
            }

            // A message that carries a hidden state ends its batch early for an opt-out and must go out at once, and a snapshot (spaced by
            // state_min_interval_ms already) is what heals a discard or hides after one: both count toward the per-second bound only (gap B-12).
            bool hides = false;
            foreach (var f in d.Frames)
            {
                if (f.Kind == FrameKind.Snapshot) { hides = true; }
                foreach (var st in f.States)
                {
                    if (st.Op == Op.Hidden) { hides = true; }
                }
            }

            if (!hides && d.Frames.Count > 0 && d.Effective != null && d.Effective.FrameIntervalMs > 0 && d.Effective.FramesPerMessage > 0)
            {
                _withFrames.Enqueue((nowMs, (double)d.Effective.FrameIntervalMs * d.Effective.FramesPerMessage));
                // Parameters may change inside the window (a control, a self-degradation step): the bound uses the smallest
                // frame_interval_ms x frames_per_message among the messages in the window, the highest rate that was allowed in it (gap B-14).
                double product = double.MaxValue;
                foreach (var m in _withFrames) { product = Math.Min(product, m.Product); }
                double bound = 10_000.0 / product + 2;
                if (_withFrames.Count > bound)
                {
                    return Violation.RateLimit("rate-averaged", "more data messages with frames than the averaged bound");
                }
            }

            return null;
        }
    }

    /// <summary>The relay's subscriber rate checks: 4 Subscribe per second, 1 Resync per region per second; a Resync outside the subscription is ignored (close 4004 otherwise).</summary>
    public sealed class SubscriberRateLimiter
    {
        private readonly Queue<long> _subscribes = new Queue<long>();
        private readonly Dictionary<(uint, uint), long> _resyncs = new Dictionary<(uint, uint), long>();

        public Violation OnSubscribe(long nowMs)
        {
            while (_subscribes.Count > 0 && nowMs - _subscribes.Peek() >= 1000) { _subscribes.Dequeue(); }
            _subscribes.Enqueue(nowMs);
            return _subscribes.Count > 4 ? Violation.RateLimit("rate-subscribe", "more than 4 Subscribe per second") : null;
        }

        /// <param name="inSubscription">Whether the region is inside the current subscription (otherwise the Resync is ignored and not counted).</param>
        public Violation OnResync(long nowMs, uint gridX, uint gridY, bool inSubscription)
        {
            if (!inSubscription)
            {
                return null;
            }

            var key = (gridX, gridY);
            if (_resyncs.TryGetValue(key, out long last) && nowMs - last < 1000)
            {
                return Violation.RateLimit("rate-resync", "more than 1 Resync per region per second");
            }

            _resyncs[key] = nowMs;
            return null;
        }
    }
}
