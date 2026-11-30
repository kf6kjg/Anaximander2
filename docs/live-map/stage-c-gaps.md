# Stage C gap list

What building the relay (`Source/LiveMap.Relay`, 2026-11-29) from these documents found: places where the text left a
reading open, a rule that cannot be met as written, or a defect in the stage B code. Each entry has the id, where, what
was open, the reading implemented (marked in the relay source and in
[docs/live-map-relay.md](../live-map-relay.md) where it matters to operators), a suggested correction and a severity
(as in [stage-b-gaps.md](stage-b-gaps.md): **High** = two MUSTs cannot both be met or a legitimate peer is closed;
**Medium** = two plausible readings interoperate wrongly; **Low** = wording, test strength or an unlikely corner).

None of these is corrected in the specification text yet: each needs a coordinator or owner decision. C-12 was a
mechanical defect in `Source/LiveMap` and is fixed, with a regression test.

| Id | Sev | Status | Topic |
| --- | --- | --- | --- |
| C-01 | Medium | open | A new kinds filter races the updates already in flight |
| C-02 | Low | superseded by R2-3 | The rejected-key limit cannot come after the key check |
| C-03 | Low | open | A pong timeout cannot be told with close 4003 |
| C-04 | Medium | open | Which side enforces `max_regions`, and which regions are kept |
| C-05 | Low | open | "A region outside the subscription" for Resync |
| C-06 | Medium | open; ends now flushed (R2-1) | Stale streams beyond a dropped connection |
| C-07 | Low | open | A session that has sent only heartbeats |
| C-08 | Low | open | What "currently holds" grid coordinates means for 4005 |
| C-09 | Low | open | Per-tile dot cap: hysteresis, rate and kinds |
| C-10 | Medium | open; bound by decoded size (review 02 L-3) | The operator delay buffer has no bound |
| C-11 | Low | open | Epoch of a snapshot after a gap the relay can no longer reconstruct |
| C-12 | Low | fixed in `Source/LiveMap` | The subscriber model ignored its own kinds for aggregate counts |
| C-13 | Medium | open | Count limits are enforced after decoding, not before or during |
| C-14 | Low | open | Unknown groups nested deeper than 512 |
| C-15 | Low | open | Subscriber-leg batching and resampling corners |
| C-16 | Low | open | Which close is "clean" |
| C-17 | Medium | open; never lost at a session end (R2-1) | Resampling delays a hide for zoomed-out subscribers |

17 entries: 0 High, 6 Medium, 11 Low.

## Entries

### C-01 A new kinds filter races the updates already in flight

- Where: protocol.md "Subscriber obligations" (B-18: "A Subscribe replaces the subscription and the kinds filter but
  discards no region by itself"), "Processing a frame" step 6 (live kinds within `Params.kinds` ∩ own `kinds`);
  `SubscriberModel.OnSubscribeSent`.
- Open: the subscriber applies its new filter from the moment it sends Subscribe, but updates the relay built under the old
  filter are still on the wire. An entity of a kind the new filter drops then breaks step 6 and the subscriber discards the
  region and sends Resync. Nothing says when a new filter takes effect.
- Reading: on a Subscribe whose kinds differ, the relay starts a new stream for every region of the subscription (the
  text's "the relay sends gone and new streams"); the discards before the new streams arrive are spurious but harmless, and
  a Resync that follows only starts another stream. The relay test `KindsFilterDeliversOnlyThoseKinds` tolerates exactly
  those `kind-not-allowed` discards.
- Suggested: "a new kinds filter applies to streams that start after the Subscribe is sent (a higher `stream`); the relay
  starts a new stream for every region when the filter changes".

### C-02 The rejected-key limit cannot come after the key check

- Where: protocol.md "Upgrade checks, in order" (key 403 second, limits 429 last), "Authentication" ("Rejections are
  rate-limited per address"), Limits ("rejected keys 10 per minute per address").
- Open: if every attempt is answered by the key check first, a guesser still learns 403 or 101 for every guess and the
  limit does nothing.
- Reading: once an address has used its rejected keys for the minute, every producer upgrade from it gets 429 with
  `Retry-After` before its key is looked at (even a correct key). The other checks keep their order.
- Suggested: add a row "Producer only: rejected-key limit of the address (HTTP 429)" between "Relay ready" and the key check.
- *Superseded (review 02, M-6, decision R2-3, [dispositions](stage-cd-review-dispositions.md)): that reading let anyone sharing
  an address with producers lock them out. The key is now compared first and only failed attempts are limited; a valid key
  is never refused by the limiter.*

### C-03 A pong timeout cannot be told with close 4003

- Where: protocol.md Limits ("the relay pings every 30 s; no pong within 30 s closes", 4003).
- Open: a peer that does not answer pings is not reading; a close frame will not reach it. ASP.NET Core's keep-alive
  timeout aborts the connection instead.
- Reading: the relay uses the WebSocket keep-alive (interval and timeout from the settings) and aborts on timeout.
- Suggested: "closes (4003) or aborts the connection".

### C-04 Which side enforces `max_regions`, and which regions are kept

- Where: protocol.md Limits ("Live regions per subscription … `max_regions` … 1008") and "Subscriber obligations" ("More
  live regions than `max_regions` closes the connection (1008)").
- Open: a subscription of `max_tiles` tiles at zoom 8 can cover far more regions than `max_regions`. Closing the subscriber
  for a subscription the relay accepted would be odd, and nothing says which regions the relay sends when it holds back.
- Reading: the relay never sends more than `max_regions` live regions on one connection; when more are covered it keeps the
  first by grid y, then grid x (south to north, west to east), and sends the others only when room frees. It does not close
  the subscriber. The subscriber's 1008 remains a check on the relay.
- Suggested: state that the relay limits itself and the selection order, or reject such a Subscribe with 1008.

### C-05 "A region outside the subscription" for Resync

- Where: protocol.md Limits ("Resync for a region outside the subscription is ignored").
- Reading: a region the relay is not streaming on that connection (outside the tiles, beyond `max_regions`, or with no
  producer) is outside the subscription; such a Resync is ignored and not counted.
- Suggested: say so.

### C-06 Stale streams beyond a dropped connection

- Where: protocol.md "Relay obligations" (stale for the grace after a connection ends without a clean close, then
  `RegionGone` reason 1 "if no new session arrives").
- Open: a superseded session (4001), or a producer that reconnects, leaves the old stream with no data until the new
  session's first frame, which can be many seconds away (B-04); the text says nothing about that interval.
- Reading: the old stream is shown stale (status 1, no frames) from the moment its session ends or is superseded until the
  new session publishes its first frame or pause, which starts a new stream. The grace timer stops when a new session's hello
  is accepted, so a new session that sends only heartbeats keeps the region stale, not gone.
- Suggested: state that interval; optionally let the grace run until the new session's first frame.

### C-07 A session that has sent only heartbeats

- Where: protocol.md "Subscriber obligations" ("The first update of a stream may carry no frames (a stale or paused start)").
- Reading: a region whose session has published nothing but heartbeats is not announced to subscribers until its first
  frame or pause (a live, frameless start is not one of the listed cases).
- Suggested: say so, or allow a live frameless start.

### C-08 What "currently holds" grid coordinates means for 4005

- Where: protocol.md "Sessions and handshake" (a hello claiming coordinates that another region UUID currently holds, 4005).
- Reading: a region holds its coordinates while it has a session or is stale within its grace; a stale region's coordinates
  are free once it is gone. A region UUID that reconnects with other coordinates is a region that went away and another that
  appeared (its old coordinates get `RegionGone` reason 1).
- Suggested: say so.

### C-09 Per-tile dot cap: hysteresis, rate and kinds

- Where: protocol.md "Dot caps" (per tile, provisional 2000).
- Open: entering and leaving the cap at the same count makes a tile switch between aggregates and dots every frame; the text
  gives no hysteresis, evaluation rate or kinds.
- Reading: a tile of the subscription is capped when its regions' live dots of the subscriber's own kinds exceed the cap, and
  released when they fall to 90% of it; the relay evaluates at most once per second per subscriber; capped regions are sent
  with level 5 parameters combined field by field like a zoom floor. This is relay policy that stage D may change.
- Suggested: give the hysteresis in the text (as the producer's own dot cap does: 90% for 10 s).

### C-10 The operator delay buffer has no bound

- Where: protocol.md "Relay obligations" ("Delay: an operator delay buffers whole producer messages in order").
- Open: at the producer limits (20 messages a second of up to 256 KiB) a delay of a few seconds buffers hundreds of MiB per
  region.
- Reading: the relay holds at most `Feed.MaxDelayBufferBytes` (default 8 MiB) of delayed messages per region and closes a
  producer that would exceed it with 1008 (its buffered data is then dropped, as for any ended session).
- Suggested: add a limit row (and a close code) for the delay buffer, or bound the delay.

### C-11 Epoch of a snapshot after a gap the relay can no longer reconstruct

- Where: protocol.md "Ordering and healing" (relay drops are healed by "a snapshot (same epoch if no reassignment happened
  in between, otherwise the next)").
- Open: a relay that keeps recent frames only for a short window cannot tell, for a subscriber that has fallen out of it,
  whether an index ended and was reused in between, so it cannot prove that the same epoch is safe.
- Reading: such a snapshot uses the next epoch (the subscriber rules accept the next epoch for any snapshot). The relay
  sends a coalesced delta whenever the frames are still held.
- Suggested: "the same epoch only if no reassignment happened and no index ended and was reused; the next epoch is always
  allowed".

### C-12 The subscriber model ignored its own kinds for aggregate counts (fixed)

- Where: `Source/LiveMap/StreamModel.cs` `ApplyAggregate`; protocol.md "Processing a frame" step 4 ("a count for a kind
  outside `Params.kinds` (on the subscriber leg also outside the subscriber's own `kinds`) other than 0 is a violation").
- Defect: the check used `Params.kinds` only, so a relay that counted kinds outside a subscriber's filter passed the model.
- Fixed: the check uses the frame context's allowed kinds (`Params.kinds` on the producer leg, `Params.kinds` ∩ own kinds on
  the subscriber leg). Regression test: `RuleTests.SubscriberAggregateCountsOutsideItsOwnKindsAreAViolation`. Every vector
  still passes.

### C-13 Count limits are enforced after decoding, not before or during

- Where: protocol.md Limits ("Receivers enforce these before or during decoding"), `Wire.TryDecode`, `StreamModel.ApplyFrame`.
- Open: the size limit is enforced before decoding, but the 4,096-per-frame counts only after the whole message is decoded.
  A producer message of empty `EntityState` entries (2 bytes each) decodes to about 40 bytes of objects per wire byte:
  measured with protobuf-net 3.4.40, 120 KB of empty states allocated 4.7 MiB before the count check closed it (1008); a
  full 256 KiB message about 10 MiB, transiently.
- Reading: accepted as bounded (producers are keyed; subscriber messages are at most 1 KiB; one message is decoded at a time
  per connection), recorded for stage E's load measurements.
- Suggested: either say "after decoding, within the message size" or pre-scan field 5 tags before decoding.

### C-14 Unknown groups nested deeper than 512

- Where: protocol.md "Decoding" ("Unknown field as a group (wire types 3 and 4): skipped").
- Observed: protobuf-net 3.4.40 refuses nesting deeper than its `TypeModel.MaxDepth` (512) with an exception, so such input
  closes with 1007 instead of being skipped. That is the safe outcome (no unbounded recursion); the relay test
  `DeeplyNestedGroupsClose1007` pins it.
- Suggested: add "groups nested deeper than 512: 1007" to the decoding table and a vector.

### C-15 Subscriber-leg batching and resampling corners

- Where: protocol.md "Relay derivations" (resampling; "`frames_per_message` on the subscriber leg is the most frames one
  `RegionUpdate` carries"), "Mode changes".
- Readings: when more kept frames are waiting than `frames_per_message` (a subscriber that fell behind), they are coalesced
  into one frame; when the delivered parameters change, the last frame under the old ones is sent even if it is not on a
  multiple of the interval, so that the change lands in the next update's first frame; frames of one update share one set of
  parameters, so a change of parameters waits for the next message (a region appears once per message).
- Suggested: none needed beyond stating that coalescing is always allowed.

### C-16 Which close is "clean"

- Where: protocol.md "Relay obligations" ("A clean close (1000 or 1001) ends the region at once").
- Open: a producer answers the relay's own close (for example 4000) with a close frame of its own, often 1000.
- Reading: clean means the producer started the close with 1000 or 1001; a producer's answer to a close the relay started is
  not clean (the region goes stale).
- Suggested: say "a close the producer starts with 1000 or 1001".

### C-17 Resampling delays a hide for zoomed-out subscribers

- Where: protocol.md "Ordering and healing" (hide and remove win over motion), "Relay obligations" (the delay's exposure
  "up to the delay plus one batch span"), "Zoom ceiling" (floors at 1 s and 2 s).
- Open: a hide in a producer frame that a floor's resampling skips reaches that subscriber with the next kept frame, up to
  one floor interval later (1 s at zoom 3 and 4; aggregates every 2 s from zoom 5). No position after the hide is ever sent
  (frames are built from state that includes it), and subscribers stop extrapolating after min(one interval, 1 s), but the
  last dot stays on screen that much longer.
- Reading: implemented as written (hides follow the resampled frames).
- Suggested: an owner decision: either the relay sends a removal at once regardless of resampling (a frame off the multiple),
  or the exposure statement counts the floor interval.
