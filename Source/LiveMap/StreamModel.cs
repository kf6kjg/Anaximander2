using System;
using System.Collections.Generic;
using System.Linq;

namespace Anaximander.LiveMap
{
    public enum Leg { Producer, Subscriber }

    /// <summary>What a receiver needs to check one frame besides the frame and the message's parameters.</summary>
    public sealed class FrameContext
    {
        public Leg Leg { get; set; }
        /// <summary>Kinds the live set may hold at the end of the frame: Params.kinds, and on the subscriber leg intersected with the subscriber's own filter.</summary>
        public uint AllowedKinds { get; set; }
        /// <summary>Producer leg: the named control's state_min_interval_ms.</summary>
        public uint StateMinIntervalMs { get; set; }
        /// <summary>Producer leg: the named control's max_entities (0 = not checked).</summary>
        public uint MaxEntities { get; set; }
    }

    /// <summary>
    /// A receiver's model of one stream (the producer leg of a session, or one region's subscriber stream): the rules of protocol.md,
    /// "Processing a frame" and "Mode changes". The model is mutated by <see cref="ApplyFrame"/>; callers that need all-or-nothing
    /// behaviour per message apply a message to a <see cref="Clone"/> and keep it only on success.
    /// </summary>
    public sealed class StreamModel
    {
        public uint Epoch { get; private set; }
        public ulong LastFrameSeq { get; private set; }
        public ulong LastTMs { get; private set; }
        /// <summary>The frame_interval_ms the previous frame was produced with.</summary>
        public uint LastIntervalMs { get; private set; }
        public bool HasFrame { get; private set; }
        public ParamsRules.Mode Mode { get; private set; } = ParamsRules.Mode.None;
        /// <summary>The layout of the current epoch (set by the snapshot that began it).</summary>
        public uint EpochLayout { get; private set; }
        public bool HasSnapshot { get; private set; }
        public ulong LastSnapshotTMs { get; private set; }
        public SortedDictionary<uint, LiveEntity> Live { get; private set; } = new SortedDictionary<uint, LiveEntity>();
        public byte[] LastAggregate { get; private set; }

        public StreamModel Clone()
        {
            var c = (StreamModel)MemberwiseClone();
            c.Live = new SortedDictionary<uint, LiveEntity>();
            foreach (var kv in Live)
            {
                c.Live[kv.Key] = kv.Value.Clone();
            }

            return c;
        }

        /// <summary>Test and tooling hook: a stream already in the middle, as the vectors' "mid-session" context describes.</summary>
        public static StreamModel MidSession(uint epoch, uint layout, ulong lastFrameSeq, ulong lastTMs, ParamsRules.Mode mode,
            IEnumerable<(EntityState State, MotionRecord Record, ulong StateT)> live = null, uint lastIntervalMs = 0)
        {
            var m = new StreamModel { Epoch = epoch, EpochLayout = layout, LastFrameSeq = lastFrameSeq, LastTMs = lastTMs, HasFrame = true, Mode = mode, LastIntervalMs = lastIntervalMs };
            if (live != null)
            {
                foreach (var (state, record, stateT) in live)
                {
                    m.Live[state.Index] = new LiveEntity
                    {
                        State = state.Clone(), Record = record, HasRecord = true, StateT = stateT,
                        HasOrientation = state.HasAppearance, Orientation = state.HasAppearance ? Anaximander.LiveMap.Orientation.Identity : 0,
                    };
                    m.Live[state.Index].State.Op = 0;
                }
            }

            return m;
        }

        /// <summary>A message entering pause (no frames): the live set is empty from then on.</summary>
        public void EnterPause()
        {
            Live.Clear();
            LastAggregate = null;
            Mode = ParamsRules.Mode.Paused;
        }

        /// <summary>Whether a snapshot now must use the next epoch: stream start, after aggregate or pause, after a layout change.</summary>
        private bool NewEpochRequired(Params e) => !HasFrame || Mode != ParamsRules.Mode.Dots || e.Layout != EpochLayout;

        /// <summary>Applies one frame carried with effective parameters <paramref name="e"/>. Returns the violation, or null (the model then holds the frame's result).</summary>
        public Violation ApplyFrame(Frame f, Params e, FrameContext ctx)
        {
            // Limits first (they are enforced before or during decoding).
            if (f.States.Count > Limits.PerFrameCount)
            {
                return Violation.Count("states-per-frame", "more than 4,096 states in a frame");
            }

            int recordSize = Layout.RecordSize(e.Layout);
            if (recordSize > 0 && (f.Motion?.Length ?? 0) / recordSize > Limits.PerFrameCount)
            {
                return Violation.Count("motion-per-frame", "more than 4,096 motion records in a frame");
            }

            if ((f.Orientation?.Length ?? 0) / OrientationBlob.RecordSize > Limits.PerFrameCount)
            {
                return Violation.Count("orientation-per-frame", "more than 4,096 orientation records in a frame");
            }

            if (f.Kind > FrameKind.Aggregate)
            {
                return Violation.Semantic("frame-kind", "unknown frame kind");
            }

            if (f.Epoch < 1)
            {
                return Violation.Semantic("epoch-zero", "epoch must be at least 1");
            }

            // 1. Sequence and time.
            if (f.FrameSeq != (HasFrame ? LastFrameSeq + 1 : 1))
            {
                return Violation.Semantic("frame-seq", "frame_seq not consecutive");
            }

            if (HasFrame)
            {
                if (f.TMs <= LastTMs)
                {
                    return Violation.Semantic("t-ms-not-increasing", "t_ms must strictly increase");
                }

                // Spaced by 0.9 x the smaller of the interval the previous frame was produced with and this message's, so that the first frame under a
                // slower control can follow within the old interval (gap B-13).
                uint spacing = LastIntervalMs == 0 ? e.FrameIntervalMs : Math.Min(LastIntervalMs, e.FrameIntervalMs);
                if (ctx.Leg == Leg.Producer && (f.TMs - LastTMs) * 10 < 9 * (ulong)spacing)
                {
                    return Violation.Semantic("frames-too-close", "frames closer than 0.9 x frame_interval_ms");
                }
            }
            else if (ctx.Leg == Leg.Subscriber && f.TMs != 0)
            {
                return Violation.Semantic("stream-t-ms-origin", "the first frame of a stream has t_ms 0");
            }

            if (e.Paused)
            {
                return Violation.Semantic("paused-with-frames", "a paused message has no frames");
            }

            Violation v = f.Kind switch
            {
                FrameKind.Aggregate => ApplyAggregate(f, e, ctx),
                FrameKind.Snapshot => ApplySnapshot(f, e, ctx),
                _ => ApplyDelta(f, e, ctx),
            };
            if (v != null)
            {
                return v;
            }

            // 6. End of frame.
            if (Live.Count > Limits.PerFrameCount)
            {
                return Violation.Count("live-per-stream", "more than 4,096 live entities in a stream");
            }

            foreach (var le in Live.Values)
            {
                if ((ctx.AllowedKinds & EntityKind.Bit(le.State.Kind)) == 0)
                {
                    return Violation.Semantic("kind-not-allowed", "a live entity's kind is not in effective.kinds");
                }
            }

            if (ctx.Leg == Leg.Producer && ctx.MaxEntities != 0 && Live.Count > ctx.MaxEntities)
            {
                return Violation.Semantic("max-entities", "more live entities than max_entities; the producer must aggregate instead");
            }

            LastFrameSeq = f.FrameSeq;
            LastTMs = f.TMs;
            LastIntervalMs = e.FrameIntervalMs;
            HasFrame = true;
            return null;
        }

        private Violation ApplyAggregate(Frame f, Params e, FrameContext ctx)
        {
            if (e.AggregateCellM == 0)
            {
                return Violation.Semantic("aggregate-in-dots", "an aggregate frame is allowed only while aggregate_cell_m is nonzero");
            }

            if (f.States.Count != 0 || f.Motion != null || f.Orientation != null)
            {
                return Violation.Semantic("aggregate-content", "an aggregate frame carries no states, no motion and no orientation");
            }

            uint expectedEpoch = HasFrame ? Epoch : 1;
            if (f.Epoch != expectedEpoch)
            {
                return Violation.Semantic("aggregate-epoch", "an aggregate frame's epoch equals the current one");
            }

            if ((f.Aggregate?.Length ?? 0) != AggregateCells.ExpectedLength(e.AggregateCellM))
            {
                return Violation.Semantic("aggregate-length", "aggregate length must be 4 * n * n");
            }

            // Kinds outside Params.kinds, and on the subscriber leg outside the subscriber's own kinds, count 0 (step 4; gap C-12:
            // the check used Params.kinds alone, so a subscriber's own filter was not enforced on aggregates).
            if (!AggregateCells.DroppedKindsAreZero(f.Aggregate, e.AggregateCellM, ctx.AllowedKinds))
            {
                return Violation.Semantic("aggregate-dropped-kind", "kinds not in Params.kinds (or the subscriber's own kinds) count 0");
            }

            Live.Clear();
            Epoch = expectedEpoch;
            Mode = ParamsRules.Mode.Aggregate;
            LastAggregate = f.Aggregate;
            return null;
        }

        private Violation ApplySnapshot(Frame f, Params e, FrameContext ctx)
        {
            if (e.AggregateCellM != 0)
            {
                return Violation.Semantic("snapshot-in-aggregate", "a snapshot is allowed only while aggregate_cell_m is 0");
            }

            if (f.Aggregate != null)
            {
                return Violation.Semantic("snapshot-aggregate-bytes", "only an aggregate frame carries aggregate bytes");
            }

            bool required = NewEpochRequired(e);
            if (required ? f.Epoch != Epoch + 1 : f.Epoch != Epoch && f.Epoch != Epoch + 1)
            {
                return Violation.Semantic("snapshot-epoch", required ? "a new epoch is required: epoch must be the current one plus one" : "epoch must stay or increase by one");
            }

            bool newEpoch = f.Epoch == Epoch + 1;
            if (ctx.Leg == Leg.Producer && !required && HasSnapshot && f.TMs - LastSnapshotTMs < ctx.StateMinIntervalMs)
            {
                return Violation.Semantic("snapshot-too-soon", "snapshots closer than state_min_interval_ms");
            }

            var states = f.States;
            var stateIdx = new List<uint>(states.Count);
            foreach (var s in states)
            {
                if (s.Op != Op.Added)
                {
                    return Violation.Semantic("snapshot-op", "every state of a snapshot is added");
                }

                var sv = StateRules.ValidateComplete(s);
                if (sv != null)
                {
                    return sv;
                }

                stateIdx.Add(s.Index);
            }

            if (!stateIdx.StrictlyAscending())
            {
                return Violation.Semantic("states-order", "states must be in strictly ascending index order");
            }

            var records = ReadMotion(f, e, out var mv);
            if (mv != null)
            {
                return mv;
            }

            if (!records.Select(r => r.Index).SequenceEqual(stateIdx))
            {
                return Violation.Semantic("snapshot-sets", "the set of state indices equals the set of motion indices");
            }

            var orientation = ReadOrientation(f, out var ov);
            if (ov != null)
            {
                return ov;
            }

            if (!orientation.Select(r => r.Index).SequenceEqual(states.Where(x => x.HasAppearance).Select(x => x.Index)))
            {
                return Violation.Semantic("snapshot-orientation-sets", "a snapshot carries an orientation record for exactly the entities whose state names an appearance");
            }

            var next = new SortedDictionary<uint, LiveEntity>();
            var oriented = orientation.ToDictionary(r => r.Index, r => r.Code);
            for (int i = 0; i < states.Count; i++)
            {
                var s = states[i];
                ulong stateT = f.TMs;
                if (!newEpoch && Live.TryGetValue(s.Index, out var old))
                {
                    var kc = StateRules.ValidateKindChange(old.State.Kind, s.Kind);
                    if (kc != null)
                    {
                        return kc;
                    }

                    stateT = old.StateT;
                }

                bool hasOrientation = oriented.TryGetValue(s.Index, out uint code);
                next[s.Index] = new LiveEntity { State = ToState(s), Record = records[i], HasRecord = true, StateT = stateT, Orientation = code, HasOrientation = hasOrientation };
            }

            Live = next;
            Epoch = f.Epoch;
            EpochLayout = e.Layout;
            Mode = ParamsRules.Mode.Dots;
            LastAggregate = null;
            HasSnapshot = true;
            LastSnapshotTMs = f.TMs;
            return null;
        }

        private Violation ApplyDelta(Frame f, Params e, FrameContext ctx)
        {
            if (e.AggregateCellM != 0)
            {
                return Violation.Semantic("delta-in-aggregate", "a delta is allowed only while dots are live");
            }

            if (!HasFrame)
            {
                return Violation.Semantic("first-frame-delta", "the first frame of a stream must be a snapshot or an aggregate frame");
            }

            if (Mode != ParamsRules.Mode.Dots)
            {
                return Violation.Semantic("delta-after-aggregate", "leaving aggregate or paused mode needs a snapshot");
            }

            if (f.Aggregate != null)
            {
                return Violation.Semantic("delta-aggregate-bytes", "only an aggregate frame carries aggregate bytes");
            }

            if (f.Epoch != Epoch)
            {
                return Violation.Semantic("delta-epoch", "delta epoch must equal the current epoch");
            }

            if (e.Layout != EpochLayout)
            {
                return Violation.Semantic("layout-change-needs-snapshot", "a layout change needs a snapshot with the next epoch");
            }

            var live = Live; // mutated in place: the caller clones for all-or-nothing behaviour
            var order = new List<uint>(f.States.Count);
            var added = new List<uint>();
            foreach (var s in f.States)
            {
                switch (s.Op)
                {
                    case Op.Added:
                    {
                        var sv = StateRules.ValidateComplete(s);
                        if (sv != null) { return sv; }
                        if (live.ContainsKey(s.Index)) { return Violation.Semantic("added-live", "added for a live index"); }
                        break;
                    }

                    case Op.Updated:
                    {
                        var sv = StateRules.ValidateComplete(s);
                        if (sv != null) { return sv; }
                        if (!live.TryGetValue(s.Index, out var old)) { return Violation.Semantic("updated-not-live", "updated for an index that is not live"); }
                        var kc = StateRules.ValidateKindChange(old.State.Kind, s.Kind);
                        if (kc != null) { return kc; }
                        if (ctx.Leg == Leg.Producer && f.TMs - old.StateT < ctx.StateMinIntervalMs)
                        {
                            return Violation.Semantic("update-rate", "updated sooner than state_min_interval_ms after the previous added/updated");
                        }

                        break;
                    }

                    case Op.Hidden:
                    case Op.Removed:
                    {
                        if (s.Op == Op.Hidden && ctx.Leg == Leg.Subscriber)
                        {
                            return Violation.Semantic("hidden-on-subscriber-leg", "op 3 (hidden) on the subscriber leg: the relay sends removed");
                        }

                        var sv = StateRules.ValidateEnd(s);
                        if (sv != null) { return sv; }
                        if (!live.ContainsKey(s.Index)) { return Violation.Semantic("end-not-live", "hidden or removed for an index that is not live"); }
                        break;
                    }

                    default:
                        return Violation.Semantic("state-op", "unknown op");
                }

                order.Add(s.Index);
            }

            if (!order.StrictlyAscending())
            {
                return Violation.Semantic("states-order", "states must be in strictly ascending index order");
            }

            var records = ReadMotion(f, e, out var mv);
            if (mv != null)
            {
                return mv;
            }

            if (!records.Select(r => r.Index).ToList().StrictlyAscending())
            {
                return Violation.Semantic("motion-order", "motion records must be in strictly ascending index order");
            }

            var orientation = ReadOrientation(f, out var ov);
            if (ov != null)
            {
                return ov;
            }

            // Apply states, then motion. The caller discards the model on a violation, so mutating here is fine.
            var needsOrientation = new List<uint>();
            foreach (var s in f.States)
            {
                switch (s.Op)
                {
                    case Op.Added:
                        live[s.Index] = new LiveEntity { State = ToState(s), StateT = f.TMs };
                        added.Add(s.Index);
                        if (s.HasAppearance) { needsOrientation.Add(s.Index); }
                        break;
                    case Op.Updated:
                    {
                        var le = live[s.Index];
                        if (s.HasAppearance && !le.HasOrientation) { needsOrientation.Add(s.Index); }
                        if (!s.HasAppearance) { le.HasOrientation = false; le.Orientation = 0; }
                        le.State = ToState(s);
                        le.StateT = f.TMs;
                        break;
                    }
                    default:
                        live.Remove(s.Index);
                        break;
                }
            }

            foreach (var r in records)
            {
                if (!live.TryGetValue(r.Index, out var le))
                {
                    var hid = f.States.Any(s => s.Index == r.Index && (s.Op == Op.Hidden || s.Op == Op.Removed));
                    return Violation.Semantic(hid ? "motion-for-ended" : "motion-not-live", hid ? "motion for an index hidden or removed in the same frame" : "motion for an index that is not live");
                }

                le.Record = r;
                le.HasRecord = true;
            }

            foreach (uint a in added)
            {
                if (!live[a].HasRecord)
                {
                    return Violation.Semantic("added-without-motion", "an added entity needs a motion record in the same frame");
                }
            }

            foreach (var r in orientation)
            {
                if (!live.TryGetValue(r.Index, out var le))
                {
                    var hid = f.States.Any(s => s.Index == r.Index && (s.Op == Op.Hidden || s.Op == Op.Removed));
                    return Violation.Semantic(hid ? "orientation-for-ended" : "orientation-not-live", hid ? "orientation for an index hidden or removed in the same frame" : "orientation for an index that is not live");
                }

                if (!le.State.HasAppearance)
                {
                    return Violation.Semantic("orientation-without-appearance", "orientation for an entity whose state names no appearance");
                }

                le.Orientation = r.Code;
                le.HasOrientation = true;
            }

            foreach (uint i in needsOrientation)
            {
                if (live.TryGetValue(i, out var le) && !orientation.Any(r => r.Index == i))
                {
                    return Violation.Semantic("appearance-without-orientation", "an entity that gains an appearance needs an orientation record in the same frame");
                }
            }

            return null;
        }

        private static EntityState ToState(EntityState s)
        {
            var c = s.Clone();
            c.Op = 0;
            return c;
        }

        private static List<OrientationRecord> ReadOrientation(Frame f, out Violation v)
        {
            v = null;
            if (OrientationBlob.Count(f.Orientation) < 0)
            {
                v = Violation.Semantic("orientation-stride", "orientation length not a multiple of the record size");
                return null;
            }

            var records = f.Orientation == null ? new List<OrientationRecord>() : OrientationBlob.Read(f.Orientation);
            foreach (var r in records)
            {
                if (r.Index == 0)
                {
                    v = Violation.Semantic("index-zero", "index 0 is reserved");
                    return null;
                }

                if (!Orientation.IsValid(r.Code))
                {
                    v = Violation.Semantic("orientation-code", "orientation code outside the encoding (reserved bit set or a component at 127)");
                    return null;
                }
            }

            if (!records.Select(r => r.Index).ToList().StrictlyAscending())
            {
                v = Violation.Semantic("orientation-order", "orientation records must be in strictly ascending index order");
                return null;
            }

            return records;
        }

        private List<MotionRecord> ReadMotion(Frame f, Params e, out Violation v)
        {
            v = null;
            int n = MotionBlob.Count(f.Motion, e.Layout);
            if (n < 0)
            {
                v = Violation.Semantic("motion-stride", "motion length not a multiple of the record size");
                return null;
            }

            var records = n == 0 ? new List<MotionRecord>() : MotionBlob.Read(f.Motion, e.Layout);
            foreach (var r in records)
            {
                if (r.Index == 0)
                {
                    v = Violation.Semantic("index-zero", "index 0 is reserved");
                    return null;
                }
            }

            if (!records.Select(r => r.Index).ToList().StrictlyAscending())
            {
                v = Violation.Semantic("motion-order", "motion records must be in strictly ascending index order");
                return null;
            }

            return records;
        }
    }
}
