# 0088. Live-map orientation and the producer appearance snapshot

- Status: Accepted (settled with the owner's notes on precision and interpolation, 2026-12-20)
- Date: 2026-12-20
- Recorded: 2026-12-20
- Kind: Change
- Historical evidence: Not applicable
- Implementation: Protocol 1.1. `Source/LiveMap/Orientation.cs` (the encoding, `OrientationBlob`), `Messages.cs` (`Frame.Orientation`, field 9 `root_yaw`
  removed and reserved), `EntityRules.cs`, `StreamModel.cs` (the frame rules), `Protocol.cs` (`MinorVersion` 1); the relay
  (`RegionHub.cs`, `StreamBuilder.cs`, `SubscriberConnection.cs`, `ProducerConnection.cs`); the stand-in (`SyntheticWorld.cs` vehicles pitch and
  roll, `ProducerEngine.cs`, `Sample.cs`, `StandInProducer.cs`); the demonstration (`eng/map-demo/live-wire.js`, `live-subscriber.js`,
  `live-host/`); the Anax snapshot reader (`Sprites/SpriteSnapshot.cs` requires an unrotated root, `SpriteHost.Json` is the one reader). The vectors
  (`docs/live-map/vectors/*.json`, with the new `orientation.json`) come from `eng/live-map/generate_vectors.py`. Documents:
  [protocol.md](../live-map/protocol.md) 1.1, [producer.md](../live-map/producer.md), [appearance-snapshot.md](../live-map/appearance-snapshot.md),
  [live-map.proto](../live-map/live-map.proto). Container-free tests only; no Halcyon producer exists and nothing was run against a simulator or an
  operator grid
- Extends: [0040](0040-live-map-wire-protocol.md), [0056](0056-anax-rendered-live-demo-sprites.md)
- Supersedes: None
- Superseded by: None

## Context

[0056](0056-anax-rendered-live-demo-sprites.md) gave physical objects and vehicles a picture and sent the object's heading as `root_yaw`, a
quarter of a byte in 1/256 turn. That is enough to turn a flat sprite on the 2D map and no more. The live 3D objects work needs the
whole rotation of the root prim (a car on a slope, a boat rolling, a plane banking), and it needs the producer's side of the appearance contract to
be written down, because the Halcyon module is built from these documents and nothing yet states what the private snapshot must carry, when its
revision must change, or what it must never contain. No Halcyon producer is deployed, and the sprite fields themselves had only ever been a
negotiated demonstration extension that protocol 1.0 never defined, so no compatibility path is needed.

Constraints that shaped the choice: appearance is rate-limited by `state_min_interval_ms` (a script flickering a texture must cost one message a
second), but a vehicle that is turning is pose, and must follow every frame; the 3D page interpolates position by velocity and the owner accepts
visible snapping of orientation ("this is a map, not a simulation renderer"), so wire volume decides the precision; the same snapshot serves the
2D sprite and the later 3D model.

## Decision

**Orientation is its own per-frame blob, `Frame.orientation` (field 8), 5 bytes per record: index u16 and a 24-bit code.** An entity carries
one exactly when its state names an appearance (physical objects and vehicles under the sprite feature, bit 1); avatars, emitters and objects
without an appearance carry none, and a record for one is a violation. It rides with motion: a delta has a record only for an entity whose code
changed, plus one whenever an entity gains an appearance, so a vehicle at a constant attitude costs nothing, and it is **not** subject to
`state_min_interval_ms`, which limits states only. A snapshot has a record for exactly the entities with an appearance. The relay forwards it
with the same coalescing, kind-filter and stale rules as motion, and drops it for a subscriber that did not negotiate the feature.

**Encoding: 24-bit "smallest three".** The largest component of the unit quaternion is dropped and made nonnegative by negating the whole
quaternion (the **canonical sign**); the other three are stored as 7-bit steps of 1/(63 sqrt 2), `q + 63`, in ascending component order, with the
dropped component's index in the low two bits. The decoder rebuilds the dropped component and renormalizes. A non-finite component or a length
below 1e-6 encodes as the identity (`0x3F7EFF`); a non-unit input is normalized. Bit 23 and a stored 127 are invalid.

**Precision and volume.** The worst error over 100,000 deterministic random rotations is **1.958 degrees**, the mean 0.685 degrees (the vector
file `orientation.json` records both and the tests bound them). That is 40 bits (5 bytes) per changed oriented entity per frame including the
index, against 88 bits (11 bytes) for its layout 1 motion record, and none when nothing changed. Alternatives, measured the same way with
a throwaway script over the same kind of random rotations: a 16-bit form (two bits for the dropped component and 5, 5 and 4 bits for the kept
ones) saves 1 byte per record but errs by up to 12.1 degrees (4.2 on average), far worse than the 1/256 turn (1.4 degrees) heading the 2D sprites
had; a 32-bit form (10 bits per component) errs by at most 0.22 degrees and costs 1 more byte for precision the owner does not need. With tens of
oriented objects per region the absolute difference is a few hundred bytes per second, so the choice rests on the 2D heading staying as good as
before and not on byte counts. Other placements were rejected: an
entity-state field is rate-limited as appearance (at most once a second) and would make a vehicle turn in steps of a second; a new motion layout
would put 3 more bytes on every record of every kind, tie orientation to the layout and epoch, and change the meaning of motion behind a feature
bit.

**Interpolation.** Subscribers MAY interpolate orientation between records with slerp or nlerp. With the canonical sign two consecutive codes of a
smoothly turning object can decode with opposite signs, so a subscriber MUST flip one when the dot product is negative to blend the short way.
The protocol does not require interpolation and defines no extrapolation. The 2D demonstration and the stand-in only decode; blending on the 3D page
is later work.

**Map heading.** The 2D layer derives the heading as the clockwise angle from north of the rotated +X axis (the rotated +Y axis within about 6
degrees of vertical), identity 0, so a counterclockwise yaw of θ is heading -θ. `live-wire.js` and `Orientation.HeadingTurns` implement it and the
vectors list the heading of each case.

**The appearance snapshot's root is unrotated.** The orientation is the root's whole rotation, so the snapshot's root row MUST have the identity
rotation and a child's rotation is relative to the root (the database's meaning). `SpriteSnapshot.ToPrims` rejects a rotated root (either sign of
identity is accepted); the old test that composed children by the root rotation became a rejection test. The picture is therefore the same for
every pose.

**The snapshot contract** is [appearance-snapshot.md](../live-map/appearance-snapshot.md), derived only from what the renderer reads and the
stand-in sends: the route and bearer key (separate from the render key), the request (`gridX`, `gridY`, `linkset`, `revision`), the response (at
most 256 KiB, 64 parts, link numbers 1 to 64, one root at the origin, `shape` in full, `textureEntry` not empty, `extraParams` and `materials`
optional, no member the contract does not name), the 8 asset and 8,192 triangle bounds, Anax's admission limits (one start per 10 s globally, one per
minute per region, one per 15 minutes per linkset, cached 15 minutes, a failed read retried after a minute), the errors (404 and 410 are gone,
anything else transient, an invalid snapshot is cached), the rule for when `revision` MUST change (any shape, texture entry, extra parameter,
material, scale or membership change **and any child prim's position or rotation relative to the root**, never the root's world pose), the
requirement that a revision's answer never changes, and the privacy rules (no owner, creator, name, UUID, permission, avatar or attachment
data; the endpoint answers 404 for an entity that is hidden, removed or opted out; the linkset handle is random and never a simulator UUID).

**Version: 1.0 becomes 1.1, a minor.** [ADR 0040](0040-live-map-wire-protocol.md)'s rule is that a minor only adds fields, messages or values
behind a feature bit. Everything here is a new field (`Frame.orientation`) and new data behind bit 1, which 1.0 left undefined; nothing existing
changes meaning, and a peer that negotiates no feature sees the 1.0 bytes. The sprite fields never appeared in a 1.0 document, so replacing
`root_yaw` (field 9, now `reserved`, never reused) breaks no deployed peer. Hellos send `minor_version` 1; receivers still accept 0 and larger
values. The documents are marked 1.1, the version Halcyon implements against.

**Coverage for the structure bake.** The bake's input key writes every field of a prim row (`StructureInputKey.WritePrim`); the per-prim path
reads Position, Rotation, RootRotation, Scale, the 19 shape columns, Texture, ExtraParams and Materials, and the query's filters read ObjectFlags,
PCode and the size rule. The snapshot carries every field the bake reads for drawing: position, rotation (child relative to root; the root's is
the orientation), scale, `shape` with all 19 columns and `PCode`, `textureEntry`, `extraParams`, `materials` and the link number. It does not carry,
by decision: `UUID`, `SceneGroupID`, `Name` and `RegionUUID` (identity; the live model has no use for them); `ObjectFlags` (the tile queries use it to
exclude physical and temporary prims, which is what live entities are, and phantom is drawn like any prim); `State` (the plant species byte; a live
linkset holds no Linden plant and the renderer rejects one). The stand-in sends a subset (box shapes with five shape columns, identity child
rotations, no `extraParams` or `materials`); a unit test sends every member through Anax's own reader and checks that each arrives as the
prim fields above.

## Consequences

- A Halcyon producer implements one pose blob and one private endpoint from stated rules; the 3D page can later read the full rotation without a
  protocol change, and the 2D layer keeps its heading.
- Orientation costs 5 bytes only in a frame where an object's code changed; a turning vehicle at 5 fps adds about 25 bytes a second.
- The 24-bit code is lossy by up to 1.96 degrees, so a vehicle that creeps below that does not change its code: on purpose.
- A fixed 24-bit form cannot grow precision later without a new feature bit.
- Tying the revision to child poses means an articulated linkset can churn revisions; the contract tells producers to hold a representative pose,
  and Anax's per-linkset limit of one render per 15 minutes bounds the cost.
- The 0056 text that names `root_yaw` as the advertised feature stays as a record of that decision; this record replaces it.

## Open for the 3D page

- Orientation interpolation on the 3D page (slerp or nlerp with the sign flip, specified here; not built).
- The route and capability bit by which the 3D page obtains a model of the linkset; this record specifies only the picture's snapshot.
- Whether a live linkset's light parameter (inside `extraParams`) lights the scene; the sprite renderer draws without scene lights.
- Verification against Halcyon: the meaning of the prim columns is the one the tile pipeline reads; nothing was checked in a simulator.
- `eng/demo.py`'s static allow list is unchanged; the new browser code lives in the existing `live-wire.js`.

## Evidence

- `eng/live-map/generate_vectors.py --check` reproduces every vector file byte for byte; the measured error is in
  `docs/live-map/vectors/orientation.json` (`measured`: 1.958 maximum, 0.685 mean, 100,000 samples).
- C# tests: `Source/LiveMap.Tests` (`OrientationTests`, the replay of every wire, session and relay vector, `RuleTests`), `Source/LiveMap.Relay.Tests`
  (`SpriteEndpointTests`: orientation reaches a subscriber with the sprite feature beside a reference and never the linkset, none without the feature,
  an avatar's orientation closes the producer) and `Source/UnitTests` (`SpriteTests`: unrotated root, every contract member). The demonstration's
  `eng/map-demo/live-subscriber.test.js` replays the subscriber sessions with the orientation records.
- Checks and counts at the time of writing are in the commit message of this change.
