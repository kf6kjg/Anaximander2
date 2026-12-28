# 0060. Static structures as a voxel-remeshed second content in the 3D tileset

- Status: Accepted
- Date: 2026-12-13
- Recorded: 2026-12-13
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/Structures/` (`StructureBake`, `SurfaceLattice`, `VoxelGrid`, `MarchingCubes`, `Decimator`,
  `StructureMesh`, `StructureInputKey`, `RegionStructureBaker`), `Tiles3D/Tileset.cs` (two contents, structure names), `Tiles3D/Glb.cs`
  (structure content), `FileIO/RegionTilesetOutput.cs` (staging, verification, parents), `ProcessedData/ProcessedRegionStore.cs` (reuse
  record), `Texture/AssetMisses.cs`, the 3D-only mesh tier in `Geometry/MeshSimplifier.cs` and `AssetGeometryCache.cs`, the prim loop and
  pass options shared with 2D in `OBBRenderer.Prims.cs`, and the wiring in `Program`. Container-free unit tests, the process integration
  test (its fixture has no prims, so it runs the wiring but writes no structure file), a throwaway harness on the measurement fixtures (timings, fidelity, exposure, reuse) and a CesiumJS load in headless Chrome (Evidence).
  Not run on the development grid (it was down), an operator grid or a large grid; reviewed three times, with every finding addressed
- Extends: [0058](0058-terrain-and-water-3d-tiles.md) (the same tileset, tree, names rules, retention, leases and isolation)
- Supersedes: None
- Superseded by: in part, [0063](0063-textured-lit-structures-and-traced-shadows.md): the interim vertex colour (`COLOR_0`, "no texture, UV"), replaced by a lit texture atlas; the clip of every region's structures at the region square ("kept when inside the region square"), now only along an edge or corner with a neighbour region, a region's own prims kept whole and closed over the void however far they reach; and the seam limits ("a tile's structure meets its neighbour's at the region edge only within the voxel", and parents meeting "only within a cell along" their shared edge), now an exact cut of the same solid in both regions and parents that keep their edge bit for bit (owner 2026-12-15). And in part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): the water clip (ground under max(terrain, water) and nothing under the water plane kept): the ground is the terrain alone and submerged structures are published. Everything else stands. In part, [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md): float32 positions, one vertex list and 32-bit indices, now 16-bit positions on a lattice, a vertex list a primitive and 16-bit indices. In part, [0097](0097-ground-hugging-surfaces-painted-into-the-ground.md): every opaque surface of a prim as structure: an upward one within 0.25 m of the ground, with the sides and undersides below it, is painted into the drape instead. In part, [0102](0102-structures-meshed-on-into-the-ground.md): the mesh's end at the ground: a structure goes on two voxels under it
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the stop lines, the coarser voxels and cells and the render deadline of a bake do not apply; a bake waits for memory instead, every region has exactly the voxel asked for, parents twice it a zoom, and the margin is at least 8 voxels. The default is this record as written; [0092](0092-animated-objects-as-a-still-frame.md): a mesh posed on a skeleton is an input by the extents of its pose, and its pose is in the reuse key; [0100](0100-draw-only-the-regions-that-changed.md): a region that did not change keeps its 3D tile without the processed store, one whose 2D tile is drawn for a change is baked too (its whole state is in the reuse key), and the rule for missed reads covers the 2D tile too

## Context

[0058](0058-terrain-and-water-3d-tiles.md) publishes terrain and water as a 3D Tiles 1.1 tileset; structures were left for later.
Candidate representations were measured and the owner chose a textured voxel
mesh: the region's visible static surface is sampled, turned into a voxel solid and remeshed, so the published geometry is a merged
exterior shell, not the artist's prims or mesh assets, and it limits what a viewer can recover of a complex object (the reason for the
choice, with the content-risk position). The owner's decisions for the structure mesh:
it is published with an interim vertex colour and [0063](0063-textured-lit-structures-and-traced-shadows.md) replaces it in place with
an atlas and baked lighting; structures are a second content on the same node in one `tileset.json`; voxels of 0.25 m with no
triangle limit and no byte budget, decimation bounded by an error tolerance, and defensive stop lines instead; thin sheets dilated
to two voxels and protected in decimation; meshes above 0030's 8,192-triangle cap feed 3D under a separate bounded budget while 2D
stays unchanged; a region's published structure reused at startup when its inputs are unchanged; clipping at the water plane
. Linden plants and live objects come later. 2D stays byte for byte as it is, and there is one renderer.

## Decision

The constants in force are the code's. This record
keeps the decisions and their reasons.

**Tileset.** A node with structures has `"contents": [{terrain}, {structure}]` (terrain first); a node without keeps `"content"`. One
`tileset.json`; the node's box covers both. Structure files are `3d/<z>-<x>-<y>-structure-<hash16>.glb`, with every naming, ownership,
retention, write-order and lease rule of 0058; the pattern never matches 0058's terrain pattern, anything 2D, the processed store or an
operator name. A reader keeps a structure entry only if its name parses to the node's own key. As with 0058's terrain files, a file
an operator put in `3d/` that matches the structure pattern is treated as owned and can be retired; a downgrade to a build without
structures neither reads nor cleans structure files (they stay until a build with structures retires them). The index carries
`asset.tilesetVersion` `anaximander-structures-<bake version>`. The vendored CesiumJS 1.148.1 appends it as `?v=` to the index's base
path and so to every content request; content names are content-addressed, so that cache-busting query is harmless, and every request
URL changes when the bake version does. A node whose parent bake failed carries `extras.anaximander.structureFailures` (the failures in a
row) and, while it keeps its last structure, `staleStructure`. A node's `geometricError` is the largest of its zoom's (0058), its
structure's coarsening error (below) and its children's, so it is never below its zoom's and never below a child's; a node
whose structure was baked coarser carries that error as `extras.anaximander.structureError`.

**Content.** glTF 2.0 binary in the tile's frame (y up, (east, up, -north), metres): one mesh, one triangle primitive, float32 `POSITION`,
`COLOR_0` as normalized unsigned bytes, 16- or 32-bit indices, one unlit double-sided white material. No texture, UV, normal, name or
identifier of a source prim, asset or face; a content baked coarser than its zoom's voxel or cell carries its geometric error in the
file's `extras.anaximander.geometricError`, so a reused or kept content keeps it. Interim colour: the nearest kept sample's (unlit albedo, no shading); ADR 0063 replaces it.

**Inputs (region tile).** The 2D renderer's own prim loop and face sampler (placement, altitude policy, region square, shapes,
texture-entry validation, materials and every omission rule of 0024, 0026, 0029, 0030, 0038, 0044), asked for every facing, an 8 m margin
round the region and a 3D mesh tier: exact-collapse simplification toward 8,192 triangles, but a mesh that cannot get under it is still used
up to the parser's own bounds, never written to the processed store. Linden plants are skipped. A sample is surface only at combined alpha
of at least 128/255; omitted faces give nothing. A region's prim list also holds its eight neighbours' prims (offset into its frame, which
the 2D tile needs); the bake and its key take only the non-plant prims that the loop places, that the altitude policy keeps, and that
reach the region square grown by 8 m, the reach being 2.25 times the scale diagonal round their position. No unit-scale vertex component
passes 2.25: sculpts and meshes stay within 0.5, parametric shapes on a straight path within 1.21, and on a circular path, by the mesher's
own limits (hole size up to 2, full skew, taper, top shear and radius offset), within about 1.80 across and 2.12 in the path's plane; a search
of 400,000 valid shapes found 1.90 (the first reach, the scale diagonal alone, was not enough). An edit in a neighbour's
interior therefore changes neither the bake nor its key. The 2D tile's prim list is unchanged.

**Resources.** The 3D mesh tier has its own cache, bounded at 1,048,576 triangles in all, so a bake never evicts 2D meshes. Reads a bake
starts take at most half the texture decoder slots (at least one), before a shared slot, so 2D renders keep at least half; with one slot
there is no reservation. A 2D read that joins a decode a bake started waits on that decode.

**Remesh.** Occupancy points at 0.125 m mark a voxel of 0.25 m and the voxel half a voxel inward along the face normal (a sheet becomes
at least two voxels thick). Ground is every voxel under max(terrain, water). Air 6-connected to the grid's top or sides is exterior;
all other air above ground becomes solid, so interiors leave the output. Coloured samples at 0.25 m are kept when inside the region square,
not under terrain or water, and facing exterior air. Marching cubes with tables generated in code (closed, outward), then a support filter
(a triangle stays only with a kept sample in the 27 voxels round its centroid), which removes bottoms against ground, edge caps and
unsupported pockets. Decimation is quadric edge collapse written from Garland and Heckbert (1997) with boundary planes, locked tile-edge
vertices, the link condition and flip, pinch and plane-distance guards, in increasing cost with the shorter edge first among equal costs.
**Tolerance T = 0.125 m (half a voxel) at zoom 1, x 2^(z-1) at zoom z**: voxelisation already places the surface within half a voxel, a
two-voxel sheet cannot fold within T, and the count follows the surface instead of a cap.

**Parents (owner, 2026-12-13).** Built from the four children's published structure files only (as terrain parents are), by vertex
clustering: each vertex goes to the cell of the parent's grid (0.25 x 2^(z-1) m, aligned to the node) that holds it, a cell's vertices
merge into one at their mean position with their mean colour, a triangle that collapses or repeats an earlier one is dropped, and the
decimator makes a light pass at the parent's T. A vertex on the node's square edges clusters only with vertices on the same edge and keeps
its edge coordinate, so the decimator keeps it and neighbouring parents meet. Positions are summed in fixed point (2^-20 m), so a
cluster's mean does not depend on the order its members come in and two neighbouring parents give the vertices they share on their
common edge identical positions. The same input gives the same bytes. A parent reads nothing
but its children's files and its zoom (no ground), so a change to the clustering raises the bake version. A composed parent keeps its
published structure without a bake when the index was written by this bake version, the structure is not marked stale, every child's
terrain and structure names are unchanged (names are content hashes, so equal names are equal inputs) and the file loads and belongs to
the node; the children's structures are only expanded when the parent is baked. A parent whose last bake gave nothing is baked again at
each start (accepted). A parent bake runs under the same deadline as a region bake. Its failure (any exception but the
caller's cancellation) is isolated to the node and the commit goes on for the rest of the grid (owner 2026-12-13): after a
first failure the node keeps its last structure, marked stale, with a warning, and it is rebuilt the next time the node is composed; after
a second failure in a row, whatever the cause, the node is published with terrain only. The count of failures in a row is published with
the node; a success clears it and the stale mark, and so does an index written by another bake version, as its count belongs to another
bake.

**Stop lines (owner 2026-12-13).** They are derived from a memory budget of 1,536 MiB per bake (3 GiB for the two
bakes the process runs at once) and raised to the most it allows. Memory figures: 144 bytes per source triangle, 2,048 per mixed 16³ brick
(half a byte per voxel; uniform bricks cost nothing), 4 per flood stack entry, 16 per kept sample and 64 in the colour pass, 400 per
marching-cubes triangle through extraction, filter and decimation (about 370 by the data structures, 363 by peak resident memory between
Region A and `lab-04`), and 320 per parent cluster (its clustering structures and the decimator's per-vertex arrays); a list that grows by doubling to a power-of-two line holds at most 1.5 times its
items. Phases: emission (sources while their list grows, bricks), flood (sources, bricks, the stack while it grows; the stack lives only
in this phase), sampling (sources, bricks, samples while they grow), surface (the sources freed: bricks, samples, marching-cubes
triangles) and colour. Lines: a sixth of the budget for 131,072 mixed bricks and a twenty-fourth for 4,194,304 kept samples; 4,194,304
emitted triangles per tile (all of them allowed from sculpts and meshes), the largest power of two that fits emission (1,120 MiB) and
sampling (928 MiB); 67,108,864 flood stack entries, the largest that fits the flood (1,216 MiB); and 3,187,671 marching-cubes triangles,
what the surface phase leaves (1,536 MiB); a test checks each phase and that each line is the most it can be. A prim that would pass the
emitted-triangle line or 67,108,864 occupancy points (at half a voxel) is omitted whole, with a warning; content more than 1,024 m above
the lowest ground is dropped. A region bake that passes a tile line (bricks, flood stack, kept samples, marching-cubes triangles) is not
dropped: it is emitted and baked again with voxels twice as large (and T with them), with a warning naming the voxel, up to 8 m (the
largest voxel that divides the 8 m margin); past it the structure is omitted, with a warning. Within the input lines an 8 m bake fits the
brick, flood and surface lines, but not always the kept-sample line: coincident or stacked exterior faces pass every sample
filter, and as the occupancy line is counted at each level's own voxel, such a region can pass the kept-sample line at every level. It
is then emitted and partly baked six times under its one render deadline before its structure is omitted; the omission is recorded, so
that cost is paid once per change of its inputs. A parent's clustering counts its children's meshes, its clusters and its triangles at
the decimator's figure, and doubles its cells until it fits, with a warning naming the cell. A content baked coarser carries a geometric
error of three times its voxel or cell (a clustered vertex moves up to a cell diagonal to its cluster's mean and the light decimation
about one cell more; a voxel bake places the surface within a voxel and decimates within half of one), and a parent carries its
children's when larger; the node publishes it as above, so a viewer refines a coarsened parent to its children as soon
as its error requires. These are defensive bounds, not the triangle or byte cap that was declined: `lab-04` reaches 1,434,416 marching-cubes triangles,
453,281 kept samples, 8,106 mixed bricks and a flood stack of 4,768,505. Cancellation is checked in every loop. The bake runs under
`RenderTimeoutSeconds`; a deadline or failure is 0058's isolation case (a warning; the region keeps its published 3D tile); caller
cancellation propagates with no persistence authority.

**Reuse.** A SHA-256 input key covers a code version (the bake version, a geometry version for the shared per-prim path and the
texture processor version), the region's grid position, the terrain heights, the water height and every field the bake reads of its input
prims, in query order. The geometry version is a constant raised by convention whenever a change to placement, prim, sculpt or mesh
geometry and their tiers, the asset geometry cache, the face sampler or an omission rule can change what a prim submits; a test checks
that the key covers each version. The key, the structure name (or none) and up to 128 reads that gave nothing are recorded as `<region-uuid>.structure3d`
in the private processed store, atomically, after the region's tile is staged (a write failure is a warning; the tile stays staged). A bake
that missed more reads records nothing. A record is reused, at startup and in updates, only when the key matches, the name (if any) parses
to the region's own node key and is a verified regular file in `3d/`, and every recorded read still gives nothing (a missing, over-limit or
undecodable asset is a permanent condition; a read that now succeeds means the asset arrived). The recorded reads are repeated as bake
reads, in the bake's share of the decoders, under one render deadline for all of them; a deadline means the miss cannot be confirmed, so
the region is baked. A region's 3D stage can therefore hold its update slot for up to twice `RenderTimeoutSeconds`: the
re-reads' deadline, then the bake's. A moved region, or two regions that swapped places, are baked at their new nodes. Records of an older
format are ignored.

No configuration key is added: `[Tiles3D] Enabled` covers structures, and every value above is a constant.

## Consequences

Measured with the harness on the measurement fixtures (Release, one bake at a time, load average 0.5 to 1.0): Region A (`devregion-a`, 79
prims) 2.7 s wall and 205 to 228 MB peak resident (emission 1.0 s, bake 1.5 s), 4,902 triangles, 74 KB; `lab-04` (116 prims) 6.9 s and
649 MB (emission 0.44 s, bake 6.1 s, of which decimation 3.0 s), 1,434,416 marching-cubes triangles decimated to 43,578, 736 KB. The stop
lines set for the owner were 60 s and 1.5 GB for `lab-04`. The first publish of one region with its zoom 2 and 3 parents took 4.7 s
(Region A, 270 MB) and 9.2 s (`lab-04`, 654 MB), the stage and commit with both parents 0.52 s and 0.58 s; a restart with nothing changed
reuses the region's structure in about 30 ms and both parents with no bake, 3.0 s (187 MB) and 2.6 s (148 MB) in all, most of it the 2D
tile and drape. The parents by both methods, from the same published region structure (harness, three runs each): re-voxelized
1.31 s for zoom 2 and 3 of Region A (2,510 and 744 triangles, 129 MB peak) and 2.74 s for `lab-04` (6,695 and 2,224 triangles, 296 MB);
clustered 65 ms (1,091 and 443 triangles, 44 MB) and 255 ms (5,928 and 1,036 triangles, 63 MB); with the review's
fixed-point sums 68 to 72 ms and 274 to 282 ms, the same counts but 1,027 triangles at `lab-04`'s zoom 3.

Fidelity on `lab-04` against the product's own kept samples (the measurement harness, exact point-to-triangle distances): samples to mesh p50 /
p90 / p99 / max 0.043 / 0.250 / 0.262 / 0.472 m against the spike's 0.063 / 0.248 / 0.250 / 0.593; mesh to samples p90 / p99 / max 0.29 /
0.41 / 0.72 m against 0.36 / 2.44 / 10.0. Against all the spike's samples, 30 percent are more than 0.5 m away: they are the enclosed
interiors of the towers (rays from 400 of them hit the mesh in four of five directions 98 percent of the time; the fifth is the region's cut
edge), which this policy removes on purpose and which the spike mesh kept. Exposure on Region A, all parts (the measurement reader): the share
of the complex surface within 0.01 / 0.05 / 0.1 / 0.25 m is 2.1 / 17.5 / 33.5 / 98.3 percent against the spike mesh row's 0.8 / 17.8 /
35.2 / 99.4, and 33 of 62 parts are recovered within 0.1 m against 19 of 62. Thin parts survive better because of that rule, which is what the
owner asked for, and that makes more parts recoverable; whether that is acceptable is an owner question.

Known limits: vertices at a box's corners drift up to about 3T (decimation measures plane distance, not corners); a parent's vertices
are cell means, so a seam between levels is within a parent cell, and two parents meet on their shared edge only within a cell along it
(superseded by [0063](0063-textured-lit-structures-and-traced-shadows.md): a parent's border vertices are pinned and take
the mean of their cell's distinct rim positions, so sibling parents share their edge bit for bit); clustering can fold a sheet thinner
than a cell onto itself (one side kept, the material being double-sided; since 0063's amendments, both sides only next to a parent's border, and since
a later amendment the side facing further up elsewhere); a tile's
structure meets its neighbour's at the region edge only within the voxel (superseded by 0063: neighbours bake the same solid near the
edge, give a face in the edge plane to the region owning its prim, and cut it exactly there, so their open rims are the same vertices
and edges, except within one voxel of a corner whose diagonal neighbour is void, where each region draws its own prims whole over
that void and a few rim edges can differ: 5 of 13,328 on the dev grid's (1021,1000)/(1021,1001) border, accepted by the owner
2026-12-15); a tile baked coarser after passing a stop line, region or parent, has that
voxel's or cell's detail and does not meet its neighbours at the seam (its edge vertices lie on the edge, but at its own spacing);
a
region with more than 128 reads that gave nothing is baked again at each startup, and each reuse repeats the recorded reads; the
geometry and bake versions rely on review to be raised; a stale parent is retried only when its node is next composed. Structures do not
yet appear in 2D, are not lit or textured, and plants are absent. 2D output is unchanged byte for byte: the shared prim loop's new options default to the 2D behaviour.

Alternatives not taken: one content per node with structures merged into the terrain glb (separate contents were chosen; CesiumJS 1.148.1
loads both); a triangle cap or byte budget; parents re-voxelized from the children's triangles over the composed ground with the
region's flood, surface, filter and decimation (the first method: 11 to 20 times slower and 3 to 5 times the peak memory on
the fixtures for a similar shape; replaced by clustering, owner 2026-12-13); dropping a structure past a stop line (replaced by a coarser bake, owner 2026-12-13);
keeping a failing parent's last structure indefinitely; parents reusing the children's samples (not published, so not the source of truth);
reuse records for parents (the children's content-addressed names already identify the inputs, so the published index is the record);
a triangle or byte cap on the output in place of the memory-derived stop lines.

## Evidence

- Code: [structures](../../Source/Anaximander/Tiles3D/Structures/), [tileset](../../Source/Anaximander/Tiles3D/Tileset.cs),
  [glb](../../Source/Anaximander/Tiles3D/Glb.cs), [output](../../Source/Anaximander/FileIO/RegionTilesetOutput.cs),
  [store](../../Source/Anaximander/ProcessedData/ProcessedRegionStore.cs), [prims](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.Prims.cs),
  [program](../../Source/Anaximander/Program.cs).
- [StructureBakeTests](../../Source/UnitTests/Rendering/StructureBakeTests.cs): marching cubes closed and outward for every configuration
  and random solids; sealed cavities; ground and flood; stop lines and cancellation; decimation within T on a sphere and locked edges on a
  wall; a box baked within 3T; transparent, invisiprim and buried prims giving nothing; a sealed room's interior removed; a thin panel kept
  and clipped at the water; the region edge; the height cap; the large-mesh tier and an undecodable mesh; glb parse-back; names; the
  two-contents tileset; reuse and rebake on any change, a moved and two swapped regions, only reads that now succeed blocking reuse, the
  key covering position, code versions and only prims that can reach the region (a far neighbour edit leaves it unchanged), the input
  reach against random and explicit extreme parametric shapes, the record format and a record write failure, the re-reads as bake reads
  under one deadline, a failing or slow parent kept once and then terrain only, the count read back and cleared, parents reused in a full
  rebuild, parents clustered deterministically with mean colours and their edges kept, two neighbouring parents giving their shared edge
  vertices identical positions, a region and a parent over a forced small budget baked coarser with the error of their voxel or cell
  published in the index (never below the zoom's or a child's) and kept through reuse and restarts, and another bake version starting the
  failure count again; `StructureBakeBudgetTests`: every phase within the budget and each line the most it can be, the bake-tier cache never
  evicting 2D entries, and a bake's share of the decoders. `Tiles3DStructureOutputTests`: two contents and parents
  in order; retention and operator look-alike names; cancellation keeping the tree; a failed bake isolated; the record store.
- [Process smoke test](../../Source/UnitTests/Database/ProcessSmokeTests.cs) (`test:integration`): every file the index names, now
  including `contents`, exists; the published process runs the bake with the structure wiring.
- Checks, including the review rounds:
  2D byte identity of the 11 measurement scenes (classic and
  environment) rendered at the same time by the commit before and this change; timings, fidelity and exposure with the commands; screenshots of
  Region A and `lab-04` in the 3D viewer. Bakes: 79 artist-made prims in 2.7 s and about 210 MB to 4,902 triangles and 74 KB; `lab-04`'s 116 prims in
  6.9 s and 650 MB.

## Amendment 2026-12-23: the highest roof is whole

Points above the region's highest content are dropped, so the grid keeps air over it. Rounding puts some points of a level top a hair over the corners it lies between, and those were dropped too: the
highest level roof of a region could have holes one voxel wide, the outside flowed in, and the building was hollow, with pinholes in its shadow. A point is now kept up to 2^-10 m over the highest corner
(`StructureTextureTests.TheHighestRoofOfARegionIsWholeSoTheBuildingUnderItIsSolid`, three boxes at two heights, fails on the build before). `BakeVersion` 14, with the amendment of
[0097](0097-ground-hugging-surfaces-painted-into-the-ground.md) of the same day.
