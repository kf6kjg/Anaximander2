# 0063. Textured, lit 3D structures with traced shadows, and whole objects at void region edges

- Status: Accepted
- Date: 2026-12-14
- Recorded: 2026-12-14
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/Structures/` (`StructureAtlas`, `TriangleBvh`, `SourceIndex`, `ShadowTracer`,
  `StructureLighting`, `EdgeCut`, `Neighbourhood`, and `StructureBake`, `StructureMesh`, `StructureInputKey`, `MarchingCubes`, `SurfaceLattice`,
  `VoxelGrid`, `RegionStructureBaker` changed), `Tiles3D/Glb.cs` (textured structure content), `Tiles3D/Tileset.cs` (fitted node boxes),
  `FileIO/RegionTilesetOutput.cs` (a reused drape, boxes from the record), `ProcessedData/ProcessedRegionStore.cs` (record format 4), the
  shadow interfaces in `Environment/ShadowSources.cs` with `HeightShadow`, `ProjectorShadow`, `Projector`, `SceneLights`,
  `PixelEnvironment` and `SurfaceRasterizer` taking them, the drape in `OBBRenderer.Drape.cs` and `OBBRenderer.cs`, the unbounded prim pass
  in `OBBRenderer.Prims.cs`, the neighbour mask in `Program`, and in `DataReader` the adjacent regions' terrains
  (`Region.GetAdjacentTerrainsAsync`) and a cancellable open (`DBHelpers.OpenAsync`). Container-free unit tests, the full test suites and a throwaway harness
  on the measurement fixtures (timings, memory, bytes, reuse, 2D byte identity), a CesiumJS load in headless Chrome and a read-only
  development-grid publish (Evidence). Reviewed twice (a review, and a follow-up of the fixes
  and the owner's further fixes); fixes of 2026-12-15 reviewed once more; later fixes (and the grandparents'
  seam, 2026-12-15) checked by the coordinator, not reviewed again. Not run on an operator grid or a large grid,
  live updates not observed
- Extends: [0060](0060-structure-mesh-in-3d-tiles.md) (same tileset, contents, names, parents, stop lines and isolation)
- Supersedes: in part, [0058](0058-terrain-and-water-3d-tiles.md)'s drape clause "E4 shadows from the terrain-only height field (terrain
  self-shadowing; no prim casts a shadow, because no prim is drawn)": the drape now takes the structures' traced shadows and projector
  shadows; and in part, [0060](0060-structure-mesh-in-3d-tiles.md)'s interim vertex colour (`COLOR_0`, "no texture, UV"), its clip
  of every region's structures at the region square ("kept when inside the region square") and its seam limit ("a tile's structure meets
  its neighbour's at the region edge only within the voxel") and its parents' seam limit ("two parents meet on their shared edge only
  within a cell along it"): the square is still the cut along an edge or corner with a neighbour region, now exact, and not
  along the void, and parents keep their shared edge bit for bit. Everything else in both stands.
- Superseded by: [0099](0099-surfaces-lit-with-their-own-smooth-normals.md), in part: a texel is lit with its source's smooth normal where that has one, no longer the baked "face normal" alone, and a kept sample keeps that normal. [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md), in part: "No haze, no display step and no water fog, as for
  the drape": the drape and the texels now take the display step (identity for gamma-1 legacy and classic skies), and haze is applied on the
  page from derived values; water fog stays out. Everything else stands. [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md), in part: the PNG pages, now KTX2, and the one float32 vertex list the pages' primitives shared, now 16-bit positions with a vertex list a primitive. [0097](0097-ground-hugging-surfaces-painted-into-the-ground.md), in part: the drape "with no prim drawn" now shows the surfaces that lie on the ground, which no longer cast shadows on it
- Extended by: [0094](0094-smaller-textures-in-the-3d-tiles.md): a page whose charts end in its upper half is stored as that half; [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the atlas and grid lines do not apply and texels are never enlarged; the texels are the size asked for, and the reuse record names the sizes its output holds for. The default is this record as written; [0092](0092-animated-objects-as-a-still-frame.md): as for 0060, over region edges and in the neighbour margin; [0100](0100-draw-only-the-regions-that-changed.md): a region that did not change keeps drape and structures without the processed store, and one whose 2D tile is drawn for a change is baked too

## Context

[0060](0060-structure-mesh-in-3d-tiles.md) published each region's static structures as a voxel-remeshed mesh with an interim
nearest-sample vertex colour, unlit, and [0058](0058-terrain-and-water-3d-tiles.md)'s drape drew the ground with no prim's shadow.
This decision replaces the colour with a textured, lit surface. The owner's decisions (2026-12-14):
texel density with 0.25 m texels at the region tile and the texel halved per
level, no per-tile byte budget, PNG images and no mesh compression yet, parents stay vertex-clustered; sun (and moon)
shadows traced from each texel through the bake's voxel grid and the terrain, so structures shade the drape, the ground shades
structures and structures shade each other and themselves; the sun, its colours and the E2 grade come from the one renderer's
environment code ([0034](0034-environment-light-and-haze.md), [0043](0043-light-and-shadow-every-region.md)) under the region's resolved EEP state,
night included; the 2D point-light query lights every texel at its 3D point and normal, with no shadows; [0047](0047-projectors-as-textured-frustum-lights.md)'s
projectors light structures and drape, with their shadows traced the same way; fullbright stays unshaded as in 2D and glow is deferred;
no ambient occlusion. 2D stays byte for byte as it is, and there is one renderer.

A later owner decision (2026-12-14) folds in objects at a region edge with no neighbour region: clipping them there cut buildings that
overhang the void in half for nothing, since no neighbour draws the other half. After a review the owner settled the rest
(2026-12-14): objects over the void are drawn whole and closed however far they reach, the void has no sea floor, node boxes are fitted
to their content, the drape and structures are baked and reused as one unit, parents are not relit, and a failed bake keeps the old
drape. The same review asked for exact seams between neighbours instead of seams that meet only within a voxel.

## Decision

The constants in force are the code's; this record keeps the decisions and their reasons.

**Texture.** Each structure content carries a texture atlas instead of vertex colours: planar charts over its own triangles (a 30 degree
normal cone, at most 512 texels a side, no fold-over, top-left rule at texel centres), shelf-packed into power-of-two pages of 64 to 2048
texels. Each chart has four-texel gutters filled from its own texels and is rounded up to, and packed on, whole four-texel blocks, so a
bilinear read at a vertex's texture coordinates takes only its own chart's texels at mip levels 0 to 2 (the viewer's 2 x 2 mips).
Triangles longer than a chart are bisected at edge midpoints in every triangle sharing the edge, so the surface and its seams are
unchanged. The texel is 0.25 m at a region tile (its voxel when baked coarser) and the parent's cell at a parent. glTF: one primitive,
unlit double-sided material, texture and PNG image (8-bit RGB) per page, `TEXCOORD_0` as normalized unsigned 16-bit (core glTF 2.0), no
`COLOR_0`; the reader accepts the form of [0060](0060-structure-mesh-in-3d-tiles.md) so stale files still parse.

**Albedo by transfer.** A region texel's colour is the source surface's own: the prims are emitted again through the shared 2D prim loop
(warm caches), indexed by a bounding-volume hierarchy (`SourceIndex`, which the projector shadows use too), and each texel casts a line
along its normal three voxels each way; the nearest same-facing visible hit (0060's visibility: alpha at least 128/255, not under
terrain or water, in a column the region draws) gives the colour and the emissive flag; with none, the nearest kept sample's colour (0060's
rule). A parent's texel takes the colour of the child face its line meets first within three cells each way (facing the same way), else
of the closest child face, read from the children's published pages; the children are already lit, so parents are not lit again. This
keeps parents derived only from published children, as 0060's clustering does.

**Light.** A texel is graded by the renderer's own E2 code (`LightGrade.Shade`) with the frame of its 4 m cell, the region's prim lights
and projectors (the 2D light query and ranking), at its 3D point and face normal. Only the shadow test is new (`ShadowTracer`):

- Sun or moon: a binary ray, blocked by the structure solid of the bake's own voxel grid (its own body within two voxels excepted) and
  by the terrain's blended height inside the region square and over each adjacent region's square whose terrain is known
  (owner: a neighbour's terrain casts), for 256 m measured horizontally, as the 2D height field reaches; water never blocks, and the void
  has no ground or sea floor, so a ray over it passes. A structure texel's ray starts one voxel off its surface along its normal. A drape
  receiver meets the terrain from its own height, the one the 2D height shadow uses, and the structure solid from at most 0.25 m above it
  (lifted one bake voxel, up to 8 m at a coarse level, it cut `voxel / tan(elevation)` off every terrain shadow, and a reach
  of 256 m along the ray cut the shadows of tall terrain under a high sun short). The walk keeps integer voxel indices across brick skips, never moves backwards, takes a
  direction component under 1e-12 as zero, stops after at most the grid's columns, rows and layers plus two steps, and checks
  cancellation at a fixed interval (a walk could loop forever at a brick boundary).
- Projectors: [0047](0047-projectors-as-textured-frustum-lights.md)'s light, gate and frustum unchanged, and its shadow-map rules for
  the casters: the bake's source triangles, facing the projector (back faces culled), past `Near + 0.01` and not past
  `Near + Size` along its axis, not the projector's own prim, and opaque only (combined alpha 255); the terrain blocks over the whole
  segment to the projector's origin, as `TerrainCaster` does, from the receiver itself on the drape. Remaining differences,
  intentional: 3D hits the triangles exactly, with no depth raster, so no receiver-plane bias and no 2 x 2 filtering; the receiver is
  offset along its normal before the casters' test, one voxel on a structure and at most 0.25 m on the drape; a caster's alpha is read
  at the mip of the bake's voxel. Point lights cast no shadow.
- Emissive texels are not shaded. No haze, no display step and no water fog, as for the drape: those model the overhead camera and the
  viewer's display, and a 3D viewer looks from any angle.

**The drape.** Still the renderer's own passes with no prim drawn, in the order base colour, grade (traced sun share from the bed, local
lights and projectors with traced shadows), water fog, water surface (its own traced sun share; local lights add nothing to it). Every
drape ray (sun, projectors and the local lights' points) starts at the drape pixel's own point of the 3D ground, at sample
`255 x / (W - 1)` (the mesh's texture-coordinate rule), not at the 2D pixel centre, so a sloped drape is not shaded by its own terrain.
The 2D tile keeps its height-field shadows and projector depth maps: the traced path runs only for the drape and the
structures, behind interfaces (`ISunShadow`, `IProjectorShadow`, `IDrapeShadows`) the 2D passes already took, so 2D output is unchanged.

**One bake per region.** The drape needs the bake's voxel grid, so a region's terrain-and-drape content and its structure content are
baked together and reused together (owner, 2026-12-14): the reuse key adds the lighting version, the drape's inputs (size, environment
field, light rows, terrain textures, classic colours), the neighbour mask and which prims are another region's; the processed store's
record (format 4) keeps both names and the structure's extent and geometric error, so a reused region's node box needs no decode of its
pages. A region whose environment or lights change is baked again, as its 2D tile is redrawn. The environment, light,
terrain, prim and adjacent-terrain reads before the bake run under the render deadline with it; a database open now ends
at the caller's cancellation, since the driver held an unanswered open until its own connection timeout; a failed bake keeps the
region's published drape and structure. An open abandoned so is disposed when it ends, which frees its pool slot or gives a late
success back to the pool, and its late failure or cancellation is logged at debug; a fault that lands while the caller
cancels is routed the same way.

Accepted costs (owner): every update reads the eight neighbours' terrains (up to eight more connections and eight 512 KiB
height fields) and hashes them into the reuse key before the reuse check, and a terrain edit anywhere in a neighbour changes the key and
bakes the region again. Both follow from a neighbour's whole square casting up to 256 m and deciding the seam's ground; keying on a hash
per neighbour terrain revision, cached, is the way out if startup time comes to matter.

**Seams with a neighbour (owner 2026-12-15).** Along an edge or corner with a member region, both regions bake
the same solid in a band of four voxels each side of the edge: no ground there (the two terrains differ), every prim occupies, every
point of one is visible. Along an edge the band's solid is that of a strip: a separate voxel grid over the edge's length and the 8 m
margin each side, holding the same prims and the same ground in both regions and flooded from its own sides and top, so both fill its
enclosed air alike (the whole grid's flood depends on each region's whole grid, and each truncates the other's side at its margin; the
an earlier version used the occupied voxels alone there, which meshed closed objects along the edges as hollow strips and cost `lab-04` 1.6
times its bake time and 2.5 times its bytes). In the corner squares the solid is the occupied voxels alone. Both regions mesh one cube past the edge, apply the
support filter from samples on both sides, then cut every triangle exactly at the edge (`EdgeCut`, a canonical edge order and welded cut
points); the decimator keeps every vertex on the edge where it is and never joins two vertices on an edge line that were not joined, nor
moves one onto a line. For the two solids to agree, every lattice is grid-wide: sampling lattices are aligned to the grid's coordinates,
the grid's extent is whole bricks past the square, its heights start on a grid-wide brick lattice, and a point is rounded to 2^-10 m
before it is sorted into a voxel, because neighbours emit the same prim in frames 256 m apart in single precision.

A face lying exactly in the edge plane goes to the region that owns the prim that made it (owner), not to a fixed side: each source
triangle carries its prim's owner as a block code that orders regions by grid position in every frame, the grid keeps the least owner of
the occupied voxels either side of each shared edge line (4 bits per voxel of the plane, counted in the grid's line), and `EdgeCut`
gives a face in the plane to its owner's side. The two neighbours must also read the same inputs near the edge, so the production bake
reads the adjacent regions' terrains, under the render deadline, into a neighbourhood: each block's ground in the margins and strips,
the terrain that casts (Light), and the altitude rule decided alike in both frames (a prim centred over a known block at or above that
block's region's line is left out; the 2D rule omits only prims centred in the region's own square, so a straddling prim above its
owner's line was drawn by the neighbour alone). The adjacent terrains are part of the reuse key. The two open rims are then the same
vertices and edges.

Parents keep their edge while clustering (owner; no skirt): a child vertex on a parent's border is pinned there and clusters only with
vertices on that border line, on the world-aligned cell grid restricted to it; a border cell's position is the exact mean of the distinct
positions of its rim members (the children's open edges along the border, which the neighbouring parent's children have bit for bit), so
a face lying in the border plane, which one side only has, does not move it; a border cell with no rim member takes the mean of its
members' distinct positions, so a vertex an atlas split at a chart seam does not weigh twice (the grandparents' seam); a
repeated triangle is dropped, but next to a border (an edge along a border line) only one facing the same way, so a border edge is open
only where a child's rim is (elsewhere the opposite copy of a fold or of a sheet thinner than a cell only doubled its
triangles, the material being double-sided); of the two opposite copies away from a border the one whose child face points further up is
kept, the first for a vertical sheet, so a thin roof seen from above shows its top and not its ceiling whatever the triangle order;
the decimator keeps border vertices locked. Sibling parents then share their
border edges bit for bit.

**Void edges.** A region's eight neighbour positions form a mask; a position is occupied when the grid map holds a member region there
(online, or offline with a known position; a member with an unknown position, [0061](0061-skip-members-with-unknown-positions.md), is
not on the map). Over the void the region's own prims are drawn whole and closed however far they reach (owner, 2026-12-14): they are
emitted without the input margin, the grid grows past the square to hold them (up to the far side of the next grid cell, 256 m), the
void has no ground and no sea floor, so their parts under the water are drawn too, and only they occupy and colour there; nothing of
another region is drawn over the void. The memory budget and the coarsening fallback still apply. The mask is part of the key, and
[0019](0019-typed-configuration-and-incremental-refresh.md)'s neighbour redraw already re-renders a region when a neighbour appears or
leaves, so it is baked again and cut. The drape and the 2D tile stay per region.

**Fitted node boxes (owner, 2026-12-14).** A node's box is the union of its own square and content and its children's boxes,
from the leaves up, and the root's is the union of the top nodes'; heights as before. The constant 8 m `Tileset.Overhang` is gone. A
reused region's extent comes from its record; a read-back index keeps each node's extent.

**Memory.** The stop lines count the bounding-volume hierarchies' nodes, the per-triangle normals and the charts' texel lists
(`TriangleBvh.Bytes`, `SourceIndex.BytesPerSource`, `StructureAtlas.BytesPerTexel`), and the grown void grid by its columns and bricks;
the production lines stay inside the 1,536 MiB budget per bake, checked by a test.

## Consequences

Structures now look like the 2D map's objects from any angle, with shadows the 2D tile cannot show (overhangs on walls, structures on
each other), and neighbours and their parents meet exactly. The cost is bake time and bytes: Region A 5.0 s per region bake (drape
included) and 201,784 structure bytes; `lab-04` 12.5 s and 861,824 bytes, peak memory 745 MB (0060: 2.8 s and 74,324 bytes, 7.3 s
and 735,724 bytes, without the drape; the earlier occupied-voxels band: 4.7 s, and 19.3 s with 2,141,204 bytes). The strips
and the owner planes cost Region A about 0.3 s. The texture phase is the largest new cost on dense regions. Every vertex on a member edge stays where it
is, so a region dense up to its edges keeps more triangles there. Over the void a region's content can reach far past its square and is
drawn under the water as well.

Limits: shadows are hard-edged at texel resolution, with no penumbra and no ambient occlusion; terrain ridges thinner than 0.25 m along a
ray and sun casters within one voxel of a receiver (0.25 m on the drape) are not seen; a structure texel meets the terrain from one voxel
off its surface, so at a coarse level a terrain shadow on a structure is shortened by up to that voxel / tan(elevation); nothing beyond the grid's extent casts on the sun's way; a texel's
colour is the nearest source surface along its normal, so colour can bleed across a joint within three voxels; parents are not relit,
so their light is the children's mixed by transfer; the drape on a reused region is the stored one, so a change only the drape would show
(a light) bakes the structures too. The sun share is binary per texel and the drape's shadow is traced from the drape's own samples, so
2D and 3D shadows differ in detail by design. Region seams are exact when both neighbours bake the same inputs at the same voxel: content
within about half of 2^-10 m of a voxel boundary can still be sorted differently, and a tile baked coarser after a stop line meets its
neighbour only within its voxel (0060); the two neighbours agree only when both read each other's terrain (a neighbour with no terrain row
is taken as unknown, any other failed adjacent read fails the bake); a closed object reaching more than the 8 m margin across a seam is opened at the strip's far side, so its inside within the
band is meshed as a hollow strip (out of sight, but meshed, textured and stored; it is most of what the development grid's lab regions
still cost over the pre-band bake); at a corner whose diagonal position is void both regions draw their own objects whole over that void
block, so the last cube before the corner can be cut differently (5 of 13,328 rim edges on one development-grid pair). Sibling parents'
rims are bit-identical up to the grandparents (zoom 3); above them, where a thin sheet's two rows merge on a border into opposite pairs,
whether a border edge is used an odd number of times depends on which interior cells the pairs' far vertices fall in, which the two
sides can split differently, so their rims can differ (a 0.8 m slab across a region edge: 3 open edges against 5 at zoom 4) while their
border positions stay identical; a differing rim can move a border cell's representative a level higher (accepted as a limit by
the owner, 2026-12-15). Glow is not drawn (deferred by
the owner).

Alternatives not taken: relighting parents (their children's light is already the region's; relighting needs the region's grid, which
parents do not keep); a separate drape cache (one bake keeps the drape's shadows consistent with its structures); the 2D height field
or projector depth maps for 3D shadows (they cannot see overhangs or walls); a texture-coordinate extension or mesh compression (core glTF stays
until measured); clipping at a void edge, or keeping the void's objects to the 8 m margin (owner, 2026-12-14); a constant
box margin (owner: fitted boxes); a skirt along seams or parents (owner, 2026-12-15: keep the edge on the edge instead; a skirt only as a fallback, put to the owner
first); a fixed east or north owner for faces in the edge plane (replaced by the prim's owner); the occupied voxels alone in the band
(an earlier version: hollow strips inside every closed object along an edge).

## Evidence

- Code: [structures](../../Source/Anaximander/Tiles3D/Structures/), [glb](../../Source/Anaximander/Tiles3D/Glb.cs),
  [tileset](../../Source/Anaximander/Tiles3D/Tileset.cs), [output](../../Source/Anaximander/FileIO/RegionTilesetOutput.cs),
  [store](../../Source/Anaximander/ProcessedData/ProcessedRegionStore.cs), [shadow sources](../../Source/Anaximander/Environment/ShadowSources.cs),
  [drape](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.Drape.cs), [program](../../Source/Anaximander/Program.cs).
- [StructureTextureTests](../../Source/UnitTests/Rendering/StructureTextureTests.cs): the atlas (ownership, gutters without bleed, page
  mean, determinism, mip levels 0 to 2 within their chart), splitting without cracks, the textured glb round trip (8-bit RGB PNG), colour
  bands kept at the region tile and the parent, an upward texel equal to the 2D pixel after haze, fullbright unshaded, point-light falloff
  equal to the 2D grade at the 3D point and normal, traced shadows (an overhang on a wall, a structure on the drape's ground, a ridge on a
  structure, a projector's shadow on a wall, the projector's caster rules), the tracer's bounds (rays from brick boundaries with tiny and
  negative-zero components, a projector straight above a whole-metre receiver, a deadline stopping a long trace), the drape's rays from
  its own samples on sloped ground, the void with no ground across the whole square, two neighbours' rims identical bit for bit and
  their parents' at zoom 2, a terrain shadow on the drape as long as the 2D height shadow's at voxels of 0.25, 2 and 8 m under a 2 degree
  sun and of a 400 m mesa under a 73 degree sun, a face in the edge plane kept by its prim's owner on either side, a straddling object above its owner's
  altitude line left out by both, sibling parents' rims bit for bit at zoom 2 and 3, a neighbour's terrain casting and the void's not,
  the reads before the bake cut by the render deadline (`StructureBakeTests`), a structure's shadow on a coarse bake's drape from at
  most 0.25 m up, a terrain caster more than 256 m away across casting nothing, a ridge shading a projector's drape receiver at an 8 m
  voxel as `TerrainCaster` does (each fails with its cap removed), a thin slab across a region edge meeting itself up to
  the grandparents (positions to zoom 4), an abandoned pooled open giving back its slot with its late failure logged, a late successful
  open going back to the pool against a fake server, and `Abandoned` observing a faulted, a cancelled and a completed open and disposing
  each (`AbandonedOpenTests`), an object over the void whole and closed 46 m out and under the water, a lit region and its parents byte-identical
  across bakes, void edges (cut with a neighbour, a corner, another region's prim not drawn over the void, a neighbour appearing changes
  the key and the region is baked again and cut), every vertex inside its node's box and its ancestors', and the production bake (drape
  shadowed by a tower; drape and structure reused together; another sky baked again). [StructureBakeTests](../../Source/UnitTests/Rendering/StructureBakeTests.cs):
  record format 4, the memory phases at the production lines, a parent keeping a sheet's other side only next to its border and keeping
  the upper copy elsewhere in either triangle order (a vertical sheet its first), and sibling parents placing a border vertex alike when
  one child holds its position twice.

## Amendment 2026-12-19: the transfer carries the PBR sample (ADR 0083)

The colour transfer of this decision (a texel's colour from the nearest source hit, graded by `LightGrade` with an emissive flag) now also carries the
hit's material. A texel whose hit is a PBR face (ADR 0083) is lit by `PbrShade`, with the view straight along its normal and the cone of
ADR 0083's averaged specular, and everything else, plants included, by `LightGrade` as before; the traced shadow, the display step and the parents' copying of
their children's lit pages (no relighting) are unchanged.

- The sample is not stored per triangle or per texel: the source triangle's sampler holds the face's material, the texel's data (including a
  normal-map tilt) is evaluated at the hit's barycentric weights into a stack-only record, and a kept sample (the nearest-sample fallback) holds a
  16-bit index into a per-region table of distinct face materials, in padding that was already there. `SourceTriangle` and `Sample` do not grow, so the
  memory phases and their stop lines are those of this decision.
- The reuse key gains a term only for a region with a PBR face (`PbrLightingVersion` 2), so every other region keeps its key and its bytes.
- Evidence: `StructureTextureTests.APbrRoofTexelIsLitAsThe2DTileLightsIt` and `AKeptSampleIsNoLargerThanItWasBeforeThePbrSideTable`.
