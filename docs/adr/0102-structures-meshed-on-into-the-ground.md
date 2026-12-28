# 0102. Structures meshed on into the ground

- Status: Accepted
- Date: 2026-12-27
- Recorded: 2026-12-27
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/Structures/VoxelGrid.cs` (`Bury`, `IsBuried`, `IsMeshed`), `StructureBake.cs` (`BurialLayers`, `LapVoxel`, the support filter, the colour of what is buried; `BakeVersion` 15), `GroundPaint.cs`
  (`GoesThrough`, `LapAt`, `FallsAway`, `Covers`; `Version` 3), `MarchingCubes.cs`. Run on two showcase regions, both baked at 0.25 m; not on the whole grid
- Extends: None
- Supersedes: in part, [0060](0060-structure-mesh-in-3d-tiles.md): the mesh ends at the ground. In part, [0097](0097-ground-hugging-surfaces-painted-into-the-ground.md): every upward surface within 0.25 m of the ground is
  painted, the solid ends two columns after the paint begins, and paint has no upper bound over the ground
- Superseded by: None

## Context

The owner, 2026-12-27, of objects all over the showcase map that meet the ground: "some parts are being painted into the ground, some are being pulled away from the ground by the voxel rules. This leaves hard edges where
they should be smooth."

Four causes, all in the bake:

- **The mesh ended at the ground, in whole voxels.** The ground's top is rounded to a voxel, and the terrain that is drawn may lie up to 0.25 m off the bake's. A rim could so hang over the ground it should stand in.
- **Mounds and rocks were partly painted.** Their flanks come out of the ground, so their lowest 0.25 m was paint and the rest a solid with a step round it.
- **Where paint turned solid** the solid began at the ground's height, with an open edge along the line.
- **Holes in a roof over a pit.** Paint's height was kept as an absolute height. At a pit's edge the ground drops by metres within a column, and the roof over the pit was no higher than the paint beside it, so it was left out as if it were painted.

## Decision

**A structure goes on two voxels under the ground it stands in** (`StructureBake.BurialLayers`). Two are deeper than the rounding and the terrain's simplification together, at every voxel size. The flood, the shadows and what counts as inside know
nothing of it: there the ground stays ground. Its underside is left out, since nobody sees it. A buried texel is lit as at the ground over it, so that the line where the structure comes out is not darkened from below.

**An opaque surface that comes up out of the ground and leaves it stays solid**, down into the ground. It must come from under the ground on one side and pass twice the paint's limit (0.5 m) on the other, each within 5 m along the surface, and
gain at least 1 in 32 over every 2 m between. A path, a rug or a cover that follows the ground for a stretch lies on it and is painted as before, also where its rim dips in. The drape is painted under such a flank too, so that no other ground shows
beside it.

**Where paint turns solid, the solid goes on under it for two columns**, a voxel lower in each, and so sinks into the ground. This holds for opaque surfaces only.

**Nothing more than 1 m over the ground is painted.** That closes the roofs.

The reach of the decision, and so how far a bake reads into its neighbours, stays 7 m, and neighbours still decide and bake alike bit for bit.

`BakeVersion` 15 has every region and parent baked and drawn again once. 2D tiles do not change.

## Consequences

Two showcase regions at 0.25 m, both builds on the same data with no asset missing. An open edge is one with a face on one side only; those a little over the ground are the ragged rims.

| | Loamstead before | after | Skyledge before | after |
| --- | --- | --- | --- | --- |
| Open edges 0.02 to 0.3 m over the ground | 1,253 m | 598 m | 8,711 m | 2,192 m |
| Open edges 0.3 to 1 m over the ground | 826 m | 439 m | 3,717 m | 1,736 m |
| Triangles | 191,927 | 201,515 | 553,727 | 605,495 |
| Structure file, PNG pages | 8.04 MB | 8.39 MB | 20.4 MB | 22.6 MB |

Open edges over the ground round synthetic mounds, rocks and boulders, metres, the sum of four scenes:

| Voxel | Before | After |
| --- | --- | --- |
| 0.25 m | 38.0 | 0 |
| 0.5 m | 181.8 | 0 |
| 1 m | 0 | 5.8 |
| 2 m | 0 | 5.0 |

- **At 1 and 2 m voxels** a low mound has small scraps standing up at its rim, which it did not have. The dark ditch that ran round mounds there is gone, and the pictures are better on the whole.
- A roof of turf over a pit had 1,286 holes at 10,432 points and has none.
- **What is left:** slivers where a roof runs nearly along the ground, loose strips, and broken patches in skins of rock thinner than a voxel. The voxels cannot hold those.
- The buried voxels take a few megabytes at most in a bake and count in its memory budget.
- The two sides of a wall one voxel thick may cross by up to 4 cm when they are simplified. They did so before, at other ground heights. Nothing is open there, and the test of such walls' tops now allows 5 cm.

Alternatives not taken: raising the terrain to meet objects, which changes the ground everyone else stands on; snapping rims to the true surface, whose error 0060 bounds by the voxel on purpose; a tighter limit on how far simplification moves a thin
wall inward, which costs about 60 % more triangles on such walls; asking creators to set things deeper, which does nothing for what is already built.

## Evidence

- [GroundContactTests](../../Source/UnitTests/Rendering/GroundContactTests.cs): mounds and rocks on gentle ground, slopes of 0.7 and 1.5, the roof over a pit, and an explicit writer of the scenes measured above.
- [GroundPaintTests](../../Source/UnitTests/Rendering/GroundPaintTests.cs) and [GroundPaintSeamTests](../../Source/UnitTests/Rendering/GroundPaintSeamTests.cs): paths, floors and rugs are painted as before, and four crowded regions meet bit for bit.
- [GroundPaintEdgeTests](../../Source/UnitTests/Rendering/GroundPaintEdgeTests.cs): thin walls' tops. With the fault it was written for put back, over 1,500 of 10,000 lines find no face turned towards them within 10 cm, at each of three ground heights.
- Not run: the whole showcase, a phone.
