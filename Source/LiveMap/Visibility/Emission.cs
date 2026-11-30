using System;

namespace Anaximander.LiveMap.Visibility
{
    /// <summary>The state op sent for one entity in one frame.</summary>
    public enum EmittedOp { None, Added, Updated, Hidden }

    /// <summary>
    /// The per-entity state rate limit of producer.md, "State changes": hide at once; updated at most once per state_min_interval_ms, keeping the latest;
    /// no add until state_min_interval_ms after the hide. The appearance is any comparable value.
    /// </summary>
    public sealed class EmissionLimiter<TAppearance> where TAppearance : IEquatable<TAppearance>
    {
        private readonly long _minIntervalMs;
        private bool _live;
        private TAppearance _sent;
        private long _stateAt;
        private long _hiddenAt = long.MinValue;
        private bool _everHidden;

        public EmissionLimiter(long minIntervalMs) => _minIntervalMs = minIntervalMs;

        public bool Live => _live;

        /// <summary>Sampled truth at <paramref name="tMs"/>: whether the entity is shown and how it looks. Returns the op to send now.</summary>
        public EmittedOp Sample(long tMs, bool shown, TAppearance appearance, out TAppearance state)
        {
            state = default;
            if (_live)
            {
                if (!shown)
                {
                    _live = false;
                    _hiddenAt = tMs;
                    _everHidden = true;
                    return EmittedOp.Hidden;
                }

                if (!appearance.Equals(_sent) && tMs - _stateAt >= _minIntervalMs)
                {
                    _sent = appearance;
                    _stateAt = tMs;
                    state = appearance;
                    return EmittedOp.Updated;
                }

                return EmittedOp.None;
            }

            if (shown && (!_everHidden || tMs - _hiddenAt >= _minIntervalMs))
            {
                _live = true;
                _sent = appearance;
                _stateAt = tMs;
                state = appearance;
                return EmittedOp.Added;
            }

            return EmittedOp.None;
        }
    }
}
