# Live map wire protocol, version 1.1

Status: Accepted with [ADR 0040](../adr/0040-live-map-wire-protocol.md),
revised after the first review and extended by [ADR 0088](../adr/0088-live-map-orientation-and-the-producer-appearance-snapshot.md)
(orientation, the sprite feature and the producer appearance snapshot).
**Version 1.1 is the version the simulator side implements against**; no producer
of 1.0 is deployed, so there is no compatibility path to it (see
[Versioning and capabilities](#versioning-and-capabilities)). The relay side is implemented by `Source/LiveMap.Relay`
([ADR 0045](../adr/0045-live-map-relay.md)), with the readings listed in
[relay-gaps.md](relay-gaps.md) where this text is open. The
[2D map demos](../map-demo.md) implement a shared browser subscriber. The
[conformance vectors](README.md#conformance-vectors)
remain the normative executable form. Values marked **provisional** are defaults to be
set by measurement or owner decision; everything else is normative.

This document is normative for all three parties. [producer.md](producer.md)
adds what the simulator must decide before anything reaches the wire, and
[visibility.md](visibility.md) the shared visibility definition. The schema is
[live-map.proto](live-map.proto). MUST, SHOULD and MAY are used as in RFC 2119.

## Parties

- **Producer**: a module inside the simulator, one connection per region.
  It samples the region, applies opt-outs and visibility, and sends frames.
- **Relay**: receives many producers and fans out to subscribers. It validates
  everything, holds each region's current state, reduces quality under load and
  tells producers what to send. It owns the numbering of every subscriber
  stream.
- **Subscriber**: a public web page that shows the dots over the tile map.

Excluded data never leaves the producer. The relay and subscribers cannot leak
what they never receive, so every privacy rule is a producer MUST.

## Transport

- WebSocket (RFC 6455), binary messages only. Each WebSocket message holds
  exactly one protobuf message of the type its direction uses:
  `ProducerMessage`, `RelayMessage`, `SubscriberMessage` or `RelayToSubscriber`.
  A text message is a protocol error (close 1003).
- Subprotocol `anax-live.v1`, offered by the client in
  `Sec-WebSocket-Protocol` and echoed by the relay.
- Endpoints, relative to the relay's configured base URI:
  `live/v1/producer/{regionUuid}` (canonical hyphenated UUID, case-insensitive,
  not the nil UUID) and `live/v1/subscriber`.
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

### Upgrade checks, in order

| Check | Failure |
| --- | --- |
| Relay ready and not shutting down | HTTP 503 |
| Producer only: exactly one nonblank `Authorization` header with a valid key | HTTP 403 |
| Path: known endpoint; producer UUID well-formed and not nil | HTTP 400 (404 for an unknown path) |
| Subprotocol `anax-live.v1` offered | HTTP 400 |
| Producer only: region allowed (when the relay restricts regions) | HTTP 403 |
| Producer only: region not held by a live session ([Sessions](#sessions-and-handshake)) | HTTP 409 |
| Connection and attempt limits ([Limits](#limits)) | HTTP 429 with `Retry-After` |

## Authentication and access

**Producers** use the same API-key model as the tile server's
`POST /updateregion/{uuid}`:

- The upgrade request carries exactly one `Authorization` header whose value is
  the raw key, with no `Bearer` or other prefix.
- The relay is configured with one or more nonblank keys and stores their
  SHA-256 digests. It hashes the UTF-8 bytes of the presented value with
  SHA-256 and compares the digest with each stored digest in fixed time.
- Missing, blank, repeated or incorrect keys get HTTP 403 with a generic body and
  no upgrade. Keys are never logged, echoed or included in errors. Rejections
  are rate-limited per address ([Limits](#limits)): only failed attempts count, and a
  valid key is never refused by that limit, so nobody sharing an address with a
  producer (a proxy, a NAT) can lock it out (**R2-3**).
- A valid key may publish any region, as with `/updateregion`. A relay MAY
  restrict publication to regions it knows (configured or read from the grid),
  and MAY bind each region UUID to the key that first published it; an unknown
  or mismatched region then gets HTTP 403.

Keys are grid infrastructure credentials, given to the grid's own simulators.
A key holder publishing false data for a region, or taking over a region whose
producer has died, is outside this protocol's threat model, as it is for
`/updateregion`; the takeover rules below only keep a key holder from silencing a
*live* producer. Revoking a key is an operator action.

**Subscribers** are public and anonymous. No key, cookie or identity is asked
for, and `Origin` is not checked. The relay bounds them with the limits in
[Limits](#limits).

## Sessions and handshake

A session is one producer connection.

1. The producer opens the connection and sends `ProducerMessage.hello` within
   5 s (otherwise the relay closes 4003).
2. The relay validates it and answers `RelayMessage.hello`, which carries the
   initial `Control`, within 5 s (otherwise the producer closes 4003 and
   reconnects).
3. The producer then sends `data` messages until the connection ends.

Hello rules: `region_size_m` MUST be 256; `session_nonce` MUST be nonzero and
SHOULD be 64 random bits from a cryptographic generator, new for each
connection; `software`, when present, is at most 64 bytes on the wire and is
untrusted text for logs only (invalid UTF-8 is accepted; the length is that of the
field's bytes as received, so a library that replaces invalid UTF-8 while decoding must
read the field as bytes, B-07); `grid_x` and `grid_y`
are the region's grid coordinates in region units (metres east and north
divided by 256), the same values the tile server writes to `by_uuid/<uuid>`.

Handshake violations close with 4000: a second `ProducerHello`, `data` before
the relay's hello, and on the producer side a `Control` before the relay's
hello, a second `RelayHello`, or a relay message outside its ranges.

**Takeover.** A region is held by at most one session.

- A new connection for a region whose session is live (a message within the
  last 15 s) is refused with HTTP 409 before the upgrade.
- If the holding session has been silent for at least 15 s, or has closed, the
  new connection proceeds. Once its hello is accepted, the relay closes the old
  connection (if still open) with 4001 and drops that session's buffered data.
- A refused or superseded producer retries with the normal backoff
  ([Errors](#errors-and-close-codes)); it never stops permanently. If two live
  simulators really run the same region, whichever holds the session keeps it
  and the other keeps retrying; the relay SHOULD log the conflict (without keys).
- A hello claiming grid coordinates that another region UUID currently holds is
  closed with 4005; the producer retries with backoff. The earlier session keeps
  them.
- The relay never forwards the region UUID, the nonce or `start_unix_ms` to
  subscribers.

A subscriber connection begins with `RelayToSubscriber.welcome`, alone in the
first message. The subscriber sends `Subscribe` within 10 s of opening
(otherwise close 4003); each `Subscribe` replaces the previous one.

## Versioning and capabilities

- The **major** version (1) is in the endpoint path and the subprotocol. A
  breaking change gets a new major, a new path and a new subprotocol; a relay MAY
  serve several majors side by side.
- The **minor** version is in `ProducerHello`, `RelayHello`, `Subscribe` and
  `SubscriberWelcome`. Minor versions only add: new fields, new optional
  messages, new enumeration values behind a feature bit. Every receiver skips
  unknown fields. Senders never rely on the other side knowing a newer minor.
- `features` is a capability bit mask, in `ProducerHello`, `RelayHello`,
  `Subscribe` and `SubscriberWelcome`. 1.1 defines bit 1 (value 1), the
  [sprite feature](#sprite-feature-bit-1). The relay answers
  with the subset of the client's bits it accepts; a feature is in use only when
  both sides have it. Unknown bits are ignored. Anything that changes the
  meaning of existing data (a new motion layout, a new frame kind) needs a
  feature bit; a value that needs one but was not negotiated is a protocol error.

### Version history

| Version | Change |
| --- | --- |
| 1.0 | The first version: motion layouts 1 and 2, three frame kinds, the control channel and the quality ladder. It defined no feature bit. |
| 1.1 | **Minor.** Defines feature bit 1 (sprites): the `EntityState` appearance fields (`sprite_reference`, `linkset`, `revision`, `footprint_width_cm`, `footprint_height_cm`) and the new `Frame.orientation` blob (field 8), with the rules in [Orientation records](#orientation-records) and [Sprite feature](#sprite-feature-bit-1). Field 9 (`root_yaw`, which only demonstration builds ever sent) is `reserved` and never reused. |

Why 1.1 is a minor version ([ADR 0040](../adr/0040-live-map-wire-protocol.md)
rules): everything new is a new field or new bytes behind a feature bit, no
existing field changes meaning, and a peer that negotiates no feature sees exactly
the 1.0 bytes. The sprite fields existed before only as a negotiated
demonstration extension that 1.0 neither defined nor sent, which is why the
yaw-only form could be replaced by orientation with no compatibility path.
Hellos carry `minor_version` 1; a receiver MUST still accept 0 (an
earlier-minor peer) and any larger value (a later minor), skipping what it does
not know.

## Coordinates

Region-local metres, origin at the region's south-west corner at height 0: x
east, y north, z up, the simulator's own frame. Only positions with
0 ≤ x < 256 and 0 ≤ y < 256 belong to the region. An entity outside that square,
or with a non-finite (NaN or infinite) coordinate, is not reported by this
region.

### Motion records

`Frame.motion` is a concatenation of fixed-width little-endian records. Its
length MUST be a multiple of the record size. The layout is the message's
`Params.layout`, and is constant within an epoch.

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

- **Avatar altitude is banded.** For kind 1 the producer first replaces z by
  the centre of its 4 m band, floor(z / 4) × 4 + 2, then quantizes as above. A
  body-centre altitude at 1/16 m would give an avatar's height and posture
  (sitting or standing), which identify people across rotations; a 4 m band
  keeps floors and skyboxes apart and hides both. Two avatars on one floor
  usually share a band, but one standing near a band edge can still land in the
  next: a 1-bit residue, accepted. (**Provisional** band width.)
- Altitude is for display only (for example, to draw a skybox dot differently);
  below 0 it clamps to 0 and from 4096 m it clamps to the top value.
- A non-finite velocity component is sent as 0. Velocity is the entity's own
  velocity in m/s, 0 when unknown. Rounding is half up on purpose, so ±0.125 m/s
  decode as +0.25 and 0.

### Orientation records

Only with the [sprite feature](#sprite-feature-bit-1). `Frame.orientation` is a
concatenation of fixed-width little-endian records of **5 bytes**: index u16, then
a 24-bit orientation code (u24). Its length MUST be a multiple of 5 and records
are in strictly ascending index order, like motion records. It is not part of the
motion layout, so it is the same in layouts 1 and 2 and never changes with them.

**Who carries one.** An entity carries an orientation exactly when its state
names an appearance (on the producer leg a `linkset`, on the public leg a
`sprite_reference`), which only physical objects and vehicles can. Avatars,
emitters and objects without an appearance carry none: an orientation record for
one is a violation, and so is one with an index that is not live, was hidden or
removed in the same frame. Orientation is **pose,
not appearance**: it is sent with every frame in which it changed and is **not**
subject to `Control.state_min_interval_ms`, which limits only `updated` states.

**What it says.** The code is the rotation of the object's root prim in the
region's frame (x east, y north, z up), as a unit quaternion (x, y, z, w) of the
simulator's own convention (the rotation that turns the root prim's local axes,
which are the object's axes at rest, into region axes). The appearance snapshot's
root has the identity rotation, so the orientation is the root's **whole**
rotation, yaw, pitch and roll; a child prim's rotation in the snapshot is
relative to the root. A subscriber places the sprite or model by rotating the
snapshot's frame by this quaternion.

**Encoding (24-bit "smallest three").** The unit quaternion's largest component
by magnitude is dropped (the lowest index of x, y, z, w on a tie) and the other
three are kept in ascending component order.

| Bits | Content |
| --- | --- |
| 0-1 | index of the dropped component: 0 x, 1 y, 2 z, 3 w |
| 2-8, 9-15, 16-22 | the three kept components in ascending component order, each stored as q + 63 |
| 23 | reserved, MUST be 0 |

Encoder: take the four components widened to double; if any is not finite or the
length is below 1e-6, the code is the identity, `0x3F7EFF` (dropped w, all kept
components 0). Otherwise normalize, find the dropped component, **negate the whole
quaternion when the dropped component is negative** (the canonical sign: q and -q
are one rotation, and the dropped component is always nonnegative), and store each
kept component as q = clamp(floor(c × 63 × sqrt(2) + 0.5), -63, 63). A kept
component never exceeds 1/sqrt(2) in magnitude, so the range is full and a stored
127 is invalid (a protocol violation, 4000, on the producer leg; a region
violation on the subscriber leg), as is bit 23.

Decoder: for each kept component c = (stored - 63) / (63 × sqrt(2)); the dropped
component is sqrt(max(0, 1 - sum of the squares)); normalize the four. The
decoded value is within **1.96 degrees** of the true rotation at worst (0.69
degrees on average over 100,000 uniform rotations, measured in
`vectors/orientation.json`), and the same code always decodes to the same value.

**Updates.** A delta carries a record only for an entity whose code changed since
the previous frame (an entity at rest costs nothing), or that gained an
appearance in this frame, which needs a record in the same frame (`added` with an
appearance, or `updated` from none to one). An `updated` that drops the appearance
discards the entity's orientation. A snapshot carries a record for exactly the
entities whose state names an appearance. A producer quantizes the current
rotation at each frame, so a vehicle that keeps its attitude sends nothing.

**Interpolation.** A subscriber MAY interpolate an entity's orientation between
the records it holds, with slerp or nlerp. Because of the canonical sign two
consecutive codes of a smoothly turning object can have opposite signs after
decoding; a subscriber MUST flip one of them (negate the quaternion) when the dot
product is negative, so that the blend takes the short way. The protocol does not
require interpolation: snapping to the newest record is conforming, and the 2D
demonstration derives only a heading from each record
([map heading](#map-heading)). Extrapolation is not defined; hold the newest
orientation.

#### Map heading

A top-down map needs only a direction. The heading is the angle, clockwise seen
from above and measured from north, of the horizontal direction of the rotated
+X axis (the front of a vehicle); when that axis is within about 6 degrees of
vertical (its horizontal length is below 0.1), the rotated +Y axis, turned a
quarter, is used instead. The identity rotation has heading 0, and the sprite
picture, which is rendered in the root's frame with x east and y north
([ADR 0056](../adr/0056-anax-rendered-live-demo-sprites.md)), is then drawn unrotated;
a counterclockwise yaw of θ gives heading -θ, so the picture turns clockwise by
the heading about the root's pivot. The vectors in
`vectors/orientation.json` list the heading of every case.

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
  epoch of one stream. Index 0 is invalid.
- The producer picks a new index for every `added` (in a snapshot or a delta)
  uniformly at random from the indices not currently live, SHOULD use a
  cryptographic generator, and MUST NOT derive it from any simulator identifier
  (UUID, local ID, agent ID, link number, arrival order).
- An index's life ends with `hidden` or `removed`. When the same thing becomes
  visible again it gets a new random index. A freed index may be reused in any
  later frame.
- The **epoch** (1, 2, ...) counts index assignments within a stream. A
  snapshot either keeps the epoch (same indices for the entities that remain)
  or increments it by exactly one (a new assignment: every index freshly drawn;
  a drawn index may coincide with an old one, and nothing may infer identity
  from that). The epoch MUST increment at a rotation, at a layout change, and
  whenever dots resume after aggregate frames or a pause.
- **Rotation**: at least every `Control.rotation_interval_s` the producer sends
  a snapshot with the next epoch, giving every entity a new random index at
  the same instant, so no single entity's change stands out. The obligation
  lapses while the region is in aggregate or paused mode; the new-epoch snapshot
  that resumes dots counts as a rotation. Trackers that watch continuously can
  still join dots across a rotation by position; rotation defeats linking across
  gaps, not continuous observation (see [producer.md](producer.md#identity)).
- Records and states within a frame are in strictly ascending index order.
  Since indices are random, the order carries no information.

## Time and sequence numbers

- `RegionData.message_seq`: 1, 2, 3, ... per session, no gaps.
- `Frame.frame_seq`: 1, 2, 3, ... per stream, no gaps.
- `Frame.t_ms`: the sample time in milliseconds since the stream started,
  strictly increasing from frame to frame. It is what subscribers interpolate
  with.
- **Producer leg**: the stream is the session; t_ms runs from the producer's
  monotonic clock at session start. `message_seq` and `frame_seq` are assigned
  when a message is handed to the WebSocket, not when it is built, so a producer
  that discards messages it has not handed over creates no gap
  ([Ordering and healing](#ordering-and-healing)). `ProducerHello.start_unix_ms`
  is the wall clock at t_ms 0, for the relay's own use; relays do not forward it.
- **Subscriber leg**: see [Subscriber streams](#subscriber-streams). The relay
  assigns its own `frame_seq` and epoch and rebases `t_ms` so that each stream
  starts at 0, keeping the producer's time differences. Nothing on the subscriber
  leg reveals a producer's uptime, epoch or sequence numbers.

## Messages and frames

A frame is one sample of the region. Frames and messages are separate knobs:
five frames per message at 5 fps is one message per second with no loss of
frame rate.

- A data message carries exactly `effective.frames_per_message` frames, except
  that it MAY carry fewer when it ends a batch early: because parameters change
  (a control is applied, the producer degrades itself, a mode, kinds or layout
  change), because a hide caused by an opt-out must go out at once, after
  discarding unsent messages, to stay within the size limit, to name a control it
  received within 1 s ([Control channel](#control-channel-and-quality-ladder)), when
  it enters pause, or at shutdown (B-16).
- A message with no frames is a heartbeat. The producer sends a message at least
  every 5 s, a heartbeat when no frames are due; a heartbeat never splits a
  batch's frames: frames of a batch that is still filling stay with their batch and
  a heartbeat is a separate message (B-17). A heartbeat names the newest control
  whose parameters change no mode, kinds or layout from the previous message's,
  otherwise it repeats the previous message's control and effective parameters
  (a change of mode, kinds or layout needs a frame, [Mode changes](#mode-changes)).
  The first message of a session MAY be a heartbeat while the first batch fills; its
  `effective` states what the frames will use, and the first frame of the stream is
  still a snapshot or an aggregate frame (B-04).
- Consecutive frames are at least 0.9 × the smaller of the `frame_interval_ms` the
  previous frame was produced with and this message's `effective.frame_interval_ms`
  apart by `t_ms` (the first frame under a slower control can follow within the old
  interval, B-13).
- Averaged over any 10 s, a producer sends at most
  10 000 / (frame_interval_ms × frames_per_message) + 2 data messages that carry
  frames. When the parameters change inside the window, the bound uses the smallest
  frame_interval_ms × frames_per_message among the messages with frames in the
  window (B-14). A message that carries a `hidden` state or a snapshot counts toward
  the 20 per second bound only: an opt-out hide has to go out at once, and snapshots
  are already spaced by `state_min_interval_ms` (B-12). Heartbeats count toward the
  per-second bound and not toward the average (B-15).
- **R2-2** (L-6): both bounds are measured as token buckets with a
  burst allowance of 10 s at the relay, so messages a producer handed over in time
  but that reach the relay together after a network stall are not a violation; the
  steady-state averages are unchanged. A producer's `t_ms` may not run ahead of the
  relay's clock: a frame's `t_ms` minus the session's first `t_ms` is at most the time
  since its hello arrived plus 5 s plus 0.1% of that time (a clock-rate tolerance of
  1,000 ppm) plus any time the relay itself did not run (a suspended host or
  a stall, which the relay detects and credits) (4004). Frames are spaced by `t_ms`, so
  this also bounds frames, and hide-only messages, per wall second.

`RegionData.effective` is required and states the parameters this message's
frames were produced with. `RegionData.control_seq` names the control the
message is checked against ([Control channel](#control-channel-and-quality-ladder)).

### Frame kinds

| kind | Name | Content |
| --- | --- | --- |
| 0 | delta | Changes since the previous frame of the stream: states, then motion records for entities whose quantized record changed |
| 1 | snapshot | The complete live set: an `added` state and a motion record for every live entity, nothing else |
| 2 | aggregate | Counts per cell (`aggregate` bytes) and nothing else; no entity is live |

An entity at rest is not repeated in deltas. Receivers keep its last record;
an `updated` changes an entity's state, never its last record.

### Entity states

| op | Name | Meaning | Fields |
| --- | --- | --- | --- |
| 1 | added | A new live entity | kind, size_class, color, particles, avatar_role; complete |
| 2 | updated | Kind, size class, colour, particles or avatar role changed | complete current state, never a partial update |
| 3 | hidden | Producer leg only: it stopped being visible, or an opt-out now covers it | index and op only |
| 4 | removed | It was derezzed, left the region or stopped qualifying; on the subscriber leg also every hide | index and op only |

- kind: 1 avatar, 2 physical object, 3 vehicle, 4 particle emitter, as
  [producer.md](producer.md#entities) defines them.
- With the [sprite feature](#sprite-feature-bit-1), a physical object or vehicle
  also carries an appearance (`linkset`, `revision`, `footprint_width_cm`,
  `footprint_height_cm`; on the public leg `sprite_reference` instead of the
  first two) and an [orientation](#orientation-records).
- size_class: 0 to 7 by the largest extent (< 0.5 m, < 1, < 2, < 4, < 8, < 16,
  < 32, otherwise).
- color: 0 for none, otherwise 0x01RRGGBB (bit 24 set, bits 25-31 clear).
- particles (`ParticleSummary`): count 1 to 65535, color 0x01RRGGBB, alpha 64 to
  255, size_cm 1 to 400.
- **Avatars carry no appearance**: kind 1 has size_class 0, color 0 and no
  particles.
- `avatar_role` is an optional classification for kind 1: 0 (the default) is
  unknown, 1 is a person, and 2 is a simulator-classified bot. All other kinds
  use 0. Older relays can omit the field while forwarding an avatar. Opt-outs,
  motion quantization, kind filters, and the aggregate avatar plane apply to
  all avatars regardless of role.
- An emitter MUST have particles; physical objects and vehicles MAY.
- `updated` may change the kind among 2, 3 and 4, never to or from 1.
- `hidden` and `removed` carry only `index` and `op`; any other field is a
  protocol error.
- **The public never sees `hidden`.** The relay sends `removed` (op 4) for both
  on the subscriber leg, because `hidden` would tell anyone watching that an
  avatar is still there but in a private parcel or has just opted out. Op 3 on
  the subscriber leg is a violation.

### Processing a frame

Receivers (the relay on the producer leg, subscribers on theirs) apply a frame
in this order and reject anything that breaks a rule:

1. `frame_seq` is the previous plus one; `t_ms` is greater than the previous
   (producer leg: by the spacing in [Messages and frames](#messages-and-frames)). The
   first frame of a producer's stream may have any `t_ms` (B-21); on the subscriber
   leg it is 0.
2. **Snapshot**: allowed only while `aggregate_cell_m` is 0. Its epoch is the
   current one plus one when a new epoch is required (first frame of a stream,
   after aggregate frames, after a pause, after a layout change, at a
   rotation), and otherwise the current one or the current one plus one. Every
   state is `added`; the set of state indices equals the set of motion indices,
   and the set of orientation indices equals the set of states that name an
   appearance.
   The snapshot is **authoritative**: it replaces the whole live set. In a
   same-epoch snapshot an index that was live before is the same entity
   (receivers keep its interpolation history), an index not in the snapshot has
   ended, and a new index is a new entity. Producer leg: snapshots are at least
   `state_min_interval_ms` apart by `t_ms`, except where a new epoch is required
   by a stream start, a layout change or the end of aggregate or paused mode. A
   rotation, a periodic snapshot (`snapshot_interval_frames` is a target, spacing
   wins) and the healing snapshot after a discard are not exempt: when one is due
   sooner, it waits (B-06).
3. **Delta**: allowed only while dots are live, with the current epoch and the
   epoch's layout. States apply in order: `added` needs an index that is not
   live; `updated`, `hidden` and `removed` need a live one. At most one state
   per index per frame (strict ascending order guarantees it). Producer leg
   only: an `updated` comes at least `Control.state_min_interval_ms` (by `t_ms`)
   after that index's previous `added` (in a delta or a new-epoch snapshot) or
   `updated`; a same-epoch snapshot neither counts nor resets that interval of an index that was
   live before it, and an index that first appears in a same-epoch snapshot has its
   interval start at that snapshot (B-05).
4. **Aggregate**: allowed only while `aggregate_cell_m` is nonzero; no states,
   no motion, no orientation; the epoch equals the current one (1 at a stream start). It empties
   the live set. Only an aggregate frame carries `aggregate` bytes; a count for a
   kind outside `Params.kinds` (on the subscriber leg also outside the subscriber's
   own kinds) other than 0 is a violation (B-19).
5. Then motion: every record's index is live after step 2 or 3. An index made
   `hidden` or `removed` in this frame is no longer live, so a record for it is
   an error. Every index `added` in a delta has a record in the same frame.
   Then orientation: every record's index is live, its state names an
   appearance and its code is valid; every entity that was `added` with an
   appearance, or `updated` from none to one, has a record in the same frame
   ([Orientation records](#orientation-records)).
6. At the end of the frame every live entity's kind is in `Params.kinds` (on
   the subscriber leg, in `Params.kinds` intersected with the subscriber's own
   `kinds`), and (producer leg) the live count is at most the named control's
   `max_entities`.

The first frame of a stream is a snapshot, or an aggregate frame when the
effective parameters are aggregate, whether because the control asks for it or
because the producer chose it (for example a region already over its dot cap).

### Mode changes

The mode (dots, aggregate, paused), the kinds and the layout are per message. A
message whose mode, kinds or layout differ from the previous message's MUST
carry at least one frame, unless it enters pause, so the change and its
consequences land in that message's first frame:

- Fewer kinds: the first frame removes every live entity of a dropped kind
  (or is a snapshot without them).
- Layout change: the first frame is a snapshot with the next epoch.
- Into aggregate: the first frame is an aggregate frame.
- Out of aggregate or pause: the first frame is a snapshot with the next epoch.
- Into pause: the message has no frames; the live set is empty from then on.
  While paused the producer sends only heartbeats.

Periodic snapshots and rotation lapse in aggregate and paused mode, and
aggregate frames do not count toward `snapshot_interval_frames`.

### Aggregate cells

With `aggregate_cell_m` c (16, 32 or 64) the region is an n × n grid, n = 256 / c.
`Frame.aggregate` is exactly 4 × n × n bytes: four blocks in kind order
(avatar, physical, vehicle, emitter), each n × n counts, row-major from the
south-west cell: cell (i, j) covers i·c ≤ x < (i + 1)·c and
j·c ≤ y < (j + 1)·c and is byte j·n + i of its block. Each count saturates at
255 (meaning 255 or more). Kinds not in `Params.kinds`, and on the subscriber
leg kinds outside the subscriber's own `kinds`, count 0. Opted-out and invisible
entities are never counted ([producer.md](producer.md#opt-outs)).

### Sprite feature (bit 1)

The feature gives physical objects and vehicles a picture instead of a dot. It is
negotiated in the hellos (`ProducerHello.features` bit 1, accepted by the relay in
`RelayHello.features`) and in `Subscribe.features` for the public leg. Without it
no appearance field and no orientation is sent, and a producer that sends one
without having negotiated it is closed (4000).

Producer leg, kind 2 or 3 only, on `added` and `updated`:

| Field | Meaning |
| --- | --- |
| `linkset` | the producer's private name for the linkset, 1 to 128 characters, opaque to the relay; unrelated to any simulator UUID the producer does not choose to use as a name |
| `revision` | 1 to 128 characters, changes whenever the appearance changes; see [the snapshot contract](appearance-snapshot.md#when-the-revision-must-change) |
| `footprint_width_cm`, `footprint_height_cm` | the extent of the unrotated linkset (x and y in the root's frame) in centimetres, both above 0 |

`linkset` and `revision` appear together or not at all, `sprite_reference` never
on the producer leg, and the footprint is present exactly when the appearance is.
The relay reads the private appearance snapshot named by `(grid_x, grid_y,
linkset, revision)` ([appearance-snapshot.md](appearance-snapshot.md)); the
producer serves it, the relay never forwards it.

Public leg: the relay replaces `linkset` and `revision` with `sprite_reference`,
a random 128-bit value as 32 hexadecimal characters that the relay makes (a new
one whenever the linkset or the revision changes); the footprint is forwarded. A subscriber
fetches the picture from the relay's sprite route with it and never learns the
linkset or the revision. A subscriber that did not negotiate the feature receives
no appearance field and no orientation: the entity is an ordinary dot.

Only the producer's state rate limits apply to the appearance fields: an `updated`
that changes `linkset`, `revision` or the footprint is at least
`state_min_interval_ms` after the entity's previous state. Orientation is exempt.

## Subscriber streams

The relay owns every subscriber-leg number. For each region on each subscriber
connection it runs a **stream**, named by `RegionUpdate.stream` (1, 2, ... per
region per connection). The relay MUST NOT pass producer epochs, frame
sequence numbers or `t_ms` origins through.

- **Stream start**: when a region enters the subscription, when its producer
  session changes, when the relay cannot continue a subscriber's stream
  consistently, and in answer to `Resync`, the relay starts a new stream with a
  higher number. Its first frame has `frame_seq` 1, `t_ms` 0 and epoch 1, and is
  a snapshot or an aggregate frame (a paused or stale stream may have no frames
  until it resumes). A subscriber that sees a higher `stream` discards what it
  held for the region and starts over.
- **Within a stream** the frame rules above apply unchanged. The relay
  increments its own epoch whenever the indices it sends are reassigned (the
  producer rotated, changed layout or resumed dots) and whenever it resumes dots
  for this subscriber after aggregates or a pause, including aggregates it
  derived itself for a zoom floor or a tile cap, and whenever it changes the
  layout it sends this subscriber.
- The relay forwards the producer's indices within an epoch (they are already
  random); a relay MAY remap them, but never to anything derived from simulator
  identity.

### Relay derivations

What a subscriber receives may be less rich than what the producer sends:

- **Parameters**: per field, the less rich of the producer's effective value and
  the subscriber's floor (below): the larger frame interval, the larger frames
  per message, the coarser layout, the intersection of kinds, the larger
  aggregate cell (or the floor's when the producer sends dots), paused if
  either is. `RegionUpdate.params` and `level` describe exactly what this
  subscriber receives. Vectors: `relay.json` `floor_params`.
- **Resampling**: at a longer interval the relay keeps the first producer frame
  at or after each multiple of the interval since the stream started and
  coalesces the skipped ones into it. `frames_per_message` on the subscriber
  leg is the most frames one `RegionUpdate` carries.
- **Batches** (**R2-4**): with more than one frame per message the
  relay sends frames in batches of `frames_per_message` × `frame_interval_ms` of
  producer time and releases each batch on its own clock: producer time is
  mapped to the relay's clock by the smallest arrival-minus-`t_ms` seen, and a batch goes
  out when that clock reaches the batch's end plus one span, whenever the producer's
  messages arrived. It never passes a producer's batch shape or message timing through:
  a batch the producer ended early for an opt-out hide reaches subscribers with the
  shape and timing of any other batch (the hide waits at most about two batch spans).
- **Layout**: the relay only coarsens. A coarse record is derived from a full
  one as x, y, z = q >> 8 and v = clamp(floor((q + 2) / 4), -128, 127), with vz
  dropped. Derived values may differ by one unit from what the producer's own
  coarse quantization would give; they are never compared. A layout change on a
  stream starts the next epoch with a snapshot. Vectors: `relay.json`
  `layout_conversion`.
- **Appearance and orientation**: with the sprite feature, the relay replaces
  `linkset` and `revision` by its own `sprite_reference` and forwards the
  orientation records unchanged; a coalesced delta carries the newest code of
  every entity whose code changed, and an entity that gained an appearance has
  its record in the frame that carries the state. A subscriber without the
  feature, and a stale region, gets neither the fields nor the blob. A kind
  filter treats orientation like motion: the record follows its entity.
  Vectors: `relay.json`.
- **Aggregates**: computed from positions with the cell rules above.
- **Kinds filter**: `Subscribe.kinds` is the subscriber's own filter, not a
  quality reduction, and does not change `params.kinds` or `level`. The relay
  omits entities of other kinds; an entity whose kind changes into the filter
  is sent as `added` with its latest record, one whose kind changes out of it
  as `removed`.
- **Coalescing** ([Ordering and healing](#ordering-and-healing)).

## Ordering and healing

- Both legs are single, ordered WebSocket streams. Nothing on them is reordered
  or duplicated; a gap, repeat or regression in `message_seq`, `frame_seq` or
  `t_ms` on the producer leg is a protocol error, not loss.
- **Hide and remove win over motion.** State ops apply before motion within a
  frame, the hiding frame carries no record for the entity, and no later frame
  does until a new `added` (with a new index). There are no in-flight positions
  after a hide anywhere downstream: the relay forwards in order, including
  through its delay buffer, and builds every subscriber frame from state that
  already includes the hide.
- **Producer discards**: a producer that cannot hand messages to a slow
  connection MAY discard messages it has not handed over (never part of one).
  Numbering continues from the last message handed over, and the first frame
  it then sends is a snapshot: the next epoch if a rotation, layout change or
  resumption was among the discarded messages, otherwise the same epoch. The
  snapshot is authoritative, so entities added or ended in the discarded
  messages are reconciled by it.
- **Relay drops** for a slow subscriber, or a reduction for it, are healed by
  the relay itself. Its next frame for that region is either a coalesced delta
  relative to the last frame that subscriber actually received, or a snapshot
  (same epoch if no reassignment happened in between, otherwise the next), or a
  new stream. A coalesced delta carries, for each entity: `added` with its
  latest state and record if it was added since (an entity added and ended
  since is omitted entirely); `updated` with the latest state if its state
  changed; `removed` if it ended; and the latest record of every live entity
  whose record changed. If the gap spans an epoch, mode, layout or kinds change,
  or an index ended and was reused, the relay sends a snapshot (or aggregate)
  with the next epoch instead.
- **Subscriber violations**: a subscriber that finds any violation inside a
  `RegionUpdate` (a gap, a bad epoch, motion for a non-live index, op 3, a level
  that does not match its params, a disallowed kind) discards that region and
  sends `Resync` for it, at most once per second per region. Updates for the old
  stream are then ignored until a higher `stream` arrives, which the relay sends
  in answer. Only message-level faults (decode, limits, the welcome rule, a
  region twice in one list) close the connection (4000).
- **Producer reconnect**: a new session starts from nothing; the relay replaces
  the region's state and starts a new stream for every subscriber of the region.
  Subscribers drop all interpolation history when the stream or the epoch
  changes.
- **Periodic snapshots**: producers send a snapshot at least every
  `Control.snapshot_interval_frames` frames while in dots mode. It is
  authoritative and heals the relay's state; a difference from the relay's
  state is not an error.

## Control channel and quality ladder

`Control` carries the **richest** parameters the producer may use, plus the
snapshot interval, the per-entity state limit, the region's dot cap and the
rotation interval. The relay sends a new `Control` whenever it changes its mind,
with a strictly increasing `control_seq` (gaps allowed).

- **Applying**: the producer applies a control at its next frame: it ends the
  current batch early, and the message carrying that frame names the new
  `control_seq`. It applies the control within 1 s of receiving it (B-13): the first
  frame after the control arrives follows the previous one by the spacing in
  [Messages and frames](#messages-and-frames) (at most the old interval), a batch
  that is still filling under the new control ends early 1 s after the control
  arrived, and unsent heartbeats that name the old control are dropped. A producer
  that is stalled cannot name a control it has no frame for; the deadline below then
  closes it.
- **Naming**: each data message names, in `control_seq`, a control the relay
  sent in this session, never an older one than the previous message named. The
  relay checks the message against the named control, so a message still naming
  the previous control while a newer one is in flight is valid.
- **Deadline**: the relay MAY close a session (4000) whose messages still name an
  older control 2 s plus one frame interval of the older control after the newer
  one was sent. Relays MUST NOT apply a newer control's limits to messages that
  name an older one.

The producer MAY always send less than the named control allows, to protect the
simulator ([producer.md](producer.md#frame-budget)). It MUST NOT send more:

| Parameter | Allowed effective value |
| --- | --- |
| frame_interval_ms | ≥ the control's |
| frames_per_message | ≥ the control's (fewer frames per message means more messages) |
| layout | ≥ the control's (coarse when the control says coarse) |
| kinds | a subset of the control's |
| aggregate_cell_m | the control's or larger when the control aggregates; 0, 32 or 64 when it does not (a producer's own aggregation never uses 16 m cells) |
| paused | true whenever the control says paused |

A relay MAY close a producer that sends more (4000).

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

Default relay parameters per level (**provisional**, relay policy, to be set by
measurement):

| Level | frame_interval_ms | frames_per_message | layout | kinds | aggregate_cell_m |
| --- | --- | --- | --- | --- | --- |
| 0 | 200 | 1 | 1 | 15 | 0 |
| 1 | 200 | 5 | 1 | 15 | 0 |
| 2 | 200 | 5 | 2 | 15 | 0 |
| 3 | 1000 | 1 | 2 | 15 | 0 |
| 4 | 1000 | 1 | 2 | 7, then 5, then 1 | 0 |
| 5 | 2000 | 1 | 2 | 15 | 32 |
| 6 | any | any | any | any | any, paused |

The other `Control` defaults (**provisional**): snapshot_interval_frames 25,
state_min_interval_ms 1000, max_entities 1000, rotation_interval_s 900.

The relay moves a region toward worse levels quickly and back slowly
(hysteresis), one step at a time; each kinds drop (15 to 7, 7 to 5, 5 to 1) is
a step. Thresholds are measured, not designed; until they are, a relay SHOULD
step down as soon as a budget is exceeded and step up at most one step per 30 s
after it has been clear for 30 s.

### Zoom ceiling

A subscriber's zoom sets its best level, independent of load, because dots
are sub-pixel when zoomed far out. Default floor (**provisional**): zoom 1 and 2,
level 0; zoom 3 and 4, level 3; zoom 5 to 8, level 5. The floor's parameters
are that level's row in the default table, and the subscriber receives the
per-field combination in [Relay derivations](#relay-derivations). A region's
producer only needs the richest level any of its subscribers can use.

### Dot caps

- Per region: `Control.max_entities`. A producer with more candidate entities
  than the cap switches itself to aggregate mode (level 5, 32 m cells unless the
  control names larger) and returns to dots only when the count has been at most
  90% of the cap for 10 s. It may open a session that way.
- Per tile: the relay caps the dots it sends one subscriber for one tile of the
  subscription (**provisional** default 2000) and sends that tile's regions as
  aggregates beyond it. Both caps bound spam and bandwidth.

## Relay obligations

- Validate every producer message: decode, limits, then the session model in
  [Processing a frame](#processing-a-frame), [Mode changes](#mode-changes) and
  the control rules. Any violation closes the session; the relay keeps no
  partial state from the failing message.
- Keep, per region, only the current live set (last state and last record of
  each entity, or the last aggregate) and what its configured delay and
  snapshots need. No history. Any retained track is a separate decision with its
  own retention policy.
- Never add identity: no IDs of its own beyond stream numbers, epochs and frame
  numbers, which carry no information about entities.
- Collapse `hidden` into `removed` on the subscriber leg.
- Drop stale data rather than queue it: for a slow subscriber, replace what is
  waiting with a coalesced delta, a snapshot or a new stream, never by silently
  skipping states.
- Liveness: a producer silent for 15 s is closed (4003). When a producer
  connection ends without a clean close, the region is **stale** for a grace
  period (**provisional** 10 s): subscribers get `status` 1 with no frames, then
  `RegionGone` reason 1 if no new session arrives. A clean close (1000 or 1001)
  ends the region at once.
- **Ends before stale** (**R2-1**): every hide or removal the relay
  has received reaches every subscriber before, or with, the stale status, at every
  zoom, resampling and batching level, also after a supersession, after a reconnect
  whose new session has sent only heartbeats, while a stream restart waits for the
  connection's budget, and for aggregate streams (which get the newest counts, or
  restart empty when the counts with the ends cannot be known). Before a stream shows stale
  the relay sends it one coalesced delta of everything pending (or, when that cannot
  be expressed as a delta, restarts the stream stale and empty).
- **Delay**: an operator delay buffers whole producer messages in order, and
  everything above applies to the delayed stream. When a session ends or is
  superseded, the relay applies the hides and removals in that session's buffered,
  undelivered messages at once (**R2-1**: hides are never delayed beyond the delay
  window and never lost) and drops the rest of those messages, and stale and gone
  count from the disconnect, not from the end of the buffer. Data
  sent before an opt-out took effect at the producer is still published up to
  the delay plus one batch span; an operator choosing a delay accepts that.

## Subscriber obligations

- Apply `gone` entries before `regions` entries. Each region appears at most once
  in each list per message.
- For each region keep the current stream and its live set, and process frames
  as in [Processing a frame](#processing-a-frame) and
  [Subscriber streams](#subscriber-streams). `RegionUpdate.level` MUST equal the
  level of its `params`.
- Handle violations as in [Ordering and healing](#ordering-and-healing).
- Drop an entity the moment its `removed` (or the end of its stream) arrives.
- Edge cases (B-18): an update with a `stream` lower than its region's current one, a
  `status` 1 update that carries frames, a `params` outside the parameter ranges and a
  `stream` of 0 are violations of that region. A discarded region keeps its stream
  number, status and level, with no mode, epoch, frame sequence or entities, until a
  higher stream arrives (updates of that or an older stream are ignored). `gone`
  forgets the region: a later update starts a new stream with any number from 1. A
  Subscribe replaces the subscription and the kinds filter but discards no region by
  itself (the relay sends `gone` and new streams). More live regions than
  `max_regions` closes the connection (1008). The first update of a stream may carry
  no frames (a stale or paused start); its first frame is a snapshot or an aggregate
  frame with frame_seq 1, t_ms 0 and epoch 1.
- **Extrapolation**: interpolate between records using `t_ms`. Extrapolate with
  velocity for at most min(one frame interval, 1 s) beyond the newest record,
  then hold the position. A subscriber SHOULD render one message span behind the
  newest frame and only interpolate, so a hide arrives before the dot is drawn
  toward an opted-out parcel.
- **Orientation**: hold the newest orientation of an entity; a subscriber MAY
  blend between records ([Orientation records](#orientation-records), with the
  sign flip for the short way) but never extrapolates it.
- `status` 1 (stale): stop extrapolating and show the region as stale.
- Level 6: show "live data paused" and draw no entities. Level 5: draw the
  cells, no dots.

## Limits

Receivers enforce these before or during decoding. Exceeding one closes the
connection with the listed code. Senders keep every message within its limit:
a producer ends a batch early (fewer frames per message), and the relay spreads
regions over several messages; one region's `RegionUpdate` is never split.

| Item | Limit | Close |
| --- | --- | --- |
| Producer message (WebSocket message, all fragments) | 262,144 bytes | 1009 |
| Relay to producer message | 4,096 bytes | 1009 |
| Subscriber message | 1,024 bytes | 1009 |
| Relay to subscriber message | 1,048,576 bytes | 1009 |
| States per frame, motion records per frame, orientation records per frame, live entities per stream | 4,096 each | 1008 |
| Frames per message | `frames_per_message`, itself 1 to 10 | 4000 |
| `software` | 64 bytes on the wire | 4000 |
| Producer data messages | the averaged bound in [Messages and frames](#messages-and-frames) (messages with frames, with the exemptions and the window rule there), and at most 20 data messages, heartbeats included, per second; both as token buckets with a 10 s burst, and `t_ms` at most 5 s ahead of the relay's clock (B-12, B-14, B-15, R2-2) | 4004 |
| Producer silence | 15 s | 4003 |
| Hello deadlines | 5 s each way | 4003 |
| Producer upgrade attempts (**provisional**) | 1 per region per 5 s per address; failed keys 10 per minute per address, a valid key never refused by it (R2-3) | HTTP 429 |
| Subscription | zoom 1 to 8; aligned tile coordinates; minimum ≤ maximum; at most `max_tiles` tiles, counted as ((x_max - x_min) / 2^(Z-1) + 1) × ((y_max - y_min) / 2^(Z-1) + 1) | 4000 / 1008 |
| Live regions per subscription (**provisional**) | `SubscriberWelcome.max_regions`, default 4,096 | 1008 |
| Subscriber messages | 4 Subscribe per second; 1 Resync per region per second; Resync for a region outside the subscription is ignored | 4004 |
| First Subscribe (**provisional**) | 10 s after open | 4003 |
| Subscriber pings (**provisional**) | the relay pings every 30 s; no pong within 30 s closes | 4003 |
| Slow subscriber (**provisional**) | output budget 256 KiB/s averaged over 10 s: beyond it the relay raises that subscriber's levels; still beyond it for 30 s, or a socket that has not drained for 30 s, closes | 1008 |
| Subscriber connections (**provisional**) | 8 per address; total an operator setting (default 10,000) | HTTP 429 |

Parameter ranges (outside them is 4000): frame_interval_ms 100 to 10000;
frames_per_message 1 to 10; layout 1 or 2; kinds 1 to 15 (0 only when paused);
aggregate_cell_m 0, 16, 32 or 64; snapshot_interval_frames 1 to 600;
state_min_interval_ms 250 to 10000; max_entities 1 to 4096;
rotation_interval_s 60 to 3600. A producer receiving a control outside these
ranges closes the connection (4000) and reconnects later.

## Errors and close codes

| Code | Meaning |
| --- | --- |
| HTTP 400 / 404 | Malformed or nil region UUID, missing subprotocol / unknown path |
| HTTP 403 | Missing or wrong key, or region not allowed |
| HTTP 409 | Region held by a live session |
| HTTP 429 | Attempt or connection limit |
| HTTP 503 | Relay not ready or shutting down |
| 1000 / 1001 | Normal close / going away (shutdown) |
| 1002 | WebSocket protocol error (including RSV bits) |
| 1003 | Text message |
| 1007 | Payload is not a valid protobuf message of the expected type |
| 1008 | A count limit, the subscription size, or a slow subscriber |
| 1009 | Message too big |
| 4000 | Protocol violation: any semantic rule in this document |
| 4001 | Superseded by a newer session after this one fell silent |
| 4003 | Timeout (hello deadlines, first Subscribe, silence, pings) |
| 4004 | Rate limit |
| 4005 | Grid coordinates held by another region |

### Decoding

The outcomes are normative and are what protobuf-net 3.4.40 does; the vectors
pin each one. A codec on another library MUST pass the vectors, adding checks
where its library differs. (Google.Protobuf's generated C# code, for example,
is expected to keep a known field with a mismatched wire type as an unknown
field instead of failing; that was not run here, and such a codec needs its own
check.)

| Input | Outcome |
| --- | --- |
| Unknown field, wire type 0, 1, 2 or 5 | skipped |
| Unknown field as a group (wire types 3 and 4) | skipped |
| A numeric field with another numeric wire type (0, 1 or 5) | accepted with its value; senders MUST NOT |
| A message, bytes or string field with a numeric wire type, or a numeric field with wire type 2 | 1007 |
| Wire type 6 or 7, field number 0, a truncated field, a length past the end | 1007 |
| A varint over 10 bytes or over 64 bits; a uint32 field above 2^32 - 1 | 1007 |
| Overlong varints up to 10 bytes | accepted |
| A non-repeated scalar field repeated | last value kept; senders MUST NOT |
| A non-repeated message field repeated | merged; senders MUST NOT |
| Both or neither member of a `oneof` | 4000 |
| Invalid UTF-8 in `software` | accepted |

Senders use the canonical encoding: fields in ascending number, proto3 defaults
omitted, minimal varints. The vectors use it, and protobuf-net 3.4.40 produces
it.

On any close the producer reconnects with backoff (1 s, doubling to 60 s, with
random jitter: each delay is drawn uniformly from 50% to 150% of the nominal one, B-20;
the backoff restarts at 1 s after a session that stayed up for at least 60 s, and a
`Retry-After` longer than the delay is honoured), including after 4001, 4005 and HTTP 409. A subscriber
reconnects with similar backoff and subscribes again; the relay starts it with
new streams.

## Volume

Full layout: 11 bytes per moving entity per frame, plus about 16 bytes per frame
and 20 per message. 100 moving entities at 5 fps is about 5.7 KB/s per region
before WebSocket framing; 1,000 such regions about 5.7 MB/s into the relay. An
estimate to measure, not a limit. An oriented entity (a sprite) adds 5 bytes to
a frame in which its orientation changed and nothing in a frame where it did not.

## Conformance

[vectors/](vectors/) holds valid and invalid vectors for all of the above;
[README.md](README.md#conformance-vectors) describes the files. A wire vector whose `context` says "mid-session" is applied to a session already
in the state its message implies (B-03): dots live in the message's epoch and layout,
the previous frame one `frame_interval_ms` earlier (one second earlier for an aggregate
frame), `message_seq` one less, the default control, and the entities its records
move already live as avatars (`region-data-coarse-multi-frame`: index 3). The orientation encoding has its own vector file
(`vectors/orientation.json`: codes, invalid codes, the measured error). A codec
conforms when it decodes every accepted vector to the listed message,
re-encodes canonical vectors byte for byte, and rejects every rejected vector
with the listed error class. A relay conforms on the producer leg when it
reproduces every producer session's per-step result and state, and on the
subscriber leg when its derivations match `relay.json`. A subscriber conforms
when it reproduces every subscriber session's per-step result, regions and
resyncs.
