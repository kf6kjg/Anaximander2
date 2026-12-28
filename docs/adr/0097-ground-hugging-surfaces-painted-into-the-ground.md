# 0097. Paths and other ground-hugging surfaces painted into the 3D ground

- Status: Accepted
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/Structures/GroundPaint.cs` (the rule) and `DrawnGround.cs` (new), `Renderers/SurfaceRasterizer.Ground.cs` (new, the drawing), `StructureBake.cs`
  (`PaintedColumns`), `RegionStructureBaker.cs` (the key term, the order of the bake), `SourceIndex.cs`, `OBBRenderer.Drape.cs`, `OBBRenderer.cs`, `SurfaceRasterizer.cs`. Synthetic regions only: not run on
  a grid, nor on the showcase. The owner has not yet judged kerbs and steps. Amended 2026-12-22 (the review): `GroundPaint.FindStanding` and `CarryUnder`, `StructureLimits.ReadMarginFor` and
  `PaintNodes`, the owner's frame (`Prim.StoredGroupPosition`, `OBBRenderer.TryPlace`, `StructureBake.EmitAsync`, `SurfaceLattice.cs`), the support filter in `StructureBake.Surface`, `BakeVersion` 13
- Extends: [0067](0067-constant-quarter-metre-region-drape-stored-as-jpeg.md) (what the drape shows)
- Supersedes: in part, [0060](0060-structure-mesh-in-3d-tiles.md): every opaque surface of a prim is structure; and in part, [0063](0063-textured-lit-structures-and-traced-shadows.md): the drape is drawn
  "with no prim", and every structure casts on it
- Superseded by: in part, [0102](0102-structures-meshed-on-into-the-ground.md): an opaque surface that comes up out of the ground and leaves it stays solid; where paint turns solid the solid goes on under it and sinks; nothing more than 1 m over the ground is painted
- Extended by: [0099](0099-surfaces-lit-with-their-own-smooth-normals.md): a painted surface is lit with its smooth normals, as in the 2D tile

## Context

The bake makes every prim into voxels of 0.25 m at best, thickens thin sheets to two and counts a sample from 50 % opacity (0060). A path laid on the ground became a raised slab, and a path whose texture fades
into the grass got a hard, stepped edge. The 2D tile blends the same path over the ground. The owner, 2026-12-22: "Could we merge the texture of items with top surface near to the ground in 3d into the drape and
thus be able to save the look of paths and places where the edge of a surface blends into the ground?"

## Decision

**An upward surface within 0.25 m of the ground is painted into the drape with its true opacity and left out of the structures.** What is no higher than the paint in its column or beside it, its sides and
undersides, is left out too.

| Case | Result |
| --- | --- |
| A path on flat, sloped or bumpy ground, from a prim, a sculpt or a mesh | Painted |
| A path that rises onto a bridge | Painted until it is 0.25 m up, then structure |
| Several surfaces over one another | Painted from the lowest up, as 2D orders and blends them |
| A post, wall, chair or house on paint | Structure, down to the ground |
| A path under a bridge | Painted, in the bridge's shadow |
| A surface under water | Painted into the bed |
| A surface standing out of the water over a bed close under it (a quay) | Structure. A path that goes down a beach into the water is painted throughout |
| A surface under the terrain | Not drawn, as before |
| The bottom step of a stair, a kerb up to 0.25 m, a chair's foot plate, a floor slab seen through a door | Painted flat |
| The floor of a closed room | Not painted: nobody can see it |
| Over the void | Structure from the region's edge on: there is no ground |

### The limit

`GroundPaint.Limit`, one constant, 0.25 m. **It is the same at every cell size.** The drape has 0.25 m texels whatever the structures' cell is, so a region that is baked at 1 m, or that `auto` coarsens, paints the same
surfaces. With a limit of one cell, benches and garden walls would be flat at 1 m.

The height is measured over the higher of the terrain and the simplified mesh drawn for it. The mesh may lie up to 0.25 m off the terrain, as much as the limit itself; without it a path over a hidden bump, or
without the terrain a path over a hidden dip, would turn into a block.

### Decided for each column, by the surface round it

The decision is made for columns of 0.25 m. The bake's own upward sample points of one column and height are a node. A node goes on into the next column where its slope leads, within 0.1 m, so a ramp joins its
path and a riser parts two steps. By a node's own height alone, a flat slab over uneven ground breaks into patches. So:

1. **A node takes the vote of its own surface**: the mean height, each counted as 0 to 0.5 m, over up to 3 m each way. It is ground when the mean is within the limit. The counting makes the mean nearly a majority, so where
   a flat path meets a ramp the change still falls at 0.25 m, not earlier.
2. **A node a little over the limit** (up to 0.375 m) goes with paint within 2 m along its surface, unless the surface rises higher within the same 2 m. That takes in the hollows under a slab. A ramp steeper than 1 in 16 rises
   0.125 m in 2 m, so it is not touched.
3. Within a quarter of the limit a node is always ground, over twice the limit never.

Two neighbours must bake the same solid next to their edge, so each must read everything that decides it there. The vote and the way to paint reach 5 m, and the low edge described next begins up to 2 m from the
last painted column: **7 m** in all. How far a bake reads therefore follows its cell (amended below).

### The change-over

- **No hole.** The paint goes on for two columns under the solid.
- **No second layer.** The painted columns hold no solid, unless something stands in them.
- **No sliver, and no gap under what stands.** A column where something stands on paint is filled down to the ground. So walls still close a room whose floor is now paint, and the exterior flood finds the same insides.
- **A low edge.** A surface's height is normally rounded up to a voxel. Next to the paint it is rounded to the nearest, so the edge a path rises over is one voxel high and not two.

### How paint is drawn

By the 2D tile's own fragments: texture levels, alpha, masks, layer order and blend. The light is the drape's: the sun with traced shadows, sky, lamps and projectors, at the paint's own normal and with its PBR
material. Full-bright and glowing faces keep their own colour. **Paint lies in the ground**: it takes the shadows of the ground point under it, and casts none on the ground, itself or anything else, also not in a projector's light.
Under water it is lit by the bent sun through the water's depth, and goes into the lit bed, the fogged picture and the bed's sun share.

The drape's last texel is shown over a region's whole last metre (0058). Paint there is the mean of that metre. Otherwise a line along the edge would vanish.

### What the drape's other users show

The water's bed shows painted paths, so the page's structure field has no thin slabs there to draw streaks for. Walls under a region's edge continue a path's colour where one crosses it. Parents scale the painted pictures down, which keeps thin paths better
than vertex clustering. No picture says which texels are paint. The 2D tile does not change by a byte.

### Reuse

A region whose prims may reach low enough gets the rule's version and the limit into its key and is baked once more; parents follow, because their children's names change. `BakeVersion` stays. "May" is judged from the rows alone and errs on one
side: boxes and other plain shapes are asked face by face, so towers and walls on flat ground do not count, while a sculpt, a mesh or a large round prim near the ground does. Every other region keeps its key, names and bytes. A
region that only might have been painted gets the same files again under a new key.

## Consequences

Measured on synthetic regions, `DetailCellSize = 0.25` unless noted:

| | Test scenes, 133 prims | | Town of paths and plazas, 675 prims | |
| --- | --- | --- | --- | --- |
| | Before | After | Before | After |
| Triangles | 4,791 | 1,638 | 82,851 | 18,362 |
| Atlas texels | 1,048,576 | 262,144 | 12,582,912 | 2,097,152 |
| Structure file | 379,420 | 117,860 | 5,105,932 | 916,356 |
| Terrain file with the drape | 276,068 | 286,528 | 316,296 | 346,980 |
| Peak resident memory of the bake | 790 MiB | 801 MiB | 2,805 MiB | 1,016 MiB |
| `auto`: structure file | 244,360 | 85,344 | 712,296 (0.5 m) | 791,080 (0.25 m) |

- In `auto` the town no longer passes a budget line and is baked at 0.25 m instead of 0.5 m.
- **Lost: relief up to 0.25 m.** Kerbs, bottom steps and thin platforms are flat. A stair starts with its second step as a block.
- Up close paint is as sharp as the drape, 0.25 m a texel, no sharper than a structure was.
- Where a path lifts off there is a visible edge about 0.25 m high.
- **Swells wider than about 8 m** under a slab close to the limit still part it into broad areas of paint and structure: a slab 0.3 m over ground that swells 0.12 m up and down every 10 m was 42 % painted.
- Something translucent that rises past the limit ends there, as translucent things above the ground are still not drawn in 3D.
- At coarse cells the paint beside a wall is hidden under the wall's block.

### Amended 2026-12-22: the review's findings

**Paving meets what stands at its edge.** Paving that ended at a kerb, a wall, a planter or a stair's next step left a strip of bare ground before it at 11 to 28 % of places at 0.25 m, by the review's
count. The side of what stands there was left out up to the paint's height, as if it were the paint's own, so the solid began at the first point above it; and simplification may move a side by half a voxel or more. Now:

- A side that begins no higher than the paint beside it and goes on above it belongs to something **standing**. Nothing of it is left out, so the solid begins where it stands.
- The paint is **carried on under it** in the drape, as far as its side may have moved: a voxel and a column more. It stops before the column of the side that faces the other way, and at the last column that is
  solid at the ground, so nothing comes out behind a thin wall. A texel copies the colour, light and bed of the paint it continues.
- A solid no longer takes its colour from paint before it. The front of a step showed patches of the painted step below.
- The top of a wall thinner than 0.25 m had holes wherever it lay in a layer of voxels that only the occupancy's points reached. This is older than painting. The rims of faces now support their surface at those points too.
- In the drape's last metre, what a solid hides no longer counts as bare ground.

| Places with more than 5 cm of bare ground, of 800 a cell size | 0.25 m | 0.5 m | 1 m |
| --- | --- | --- | --- |
| Before | 59 | 49 | 73 |
| After | 2 | 5 | 9 |

On flat ground and on a slope of 1 in 12: kerbs, low blocks, walls, thin walls, planters, stairs, posts, and walls on the paving's edge, two in three along the lattices and the rest at any angle. No paint shows more than
a texel's half past what stands. By the review's own probes, blocks: 3 of 1,500 places at 0.25 m and none at 0.5 and 1 m; stairs: none of 1,200 at 0.25 and 0.5 m, 35 of 1,200 at 1 m. What is left are mostly low steps that a 1 m
voxel sinks into the ground.

**Neighbours decide alike.** Each region worked a neighbour's prims out in single precision in its own frame, where the position had been rounded again. A sample then fell on the other side of a voxel or of the limit in one of the
two. This reached the structures' own seams as much as the paint, and crowded edges far more than the review's scenes showed.

- A prim is now placed **in the frame of the region that owns it**, from the position that region stores, and rounded to 2^-20 m. The whole regions in between are added in double precision, which is exact, and sample points are
  worked out in the grid's frame. So every region has the same points, bit for bit, for prims, sculpts, meshes and animated objects.
- Where the surface ended exactly in an edge, only one region had its last triangles. The cubes that an edge cuts now keep all of their triangles or none, and so does a face that lies in the edge's plane.

| Crowded pairs whose rims differ, of 40 | 0.25 m | 0.5 m | 1 m |
| --- | --- | --- | --- |
| Before | 38 | 38 | 33 |
| Before, with painting off | 40 | 40 | 39 |
| After, either way | 0 | 0 | 0 |

Ten scenes of four regions round a corner, 264 prims along their four edges, at grid position 1000, 1001; the review's twelve pairs at position 0, 0 no longer differ either.

**How far a bake reads.** This record said that the decision reaches 5 m; it reaches 7. A bake now reads prims 7 m past the band that both neighbours bake: 8 m from the edge at 0.25 m cells as before, 9 at 0.5, 11 at 1 and 15 at 2.
Larger cells read far enough already. The grid is no larger. In `auto` this holds for a region that is coarsened, and its record then has a key of its own, as 0093's amendment does it at 4 and 8 m. One gap stays:
`auto` poses animated objects only as far as 8 m from the region, so one that stands farther out can still differ in a coarsened region.

**Memory and work.** The decision's working memory is one of `auto`'s budget lines: 8,388,608 pieces of surface, about eight layers over a whole region. Coarser voxels would not make it less, so a region with more is baked with nothing painted, with a
warning. With a cell size the memory gate counted it already. Not made faster: the decision's sampling is one thread's work, and hundreds of large faint sheets over one another about double a bake that is nearly all sampling. In `auto` the
occupancy line bounds that; the town above spends 8 % of its bake there.

**Reuse.** `BakeVersion` is 13: every region and parent is drawn again once, those without paint too, because the vertices' frame, the support of thin faces and the cubes at the edges are every region's. A plain region's
structure and drape in the tests kept their bytes. 2D tiles keep theirs. The version of the rule itself (`GroundPaint.Version`) stays, since `BakeVersion` covers this change.

The town of the table above has 18,431 triangles and a structure file of 922,500 bytes after this, instead of 18,362 and 916,356.

Alternatives not taken: painting whole prims (a mesh can be both ground and building); clearing the voxels after the bake (a voxel does not know what filled it); painting what lies within one *cell* of the ground; connected areas of any size instead of a
bounded reach (two neighbours see different parts of them); raising `BakeVersion` (bakes empty regions and skyboxes again for nothing).

## Evidence

- [GroundPaintTests](../../Source/UnitTests/Rendering/GroundPaintTests.cs): every row of the table; the blend and coverage against the 2D tile and by hand; the change-over on two slopes; bumps of 1.5 to 10 m; light, shadows, projectors, PBR and water;
  a mesh and a sculpt; cells of 0.5, 1 and 4 m and a coarsened `auto`; two neighbours' rims and their parents' bit for bit at 0.25, 0.5 and 1 m; the last metre; the void; reuse and keys.
- [GroundPaintScenes](../../Source/UnitTests/Rendering/GroundPaintScenes.cs): the measured scenes and the writer of the grids they were looked at in.
- Byte identity: one probe on the build before and on this build, in Release. Five regions with nothing to paint (empty; 60 towers on the ground, with neighbours and with void edges; platforms and round prims high over hills; a
  platform 0.4 m up with a buried slab and a cylinder), lit and unlit, in `auto`, in `auto` coarsened, and at 0.25 and 1 m, each with its parents, and 2D tiles, those of the two painted scenes among them. Of 422 lines of keys, records, names,
  sizes, hashes and 2D pixels 414 are identical. The other 8 are the key of the fifth region, which might have been painted; its files are the same.
- Amendment of 2026-12-22: [GroundPaintEdgeTests](../../Source/UnitTests/Rendering/GroundPaintEdgeTests.cs) (the paving table, and thin walls' tops), [GroundPaintSeamTests](../../Source/UnitTests/Rendering/GroundPaintSeamTests.cs)
  (the seam test; the suite bakes five scenes at 0.25 m instead of ten; and the band's paint compared column by column, which differs at 1 m when only 8 m are read), `GroundPaintTests.MoreSurfacesNearTheGroundThanTheBudgetHoldsAreStructuresAsBefore`.
  All but the last two fail on the build before it, which lacks what those name. Sixteen 2D pictures of the two measured scenes, plain and lit, in `auto` and at 0.25 m, are the same on both builds.
- Not run: a real grid, the showcase, a phone.

### Amended 2026-12-23: what floats over the paint is not what stands on it

The owner saw parallel streaks of shadow under the clouds of a showcase region. A column where a painted surface turns solid is filled down to the ground, and the bake took every upward surface of that
column for the one that turns solid. A cloud 90 m over a path's edge so became a post from the cloud to the path: never drawn, but in the way of the sun. Now only a surface at the height where the paint
ends counts (`GroundPaint.IsFoot` takes the height, with the joint of 0.1 m), so a bridge, a balcony or a cloud over the edge is left alone.

- `GroundPaintTests.WhatFloatsOverTheEdgeOfAPathCastsNoBeamDownToIt` (a slab 40 m over a path's edge, two suns) fails on the build before; the seam test compares the feet by height too.
- The region (1013,1009 of the showcase) baked before and after at 0.25 m: the streaks are gone and each cloud casts its own outline.
- `BakeVersion` 14: every region and parent is baked and drawn again once.
