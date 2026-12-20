# Live map producer, version 1.1

An avatar's optional `avatar_role` comes from an authoritative simulator
classification. In Halcyon, the scene presence's bot flag is available for
simulator-managed bots. Leave the role unknown when the producer lacks a
classification. Role does not alter avatar visibility or opt-outs.

Status: Proposed with [ADR 0040](../adr/0040-live-map-wire-protocol.md), revised
after the first review and extended by [ADR 0088](../adr/0088-live-map-orientation-and-the-producer-appearance-snapshot.md)
(version 1.1, the version the simulator side implements against). This is
what a simulator module must do so that only permitted, visible, identity-free
data reaches the [wire protocol](protocol.md). It is written so that a
simulator implementer can build it without Anaximander in the loop; nothing
here depends on Anaximander's code. The Halcyon facts it relies on are listed
under [Halcyon evidence](#halcyon-evidence), with what remains unverified.

## Enabling

The live map is off unless the grid enables it. A grid opts in by configuring
the relay's base URI and an API key in each simulator, and by running the
relay. Without that configuration the producer does not connect. Inside an
opted-in grid everything is on unless a region, parcel or user opts out
([Opt-outs](#opt-outs)).

## Entities

Each sampled frame considers these candidates. Anything else is never sent.

| Kind | Candidate | Position |
| --- | --- | --- |
| 1 avatar | A root agent in the region with a safe position: not a child agent, not deleted, not in transit | The avatar's world position (a seated avatar moves with its seat) |
| 3 vehicle | A linkset, not an attachment, whose root prim has the physics flag and a vehicle type other than none | The root prim's world position |
| 2 physical object | A linkset, not an attachment, whose root prim has the physics flag and no vehicle type | The root prim's world position |
| 4 particle emitter | A linkset, not an attachment, without the physics flag, with at least one visible particle system | The world position of the lowest-numbered link with a visible particle system |

- **Stationary objects stay out.** A non-physical linkset without visible
  particles is never a live entity, however its script changes it; it reaches
  the map through the tile pipeline. So are non-physical objects moved by
  script (keyframed motion, `llSetPos`); they are not live entities in version 1.
- **Attachments are never entities**, and their particles are not emitters.
  They move with an avatar, so they would only repeat the avatar's dot, and an
  emitter on an attachment would carry the avatar's movements past every avatar
  opt-out.
- A candidate becomes a live entity only if it is **visible** by
  [visibility.md](visibility.md): avatars always; objects when some face counts
  or some particle system is visible. Particle emitters are judged by their
  particles, not by the emitter prim, so an invisible emitter prim with visible
  particles is shown.
- A candidate outside 0 ≤ x < 256, 0 ≤ y < 256 or with a non-finite position is
  not reported by this region. Crossing into a neighbour is `removed` here; the
  neighbour's producer adds it with its own index, so no wire field links the
  two (the time and the mirrored position still can, as with rotation).

### State fields

- **Kind** as in the table. A linkset that gains or loses the physics flag or a
  vehicle type changes kind with `updated`; one that stops qualifying at all is
  `removed`.
- **Size class** of a linkset: from the largest edge of the axis-aligned box
  around all its prims in world space, in metres: 0 below 0.5, 1 below 1, 2
  below 2, 3 below 4, 4 below 8, 5 below 16, 6 below 32, 7 otherwise.
- **Colour** of a linkset: the mean of the colours of all its counted faces
  ([visibility.md](visibility.md#object-colour)), or 0 when only particles make
  it visible.
- **Particles**: the combined summary of its visible particle systems
  ([visibility.md](visibility.md#particles)); absent when there are none.
- **Avatars carry no appearance**: size class 0, colour 0, no particles, and
  altitude only in 4 m bands ([protocol.md](protocol.md#motion-records)). Height,
  posture, shape, outfit colour and attachments would all help tie a dot to a
  person.

### Sprites: appearance and orientation

Only with the sprite feature (bit 1, [protocol.md](protocol.md#sprite-feature-bit-1)),
and only for kind 2 and 3 entities:

- **Appearance.** The state names the linkset's `linkset` handle, `revision` and
  footprint, and the producer serves the private snapshot those name
  ([appearance-snapshot.md](appearance-snapshot.md): route, key, the prim rows in
  the root's frame, limits, errors, and what MUST never be in it). The revision
  MUST change whenever any prim's shape, texture entry, extra parameters,
  materials or scale changes, a prim is added, removed or relinked, **or a child
  prim's position or rotation relative to the root changes**; never for the
  root's world pose. A change reaches subscribers as an `updated`, so it is
  limited to one per `state_min_interval_ms`, keeping the latest.
- **Orientation.** The root prim's whole rotation (yaw, pitch and roll) in
  region coordinates, quantized as in
  [protocol.md](protocol.md#orientation-records) (24-bit smallest-three, canonical
  sign, a non-finite or zero-length rotation sent as the identity). It is pose, not
  appearance: it travels with the motion of every frame in which the quantized
  value changed and is **not** limited by `state_min_interval_ms`; an object that
  keeps its attitude sends nothing. A new appearance (`added` or `updated` from
  none) needs an orientation record in the same frame, a snapshot one for every
  entity with an appearance. The producer never sends an orientation for an
  avatar, an emitter or an object without an appearance.
- The snapshot's root carries the identity rotation because the orientation is the
  root's whole rotation; do not fold the root's rotation into the snapshot.

## Sampling

- Sampling is decoupled from the simulation tick. The producer samples the
  region every `frame_interval_ms` of the effective parameters (200 ms, 5 fps,
  by default) and never per tick.
- A sample reads each candidate's position and velocity in one pass, with the
  frame's `t_ms` set to that pass's time on a monotonic clock. Opt-out tests,
  quantization, delta comparison and encoding happen on the copied values,
  off the simulation thread.
- Visibility inputs that need assets (texture alpha summaries, mesh faces,
  sculpt maps) are computed asynchronously and cached by asset UUID; a sample
  never waits for them. Until they are known the face does not count (omit
  while uncertain), and an object whose visibility becomes established later is
  `added` then.
- Appearance (texture entry, materials, particle system, flags, extent, and for a
  sprite the child prims' poses) is re-evaluated when it changes, not every
  frame. A sprite's orientation is read in the same pass as its position and
  velocity, every sample.
- A delta carries a motion record for every live entity whose quantized record
  differs from the last one it sent, and none for the rest. Records are only
  ever compared within one epoch, which has one layout.

## Identity

- Indices are random, per epoch of the session, and never derived from simulator IDs
  ([protocol.md](protocol.md#entity-indices-and-epochs)). The mapping from
  simulator object to index lives only in the producer and is discarded at
  every rotation and at the end of the session.
- Rotate at least every `rotation_interval_s` (default 900 s): one snapshot,
  next epoch, every index freshly drawn. Not needed in aggregate or paused mode;
  the snapshot that resumes dots is a new epoch and counts as a rotation.
- A hidden or removed entity that comes back gets a new index.
- Nothing about an entity's owner, creator, name, group, UUID or permissions
  is ever sent.

Rotation keeps a scraper from tying a movement history to a person across
gaps. A party that records every frame can still follow a dot through a
rotation by position; names stay in the logged-in viewer, which is why the
live map shows dots and not identities. Coarser positions for public
subscribers are a relay option (layout 2), not a producer requirement.

## State changes

States are sent only when something changes, and are rate-limited per entity
with "keep the latest":

- `hidden` and `removed` are sent in the first frame in which they hold. Never
  delayed: a hide caused by an opt-out also ends the current batch, so that
  message goes out at once (it counts toward the 20 per second bound only,
  [protocol.md](protocol.md#messages-and-frames), B-12). When unsent messages are
  discarded for it, the frame is the healing snapshot, which waits for the snapshot
  spacing (B-12): behind a backed-up connection a hide can therefore be late by up to
  `state_min_interval_ms`. `hidden`: the entity became invisible, or an opt-out now covers it
  (including at the moment it crosses into an opted-out parcel). `removed`: it
  was derezzed, left the region, stopped qualifying as a live entity (lost the
  physics flag without visible particles, became an attachment), or its kind
  was dropped from `kinds`.
- `updated` is sent at most once per `state_min_interval_ms` (default 1000 ms)
  per index, counting from its `added` or previous `updated`. Changes in between
  are not queued: at the first frame the interval allows, the producer sends the
  state as it is then, and nothing if that equals what it last sent. A script
  that flickers a texture 20 times a second costs at most one message a second.
- After an object is hidden or removed, the same simulator object is not
  `added` again until `state_min_interval_ms` after that hide, even if it became
  visible sooner. Flickering visibility costs at most one add and one hide per
  interval.
- Snapshots carry the current state of every live entity. A same-epoch snapshot
  neither counts for nor resets the `updated` interval of an index that was live
  before it (an index first seen in one starts its interval there, B-05); the `added` states of a
  new-epoch snapshot start it. Snapshots are at least `state_min_interval_ms`
  apart, except a session's first frame and the snapshots that a layout change or
  the end of aggregate or paused mode require, so snapshots cannot be used to
  change appearance faster than the limit.

Vectors: `producer.json` section `emission`.

## Snapshots

The producer sends a snapshot as the first frame of a session (or an aggregate
frame when its effective parameters are aggregate, whether the control asked for
it or the region is over its dot cap), at every rotation, at a layout change,
when leaving aggregate or paused mode, after discarding unsent messages
([Frame budget](#frame-budget)), and otherwise at least every
`snapshot_interval_frames` frames in dots mode (default 25, five seconds at
5 fps). Aggregate frames do not count toward that interval.

## Opt-outs

All opt-outs are the simulator's own settings and are enforced here, before any
data leaves the simulator. They are MUSTs.

**Unknown means opted out.** Until the producer knows every opt-out that could
cover a candidate (the region's flag, the flag of the parcel at its position,
and for an avatar, or an object carrying avatars, each avatar's user flag), the
candidate is suppressed. A lookup that failed or timed out counts as opted out
until it succeeds. An avatar arriving before its preference has been read is
therefore not shown, and a region whose estate settings or parcel data are
still loading shows nothing there.

| Opt-out | Set by | Values | Covers |
| --- | --- | --- | --- |
| Region | Estate owner or manager | none, avatars, all | The whole region |
| Parcel | Parcel owner | none, avatars, all | Positions inside the parcel |
| User | The user, on the account | on or off | That avatar in every region |

- **all** suppresses every entity in its area. A region set to all sends
  nothing: the producer does not connect for it (the map then shows no live
  data there, as for an offline region).
- **avatars** suppresses avatars, and also any object an avatar suppressed by
  any opt-out is sitting on, because a vehicle's track is its driver's track.
- Parcel areas are the parcel land bitmap: the region is 64 × 64 cells of 4 m;
  a position (x, y) is in cell (floor(x / 4), floor(y / 4)) and belongs to the
  parcel owning that cell. The test uses the true sampled position; the
  quantized position always lies in the same cell
  ([protocol.md](protocol.md#motion-records)).
- **Seated avatars and reasons** (B-10): an object is suppressed when any avatar
  seated on it would be, tested at the object's sampled position and at the avatar's
  own sampled position when that differs (a vehicle can span a parcel boundary). A land
  cell that no parcel owns counts as a parcel whose flag is unknown. The `reason` of an
  opt-out vector names the first applying opt-out in the order region, parcel, user; for
  an object it is the seated avatar's reason prefixed `seated-`.
- **Boundary crossing**: in the first frame whose sample lies inside an
  opted-out area the entity is `hidden`, with no record in that frame. Its last
  sent position is outside the parcel, up to one frame interval before the
  boundary. When it leaves, it is `added` with a new index, subject to the
  re-add interval above.
- A suppressed entity is not counted in aggregate cells and does not count
  toward `max_entities`. Aggregate cells count each visible, unsuppressed
  entity of an allowed kind once, in the cell of its sampled position.
- Halcyon has no parcel privacy flag today: there is no `SeeAVs` ("avatars on
  other parcels can see me") in its land data or parcel messages
  ([evidence](#halcyon-evidence)). If one is added, a parcel with it set MUST be
  treated as a parcel opt-out of avatars.
- Where the three flags are stored (estate settings, land data, the user
  account or preferences) is a simulator and grid schema decision, outside this
  specification. Changing a flag takes effect in the next frame after the
  simulator learns of it. Frames already handed to the connection cannot be
  recalled; a relay delay publishes them up to the delay later
  ([protocol.md](protocol.md#relay-obligations)).

Vectors: `producer.json` section `optouts`.

## Control and self-degradation

- Apply each `Control` at the next frame and within 1 s of receiving it, ending
  the current batch early; name it in `RegionData.control_seq` from then on, and
  report the parameters actually used in `effective`.
- Never send more than the control allows; send less whenever the simulator's
  own budget requires ([protocol.md](protocol.md#control-channel-and-quality-ladder)).
- Dot cap: when the number of live candidates (after visibility and opt-outs)
  exceeds `max_entities`, switch to aggregate mode (32 m cells unless the
  control names a larger size; never 16 m by the producer's own choice) and
  return to dots only after the count has stayed at or below 90% of the cap for
  10 s. A session may open in aggregate mode for this reason.

## Frame budget

**Proposed value, pending Halcyon verification.** Nothing here has been
measured in a simulator; the relay's load tests use a stand-in producer and
cannot establish simulator cost.

- The synchronous part of a sample (copying positions and velocities, under
  whatever locks the scene requires) takes at most 1 ms of wall time per
  sampled frame, and the producer's total CPU (including encoding and
  asynchronous asset summaries) stays below 2% of one core averaged over 10 s.
- Over budget for three consecutive 10 s windows: double the frame interval (up
  to 1000 ms), then aggregate, then pause, one step per window. Back one step
  after 30 s below half the budget.
- Sampling never takes priority over simulation: a busy simulator does not
  trade simulation quality for map quality, and never blocks a simulation frame
  on the network.
- Messages already handed to the socket may reach the relay together after a network stall: the relay's rate bounds allow a
  10 s burst, but a producer's `t_ms` must never run ahead of its own clock since the hello (R2-2,
  [protocol.md](protocol.md#messages-and-frames)).
- Messages that cannot be sent because the connection is slow are replaced, not
  queued. Keep at most one message waiting that has not been handed to the
  socket. Sequence numbers are assigned at hand-over, so discarding that message
  leaves no gap. After a discard, the next frame handed over is a snapshot: the
  next epoch if the discarded messages held a rotation, layout change or
  resumption, otherwise the same epoch (it is authoritative and reconciles
  anything the discarded messages added or ended), subject to the snapshot
  spacing above.

## Connection

- One connection per region to `live/v1/producer/{regionUuid}` with the raw API
  key in `Authorization` ([protocol.md](protocol.md#authentication-and-access)).
- A new connection is a new session: new nonce, `t_ms` from 0, epoch 1, new
  indices, first frame a snapshot.
- Send a message at least every 5 s: a heartbeat when no frames are due, also while a
  batch is still filling and before the first batch is complete (B-04, B-17).
- On region shutdown, close with 1001 so the relay ends the region at once. When
  the region is opted out with "all" while connected, close with 1000.
- Wait at most 5 s for the relay's hello (otherwise close 4003).
- Reconnect with backoff (1 s doubling to 60 s, jitter 50% to 150%, restarting after a
  session of at least 60 s, [protocol.md](protocol.md#errors-and-close-codes), B-20) after any close,
  including 4001 (superseded after falling silent), 4005 and HTTP 409 (another
  live session holds the region). The producer never stops permanently; an
  operator revokes keys or disables the feature instead.

## Halcyon evidence

Inspected read-only in `../halcyon` at `75209d4` (2026-11-29) and in the
pinned Firestorm viewer at `e5a7184ae2`.

- Avatar dots today: `src/Halcyon.Region/CoreModules/World/WorldMap/WorldMapModule.cs`
  (around lines 280-320 and 700-730) lists every `ScenePresence` from
  `Scene.GetAvatars()` with `HasSafePosition` (not deleted, not in transit,
  `Framework/Scenes/ScenePresence.cs` line 853), with no parcel, region or user
  filter, and names each dot with an MD5 of region name and tick count, not the
  agent ID. The live producer keeps that anonymity and adds the opt-outs.
- Parcel flags: `src/Halcyon.Framework/LandData.cs` holds the flags,
  `ObscureMusic` and the land `Bitmap` (64 × 64 cells of 4 m,
  `CoreModules/World/Land/LandObject.cs` line 48); no `SeeAVs` or other parcel
  privacy setting appears anywhere in `src`. **Uncertain**: the flag enums
  themselves come from LibreMetaverse 3.3.0 and were not inspected for a
  privacy bit that Halcyon might set without naming it.
- Region and estate flags are assembled in
  `CoreModules/World/Estate/EstateManagementModule.cs` (around line 1560); none
  concerns maps. A live-map region flag would be new.
- No user-level map privacy setting was found.
- Physics and vehicles: `PrimFlags.Physics` on the root part (as ADR 0038
  records), and the vehicle type is held by the physics actor
  (`SceneObjectPart.SetVehicleType` forwards to `JoltPrim`;
  `src/Halcyon.Physics/Vehicle/VehicleProperties.cs` has `Type`).
  **Uncertain**: there is no public getter on `SceneObjectPart`; the producer
  may need one.
- Particles: `SceneObjectPart.ParticleSystem` holds the packed system bytes
  (line 899). The fields and fixed-point formats used in
  [visibility.md](visibility.md#particles) are the viewer's
  `indra/llmessage/llpartdata.cpp` (`unpack`, `unpackLegacy`).
- Face counts: `SceneObjectPart.GetNumberOfSides` (line 3839) follows the
  viewer's rules for parametric prims but returns 8 for any mesh and 1 for any
  sculpt, so it cannot by itself say which mesh faces exist
  ([visibility.md](visibility.md#which-faces-exist)).
- Notification authentication: Halcyon sends no tile notifications yet
  (`Scene.MarkMapTileTainted` only counts, with a TODO to "tap into Anax server
  mode"); the key model above is the tile server's, `Source/RestApi/RestAPI.cs`
  `Authorized`.
- Texture alpha: whether and how the simulator can decode textures for the
  alpha summary is **not established**; see [visibility.md](visibility.md#texture-summary).

## Producer checklist

A producer MUST:

1. Connect only when the grid has enabled the feature, one connection per
   region, never for a region opted out with "all".
2. Send only the four entity kinds, only visible ones, never attachments, never
   any owner, name, UUID or other identifier, and no appearance for avatars.
3. Apply region, parcel, user and seated opt-outs to every frame and every
   aggregate count, against the true sampled position, treating any flag not yet
   known as opted out.
4. Hide at once; rate-limit updates and re-adds per entity, keeping the latest;
   band avatar altitude.
5. Assign indices at random, per epoch, new on every add, and rotate on
   schedule.
6. Follow every ordering, mode-change and snapshot rule of
   [protocol.md](protocol.md), and never send more than the current control
   allows.
7. With the sprite feature, send the root's full orientation with the motion of
   every frame in which it changed (never limited as appearance), change the
   revision for every appearance and child-pose change, and serve and protect the
   private snapshot as [appearance-snapshot.md](appearance-snapshot.md) requires.
8. Protect the simulation: bounded sampling cost, no blocking on assets or the
   network, discard unsent stale messages instead of queueing them, and heal with
   a snapshot.
