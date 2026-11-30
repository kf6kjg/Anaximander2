using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>
    /// The strict sliding-window reading of the producer bounds (stage B). The relay uses <see cref="ProducerRateBudget"/> instead (decision
    /// R2-2); this class is kept for the stage B rule tests.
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

    /// <summary>
    /// The producer message bounds as token buckets (review 02, M-1 and L-6, decision R2-2): a compliant producer whose handed-over messages
    /// reach the relay as a burst after a network stall is not closed, and the steady-state averages are kept.
    /// <list type="bullet">
    /// <item>All data messages: 20 per second, with a burst of <see cref="BurstSeconds"/> seconds (200 messages).</item>
    /// <item>Messages with frames that carry neither a hide nor a snapshot (B-12): 10 000 / (frame_interval_ms x frames_per_message) per 10 s
    /// plus 2, as a rate, with the same burst allowance; the rate of each message's own parameters refills the bucket.</item>
    /// <item>Producer time may not run ahead of the relay's clock: a frame's t_ms minus the session's first t_ms is at most the time since
    /// the hello arrived plus <see cref="AheadToleranceMs"/> plus <see cref="DriftPpm"/> of that time (review 03 M-5: two unsynchronised
    /// monotonic clocks differ in rate), plus any relay pause the relay reports (<see cref="Forgive"/>). Frames are spaced by t_ms, so
    /// this bounds frames (and hide-only messages) per wall second to about 1.001 times the control's.</item>
    /// </list>
    /// Violations close with 4004.
    /// </summary>
    public sealed class ProducerRateBudget
    {
        public const int BurstSeconds = 10;
        public const int AheadToleranceMs = 5_000;
        /// <summary>Clock-rate tolerance for the producer-time rule: 1,000 ppm (0.1%), twenty times a typical 50 ppm crystal.</summary>
        public const double DriftPpm = 1_000;
        private long _pauseCredit;

        private double _all = Limits.MaxDataMessagesPerSecond * BurstSeconds;
        private double _withFrames = double.NaN;
        private long _allAt = long.MinValue;
        private long _framesAt = long.MinValue;
        private bool _hasT;
        private ulong _firstT;

        /// <summary>Producer time allowed after <paramref name="elapsedMs"/> of relay time: 5 s, plus 0.1% of the elapsed time, plus reported pauses.</summary>
        public double Allowed(long elapsedMs)
        {
            double elapsed = Math.Max(0, elapsedMs) + _pauseCredit;
            return elapsed + AheadToleranceMs + elapsed * DriftPpm / 1_000_000;
        }

        /// <summary>
        /// The relay did not run for <paramref name="pauseMs"/> (its clock stopped while the host was suspended, or it stalled): producer time
        /// that ran meanwhile is allowed, and the messages a compliant producer queued meanwhile are credited to both buckets.
        /// </summary>
        public void Forgive(long pauseMs)
        {
            if (pauseMs <= 0)
            {
                return;
            }

            _pauseCredit += pauseMs;
            _all += pauseMs * Limits.MaxDataMessagesPerSecond / 1000.0;
            if (!double.IsNaN(_withFrames))
            {
                _withFrames += pauseMs / 1000.0 * 10; // up to ten messages with frames per second (the fastest the ranges allow)
            }
        }

        /// <param name="nowMs">The relay's monotonic clock.</param>
        /// <param name="helloAtMs">When the session's hello arrived (on the same clock).</param>
        public Violation OnDataMessage(long nowMs, long helloAtMs, RegionData d)
        {
            if (_allAt != long.MinValue)
            {
                // A balance above capacity (a pause credit) is kept until spent; refilling never goes past capacity.
                double cap = Limits.MaxDataMessagesPerSecond * BurstSeconds;
                _all = Math.Min(Math.Max(cap, _all), _all + (nowMs - _allAt) * Limits.MaxDataMessagesPerSecond / 1000.0);
            }

            _allAt = nowMs;
            if (_all < 1)
            {
                return Violation.RateLimit("rate-per-second", "more than 20 data messages per second beyond the burst allowance");
            }

            _all -= 1;

            foreach (var f in d.Frames)
            {
                if (!_hasT)
                {
                    _hasT = true;
                    _firstT = f.TMs;
                }
                else if (f.TMs > _firstT && (double)(f.TMs - _firstT) > Allowed(nowMs - helloAtMs))
                {
                    return Violation.RateLimit("t-ms-ahead", "producer time runs ahead of the relay's clock");
                }
            }

            bool exempt = false;
            foreach (var f in d.Frames)
            {
                if (f.Kind == FrameKind.Snapshot) { exempt = true; }
                foreach (var st in f.States)
                {
                    if (st.Op == Op.Hidden) { exempt = true; }
                }
            }

            if (exempt || d.Frames.Count == 0 || d.Effective == null || d.Effective.FrameIntervalMs == 0 || d.Effective.FramesPerMessage == 0)
            {
                return null;
            }

            double perMs = (10_000.0 / ((double)d.Effective.FrameIntervalMs * d.Effective.FramesPerMessage) + 2) / 10_000.0;
            double capacity = perMs * BurstSeconds * 1000 + 2;
            if (double.IsNaN(_withFrames))
            {
                _withFrames = capacity;
            }
            else
            {
                _withFrames = Math.Min(Math.Max(capacity, _withFrames), _withFrames + (nowMs - _framesAt) * perMs);
            }

            _framesAt = nowMs;
            if (_withFrames < 1)
            {
                return Violation.RateLimit("rate-averaged", "more data messages with frames than the averaged bound beyond the burst allowance");
            }

            _withFrames -= 1;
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
