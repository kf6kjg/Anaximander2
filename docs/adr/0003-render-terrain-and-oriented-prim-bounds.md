# 0003. Render terrain and oriented prim bounds

- Status: Superseded by 0026 (prim geometry and renderer selection)
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: `6da8c14`, 2017-01-01; `eba8bdb`, 2017-05-21 (author dates)
- Implementation: Source observed at `cb1b245`; no rendered baseline captured
- Supersedes: None
- Superseded by: [0026](0026-coarse-prim-meshes-and-depth.md), oriented-bounds prim geometry and renderer selection; historical reasoning and terrain/coordinate contracts remain recorded here; [0065](0065-viewer-terrain-composition-and-detail-textures.md), only the terrain colouring with environments enabled (the viewer's composition and detail textures); the classic path keeps the colouring recorded here

## Context

The cartographer renders terrain and structures from persisted data. The current
renderer is an oriented bounding box (OBB) approximation, not a full viewer scene
renderer. The prim-rendering commit says it derives from the author's Halcyon
patch, but does not explain why OBB was preferred to other rendering algorithms.

## Decision

Record the existing approach: blend terrain colors from terrain texture averages,
elevation settings and water, then draw sorted faces of rotated prim bounds using
texture-entry color/alpha and texture averages. Root/child world transforms,
size/altitude/flag/PCode filters and adjacent-region prims affect the picture.

`TileGenerator` selects OBB rendering, with a flat renderer for ocean/constant
tiles; unknown configured renderers currently fall back to OBB. The default OBB
selection was explicitly added in `eba8bdb`. GDI+ Bitmap/Graphics and DirectBitmap
are the current backend, not a requirement to retain GDI+ during the port.

## Consequences

The result approximates visible shapes and texture color rather than rendering
full meshes or surface detail. This is an assessment of the algorithm. Geometry,
orientation, alpha and filters must be characterized before replacing its image
backend. A package/compiler port alone cannot prove visual compatibility; no
pixel comparison was run here. Historical alternatives and their rejection are unknown.

## Evidence

- [OBB renderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
  [tile generator](../../Source/Anaximander/Renderers/TileGenerator.cs),
  [prim transforms](../../Source/DataReader/Entities/Prim.cs),
  [adjacent prim reads](../../Source/DataReader/Entities/Region.cs), at `cb1b245`.
- `git show 6da8c14` (2017-01-01), historical path
  `Source/Anaximander/PrimDrawing/PrimColoredOBBRenderer.cs`;
  `git show eba8bdb` (2017-05-21), renderer selection/default and sample change.

### Additional author evidence recorded 2026-11-13

The author recalled that producing better tiles than the region servers, enabling
theming, rendering quickly and working without an online region motivated doing
the rendering in Anax. This explains the application-owned base renderer. It does
not establish why OBB specifically was selected, nor prove that all theming or
offline behavior has been characterized in this checkout. Source-derived unknowns
above remain scoped to those narrower algorithm choices.

In a further clarification on the same day, the author supplied the specific OBB
rationale: it was a "better than nothing" placeholder until a much better renderer
could be worked out. That resolves the algorithm-motivation unknown above through
retrospective testimony. It does not select a replacement algorithm or put a new
renderer in this modernization's scope; preserving OBB behavior during the backend
port remains useful while a future rendering decision can deliberately replace it.
