using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Anaximander.LiveMap.Relay
{
    /// <summary>
    /// One region's stream on one subscriber connection (protocol.md, "Subscriber streams"): the relay's own numbers and how far the
    /// subscriber has been sent. No entity state is kept per subscriber; coalescing works from the region's recent published frames.
    /// Owned by the connection's sender; <see cref="Cursor"/> is also read by the region (under its lock) to drop frames every stream has.
    /// </summary>
    internal sealed class SubRegion
    {
        public SubRegion(RegionHub hub, SubscriberConnection owner)
        {
            Hub = hub;
            Owner = owner;
        }

        public RegionHub Hub { get; }
        public SubscriberConnection Owner { get; }
        public (uint X, uint Y) Key => (Hub.GridX, Hub.GridY);

        /// <summary>The last published frame this stream reflects.</summary>
        public long Cursor;
        public long Generation;
        public uint StreamNo;
        public bool Started;
        public bool NeedNewStream = true;
        public uint Epoch;
        public ulong FrameSeq;
        public bool HasFrame;
        public ulong TBase;
        public ulong LastProducerT;
        public ulong NextKeepT;
        public ParamsRules.Mode SentMode = ParamsRules.Mode.None;
        public uint SentLayout;
        public Params LastParams;
        /// <summary>When a held batch is due (0 for none): the connection wakes the stream then.</summary>
        public long HoldUntil;
        public bool SentStale;
        public uint OwnKinds;
        public bool Capped;
        public bool MorePending;
    }

    /// <summary>What a subscriber's requests add to a region's parameters: its zoom floor and its own kinds filter.</summary>
    internal readonly struct DeliveryContext
    {
        public DeliveryContext(Params floor, uint ownKinds, Params pressure = null)
        {
            Floor = floor;
            OwnKinds = ownKinds == 0 ? EntityKind.AllKinds : ownKinds;
            Pressure = pressure;
        }

        public Params Floor { get; }
        /// <summary>The subscriber's own raised level (a slow subscriber), combined like the floor; null when it is not raised.</summary>
        public Params Pressure { get; }
        public uint OwnKinds { get; }
    }

    /// <summary>
    /// Builds subscriber region updates (protocol.md, "Subscriber streams", "Relay derivations", "Ordering and healing") from the region's
    /// immutable <see cref="HubView"/>, without its lock (H-2). Every frame is derived from published state that already includes every hide, so no position for a hidden or
    /// removed entity can follow its end. A subscriber that has fallen behind gets a coalesced delta relative to the last frame it was sent,
    /// or, when that cannot be expressed (an epoch, mode, layout or kinds change, a reused index, frames no longer held), the current state
    /// as a snapshot with the next epoch or as an aggregate: stale data is replaced, never queued.
    /// </summary>
    internal static class StreamBuilder
    {
        private static readonly Params TileCapParams = DefaultLadder.Level(5);

        public static Params FloorForZoom(uint zoom) => DefaultLadder.Level(DefaultLadder.FloorLevelForZoom(zoom));

        public static Params Delivered(Params producer, in DeliveryContext c, bool capped)
        {
            var p = ParamsRules.Combine(producer, c.Floor);
            if (c.Pressure != null)
            {
                p = ParamsRules.Combine(p, c.Pressure);
            }

            return capped ? ParamsRules.Combine(p, TileCapParams) : p;
        }

        /// <summary>The next update for a stream, or null when there is nothing to send now.</summary>
        /// <param name="continueOld">
        /// Continue the stream the subscriber still shows, with its own kinds, although a restart is pending (the restart waits for the
        /// connection's start budget; meanwhile hides and removals keep reaching the old stream, R3 M-2). Never starts a stream.
        /// </param>
        /// <param name="now">The relay's clock (0 for <see cref="RelayCore.Now"/>): batches are released on it (R3 M-1).</param>
        public static RegionUpdate Build(SubRegion s, RegionHub hub, in DeliveryContext c, bool continueOld = false, long now = 0)
        {
            s.MorePending = false;
            s.HoldUntil = 0;
            if (now == 0) { now = RelayCore.Now; }
            var h = hub.View;
            if (h.Gone)
            {
                return null;
            }

            bool sameStream = s.Started && s.Generation == h.PublishedGen && (continueOld || (!s.NeedNewStream && s.OwnKinds == c.OwnKinds));
            if (sameStream)
            {
                if (h.Stale)
                {
                    // Pending ends first (H-1): every hide or removal already received reaches the subscriber before the stale status.
                    return s.SentStale ? null : FlushThenStale(s, h, h.EventsAfter(Volatile.Read(ref s.Cursor)));
                }

                return Continue(s, h, hub, c, now);
            }

            if (!h.StreamAvailable)
            {
                // The producer session changed and the new one has published no frame yet: the old stream is stale until it does, after
                // delivering what its own session had published (kept as the retired window). A pending restart does not exempt it
                // (R3 L-1): the stream the subscriber still shows gets the ends and the stale status.
                if (s.Started && !s.SentStale)
                {
                    long cursor = Volatile.Read(ref s.Cursor);
                    var pending = s.Generation == h.PublishedGen ? h.EventsAfter(cursor) : s.Generation == h.RetiredGen ? h.RetiredAfter(cursor) : null;
                    return FlushThenStale(s, h, pending);
                }

                return null;
            }

            return continueOld ? null : StartStream(s, h, hub, c);
        }

        /// <summary>
        /// Before a stream shows stale: one coalesced delta of everything pending, whatever the resampling or batching (so every end already
        /// received is delivered), then the stale status in the next update. When that cannot be expressed as a delta, the stream restarts
        /// stale and empty (a higher stream number discards every entity at the subscriber).
        /// </summary>
        private static RegionUpdate FlushThenStale(SubRegion s, HubView h, List<HubEvent> pending)
        {
            if (s.SentMode == ParamsRules.Mode.Aggregate && s.HasFrame && (pending == null || (h.AggregateEndsUnknown && s.Generation == h.PublishedGen)))
            {
                return RestartStaleEmpty(s, pending); // counts that may include an ended entity are not left on the map (R3 L-2)
            }

            if (pending != null && pending.Count == 0)
            {
                return StaleUpdate(s);
            }

            if (pending != null && s.HasFrame && s.SentMode == ParamsRules.Mode.Aggregate)
            {
                // An aggregate stream gets the newest pending counts (they include every end) before it shows stale (R3 L-2).
                var last = pending[^1];
                uint allowed = s.LastParams.Kinds & s.OwnKinds;
                byte[] counts = last.Kind == HubEventKind.Aggregate ? Rebin(last.Aggregate, last.AggregateCell, s.LastParams.AggregateCellM, allowed)
                    : last.Counts16 != null ? Rebin(last.Counts16, 16, s.LastParams.AggregateCellM, allowed) : null;
                if (counts == null)
                {
                    return RestartStaleEmpty(s, pending);
                }

                var af = new Frame { Kind = FrameKind.Aggregate, Epoch = s.Epoch, Aggregate = counts };
                Stamp(s, af, last.ProducerT, s.LastParams);
                SetCursor(s, last.Seq);
                s.MorePending = true;
                var au = NewUpdate(s, s.LastParams, 0);
                au.Frames.Add(af);
                return au;
            }

            if (pending != null && (!s.HasFrame || s.SentMode != ParamsRules.Mode.Dots))
            {
                SetCursor(s, pending[^1].Seq); // no dots or counts on this stream: nothing to end
                return StaleUpdate(s);
            }

            Frame f = null;
            if (pending != null && pending.All(e => e.Kind == HubEventKind.Delta))
            {
                uint mask = s.LastParams.Kinds & s.OwnKinds;
                f = MergeDelta(pending, 0, pending.Count - 1, mask, mask, s.SentLayout);
            }

            if (f == null)
            {
                return RestartStaleEmpty(s, pending);
            }

            f.Epoch = s.Epoch;
            Stamp(s, f, pending[^1].ProducerT, s.LastParams);
            SetCursor(s, pending[^1].Seq);
            s.MorePending = true; // the stale status follows in the next update
            var u = NewUpdate(s, s.LastParams, 0);
            u.Frames.Add(f);
            return u;
        }

        /// <summary>The stream restarts stale and empty: a higher stream number makes the subscriber discard everything it shows for the region.</summary>
        private static RegionUpdate RestartStaleEmpty(SubRegion s, List<HubEvent> pending)
        {
            s.StreamNo = s.StreamNo == uint.MaxValue ? 1 : s.StreamNo + 1;
            s.Epoch = 0;
            s.FrameSeq = 0;
            s.HasFrame = false;
            s.SentMode = ParamsRules.Mode.None;
            if (pending != null && pending.Count > 0) { SetCursor(s, pending[^1].Seq); }
            return StaleUpdate(s);
        }

        /// <summary>A copy of the live set when a snapshot from dots is needed; null when the view moved on (build again from the newer one).</summary>
        private static bool NeedLive(HubView h, Params p) => !(p.Paused || h.Mode != ParamsRules.Mode.Dots || p.AggregateCellM != 0 || !h.HasFrame);

        private static RegionUpdate StaleUpdate(SubRegion s)
        {
            s.SentStale = true;
            return new RegionUpdate
            {
                GridX = s.Hub.GridX, GridY = s.Hub.GridY, Stream = s.StreamNo, Status = 1,
                Level = ParamsRules.Level(s.LastParams), Params = s.LastParams.Clone(),
            };
        }

        private static RegionUpdate NewUpdate(SubRegion s, Params p, uint status)
        {
            s.LastParams = p.Clone();
            return new RegionUpdate
            {
                GridX = s.Hub.GridX, GridY = s.Hub.GridY, Stream = s.StreamNo, Status = status, Level = ParamsRules.Level(p), Params = p.Clone(),
            };
        }

        private static void SetCursor(SubRegion s, long seq) => Volatile.Write(ref s.Cursor, seq);

        private static RegionUpdate StartStream(SubRegion s, HubView h, RegionHub hub, in DeliveryContext c)
        {
            var p = Delivered(h.Effective, c, s.Capped);
            List<(uint Index, EntityState State, MotionRecord Record, uint? Orientation)> live = null;
            if (!h.Stale && NeedLive(h, p) && (live = hub.CopyLive(h.Seq)) == null)
            {
                s.MorePending = true; // the region moved on while we looked: build from the newer view
                return null;
            }

            s.StreamNo = s.StreamNo == uint.MaxValue ? 1 : s.StreamNo + 1;
            s.Started = true;
            s.NeedNewStream = false;
            s.Generation = h.PublishedGen;
            s.OwnKinds = c.OwnKinds;
            s.Epoch = 0;
            s.FrameSeq = 0;
            s.HasFrame = false;
            s.TBase = 0;
            s.LastProducerT = 0;
            s.NextKeepT = 0;
            s.SentMode = ParamsRules.Mode.None;
            s.SentLayout = 0;
            s.SentStale = h.Stale;
            SetCursor(s, h.Seq);

            if (h.Stale)
            {
                return NewUpdate(s, p, 1); // a stale start carries no frames
            }

            var u = NewUpdate(s, p, 0);
            var f = CurrentFrame(s, h, live, c, p);
            if (f != null)
            {
                u.Frames.Add(f);
            }

            return u;
        }

        /// <summary>Jumps to the current state: a snapshot with the next epoch, an aggregate frame, or a paused update.</summary>
        private static RegionUpdate Jump(SubRegion s, HubView h, RegionHub hub, in DeliveryContext c)
        {
            var p = Delivered(h.Effective, c, s.Capped);
            List<(uint Index, EntityState State, MotionRecord Record, uint? Orientation)> live = null;
            if (NeedLive(h, p) && !(s.HasFrame && h.LastT <= s.LastProducerT) && (live = hub.CopyLive(h.Seq)) == null)
            {
                s.MorePending = true;
                return null;
            }

            SetCursor(s, h.Seq);
            if (p.Paused || h.Mode == ParamsRules.Mode.Paused)
            {
                bool already = s.SentMode == ParamsRules.Mode.Paused && s.LastParams != null && s.LastParams.ValueEquals(p);
                s.SentMode = ParamsRules.Mode.Paused;
                return already ? null : NewUpdate(s, p, 0);
            }

            if (s.HasFrame && h.LastT <= s.LastProducerT)
            {
                return null; // nothing newer to show; a later frame will carry the change
            }

            var u = NewUpdate(s, p, 0);
            var f = CurrentFrame(s, h, live, c, p);
            if (f != null)
            {
                u.Frames.Add(f);
            }

            return u;
        }

        /// <summary>A frame from the region's current state: an aggregate frame when the delivered parameters aggregate, otherwise a snapshot with the next epoch.</summary>
        private static Frame CurrentFrame(SubRegion s, HubView h, List<(uint Index, EntityState State, MotionRecord Record, uint? Orientation)> live, in DeliveryContext c, Params p)
        {
            if (h.Mode == ParamsRules.Mode.Paused || p.Paused || !h.HasFrame)
            {
                if (p.Paused) { s.SentMode = ParamsRules.Mode.Paused; }
                return null;
            }

            uint allowed = p.Kinds & c.OwnKinds;
            Frame f;
            if (p.AggregateCellM != 0)
            {
                byte[] counts = h.Mode == ParamsRules.Mode.Aggregate
                    ? Rebin(h.ProducerAggregate, h.ProducerCell, p.AggregateCellM, allowed)
                    : Rebin(h.Counts16, 16, p.AggregateCellM, allowed);
                f = new Frame { Kind = FrameKind.Aggregate, Epoch = s.HasFrame ? s.Epoch : 1, Aggregate = counts };
                s.SentMode = ParamsRules.Mode.Aggregate;
            }
            else
            {
                bool coarsen = p.Layout == LiveMap.Layout.Coarse && h.Layout == LiveMap.Layout.Full;
                var states = new List<EntityState>();
                var records = new List<MotionRecord>();
                var orientation = new List<OrientationRecord>();
                foreach (var (index, state, record, code) in live)
                {
                    if ((allowed & EntityKind.Bit(state.Kind)) == 0)
                    {
                        continue;
                    }

                    var st = state.Clone();
                    st.Index = index;
                    st.Op = Op.Added;
                    states.Add(st);
                    records.Add(coarsen ? Quantizer.Coarsen(record) : record);
                    if (code is uint q) { orientation.Add(new OrientationRecord(index, q)); }
                }

                f = new Frame { Kind = FrameKind.Snapshot, Epoch = s.Epoch + 1, States = states, Motion = MotionBlob.Write(records, p.Layout), Orientation = OrientationBlob.Write(orientation) };
                s.SentMode = ParamsRules.Mode.Dots;
                s.SentLayout = p.Layout;
            }

            Stamp(s, f, h.LastT, p);
            return f;
        }

        private static void Stamp(SubRegion s, Frame f, ulong producerT, Params p)
        {
            if (!s.HasFrame)
            {
                s.TBase = producerT;
            }

            f.FrameSeq = ++s.FrameSeq;
            f.TMs = producerT - s.TBase;
            s.LastProducerT = producerT;
            s.HasFrame = true;
            s.Epoch = f.Epoch;
            ulong interval = Math.Max(1u, p.FrameIntervalMs);
            s.NextKeepT = (f.TMs / interval + 1) * interval;
        }

        private static RegionUpdate Continue(SubRegion s, HubView h, RegionHub hub, in DeliveryContext c, long now)
        {
            if (!s.HasFrame && s.SentMode != ParamsRules.Mode.Paused)
            {
                return h.Seq > Volatile.Read(ref s.Cursor) ? Jump(s, h, hub, c) : null;
            }

            var pending = h.EventsAfter(Volatile.Read(ref s.Cursor));
            if (pending == null)
            {
                return Jump(s, h, hub, c); // fell behind the window of recent frames
            }

            if (pending.Count == 0)
            {
                return null;
            }

            // One update carries one set of parameters: take the frames that share the first one's, leave the rest for the next message.
            bool capped = s.Capped;
            var p0 = Delivered(pending[0].Effective, c, capped);
            int groupEnd = 1;
            while (groupEnd < pending.Count && Delivered(pending[groupEnd].Effective, c, capped).ValueEquals(p0))
            {
                groupEnd++;
            }

            bool moreGroups = groupEnd < pending.Count;
            s.MorePending = moreGroups;

            if (p0.Paused)
            {
                SetCursor(s, pending[groupEnd - 1].Seq);
                bool already = s.SentMode == ParamsRules.Mode.Paused && s.LastParams != null && s.LastParams.ValueEquals(p0);
                s.SentMode = ParamsRules.Mode.Paused;
                return already ? null : NewUpdate(s, p0, 0);
            }

            if (!s.HasFrame)
            {
                return Jump(s, h, hub, c); // resuming a stream that started paused: its first frame
            }

            // Which frames to keep (resampling), forcing the last one of the group when other parameters follow.
            var kept = new List<int>();
            ulong nextKeep = s.NextKeepT;
            ulong step = Math.Max(1u, p0.FrameIntervalMs);
            ulong lastKept = s.LastProducerT - s.TBase;
            for (int i = 0; i < groupEnd; i++)
            {
                var e = pending[i];
                ulong t = e.ProducerT - s.TBase;
                // At a longer interval than the producer's: the first frame at or after each multiple. At the producer's own interval: every
                // frame, except one that follows the last sent sooner than 0.9 of the interval (a producer's transition frame under a new
                // control, B-13), which is coalesced into the next.
                bool resampled = p0.FrameIntervalMs > e.Effective.FrameIntervalMs;
                bool due = resampled ? t >= nextKeep : (t - lastKept) * 10 >= 9UL * step;
                if (due || (i == groupEnd - 1 && moreGroups))
                {
                    kept.Add(i);
                    nextKeep = (t / step + 1) * step; // later frames are judged against the multiple after this one
                    lastKept = t;
                }
            }

            if (kept.Count == 0)
            {
                return null; // the frames wait to be coalesced into the next kept one
            }

            if (p0.AggregateCellM != 0)
            {
                // Aggregate frames are complete in themselves: only the newest kept one matters when more are pending than one update carries.
                if (kept.Count > p0.FramesPerMessage)
                {
                    kept.RemoveRange(0, kept.Count - 1);
                }

                var u = NewUpdate(s, p0, 0);
                uint allowed = p0.Kinds & c.OwnKinds;
                foreach (int i in kept)
                {
                    var e = pending[i];
                    byte[] counts = e.Kind == HubEventKind.Aggregate
                        ? Rebin(e.Aggregate, e.AggregateCell, p0.AggregateCellM, allowed)
                        : Rebin(e.Counts16, 16, p0.AggregateCellM, allowed);
                    if (counts == null)
                    {
                        return Jump(s, h, hub, c);
                    }

                    var f = new Frame { Kind = FrameKind.Aggregate, Epoch = s.HasFrame ? s.Epoch : 1, Aggregate = counts };
                    Stamp(s, f, e.ProducerT, p0);
                    u.Frames.Add(f);
                }

                s.SentMode = ParamsRules.Mode.Aggregate;
                SetCursor(s, pending[groupEnd - 1].Seq);
                return u;
            }

            // Dots. A change of mode, layout or delivered kinds for this subscriber, or a reassignment by the producer, needs a snapshot with
            // the next epoch (a delta could not remove the entities of a kind dropped for this subscriber alone, gap D-06).
            bool needSnapshot = s.SentMode != ParamsRules.Mode.Dots || s.SentLayout != p0.Layout
                || (s.LastParams.Kinds & s.OwnKinds) != (p0.Kinds & c.OwnKinds);
            for (int i = 0; i <= kept[kept.Count - 1]; i++)
            {
                if (pending[i].Kind != HubEventKind.Delta)
                {
                    needSnapshot = true;
                }
            }

            if (needSnapshot)
            {
                return Jump(s, h, hub, c);
            }

            // Batches on the relay's own cadence and clock (decision R2-4): with several frames per update,
            // frames go in batches of frames_per_message x frame_interval_ms of producer time, and batch b is released when the relay's
            // clock reaches the end of the batch plus one more span (producer time mapped to the relay's clock by the smallest
            // arrival-minus-t_ms of the generation). Neither the producer's batch shape nor the arrival of its next message shows.
            if (p0.FramesPerMessage > 1 && !(moreGroups && kept[^1] == groupEnd - 1) && h.Offset != long.MaxValue)
            {
                ulong span = (ulong)p0.FramesPerMessage * step;
                long ReleaseAt(int i) => h.Offset + (long)((pending[i].ProducerT / span + 2) * span);
                long hold = long.MaxValue;
                foreach (int i in kept)
                {
                    long at = ReleaseAt(i);
                    if (at > now) { hold = Math.Min(hold, at); }
                }

                kept.RemoveAll(i => ReleaseAt(i) > now);
                if (hold != long.MaxValue)
                {
                    s.HoldUntil = hold; // the connection wakes this stream then
                }

                if (kept.Count == 0)
                {
                    return null;
                }
            }

            uint startMask = s.LastParams.Kinds & s.OwnKinds;
            uint endMask = p0.Kinds & c.OwnKinds;
            if (kept.Count > p0.FramesPerMessage)
            {
                kept.RemoveRange(0, kept.Count - 1); // more frames than one update carries: coalesce them all into one
            }

            var frames = new List<(Frame Frame, ulong T)>();
            int from = 0;
            foreach (int k in kept)
            {
                var f = from == k
                    ? SharedDelta(hub, pending[k], from == 0 ? startMask : endMask, endMask, p0.Layout)
                    : MergeDelta(pending, from, k, from == 0 ? startMask : endMask, endMask, p0.Layout);
                if (f == null)
                {
                    return Jump(s, h, hub, c);
                }

                frames.Add((f, pending[k].ProducerT));
                from = k + 1;
            }

            // One update is never split and must fit a relay-to-subscriber message: several large frames are coalesced into one (a single
            // frame of at most 4,096 states and records is far below the limit).
            long estimate = 0;
            foreach (var (f, _) in frames)
            {
                estimate += f.States.Count * 40L + (f.Motion?.Length ?? 0) + (f.Orientation?.Length ?? 0) + 32;
            }

            if (frames.Count > 1 && estimate > Limits.RelayToSubscriberBytes / 2)
            {
                var merged = MergeDelta(pending, 0, kept[kept.Count - 1], startMask, endMask, p0.Layout);
                if (merged == null)
                {
                    return Jump(s, h, hub, c);
                }

                frames = new List<(Frame, ulong)> { (merged, pending[kept[kept.Count - 1]].ProducerT) };
            }

            var update = NewUpdate(s, p0, 0);
            foreach (var (f, t) in frames)
            {
                f.Epoch = s.Epoch;
                Stamp(s, f, t, p0);
                update.Frames.Add(f);
            }

            SetCursor(s, pending[kept[kept.Count - 1]].Seq);
            s.MorePending = moreGroups;
            return update;
        }

        /// <summary>One frame's delta for an up-to-date stream, built once per (masks, layout) and shared; null when not expressible.</summary>
        /// <summary>Shared templates kept per frame; further (masks, layout) variants are merged per stream and not kept (R3 L-3).</summary>
        public const int MaxTemplatesPerFrame = 8;

        private static Frame SharedDelta(RegionHub hub, HubEvent e, uint startMask, uint endMask, uint layout)
        {
            var key = (startMask, endMask, layout);
            if (!e.Merged.TryGetValue(key, out var template))
            {
                template = MergeDelta(new List<HubEvent> { e }, 0, 0, startMask, endMask, layout);
                if (e.Merged.Count < MaxTemplatesPerFrame && e.Merged.TryAdd(key, template) && template != null)
                {
                    hub.CountTemplate(e, 96 + template.States.Count * 72 + (template.Motion?.Length ?? 0) + (template.Orientation?.Length ?? 0));
                }
            }

            return template == null ? null : new Frame { Kind = FrameKind.Delta, States = template.States, Motion = template.Motion, Orientation = template.Orientation };
        }

        private sealed class Net
        {
            public bool KnownStart;
            public uint KindStart;
            public bool Live;
            public uint Kind;
            public EntityState State;
            public bool StateChanged;
            public MotionRecord Record;
            public bool HasRecord;
            public bool RecordChanged;
            public uint Orientation;
            public bool HasOrientation;
            public bool OrientationChanged;
            /// <summary>Whether the state the subscriber held at the start of the gap named an appearance (known entities only).</summary>
            public bool StartAppearance;
            /// <summary>Whether <see cref="StartAppearance"/> is known: an entity first seen in a motion record has not had a state change yet.</summary>
            public bool StartKnown;
            public bool Ended;
        }

        /// <summary>
        /// The coalesced delta of published frames [from, to] (protocol.md, "Ordering and healing"): added with the latest state and record
        /// for an entity added since (one added and ended since is omitted), updated with the latest state, removed for one that ended, and
        /// the latest record of every live entity whose record changed; the kinds filter turns a kind change into added or removed. Null when
        /// it cannot be expressed as a delta (an index ended and was reused, a missing record, or more than the per-frame limits).
        /// </summary>
        private static Frame MergeDelta(List<HubEvent> events, int from, int to, uint startMask, uint endMask, uint layout)
        {
            var net = new SortedDictionary<uint, Net>();
            uint sourceLayout = events[from].Layout;
            for (int i = from; i <= to; i++)
            {
                var e = events[i];
                if (e.Layout != sourceLayout)
                {
                    return null;
                }

                foreach (var ch in e.Changes)
                {
                    if (!net.TryGetValue(ch.Index, out var n))
                    {
                        n = new Net();
                        if (ch.Op == Op.Added)
                        {
                            n.KnownStart = false;
                        }
                        else
                        {
                            n.KnownStart = true;
                            n.KindStart = ch.OldKind;
                            n.Live = true;
                            n.Kind = ch.OldKind;
                            n.StartAppearance = ch.Op == Op.Updated && ch.OldAppearance;
                            n.StartKnown = true;
                        }

                        net[ch.Index] = n;
                    }

                    switch (ch.Op)
                    {
                        case Op.Added:
                            if (n.Ended || n.Live)
                            {
                                return null; // an index ended and was reused inside the gap
                            }

                            n.Live = true;
                            n.Kind = ch.State.Kind;
                            n.State = ch.State;
                            n.Record = ch.Record;
                            n.HasRecord = true;
                            n.Orientation = ch.Orientation;
                            n.HasOrientation = ch.HasOrientation;
                            break;
                        case Op.Updated:
                            if (!n.StartKnown)
                            {
                                n.StartAppearance = ch.OldAppearance;
                                n.StartKnown = true;
                            }

                            n.State = ch.State;
                            n.Kind = ch.State.Kind;
                            n.StateChanged = true;
                            if (ch.HasRecord)
                            {
                                n.Record = ch.Record;
                                n.HasRecord = true;
                            }

                            n.Orientation = ch.Orientation;
                            n.HasOrientation = ch.HasOrientation;

                            break;
                        default:
                            n.Live = false;
                            n.Ended = true;
                            break;
                    }
                }

                foreach (var (rec, kind) in e.Motion)
                {
                    if (!net.TryGetValue(rec.Index, out var n))
                    {
                        n = new Net { KnownStart = true, KindStart = kind, Live = true, Kind = kind };
                        net[rec.Index] = n;
                    }

                    n.Record = rec;
                    n.HasRecord = true;
                    n.RecordChanged = true;
                }

                foreach (var (rec, kind) in e.Orientation)
                {
                    if (!net.TryGetValue(rec.Index, out var n))
                    {
                        // Known from before the gap with an appearance (an orientation exists only for such an entity).
                        n = new Net { KnownStart = true, KindStart = kind, Live = true, Kind = kind, StartAppearance = true, StartKnown = true };
                        net[rec.Index] = n;
                    }

                    n.Orientation = rec.Code;
                    n.HasOrientation = true;
                    n.OrientationChanged = true;
                }
            }

            bool coarsen = layout == LiveMap.Layout.Coarse && sourceLayout == LiveMap.Layout.Full;
            var states = new List<EntityState>();
            var records = new List<MotionRecord>();
            var orientation = new List<OrientationRecord>();
            foreach (var kv in net)
            {
                var n = kv.Value;
                bool known = n.KnownStart && (startMask & EntityKind.Bit(n.KindStart)) != 0;
                bool live = n.Live && (endMask & EntityKind.Bit(n.Kind)) != 0;
                if (known && !live)
                {
                    states.Add(new EntityState { Index = kv.Key, Op = Op.Removed });
                }
                else if (!known && live)
                {
                    if (n.State == null || !n.HasRecord)
                    {
                        return null;
                    }

                    var st = n.State.Clone();
                    st.Index = kv.Key;
                    st.Op = Op.Added;
                    states.Add(st);
                    records.Add(coarsen ? Quantizer.Coarsen(n.Record) : n.Record);
                    if (st.HasAppearance)
                    {
                        if (!n.HasOrientation)
                        {
                            return null;
                        }

                        orientation.Add(new OrientationRecord(kv.Key, n.Orientation));
                    }
                }
                else if (known && live)
                {
                    if (n.StateChanged)
                    {
                        var st = n.State.Clone();
                        st.Index = kv.Key;
                        st.Op = Op.Updated;
                        states.Add(st);
                    }

                    if (n.RecordChanged)
                    {
                        records.Add(coarsen ? Quantizer.Coarsen(n.Record) : n.Record);
                    }

                    // An orientation record when the orientation changed, or the entity gained an appearance in the gap; none once it lost it.
                    bool endAppearance = n.State != null ? n.State.HasAppearance : n.OrientationChanged;
                    if (endAppearance && (n.OrientationChanged || !n.StartAppearance))
                    {
                        if (!n.HasOrientation)
                        {
                            return null;
                        }

                        orientation.Add(new OrientationRecord(kv.Key, n.Orientation));
                    }
                }
            }

            if (states.Count > Limits.PerFrameCount || records.Count > Limits.PerFrameCount || orientation.Count > Limits.PerFrameCount)
            {
                return null;
            }

            return new Frame { Kind = FrameKind.Delta, States = states, Motion = MotionBlob.Write(records, layout), Orientation = OrientationBlob.Write(orientation) };
        }

        /// <summary>Re-bins aggregate counts to a coarser cell (sums saturate at 255) and zeroes kinds outside the mask. Null for an impossible pair.</summary>
        internal static byte[] Rebin(byte[] counts, uint fromCell, uint toCell, uint kindsMask)
        {
            int n1 = AggregateCells.N(fromCell), n2 = AggregateCells.N(toCell);
            if (counts == null || n1 == 0 || n2 == 0 || n2 > n1 || counts.Length != 4 * n1 * n1)
            {
                return null;
            }

            int f = n1 / n2;
            var result = new byte[4 * n2 * n2];
            for (int k = 0; k < 4; k++)
            {
                if ((kindsMask & (1u << k)) == 0)
                {
                    continue;
                }

                for (int j = 0; j < n1; j++)
                {
                    for (int i = 0; i < n1; i++)
                    {
                        int dst = k * n2 * n2 + (j / f) * n2 + i / f;
                        result[dst] = (byte)Math.Min(255, result[dst] + counts[k * n1 * n1 + j * n1 + i]);
                    }
                }
            }

            return result;
        }
    }
}
