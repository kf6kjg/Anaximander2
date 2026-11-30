using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Anaximander.LiveMap.Relay
{
    internal enum HubEventKind
    {
        /// <summary>Changes within the epoch: a producer delta, or a same-epoch producer snapshot expressed as its changes.</summary>
        Delta,
        /// <summary>The producer reassigned indices (new-epoch snapshot: stream start, rotation, layout change, resumption).</summary>
        Reset,
        /// <summary>A producer aggregate frame.</summary>
        Aggregate,
        /// <summary>The producer entered pause (a message without frames).</summary>
        Pause,
    }

    /// <summary>One entity change in a published frame. Hidden is already collapsed into removed: the public never sees it.</summary>
    internal struct Change
    {
        public uint Index;
        public uint Op;              // Op.Added, Op.Updated or Op.Removed
        public EntityState State;    // added and updated: the complete current state (op 0)
        public uint OldKind;         // updated and removed: the kind before the change
        public MotionRecord Record;  // added; updated when the kind changed (the latest record, for a subscriber's kinds filter)
        public bool HasRecord;
    }

    /// <summary>One published producer frame (or pause), in the form subscriber streams are built from.</summary>
    internal sealed class HubEvent
    {
        public long Seq;
        public HubEventKind Kind;
        public ulong ProducerT;
        public Params Effective;
        public uint Layout;
        public List<Change> Changes;
        public List<(MotionRecord Record, uint Kind)> Motion;
        /// <summary>Producer aggregate counts and their cell.</summary>
        public byte[] Aggregate;
        public uint AggregateCell;
        /// <summary>Dots frames: counts per 16 m cell and kind after the frame, for aggregates the relay derives.</summary>
        public byte[] Counts16;
        public int Bytes;
    }

    internal sealed class HubEntity
    {
        public EntityState State;
        public MotionRecord Record;
    }

    /// <summary>
    /// One region as subscribers see it: the published state (the current live set, or the last aggregate; no history), a short window of
    /// recent published frames kept only until every subscriber of the region has been sent them (bounded), the operator delay buffer,
    /// and the region's subscriber streams. All fields are guarded by <see cref="Gate"/>.
    /// </summary>
    internal sealed class RegionHub
    {
        public const int MaxEvents = 64;
        public const int MaxEventBytes = 1024 * 1024;

        private readonly RelayOptions _options;
        private readonly Queue<(long Gen, long Due, RegionData Message, int Bytes)> _delayed = new Queue<(long, long, RegionData, int)>();
        private int _delayedBytes;

        public RegionHub(Guid regionId, uint gridX, uint gridY, RelayOptions options)
        {
            RegionId = regionId;
            GridX = gridX;
            GridY = gridY;
            _options = options;
        }

        public readonly object Gate = new object();
        public Guid RegionId { get; }
        public uint GridX { get; }
        public uint GridY { get; }

        /// <summary>The generation of the session currently allowed to publish (0 when none).</summary>
        public long CurrentGen { get; private set; }

        // ---- published state ----
        public long PublishedGen { get; private set; }
        public bool HasFrame { get; private set; }
        public ParamsRules.Mode Mode { get; private set; } = ParamsRules.Mode.None;
        public uint Epoch { get; private set; }
        public uint Layout { get; private set; }
        public Params Effective { get; private set; }
        public ulong LastT { get; private set; }
        public SortedDictionary<uint, HubEntity> Live { get; } = new SortedDictionary<uint, HubEntity>();
        public byte[] ProducerAggregate { get; private set; }
        public uint ProducerCell { get; private set; }
        public byte[] Counts16 { get; private set; }
        public long Seq { get; private set; }
        public List<HubEvent> Events { get; } = new List<HubEvent>();
        private int _eventBytes;

        /// <summary>The producer is gone (connection ended without a clean close, or superseded) and no new session's data has been published yet.</summary>
        public bool Stale { get; private set; }
        public long GoneAt { get; private set; } = long.MaxValue;
        public bool Gone { get; private set; }
        public HashSet<SubRegion> Subs { get; } = new HashSet<SubRegion>();
        public int DelayedCount => _delayed.Count;

        /// <summary>A subscriber stream can start: a frame or a pause was published, or the region is stale with something to show.</summary>
        public bool StreamAvailable => PublishedGen != 0 && (HasFrame || Mode == ParamsRules.Mode.Paused);

        /// <summary>Live entities of the given kinds (for the per-tile dot cap).</summary>
        public int LiveCount(uint kinds)
        {
            if (Mode != ParamsRules.Mode.Dots) { return 0; }
            int n = 0;
            foreach (var e in Live.Values)
            {
                if ((kinds & EntityKind.Bit(e.State.Kind)) != 0) { n++; }
            }

            return n;
        }

        // ---- session lifecycle (called under the registry's lock) ----

        public List<SubRegion> BeginSession(long gen)
        {
            lock (Gate)
            {
                CurrentGen = gen;
                DropDelayed();
                GoneAt = long.MaxValue;
                if (PublishedGen != 0 && PublishedGen != gen)
                {
                    Stale = true; // the old stream ends; subscribers see it stale until the new session's data is published
                }

                return Subs.ToList();
            }
        }

        /// <summary>The session ended: a clean close ends the region at once (returns true: gone), otherwise it is stale for the grace period.</summary>
        public bool EndSession(long gen, bool clean, long now, out List<SubRegion> subs)
        {
            lock (Gate)
            {
                subs = Subs.ToList();
                if (gen != CurrentGen)
                {
                    return false;
                }

                CurrentGen = 0;
                DropDelayed();
                if (clean || PublishedGen == 0)
                {
                    Gone = true;
                    return true;
                }

                Stale = true;
                GoneAt = now + _options.StaleGraceMs;
                return false;
            }
        }

        public List<SubRegion> MarkGone()
        {
            lock (Gate)
            {
                Gone = true;
                CurrentGen = 0;
                DropDelayed();
                Events.Clear();
                _eventBytes = 0;
                return Subs.ToList();
            }
        }

        private void DropDelayed()
        {
            _delayed.Clear();
            _delayedBytes = 0;
        }

        // ---- data ----

        /// <summary>A validated producer message: published now, or held for the operator delay. False when the delay buffer is full.</summary>
        public bool Accept(long gen, RegionData message, int bytes, long now, out List<SubRegion> notify)
        {
            notify = null;
            lock (Gate)
            {
                if (gen != CurrentGen || Gone)
                {
                    return true;
                }

                if (_options.DelayMs <= 0)
                {
                    notify = PublishLocked(gen, message);
                    return true;
                }

                if (_delayedBytes + bytes > _options.MaxDelayBufferBytes)
                {
                    return false;
                }

                _delayed.Enqueue((gen, now + _options.DelayMs, message, bytes));
                _delayedBytes += bytes;
                return true;
            }
        }

        /// <summary>Publishes delayed messages that are due. Returns the streams to wake, or null.</summary>
        public List<SubRegion> ReleaseDue(long now)
        {
            lock (Gate)
            {
                List<SubRegion> notify = null;
                while (_delayed.Count > 0 && _delayed.Peek().Due <= now)
                {
                    var (gen, _, message, bytes) = _delayed.Dequeue();
                    _delayedBytes -= bytes;
                    if (gen == CurrentGen && !Gone)
                    {
                        notify = PublishLocked(gen, message);
                    }
                }

                return notify;
            }
        }

        private List<SubRegion> PublishLocked(long gen, RegionData d)
        {
            if (gen != PublishedGen)
            {
                // A new session's first published message: the region starts from nothing.
                Live.Clear();
                HasFrame = false;
                Mode = ParamsRules.Mode.None;
                Epoch = 0;
                Layout = 0;
                ProducerAggregate = null;
                Counts16 = null;
                Events.Clear();
                _eventBytes = 0;
                PublishedGen = gen;
            }

            Stale = false;
            var e = d.Effective;
            long seqBefore = Seq;
            if (e.Paused)
            {
                if (Mode != ParamsRules.Mode.Paused)
                {
                    Live.Clear();
                    ProducerAggregate = null;
                    Counts16 = null;
                    Mode = ParamsRules.Mode.Paused;
                    Add(new HubEvent { Kind = HubEventKind.Pause, ProducerT = LastT, Effective = e.Clone(), Layout = e.Layout, Bytes = 16 });
                }
            }
            else
            {
                foreach (var f in d.Frames)
                {
                    Add(ApplyFrame(f, e));
                }
            }

            Effective = e.Clone();
            return Seq != seqBefore ? Subs.ToList() : null; // a heartbeat changes nothing subscribers see
        }

        private HubEvent ApplyFrame(Frame f, Params e)
        {
            HubEvent ev;
            switch (f.Kind)
            {
                case FrameKind.Aggregate:
                    Live.Clear();
                    Mode = ParamsRules.Mode.Aggregate;
                    Epoch = f.Epoch;
                    ProducerAggregate = f.Aggregate;
                    ProducerCell = e.AggregateCellM;
                    Counts16 = null;
                    ev = new HubEvent { Kind = HubEventKind.Aggregate, Aggregate = f.Aggregate, AggregateCell = e.AggregateCellM, Bytes = 32 + f.Aggregate.Length };
                    break;
                case FrameKind.Snapshot:
                    ev = ApplySnapshot(f, e);
                    break;
                default:
                    ev = ApplyDelta(f, e);
                    break;
            }

            if (Mode == ParamsRules.Mode.Dots)
            {
                Counts16 = ComputeCounts16();
                ev.Counts16 = Counts16;
                ev.Bytes += Counts16.Length;
            }

            HasFrame = true;
            LastT = f.TMs;
            ev.ProducerT = f.TMs;
            ev.Effective = e.Clone();
            ev.Layout = e.Layout;
            return ev;
        }

        private HubEvent ApplySnapshot(Frame f, Params e)
        {
            var records = MotionBlob.Count(f.Motion, e.Layout) > 0 ? MotionBlob.Read(f.Motion, e.Layout) : new List<MotionRecord>();
            bool reset = !HasFrame || Mode != ParamsRules.Mode.Dots || f.Epoch != Epoch || e.Layout != Layout;
            if (reset)
            {
                Live.Clear();
                for (int i = 0; i < f.States.Count; i++)
                {
                    Live[f.States[i].Index] = new HubEntity { State = Plain(f.States[i]), Record = records[i] };
                }

                Mode = ParamsRules.Mode.Dots;
                Epoch = f.Epoch;
                Layout = e.Layout;
                ProducerAggregate = null;
                return new HubEvent { Kind = HubEventKind.Reset, Bytes = 32 };
            }

            // A same-epoch snapshot: authoritative; published as the changes it makes (an index that was live is the same entity).
            var changes = new List<Change>();
            var motion = new List<(MotionRecord, uint)>();
            var next = new SortedDictionary<uint, HubEntity>();
            for (int i = 0; i < f.States.Count; i++)
            {
                next[f.States[i].Index] = new HubEntity { State = Plain(f.States[i]), Record = records[i] };
            }

            using (var oldIt = Live.GetEnumerator())
            using (var newIt = next.GetEnumerator())
            {
                bool hasOld = oldIt.MoveNext(), hasNew = newIt.MoveNext();
                while (hasOld || hasNew)
                {
                    if (hasOld && (!hasNew || oldIt.Current.Key < newIt.Current.Key))
                    {
                        changes.Add(new Change { Index = oldIt.Current.Key, Op = Op.Removed, OldKind = oldIt.Current.Value.State.Kind });
                        hasOld = oldIt.MoveNext();
                    }
                    else if (hasNew && (!hasOld || newIt.Current.Key < oldIt.Current.Key))
                    {
                        var n = newIt.Current.Value;
                        changes.Add(new Change { Index = newIt.Current.Key, Op = Op.Added, State = n.State, Record = n.Record, HasRecord = true });
                        motion.Add((n.Record, n.State.Kind));
                        hasNew = newIt.MoveNext();
                    }
                    else
                    {
                        var o = oldIt.Current.Value;
                        var n = newIt.Current.Value;
                        if (!o.State.SameAppearance(n.State))
                        {
                            changes.Add(new Change
                            {
                                Index = newIt.Current.Key, Op = Op.Updated, State = n.State, OldKind = o.State.Kind,
                                Record = n.Record, HasRecord = o.State.Kind != n.State.Kind,
                            });
                        }

                        if (!o.Record.SameMotion(n.Record))
                        {
                            motion.Add((n.Record, n.State.Kind));
                        }

                        hasOld = oldIt.MoveNext();
                        hasNew = newIt.MoveNext();
                    }
                }
            }

            Live.Clear();
            foreach (var kv in next) { Live[kv.Key] = kv.Value; }
            return new HubEvent { Kind = HubEventKind.Delta, Changes = changes, Motion = motion, Bytes = 32 + changes.Count * 40 + motion.Count * 32 };
        }

        private HubEvent ApplyDelta(Frame f, Params e)
        {
            var records = MotionBlob.Count(f.Motion, e.Layout) > 0 ? MotionBlob.Read(f.Motion, e.Layout) : new List<MotionRecord>();
            var byIndex = new Dictionary<uint, MotionRecord>(records.Count);
            foreach (var r in records) { byIndex[r.Index] = r; }
            var changes = new List<Change>(f.States.Count);
            foreach (var s in f.States)
            {
                switch (s.Op)
                {
                    case Op.Added:
                    {
                        var rec = byIndex[s.Index];
                        var state = Plain(s);
                        Live[s.Index] = new HubEntity { State = state, Record = rec };
                        changes.Add(new Change { Index = s.Index, Op = Op.Added, State = state, Record = rec, HasRecord = true });
                        break;
                    }

                    case Op.Updated:
                    {
                        var le = Live[s.Index];
                        uint oldKind = le.State.Kind;
                        var state = Plain(s);
                        le.State = state;
                        var rec = byIndex.TryGetValue(s.Index, out var r) ? r : le.Record;
                        changes.Add(new Change { Index = s.Index, Op = Op.Updated, State = state, OldKind = oldKind, Record = rec, HasRecord = oldKind != state.Kind });
                        break;
                    }

                    default: // hidden and removed: the public sees both as removed
                    {
                        uint oldKind = Live[s.Index].State.Kind;
                        Live.Remove(s.Index);
                        changes.Add(new Change { Index = s.Index, Op = Op.Removed, OldKind = oldKind });
                        break;
                    }
                }
            }

            var motion = new List<(MotionRecord, uint)>(records.Count);
            foreach (var r in records)
            {
                var le = Live[r.Index];
                le.Record = r;
                motion.Add((r, le.State.Kind));
            }

            return new HubEvent { Kind = HubEventKind.Delta, Changes = changes, Motion = motion, Bytes = 32 + changes.Count * 40 + motion.Count * 32 };
        }

        private static EntityState Plain(EntityState s)
        {
            var c = s.Clone();
            c.Op = 0;
            return c;
        }

        /// <summary>Counts per 16 m cell and kind (4 blocks of 16 x 16, row-major from the south-west), saturating at 255.</summary>
        private byte[] ComputeCounts16()
        {
            var counts = new byte[4 * 256];
            foreach (var le in Live.Values)
            {
                uint kind = le.State.Kind;
                if (kind < 1 || kind > 4) { continue; }
                int i, j;
                if (Layout == LiveMap.Layout.Full) { i = le.Record.X >> 12; j = le.Record.Y >> 12; }
                else { i = le.Record.X >> 4; j = le.Record.Y >> 4; }
                int k = (int)(kind - 1) * 256 + j * 16 + i;
                if (counts[k] < 255) { counts[k]++; }
            }

            return counts;
        }

        private void Add(HubEvent ev)
        {
            ev.Seq = ++Seq;
            Events.Add(ev);
            _eventBytes += ev.Bytes;
            Trim();
        }

        /// <summary>
        /// Drops published frames that every current subscriber stream has been sent, and in any case keeps at most
        /// <see cref="MaxEvents"/> frames and <see cref="MaxEventBytes"/> bytes (a stream that falls behind that window jumps to the current state).
        /// </summary>
        public void Trim()
        {
            long min = Seq;
            foreach (var s in Subs)
            {
                if (s.Generation == PublishedGen && s.Started)
                {
                    min = Math.Min(min, Volatile.Read(ref s.Cursor));
                }
            }

            int drop = 0;
            int bytes = _eventBytes;
            while (drop < Events.Count)
            {
                int left = Events.Count - drop;
                bool sent = Events[drop].Seq <= min;
                bool over = left > MaxEvents || (bytes > MaxEventBytes && left > 1);
                if (!sent && !over)
                {
                    break;
                }

                bytes -= Events[drop].Bytes;
                drop++;
            }

            if (drop > 0)
            {
                Events.RemoveRange(0, drop);
                _eventBytes = Events.Count == 0 ? 0 : bytes;
            }
        }

        public int EventBytes => _eventBytes;

        /// <summary>The published frames after a cursor, or null when the window no longer holds them all.</summary>
        public List<HubEvent> EventsAfter(long cursor)
        {
            if (cursor >= Seq)
            {
                return new List<HubEvent>();
            }

            if (Events.Count == 0 || Events[0].Seq > cursor + 1)
            {
                return null;
            }

            int start = (int)(cursor + 1 - Events[0].Seq);
            return Events.GetRange(start, Events.Count - start);
        }
    }
}
