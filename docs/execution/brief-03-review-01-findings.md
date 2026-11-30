# Brief 03 review 01: live map wire protocol specification (cold read)

- Reviewer: fresh session, no author history, no design brief read. Read only, except this file.
- Candidate: `brief/03-live-maps` at `5b1ca01`: `docs/live-map/{README.md,protocol.md,producer.md,visibility.md,live-map.proto}`,
  `docs/live-map/vectors/*.json`, `eng/live-map/generate_vectors.py`, `docs/adr/0040-live-map-wire-protocol.md`.
- Also read: ADR 0005, 0024, 0038 (relevant parts); renderer sources `OBBRenderer.cs`, `FaceTextureSampler.cs`,
  `MaterialLookup.cs`, `TextureMipBuilder.cs`, `SurfaceRasterizer.cs`; `Source/RestApi/RestAPI.cs` (`Authorized`).
- Halcyon: `../halcyon` read only with `git show`/`git grep` at `75209d4` (the working tree is at `a8f87345`; nothing
  was read from the working tree, nothing modified).
- Question: what would a producer, a relay and a browser subscriber implementer have to guess from this spec alone?
- Severity: would a conforming-looking implementation interoperate wrongly or leak?

Counts: blocker 1, high 9, medium 12, low 12, nit 5.

## Checks run

| Check | Result |
| --- | --- |
| `python3 eng/live-map/generate_vectors.py --check` | "vectors up to date", exit 0 |
| All four vector files parse as JSON | yes. Keys as README describes, plus undocumented `motion_hex`/`aggregate_hex` (N1) |
| Hand quantization, `producer.json` `quantization`: centre L1/L2, last-cell L1/L2, clamp-high-z-and-velocity L1/L2, velocity-rounding L1/L2, negative-z L1/L2, parcel-boundary-below L1/L2 | all 12 record fields and decoded values agree with protocol.md §Motion records (e.g. 255.999f×256 = 65535.74 → 65535; z 25.5 → 408 → 25.53125; L2 z 25.5/16 → 1 → 24; v −0.125 → floor(0) = 0, −0.375 → floor(−1.0) = −1) |
| Byte decode by hand: `region-data-snapshot` (motion `2b1a 0080 0040 9001 04 fe 00` / `007f 0100 ffff ffff 7f 80 00`, colour varint `a080810e` = 29376544 = 0x01C03E20), `region-data-aggregate` (t_ms varint `a09c01` = 20000; avatar block `03 .. ff(5) .. 01(15)`, emitter byte 2 = 7), `region-data-coarse-multi-frame`, `subscriber-update` stale region | bytes match `message` and the descriptions |
| Hand entity/face/particle vectors: physical-ball (0x01FF8080), vehicle-two-prims (0x01FF5555), invisible-emitter (c = 2560 div 26 = 98, size 1616 div 32 = 50), physical-with-particles (count 393, colour 0x01DF3040), alpha-weighted-colour (9, 0, 245), product-85-6 / product-boundary-fail, mask-all-pass, rate-floor (saturates), interp-scale (400), expired/not-yet-expired | all agree |
| Integer alpha rules vs single precision: brute force over all 65,536 (a_f, a) pairs emulating float32 `a_f/255f`, `*a`, `(byte)` truncation; `≤ 1/255f`; `≥ 0.999f` | 0 mismatches; the visibility.md §Relationship claim holds for the arithmetic |
| Renderer rule mapping: invisiprim set (`OBBRenderer.cs` 83-88), static omissions (`GetFaceTextureAsync` 888-895, `AllMeshFacesInvisible` 739-755), `HasValidTextureEntry` 784-821, `PrimMaterials.Resolve` (PBR, malformed, missing, mode 4, >4, mask below 0.999 → plain), `InvisibleAlpha = 1` | steps 1-7 and framing match; step 8 is stricter as stated. Differences in L1-L3 |
| Halcyon claims at `75209d4` | 10 checked, 9 exact, 1 off by one line (N3): WorldMapModule 284-318 / 699-730 (GetAvatars, HasSafePosition, `Md5Hash(RegionName + tc)`, `UUID.Zero`); `ScenePresence.HasSafePosition` line 853; `SceneGraph.GetAvatars` excludes child agents (1101-1107); `LandObject` `bool[64,64]` line 48; no `SeeAVs` anywhere in `src`; `GetRegionFlags` ~1557 (no map flag); `SceneObjectPart.SetVehicleType` 3780 → physActor, no vehicle-type getter on SOP; `VehicleProperties.Type` line 50; `GetNumberOfSides` 3839 returns 8 for mesh, 1 for sculpt; `MarkMapTileTainted` 1987-1991 increments and has the "tap into Anax server mode" TODO; protobuf-net 3.4.40 in both `Directory.Packages.props` |
| Tile server key model (`RestAPI.cs` 125-133) | exactly one header, non-blank, SHA-256 of UTF-8 value compared to stored hashes with `FixedTimeEquals`: matches protocol.md (L10 for wording) |

What is solid: the codec layer (schema, canonical encoding, motion record layout, quantization arithmetic, aggregate
layout), the producer-leg session model for the common cases, the visibility arithmetic and its correspondence to the
renderer, and the Halcyon facts. The gaps are concentrated in the subscriber leg (no vectors at all), the relay's
derived streams, the control channel's enforcement, and three privacy edges.

## Blocker

### B1. Subscriber-leg epoch rules cannot be satisfied by a relay that forwards producer epochs

Where: protocol.md §Processing a frame steps 2 and 4, §Time and sequence numbers, §Ordering and healing (Resync,
producer reconnect), §Zoom ceiling, §Dot caps (per tile), §Relay obligations ("forwards indices, epochs and states as
the producer sent them"), §Subscriber obligations ("process frames as in Processing a frame").

The subscriber applies the same snapshot rule as the relay: epoch equals the current one, or current + 1, "required
for the first snapshot of a session, after aggregate frames and after pause". Cases a relay must handle:

1. A subscriber joins a region whose producer is at epoch 5. The subscriber has no current epoch (the reference model
   starts at 0, so it requires 1). The relay forwards 5. Reject, or the subscriber guesses "first snapshot: any epoch".
2. Zoom floor or per-tile cap: the relay sends this subscriber aggregate frames derived from a dots region, then the
   subscriber zooms in. The next snapshot must carry epoch + 1, but the producer's epoch has not changed and the
   indices are the same ones. The relay must either invent an epoch (forbidden) or send a snapshot the subscriber
   rejects.
3. Producer reconnect: the session changes and the epoch restarts at 1 (producer.md §Connection). "Subscribers drop all
   interpolation history" but nothing says they reset the epoch; 7 → 1 fails step 2.
4. After a gap/Resync the subscriber "accepts the next snapshot... whatever its frame_seq" but nothing about its epoch,
   and the relay's healing snapshot is same-epoch, which step 2 allows "only while dots are live" (after discarding,
   are they?).

There are no subscriber-leg session vectors, so nothing pins any reading. Two independent implementations will
disagree on every region join after the first rotation.

Suggested wording (subscriber leg, new paragraph under §Processing a frame): "On the subscriber leg the epoch is not
checked for continuity across a stream start. A stream starts when the region enters the subscription, when
`RegionUpdate.session` changes, and when the subscriber has discarded the region. Its first frame is a snapshot or an
aggregate frame with any epoch ≥ 1, which the subscriber adopts. After that, a snapshot's epoch equals the current one
or is greater (the relay may skip epochs it did not send); a delta's equals the current one. A snapshot that follows
relay-derived aggregate frames may keep the epoch." Alternatively let the relay renumber epochs per subscriber stream
as it already renumbers `frame_seq`; that adds no identity. Either way add `sessions.json` subscriber sessions: join at
epoch 5; aggregate (zoom floor) then dots with the same epoch; session change with epoch reset; Resync after a gap.

## High

### H1. Producer-side message dropping contradicts the no-gap producer leg; "mismatch" closes compliant producers

Where: producer.md §Frame budget last bullet ("keep at most one unsent message... drop the older and make the next
frame a snapshot"); protocol.md §Ordering and healing first bullet ("a gap... on the producer leg is a protocol error")
and §Periodic snapshots ("relays MAY compare it with their own and close the session (4000) on a mismatch"); §Entity
indices ("a healing snapshot: same entities, same indices").

A dropped message already has a `message_seq` and `frame_seq`s; sending the newer one creates a gap and the relay closes
4000. The dropped message may also have contained `added` (new indices), `hidden`, a rotation or a mode change, so the
replacement snapshot is not "same entities". Separately, producer.md §State changes keeps a rate-limited appearance
change pending while §Snapshots "carry the current state", so an ordinary periodic snapshot legitimately differs from
the relay's state. A relay that uses its MAY closes compliant producers.

Suggested: "Sequence numbers and `t_ms` order are assigned when a message is handed to the WebSocket. A producer may
discard a message it has not yet handed over; it then renumbers, and the first frame it sends is a snapshot: same epoch
if no rotation is pending, otherwise the next." Define the snapshot check narrowly ("the set of indices and their kinds
differ from the relay's live set after applying the snapshot's own frame") or remove the MAY. Add a session vector: a
same-epoch snapshot that adds an index the relay never saw and changes a colour within the rate limit, accepted.

### H2. Layout changes mid-epoch and relay layout conversion are undefined

Where: protocol.md §Motion records, §Mode changes (layout not listed), §Zoom ceiling ("the relay derives the reduced
stream"), §Ordering and healing (coalesced "latest motion record"); producer.md §Sampling last bullet ("differs from the
last one it sent", in the message's layout).

The producer may switch layout 1 ↔ 2 between messages without a snapshot, and entities at rest are not repeated. The
relay then holds mixed-layout last records. It cannot build a full-layout snapshot for a level-0 subscriber from coarse
records, and nothing defines full → coarse conversion. The obvious conversion is not the producer's: floor(q/256) is
exact for x, y and z, but velocity is not (v = 0.375: L1 q = 2, so floor(2/4 + 0.5) = 1; the producer's L2 gives
floor(0.875) = 0). The producer's own delta comparison across a layout switch is undefined (compare bytes? decoded?).

Suggested: add to §Mode changes "a message whose layout differs from the previous message's starts with a snapshot
(same epoch)"; add "relays derive coarse records from full ones as x>>8, y>>8, z>>8 (clamped), vx = clamp(floor((q + 2) / 4))
..." and state that derived values may differ from a producer's own L2 by one unit, so they are never compared. Vector:
L1 → L2 conversion of the quantization cases including v = 0.375.

### H3. Control enforcement has no rule, so "MAY close (4000)" either kills compliant producers or enforces nothing

Where: protocol.md §Control channel ("applies it at its next message boundary and within 1 s", "MUST NOT send more...
A relay MAY close a producer that does (4000)"), §Messages and frames (`control_seq` "0 before any"), §Limits
(frames per message).

Unspecified: which control the relay validates a message against while a newer control is in flight; how long it
waits for the echo (1 s plus RTT plus a batch that started before the control arrived; a batch at fpm 10 × 1000 ms
cannot be cut at a "message boundary" within 1 s); whether `control_seq` may skip; what an echoed seq the relay never
sent means. `frames_per_message` is only a maximum per message, so a producer told fpm 5 can send 5 one-frame messages a
second and satisfy every rule; the relay's batching lever does nothing. `frame_interval_ms` is never checked against
`t_ms` spacing, and "a shorter interval" has no jitter tolerance (a 199 ms gap). `control_seq` "0 before any" cannot
occur because data is forbidden before RelayHello.

Suggested: "Each message is checked against the control named by its `control_seq`, which is one the relay sent and is
non-decreasing. A relay MAY close (4000) a session whose messages still name an older control 2 s after the newer one
was sent. Frames in one message are at least `frame_interval_ms` − 10% apart by `t_ms`, and, averaged over 10 s, a
producer sends at most 1000 / (frame_interval_ms × frames_per_message) + 0.2 data messages per second." Add vectors:
in-flight old control accepted; frames 150 ms apart under a 200 ms control rejected.

### H4. A busy region cannot start a session: first frame vs dot cap

Where: protocol.md §Processing a frame closing sentence ("an aggregate frame" only "when the initial control asks for
aggregates"), producer.md §Snapshots; versus protocol.md §Dot caps and producer.md §Control ("switch to aggregate mode
when candidates exceed `max_entities`") and the `over-dot-cap` vector reason ("the producer must aggregate instead").

With more candidates than `max_entities` at connect, a producer following the dot-cap rule sends an aggregate first
frame, which a relay following the first-frame sentence rejects; a producer following the sentence sends an oversized
snapshot, which every relay rejects. Reconnect loop for exactly the regions that matter. The generator accepts the
self-chosen aggregate (it never checks the control), so the vectors side with the dot cap.

Suggested: "The first frame of a session is a snapshot, or an aggregate frame when the effective parameters are
aggregate (by the control or by the producer's own choice)." Add a session vector: hello, relay hello with
max_entities 2, aggregate first frame, accepted.

### H5. Near-invisible objects become full-strength dots; the anti-spelling rule is defeated

Where: visibility.md §Why, §Faces step 3 and 8 (a_f ≥ 2, a_f × min_alpha ≥ 510), §Object colour, protocol.md §Entity
states (colour carries no alpha); vectors `faces` `face-alpha-2` (counts) and `blank-tinted-half`.

The threshold is the renderer's, where a 2/255 face contributes a 2/255 blend to a tile pixel, i.e. nothing visible.
On the live map the same face makes the whole object a dot of full colour, and nothing on the wire tells the subscriber
the object is 99% transparent. Physical prims at alpha 2/255 are invisible in-world and draw words on the live map:
exactly the abuse visibility.md §Why exists to prevent. Same for particles at alpha 2 (the summary carries alpha, but no
subscriber rule says to use it).

Suggested (owner decision, not a wording fix): either a live-map threshold well above the renderer's (for example every
texel's combined alpha ≥ 128, i.e. a_f × min_alpha ≥ 32640), or carry an opacity byte per object (the minimum combined
alpha of its counted faces) and require subscribers to draw dots with it. Vectors at the chosen boundary.

### H6. Avatar altitude at 1/16 m carries height and posture, contradicting "avatars carry no appearance"

Where: protocol.md §Motion records (layout 1 z = floor(z × 16)), producer.md §State fields ("Height, shape, outfit
colour and attachments would all help tie a dot to a person"), §Identity.

An avatar's reported position is its body centre, about half its height above what it stands on. Two avatars on one
floor, or one avatar seen repeatedly at its usual spot, give relative heights to 6 cm; sitting vs standing is visible.
That is the height fingerprint producer.md says it withholds, and it survives rotation and gaps (exactly what rotation
is meant to defeat).

Suggested: "For kind 1 the producer sends z quantized to 4 m (layout 1: floor(z / 4) × 64; layout 2 unchanged)" or
another coarse band, chosen so that skybox vs ground stays distinguishable. Vector: two avatar heights on one floor give
the same z.

### H7. One API key can silence or impersonate any region permanently

Where: protocol.md §Authentication ("A valid key may publish any region"), §Sessions (supersession 4001, grid 4005),
§Errors last paragraph ("after 4001... it does not reconnect for that region"), producer.md §Connection.

Any simulator holding a key (every simulator in the grid) can connect as any region UUID: the legitimate producer gets
4001 and, by spec, never reconnects until restarted; the impostor then publishes fabricated dots. It can also take the
grid coordinates of a region that is offline. Benign race too: region restarts on process B while old process A
reconnects after a network flap; B is superseded and stops for good, then A shuts down, and the region has no live map.

Suggested: "A relay MUST bind each region UUID to the key that first published it (or to the grid's registry) and refuse
others with HTTP 403. A superseded producer retries after at least 5 minutes, and a relay refuses (4001 to the new
connection) a hello whose `start_unix_ms` is older than the current session's." Grid-coordinate claims SHOULD be checked
against the grid.

### H8. Unknown opt-out state is not specified fail-closed

Where: producer.md §Opt-outs ("enforced here, before any data leaves... MUSTs"; storage is "a simulator and grid schema
decision"; "Changing a flag takes effect within one frame interval of the simulator learning of it").

Nothing says what to send before the simulator has learned a flag: an avatar arriving before its account preference is
fetched, a grid service timeout, parcel data still loading at startup, an estate setting not yet read. A producer that
defaults to "not opted out" publishes an opted-out user's arrival and first seconds of movement. The visibility rule is
"if uncertain, omit"; the opt-out rule has no equivalent.

Suggested: "Until the producer knows every opt-out that could cover a candidate (region, the parcel at its position,
and for avatars and seated objects the user flag of each avatar), the candidate is suppressed. A failed or timed-out
lookup counts as opted out until it succeeds." Vector in `optouts`: avatar with `user_optout: "unknown"` suppressed.

### H9. Vector bug: `updated` erases the entity's motion in the relay state

Where: `sessions.json` `normal-deltas` step 5 and `update-rate-limit` step 3 (entity 900 has no `motion` after the
update); `generate_vectors.py` line 474 (`state["live"][i] = {...}` replaces the entry without keeping `motion`).
README: the state is "each entity with its state fields and last motion record"; protocol.md §Conformance: a relay
"conforms when it reproduces every session's per-step result and state".

A relay that matches the vectors forgets the position of every entity whose appearance changes; its next healing
snapshot for that entity has a state but no motion record, which violates "the set of state indices equals the set of
motion indices" and is rejected downstream. Fix: keep `motion` on `updated` and regenerate.

## Medium

### M1. `hidden` vs `removed` reaches the public and says "still here, in a private place"

Where: protocol.md §Entity states last bullet ("The distinction is for relays' and producers' bookkeeping, not a reason
code"), §Relay obligations (forward states as sent). `hidden` means invisible or opted out; `removed` means derezzed or
left. Forwarded to anonymous subscribers, an avatar's `hidden` says it went into an opted-out parcel (or its user just
opted out) rather than leaving. Suggested: "On the subscriber leg the relay sends `removed` (op 4) for both; op 3 never
appears there." Subscriber vector with op 3 rejected (or mapped).

### M2. Extrapolation draws dots inside opted-out parcels

Where: protocol.md §Subscriber obligations ("extrapolate with velocity for at most two frame intervals beyond the last
record"), §Ordering and healing (no in-flight positions after a hide); producer.md §Opt-outs boundary crossing.

The hide arrives one frame after the last outside record (one batch later at fpm > 1). Until then a subscriber
extrapolates along the last velocity, which points into the parcel: at level 3 (1000 ms) a 20 m/s vehicle is drawn
up to 40 m inside; at `frame_interval_ms` 10000 the window is 20 s. Suggested: "Subscribers do not extrapolate; they
render one frame interval (one batch) behind the newest frame and interpolate only", or cap extrapolation at
min(2 intervals, 0.5 s).

### M3. Vectors put kind, size and colour on `hidden` and `removed`; prose says index only

Where: protocol.md §Entity states table; `sessions.json` `hide-then-readd` step 3 (hex `2a06 0805 1003 1801`: kind 1),
`motion-after-remove` step 3 (kind 2, size 2, colour), `states-unordered`, `kinds-drop-with-remove`. Implementers will
differ on reject vs ignore, and on whether the relay strips them. Suggested: "Other fields of op 3 and 4 MUST be absent;
receivers ignore them" (or reject), and fix the vectors to match.

### M4. Subscriber `kinds` filter vs kind changes and aggregates

Where: protocol.md §Zoom ceiling last paragraph, §Entity states (`updated` may change kind among 2, 3, 4).
With a vehicles-only filter, an `updated` from physical to vehicle must become an `added` (with motion) and the reverse a
`removed`; forwarding `updated` breaks the subscriber's step 6 check. Aggregate counts for filtered kinds: real counts
or 0? Suggested wording for both, plus a subscriber vector.

### M5. Relay healing (coalescing) and subscriber error handling are incomplete

Where: protocol.md §Ordering and healing (coalesced delta), §Subscriber obligations.
Missing: coalescing across an epoch, session, mode, layout or kinds change must produce a snapshot or aggregate; which
op an entity added and then updated in the gap gets (`added` with the latest state); what a subscriber does on a
violation other than a gap (motion for a non-live index, bad epoch, state/motion mismatch): Resync, or close 4000 as the
`subscriber-level-mismatch` vector implies, after which it reconnects and may loop. Suggested: "Any frame-level
violation on the subscriber leg is handled as a gap (discard and Resync); only message-level violations close."

### M6. Zoom-floor parameters are "the larger of the levels", not a defined parameter set

Where: protocol.md §Zoom ceiling ("the larger of the producer's level and the subscriber's floor and caps").
Producer at level 1 (200 ms, fpm 5, L1) and floor level 3 (1000 ms, fpm 1, L2): is the result the level-3 default row,
or the per-field worse values (1000 ms, fpm 5, L2)? A producer at a self-chosen 300 ms? What does `frames_per_message`
mean on the subscriber leg, and which producer frames does the relay keep when resampling? Suggested: "per field, the
less rich of the producer's effective value and the floor's; the relay keeps the first producer frame at or after each
multiple of the interval and coalesces the rest".

### M7. State rate limit vs snapshots

Where: protocol.md §Processing a frame step 3 ("previous `added` or `updated` in a delta"), producer.md §State changes
("counting from its added"). Does a new-epoch snapshot's `added` start the interval? The generator says no
(`updated_at` = None for new-epoch indices, line 450); the `update-rate-limit` vector never tests it; producer.md reads
yes. Separately, a same-epoch snapshot can carry a new appearance and producers may snapshot every frame, so the limit
can be bypassed at frame rate. Suggested: state that new-epoch snapshots count, and bound snapshots ("at most one
same-epoch snapshot per `state_min_interval_ms` unless healing"). Vector: update 200 ms after a rotation.

### M8. Message size limits are reachable by compliant senders, with no split rule

Where: protocol.md §Limits. Producer: fpm 10 × 4096 moving entities × 11 bytes = 450 KB > 262,144; nothing tells the
producer to send fewer frames per message. Relay to subscriber: 64 tiles × 2000 dots × ~23 bytes ≈ 2.9 MB on subscribe
> 1 MiB; the spec implies but never says that regions may be spread over several messages. Suggested: "A sender keeps
every message within its limit, sending fewer frames per message or spreading regions over messages; one region's
update is never split."

### M9. Public subscriber abuse bounds are absent

Where: protocol.md §Authentication (anonymous, `Origin` unchecked), §Limits, §Relay obligations.
A 16-byte Subscribe at zoom 8 × 64 tiles covers up to 1,048,576 regions; at the default floor every live region streams
aggregates (32 m: 256 bytes per frame) to that socket, an amplification bounded only by "operator settings" (SHOULD,
no numbers). No deadline for the first Subscribe, no idle or read timeout, no rule for a subscriber that stops reading
(coalescing bounds memory, not the socket), no global cap, no per-connection bandwidth budget. Any site can embed the
relay. Suggested: Subscribe within 10 s; a per-subscriber byte budget with level reduction then close (1008); close a
subscriber whose socket has not drained for 30 s; defaults for per-address and total connections.

### M10. "A stock library conforms" is not true for every library the ADR allows

Where: protocol.md §Errors (decoding paragraph), ADR 0040 §Consequences ("relay and producer use protobuf-net, or
Google.Protobuf"; "a stock library conforms"). Not run, from generated-code structure: Google.Protobuf C# switches on
the full tag (field and wire type), so a known field with the wrong wire type is kept as an unknown field, not an
error: `wrong-wire-type` would end as 4000 "no body", and a `Frame.motion` sent as a varint would be silently dropped
and the frame accepted. Also unspecified and library-dependent: uint32 fields given > 32-bit varints (truncate or
throw), groups (wire types 3/4) and wire types 6/7, field number 0, both members of a oneof present, invalid UTF-8 in
`software`. Suggested: state each outcome, add a vector per case (including wrong wire type inside `Frame`), and say
which libraries were run against them.

### M11. Delay buffer, batching and opt-outs

Where: protocol.md §Relay obligations last bullet, producer.md §Opt-outs ("within one frame interval"). With an
operator delay of D seconds (and up to 10 frames × 10 s per message on the producer leg), a user who opts out is still
published for D (and the batch span) afterwards. Also unspecified relative to the delayed stream: when stale/RegionGone
fire, what Resync's snapshot reflects, how supersession interacts with buffered old-session data. Suggested: "An opt-out
change is applied by the producer to frames not yet sent; the relay drops buffered frames of a session superseded or
ended; stale and gone are emitted when the delayed stream reaches the disconnect."

### M12. Rotation and periodic snapshots in aggregate or paused mode

Where: protocol.md §Entity indices (rotation "at least every"), §Ordering and healing (snapshot every N frames),
producer.md §Snapshots. Neither is possible in aggregate or pause. Does the obligation lapse, and does the snapshot that
leaves aggregate or pause count as the rotation (reset the timer)? Do aggregate frames count toward
`snapshot_interval_frames`? Suggested wording for each.

## Low

- **L1. Overstated renderer equivalence.** visibility.md §Relationship: "a face the renderer never draws never counts"
  is false for faces the renderer never draws for geometric reasons (back-facing triangles are culled, `OBBRenderer.cs`
  559; triangle share; region bounds). §Not shared: ADR 0038's exclusion is not "the complement of the live set":
  temporary non-physical objects are on neither, non-physical emitters on both. Reword to "a face the renderer's
  visibility rules omit never counts".
- **L2. Mip floor at the exact threshold.** The renderer tests retained mip texels, `TextureMipBuilder.Quantize` floors
  `alpha / area` (line 111) of floating weighted sums; a uniform alpha m with a_f × m = 510 on a non-power-of-two
  texture can floor to m − 1 and become invisible to the renderer while counting for the producer. Cross-check test
  will need a tolerance or the vectors a note.
- **L3. Float face colours out of range.** The renderer omits faces whose RGBA channels are outside [0, 1]
  (`UnitChannel`); visibility.md §Face colour alpha gives floor(A × 255) only for A in [0, 1]. Say "outside [0, 1] or
  NaN: the face does not count".
- **L4. ±Infinity.** protocol.md: non-finite coordinate → not reported, non-finite velocity → 0. The generator's
  `quantize` only handles NaN (line 183, 185); z = ±inf or v = ±inf raises. Add vectors.
- **L5. Handshake edge cases without rule or vector**: a second ProducerHello, data before RelayHello, Control before
  RelayHello, a second RelayHello, `control_seq` gaps, the producer's reaction to malformed relay messages, no deadline
  for the relay's hello.
- **L6. "Every index is new" at rotation**: may a freshly drawn index equal an old-epoch index (1.5% per entity with
  1000 live)? Say "freshly drawn; it may coincide", so no checker rejects it.
- **L7. Linking claims**: producer.md "nothing links the two" for region crossings is true only of the wire fields;
  time and mirrored position link them, as the rotation text already admits. `t_ms` (ms since session start) and
  `RegionUpdate.session` tell the public each region's uptime and restart count; consider rebasing `t_ms` per subscriber
  stream.
- **L8. No subscriber capability negotiation.** `Subscribe` has `minor_version` but no `features`; the relay can never
  enable a feature on the subscriber leg. Add field 8 `features` now.
- **L9. Subscribe/Resync edges**: `tile_x_min > tile_x_max`, Resync for a region outside the subscription or not live,
  tile count formula not written out (the vector implies ((max − min) / 2^(Z−1) + 1)²).
- **L10. Auth wording**: "compares the SHA-256 of the presented value with each configured key" should say "with the
  SHA-256 of each configured key", hashing the header's UTF-8 bytes; check order of 400/403/503; nil UUID (the tile
  server rejects `Guid.Empty`).
- **L11. Aggregate cell size freedom**: may the producer choose 16 m when the control says 32 (finer is more data)?
  Add to the MUST NOT list.
- **L12. Level 4 steps**: hysteresis "one step at a time": is each kinds drop (15 → 7 → 5 → 1) a step?

## Nit

- **N1.** README §Conformance vectors: aggregates are written as an object keyed by kind name, not "lists of counts per
  kind"; `motion_hex` / `aggregate_hex` (raw bytes for malformed blobs) are undocumented.
- **N2.** `session_nonce` 9962459161288902424 exceeds 2^53; a JavaScript harness reading the JSON loses it. Note it or
  write u64 values as strings.
- **N3.** producer.md §Halcyon evidence: `SceneObjectPart.ParticleSystem` is at line 899, not 898, at `75209d4`.
- **N4.** Velocity rounding is half-up, so ±0.125 m/s decode as +0.25 and 0. Say it is intended.
- **N5.** `interp-colour-uses-max-alpha`: the summary colour is the start RGB even when the start alpha is below
  threshold (the visible colour is near the end colour). Fidelity only; note it.

## What each implementer would still have to guess

- **Producer**: how to renumber after dropping a message (H1); whether a crowded region may open with aggregates (H4);
  layout-switch rules (H2); what an opt-out lookup failure means (H8); how long to keep an old control (H3); how to stay
  under 256 KiB at fpm 10 (M8); whether snapshots count for the rate limit (M7); rotation in aggregate mode (M12).
- **Relay**: subscriber epochs (B1); layout and level derivation for floors and tile caps (H2, M6); coalescing across
  epoch/mode changes and op choice (M5); kind-filter translation (M4); control enforcement windows (H3); snapshot
  "mismatch" (H1); region-to-key binding (H7); subscriber bounds (M9); message splitting (M8); hidden vs removed (M1);
  the state model the vectors expect (H9).
- **Subscriber**: epoch on join, after aggregates, after session change and after Resync (B1); Resync vs close on
  violations (M5); extrapolation (M2); how to draw opacity (H5); aggregate counts under a kinds filter (M4).
