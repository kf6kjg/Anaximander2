# Producer appearance snapshot, version 1.1

Status: Proposed with [ADR 0088](../adr/0088-live-map-orientation-and-the-producer-appearance-snapshot.md),
extending [ADR 0056](../adr/0056-anax-rendered-live-demo-sprites.md). This is the
producer-facing contract for the private endpoint that tells Anaximander what a
live physical object or vehicle looks like, so that a simulator module can be
built without Anaximander in the loop. It belongs to the same version as the
[wire protocol](protocol.md) (1.1) and is the version Halcyon implements
against. Everything below is derived from what Anax's sprite renderer
(`Source/Anaximander/Sprites`, `OBBRenderer.Sprites.cs`, `OBBRenderer.Prims.cs`)
reads and from the stand-in producer (`eng/map-demo/live-host`); no member is
specified that the renderer does not read.

The snapshot is **private**: only Anax reads it, with a key, and nothing in it
ever reaches a subscriber. Subscribers receive only a picture the relay serves
under a random reference ([protocol.md](protocol.md#sprite-feature-bit-1)).

## What it is for

A physical object or vehicle (entity kinds 2 and 3) negotiated under the sprite
feature names an appearance in its state: a `linkset` handle and a `revision`.
The relay hands that pair, with the region's grid coordinates, to Anax when a
subscriber first asks for the picture. Anax then reads this endpoint once, draws
the linkset with the same per-prim path it uses for region tiles and for the 3D
structure bake, and returns a transparent north-facing PNG with its size and
pivot. The picture is drawn with the root at the origin and **no rotation**: the
live [orientation](protocol.md#orientation-records) places and turns it. So the
snapshot is the linkset at rest in its own frame, and it is the same picture for
every pose the object takes.

## Route and authentication

- **Route.** The producer side serves one `GET` endpoint whose URL the operator
  configures at Anax (`ANAX_DEMO_SPRITE_SNAPSHOT_URL` in the demonstration). The
  URL is absolute, `http` or `https` (**https** outside a loopback or private
  network), with no user information, query or fragment. The path is the
  producer's choice (the stand-in uses `/internal/sprites/snapshot`). The
  endpoint is not reachable from subscribers or the public internet.
- **Request.** Anax appends the query `gridX`, `gridY`, `linkset`, `revision`:
  `?gridX=1000&gridY=1000&linkset=<handle>&revision=<revision>`, values as in
  the state that named them, percent-encoded. A plain `GET`, no body. Anax does
  not follow redirects, sends no cookies, and sets no `Accept`. The request has
  no side effects and MUST NOT create or change anything.
- **Authentication.** `Authorization: Bearer <snapshot key>`. The snapshot key is
  its own credential: it MUST differ from the key Anax's own sprite route uses
  (Anax refuses to start with equal keys) and SHOULD differ from the producer's
  relay API key and from every other key. Compare it in constant time. A request
  without it gets `401`; Anax treats that like any failed read (below), so a
  wrong key shows up as sprites that never appear, not as a leak.
- **Deadline.** Reading the snapshot and drawing the picture share 5 s. An
  endpoint should answer within 1 s.

## Response

`200` with a JSON document (the content type is not checked, `application/json`
is expected) of at most **262,144 bytes**. Anax reads it strictly: members use the
names below exactly (case is ignored, so `camelCase` is the form to send), numbers
are JSON numbers, **a member that is not listed is refused** (so a name, an owner
or an id cannot ride along by accident), and nesting is at most 8 levels deep.

```json
{ "parts": [
  { "linkNumber": 1, "position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [0.5, 0.5, 0.5],
    "shape": { "pCode": 9, "pathCurve": 16, "pathBegin": 0, "pathEnd": 0, "pathScaleX": 100, "pathScaleY": 100,
               "pathShearX": 0, "pathShearY": 0, "pathSkew": 0, "pathRadiusOffset": 0, "pathRevolutions": 0,
               "pathTaperX": 0, "pathTaperY": 0, "pathTwist": 0, "pathTwistBegin": 0,
               "profileCurve": 1, "profileBegin": 0, "profileEnd": 0, "profileHollow": 0 },
    "textureEntry": "<base64>" },
  { "linkNumber": 2, "position": [0.75, 1, 0], "rotation": [0, 0, 0, 1], "scale": [6, 12, 2],
    "shape": { "...": "all 19 members" }, "textureEntry": "<base64>",
    "extraParams": "<base64>", "materials": "<base64>" }
] }
```

One part is one prim row of the linkset, with the **database columns' meaning**
(Halcyon's `prims` and `primshapes` tables, as the tile pipeline reads them):

| Member | Type | Meaning |
| --- | --- | --- |
| `linkNumber` | integer 1 to 64 | the prim's link number; unique; exactly one part has 1, the root |
| `position` | 3 numbers | metres. The root is `[0, 0, 0]`. A child's is its offset from the root **in the root's frame** (the `prims` position of a child prim) |
| `rotation` | 4 numbers x, y, z, w | the prim's rotation, a unit quaternion. A child's is **relative to the root** (the `prims` rotation of a child prim). The root's MUST be the identity (each of x, y, z within 1e-4 of 0 and w within 1e-4 of 1, either sign), because the root's whole rotation is the stream's orientation |
| `scale` | 3 numbers | metres, finite and above 0 on every axis |
| `shape` | object | the full `primshapes` shape (below) |
| `textureEntry` | base64 | the `primshapes.Texture` bytes (the viewer's texture entry: every face's texture UUID, colour, glow, material and texture-mapping), not empty |
| `extraParams` | base64, optional | the `primshapes.ExtraParams` bytes: the sculpt or mesh asset (parameter 0x30), render materials (0x80), light (0x20), light image (0x40) and any other parameter, as stored. Absent means none |
| `materials` | base64, optional | the `primshapes.Materials` bytes (legacy materials). Absent means none |

`shape` members, all always sent, with the column's range: `pCode` (MUST be 9,
prim), `pathCurve`, `pathBegin`, `pathEnd`, `pathScaleX`, `pathScaleY`,
`pathShearX`, `pathShearY`, `pathSkew`, `pathRadiusOffset`, `pathRevolutions`,
`pathTaperX`, `pathTaperY`, `pathTwist`, `pathTwistBegin`, `profileCurve`,
`profileBegin`, `profileEnd`, `profileHollow`. Their units are the database's (the
packed bytes and 16-bit values the viewer's network protocol uses). A member left
out reads as 0, which is wrong for several (a box has `pathScaleX` and
`pathScaleY` 100), so a producer sends every one as stored.

### What makes a snapshot invalid

Anax rejects the whole snapshot (and remembers the rejection for its revision)
when: the body is over the limit or is not this JSON; there are no parts or more
than **64**; link numbers are outside 1 to 64 or repeat, or there is not exactly
one link 1, or the root's position is not the origin or its rotation is not the
identity; a vector has the wrong length or is not finite, or a rotation is not a unit
quaternion (squared length within 0.001 of 1); a scale axis is 0 or less; `shape` or `textureEntry` is missing or empty;
a part is a Linden tree, grass or new tree (`pCode` 255, 95 or 111); the linkset
needs more than **8 distinct assets** (textures, sculpts and meshes together) or
more than **8,192 triangles**; or nothing visible remains. A prim whose
`extraParams` do not parse, or whose mesh or sculpt asset is missing, is drawn as
nothing rather than failing the picture.

## Coverage: every prim field the renderers read

The region structure bake (`Source/Anaximander/Tiles3D/Structures`) and the 2D
tile and sprite renderers share one per-prim path. The fields of a prim row they
read, and where the snapshot carries each:

| Prim field | Read for | In the snapshot |
| --- | --- | --- |
| position, group position | placing the prim | `position` (root frame; the group position is the live entity's motion record) |
| rotation, root rotation | placing the prim | `rotation` (child, relative to root); the root's rotation is the live [orientation](protocol.md#orientation-records) |
| scale | size, plant size | `scale` |
| full shape (19 columns, `PCode` included) | the prim's mesh | `shape` |
| texture entry | face textures, colours, glow, alpha, texture mapping; the visibility rules | `textureEntry` |
| extra parameters | sculpt or mesh asset, PBR render-material faces, light and projector parameters | `extraParams` |
| materials | legacy normal and specular maps | `materials` |
| link number | child or root | `linkNumber` |

Fields the bake's input key also covers and that a live linkset deliberately does
not carry, because they are not appearance or are private:

- `UUID`, `SceneGroupID`, `Name`, `RegionUUID`: identity. Never sent. The bake
  uses a prim's id only to index its triangles back to the prim (and in its
  input key); a live sprite needs neither.
- `ObjectFlags`: the tile queries use it to leave out physical and temporary
  prims, which is the opposite of what a live entity is; a phantom prim is drawn
  by the tiles and is part of the snapshot like any other.
- `State`: the Linden plant species byte only. A live linkset never holds a plant.
- Light parameters travel inside `extraParams`; the sprite is drawn without
  scene lights, so whether a live linkset lights its surroundings is a question
  for the later live 3D object work, which may read the same snapshot.

## When the revision must change

`revision` is the producer's version stamp for what this endpoint would answer
for a `linkset`. The producer MUST change it, in the state it sends, whenever any
of these changes for any prim of the linkset:

1. a prim is added, removed or relinked (membership, link numbers, the root);
2. a prim's `shape`, `textureEntry`, `extraParams` or `materials` bytes change
   (including a face colour or texture, a sculpt or mesh swap, a material);
3. a prim's `scale` changes;
4. **a child prim's `position` or `rotation` relative to the root changes** (a
   script that moves or turns a child, an articulated part, a seat that is moved).

It MUST NOT change the revision for the root's own world position or rotation,
velocity, or anything the orientation or motion records carry, and SHOULD NOT for
a change that cannot alter the picture (for example the group's owner or a script
state). A producer SHOULD ignore a child pose that cycles continuously (a spinning
wheel, a flapping part) and keep the revision of a representative pose, because
Anax draws one linkset at most every 15 minutes.

The answer for a given `(linkset, revision)` MUST NOT change: the same pair always
gets the same snapshot, or `404` once the producer no longer holds it. The
producer SHOULD keep the answer to the previous revision for at least one minute,
and MUST answer the **current** revision of every live entity it has sent.

A changed revision travels as an `updated` state and is therefore limited to one
per entity per `state_min_interval_ms` with "keep the latest"
([producer.md](producer.md#state-changes)); orientation, which is not appearance,
is exempt. Anax's admission adds its own limits (below), so a quickly changing
appearance shows a picture that is minutes old and then catches up; nothing is
queued per change.

## Rate limits

Anax's side, which bounds what this endpoint sees from one Anax:

- at most one snapshot read **started** per 10 s in total, per region per minute,
  and per linkset per 15 minutes;
- one read at a time, at most 8 waiting, a newer revision of a linkset replacing
  its older waiting request;
- a result is cached for 15 minutes under `(grid, linkset, revision)`, a rejected
  snapshot too; a failed read is not cached and may be tried again after 1 minute.

The producer's side: it SHOULD answer from data it already holds (a cached
snapshot per live linkset), take no simulator lock that blocks the simulation
thread, and cap the requests it serves at a small number per second regardless of
the key. A request with a wrong key is answered `401` without touching scene
data.

## Errors

| Status | Meaning | Anax's reaction |
| --- | --- | --- |
| `200` | the snapshot | drawn, cached 15 minutes |
| `404`, `410` | the linkset or that revision is gone or never existed | the entity shows its marker fallback; not retried until a new revision |
| `401`, `403`, `429`, `5xx`, a timeout or a connection failure | the producer cannot answer now | treated as a transient failure: not cached, retried no sooner than 1 minute later |
| `200` with an invalid snapshot | see [What makes a snapshot invalid](#what-makes-a-snapshot-invalid) | the rejection is cached for the revision; fix it with a new revision |

## Privacy

The snapshot is the part of the live map with the most to leak, so:

- The producer MUST NOT include, in any member or in any byte of a blob it
  builds: an owner, creator, last owner, group, name, description, any prim,
  object, inventory or script UUID, permissions, sale information, hover text,
  sit or touch text, media, sounds, scripts, or anything about avatars (a seated
  avatar, an attached avatar, an avatar's outfit or body). The only identifiers
  in the document are asset UUIDs inside `textureEntry`, `extraParams` and
  `materials`, which are the content Anax needs to draw it; the producer does not
  add any other.
- Attachments are never entities and never part of a snapshot; an avatar's
  appearance is never sent.
- An entity that is hidden, removed or covered by an opt-out
  ([producer.md](producer.md#opt-outs)) has no snapshot: the endpoint answers
  `404` for it at once, so an opt-out cannot be bypassed by asking for the picture
  directly. The producer answers for exactly the linksets it currently publishes.
- The `linkset` handle MUST NOT be, contain or be derived from a simulator UUID,
  an owner, a name, or the object's position. Use a random value, kept per object
  (it can survive an index rotation, which is how Anax reuses a finished picture;
  it never reaches subscribers, who see a relay-made random reference instead).
  `revision` is a counter or a hash of the snapshot bytes, not a timestamp or a
  count that identifies the object.
- Use `https` and the `Authorization` header only; never put the key in the URL.
- The footprint in the state, `footprint_width_cm` and `footprint_height_cm`, is the
  linkset's own extent at rest (the root's frame, x by y, in whole centimetres
  rounded up), a size hint for drawing before the picture arrives. It is public and
  identifies no one.

## What the stand-in sends

`eng/map-demo/live-host` (`DemoSnapshots.cs`) serves this endpoint for the
simulator-free demonstration with the key from `ANAX_DEMO_SPRITE_SNAPSHOT_KEY`:
box parts (a truck of seven parts, an object of two), a hidden-seat root at the
origin, identity rotations, `shape` with `pCode` 9, `pathCurve` 16, `profileCurve`
1 and `pathScaleX`/`pathScaleY` 100 and no other member, the built-in blank texture
tinted per part as `textureEntry`, and no `extraParams` or `materials`. It is a
subset of this contract, not the contract; `UnitTests` `SpriteTests` pin a
snapshot with every member through Anax's own reader.
