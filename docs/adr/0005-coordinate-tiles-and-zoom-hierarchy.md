# 0005. Coordinate tiles and zoom hierarchy

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: `e7f514e`, 2017-01-07; `e283198`, 2017-01-08 (author dates)
- Implementation: Source observed at `cb1b245`; no tile generation executed
- Supersedes: None
- Superseded by: [0017](0017-skia-ownership-and-png-zoom-caches.md), only the internal TIFF cache choice; public contracts retained

## Context

Consumers need coordinate-addressable region tiles and progressively wider map
views. Partial regeneration must preserve other quadrants. Why the public naming
scheme itself was originally selected is not established by the inspected history.

## Decision

Record the existing convention: default public name
`map-{Z}-{X}-{Y}-objects.jpg`, configurable JPEG/PNG extension and name format,
with a separate `ocean` tile. Base zoom is 1, default size 256 pixels, highest
zoom 8. Zoom Z spans 2^(Z-1) regions per axis and uses aligned grid coordinates
for its origin. Each ancestor combines four child quadrants and reduces to the
configured tile size. Image Y points down; grid Y points up.

Write `by_uuid/<guid>` text containing `X,Y` for base region lookup and later
offline coordinate recovery. Server mode stores full-resolution intermediate
supertile images as `raw/<Z>-<X>-<Y>.tiff`; these preserve untouched quadrants
during partial updates. Batch mode does not need that intermediate cache.

## Consequences

Public coordinates, naming and Y orientation are compatibility boundaries.
Internal TIFF is rebuildable cache, distinct from public tiles and grid persistence.
The `e283198` message reports BMP color changes during manual edits and TIFF
stability: this is documented author reasoning, not a comparison reproduced here.
`4698051` explicitly limits raw operations to server mode because only it performs
partial updates. Safe format migration must preserve that function and avoid
deleting public tiles. Existing writes/cleanup are not claimed atomic or failure-safe.

## Evidence

- [Constants](../../Source/Anaximander/Constants.cs),
  [writer](../../Source/Anaximander/FileIO/TileImageWriter.cs),
  [tree](../../Source/Anaximander/TileZooming/TileTreeNode.cs),
  [zoom composition](../../Source/Anaximander/TileZooming/SuperTileGenerator.cs), at `cb1b245`.
- `git show e7f514e` (2017-01-07): supertile implementation;
  `git show e283198` (2017-01-08): full-resolution cache and sibling preservation,
  historical writer path `Source/Anaximander/TileMapping/TileImageWriter.cs`;
  `git show 4698051` (2017-01-12): server-only raw operations.
