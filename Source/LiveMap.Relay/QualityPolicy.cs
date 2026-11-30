using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// The quality ladder as steps (protocol.md, "Levels"): one step at a time, each kinds drop being a step of its own. Step 0 is level 0;
    /// steps 4 to 6 are level 4 with kinds 7, 5 and 1 (emitters, then physical objects, then vehicles dropped; avatars last); step 7 is
    /// level 5 (32 m aggregates); step 8 is level 6 (paused). The parameters are the specification's default rows.
    /// </summary>
    public static class Ladder
    {
        public const int MaxStep = 8;

        private static readonly uint[] DropKinds = { 7, 5, 1 };

        public static int LevelOf(int step) => step <= 3 ? step : step <= 6 ? 4 : step == 7 ? 5 : 6;

        public static Params ParamsOf(int step) => step >= 4 && step <= 6 ? DefaultLadder.Level(4, DropKinds[step - 4]) : DefaultLadder.Level(LevelOf(step));

        /// <summary>The first step of a level (level 4 starts with kinds 7).</summary>
        public static int StepOf(int level) => level <= 3 ? level : level == 4 ? 4 : level == 5 ? 7 : 8;

        /// <summary>The zoom ceiling: the richest step a subscriber at this zoom can use (zoom 1-2 level 0, 3-4 level 3, 5-8 level 5).</summary>
        public static int FloorStep(uint zoom) => StepOf(DefaultLadder.FloorLevelForZoom(zoom));

        /// <summary>The control for a step: the step's parameters and the configured snapshot, state-rate, dot-cap and rotation values.</summary>
        public static Control ControlFor(int step, uint controlSeq, Control template)
        {
            var c = template.Clone();
            c.ControlSeq = controlSeq;
            c.Params = ParamsOf(step);
            return c;
        }
    }

    /// <summary>The policy's constants (operator settings, provisional until measured in stage E).</summary>
    public sealed class QualitySettings
    {
        /// <summary>Budgets; 0 disables a gauge. CPU is a fraction of all cores.</summary>
        public double CpuFraction { get; init; } = 0.80;
        public double InboundBytesPerSecond { get; init; } = 50 * 1024 * 1024;
        public double OutboundBytesPerSecond { get; init; } = 100 * 1024 * 1024;
        /// <summary>Clear means every gauge below this fraction of its budget (the hysteresis band lies between it and 1).</summary>
        public double ClearFraction { get; init; } = 0.70;
        /// <summary>Fraction of the eligible regions stepped down in one round (at least one).</summary>
        public double DownFraction { get; init; } = 0.10;
        public long DownIntervalMs { get; init; } = 2_000;
        /// <summary>Fraction of the load-limited regions stepped up in one round (at least one).</summary>
        public double UpFraction { get; init; } = 0.10;
        /// <summary>Clear for this long before any step up (protocol.md: 30 s).</summary>
        public long UpClearMs { get; init; } = 30_000;
        /// <summary>At most one step up per region per this interval, also counted from its last step down (protocol.md: 30 s).</summary>
        public long UpIntervalMs { get; init; } = 30_000;
        /// <summary>The step a region with no subscribers falls to, after <see cref="UnwatchedDelayMs"/>.</summary>
        public int UnwatchedStep { get; init; } = Ladder.StepOf(3);
        public long UnwatchedDelayMs { get; init; } = 10_000;
    }

    public readonly struct Gauges
    {
        public Gauges(double cpuFraction, double inboundBytesPerSecond, double outboundBytesPerSecond)
        {
            CpuFraction = cpuFraction;
            InboundBytesPerSecond = inboundBytesPerSecond;
            OutboundBytesPerSecond = outboundBytesPerSecond;
        }

        public double CpuFraction { get; }
        public double InboundBytesPerSecond { get; }
        public double OutboundBytesPerSecond { get; }
    }

    /// <summary>One region as the policy sees it in a round.</summary>
    public readonly struct RegionDemand
    {
        public RegionDemand(Guid region, int subscribers, int needStep, double inboundBytesPerSecond)
        {
            Region = region;
            Subscribers = subscribers;
            NeedStep = needStep;
            InboundBytesPerSecond = inboundBytesPerSecond;
        }

        public Guid Region { get; }
        public int Subscribers { get; }
        /// <summary>The richest step any of its subscribers can use (their zoom ceiling and own pressure); ignored without subscribers.</summary>
        public int NeedStep { get; }
        public double InboundBytesPerSecond { get; }
    }

    /// <summary>
    /// The relay's quality policy for producers: pure and deterministic (inputs and the clock in, steps out), no sockets.
    /// A region's step is the poorer of what its subscribers need (immediate: the richest step any of them can use, or
    /// <see cref="QualitySettings.UnwatchedStep"/> once nobody has watched it for a while) and a load step that the gauges move:
    /// down quickly (a round every <see cref="QualitySettings.DownIntervalMs"/> while any budget is exceeded, the regions with the fewest
    /// subscribers first), up slowly (only after every gauge has been clear for <see cref="QualitySettings.UpClearMs"/>, at most one step
    /// per region per <see cref="QualitySettings.UpIntervalMs"/>, the most watched first). Between the clear fraction and the budget nothing
    /// moves, so a load near a threshold does not flap.
    /// </summary>
    public sealed class QualityPolicy
    {
        private sealed class RegionState
        {
            public int LoadStep;
            public long LastChangeAt = long.MinValue / 2;
            public long LastWatchedAt;
            public int LastNeed;
            public int Step;
        }

        private readonly QualitySettings _s;
        private readonly Dictionary<Guid, RegionState> _regions = new Dictionary<Guid, RegionState>();
        private long _clearSince = long.MinValue;
        private long _lastDownAt = long.MinValue / 2;
        private long _lastUpAt = long.MinValue / 2;

        public QualityPolicy(QualitySettings settings) => _s = settings ?? new QualitySettings();

        public QualitySettings Settings => _s;

        /// <summary>Whether a gauge is over its budget, and whether all are clear (below the clear fraction).</summary>
        public (bool Over, bool Clear) Classify(Gauges g)
        {
            bool over = false, clear = true;
            void Check(double value, double budget)
            {
                if (budget <= 0) { return; }
                if (value > budget) { over = true; }
                if (value >= budget * _s.ClearFraction) { clear = false; }
            }

            Check(g.CpuFraction, _s.CpuFraction);
            Check(g.InboundBytesPerSecond, _s.InboundBytesPerSecond);
            Check(g.OutboundBytesPerSecond, _s.OutboundBytesPerSecond);
            return (over, clear);
        }

        /// <summary>The step of a region now (the step a new session's first control uses); 0 for a region the policy has not seen.</summary>
        public int StepOf(Guid region) => _regions.TryGetValue(region, out var r) ? r.Step : 0;

        public int LoadStepOf(Guid region) => _regions.TryGetValue(region, out var r) ? r.LoadStep : 0;

        /// <summary>One round. Regions not listed are forgotten. Returns every listed region's step.</summary>
        public IReadOnlyDictionary<Guid, int> Evaluate(long now, Gauges gauges, IReadOnlyList<RegionDemand> regions)
        {
            var listed = new HashSet<Guid>(regions.Select(r => r.Region));
            foreach (var gone in _regions.Keys.Where(k => !listed.Contains(k)).ToList())
            {
                _regions.Remove(gone);
            }

            var need = new Dictionary<Guid, int>();
            foreach (var d in regions)
            {
                if (!_regions.TryGetValue(d.Region, out var st))
                {
                    // A new region starts at full detail, as if it had just been watched: subscribers arriving with it see it at once, and an
                    // unwatched one falls to the unwatched step after the delay.
                    _regions[d.Region] = st = new RegionState { LastWatchedAt = now, LastNeed = 0 };
                }

                if (d.Subscribers > 0)
                {
                    st.LastWatchedAt = now;
                    need[d.Region] = st.LastNeed = Math.Clamp(d.NeedStep, 0, Ladder.MaxStep);
                }
                else
                {
                    // Briefly unwatched (a page reload) keeps the last need; then the unwatched step.
                    need[d.Region] = now - st.LastWatchedAt < _s.UnwatchedDelayMs ? st.LastNeed : _s.UnwatchedStep;
                }
            }

            var (over, clear) = Classify(gauges);
            if (!clear)
            {
                _clearSince = long.MinValue;
            }
            else if (_clearSince == long.MinValue)
            {
                _clearSince = now;
            }

            int Effective(Guid id) => Math.Max(need[id], _regions[id].LoadStep);

            if (over && now - _lastDownAt >= _s.DownIntervalMs)
            {
                // Fast down: the regions with the fewest subscribers first (then the heaviest), one step each.
                var eligible = regions.Where(d => Effective(d.Region) < Ladder.MaxStep)
                    .OrderBy(d => d.Subscribers).ThenByDescending(d => d.InboundBytesPerSecond).ThenBy(d => d.Region)
                    .ToList();
                int count = Math.Max(1, (int)Math.Ceiling(eligible.Count * _s.DownFraction));
                foreach (var d in eligible.Take(count))
                {
                    var st = _regions[d.Region];
                    st.LoadStep = Effective(d.Region) + 1;
                    st.LastChangeAt = now;
                }

                if (eligible.Count > 0)
                {
                    _lastDownAt = now;
                }
            }
            else if (clear && now - _clearSince >= _s.UpClearMs && now - _lastUpAt >= _s.UpIntervalMs)
            {
                // Slow up: the most watched first, one step each, never sooner than the interval after the region's last change.
                var limited = regions.Where(d => _regions[d.Region].LoadStep > need[d.Region] && now - _regions[d.Region].LastChangeAt >= _s.UpIntervalMs)
                    .OrderByDescending(d => d.Subscribers).ThenBy(d => d.InboundBytesPerSecond).ThenBy(d => d.Region)
                    .ToList();
                int count = Math.Max(1, (int)Math.Ceiling(limited.Count * _s.UpFraction));
                foreach (var d in limited.Take(count))
                {
                    var st = _regions[d.Region];
                    st.LoadStep--;
                    st.LastChangeAt = now;
                }

                // A load step that no longer limits anything (its region needs less anyway) is dropped once the relay is clear.
                foreach (var d in regions)
                {
                    var st = _regions[d.Region];
                    if (st.LoadStep > 0 && st.LoadStep <= need[d.Region])
                    {
                        st.LoadStep = 0;
                    }
                }

                if (limited.Count > 0)
                {
                    _lastUpAt = now;
                }
            }

            var result = new Dictionary<Guid, int>();
            foreach (var d in regions)
            {
                var st = _regions[d.Region];
                st.Step = Effective(d.Region);
                result[d.Region] = st.Step;
            }

            return result;
        }
    }

    /// <summary>
    /// A subscriber's own step (protocol.md, Limits, "Slow subscriber": beyond the output budget the relay raises that subscriber's levels):
    /// pure and deterministic. It steps down one step (at most every <see cref="DownIntervalMs"/>) while the subscriber's output is above
    /// <see cref="DownFraction"/> of its budget or a send has been pending longer than <see cref="SlowSendMs"/>, and up one step per
    /// <see cref="UpIntervalMs"/> after it has been below <see cref="UpFraction"/> with no pending send for <see cref="UpClearMs"/>.
    /// </summary>
    public sealed class SubscriberPressure
    {
        public double BudgetBytesPerSecond { get; init; } = 262_144;
        public double DownFraction { get; init; } = 0.75;
        public double UpFraction { get; init; } = 0.40;
        public long SlowSendMs { get; init; } = 2_000;
        public long DownIntervalMs { get; init; } = 2_000;
        public long UpClearMs { get; init; } = 30_000;
        public long UpIntervalMs { get; init; } = 30_000;

        private long _lastChangeAt = long.MinValue / 2;
        private long _clearSince = long.MinValue;

        public int Step { get; private set; }

        /// <summary>One check; returns whether the step changed.</summary>
        public bool Evaluate(long now, double bytesPerSecond, long sendPendingMs)
        {
            bool pressed = bytesPerSecond > BudgetBytesPerSecond * DownFraction || sendPendingMs > SlowSendMs;
            bool clear = bytesPerSecond < BudgetBytesPerSecond * UpFraction && sendPendingMs == 0;
            _clearSince = clear ? (_clearSince == long.MinValue ? now : _clearSince) : long.MinValue;
            if (pressed && Step < Ladder.MaxStep && now - _lastChangeAt >= DownIntervalMs)
            {
                Step++;
                _lastChangeAt = now;
                return true;
            }

            if (clear && Step > 0 && now - _clearSince >= UpClearMs && now - _lastChangeAt >= UpIntervalMs)
            {
                Step--;
                _lastChangeAt = now;
                return true;
            }

            return false;
        }
    }
}
