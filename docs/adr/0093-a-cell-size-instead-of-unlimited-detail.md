# 0093. A cell size instead of "unlimited" detail

- Status: Accepted
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Detail/DetailCell.cs`, `MapTileInfoOptions.DetailCellSize` with its binding and validation, `Texture/TextureCache.Sharp.cs` and `TextureFootprint.cs` (new),
  `ParametricMesher.NeedsFinest` and its finest mesh, `SculptMesher.SidesForCell`, `PrimPass.Cell`, `StructureLimits.MarginFor`, `StructureBake.BakeParent`,
  `RegionStructureBaker`, `RegionTilesetOutput`, the reuse record in `ProcessedRegionStore`, `Tileset.VersionFor`. Synthetic regions only: not run on a grid, not
  loaded in the 3D page. Amended 2026-12-22 (auto's margin at 4 and 8 m): `StructureLimits.MarginFor`, `RegionStructureBaker.WideKey`
- Extends: [0026](0026-coarse-prim-meshes-and-depth.md) (more sides for a round prim) and [0027](0027-area-averaged-texture-mips.md) (finer levels, and a cell's mean instead of one
  texel), both only when a size is asked for; [0029](0029-viewer-faithful-sculpt-geometry.md), [0060](0060-structure-mesh-in-3d-tiles.md) and
  [0063](0063-textured-lit-structures-and-traced-shadows.md) (voxel, margin and parents' cells at each size)
- Supersedes: [0091](0091-unlimited-detail.md) in part: the setting `DetailLimits` and its two values, the reuse rule, and the rows of its table named below. What the budgets are, what
  lifting them means and the memory gate stand
- Superseded by: None

## Context

ADR 0091 added `DetailLimits = standard | unlimited` (`be40f2cb`, never released). The owner, 2026-12-22: "I wouldn't call it unlimited as it still has limits of resolution. Maybe
auto vs numbers that specify the resolution of the cell size in meters". The bake already had the sizes: a region past its budget is baked again with voxels twice as large, from
0.25 m to 8 m (0060).

ADR 0091 also recorded what "unlimited" still drew coarser than 0.25 m: a circle had 12 sides (0026) and a picture 32 texels a side (0027). The owner agreed the same day that both
follow the cell size when one is given.

## Decision

**One setting.** `[MapTileInfo] DetailCellSize` is `auto` (the default, in any case) or a size in metres out of 0.25, 0.5, 1, 2, 4 and 8. TOML may give the size as a number or as
text; the environment and the command line give text. Numbers are read with a decimal point whatever the culture. Anything else fails validation, and the message lists the values.
The value is logged at start. `DetailLimits` is gone without an alias: it is an unknown key.

**`auto`** is ADR 0091's `standard`: the same bytes, names and keys, but for the regions of the amendment below.

**A size is exact.** Every region's 3D structures are baked at that voxel, never finer for a light region and never coarser for a heavy one, and the budgets of 0091's table are lifted
in 2D and 3D, behind its memory gate. A structure that cannot be baked at the size, because an array cannot be longer, is left out with a warning, not made coarser.

### What a size does in 3D

| Part | At a cell of *c* metres |
| --- | --- |
| Voxel, atlas texel, simplification tolerance, transfer cage, support and seam band | *c*, *c*, *c*/2, and as many voxels as at 0.25 m |
| Parents | *c* doubled per zoom, as 0.25 m is; past an array's length a parent's cell doubles, with a warning |
| Geometric error | None at 0.25 m, else 3 *c* for a region and 3 times its cell for a parent, as a coarsened tile already publishes; a node's published error is still the largest of this, its zoom's and its children's |
| Margin read round a region | The larger of 8 m and 8 *c*; since the review of [0097](0097-ground-hugging-surfaces-painted-into-the-ground.md) prims are read 9, 11 and 15 m out at 0.5, 1 and 2 m, in `auto` too. Two neighbours bake the four voxels on each side of their edge alike, and at 4 and 8 m those reach past 8 m |
| Region edges | Neighbours meet bit for bit at every size, and so do their parents |
| Pane threshold (0.25 m), terrain drape (0.25 m, 0067), terrain mesh, plants, water | Unchanged: they belong to the ground or are models of their own |

Sizes under 0.25 m are out of scope: eight times the voxels a step, and the drape is 0.25 m.

### Round prims

A prim with a round profile, a round hole or a circular path keeps the 12 sides of 0026 while they lie within **half a cell** of the true curve, and else takes the viewer's finest mesh.
Half a cell is what the bake's own simplification may move a surface, so more would not show.

- The distance is that of a chord, `r (1 - cos(a/2))` for radius `r` and step angle `a`: `r` from the prim's largest side in the circle's plane, the path's and the profile's added
  together, and the twist between two steps of a circular path added to `a`. At 0.25 m a cylinder over 7.3 m across changes; at 1 m, over 29 m.
- **The viewer's finest is the bound**: 24 sides (`MIN_DETAIL_FACES` 6 times the highest detail 4), and on a circular path `floor(24 + 12.25 t)` steps a revolution for `t` turns of
  twist. More would invent a smoothness no viewer draws. A cylinder of 20 m is so 0.09 m from round instead of 0.34 m. Past 29 m across, 24 sides are more than half of 0.25 m from a
  circle, and drawn so, because the viewer's prim is that polygon.
- Two meshes a shape, not a count for each size: the finest costs twice to four times the source triangles, which the voxels absorb.
- The cap of a round hole in a square or triangular prim is joined by the middles of the edges at 24 sides. The order used at 12 draws across a large hole.
- The steps of a twisted straight path stay those of 0026, already more than the viewer's.

### Textures

- **Enough texels.** For each face the bake works out how many texels a repeat needs along each axis for none to be larger than a cell on the face, and reads the picture again from its
  asset to that size, up to the picture's own resolution (rounded down to a power of two). This holds for the alpha-weighted, mask and alpha-ignored chains and for a PBR face's data
  textures. Levels are the same exact area means as before, so nothing depends on what is in memory.
- **A cell is a mean.** 0027 reads one texel of a level no finer than the cell in any direction, so a texel is up to twice the cell, and a picture stretched along a wall is blurred by its
  short axis. With a size, the level is the coarsest whose texels are no larger than the cell along both axes of the picture, and the cell's colour is the mean over its footprint,
  from samples at most a texel apart, along the picture's own stretch however it is turned. No picture is sampled sparsely, 0027's rule against hidden pictures. At most 256 samples: a picture stretched more than about 64 to 1 is read
  coarser along its long axis.
- **Bounded memory.** Only the levels a face needs are kept. The cache of finer chains is bounded at 256 MiB; what a bake or a tile holds beyond is counted with its triangles and asked of
  the memory gate. The most stretched triangles of a face do not count while together they are smaller than a cell. Nothing of it goes to the processed store.

### Sculpts and meshes

Sculpts take the viewer's finest grid, 32 sides, as in 0091, or 8 sides when the whole sculpt is no larger than a cell. Only then is it known that nothing larger than a cell is lost: one
point of a map can be a spike of any length. Meshes and animated objects stay as in 0091 and [0092](0092-animated-objects-as-a-still-frame.md).

### The 2D tile

Its cell is its pixel, 256 m over `PixelScale`, whatever the size is: any size lifts the 2D budgets and draws round prims, sculpts and textures as finely as the tile's own pixels need.
`PixelScale` is not changed: 1024 is 0.25 m a pixel.

### ADR 0091's table

| Limit (record) | `auto` | A size | Was, in `unlimited` |
| --- | --- | --- | --- |
| Region voxel (0060) | 0.25 m, up to 8 m past a line | exactly the size | 0.25 m, coarser past an array |
| Sides of a circle, steps of a circular path (0026) | 12 | 12, or the viewer's 24 (to 48 with twist) where 12 are more than half a cell off | 12 |
| Triangles of one parametric prim (0026) | 8,192 | 24,576, what four twisted revolutions of the finest mesh need | 8,192 |
| Texels of a prim's picture (0027, 0083) | 32 a side, 64 for a PBR face | what the cell needs, up to the picture's own | 32, 64 |
| Samples of one cell (0027) | 1 | up to 256 | 1 |
| Finer texture levels in memory | none | 256 MiB kept; more only while in use, behind the gate | none |
| Sculpt grid (0029) | 4, 8 or 16 by footprint | 32, or 8 within one cell | 32 |
| Margin round a region (0060) | 8 m; since the amendment 32 and 64 m at 4 and 8 m voxels | the larger of 8 m and 8 cells | 8 m |

Every other row stands, with "a size" for "unlimited".

### Reuse

Each size has a reuse key of its own, derived from auto's key of the same inputs, and the record's first line names the sizes its output holds for. So a change of the setting bakes again what
differs. Two kinds of regions are known not to differ:

- a region with no prim to bake, at any size (`any`): its drape does not depend on the size;
- between auto and 0.25 m, a region no budget touches that holds no sculpt, no round prim that needs more than 12 sides and **no picture of more than one colour**.

The second kind is rare. Almost every built region has a texture, so **changing the setting bakes almost every built region again**; 0091's rule, which kept every region under the budgets,
no longer holds. Records of earlier builds hold for auto alone. What the unreleased `unlimited` baked past a limit has a key nothing computes any more, and what it marked `limit-free` is
auto's own output. Parents are made again after every change (the index's `tilesetVersion` ends in `-cell-<size>`), and 2D tiles at every start.

## Consequences

- Sizes above 0.25 m are new for whole maps: smaller files and blocky buildings. A prim smaller than a cell becomes about a cell.
- At 0.25 m the costs of 0091 rise by the texture reads: each picture on a large face is decoded once more, for each larger size asked in turn.
- A size makes 2D tiles differ from auto's even where no budget was passed (round prims, texture means).
- **Known fault, left in `auto` by this record and mended by its amendment below:** a region that auto coarsens to 4 m loses the structures 8 to 16 m inside an east or north edge it shares
  with a neighbour, and one at 8 m those 8 to 32 m inside, because the solid of the band is asked of a strip only 8 m wide. The wider margin mends it for sizes.

### Amended 2026-12-22: auto reads the wide margin where it coarsens to 4 or 8 m

Two neighbours take the solid of the four voxels on each side of their edge from a strip of its own, as wide as the margin. At 4 and 8 m voxels these reach 16 and 32 m, and the strip
reached 8. What lay in the band past the strip's end was read outside it, as air. The strip's grid is padded to whole bricks towards east and north, which hid the fault inside a west or south
edge.

- **Auto now takes the margin of the sizes, 8 voxels, wherever the band passes 8 m**: 32 m at 4 m voxels, 64 m at 8 m. Up to 2 m voxels the band fits in 8 m and nothing changes. The prims that
  only the wide margin reaches are read after the others, so none of them takes a nearer prim's place under a line.
- **Such a region is what the size gives**, to the byte where nothing in it depends on the setting otherwise. It meets a neighbour baked with the same voxels bit for bit, at 4 and 8 m
  as at 0.5 to 2 m. A neighbour with other voxels, which a coarsened region usually has, it still does not meet. One exception: a neighbour's animated object between 8 m and the wide margin is not
  read by auto, so it can make the two solids differ.
- **Reuse.** Its bake depends on prims the ordinary key does not hold, so it has a key of its own, derived from the inputs in the wide margin and the voxel. The record of an earlier build
  tells by its geometric error (12 or 24 m) that the region was baked so, and does not hold: the region is baked again once. A record without a structure tells nothing, and it may be
  the worst case, a region that lost everything. So auto's records of a region that has prims and no structure are made again once too, with the same output; from then on they say `narrow`
  beside `auto`. No other region is baked again, and no other key, name or byte changes.

Alternatives not taken: keeping `unlimited` beside the sizes (it is 0.25 without its name); a maximum coarseness instead of an exact size (the owner chose exact); sides counted for each
prim (more meshes to keep, no visible gain); textures decoded in full for every face (gigabytes for a crowded region); amending 0091 in place (it is committed, and its reasoning on budgets and
memory still holds).

## Evidence

- Viewer: phoenix-firestorm `f73fec741ffc02c89923ce05e0e0568bc37ad3e3` (26.5.0), `indra/llmath/`: `llvolume.h` 65 (`MIN_DETAIL_FACES`), `llvolumemgr.cpp` 42 (`mDetailScales`),
  `llvolume.cpp` `LLProfile::generate`, `LLProfile::getNumPoints`, `LLPath::generate`, `LLPath::getNumPoints`.
- `auto` against the build before: one probe built on both and run in Release. Seven regions (boxes, round and twisted prims, sculpts, meshes, translucent, masked, planar and turned
  textures; one that auto coarsens to 2 m; one whose mesh passes the output cap; one that omits 4 meshes past the 2D share; one with two animated objects; one empty), each as four
  2D tiles (256 and 1024 px, plain and lit) and a 3D bake, with the zoom 2 and 3 parents and the index: 78 lines of 78 with pixel hashes, reuse keys, file names, sizes and hashes are identical, and the new
  build reuses every bake of the old one. `DetailCellTests.StandardLinesAndKeysAreWhatTheyWere` pins a key and the standard lines.
- One heavy region: 784 towers of 5 x 5 x 14 m, a quarter of them round, 40 pictures of 512 x 512, each run in its own process on a busy machine:

  | | `auto` | 0.25 | 1 |
  | --- | --- | --- | --- |
  | Voxel and texel | 0.5 m (coarsened) | 0.25 m | 1 m |
  | Triangles | 60,102 | 123,661 | 24,776 |
  | Atlas | 8,388,608 texels, 2 pages | 16,777,216 texels, 4 pages | 4,194,304 texels, 1 page |
  | Structure file | 3,671,764 bytes | 16,184,164 bytes | 1,687,764 bytes |
  | `3d/` with two parents | 9,150,856 bytes | 22,267,040 bytes | 3,031,916 bytes |
  | Finer texture levels | none | 3.3 MiB | none needed |
  | Peak resident memory | 1,477 MiB | 4,575 MiB | 487 MiB |

  ADR 0091's city had other pictures and no round towers, so its figures do not compare with these.

- [DetailCellTests](../../Source/UnitTests/Rendering/DetailCellTests.cs): a heavy and a light region at every size, neighbours and parents at every size, a 20 m cylinder and a 26 m ring against
  the true curve, 3,000 random shapes, large and stretched pictures, 60 large pictures under a small cache, and reuse between sizes.
  [DetailCellSettingTests](../../Source/UnitTests/Configuration/DetailCellSettingTests.cs): the setting from every source.
- Amendment of 2026-12-22: [AutoMarginTests](../../Source/UnitTests/Rendering/AutoMarginTests.cs), walls and posts 10 to 28 m inside all four edges and corners at 4 and 8 m, with shared and void
  edges. One probe on the build before and on this build in Release, seven regions (empty, a town, one with prims over its edges, the same with void and with mixed edges, one with buried prims, a light one)
  in auto as it is and coarsened to 0.5, 1, 2, 4 and 8 m, and at 0.25, 1, 4 and 8 m, with parents to zoom 3: outside auto's 4 and 8 m, 707 of 711 lines of keys, records, file names, sizes and hashes
  are identical, and the other four are the `narrow` mark of the buried region. At 4 and 8 m only the regions with prims near a shared edge changed. On the old build's
  output the new one bakes those regions at 4 and 8 m and the buried one, and on a second run nothing.
- Not run: a real grid, the 3D page on this output, a container with a memory limit.
