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
        public double CpuFraction { get; init; } = 0.60;
        public double InboundBytesPerSecond { get; init; } = 24 * 1024 * 1024;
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
        /// <summary>A region's need must hold this long before it changes (review 02, M-2): a subscriber flipping zoom cannot flip a producer.</summary>
        public long NeedDwellMs { get; init; } = 3_000;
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
            public bool HasNeed;
            public int Need;
            public int Candidate = -1;
            public long CandidateSince;
        }

        private readonly QualitySettings _s;
        private readonly Dictionary<Guid, RegionState> _regions = new Dictionary<Guid, RegionState>();
        private long _clearSince = long.MinValue;
        private long _lastDownAt = long.MinValue / 2;
        private long _lastUpAt = long.MinValue / 2;

        public QualityPolicy(QualitySettings settings) => _s = settings ?? new QualitySettings();

        public QualitySettings Settings => _s;

        /// <summary>
        /// What the gauges say about producers (review 02, M-5, decision R2-5): only the inbound gauge is evidence that producers send
        /// too much; CPU counts against producers only while inbound is above its clear fraction too. Outbound, and CPU without inbound
        /// evidence, are subscriber load: <see cref="AddressShares"/> answers them by making the heaviest addresses coarser.
        /// </summary>
        public (bool Over, bool Clear) Classify(Gauges g)
        {
            bool inboundEvidence = _s.InboundBytesPerSecond > 0 && g.InboundBytesPerSecond >= _s.InboundBytesPerSecond * _s.ClearFraction;
            bool over = (_s.InboundBytesPerSecond > 0 && g.InboundBytesPerSecond > _s.InboundBytesPerSecond)
                || (inboundEvidence && _s.CpuFraction > 0 && g.CpuFraction > _s.CpuFraction);
            bool clear = !inboundEvidence;
            return (over, clear);
        }

        /// <summary>Whether subscribers' load (outbound bytes, or CPU without inbound evidence) is over its budget, and whether it is clear.</summary>
        public (bool Over, bool Clear) ClassifySubscribers(Gauges g)
        {
            bool inboundEvidence = _s.InboundBytesPerSecond > 0 && g.InboundBytesPerSecond >= _s.InboundBytesPerSecond * _s.ClearFraction;
            bool over = (_s.OutboundBytesPerSecond > 0 && g.OutboundBytesPerSecond > _s.OutboundBytesPerSecond)
                || (!inboundEvidence && _s.CpuFraction > 0 && g.CpuFraction > _s.CpuFraction);
            bool clear = (_s.OutboundBytesPerSecond <= 0 || g.OutboundBytesPerSecond < _s.OutboundBytesPerSecond * _s.ClearFraction)
                && (_s.CpuFraction <= 0 || g.CpuFraction < _s.CpuFraction * _s.ClearFraction);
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

                int raw;
                if (d.Subscribers > 0)
                {
                    st.LastWatchedAt = now;
                    raw = st.LastNeed = Math.Clamp(d.NeedStep, 0, Ladder.MaxStep);
                }
                else
                {
                    // Briefly unwatched (a page reload) keeps the last need; then the unwatched step.
                    raw = now - st.LastWatchedAt < _s.UnwatchedDelayMs ? st.LastNeed : _s.UnwatchedStep;
                }

                // A need applies once it has held for the dwell (the first one at once), so a need that never holds still never reaches
                // the producer (M-2).
                if (!st.HasNeed)
                {
                    st.HasNeed = true;
                    st.Need = raw;
                }
                else if (raw == st.Need)
                {
                    st.Candidate = -1;
                }
                else if (raw != st.Candidate)
                {
                    st.Candidate = raw;
                    st.CandidateSince = now;
                }

                if (st.Candidate >= 0 && now - st.CandidateSince >= _s.NeedDwellMs)
                {
                    st.Need = st.Candidate;
                    st.Candidate = -1;
                }

                need[d.Region] = st.Need;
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
            // Up rounds are as frequent as down rounds; the 30 s pacing is per region (LastChangeAt), not a global gate (M-3).
            else if (clear && now - _clearSince >= _s.UpClearMs && now - _lastUpAt >= _s.DownIntervalMs)
            {
                // Slow up: the most watched first, one step each, never sooner than the interval after the region's last change.
                // The share is of every load-limited region, taken from those whose own interval has passed, so a whole grid steps up about
                // once per UpIntervalMs (M-3).
                int limitedAll = regions.Count(d => _regions[d.Region].LoadStep > need[d.Region]);
                var limited = regions.Where(d => _regions[d.Region].LoadStep > need[d.Region] && now - _regions[d.Region].LastChangeAt >= _s.UpIntervalMs)
                    .OrderByDescending(d => d.Subscribers).ThenBy(d => d.InboundBytesPerSecond).ThenBy(d => d.Region)
                    .ToList();
                int count = Math.Max(1, (int)Math.Ceiling(limitedAll * _s.UpFraction));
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
    /// The relay's answer to subscriber load (review 02, M-5): when outbound bytes (or CPU without inbound evidence) exceed the budget,
    /// every address (IPv4, or IPv6 /64) sending at least its fair share of the budget gets one step coarser, at most once per round
    /// interval; once clear for <see cref="QualitySettings.UpClearMs"/>, each recovers one step per <see cref="QualitySettings.UpIntervalMs"/>.
    /// Producers are not stepped down for it: a subscriber's coarser step lowers its region's need only through what that subscriber can use.
    /// Pure and deterministic.
    /// </summary>
    public sealed class AddressShares
    {
        private sealed class Share
        {
            public int Step;
            public long LastChangeAt = long.MinValue / 2;
        }

        private readonly QualitySettings _s;
        private readonly Dictionary<string, Share> _shares = new Dictionary<string, Share>();
        private long _lastRound = long.MinValue / 2;
        private long _clearSince = long.MinValue;

        public AddressShares(QualitySettings settings) => _s = settings ?? new QualitySettings();

        public int StepOf(string address) => _shares.TryGetValue(address, out var sh) ? sh.Step : 0;

        /// <summary>Addresses the shares remember (with a step, or connected now).</summary>
        public int Count => _shares.Count;

        /// <summary>
        /// One round with each connected address's outbound bytes per second. When outbound is over budget, the addresses at or above their
        /// fair share of the budget get one step coarser; when the measured mean is lower than that share (CPU without inbound evidence is
        /// the trigger), the addresses at or above the measured mean (R3 M-4), so that a CPU overload is always answered, by the heaviest first. An address
        /// that disconnects keeps its step and recovers like the others (R3 L-4: reconnecting does not reset it); it is forgotten only at
        /// step 0. Returns the step of every remembered address.
        /// </summary>
        public IReadOnlyDictionary<string, int> Evaluate(long now, bool over, bool clear, IReadOnlyDictionary<string, double> bytesPerSecond)
        {
            foreach (var gone in _shares.Where(kv => kv.Value.Step == 0 && !bytesPerSecond.ContainsKey(kv.Key)).Select(kv => kv.Key).ToList())
            {
                _shares.Remove(gone);
            }

            foreach (var a in bytesPerSecond.Keys)
            {
                if (!_shares.ContainsKey(a)) { _shares[a] = new Share(); }
            }

            _clearSince = clear ? (_clearSince == long.MinValue ? now : _clearSince) : long.MinValue;
            if (over && now - _lastRound >= _s.DownIntervalMs && bytesPerSecond.Count > 0)
            {
                double mean = bytesPerSecond.Values.Average();
                // The fair share of the budget, or the measured mean when that is lower (the overload is CPU, not bytes: R3 M-4).
                double share = _s.OutboundBytesPerSecond > 0 ? Math.Min(_s.OutboundBytesPerSecond / bytesPerSecond.Count, mean) : mean;
                foreach (var kv in bytesPerSecond)
                {
                    var sh = _shares[kv.Key];
                    if (kv.Value >= share * (1 - 1e-9) && sh.Step < Ladder.MaxStep) // equal shares compare equal despite rounding in the mean
                    {
                        sh.Step++;
                        sh.LastChangeAt = now;
                    }
                }

                _lastRound = now;
            }
            else if (clear && now - _clearSince >= _s.UpClearMs)
            {
                foreach (var sh in _shares.Values)
                {
                    if (sh.Step > 0 && now - sh.LastChangeAt >= _s.UpIntervalMs)
                    {
                        sh.Step--;
                        sh.LastChangeAt = now;
                    }
                }
            }

            return _shares.ToDictionary(kv => kv.Key, kv => kv.Value.Step);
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
