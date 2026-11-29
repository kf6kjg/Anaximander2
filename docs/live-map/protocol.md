# Live map wire protocol, version 1.0

Status: Proposed with [ADR 0040](../adr/0040-live-map-wire-protocol.md). Not yet
implemented by any relay, producer or subscriber; the
[conformance vectors](README.md#conformance-vectors) are the only executable
form today.

This document is normative for all three parties. [producer.md](producer.md)
adds what the simulator must decide before anything reaches the wire, and
[visibility.md](visibility.md) the shared visibility definition. The schema is
[live-map.proto](live-map.proto). MUST, SHOULD and MAY are used as in RFC 2119.

## Parties

- **Producer**: a module inside the simulator, one connection per region.
  It samples the region, applies opt-outs and visibility, and sends frames.
- **Relay**: receives many producers and fans out to subscribers. It validates
  everything, holds each region's current state, reduces quality under load and
  tells producers what to send.
- **Subscriber**: a public web page that shows the dots over the tile map.

Excluded data never leaves the producer. The relay and subscribers cannot leak
what they never receive, so every privacy rule is a producer MUST.

## Transport

- WebSocket (RFC 6455), binary messages only. Each WebSocket message holds
  exactly one protobuf message of the type its direction uses:
  `ProducerMessage`, `RelayMessage`, `SubscriberMessage` or `RelayToSubscriber`.
  A text message is a protocol error (close 1003).
- Subprotocol `anax-live.v1`, offered by the client in
  `Sec-WebSocket-Protocol` and echoed by the relay. A client that does not
  offer it gets HTTP 400 and no upgrade.
- Endpoints, relative to the relay's configured base URI:
  `live/v1/producer/{regionUuid}` (canonical hyphenated UUID, case-insensitive)
  and `live/v1/subscriber`.
- **No compression.** Endpoints MUST NOT offer or accept `permessage-deflate`
  or any other extension. A frame with RSV1, RSV2 or RSV3 set is a protocol
  error (close 1002). There is therefore no decompression bound to get wrong;
  the payload is already compact (see [Volume](#volume)).
- TLS: producers SHOULD use `wss://` whenever the path between simulator and
  relay is not a private network, because the API key travels in the upgrade
  request. Subscribers use whatever scheme the public site uses. The relay's TLS
  and reverse-proxy configuration is the relay's own (as for the tile server's
  `UseSSL` and `AdvertisedBaseUri`).
- Either side MAY send WebSocket pings; the other MUST answer. Pings do not count
  as protocol messages for liveness or rate limits.

## Authentication and access

**Producers** use the same API-key model as the tile server's
`POST /updateregion/{uuid}`:

- The upgrade request carries exactly one `Authorization` header whose value is
  the raw key, with no `Bearer` or other prefix.
- The relay is configured with one or more nonblank keys. It compares the
  SHA-256 of the presented value with each configured key in fixed time.
- Missing, blank, repeated or incorrect keys get HTTP 403 with a generic body and
  no upgrade. Keys are never logged, echoed or included in errors.
- A valid key may publish any region, as with `/updateregion`. A relay MAY limit
  publication to regions it knows (configured or read from the grid). An unknown
  region then gets HTTP 403 before the upgrade.

**Subscribers** are public and anonymous. No key, cookie or identity is asked
for, and `Origin` is not checked. The relay bounds them by connection and rate
limits ([Limits](#limits)).

## Sessions and handshake

A session is one producer connection.

1. The producer opens the connection and sends `ProducerMessage.hello` within
   5 s (otherwise close 4003).
2. The relay validates it and answers `RelayMessage.hello`, which carries the
   initial `Control`. The producer MUST NOT send `data` before it has received
   the relay's hello.
3. The producer then sends `data` messages until the connection ends.

Hello rules: `region_size_m` MUST be 256; `session_nonce` MUST be nonzero and
SHOULD be 64 random bits from a cryptographic generator, new for each
connection; `software`, when present, is at most 64 bytes of valid UTF-8;
`grid_x` and `grid_y` are the region's grid coordinates in region units (metres
east and north divided by 256), the same values the tile server writes to
`by_uuid/<uuid>`.

- A second session for the same region UUID **supersedes** the first: once the
  new hello is accepted, the relay closes the old connection with 4001.
- A session claiming grid coordinates that another region UUID currently holds
  is closed with 4005. The earlier session keeps them.
- The relay never forwards the region UUID or the nonce to subscribers.

A subscriber connection begins with `RelayToSubscriber.welcome`, alone in the
first message. The subscriber may send `Subscribe` immediately after opening; a
connection without a valid subscription receives nothing else. Each `Subscribe`
replaces the previous one.

## Versioning and capabilities

- The **major** version (1) is in the endpoint path and the subprotocol. A
  breaking change gets a new major, a new path and a new subprotocol; a relay MAY
  serve several majors side by side.
- The **minor** version is in `ProducerHello`, `RelayHello`, `Subscribe` and
  `SubscriberWelcome`. Minor versions only add: new fields, new optional
  messages, new enumeration values behind a feature bit. Every receiver skips
  unknown fields. Senders never rely on the other side knowing a newer minor.
- `features` is a capability bit mask. 1.0 defines no bits. The relay answers
  with the subset of the producer's bits it accepts; a feature is in use only
  when both sides have it. Unknown bits are ignored. Anything that changes the
  meaning of existing data (a new motion layout, a new frame kind) needs a
  feature bit; a value that needs one but was not negotiated is a protocol error.

## Coordinates

Region-local metres, origin at the region's south-west corner at height 0: x
east, y north, z up, the simulator's own frame. Only positions with
0 ≤ x < 256 and 0 ≤ y < 256 belong to the region. An entity outside that square,
or with a non-finite coordinate, is not reported by this region.

### Motion records

`Frame.motion` is a concatenation of fixed-width little-endian records. Its
length MUST be a multiple of the record size. The layout is the message's
`Params.layout`.

| Layout | Size | Fields (in order) |
| --- | --- | --- |
| 1 full | 11 bytes | index u16, x u16, y u16, z u16, vx i8, vy i8, vz i8 |
| 2 coarse | 7 bytes | index u16, x u8, y u8, z u8, vx i8, vy i8 |

Quantization takes the producer's float position and velocity, widened to
double, and uses floor so that a decoded position always lies in the same 4 m
parcel cell (and the same 1 m cell) as the true one:

| Field | Layout 1 | Layout 2 | Decoded value |
| --- | --- | --- | --- |
| x, y | floor(x × 256), 0 to 65535 (1/256 m, about 3.9 mm) | floor(x), 0 to 255 | L1 (q + 0.5) / 256; L2 q + 0.5 |
| z | clamp(floor(z × 16), 0, 65535) (1/16 m, up to 4095.94 m) | clamp(floor(z / 16), 0, 255) | L1 (q + 0.5) / 16; L2 q × 16 + 8 |
| velocity | clamp(floor(v × 4 + 0.5), -128, 127) (0.25 m/s) | clamp(floor(v + 0.5), -128, 127) (1 m/s), no vz | L1 q / 4; L2 q m/s |

Altitude is carried for display only (for example, to draw a skybox dot
differently); below 0 it clamps to 0 and from 4096 m it clamps to the top value.
A non-finite velocity component is sent as 0. Velocity is the entity's own
velocity in m/s, 0 when unknown.

### Regions for subscribers

Subscribers never see region UUIDs. A region is named by its grid coordinates
(`grid_x`, `grid_y`), which a subscriber maps to tiles exactly as
[ADR 0005](../adr/0005-coordinate-tiles-and-zoom-hierarchy.md) does: at zoom Z
a tile spans 2^(Z-1) regions per axis and is named by its lowest grid
coordinates, which are multiples of 2^(Z-1); grid y points north, image y
points down. A region's local (x, y) lands at fraction (x / 256, 1 - y / 256)
of its base tile, measured from the tile's top-left corner. Grid coordinates
identify a place, not a person; a region that moves is a region that went away
and another that appeared.

## Entity indices and epochs

- An entity is identified only by its **index**, 1 to 65535, local to one
  session. Index 0 is invalid.
- The producer picks a new index for every `added` (in a snapshot or a delta)
  uniformly at random from the indices not currently live, SHOULD use a
  cryptographic generator, and MUST NOT derive it from any simulator identifier
  (UUID, local ID, agent ID, link number, arrival order).
- An index's life ends with `hidden` or `removed`. When the same thing becomes
  visible again it gets a new random index; nothing on the wire links the two.
  A freed index may be reused in any later frame.
- The **epoch** (1, 2, ...) counts index assignments within the session. A
  snapshot either keeps the epoch (a healing snapshot: same entities, same
  indices) or increments it by exactly one (a new assignment: every index is new
  and random). The epoch increments at a rotation, and whenever dots resume after
  aggregate or paused mode.
- **Rotation**: at least every `Control.rotation_interval_s` the producer sends
  a snapshot with the next epoch, giving every entity a new random index at
  the same instant. A rotation changes all indices at once, so no single
  entity's change stands out. Trackers that watch continuously can still join
  dots across a rotation by position; rotation defeats linking across gaps, not
  continuous observation (see [producer.md](producer.md#identity)).
- Records and states within a frame are in strictly ascending index order.
  Since indices are random, the order carries no information.

## Time and sequence numbers

- `RegionData.message_seq`: 1, 2, 3, ... per session, no gaps.
- `Frame.frame_seq`: 1, 2, 3, ... per stream, no gaps. On the producer leg the
  stream is the session. On the subscriber leg it is one region on one
  subscriber connection: the relay numbers frames as it sends them to that
  subscriber, starting at 1 when the region enters the subscription and again
  whenever `RegionUpdate.session` changes, and that first frame is a snapshot
  or an aggregate frame. A subscriber that has discarded a region (after a gap
  or a `Resync`) accepts the next snapshot or aggregate frame for it whatever its
  `frame_seq`, and continues from there.
- `Frame.t_ms`: the sample time in milliseconds since the session started (the
  producer's monotonic clock), strictly increasing from frame to frame. It is
  what subscribers interpolate with. `ProducerHello.start_unix_ms` is the wall
  clock at t_ms 0, for the relay's own use (delay and logging); relays do not
  forward it.

## Messages and frames

A frame is one sample of the region. A message carries 0 to
`frames_per_message` frames, so frames and messages are separate knobs: five
frames per message at 5 fps is one message per second with no loss of frame
rate. A message with no frames is a heartbeat. The producer sends a message at
least every 5 s, a heartbeat when no frames are due (paused, long frame
intervals, or a long batch); a heartbeat never splits a batch's frames.

`RegionData.effective` is required and states the parameters this message's
frames were produced with. `RegionData.control_seq` is the latest control the
producer has applied (0 before any; normally the RelayHello's control_seq).

### Frame kinds

| kind | Name | Content |
| --- | --- | --- |
| 0 | delta | Changes since the previous frame of the stream: states, then motion records for entities whose quantized record changed |
| 1 | snapshot | The complete live set: an `added` state and a motion record for every live entity, nothing else |
| 2 | aggregate | Counts per cell (`aggregate` bytes) and nothing else; no entity is live |

An entity at rest is not repeated in deltas. Subscribers keep its last record.

### Entity states

| op | Name | Meaning | Fields |
| --- | --- | --- | --- |
| 1 | added | A new live entity | kind, size_class, color, particles; complete |
| 2 | updated | Kind, size class, colour or particles changed | complete current state, never a partial update |
| 3 | hidden | It stopped being visible, or an opt-out now covers it | index only |
| 4 | removed | It was derezzed, left the region, or the simulator is dropping it | index only |

- kind: 1 avatar, 2 physical object, 3 vehicle, 4 particle emitter, as
  [producer.md](producer.md#entities) defines them.
- size_class: 0 to 7 by the largest extent (< 0.5 m, < 1, < 2, < 4, < 8, < 16,
  < 32, otherwise).
- color: 0 for none, otherwise 0x01RRGGBB (bit 24 set, bits 25-31 clear).
- particles (`ParticleSummary`): count 1 to 65535, color 0x01RRGGBB, alpha 2 to
  255, size_cm 1 to 400.
- **Avatars carry no appearance**: kind 1 has size_class 0, color 0 and no
  particles.
- An emitter MUST have particles; physical objects and vehicles MAY.
- `updated` may change the kind among 2, 3 and 4, never to or from 1.
- Subscribers display hidden and removed the same way: the dot goes away. The
  distinction is for relays' and producers' bookkeeping, not a reason code.

### Processing a frame

Receivers (the relay on the producer leg, subscribers on theirs) apply a frame
in this order and reject anything that breaks a rule:

1. `frame_seq` is the previous plus one; `t_ms` is greater than the previous.
2. **Snapshot**: the epoch equals the current one (only while dots are live) or
   the current one plus one (always allowed, and required for the first
   snapshot of a session, after aggregate frames and after pause). Every state
   is `added`; the set of state indices equals the set of motion indices. The
   snapshot replaces the whole live set.
3. **Delta**: allowed only while dots are live, with the current epoch. States
   apply in order: `added` needs an index that is not live; `updated`,
   `hidden` and `removed` need a live one. At most one state per index per frame
   (strict ascending order guarantees it). Producer leg only: an `updated` comes
   at least `Control.state_min_interval_ms` (by `t_ms`) after that index's
   previous `added` or `updated` in a delta; a snapshot with the same epoch
   neither counts nor resets that interval.
4. **Aggregate**: allowed only while `aggregate_cell_m` is nonzero; no states,
   no motion; the epoch equals the current one (1 if none yet). It empties the
   live set.
5. Then motion: every record's index is live after step 2 or 3. An index made
   `hidden` or `removed` in this frame is no longer live, so a record for it is
   an error. Every index `added` in a delta has a record in the same frame.
6. At the end of the frame every live entity's kind is in `Params.kinds`, and
   (producer leg) the live count is at most `Control.max_entities`.

The first frame of a session is a snapshot or, when the initial control asks for
aggregates, an aggregate frame.

### Mode changes

The mode (dots, aggregate, paused) and the kinds are per message. A message whose
mode or kinds differ from the previous message's MUST carry at least one frame,
unless it enters pause, so the change and its consequences land in that
message's first frame:

- Fewer kinds: the first frame removes every live entity of a dropped kind
  (or is a snapshot without them).
- Into aggregate: the first frame is an aggregate frame.
- Out of aggregate or pause: the first frame is a snapshot with the next epoch.
- Into pause: the message has no frames; the live set is empty from then on.
  While paused the producer sends only heartbeats, at least every 5 s.

### Aggregate cells

With `aggregate_cell_m` c (16, 32 or 64) the region is an n × n grid, n = 256 / c.
`Frame.aggregate` is exactly 4 × n × n bytes: four blocks in kind order
(avatar, physical, vehicle, emitter), each n × n counts, row-major from the
south-west cell: cell (i, j) covers i·c ≤ x < (i + 1)·c and
j·c ≤ y < (j + 1)·c and is byte j·n + i of its block. Each count saturates at
255 (meaning 255 or more). Kinds not in `Params.kinds` count 0. Opted-out and
invisible entities are never counted ([producer.md](producer.md#opt-outs)).

## Ordering and healing

- Both legs are single, ordered WebSocket streams. Nothing on them is reordered
  or duplicated; a gap, repeat or regression in `message_seq`, `frame_seq` or
  `t_ms` on the producer leg is a protocol error, not loss.
- **Hide and remove win over motion.** State ops apply before motion within a
  frame, the hiding frame carries no record for the entity, and no later frame
  does until a new `added` (with a new index). There are therefore no in-flight
  positions after a hide anywhere downstream: the relay forwards in order,
  including through its delay buffer, and builds every subscriber frame from
  state that already includes the hide.
- Subscribers stop drawing a hidden or removed entity at once. They MUST NOT
  interpolate or extrapolate it past the frame that ended it.
- **Loss only happens at the relay**, when it chooses to drop data for a slow
  subscriber or to reduce a region for it. It then heals that subscriber
  itself: its next frame for that region is either a delta relative to the last
  frame that subscriber actually received (coalesced: the latest state of each
  changed entity, an entity added and then ended in between omitted entirely,
  the latest motion record of each moved entity), or a snapshot from the relay's
  current state. A coalesced delta that would need two ops for one index (an
  index ended and reused in between) is replaced by a snapshot.
- Subscribers that still see a gap in `frame_seq`, or a delta without a base,
  discard the region's entities and send `Resync` for it; the relay answers with
  a snapshot.
- **Producer reconnect**: a new session starts from nothing; its first frame is
  a complete snapshot (or aggregate). The relay replaces the region's state,
  increments the region's `RegionUpdate.session` for subscribers and sends them
  a snapshot. Subscribers drop all interpolation history when `session` or the
  epoch changes.
- **Periodic snapshots**: producers send a snapshot at least every
  `Control.snapshot_interval_frames` frames, as a check on the relay's state;
  relays MAY compare it with their own and close the session (4000) on a
  mismatch.

## Control channel and quality ladder

`Control` carries the **richest** parameters the producer may use, plus the
snapshot interval, the per-entity state limit, the region's dot cap and the
rotation interval. The relay sends a new `Control` whenever it changes its mind,
with a strictly increasing `control_seq`. The producer applies it at its next
message boundary and within 1 s, and echoes the seq in `RegionData.control_seq`.

The producer MAY always send less than the control allows, to protect the
simulator ([producer.md](producer.md#frame-budget)): a longer frame interval,
more frames per message (up to 10), the coarse layout, fewer kinds, aggregate
mode, pause. It MUST NOT send more: a shorter interval, kinds the control does not
allow, the full layout when the control says coarse, dots when the control says
aggregate, or frames when it says paused. A relay MAY close a producer that does
(4000).

### Levels

The level is a function of the parameters, so it can never disagree with them:

| Level | Holds when (first match from the top) | What viewers notice |
| --- | --- | --- |
| 6 | paused | "Live data paused" |
| 5 | aggregate_cell_m ≠ 0 | A density view |
| 4 | kinds ≠ 15 | Fewer kinds of dot |
| 3 | frame_interval_ms > 200 | Choppier motion, smoothed by interpolation |
| 2 | layout = 2 | Nothing at map zoom |
| 1 | frames_per_message > 1 | A slightly longer delay |
| 0 | otherwise (200 ms, one frame per message, full layout, all kinds) | Nothing |

Kinds are dropped in this order: emitters, then physical objects, then
vehicles, avatars last (kinds 15, 7, 5, 1). An opt-out is not a quality
reduction and does not change `kinds`.

Default relay parameters per level (relay policy, to be set by measurement):

| Level | frame_interval_ms | frames_per_message | layout | kinds | aggregate_cell_m |
| --- | --- | --- | --- | --- | --- |
| 0 | 200 | 1 | 1 | 15 | 0 |
| 1 | 200 | 5 | 1 | 15 | 0 |
| 2 | 200 | 5 | 2 | 15 | 0 |
| 3 | 1000 | 1 | 2 | 15 | 0 |
| 4 | 1000 | 1 | 2 | 7, then 5, then 1 | 0 |
| 5 | 2000 | 1 | 2 | 15 | 32 |
| 6 | any | any | any | any | any, paused |

The other `Control` defaults: snapshot_interval_frames 25, state_min_interval_ms
1000, max_entities 1000, rotation_interval_s 900.

The relay moves a region toward worse levels quickly and back slowly
(hysteresis), one step at a time, so it does not flap. Thresholds are measured,
not designed; until they are, a relay SHOULD step down as soon as a budget is
exceeded and step up at most one level per 30 s after it has been clear for
30 s.

### Zoom ceiling

A subscriber's zoom sets its best level, independent of load, because dots
are sub-pixel when zoomed far out. Default floor (relay policy): zoom 1 and 2,
level 0; zoom 3 and 4, level 3; zoom 5 to 8, level 5 (aggregate). The relay
derives the reduced stream for that subscriber from its full region state, so a
region's producer only needs the richest level any of its subscribers can use.
`RegionUpdate.params` and `level` describe what that subscriber actually
receives, the larger of the producer's level and the subscriber's floor and
caps; the subscriber shows it.

`Subscribe.kinds` is the subscriber's own filter, not a quality reduction. The
relay omits entities of kinds the subscriber did not ask for, but
`params.kinds` and `level` do not reflect that filter. A subscriber checks its
live set against `params.kinds` intersected with its own `kinds`.

### Dot caps

- Per region: `Control.max_entities`. A producer with more candidate entities
  than the cap switches itself to aggregate mode (level 5) and returns to dots
  only when the count has been at most 90% of the cap for 10 s.
- Per tile: the relay caps the dots it sends one subscriber for one tile of the
  subscription (default 2000) and sends that tile's regions as aggregates (level
  5) beyond it, computing the cells from positions. Both caps bound spam and
  bandwidth.

## Relay obligations

- Validate every producer message: decode, limits, then the session model in
  [Processing a frame](#processing-a-frame), [Mode changes](#mode-changes) and
  the control rules. Any violation closes the session; the relay keeps no
  partial state from the failing message.
- Keep, per region, only the current live set (last state and last motion
  record of each entity, or the last aggregate) and what its configured delay
  and snapshots need. No history. Any retained track is a separate decision
  with its own retention policy.
- Never add identity. The relay forwards indices, epochs and states as the
  producer sent them and invents no IDs of its own.
- Drop stale data rather than queue it: for a slow subscriber, replace what is
  waiting with a coalesced delta or snapshot ([Ordering and healing](#ordering-and-healing)),
  never by silently skipping states.
- Liveness: a producer silent for 15 s is closed (4003). When a producer
  connection ends without a clean close, the region is **stale** for a grace
  period (default 10 s): subscribers get `status` 1 with no frames, then
  `RegionGone` reason 1 if no new session arrives. A clean close (1000 or 1001)
  ends the region at once.
- An operator delay buffers whole messages in order; everything above applies to
  the delayed stream.

## Subscriber obligations

- Apply `gone` entries before `regions` entries. Each region appears at most once
  in each list per message.
- For each region keep the live set and process frames as in
  [Processing a frame](#processing-a-frame) (without the max_entities check).
  The relay's `RegionUpdate.level` MUST equal the level of its `params`; a
  mismatch is a protocol error.
- Interpolate between records using `t_ms`; extrapolate with velocity for at
  most two frame intervals beyond the last record, then hold the position.
- `status` 1 (stale): stop extrapolating and show the region as stale.
- Level 6: show "live data paused" and draw no entities. Level 5: draw the
  cells, no dots.

## Limits

Receivers enforce these before or during decoding. Exceeding one closes the
connection with the listed code.

| Item | Limit | Close |
| --- | --- | --- |
| Producer message (WebSocket message, all fragments) | 262,144 bytes | 1009 |
| Relay to producer message | 4,096 bytes | 1009 |
| Subscriber message | 1,024 bytes | 1009 |
| Relay to subscriber message | 1,048,576 bytes | 1009 |
| States per frame, motion records per frame, live entities per session | 4,096 each | 1008 |
| Frames per message | `frames_per_message`, itself 1 to 10 | 4000 |
| `software` | 64 bytes UTF-8 | 4000 |
| Producer messages per second | 20 sustained, bursts of 40 | 4004 |
| Producer silence | 15 s | 4003 |
| Hello deadline | 5 s after open | 4003 |
| Subscription | max_tiles tiles (default 64); zoom 1 to 8; aligned tile coordinates | 1008 / 4000 |
| Subscriber messages | 4 Subscribe per second, 1 Resync per region per second | 4004 |

Parameter ranges (outside them is 4000): frame_interval_ms 100 to 10000;
frames_per_message 1 to 10; layout 1 or 2; kinds 1 to 15 (0 only when paused);
aggregate_cell_m 0, 16, 32 or 64; snapshot_interval_frames 1 to 600;
state_min_interval_ms 250 to 10000; max_entities 1 to 4096;
rotation_interval_s 60 to 3600. A producer receiving a control outside these
ranges closes the connection (4000) and reconnects later.

A relay SHOULD also cap producer connections per key and per address, and
subscriber connections per address; those numbers are operator settings.

## Errors and close codes

| Code | Meaning |
| --- | --- |
| HTTP 400 | Malformed region UUID or missing subprotocol |
| HTTP 403 | Missing or wrong key, or region not allowed |
| HTTP 503 | Relay not ready or shutting down |
| 1000 / 1001 | Normal close / going away (shutdown) |
| 1002 | WebSocket protocol error (including RSV bits) |
| 1003 | Text message |
| 1007 | Payload is not a valid protobuf message of the expected type |
| 1008 | A count limit or the subscription size |
| 1009 | Message too big |
| 4000 | Protocol violation: any semantic rule in this document |
| 4001 | Superseded by a newer session for the same region |
| 4003 | Timeout (hello deadline or silence) |
| 4004 | Rate limit |
| 4005 | Grid coordinates held by another region |

Decoding follows protobuf: unknown fields of wire types 0, 1, 2 and 5 are
skipped; a repeated scalar field keeps its last value and a repeated embedded
message is merged (senders MUST NOT do either); overlong varints up to 10 bytes
are accepted. A truncated field, a length past the end, a varint over 10 bytes
or a known field with the wrong wire type is 1007. Producers SHOULD send the
canonical encoding: fields in ascending number, proto3 defaults omitted,
minimal varints. The vectors use it, and protobuf-net 3.4.40 produces it.

On any close the producer reconnects with backoff (1 s, doubling to 60 s, with
random jitter), except after 4001, when it does not reconnect for that region.
A subscriber reconnects with similar backoff and subscribes again; the relay
starts it with snapshots.

## Volume

Full layout: 11 bytes per moving entity per frame, plus about 16 bytes per frame
and 20 per message. 100 moving entities at 5 fps is about 5.7 KB/s per region
before WebSocket framing; 1,000 such regions about 5.7 MB/s into the relay. An
estimate to measure, not a limit.

## Conformance

[vectors/](vectors/) holds valid and invalid vectors for all of the above;
[README.md](README.md#conformance-vectors) describes the files. A codec
conforms when it decodes every accepted vector to the listed message,
re-encodes canonical vectors byte for byte, and rejects every rejected vector
with the listed error class. A relay or subscriber state machine conforms when
it reproduces every session's per-step result and state.
