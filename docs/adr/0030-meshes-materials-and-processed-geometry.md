# 0030. Render high-LOD meshes and alpha-mask materials; store processed geometry

- Status: Accepted
- Date: 2026-11-18
- Recorded: 2026-11-18
- Kind: Change
- Implementation: meshes, materials and processed geometry; checks and independent reviews recorded
- Supersedes: [0026](0026-coarse-prim-meshes-and-depth.md), only the omission of mesh references (sculpt type 5) that remained after [0029](0029-viewer-faithful-sculpt-geometry.md)
- Superseded by: in part, [0083](0083-pbr-materials.md): the source of a PBR identity (now the prim's `0x80` extra parameter, not the texture entry's
  render-material field) and "only a legacy material is interpreted" (a PBR material is read, and its face omitted until drawn); and [0092](0092-animated-objects-as-a-still-frame.md): the omission of rigged and skinned meshes, and for the meshes of an animated object the output cap and
  the simplification
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the 8,192-triangle and 16,384-vertex output caps and the region's share of 131,072 asset triangles do not apply; every input bound stays. The default is this record as written

Refines [0025](0025-private-processed-region-store.md) (new entry kinds, processor version 4) and
[0027](0027-area-averaged-texture-mips.md) (source-texel mask variants beside the color mips) without
changing their decisions.

## Context

Mesh prims were omitted and an alpha-masked texture was shown with its averaged alpha, which hides
cut-outs: a fence texture is mostly clear, so its mean alpha says nothing about which texels the
viewer draws. Mesh assets are untrusted, compressed binary LLSD, a new parser surface. The scope is
the high LOD only, simplified here, with undecodable or uncertain geometry omitted, never
boxed, and alpha-mask coverage taken from source texels, not averaged alpha. Assets are immutable by
UUID, so processed results can be stored with the region.

## Decision

### Meshes

- **Asset.** Sculpt type 5, asset type 49, binary LLSD header, zlib-compressed `high_lod` block.
  Only the high LOD is read; a mesh with none is omitted. Rigged or skinned meshes, position domains
  outside about +-0.5001, version above 999 and anything that does not parse are omitted.
- **Viewer-faithful reading.** The zlib block must reach its end marker (the viewer's `unzip_llsd`
  fails a truncated block, so a mesh cut short is not drawn); trailing bytes after the zlib stream and
  after the LLSD array are ignored as the viewer does. The face array slot is the texture-entry face;
  an empty `TriangleList` slot is skipped and keeps its ordinal; empty `Normal` and `TexCoord0` buffers
  are absent. Positions and normals use the viewer's 16-bit quantization; native bottom-origin V is
  converted to image rows exactly once, at the adapter. Mirror and invert are applied per prim
  instance after loading, so one cached base mesh serves every flag combination.
- **Bounds.** One immutable limits record (injectable lower values) bounds compressed bytes, inflated
  bytes, LLSD tokens, nesting, slot and vertex and triangle counts and operations, with checked
  arithmetic before allocation and cancellation inside inflate, scanning, decoding and
  simplification. Untrusted size never reaches an allocation unchecked.
- **Simplification.** Only exact simplification: a vertex is collapsed only inside a patch with one
  plane, one affine UV field and constant encoded normals, with locked boundaries, seams and face
  edges, a single closed fan, the link condition and strictly positive replacement triangles, all
  proven in exact integer arithmetic. Output is deterministic. Work is charged to a budget including
  incidence scans; hub vertices above the local fan cap are skipped. The target is chosen from the
  projected footprint (64, 256, 1024 or 8192 triangles below 32, 128 and 512 px and above) and is part of the cache
  key; a mesh that cannot be brought under 16,384 vertices and 8,192 triangles by exact collapse is
  omitted (curved meshes are never approximated).
- **Normals.** Absent or non-unit normals are published as zero normals, and faces that need normals
  (planar mapping) are then omitted.
- **Cache.** Mesh and sculpt geometry share one bounded LRU keyed by asset, type, flags (sculpt) or
  detail (mesh); in-flight sharing per key; the last waiter to leave cancels the flight; failures are
  never memoized; raw persistence only for a live waiter; the shared decoder semaphore; disposal
  drains every flight. A render keeps a render-local negative set so identical omitted meshes are
  read, parsed and logged once per render (nothing persisted, nothing carried over).
- **Region budget.** Sculpt and mesh prims together may count at most half of the rasterizer's
  triangle budget (131,072 triangles) per render, counted in prim order like the rasterizer's own
  pre-check; a prim that would pass the share is omitted deterministically (one warning) instead of
  aborting the tile. Parametric prims are not counted; the pixel-test budget is not covered.

### Materials

- Only a legacy material (`face.MaterialID` through the `Materials` blob, a bounded protobuf-compatible
  reader checked against Halcyon's serialization) is interpreted, resolved once per prim and only if
  a face references it, for every prim kind through one face-texture function.
- **Alpha mask.** Coverage is the fraction of the original decoded source texels whose alpha passes
  the cutoff (equality passes; alpha 0 never passes; effective threshold max(1, cutoff)). The variant
  is an exact-area RGBA mip chain over those texels (passing texels opaque, failing texels clear with
  no RGB) with the same dimensions as the color chain, built from a full-resolution decode under
  [0028](0028-decode-textures-as-stored.md). Averaged alpha is never used for a mask.
- **Combined alpha.** None, blend and emissive modes, and a mask-mode face whose texture-entry alpha is
  below 0.999, render as ordinary combined alpha (the viewer draws such a mask face as a blend pass).
  Default mode (4), modes above 4, a nonzero PBR identity, an unknown legacy id and a missing or
  malformed blob omit the face (ADR 0024).
- Variants are keyed by asset and threshold byte, bounded LRU, in-flight sharing, one decode per
  distinct cutoff.

### Processed store

Entry kinds 2 (sculpt group), 3 (mesh group) and 4 (mask group) join kind 1 (color summary); each is
keyed by asset id and holds every variant of that asset the last completed render used (sculpt:
type, flags, sides; mesh: detail tier; mask: threshold), each variant in its existing validated codec
(AXGM, MeshGeometryPayload, AXMK) inside a group framing (AXSG v1, AXMG v1). Processor version 3 becomes 4.
Only values used by a successfully completed render register; late reads, cancelled or failed
renders, failures and omissions never do, and nothing commits before the tile and lookup are
published. A request consults the loaded groups for exactly the requested variant (absent = miss)
before any upstream read. Any invalid entry discards the whole loaded file with a warning, and the
region recomputes and rewrites it. A group that cannot be encoded within its bounds is dropped whole;
if the file would exceed the store's limits, geometry and mask groups are dropped largest-first (colors
are never dropped by this rule) so the commit is never lost.

## Consequences

Meshes appear (high LOD, planar-simplified) and cut-outs follow the texture's real coverage; restarts pay mostly for
rasterization. Owner-visible limits:

- curved meshes above 8,192 triangles or 16,384 vertices after cleanup are omitted entirely;
- in a region whose sculpts and meshes need more than the share, later asset prims (database order)
  are omitted; the pixel-test budget can still abort a tile for dense curved meshes at huge footprints;
- deliberate differences from the viewer: position domains outside +-0.5001 and rigged meshes are omitted,
  more than 8 slots and duplicate keys are rejected, marker leniency and real-typed offsets or versions differ,
  unknown legacy material ids are omitted (the viewer draws them unmaterialed), none and emissive modes under-draw (the viewer
  draws them opaque), the cutoff is a source-texel model (the viewer compares a float cutoff against GPU-filtered
  alpha), and a face is drawn as a blend, not a mask, when its texture-entry alpha is below 0.999;
- a mesh group whose encoded size passes the store's 1 MiB value cap (a curved mesh is not reduced by the advisory tier target, so two tiers of a maximum-size mesh can exceed it) is dropped whole and recomputed on every restart;
- a region file that would pass 32 MiB drops whole geometry groups until it fits (they recompute next restart);
  a file whose color summaries alone are too large still fails to commit (unchanged);
- the cache is count-bounded (256 entries) and a mask load re-decodes the asset per distinct cutoff.

Nothing here was run against real Halcyon meshes or materials, and no published-service test renders
a sculpt, mesh or mask face; the synthetic fixtures establish local contracts only.

## Evidence

- Pinned viewer `../viewers/phoenix-firestorm` at `f0d759899192a4e33269a879aae299b4f1a7c76b`:
  `indra/llcommon/llsdserialize.cpp` (`unzip_llsd` end-of-stream rule), `indra/newview/llmeshrepository.cpp`
  (high LOD selection), `indra/llmath/llvolume.cpp` (`unpackVolumeFaces`, empty slots and buffers, mirror and
  invert), `indra/newview/llvovolume.cpp` (alpha pass selection and cutoff), `deferred/materialF.glsl`.
  Halcyon `OpenSim/Framework/RenderMaterials.cs` (fields 19 and 20).
- [Contract](../evidence/mesh-and-material-limits.md).
- Pending: any follow-up from the final integration run and from real Halcyon assets.
