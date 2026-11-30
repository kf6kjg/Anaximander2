using System;
using System.Collections.Generic;

namespace Anaximander.LiveMap
{
    /// <summary>Validation of a Subscribe as the relay does it (protocol.md, Limits).</summary>
    public static class SubscribeRules
    {
        public static Violation Validate(Subscribe s, uint maxTiles)
        {
            if (s.Zoom < 1 || s.Zoom > 8)
            {
                return Violation.Semantic("subscribe-zoom", "zoom out of range");
            }

            if (s.Kinds > 15)
            {
                return Violation.Semantic("subscribe-kinds", "kinds out of range");
            }

            long step = 1L << (int)(s.Zoom - 1);
            if (s.TileXMin % step != 0 || s.TileYMin % step != 0 || s.TileXMax % step != 0 || s.TileYMax % step != 0)
            {
                return Violation.Semantic("subscribe-aligned", "tile coordinates must be aligned to 2^(zoom-1)");
            }

            if (s.TileXMin > s.TileXMax || s.TileYMin > s.TileYMax)
            {
                return Violation.Semantic("subscribe-inverted", "minimum above maximum");
            }

            long tiles = ((long)(s.TileXMax - s.TileXMin) / step + 1) * ((long)(s.TileYMax - s.TileYMin) / step + 1);
            if (tiles > maxTiles)
            {
                return Violation.Count("subscribe-tiles", "tiles above max_tiles");
            }

            return null;
        }
    }

    /// <summary>One region as a subscriber keeps it: the current stream and its live set.</summary>
    public sealed class SubscriberRegion
    {
        public uint GridX { get; set; }
        public uint GridY { get; set; }
        public uint StreamNo { get; set; }
        public uint Status { get; set; }
        public uint Level { get; set; }
        public bool Discarded { get; set; }
        public Params LastParams { get; set; }
        public StreamModel Stream { get; set; } = new StreamModel();

        public SubscriberRegion Clone()
        {
            var c = (SubscriberRegion)MemberwiseClone();
            c.Stream = Stream.Clone();
            c.LastParams = LastParams?.Clone();
            return c;
        }
    }

    /// <summary>
    /// The subscriber's model of its connection (protocol.md, "Subscriber streams", "Ordering and healing", "Subscriber obligations"):
    /// feed it every relay-to-subscriber message in order; it applies the region rules and reports which regions it discards and asks to resync.
    /// </summary>
    public sealed class SubscriberModel
    {
        public SubscriberWelcome Welcome { get; private set; }
        /// <summary>The kinds filter of the latest Subscribe sent (0 = all).</summary>
        public uint OwnKinds { get; private set; }
        public Dictionary<(uint X, uint Y), SubscriberRegion> Regions { get; private set; } = new Dictionary<(uint X, uint Y), SubscriberRegion>();
        /// <summary>The region-level violations of the latest relay message (which rule discarded which region).</summary>
        public List<(uint X, uint Y, Violation Violation)> LastRegionViolations { get; } = new List<(uint, uint, Violation)>();

        /// <summary>The subscriber sent a Subscribe: it replaces the previous one and sets the kinds filter.</summary>
        public void OnSubscribeSent(Subscribe s) => OwnKinds = s.Kinds;

        /// <summary>
        /// Applies a relay message. A message-level violation (returned) closes the connection with 4000 or 1008 and changes nothing;
        /// region-level violations discard that region and are listed in <paramref name="resync"/>.
        /// </summary>
        public Violation OnRelayMessage(RelayToSubscriber m, out List<(uint X, uint Y)> resync)
        {
            resync = new List<(uint, uint)>();
            LastRegionViolations.Clear();
            if (Welcome == null)
            {
                if (m.Welcome == null || m.Gone.Count != 0 || m.Regions.Count != 0)
                {
                    return Violation.Semantic("welcome-first", "the first message is the welcome alone");
                }

                Welcome = m.Welcome;
                return null;
            }

            if (m.Welcome != null)
            {
                return Violation.Semantic("welcome-again", "the welcome is only in the first message");
            }

            var seen = new HashSet<(uint, uint)>();
            foreach (var g in m.Gone)
            {
                if (!seen.Add((g.GridX, g.GridY)))
                {
                    return Violation.Semantic("region-twice", "a region appears at most once in each list");
                }
            }

            seen.Clear();
            foreach (var u in m.Regions)
            {
                if (!seen.Add((u.GridX, u.GridY)))
                {
                    return Violation.Semantic("region-twice", "a region appears at most once in each list");
                }
            }

            var next = new Dictionary<(uint X, uint Y), SubscriberRegion>();
            foreach (var kv in Regions)
            {
                next[kv.Key] = kv.Value.Clone();
            }

            foreach (var g in m.Gone)
            {
                next.Remove((g.GridX, g.GridY));
            }

            foreach (var u in m.Regions)
            {
                var key = (u.GridX, u.GridY);
                next.TryGetValue(key, out var region);
                var v = ApplyUpdate(u, region, out var updated);
                next[key] = updated;
                if (v != null)
                {
                    resync.Add(key);
                    LastRegionViolations.Add((key.Item1, key.Item2, v));
                }
            }

            if (Welcome.MaxRegions != 0 && next.Count > Welcome.MaxRegions)
            {
                resync.Clear();
                return Violation.Count("max-regions", "more live regions than max_regions");
            }

            Regions = next;
            return null;
        }

        private Violation ApplyUpdate(RegionUpdate u, SubscriberRegion region, out SubscriberRegion result)
        {
            if (region == null)
            {
                region = new SubscriberRegion { GridX = u.GridX, GridY = u.GridY, StreamNo = u.Stream };
            }
            else if (region.Discarded)
            {
                if (u.Stream <= region.StreamNo)
                {
                    result = region; // updates for the old stream are ignored until a higher stream arrives
                    return null;
                }

                region = new SubscriberRegion { GridX = u.GridX, GridY = u.GridY, StreamNo = u.Stream };
            }
            else if (u.Stream > region.StreamNo)
            {
                region = new SubscriberRegion { GridX = u.GridX, GridY = u.GridY, StreamNo = u.Stream };
            }

            var v = Check(u, region);
            if (v != null)
            {
                result = new SubscriberRegion
                {
                    GridX = u.GridX, GridY = u.GridY, StreamNo = region.StreamNo,
                    Status = region.Status, Level = region.Level, Discarded = true, LastParams = region.LastParams,
                };
                return v;
            }

            result = region;
            return null;
        }

        private Violation Check(RegionUpdate u, SubscriberRegion region)
        {
            if (u.Stream < region.StreamNo)
            {
                return Violation.RegionLevel("stream-went-back", "stream lower than the current stream");
            }

            if (u.Stream < 1)
            {
                return Violation.RegionLevel("stream-zero", "stream must be at least 1");
            }

            var p = u.Params;
            var pv = ParamsRules.ValidateRanges(p);
            if (pv != null)
            {
                return Violation.RegionLevel(pv.Rule, pv.Reason);
            }

            if (u.Level != ParamsRules.Level(p))
            {
                return Violation.RegionLevel("level-mismatch", "level must equal the level derived from params");
            }

            if (u.Status > 1)
            {
                return Violation.RegionLevel("status", "status must be 0 or 1");
            }

            if (u.Status == 1 && u.Frames.Count > 0)
            {
                return Violation.RegionLevel("stale-with-frames", "a stale region carries no frames");
            }

            if (u.Frames.Count > p.FramesPerMessage)
            {
                return Violation.RegionLevel("too-many-frames", "more frames than frames_per_message");
            }

            var mode = ParamsRules.ModeOf(p);
            if (mode == ParamsRules.Mode.Paused && u.Frames.Count > 0)
            {
                return Violation.RegionLevel("paused-with-frames", "a paused update has no frames");
            }

            if (u.Frames.Count == 0 && mode != ParamsRules.Mode.Paused && region.LastParams != null)
            {
                var q = region.LastParams;
                if (ParamsRules.ModeOf(q) != mode || q.Kinds != p.Kinds || q.Layout != p.Layout)
                {
                    return Violation.RegionLevel("mode-change-needs-frame", "a change of mode, kinds or layout must carry a frame");
                }
            }

            var stream = region.Stream.Clone();
            if (mode == ParamsRules.Mode.Paused)
            {
                stream.EnterPause();
            }

            uint own = OwnKinds == 0 ? 15 : OwnKinds;
            var ctx = new FrameContext { Leg = Leg.Subscriber, AllowedKinds = p.Kinds & own };
            foreach (var f in u.Frames)
            {
                var v = stream.ApplyFrame(f, p, ctx);
                if (v != null)
                {
                    return Violation.RegionLevel(v.Rule, v.Reason);
                }
            }

            region.Stream = stream;
            region.Status = u.Status;
            region.Level = u.Level;
            region.LastParams = p.Clone();
            return null;
        }
    }
}
