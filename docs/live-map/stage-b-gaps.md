# Stage B gap list

What a codec, a stand-in producer and conformance tests built **from these documents alone** found
(2026-11-29: `Source/LiveMap`, `Source/LiveMap.StandIn`, `Source/LiveMap.Tests`; protobuf-net 3.4.40). Every
time the reading was not forced by the text, it is here: the id, where, what was open, the reading
implemented (the stricter, safer one where there was a choice, unless the entry says otherwise), the
correction made in the text (marked **B-nn** there) and a severity.

Severity answers: *could a conforming-looking implementation interoperate wrongly?*
**High** = two MUSTs cannot both be met or a legitimate peer is closed; **Medium** = two readings are
plausible and interoperate wrongly; **Low** = cosmetic, test strength or an unlikely corner.

Status: **corrected** = text changed, reading is now normative; **decision** = the correction is my proposal,
the coordinator or owner should confirm it; **vector** = the vectors were wrong or too weak.

| Id | Sev | Status | Topic |
| --- | --- | --- | --- |
| B-01 | Medium | vector, corrected in the generator | Subscriber session states show a later step's values |
| B-02 | Medium | vector, corrected in the generator | `zoom-floor-then-dots` subscribes with unaligned tiles |
| B-03 | Medium | corrected | "mid-session" wire vectors name no session state |
| B-04 | Medium | corrected | Can a session open with a heartbeat? |
| B-05 | Medium | corrected | Update timer of an index first seen in a same-epoch snapshot |
| B-06 | Medium | corrected | Snapshot spacing against rotation, periodic and healing snapshots |
| B-07 | Low | corrected | `software` length is on the wire, not after decoding |
| B-08 | Low | corrected | Float to byte conversion precision |
| B-09 | Low | corrected | Where `colour-out-of-range` sits in the face steps |
| B-10 | Medium | corrected | Opt-out reasons, seated avatars, unowned land cells |
| B-11 | Low | vector | Vectors do not tell floor from round, the band, or the lowest particle link |
| B-12 | **High** | decision | "Hide at once" against the message-rate bound and the snapshot spacing |
| B-13 | **High** | decision | Applying a control: 1 s, the 2 s deadline and frame spacing cannot all hold |
| B-14 | Medium | decision | The 10 s message bound when parameters change inside the window |
| B-15 | Low | corrected | Which messages the 20 per second and the average count |
| B-16 | Low | corrected | The list of early batch ends is incomplete |
| B-17 | Medium | corrected | Heartbeats against a batch that is still filling; what a heartbeat names |
| B-18 | Medium | corrected | Subscriber edge cases the text leaves open |
| B-19 | Low | corrected | Aggregate bytes outside aggregate frames; counts of dropped kinds |
| B-20 | Low | corrected | Backoff jitter, reset and `Retry-After` |
| B-21 | Low | corrected | First `t_ms` of a producer's stream |
| B-22 | Low | corrected | Absent against explicit empty in the vectors' JSON |
| B-23 | Low | corrected | Particle expiry comparison |

23 gaps: 2 High, 10 Medium, 11 Low. Two are vector defects found by replaying the vectors (B-01, B-02), one is
vector weakness (B-11); all others are specification gaps.

## Vector defects

### B-01 Subscriber session states show a later step's values (vector bug)

- Where: `sessions.json`, `subscriber_sessions` `join-and-deltas` step 2 and `relay-layout-change` step 3.
- Open: the `regions` state after the step lists entity 5 with the motion of the *next* step (25856 where the
  step's frame says 25600; 101 where it says 100). The prose cannot be what the vector says.
- Cause: `Stream.summary()` in the generator returned the live entries by reference and later frames mutated them.
- Done: `eng/live-map/generate_vectors.py` copies the entries (`copy.deepcopy`); vectors regenerated; `--check`
  passes; only those two values changed.
- Severity: Medium. A correct subscriber model failed two sessions; one that copies the bug would pass them.

### B-02 `zoom-floor-then-dots` subscribes with unaligned tiles (vector bug)

- Where: `sessions.json` `zoom-floor-then-dots` step 1: zoom 5 with tile coordinates 1000. protocol.md Limits and
  live-map.proto require multiples of 2^(zoom-1) = 16; 1000 is not (992 holds region 1000).
- Open: the generator's subscriber model never validated a Subscribe; the vector contradicts its own rule
  (`subscribe-unaligned` rejects exactly this).
- Done: the generator's `sub()` helper aligns the tile to the zoom (992 for zoom 5); regenerated; `--check` passes;
  only that step's tile fields and hex changed.
- Severity: Medium. A strict relay or codec rejects the session's own Subscribe.

### B-11 The vectors do not discriminate common implementation errors (vector weakness)

- Where: `producer.json` `quantization`, `entities`.
- Open: replacing `floor` by `round` for layout-1 x, y and z, or for the avatar band (`floor(z / 4)`), passes every
  vector, because every input is a multiple of the quantum or has a fraction below one half (21.1/4 = 5.275,
  21.9/4 = 5.475); the position-link rule ("lowest-numbered link with a visible particle system") is tested by no vector
  (the one with two particle links is a physical object); the threshold at 16320 versus 16319 has no integer pair.
- Done: `RuleTests` in `Source/LiveMap.Tests` checks floor against round (10.99 m = 175 sixteenths; avatar at 23 m is in
  the 22 m band), the same-4-m-cell property over 20,000 random positions, and the lowest link. Suggested: add vectors at
  z 10.99 (layout 1), avatar z 23 and a non-physical object with particles on links 4 and 2.
- Severity: Low. A codec with the error passes the vectors and misplaces dots by up to a quantum, or across a parcel
  boundary for round on x.

## Gaps in the text

### B-03 "mid-session" wire vectors name no session state

- Where: README.md and `wire.json` `context` ("mid-session", "mid-session, coarse epoch 2; frame 31 follows frame 30").
- Open: 13 producer data vectors are valid or invalid only relative to a session state (epoch, layout, last
  frame_seq and `t_ms`, live set, previous parameters). The state is prose; "frame 31 follows frame 30" does not say that
  index 3 must be live.
- Reading: the state is derived from the message (dots live in its epoch and layout, previous frame one interval earlier,
  `message_seq` one less, default control) plus index 3 live for `region-data-coarse-multi-frame`.
- Correction: the derivation is now stated in protocol.md "Conformance". Suggested better: a `preset` object per vector.
- Severity: Medium. Another implementer's preset changes which rule rejects a vector, or whether it is accepted.

### B-04 Can a session open with a heartbeat?

- Where: protocol.md "Messages and frames" (heartbeat, 5 s) and "Mode changes" (first frame).
- Open: with `frame_interval_ms` 4000 and `frames_per_message` 10 the first batch needs 40 s, the relay closes a
  silent session at 15 s and expects a message every 5 s. Nothing says the first message may be empty. A strict reading
  (the first message carries a frame) makes such sessions impossible.
- Reading: the first message may be a heartbeat; its `effective` states what the frames will use; the mode-change rule
  compares only with an earlier message.
- Correction: protocol.md "Messages and frames" and producer.md "Connection". `ProducerSessionModel` accepts it.
- Severity: Medium. A relay that rejects it closes producers at slow parameters on every start.

### B-05 Update timer of an index first seen in a same-epoch snapshot

- Where: protocol.md "Processing a frame" step 3, producer.md "State changes".
- Open: "a same-epoch snapshot neither counts nor resets that interval" has no answer for an index that first appears in
  a same-epoch snapshot (a healing snapshot after a discard carries entities the relay never saw added): no previous
  `added`, so no limit, or a limit from the snapshot?
- Reading (stricter): the snapshot is that index's `added`; retained indices keep their timers. The stand-in resets the
  timer of every retained entity in a healing snapshot (it cannot know what the relay saw).
- Correction: protocol.md step 3.
- Severity: Medium. Found by a randomised test (`update-rate` 4000 after a healed discard).

### B-06 Snapshot spacing against rotation, periodic and healing snapshots

- Where: protocol.md "Processing a frame" step 2; Control ranges.
- Open: the spacing exempts stream start, layout change and the end of aggregate or pause only. A rotation, a periodic
  snapshot or a healing snapshot sooner than `state_min_interval_ms` after the previous one is therefore rejected, while
  `snapshot_interval_frames` may be 1 (every 100 ms) and the lost-rotation heal needs a new epoch.
- Reading: not exempt; the producer waits ("at least every N frames" is a target, spacing wins).
- Correction: protocol.md step 2.
- Severity: Medium. A producer that follows "every N frames" literally is closed.

### B-07 `software` length is on the wire

- Where: protocol.md "Sessions and handshake" (hello rules), live-map.proto.
- Open: "at most 64 bytes on the wire" with "invalid UTF-8 is accepted": protobuf-net replaces invalid bytes with U+FFFD
  (3 bytes each in UTF-8) when it decodes a string, so 30 bytes of 0xff measure 90 after decoding.
- Reading: the codec reads field 8 as bytes (`ProducerHello.SoftwareBytes`) and measures those.
- Correction: protocol.md and the proto comment.
- Severity: Low. Only logs are at stake; a relay measuring the string closes a producer with a 22-byte invalid name.

### B-08 Float to byte conversion precision

- Where: visibility.md "Face colour alpha".
- Open: `floor(A × 255)` in single or double precision differs at a few values (the value just under 1/255).
- Reading: single precision, `(byte)(A * 255f)`, as the text says LibreMetaverse serializes it (not re-verified here).
- Correction: stated in visibility.md.
- Severity: Low.

### B-09 Where `colour-out-of-range` sits in the face steps

- Where: visibility.md "Face colour alpha" and "Faces" (steps 1 to 8).
- Open: the reason is not a step; its order against `no-texture` and the others is undefined (every vector has an
  otherwise valid face).
- Reading: checked first.
- Correction: visibility.md.
- Severity: Low.

### B-10 Opt-out reasons, seated avatars, unowned land cells

- Where: producer.md "Opt-outs"; `producer.json` `optouts` (`reason` values appear in no prose).
- Open: (a) which `reason` when several apply; (b) where a seated avatar is tested, when the object's root and the seat
  are in different parcels; (c) a land cell no parcel owns.
- Reading: (a) region, parcel, user, then `seated-` plus the avatar's reason; (b) at the object's position and at the
  avatar's own when it differs (the model takes both; the vectors only carry one position); (c) unknown, so suppressed.
- Correction: producer.md "Opt-outs".
- Severity: Medium. (b) is a privacy edge: a vehicle spanning a private parcel.

### B-12 "Hide at once" against the message-rate bound and the snapshot spacing (decision)

- Where: producer.md "State changes" and protocol.md "Messages and frames" (early ends; bound
  10 000 / (interval × frames_per_message) + 2 messages with frames per 10 s) and "Processing a frame" (snapshot spacing).
- Open: two MUSTs. Every opt-out hide ends its batch and goes out at once, so n entities crossing into a private parcel
  in n different frames cost n messages, while the bound allows two beyond the schedule. And "after discarding unsent
  messages" needs a healing snapshot, which the spacing may forbid for a second.
- Reading (privacy first): a message that carries a `hidden` state or a snapshot counts toward the 20 per second
  bound only; the healing snapshot after an opt-out hide waits for the spacing (the hide can be late by up to
  `state_min_interval_ms` behind a backed-up connection).
- Correction: protocol.md "Messages and frames", producer.md "State changes". **Decision needed**: the owner may prefer
  to bound hides differently (for example by coalescing within a frame interval) or to exempt the healing snapshot from
  the spacing.
- Severity: High. Randomised stand-in runs exceeded the bound until this was chosen.

### B-13 Applying a control: 1 s, the deadline and frame spacing cannot all hold (decision)

- Where: protocol.md "Control channel" (apply within 1 s; 2 s plus one interval deadline), "Messages and frames"
  (frames 0.9 × `frame_interval_ms` apart); producer.md "Control and self-degradation".
- Open: (a) a control that slows frames to 10 s needs a first frame no sooner than 9 s after the last, yet the control
  must be named within 1 s (deadline 2.2 s); (b) a batch of 10 frames at 1 s fills in 10 s, the deadline 2.2 s;
  (c) a message that sat unsent across a stall names an older control after the deadline; (d) a heartbeat can only name
  the new control when no mode, kinds or layout changes.
- Reading: the first frame after a change is spaced by 0.9 × the smaller of the previous and the new interval (the
  relay model does the same); a batch still filling under the new control ends early 1 s after the control arrived;
  unsent heartbeats are dropped when a control applies; a stalled producer is closed by the deadline.
- Correction: protocol.md "Messages and frames", "Control channel". **Decision needed** on the spacing relaxation
  (without it a relay enforcing the deadline closes every producer that a control slows by more than about 2 s).
- Severity: High. Found by randomised runs (`control-deadline`, `frames-too-close`).

### B-14 The 10 s bound when parameters change inside the window (decision)

- Where: protocol.md "Messages and frames".
- Open: the bound depends on the parameters; a window that spans a change (level 0 at 5 messages a second, then level 1
  at one) holds more messages than the new parameters allow.
- Reading: the bound uses the smallest interval × frames_per_message among the messages with frames in the window.
- Correction: protocol.md. **Decision**: lenient; a stricter alternative is to forget messages before the change.
- Severity: Medium. A literal relay closes a producer on every control change.

### B-15 Which messages the 20 per second and the average count

- Where: protocol.md Limits ("Producer data messages").
- Open: "data messages" and "data messages that carry frames" appear in the same row.
- Reading: all data messages (heartbeats too) count toward 20 per second; only messages with frames toward the average.
- Correction: Limits row and "Messages and frames".
- Severity: Low.

### B-16 The list of early batch ends is incomplete

- Where: protocol.md "Messages and frames".
- Open: the list omits naming a received control in time (B-13), entering pause, and (implicit) the 5 s rule.
- Correction: list extended.
- Severity: Low.

### B-17 Heartbeats against a batch that is still filling; what a heartbeat names

- Where: protocol.md "Messages and frames", producer.md "Connection".
- Open: "a heartbeat never splits a batch's frames": may a heartbeat go out while frames wait for their batch? Which
  control and `effective` does it name? (Both are needed for slow parameters: B-04.)
- Reading: yes, a heartbeat is a separate message and the batch stays; it names the newest control that changes no
  mode, kinds or layout, otherwise the previous message's control and parameters.
- Correction: text added.
- Severity: Medium. The other reading sends nothing for up to `frame_interval_ms × frames_per_message` and is closed at 15 s.

### B-18 Subscriber edge cases the text leaves open

- Where: protocol.md "Subscriber streams", "Ordering and healing", "Subscriber obligations"; sessions `gap-then-resync`.
- Open: a `stream` lower than the current; `status` 1 with frames; the stream, status and level shown for a discarded
  region; stream numbering after `gone`; whether a Subscribe discards regions; invalid `params` in an update; the first
  update of a stream with no frames.
- Reading: see the bullet added to "Subscriber obligations" (all region-level violations except `max_regions`, which is 1008).
- Correction: protocol.md "Subscriber obligations".
- Severity: Medium. Subscribers disagreeing here send different Resyncs.

### B-19 Aggregate bytes outside aggregate frames; counts of dropped kinds

- Where: protocol.md "Frame kinds", "Aggregate cells".
- Open: nothing forbids `aggregate` bytes in a delta or snapshot, or a nonzero count for a kind outside `Params.kinds`
  ("count 0" reads as a producer duty, not as a check).
- Reading: both are violations.
- Correction: protocol.md "Processing a frame" step 4.
- Severity: Low (a dropped kind leaking a count is a small privacy leak).

### B-20 Backoff jitter, reset and `Retry-After`

- Where: protocol.md "Errors and close codes", producer.md "Connection".
- Open: "random jitter" has no range; no rule resets the doubling; HTTP 429 carries `Retry-After`.
- Reading: 50% to 150%; restart at 1 s after a session of at least 60 s; honour a longer `Retry-After`.
- Correction: both places.
- Severity: Low.

### B-21 First `t_ms` of a producer's stream

- Where: protocol.md "Time and sequence numbers".
- Open: the subscriber leg starts at 0; the producer's first frame has "ms since the stream started" but may be
  sampled after the hello.
- Reading: any value on the producer leg (the relay rebases).
- Correction: protocol.md "Processing a frame" step 1.
- Severity: Low.

### B-22 Absent against explicit empty in the vectors' JSON

- Where: README.md "Conformance vectors".
- Open: "values not present are proto3 defaults" but the vectors write `"frames": []` and `"motion": []`.
- Reading: the same as absent.
- Correction: README.md.
- Severity: Low.

### B-23 Particle expiry comparison

- Where: visibility.md "Particles" step 1.
- Open: "less than that time has passed" with the age in ms and the limit in 1/256 s: rounding of the limit.
- Reading: exact integers: expired when `age_ms × 256 ≥ source_max_age_q × 1000`.
- Correction: visibility.md.
- Severity: Low.

## Implementation choices that are not gaps

The text was clear; listed so that nobody reads them as open: motion records are little-endian and layout 2 has no
`vz`; `hidden` is op 3 on the producer leg only; every vector is loaded at test time and every rejection is checked
for its error class, close code and the rule that fired; wire-leniency outcomes (numeric wire types, groups, overlong
varints, repeated scalars) are protobuf-net's and pass as listed.
