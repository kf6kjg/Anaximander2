# Shared visibility definition, version 1.0

Status: Proposed with [ADR 0040](../adr/0040-live-map-wire-protocol.md), revised
after the first review. One
definition of "visible in-world" for the tile renderer and the live map
producer, in portable terms with [vectors](vectors/producer.json) (sections
`faces`, `particles`, `entities`) and [texture entry framing
vectors](vectors/texture-entry.json), so the two cannot drift apart.

## Why

Wherever a map departs from what viewers show, someone can build things that
appear on the map but not in-world: invisible objects arranged to spell words.
Dots carry no shape, but enough invisible physical objects still draw a
message. The reverse failure, a visible object missing from the map, only costs
fidelity. So the rule is asymmetric: **if visibility is uncertain, omit.** This
is the contract of [ADR 0024](../adr/0024-top-down-visibility.md), which says a
live overlay must use the same combined-alpha, invisiprim and
omit-if-uncertain rules.

All arithmetic below is on integers and exact. Colour and alpha bytes are 0 to
255 with 255 opaque.

## Inputs

For each prim face: the texture-entry face (texture UUID, colour RGBA, texture
mapping, repeats, offsets, rotation, legacy material ID, render material ID);
the prim's legacy materials (alpha mode and cutoff per material ID); and the
texture's **summary** (below). For each prim: its particle system. Everything
else about the prim (scale, position, shape) matters only to which faces exist.

### Face colour alpha

The face alpha byte a_f is the byte the texture entry stores, after undoing its
inversion (texture entries store 255 - value for each colour channel). A
simulator holding the alpha as a float A in [0, 1] uses a_f = floor(A × 255),
which is how LibreMetaverse 3.3.0 serializes it (verified: 0.5 stores 127, 0.999
and 0.9999 store 254, only 1.0 stores 255); colour channels likewise. A float
channel outside [0, 1], or NaN, makes the face not count (`colour-out-of-range`),
as the renderer omits such faces (`UnitChannel`); this check comes before step 1 of
[Faces](#faces) (B-09). The product is computed in single precision, `(byte)(A * 255f)`
(B-08). The renderer reads the stored byte back as a_f / 255 in single precision.

### Texture summary

Computed once per texture asset from the **full-resolution** decode of the
stored image, decoded as stored (incomplete data decodes to what it yields, as
a viewer does; [ADR 0028](../adr/0028-decode-textures-as-stored.md)), straight
(unpremultiplied) RGBA:

- `min_alpha`, `max_alpha`: the smallest and largest texel alpha.
- `weighted_rgb`: per channel floor(Σ c·a / Σ a) over all texels (0 when Σ a is
  0). This is the renderer's 1×1 summary.
- `plain_rgb`: per channel floor(Σ c / texel count).

A reduced-resolution decode (a lower discard level) is not conforming, because
averaging raises `min_alpha`. A texture that is missing, cannot be fetched yet,
or fails to decode has no summary.

The built-in blank texture `5748decc-f629-461c-9a36-a35a221fe21f` is opaque
white (summary: one texel 255, 255, 255, 255) and needs no lookup.

## Texture entry framing

A prim whose texture entry fails this check has no visible face (the renderer
omits the whole prim). The entry is a sequence of fields, each a default value of
a fixed width followed by zero or more overrides and a terminating byte 0. The
fields and widths are: texture UUID 16, colour 4, repeat U 4, repeat V 4,
offset U 2, offset V 2, rotation 2, material 1, media 1, glow 1, then optionally
legacy material UUID 16 and render material UUID 16.

- An override is a face mask followed by a value of the field's width. The mask
  is big-endian 7-bit groups, every group but the last with bit 0x80 set; a
  first byte of exactly 0x80 (a leading zero group) is invalid; the mask must
  stay below 2^45 (LibreMetaverse 3.3.0's `MAX_FACES` is 45); masks within a
  field must not share a face bit.
- Every field up to and including media needs its terminator. Glow and the two
  optional fields may end without one only when the entry ends there.
- Nothing may follow the render material field.

Source: `HasValidTextureEntry` in
[OBBRenderer.cs](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).

## Faces

A face **counts** (makes its object visible and contributes colour) only if it
passes every step, in this order. The first failing step is the vector's
`reason`.

1. Texture UUID is not all zeros (`no-texture`).
2. Texture UUID is not one of the known invisible textures (`invisible-texture`):
   - `e97cf410-8e61-7005-ec06-629eba4cd1fb` (legacy invisiprim)
   - `38b86f85-2575-52a9-a531-23108d8da837` (legacy invisiprim)
   - `3a367d1c-bef1-6d43-7595-e88c1e3aadb3` (viewer invisible, Halcyon default alpha layer)
   - `8dcd4a48-2d37-4909-9f78-f7a9eb4ef903` (Halcyon default transparent texture)
3. a_f ≥ 2 (`transparent-face`).
4. Repeats, offsets and rotation are finite (`non-finite-mapping`).
5. Mapping is default (0) or planar (2); spherical (4) and cylindrical (6) are
   not modelled (`unsupported-mapping`).
6. Material: a face named by the prim's PBR extra parameter (`0x80`, Halcyon's storage; ADR 0083) omits the face (`material-pbr`), as does a
   nonzero render (PBR) material ID in the texture entry. A producer reading the render material from the texture entry alone misses every
   Halcyon PBR face. The alpha-mode rules for PBR faces are not yet defined; they go with the producer's PBR work.
   **Tile renderer only, since ADR 0083 (2026-12-18):** the tile renderer draws a `0x80` face from its material instead of
   omitting it, and rules 1 to 4 do not apply to it (the viewer ignores the texture entry's texture, colour, alpha and transforms on a PBR
   face; only rule 5's mapping is read). It still omits the face when its override set is uncertain, its material is missing or not
   Halcyon's canonical document, the material names a normal, metallic-roughness or emissive texture (until ADR 0083's 2026-12-19 amendment), a base colour
   texture is missing or undecodable, a `MASK` cannot pass any texel (`t / 255 × a_F ≥ cutoff` for no byte `t` from 1), or a `BLEND` has
   factor alpha byte 0. `OPAQUE` ignores the texture's alpha entirely. The live producer is unchanged and still omits every PBR face: the
   divergence is on the safe side (the map shows less live than on the tile) until the producer's work defines these rules here.
   A legacy material ID of zero means no material. Otherwise the prim's
   materials must parse (`material-malformed`) and contain the ID
   (`material-missing`). Alpha mode 4 ("default", a viewer sentinel) and modes
   above 4 omit the face (`material-default-mode`, `material-unknown-mode`).
   Mode 2 (mask) with a_f = 255 makes the face a **mask face** with threshold
   t = max(1, cutoff). Modes 0 (none), 1 (blend) and 3 (emissive), and mode 2
   with a_f < 255, are ordinary faces: the viewer blends those with no cutoff,
   and mode 0's "ignore texture alpha" is not trusted.
7. The texture has a summary (`texture-uncertain`).
8. **Every** texel is clearly visible:
   - ordinary face: every texel's combined alpha floor(a_f × a / 255) is at
     least the **live threshold 64**, that is a_f × `min_alpha` ≥ 16320;
   - mask face: `min_alpha` ≥ t (a passing texel is drawn opaque, so the mask
     is its own threshold).

   If instead the renderer could draw some of the face (a_f × `max_alpha` ≥ 510,
   or `max_alpha` ≥ t) the face does not count (`below-live-threshold`). If it
   could not, it is `transparent-texture`.

   The live threshold is **provisional** (owner may revisit). The renderer keeps
   its own rule (combined alpha ≥ 2) because a 2/255 face only contributes a
   2/255 blend to a tile pixel. On the live map the same face would make the
   whole object a full-strength dot, and nothing on the wire says it is nearly
   transparent, so physical prims at alpha 2/255, invisible in-world, could
   spell words on the live layer. 64/255 (25%) is clearly visible in a viewer.
   Vectors: `faces` cases at 63 and 64.

The face colour, per channel, is round(c_f × c_t / 255) = (c_f × c_t + 127) div
255, where c_f is the face colour and c_t is `weighted_rgb` (ordinary) or
`plain_rgb` (mask; every texel passes, and the renderer's mask colour averages
passing texels unweighted).

### Why every texel, not some

The renderer samples each pixel of the face through its UV mapping, so a face
whose visible texels are mapped away (by offsets, repeats or a mesh's UVs)
draws nothing. The producer has no UV sampling. If it counted a face whenever
some texel is visible, one opaque texel moved off the face by an offset would
make an invisible object a dot. Requiring every texel to be visible makes the
result independent of the mapping: whatever part of the texture the face shows
is visible. The cost is that objects visible only through cut-out textures
(fences, foliage) are not live entities. That is fidelity loss, which the
asymmetric rule accepts.

## Which faces exist

Only faces the viewer draws count:

- Parametric prims: faces 0 to n - 1 with n from the viewer's face rules (the
  rules Halcyon's `SceneObjectPart.GetNumberOfSides` implements for box,
  cylinder, prism, sphere, torus, tube and ring).
- Sculpts: face 0, only when the sculpt map has decoded; otherwise none.
- Meshes: the faces present in the mesh asset's high level of detail, only when
  it has decoded; otherwise none. The simulator's "8 faces for any mesh" is not
  enough: a texture entry can make a face that has no geometry opaque.

## Objects

A linkset is visible when at least one face of any of its prims counts, or at
least one of its prims has a visible particle system. A linkset with a texture
entry that fails framing on every prim and no visible particles is invisible.

### Object colour

The mean of the colours of all counted faces of all its prims, each face
weighted equally, per channel (Σ + n div 2) div n, sent as 0x01RRGGBB. No
counted face (visible only through particles): colour 0.

## Particles

A prim's particle system is judged by its particles, never by the emitter prim's
faces. Inputs as the viewer unpacks them (`indra/llmessage/llpartdata.cpp`):
burst part count n (byte), burst rate r and particle maximum age g in 1/256 s
(8.8 fixed point), source maximum age in 1/256 s, flags (interpolate colour
0x01, interpolate scale 0x02), start and end RGBA bytes, start and end scale in
1/32 m (3.5 fixed point), texture UUID, blend source and destination (default
7 and 9 when absent).

It is visible only if all of these hold (the vector's `reason` names the first
that fails):

1. Not expired: with a nonzero source maximum age, less than that time has
   passed since the producer saw this system set (exactly: observed age in ms × 256 <
   source maximum age in 1/256 s × 1000, B-23). The producer cannot know a
   viewer's start time, so it uses its own observation (`expired`).
2. n ≥ 1 and g ≥ 1 (`no-particles`).
3. Alpha: a = start alpha, or max(start, end) with interpolate colour; a ≥ 64,
   the live threshold (`transparent-particles`).
4. Size: s = max(start x, start y), and also the end scale with interpolate
   scale; s ≥ 1 (`zero-size`).
5. Blend factors are each one of 0, 1, 2, 3, 4, 5, 7, 9 (`unknown-blend`), and
   not source 1 (zero) with destination 0 (one), which adds nothing
   (`no-contribution-blend`).
6. Texture: all zeros means the viewer's default particle texture (visible).
   One of the invisible textures fails (`invisible-texture`). Otherwise the
   texture needs a summary (`texture-uncertain`) and a × `max_alpha` ≥ 16320,
   some texel at the live threshold (`transparent-texture`). A particle shows
   its whole texture, so **some** such texel is enough here.
7. Count estimate c ≥ 1 (`no-particles`), where the viewer's rate floor of
   0.01 s gives c = floor(n × g × 100 / 256) when r ≤ 2, and
   c = floor(n × g / r) otherwise; c saturates at 65535.

The summary of one system: count c, colour 0x01 and the start RGB, alpha a,
size_cm = min(400, (s × 100 + 16) div 32). Several visible systems in one
linkset combine as: count Σ c (saturating), colour the count-weighted mean per
channel, (Σ channel × c + C div 2) div C with C = Σ c, alpha the largest,
size the largest.

## Avatars

Every avatar candidate is visible: viewers' maps and minimaps show every agent
whatever its appearance, and the live map only lifts those dots. Avatars are
subject to the opt-outs in [producer.md](producer.md#opt-outs), and carry no
appearance.

## Relationship to the renderer

Same rules (the renderer omits exactly these faces before or while sampling):
steps 1 to 7 above and texture-entry framing, from `InvisibleTextureIds`,
`GetFaceTextureAsync`, `AllMeshFacesInvisible` and `HasValidTextureEntry` in
[OBBRenderer.cs](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
`PrimMaterials.Resolve` in
[MaterialLookup.cs](../../Source/Anaximander/Texture/MaterialLookup.cs) and
`SurfaceRasterizer.InvisibleAlpha` (1). The integer forms are exact: for every
pair of a stored face alpha byte (decoded by LibreMetaverse 3.3.0) and a texel
alpha byte, the renderer's single-precision `(byte)(a_f/255f × a) > 1` equals
a_f × a ≥ 510, `a_f/255f ≤ 1/255f` equals a_f ≤ 1, and `a_f/255f ≥ 0.999f`
equals a_f = 255 (all 65,536 pairs checked, 2026-11-29).

Stricter here: step 8. The renderer draws a face wherever any sampled texel is
visible (`FaceTextureSampler.IsInvisible` is false if any retained mip texel's
product exceeds 1); the producer counts it only when every texel reaches the
live threshold. So a face that counts passes the renderer's visibility rules
wherever it is mapped, and a face the renderer's visibility rules omit never
counts. (The renderer can still leave out a counted face for geometric reasons
(back-facing triangles, its triangle share, region bounds); those are not
visibility rules.) The vectors record both: `counts` and `renderer_may_draw`,
with counts implying renderer_may_draw.

Not shared, deliberately:

- Terrain depth, water fog, geometry fidelity, triangle budgets, the altitude
  and scale filters: they shape the top-down picture, not whether a thing is
  there. A buried or high physical object is still a dot.
- [ADR 0038](../adr/0038-exclude-moving-prims-by-real-flags.md)'s moving-prim
  exclusion: physical and temporary objects are left off tiles because they
  move. Physical ones are live entities; temporary non-physical ones are on
  neither; non-physical emitters can be on both.
- Plants (ADR 0039) are never physical and never live entities.

Known gaps: glow on an otherwise invisible face, and emissive or "none" alpha
modes that make a viewer draw more than the combined alpha says, are treated as
invisible (fidelity loss only). The tile renderer works from persisted state; the
producer sees the live scene, so a script that keeps an object invisible except
when it is saved cannot fool the live layer.

## Renderer cross-check

Proposed, not implemented (it touches renderer test files, outside this
specification's change): a unit test, for example
`Source/UnitTests/Rendering/LiveVisibilityVectorTests.cs`, that reads
`docs/live-map/vectors/producer.json` and for each `faces` case builds a
LibreMetaverse texture-entry face from the case, a `Texture` from its texels
with `Texture.FromRgba`, and the material resolution, then checks:

- `renderer_may_draw` false: the renderer omits the face (a one-prim render as in
  `VisibilityTests` leaves the terrain pixel, or the face sampler is invisible);
- `counts` true: `new FaceTextureSampler(texture, face).IsInvisible` is false and
  no static omission applies. The renderer tests area-averaged mip texels
  (`TextureMipBuilder.Quantize` floors each cell's alpha), so a texture whose
  texels sit exactly at a threshold can floor one below it on a
  non-power-of-two size; the test uses power-of-two texel sets, or a tolerance
  of one;
- and the reverse direction for every case, so a renderer change that alters a
  shared rule fails the test until this document and its vectors change with it.

`UnitTests` already constructs `FaceTextureSampler` directly
(`Source/UnitTests/Plants/PlantMaskCutoffTests.cs`), so the cost is one test
file and fixture helpers that already exist. The texture-entry framing vectors
can be checked the same way against `HasValidTextureEntry` through a one-prim
render.
