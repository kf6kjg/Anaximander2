using System;
using System.Collections.Generic;
using System.Linq;
using Anaximander.LiveMap.Visibility;

namespace Anaximander.LiveMap.StandIn
{
    /// <summary>What a built frame needs the batching layer to know.</summary>
    public sealed class BuiltFrame
    {
        public Frame Frame { get; set; }
        /// <summary>The frame hides an entity because of an opt-out: it must go out at once (producer.md, State changes).</summary>
        public bool UrgentHide { get; set; }
        /// <summary>The frame starts a new epoch (rotation, layout change, resumption, discard heal into a new epoch).</summary>
        public bool NewEpoch { get; set; }
        public bool IsSnapshot => Frame.Kind == FrameKind.Snapshot;
    }

    /// <summary>
    /// Builds the frames of one producer session from samples: indices, snapshots and deltas, state rate limits, aggregate counts, rotation, healing.
    /// It holds the producer's mapping from simulator objects to indices, which lives only here and is discarded at every rotation and at the session's end.
    /// Frame and message numbers are not assigned here: they are assigned when a message is handed to the socket (protocol.md, Time and sequence numbers).
    /// </summary>
    public sealed class ProducerEngine
    {
        private sealed class Entry
        {
            public long Id;
            public uint Index;
            public bool Live;
            public EntityState Sent;
            public ulong StateT;
            public long EndedAt = long.MinValue;
            public bool EverEnded;
            public MotionRecord Last;
            public bool HasLast;
            /// <summary>The orientation code last sent for this entity, while its sent state names an appearance.</summary>
            public uint LastOrientation;
            public bool HasOrientation;
            public bool Seen;

            public Entry Clone() { var c = (Entry)MemberwiseClone(); c.Sent = Sent?.Clone(); return c; }
        }

        private sealed class Chain
        {
            public bool Started;
            public uint Epoch;
            public ParamsRules.Mode Mode = ParamsRules.Mode.None;
            public uint Layout;
            public long LastSnapT = long.MinValue;
            public long EpochStartT;
            public int SinceSnapshot;
            public Chain Clone() => (Chain)MemberwiseClone();
        }

        private Dictionary<long, Entry> _entries = new Dictionary<long, Entry>();
        private Chain _chain = new Chain();
        private readonly Chain _relay = new Chain();
        private bool _healPending;
        private bool _healNewEpoch;
        private readonly IIndexSource _indices;

        public ProducerEngine(IIndexSource indices) => _indices = indices ?? new CryptoIndexSource();

        public int LiveCount => _entries.Values.Count(e => e.Live);
        public IEnumerable<uint> LiveIndices => _entries.Values.Where(e => e.Live).Select(e => e.Index);
        public bool HealPending => _healPending;
        public uint ChainEpoch => _chain.Epoch;

        // ---- state save/restore, for rebuilding a frame ----

        public object Save() => (_entries.ToDictionary(kv => kv.Key, kv => kv.Value.Clone()), _chain.Clone(), _healPending, _healNewEpoch);

        public void Restore(object saved)
        {
            var (entries, chain, heal, healNew) = ((Dictionary<long, Entry>, Chain, bool, bool))saved;
            _entries = entries.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
            _chain = chain.Clone();
            _healPending = heal;
            _healNewEpoch = healNew;
        }

        // ---- feedback from the sending side ----

        /// <summary>A frame was handed to the socket: the relay now knows it.</summary>
        public void OnHandedOver(Frame f, ParamsRules.Mode mode, uint layout)
        {
            bool newEpoch = !_relay.Started || f.Epoch > _relay.Epoch;
            _relay.Started = true;
            _relay.Epoch = f.Epoch;
            _relay.Mode = mode;
            if (f.Kind == FrameKind.Snapshot)
            {
                _relay.Layout = layout;
                _relay.LastSnapT = (long)f.TMs;
                _relay.SinceSnapshot = 0;
                if (newEpoch)
                {
                    _relay.EpochStartT = (long)f.TMs;
                }
            }
            else if (f.Kind == FrameKind.Delta)
            {
                _relay.SinceSnapshot++;
            }
        }

        /// <summary>Messages with frames were discarded unsent: the chain restarts from what the relay knows, with a snapshot next.</summary>
        public void OnDiscarded(bool framesWereLost, bool lostNewEpoch)
        {
            if (!framesWereLost)
            {
                return;
            }

            _chain = _relay.Clone();
            _healPending = true;
            _healNewEpoch |= lostNewEpoch;
        }

        /// <summary>Whether a snapshot may be sent now if the chain restarts from what the relay knows (a new epoch is exempt from the spacing).</summary>
        public bool SnapshotAllowedAfterDiscard(long tMs, long stateMinMs, uint layout) =>
            !_relay.Started || _relay.Mode != ParamsRules.Mode.Dots || layout != _relay.Layout || _relay.LastSnapT == long.MinValue || tMs - _relay.LastSnapT >= stateMinMs;

        /// <summary>A message with no frames that enters pause was handed over: the relay's live set is empty and a snapshot with the next epoch resumes.</summary>
        public void OnPauseHandedOver() => _relay.Mode = ParamsRules.Mode.Paused;

        public void EnterPause()
        {
            _entries.Clear();
            _chain.Mode = ParamsRules.Mode.Paused;
            _healPending = false;
            _healNewEpoch = false;
        }

        // ---- evaluation of a sample ----

        private sealed class Eval
        {
            public Candidate C;
            public bool Present;
            public bool Shown;
            public bool OptOutCaused;
        }

        private static List<Eval> Evaluate(Sample s, uint kinds)
        {
            var list = new List<Eval>(s.Candidates.Count);
            foreach (var c in s.Candidates)
            {
                bool reportable = Quantizer.IsReportable(c.X, c.Y, c.Z);
                bool allowed = (kinds & EntityKind.Bit(c.Appearance.Kind)) != 0;
                bool present = reportable && allowed;
                bool suppressed = false;
                if (present)
                {
                    suppressed = OptOutRules.Evaluate(s.OptOuts, c.OptOut, c.X, c.Y).Suppressed;
                }

                list.Add(new Eval { C = c, Present = present, Shown = present && c.Visible && !suppressed, OptOutCaused = present && suppressed });
            }

            return list;
        }

        /// <summary>The number of candidates that would be live now: visible, unsuppressed, of an allowed kind, inside the region.</summary>
        public static int CountShown(Sample s, uint kinds) => Evaluate(s, kinds).Count(e => e.Shown);

        // ---- frame building ----

        /// <summary>
        /// Builds the next frame, or returns null when nothing may be sent yet (a healing snapshot is due but the snapshot spacing does not allow it).
        /// </summary>
        public BuiltFrame Build(long tMs, Sample sample, Params e, Control c)
        {
            var mode = ParamsRules.ModeOf(e);
            if (mode == ParamsRules.Mode.Paused)
            {
                throw new InvalidOperationException("a paused producer builds no frames");
            }

            var evals = Evaluate(sample, e.Kinds);
            return mode == ParamsRules.Mode.Aggregate ? BuildAggregate(tMs, evals, e) : BuildDots(tMs, evals, e, c);
        }

        private static uint Encode(Candidate c) => LiveMap.Orientation.Encode(c.Rotation.X, c.Rotation.Y, c.Rotation.Z, c.Rotation.W);

        private BuiltFrame BuildAggregate(long t, List<Eval> evals, Params e)
        {
            var counts = AggregateCells.Compute(e.AggregateCellM, e.Kinds, evals.Where(x => x.Shown).Select(x => (x.C.Appearance.Kind, x.C.X, x.C.Y)));
            _entries.Clear();
            uint epoch = _chain.Started ? _chain.Epoch : 1;
            _chain.Started = true;
            _chain.Epoch = epoch;
            _chain.Mode = ParamsRules.Mode.Aggregate;
            _healPending = false;
            _healNewEpoch = false;
            return new BuiltFrame { Frame = new Frame { TMs = (ulong)t, Kind = FrameKind.Aggregate, Epoch = epoch, Aggregate = counts } };
        }

        private BuiltFrame BuildDots(long t, List<Eval> evals, Params e, Control c)
        {
            long stateMin = c.StateMinIntervalMs;
            bool required = !_chain.Started || _chain.Mode != ParamsRules.Mode.Dots || e.Layout != _chain.Layout;
            bool rotationDue = !required && t - _chain.EpochStartT >= (long)c.RotationIntervalS * 1000;
            bool periodicDue = !required && _chain.SinceSnapshot + 1 >= c.SnapshotIntervalFrames;
            bool snapshot = required || _healPending || rotationDue || periodicDue;
            bool newEpoch = required || rotationDue || (_healPending && _healNewEpoch);
            if (snapshot && !required && _chain.LastSnapT != long.MinValue && t - _chain.LastSnapT < stateMin)
            {
                if (_healPending)
                {
                    return null; // the healing snapshot has to wait for the snapshot spacing
                }

                snapshot = false;
                newEpoch = false;
            }

            foreach (var en in _entries.Values) { en.Seen = false; }
            foreach (var ev in evals)
            {
                if (_entries.TryGetValue(ev.C.Id, out var en)) { en.Seen = true; }
            }

            var built = snapshot ? BuildSnapshot(t, evals, e, newEpoch, stateMin, healing: _healPending) : BuildDelta(t, evals, e, stateMin);
            foreach (var kv in _entries.Where(kv => !kv.Value.Live && kv.Value.EverEnded && !kv.Value.Seen && t - kv.Value.EndedAt >= stateMin).ToList())
            {
                _entries.Remove(kv.Key);
            }

            return built;
        }

        private BuiltFrame BuildSnapshot(long t, List<Eval> evals, Params e, bool newEpoch, long stateMin, bool healing)
        {
            uint epoch = !_chain.Started ? 1 : newEpoch ? _chain.Epoch + 1 : _chain.Epoch;
            var used = new HashSet<uint>();
            var included = new List<(Entry Entry, Eval Eval)>();
            bool urgent = false;
            foreach (var ev in evals)
            {
                _entries.TryGetValue(ev.C.Id, out var en);
                if (en == null && ev.Shown)
                {
                    en = new Entry { Id = ev.C.Id };
                    _entries[ev.C.Id] = en;
                }

                if (en == null)
                {
                    continue;
                }

                if (ev.Shown && (en.Live || !en.EverEnded || t - en.EndedAt >= stateMin))
                {
                    if (newEpoch || !en.Live)
                    {
                        en.Index = 0; // drawn below
                        en.StateT = (ulong)t;
                        en.Sent = ev.C.Appearance.Clone();
                    }
                    else if (healing)
                    {
                        // The relay may never have seen this entity's add (it was in a discarded message): in a same-epoch snapshot it starts the
                        // rate-limit timer at the snapshot. Be conservative for every retained entity (gap B-05).
                        en.StateT = (ulong)t;
                    }

                    included.Add((en, ev));
                }
                else if (en.Live)
                {
                    urgent |= ev.OptOutCaused;
                    en.Live = false;
                    en.EverEnded = true;
                    en.EndedAt = t;
                }
            }

            // Entries absent from the sample have ended.
            foreach (var en in _entries.Values.Where(x => !x.Seen && x.Live && !included.Any(i => i.Entry == x)))
            {
                en.Live = false;
                en.EverEnded = true;
                en.EndedAt = t;
            }

            foreach (var (en, _) in included)
            {
                if (en.Index != 0) { used.Add(en.Index); }
            }

            foreach (var (en, _) in included)
            {
                if (en.Index == 0)
                {
                    en.Index = _indices.Next(i => used.Contains(i));
                    used.Add(en.Index);
                }

                en.Live = true;
            }

            included.Sort((a, b) => a.Entry.Index.CompareTo(b.Entry.Index));
            var frame = new Frame { TMs = (ulong)t, Kind = FrameKind.Snapshot, Epoch = epoch };
            var records = new List<MotionRecord>(included.Count);
            var orientation = new List<OrientationRecord>();
            foreach (var (en, ev) in included)
            {
                var st = en.Sent.Clone();
                st.Index = en.Index;
                st.Op = Op.Added;
                frame.States.Add(st);
                Quantizer.TryQuantize(e.Layout, st.Kind, ev.C.X, ev.C.Y, ev.C.Z, ev.C.Vx, ev.C.Vy, ev.C.Vz, en.Index, out var rec);
                records.Add(rec);
                en.Last = rec;
                en.HasLast = true;
                if (st.HasAppearance)
                {
                    en.LastOrientation = Encode(ev.C);
                    en.HasOrientation = true;
                    orientation.Add(new OrientationRecord(en.Index, en.LastOrientation));
                }
                else
                {
                    en.HasOrientation = false;
                }
            }

            frame.Motion = MotionBlob.Write(records, e.Layout);
            frame.Orientation = OrientationBlob.Write(orientation);
            _chain.Started = true;
            _chain.Epoch = epoch;
            _chain.Mode = ParamsRules.Mode.Dots;
            _chain.Layout = e.Layout;
            _chain.LastSnapT = t;
            _chain.SinceSnapshot = 0;
            if (newEpoch)
            {
                _chain.EpochStartT = t;
            }

            _healPending = false;
            _healNewEpoch = false;
            return new BuiltFrame { Frame = frame, NewEpoch = newEpoch, UrgentHide = urgent };
        }

        private BuiltFrame BuildDelta(long t, List<Eval> evals, Params e, long stateMin)
        {
            var frame = new Frame { TMs = (ulong)t, Kind = FrameKind.Delta, Epoch = _chain.Epoch };
            var states = new List<EntityState>();
            var records = new List<MotionRecord>();
            var orientation = new List<OrientationRecord>();
            bool urgent = false;
            var used = new HashSet<uint>(_entries.Values.Where(x => x.Live).Select(x => x.Index));
            var ended = new HashSet<uint>();
            var adds = new List<(Entry Entry, Eval Eval)>();

            foreach (var ev in evals)
            {
                _entries.TryGetValue(ev.C.Id, out var en);
                if (en != null && en.Live)
                {
                    if (!ev.Present || !ev.Shown)
                    {
                        states.Add(new EntityState { Index = en.Index, Op = ev.Present ? Op.Hidden : Op.Removed });
                        urgent |= ev.OptOutCaused;
                        ended.Add(en.Index);
                        en.Live = false;
                        en.EverEnded = true;
                        en.EndedAt = t;
                        en.HasLast = false;
                        continue;
                    }

                    if (!ev.C.Appearance.SameAppearance(en.Sent) && t - (long)en.StateT >= stateMin)
                    {
                        var st = ev.C.Appearance.Clone();
                        st.Index = en.Index;
                        st.Op = Op.Updated;
                        states.Add(st);
                        en.Sent = ev.C.Appearance.Clone();
                        en.StateT = (ulong)t;
                    }

                    Quantizer.TryQuantize(e.Layout, en.Sent.Kind, ev.C.X, ev.C.Y, ev.C.Z, ev.C.Vx, ev.C.Vy, ev.C.Vz, en.Index, out var rec);
                    if (!en.HasLast || !en.Last.SameMotion(rec))
                    {
                        records.Add(rec);
                        en.Last = rec;
                        en.HasLast = true;
                    }

                    // Orientation is pose: it follows the entity every frame (not the state interval), while the state that was sent names an appearance.
                    if (en.Sent.HasAppearance)
                    {
                        uint code = Encode(ev.C);
                        if (!en.HasOrientation || en.LastOrientation != code)
                        {
                            orientation.Add(new OrientationRecord(en.Index, code));
                            en.LastOrientation = code;
                            en.HasOrientation = true;
                        }
                    }
                    else
                    {
                        en.HasOrientation = false;
                    }
                }
                else if (ev.Shown)
                {
                    if (en == null)
                    {
                        en = new Entry { Id = ev.C.Id };
                        _entries[ev.C.Id] = en;
                    }

                    if (!en.EverEnded || t - en.EndedAt >= stateMin)
                    {
                        adds.Add((en, ev));
                    }
                }
            }

            // Entries the sample no longer lists have been derezzed or left.
            foreach (var en in _entries.Values.Where(x => x.Live && !x.Seen).ToList())
            {
                states.Add(new EntityState { Index = en.Index, Op = Op.Removed });
                ended.Add(en.Index);
                en.Live = false;
                en.EverEnded = true;
                en.EndedAt = t;
                en.HasLast = false;
            }

            foreach (var (en, ev) in adds)
            {
                en.Index = _indices.Next(i => used.Contains(i) || ended.Contains(i));
                used.Add(en.Index);
                en.Live = true;
                en.Sent = ev.C.Appearance.Clone();
                en.StateT = (ulong)t;
                var st = en.Sent.Clone();
                st.Index = en.Index;
                st.Op = Op.Added;
                states.Add(st);
                Quantizer.TryQuantize(e.Layout, st.Kind, ev.C.X, ev.C.Y, ev.C.Z, ev.C.Vx, ev.C.Vy, ev.C.Vz, en.Index, out var rec);
                records.Add(rec);
                en.Last = rec;
                en.HasLast = true;
                en.HasOrientation = st.HasAppearance;
                if (st.HasAppearance)
                {
                    en.LastOrientation = Encode(ev.C);
                    orientation.Add(new OrientationRecord(en.Index, en.LastOrientation));
                }
            }

            states.Sort((a, b) => a.Index.CompareTo(b.Index));
            records.Sort((a, b) => a.Index.CompareTo(b.Index));
            orientation.Sort((a, b) => a.Index.CompareTo(b.Index));
            foreach (var s in states) { frame.States.Add(s); }
            frame.Motion = MotionBlob.Write(records, e.Layout);
            frame.Orientation = OrientationBlob.Write(orientation);
            _chain.SinceSnapshot++;
            return new BuiltFrame { Frame = frame, UrgentHide = urgent };
        }
    }
}
