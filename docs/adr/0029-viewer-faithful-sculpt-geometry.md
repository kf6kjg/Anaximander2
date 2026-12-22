# 0029. Render sculpts as bounded, viewer-faithful coarse geometry

- Status: Accepted
- Date: 2026-11-18
- Recorded: 2026-11-18
- Kind: Change
- Implementation: sculpt geometry; checks and independent reviews recorded
- Supersedes: [0026](0026-coarse-prim-meshes-and-depth.md), only its sentence that sculpt and mesh references are omitted until their asset processors exist, for sculpt types 1-4. Mesh references (type 5) are handled by [0030](0030-meshes-materials-and-processed-geometry.md).
- Superseded by: None
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), a sculpt is built on the viewer's finest grid (32 sides) whatever its footprint, or on 8 sides when it is no larger than a cell. The default is this record as written

## Context

[0026](0026-coarse-prim-meshes-and-depth.md) deferred sculpts: a prim whose
ExtraParams reference a sculpt map was omitted. The aim is for sculpts to
render as geometry, without a box fallback, and to stay inside a seconds-per-region
budget. The sculpt map is a JPEG2000 texture whose RGB bytes are coordinates, not
colors. [0027](0027-area-averaged-texture-mips.md) mips and premultiplication
would destroy them, and [0028](0028-decode-textures-as-stored.md) sets how the
map is decoded: managed CoreJ2K, raw components, RGB under alpha 0 intact, and a
damaged or cut stream decodes as stored.

## Decision

Build sculpt geometry from the decoded map with the pinned viewer's rules, not the
managed PrimMesher sculpt adapter, whose differences from the viewer affect
geometry (see the source evidence).

- **Sampling.** Each component is `byte * (1/255) - 0.5` in float. Decoded rows
  are bottom-row-first: viewer grid row 0 samples the bottom image row. Samples
  are integer grid samples. Sphere pinches both poles at the central column. X
  wraps for sphere, cylinder and torus; Y wraps only for torus; other endpoints
  clamp to the last sample. Mirror negates local X; mirror XOR invert reverses
  horizontal sampling. Alpha is never read.
- **Grid and detail.** Grid size follows the viewer's resolution rule for the map
  and aspect, capped at 16 sides (17x17 vertices; at most 330 vertices and 660
  triangles per sculpt). The detail actually built is chosen from the prim's
  projected top-down footprint in output pixels: 4 sides below 32 px, 8 below 64
  px, otherwise 16, never above the viewer-derived grid. Detail is part of the
  cache key. This keeps regions with thousands of small sculpts inside the
  triangle budget of [0026](0026-coarse-prim-meshes-and-depth.md); large sculpts
  are still bounded only by that existing budget.
- **Faces and winding follow the viewer.** Fixed quad pattern, viewer normal
  stitching including pole and seam quirks, one TE face (0), U/V as image rows.
  The default plane, cylinder and torus fixtures are inside-out or face down under
  the viewer's rules and invert flips a surface. The top-down rasterizer draws
  only up-facing triangles, matching the viewer's back-face culling for opaque and
  alpha prims, so a culled surface here is invisible there.
- **Omit, never fall back.** A missing map, wrong asset type, a component count
  other than 3 or 4, sizes outside the decoder limits or under 8x8, a viewer area
  gate failure (the viewer substitutes a placeholder sphere; we omit), degenerate
  or non-finite geometry, type 5 and non-prim shapes omit the prim. Nothing is
  cached as success for a failure and failures are retried. Transport errors and
  deadlines fail the render. A malformed texture entry or invisible face 0 omits the prim before any asset read.
- **Damaged maps.** Under 0028 a cut or damaged map decodes with concealed
  (mid-gray) coordinates and renders as a distorted sculpt rather than being
  omitted. That is consistent with the owner's "as stored" rule; the geometry of
  such a sculpt is not what the creator intended.
- **Caching and ownership.** An in-memory LRU (256 entries) keyed by asset, type,
  mirror, invert and detail shares one flight per key; the last waiter to leave
  cancels it and a later caller starts a fresh flight. Map reads share the raw
  persistence rule of colors (only a live waiter persists) and the texture
  cache's decoder limit. Disposal waits for sculpt flights. Meshes are immutable.
- **Not decided here.** Durable storage of sculpt geometry in the private region
  store. A validated, versioned codec exists (`GeometryCodec`, not wired); wiring
  needs a processor-version bump and is recorded with the mesh geometry store.

## Consequences

Sculpts appear on the map with viewer-matching orientation and flags. Known
limitations, none of which changes omission semantics:

- the prim's own path and profile parameters (curve, cut, hollow, taper) are
  ignored; standard sculpts use defaults, while the viewer applies them to grid
  size, UV range and cap faces;
- for some non-square maps (such as 1:2) the viewer's float accumulation may give
  one more path row than the grid built here;
- the area gate is evaluated on the full 16-side grid and a sculpt that fails it
  is omitted instead of replaced by a placeholder sphere;
- detail thresholds are chosen for roughly 4 px per grid side and are not
  measured against real regions; many large sculpts can still exhaust the
  triangle budget, which aborts that tile by design;
- orientation is anchored to the viewer source and synthetic fixtures, not to a
  real-world sculpt map.

## Evidence

- Pinned viewer `../viewers/phoenix-firestorm` at
  `f0d759899192a4e33269a879aae299b4f1a7c76b`: `indra/llmath/llvolume.cpp`
  (sculpt vertex generation, resolution, quads), `indra/llimage/llimagej2coj.cpp`
  281-296 and `llimagej2ckdu.cpp` 449 (bottom-row-first rows), and the viewer's
  back-face culling. Halcyon's `SculptMesh` agrees on facing.
- [Source evidence](../evidence/upstream-geometry.md), the corrected
  [fixtures](../../tests/fixtures/geometry/README.md) and the
  independent review (a float32 re-derivation
  matched all 112 fixture probes) and mutation checks.
- Pending: fresh-publish service verification of the combined candidate and wiring
  of durable geometry storage.
