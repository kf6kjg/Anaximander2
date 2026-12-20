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
        public uint Orientation;     // added and updated: the entity's latest orientation code, when it has one
        public bool HasOrientation;
        public bool OldAppearance;   // updated: whether the state before named an appearance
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
        /// <summary>Orientation records published by this frame, with the entity's kind (as for motion).</summary>
        public List<(OrientationRecord Record, uint Kind)> Orientation = new List<(OrientationRecord, uint)>();
        /// <summary>Producer aggregate counts and their cell.</summary>
        public byte[] Aggregate;
        public uint AggregateCell;
        /// <summary>Dots frames: counts per 16 m cell and kind after the frame, for aggregates the relay derives.</summary>
        public byte[] Counts16;
        public int Bytes;
        /// <summary>A relay-made frame delivering ends at a session's end (H-1).</summary>
        public bool Flush;

        /// <summary>Bytes of the shared delta templates built for this frame (counted toward the window cap).</summary>
        public long TemplateBytes;

        /// <summary>
        /// This frame's subscriber delta, shared by every up-to-date stream with the same kinds masks and layout (the states and motion are
        /// read-only once built; each stream wraps them in its own numbered frame). Built once instead of once per subscriber.
        /// </summary>
        public System.Collections.Concurrent.ConcurrentDictionary<(uint Start, uint End, uint Layout), Frame> Merged =
            new System.Collections.Concurrent.ConcurrentDictionary<(uint, uint, uint), Frame>();
    }

    /// <summary>
    /// An immutable view of a region's published state, replaced atomically on every change (H-2): subscriber streams are built
    /// from it without the region's lock, so a producer's Accept never waits behind subscriber builds. Only a snapshot from dots copies
    /// the live set, briefly, under the lock.
    /// </summary>
    internal sealed class HubView
    {
        public long Seq;
        public long PublishedGen;
        public bool HasFrame;
        public ParamsRules.Mode Mode = ParamsRules.Mode.None;
        public uint Layout;
        public Params Effective;
        public ulong LastT;
        public byte[] ProducerAggregate;
        public uint ProducerCell;
        public byte[] Counts16;
        public bool Stale;
        public bool Gone;
        public HubEvent[] Window = Array.Empty<HubEvent>();
        /// <summary>The previous generation's unsent frames, kept so its streams can deliver pending ends before they go stale (H-1).</summary>
        public long RetiredGen;
        public HubEvent[] Retired = Array.Empty<HubEvent>();
        /// <summary>Live entities per kind (index kind - 1), for the per-tile dot cap without walking the live set.</summary>
        public int[] LiveByKind = new int[4];
        /// <summary>Relay time minus producer time, the smallest seen this generation: maps producer time to the relay's clock (R3 M-1).</summary>
        public long Offset = long.MaxValue;
        /// <summary>The ends in a dropped session's delayed aggregate frames cannot be derived: aggregate streams restart stale and empty (R3 L-2).</summary>
        public bool AggregateEndsUnknown;

        public bool StreamAvailable => PublishedGen != 0 && (HasFrame || Mode == ParamsRules.Mode.Paused);

        public int LiveCount(uint kinds)
        {
            if (Mode != ParamsRules.Mode.Dots) { return 0; }
            int n = 0;
            for (int k = 0; k < 4; k++) { if ((kinds & (1u << k)) != 0) { n += LiveByKind[k]; } }
            return n;
        }

        /// <summary>The published frames after a cursor, or null when the window no longer holds them all.</summary>
        public List<HubEvent> EventsAfter(long cursor) => After(Window, cursor, Seq);

        public List<HubEvent> RetiredAfter(long cursor) =>
            Retired.Length == 0 ? null : After(Retired, cursor, Retired[^1].Seq);

        private static List<HubEvent> After(HubEvent[] w, long cursor, long last)
        {
            if (cursor >= last)
            {
                return new List<HubEvent>();
            }

            if (w.Length == 0 || w[0].Seq > cursor + 1)
            {
                return null;
            }

            int start = (int)(cursor + 1 - w[0].Seq);
            var list = new List<HubEvent>(w.Length - start);
            for (int i = start; i < w.Length; i++) { list.Add(w[i]); }
            return list;
        }
    }

    internal sealed class HubEntity
    {
        public EntityState State;
        public MotionRecord Record;
        public uint Orientation;
        public bool HasOrientation;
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
        private System.Collections.Immutable.ImmutableHashSet<SubRegion> _subs = System.Collections.Immutable.ImmutableHashSet<SubRegion>.Empty;

        /// <summary>The region's subscriber streams: an immutable set, swapped without the region's lock (R3 N-2).</summary>
        public System.Collections.Immutable.ImmutableHashSet<SubRegion> Subs => Volatile.Read(ref _subs);
        private long _offset = long.MaxValue;
        private bool _aggregateEndsUnknown;
        private long _templateBytes;
        private volatile HubView _view = new HubView();
        private HubEvent[] _retired = Array.Empty<HubEvent>();
        private long _retiredGen;
        private readonly int[] _liveByKind = new int[4];
        public int DelayedCount => _delayed.Count;

        /// <summary>The current published view (lock-free).</summary>
        public HubView View => _view;

        /// <summary>The region's subscriber streams, as a snapshot (lock-free).</summary>
        public System.Collections.Immutable.ImmutableHashSet<SubRegion> SubsSnapshot => Volatile.Read(ref _subs);

        public void AddSub(SubRegion s) => System.Collections.Immutable.ImmutableInterlocked.Update(ref _subs, (set, x) => set.Add(x), s);

        public void RemoveSub(SubRegion s) => System.Collections.Immutable.ImmutableInterlocked.Update(ref _subs, (set, x) => set.Remove(x), s);

        /// <summary>
        /// A shared delta template was built for one of this region's frames: its size counts toward the window's byte cap (R3 L-3).
        /// </summary>
        public void CountTemplate(HubEvent e, int bytes)
        {
            Interlocked.Add(ref e.TemplateBytes, bytes);
            Interlocked.Add(ref _templateBytes, bytes);
        }

        public long TemplateBytes => Interlocked.Read(ref _templateBytes);

        /// <summary>A copy of the live set if the view <paramref name="seq"/> is still current (otherwise null: build from a newer view).</summary>
        public List<(uint Index, EntityState State, MotionRecord Record, uint? Orientation)> CopyLive(long seq)
        {
            lock (Gate)
            {
                if (Seq != seq)
                {
                    return null;
                }

                var list = new List<(uint, EntityState, MotionRecord, uint?)>(Live.Count);
                foreach (var kv in Live) { list.Add((kv.Key, kv.Value.State, kv.Value.Record, kv.Value.HasOrientation ? kv.Value.Orientation : null)); }
                return list;
            }
        }

        private void PublishView()
        {
            if (_sprites.Count != 0)
            {
                if (Stale || Gone || Mode != ParamsRules.Mode.Dots) _sprites.Clear();
                else foreach (var index in _sprites.Keys.Where(i => !Live.TryGetValue(i, out var e) || e.State.SpriteReference == null).ToArray())
                    _sprites.Remove(index);
            }
            _view = new HubView
            {
                Seq = Seq, PublishedGen = PublishedGen, HasFrame = HasFrame, Mode = Mode, Layout = Layout, Effective = Effective?.Clone(),
                LastT = LastT, ProducerAggregate = ProducerAggregate, ProducerCell = ProducerCell, Counts16 = Counts16, Stale = Stale, Gone = Gone,
                Window = Events.ToArray(), RetiredGen = _retiredGen, Retired = _retired, LiveByKind = (int[])_liveByKind.Clone(),
                Offset = _offset, AggregateEndsUnknown = _aggregateEndsUnknown,
            };
        }

        private void CountKinds()
        {
            Array.Clear(_liveByKind);
            foreach (var e in Live.Values)
            {
                uint k = e.State.Kind;
                if (k >= 1 && k <= 4) { _liveByKind[k - 1]++; }
            }
        }

        /// <summary>A subscriber stream can start: a frame or a pause was published, or the region is stale with something to show.</summary>
        public bool StreamAvailable => PublishedGen != 0 && (HasFrame || Mode == ParamsRules.Mode.Paused);

        // ---- session lifecycle (called under the registry's lock) ----

        public List<SubRegion> BeginSession(long gen)
        {
            lock (Gate)
            {
                ApplyBufferedEnds(); // the superseded session's buffered hides and removals are never lost (H-1)
                CurrentGen = gen;
                DropDelayed();
                GoneAt = long.MaxValue;
                if (PublishedGen != 0 && PublishedGen != gen)
                {
                    Stale = true; // the old stream ends; subscribers see it stale until the new session's data is published
                }

                PublishView();
                return _subs.ToList();
            }
        }

        /// <summary>The session ended: a clean close ends the region at once (returns true: gone), otherwise it is stale for the grace period.</summary>
        public bool EndSession(long gen, bool clean, long now, out List<SubRegion> subs)
        {
            lock (Gate)
            {
                subs = _subs.ToList();
                if (gen != CurrentGen)
                {
                    return false;
                }

                ApplyBufferedEnds(); // buffered hides and removals reach subscribers at once; other buffered data is dropped (H-1)
                CurrentGen = 0;
                DropDelayed();
                if (clean || PublishedGen == 0)
                {
                    Gone = true;
                    PublishView();
                    return true;
                }

                Stale = true;
                GoneAt = now + _options.StaleGraceMs;
                PublishView();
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
                Interlocked.Exchange(ref _templateBytes, 0);
                _retired = Array.Empty<HubEvent>();
                PublishView();
                return _subs.ToList();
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
                    notify = PublishLocked(gen, message, now);
                    return true;
                }

                // Bounded by what is held (decoded objects), not the wire size (L-3).
                int held = DecodedEstimate(message, bytes);
                if (_delayedBytes + held > _options.MaxDelayBufferBytes)
                {
                    return false;
                }

                _delayed.Enqueue((gen, now + _options.DelayMs, message, held));
                _delayedBytes += held;
                return true;
            }
        }

        /// <summary>An estimate of the memory a decoded message holds: about 72 bytes per state, 96 per frame, its blobs and the wire size.</summary>
        internal static int DecodedEstimate(RegionData d, int wireBytes)
        {
            long n = wireBytes + 256;
            foreach (var f in d.Frames)
            {
                n += 96 + f.States.Count * 72L + (f.Motion?.Length ?? 0) + (f.Aggregate?.Length ?? 0);
            }

            return (int)Math.Min(int.MaxValue, n);
        }

        /// <summary>
        /// At the end or supersession of a session, the hides and removals in its delayed, unpublished messages are applied to the
        /// published state at once, as one relay-made frame that only removes; the rest of those messages is dropped (H-1,
        /// spec decision R2-1). A buffered mode change, new epoch or pause ends every published entity.
        /// </summary>
        private void ApplyBufferedEnds()
        {
            if (_delayed.Count > 0 && PublishedGen != 0 && Mode == ParamsRules.Mode.Aggregate && _delayed.Any(x => x.Gen == PublishedGen))
            {
                // Aggregate counts carry no ends to apply: the streams that show them restart stale and empty instead (R3 L-2).
                _aggregateEndsUnknown = true;
                return;
            }

            if (_delayed.Count == 0 || PublishedGen == 0 || Mode != ParamsRules.Mode.Dots || Live.Count == 0)
            {
                return;
            }

            var ended = new SortedSet<uint>();
            var shadowed = new HashSet<uint>(); // indices added inside the buffer: their later ends are not the published entity's
            bool all = false;
            uint epoch = Epoch;
            foreach (var (gen, _, m, _) in _delayed)
            {
                if (gen != PublishedGen) { continue; }
                if (m.Effective.Paused || m.Effective.AggregateCellM != 0 || m.Effective.Layout != Layout) { all = true; break; }
                foreach (var f in m.Frames)
                {
                    if (f.Kind != FrameKind.Delta && (f.Kind != FrameKind.Snapshot || f.Epoch != epoch)) { all = true; break; }
                    if (f.Kind == FrameKind.Snapshot)
                    {
                        var keep = new HashSet<uint>(f.States.Select(x => x.Index));
                        foreach (var i in Live.Keys) { if (!keep.Contains(i) && !shadowed.Contains(i)) { ended.Add(i); } }
                        continue;
                    }

                    foreach (var st in f.States)
                    {
                        if (st.Op == Op.Added) { shadowed.Add(st.Index); }
                        else if ((st.Op == Op.Hidden || st.Op == Op.Removed) && !shadowed.Contains(st.Index) && Live.ContainsKey(st.Index)) { ended.Add(st.Index); }
                    }
                }

                if (all) { break; }
            }

            if (all)
            {
                foreach (var i in Live.Keys) { ended.Add(i); }
            }

            if (ended.Count == 0)
            {
                return;
            }

            var changes = new List<Change>();
            foreach (uint i in ended)
            {
                changes.Add(new Change { Index = i, Op = Op.Removed, OldKind = Live[i].State.Kind });
                Live.Remove(i);
            }

            CountKinds();
            Counts16 = ComputeCounts16();
            LastT += 1;
            Add(new HubEvent
            {
                Kind = HubEventKind.Delta, Changes = changes, Motion = new List<(MotionRecord, uint)>(), ProducerT = LastT, Effective = Effective.Clone(),
                Layout = Layout, Counts16 = Counts16, Bytes = 32 + changes.Count * 40 + Counts16.Length, Flush = true,
            });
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
                        notify = PublishLocked(gen, message, now);
                    }
                }

                return notify;
            }
        }

        private List<SubRegion> PublishLocked(long gen, RegionData d, long now)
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
                // The old generation's unsent frames stay available to its streams (H-1): they deliver pending ends, then show stale.
                _retired = Events.ToArray();
                _retiredGen = PublishedGen;
                Events.Clear();
                _eventBytes = 0;
                Interlocked.Exchange(ref _templateBytes, 0);
                PublishedGen = gen;
                _offset = long.MaxValue;
                _aggregateEndsUnknown = false;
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
                    _offset = Math.Min(_offset, now - (long)Math.Min(f.TMs, (ulong)long.MaxValue / 2));
                    Add(ApplyFrame(f, e));
                }
            }

            Effective = e.Clone();
            CountKinds();
            PublishView();
            return Seq != seqBefore ? _subs.ToList() : null; // a heartbeat changes nothing subscribers see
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
            var orientations = OrientationsOf(f);
            HubEntity Entity(int i) => NewEntity(f.States[i], records[i], orientations);
            bool reset = !HasFrame || Mode != ParamsRules.Mode.Dots || f.Epoch != Epoch || e.Layout != Layout;
            if (reset)
            {
                Live.Clear();
                for (int i = 0; i < f.States.Count; i++)
                {
                    Live[f.States[i].Index] = Entity(i);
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
            var orientation = new List<(OrientationRecord, uint)>();
            var next = new SortedDictionary<uint, HubEntity>();
            for (int i = 0; i < f.States.Count; i++)
            {
                next[f.States[i].Index] = Entity(i);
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
                        changes.Add(new Change { Index = newIt.Current.Key, Op = Op.Added, State = n.State, Record = n.Record, HasRecord = true, Orientation = n.Orientation, HasOrientation = n.HasOrientation });
                        motion.Add((n.Record, n.State.Kind));
                        if (n.HasOrientation) { orientation.Add((new OrientationRecord(newIt.Current.Key, n.Orientation), n.State.Kind)); }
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
                                Orientation = n.Orientation, HasOrientation = n.HasOrientation, OldAppearance = o.State.HasAppearance,
                            });
                        }

                        if (!o.Record.SameMotion(n.Record))
                        {
                            motion.Add((n.Record, n.State.Kind));
                        }

                        if (n.HasOrientation && (!o.HasOrientation || o.Orientation != n.Orientation))
                        {
                            orientation.Add((new OrientationRecord(newIt.Current.Key, n.Orientation), n.State.Kind));
                        }

                        hasOld = oldIt.MoveNext();
                        hasNew = newIt.MoveNext();
                    }
                }
            }

            Live.Clear();
            foreach (var kv in next) { Live[kv.Key] = kv.Value; }
            return new HubEvent { Kind = HubEventKind.Delta, Changes = changes, Motion = motion, Orientation = orientation, Bytes = 32 + changes.Count * 40 + motion.Count * 32 + orientation.Count * 32 };
        }

        private HubEvent ApplyDelta(Frame f, Params e)
        {
            var records = MotionBlob.Count(f.Motion, e.Layout) > 0 ? MotionBlob.Read(f.Motion, e.Layout) : new List<MotionRecord>();
            var byIndex = new Dictionary<uint, MotionRecord>(records.Count);
            foreach (var r in records) { byIndex[r.Index] = r; }
            var orientations = OrientationsOf(f);
            var changes = new List<Change>(f.States.Count);
            foreach (var s in f.States)
            {
                switch (s.Op)
                {
                    case Op.Added:
                    {
                        var rec = byIndex[s.Index];
                        var added = NewEntity(s, rec, orientations);
                        Live[s.Index] = added;
                        changes.Add(new Change { Index = s.Index, Op = Op.Added, State = added.State, Record = rec, HasRecord = true, Orientation = added.Orientation, HasOrientation = added.HasOrientation });
                        break;
                    }

                    case Op.Updated:
                    {
                        var le = Live[s.Index];
                        uint oldKind = le.State.Kind;
                        bool oldAppearance = le.State.HasAppearance;
                        var state = Plain(s);
                        le.State = state;
                        if (!state.HasAppearance) { le.HasOrientation = false; le.Orientation = 0; }
                        if (orientations.TryGetValue(s.Index, out uint code)) { le.Orientation = code; le.HasOrientation = state.HasAppearance; }
                        var rec = byIndex.TryGetValue(s.Index, out var r) ? r : le.Record;
                        changes.Add(new Change
                        {
                            Index = s.Index, Op = Op.Updated, State = state, OldKind = oldKind, Record = rec, HasRecord = oldKind != state.Kind,
                            Orientation = le.Orientation, HasOrientation = le.HasOrientation, OldAppearance = oldAppearance,
                        });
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

            var orientation = new List<(OrientationRecord, uint)>(orientations.Count);
            foreach (var kv in orientations.OrderBy(k => k.Key))
            {
                var le = Live[kv.Key];
                le.Orientation = kv.Value;
                le.HasOrientation = true;
                orientation.Add((new OrientationRecord(kv.Key, kv.Value), le.State.Kind));
            }

            return new HubEvent { Kind = HubEventKind.Delta, Changes = changes, Motion = motion, Orientation = orientation, Bytes = 32 + changes.Count * 40 + motion.Count * 32 + orientation.Count * 32 };
        }

        private static Dictionary<uint, uint> OrientationsOf(Frame f)
        {
            var d = new Dictionary<uint, uint>();
            if (OrientationBlob.Count(f.Orientation) > 0) { foreach (var r in OrientationBlob.Read(f.Orientation)) { d[r.Index] = r.Code; } }
            return d;
        }

        private HubEntity NewEntity(EntityState s, MotionRecord record, Dictionary<uint, uint> orientations)
        {
            var e = new HubEntity { State = Plain(s), Record = record };
            if (e.State.HasAppearance && orientations.TryGetValue(s.Index, out uint code)) { e.Orientation = code; e.HasOrientation = true; }
            return e;
        }

        private readonly Dictionary<uint, (SpriteKey Key, string Reference)> _sprites = new();

        internal SpriteKey ResolveSprite(string reference)
        {
            lock (Gate)
            {
                if (Stale || Gone || Mode != ParamsRules.Mode.Dots) return null;
                foreach (var (index, sprite) in _sprites)
                    if (sprite.Reference == reference && Live.TryGetValue(index, out var entity) && entity.State.SpriteReference == reference)
                        return sprite.Key;
                return null;
            }
        }

        private EntityState Plain(EntityState s)
        {
            var c = s.Clone();
            c.Op = 0;
            if (s.Linkset != null)
            {
                var key = new SpriteKey(RegionId, GridX, GridY, s.Linkset, s.Revision);
                if (!Live.TryGetValue(s.Index, out var previous) || !_sprites.TryGetValue(s.Index, out var sprite)
                    || sprite.Key != key || previous.State.SpriteReference != sprite.Reference)
                {
                    sprite = (key, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)));
                    _sprites[s.Index] = sprite;
                }
                c.SpriteReference = sprite.Reference;
            }
            c.Linkset = c.Revision = null;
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
            TrimLocked(long.MinValue); // caps only, O(1) per frame; cursors are trimmed per watchdog tick (H-2)
        }

        /// <summary>
        /// Drops published frames that every current subscriber stream has been sent, and in any case keeps at most
        /// <see cref="MaxEvents"/> frames and <see cref="MaxEventBytes"/> bytes (a stream that falls behind that window jumps to the current
        /// state). Run once per watchdog tick for the whole region (H-2: never per subscriber build); cost proportional to its streams.
        /// </summary>
        public void TrimByCursors()
        {
            lock (Gate)
            {
                long min = Seq;
                bool retiredNeeded = false;
                foreach (var s in _subs)
                {
                    if (s.Generation == PublishedGen && s.Started)
                    {
                        min = Math.Min(min, Volatile.Read(ref s.Cursor));
                    }
                    else if (_retired.Length > 0 && s.Generation == _retiredGen && s.Started && !s.SentStale)
                    {
                        retiredNeeded = true;
                    }
                }

                int before = Events.Count;
                TrimLocked(min);
                bool changed = Events.Count != before;
                if (!retiredNeeded && _retired.Length > 0)
                {
                    _retired = Array.Empty<HubEvent>();
                    changed = true;
                }

                if (changed)
                {
                    PublishView();
                }
            }
        }

        private void TrimLocked(long min)
        {
            // The byte cap covers the frames and the shared delta templates built for them (R3 L-3).
            int drop = 0;
            long bytes = _eventBytes + Interlocked.Read(ref _templateBytes);
            long templates = 0;
            while (drop < Events.Count)
            {
                int left = Events.Count - drop;
                bool sent = Events[drop].Seq <= min;
                bool over = left > MaxEvents || (bytes > MaxEventBytes && left > 1);
                if (!sent && !over)
                {
                    break;
                }

                long t = Interlocked.Read(ref Events[drop].TemplateBytes);
                bytes -= Events[drop].Bytes + t;
                templates += t;
                drop++;
            }

            if (drop > 0)
            {
                int eventBytes = 0;
                for (int i = 0; i < drop; i++) { eventBytes += Events[i].Bytes; }
                Events.RemoveRange(0, drop);
                _eventBytes = Events.Count == 0 ? 0 : _eventBytes - eventBytes;
                Interlocked.Add(ref _templateBytes, -templates);
            }
        }

        public int EventBytes => _eventBytes;

        /// <summary>Frames plus shared templates held by the window (bounded by <see cref="MaxEventBytes"/>, checked each tick and each frame).</summary>
        public long WindowBytes => _eventBytes + Interlocked.Read(ref _templateBytes);


    }
}
