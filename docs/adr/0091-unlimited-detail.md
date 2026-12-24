# 0091. Unlimited detail as an operator's choice

- Status: Accepted
- Date: 2026-12-21
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Detail/DetailMode.cs` and `Detail/MemoryGate.cs` (new), `MapTileInfoOptions.DetailLimits` and its validation, `MeshLimits.Unlimited`,
  `SculptMesher.FinestSides`, the lifted budgets in `SurfaceRasterizer`, `SceneLights`, `EnvironmentField`, `OBBRenderer` (with its plants and drape) and
  `TileGenerator`, `StructureLimits.Unlimited`, `BakeCounts`, `RegionStructureBaker`, `VoxelGrid`, `RegionTilesetOutput`, `PlantContent.Compose`, the
  reuse record in `ProcessedRegionStore`, the reader's bound in `Glb`, and the wiring in `Program`. Synthetic regions only: not run on a grid, not
  loaded in the 3D page. Amended 2026-12-22 (a region too large for the machine): `Detail/BakeMemoryException.cs` (new), `MemoryGate.Limit`,
  `BakeCounts.Require`, `RegionStructureBaker`, `RegionTilesetOutput.HasStructures`
- Extends: [0024](0024-top-down-visibility.md), [0026](0026-coarse-prim-meshes-and-depth.md), [0029](0029-viewer-faithful-sculpt-geometry.md),
  [0030](0030-meshes-materials-and-processed-geometry.md), [0034](0034-environment-light-and-haze.md),
  [0036](0036-parcel-environments-as-a-per-pixel-frame-field.md), [0039](0039-linden-plants-as-top-down-templates.md),
  [0047](0047-projectors-as-textured-frustum-lights.md), [0060](0060-structure-mesh-in-3d-tiles.md),
  [0063](0063-textured-lit-structures-and-traced-shadows.md) and [0080](0080-linden-plants-as-instanced-species-models.md): their budgets stay the
  default and are lifted by one setting
- Supersedes: None
- Superseded by: [0093](0093-a-cell-size-instead-of-unlimited-detail.md) in part: the setting `DetailLimits` with its values `standard` and `unlimited`, now `auto` and a cell size in metres in
  `DetailCellSize`; the reuse rule; and the rows of the table for the voxel, the prim shapes, the texture chains, the sculpt grid and the margin. The budgets, what lifting them means and
  the memory gate stand
- Extended by: [0092](0092-animated-objects-as-a-still-frame.md): a mesh of an animated object is drawn up to the parser's bound in both modes; the share of 33,554,432 posed vertices a read is a budget, lifted with a cell size; the deadline of the reads before a 3D bake does not count the posing between them

## Context

Every stage of the renderer protects a tile, and the process, with a fixed budget: what does not fit is omitted (sculpts and meshes past the region's
triangle share, meshes past the output cap), coarsened (a region's 3D structures) or aborts the tile. On a 121-region render of 2026-12-21 three 2D
tiles left out 2,361, 1,060 and 1,828 sculpt and mesh prims, a few meshes were too large to draw at all, and 7 region structure bakes were made with
0.5 m or 1 m voxels, which also breaks their edges with their neighbours. The budgets assume 1.5 GiB for a 3D bake; the machine had 125 GB.

The owner asked for "an option to render without limits - would eliminate caps and thus render at 1/4m everything" (2026-12-21).

## Decision

**One setting.** `[MapTileInfo] DetailLimits` is `standard` (the default) or `unlimited`, in any case, from the file, `ANAX__MapTileInfo__DetailLimits`
or `--MapTileInfo.DetailLimits`. Any other value fails validation; the value is logged at start. It sits in `MapTileInfo`, beside `PixelScale` and
`RenderTimeoutSeconds`, because it governs the 2D tiles and the 3D tiles alike.

**Standard** is every budget as it was: the same bytes, the same content names, the same reuse keys.

**Unlimited** omits, coarsens and aborts nothing for a budget. What remains are the bounds that protect against malformed and hostile assets and the
ones a file format or an array imposes; where one of those would cap quality the work is split (more charts, more atlas pages) instead of coarsened.
Whatever still cannot be drawn at full detail is named in the log. Visibility rules, such as the altitude rule, are not budgets and are the same in
both modes.

### Every limit

| Limit (record) | Standard | Unlimited | Why |
| --- | --- | --- | --- |
| Raster triangles a tile (0026) | 262,144, else the tile fails | lifted (what a list can index, 2.1 billion) | budget |
| Raster pixel tests a tile (0026) | 268,435,456, else the tile fails | lifted | budget |
| Translucent layers a pixel (0024) | 16, else the pixel keeps the ground | all composited, in the same order | budget |
| Sculpt and mesh triangle share of a tile (0030) | 131,072, later prims omitted | lifted | budget |
| One mesh after exact simplification (0030) | 8,192 triangles, 16,384 vertices, else omitted | the parser's own 131,072 and 131,072 | budget; see below for the parser |
| Mesh triangle targets by footprint, simplifier work (0030) | 64 to 8,192; 524,288 pops, 16,777,216 steps | same | exact collapses only: no shape is lost, and stopping early leaves more triangles |
| Sculpt grid (0029) | 4, 8 or 16 sides by footprint | 32, the viewer's finest | chosen to save triangles |
| Prim light count (0034) | the 128 strongest | every light that reaches the region | budget |
| Parcel environments (0036) | 32 frames, 4 shadow directions | 256 (the cell table's byte, above the 129 a read can give), every direction | budget |
| Tree and grass shares (0039) | a quarter and an eighth of the raster budgets | lifted | budget |
| Projector shadows (0047) | 262,144 casters, 268,435,456 texel tests, else the tile fails | lifted | budget |
| Render deadline | `RenderTimeoutSeconds` for a tile, a region bake, a parent bake | none for drawing and baking; kept for the reads before a 3D bake and the re-reads of a reuse | a slow tile is wanted; a stuck read is not |
| 3D bake memory (0060) | 1.5 GiB a bake, two bakes at once | no line; the memory gate below, still at most two region bakes at once | concurrency gives way, not detail |
| 3D source triangles and asset share (0060, 0063) | 2,097,152, else prims omitted | 238,609,287 (nine coordinates each in one array) | budget; then an array |
| 3D occupancy points (0060) | 67,108,864, else prims omitted | lifted | budget |
| Voxel grid arrays, mixed bricks (0060, 0063) | 64 MiB, 131,072, else coarser | lifted | budget |
| Flood stack, kept samples (0060) | 134,217,728 and 4,194,304, else coarser | one array each (2.1 billion) | budget; then an array |
| Surface triangles before decimation (0060) | 3,019,898, else coarser | 214,748,359 (the decimator's ten numbers a vertex) | budget; then an array |
| Atlas texels (0063) | 8,388,608, else larger texels, then coarser | lifted: more pages | budget |
| Atlas page and chart size (0063) | 2,048 and 512 texels a side | same | the work is split over pages and charts, not coarsened |
| Coarser voxels, cells and texels (0060, 0063) | up to 8 m voxels, 8 times larger texels | not reached | follows from the lines |
| Height of 3D structures (0060) | 1,024 m above or below the lowest ground, silently | 8,192 m, with a warning | farther out a single-precision coordinate is coarser than the 2^-10 m lattice the seams rest on |
| Parent clusters (0060) | 2,097,152 and the memory left, else a coarser cell | 214,748,359 at the zoom's own cell | budget; then an array |
| Plants of a parent (0080) | the tallest 4,096 above its zoom's size | all above its zoom's size | budget; the size is the level's own density |
| Structure file read back (0058) | 256 MiB, now 2 GiB in both modes | 2 GiB | one array; a file is read only when its hash matches its name |
| Structure file written | 2 GiB | same | one array and glTF's 32-bit lengths; the region keeps its last 3D tile, with a warning |
| Mesh asset, header, inflate, nesting, value, slot, vertex, triangle and index counts (0030) | 16 MiB to 131,072 triangles | same | malformed and hostile assets |
| Texture bytes, dimensions, decode memory (0028) | 8 MiB, 4,096 a side, 4,194,304 pixels | same | malformed and hostile assets |
| Light rows, parcel rows and text (0034, 0036) | 4,096; 128, 512 KiB, 4 MiB | same, logged when cut | database text and counts are untrusted input |
| Distinct PBR faces of a region's fallback samples (0083) | 65,534 | same | a 16-bit index; past it a sample is lit as a legacy face |
| Plant template (0039) | 8,192 triangles | same | every species is under it |
| Mesh and sculpt caches, processed store, recorded misses (0025, 0030, 0060) | counts and bytes | same | they bound what is remembered, not what is drawn |
| Prim shapes (0026), texture chains (0027, 0065), drape (0067), plant pictures (0080) | 12 steps a circle; 32 or 64 texels a side; 1,024; 256 | same | the renderer's fixed representations, not budgets |
| Ocean ring (0051) | 2,048 tiles, else the repeating tile | same | outside every region |
| Live sprites (0056) | their own budgets | same | a request path, not a map tile |

### Memory

Without lines a bake can need any amount, so `MemoryGate` admits work by memory. A piece of work holds one lease and raises it before it allocates: a
raise that fits in 75 percent of the memory available now is granted at once, otherwise the work waits, and nothing new starts while work that already
holds memory waits. When everything that holds memory is waiting, the oldest goes on whatever it asks. So a lone bake is always admitted, large ones
run one at a time, and no two can wait for each other. "Available" is read at every decision: what the system has free plus what the process
already holds (`MemAvailable` on Linux), at most the runtime's limit, which a container's limit sets.

- A region bake raises its lease while its source triangles arrive, then once for the whole bake, by an estimate from its triangles and their surface.
  The estimate assumes every surface is visible, so a crowded region is overestimated (1.2 to 1.7 times, Evidence). From 1.5 GiB up, the estimate and
  afterwards the need by the bake's own counts are logged.
- A 2D render raises one only past the standard triangle budget, a doubling ahead of its lists. A parent raises one from 256 MiB, for its children's
  meshes and then its bake; it takes no bake slot, since holding memory while waiting for a slot could wait for ever.

Until the amendment below, a lone bake that needed more memory than the machine has was announced in a warning and tried. It could fail or be killed.

### A region too large for the machine is skipped (amended 2026-12-22)

One enormous or hostile region could get the process killed, and again at every start. Owner, 2026-12-22: "S to region skipping for now yes. Later we might explore subdividing."

**The limit** is 75 percent (`MemoryGate.Share`) of the memory the process could have with everything else idle: the runtime's own limit, which is the physical memory, or in a container
with a memory limit the 75 percent of it that the runtime gives the managed heap, so 56 percent of the container's limit. The rest is for what the counts leave out: the process itself and
its caches, the collector, and other programs. With 125.7 GiB of physical memory the limit is 94 GiB, in a container of 8 GiB 4.5 GiB. What is free at the moment plays no part: work that fits in the limit waits
for its turn, and runs alone if other programs leave less.

**By counts, never by the estimate**, which runs 1.2 to 1.7 times too high and, for a small region, several times. A bake whose estimate passes the limit asks the gate for the limit, waits
until it is alone, and counts as it goes. Before it takes memory it adds up, by the figures of the stop lines, what that phase needs with what is counted until then: the list of
source triangles and their textures before each growth, the grid's arrays, each 256 mixed bricks, the flood's stack and the samples before each growth, the marching-cubes triangles, the
sources read again with their index, the atlas's texels before a page is made. Past the limit it stops. The counts only grow, so a bake that is stopped would have passed the limit
by its finished counts too, and one that is not is the same to the byte.

**What the region gets**

| Published 3D tile of the region | Result |
| --- | --- |
| With structures, its files in place | Kept as it is, with the look and plants it was made with. Later edits of the region do not show in 3D |
| None, or without structures, or damaged, or the region was at another place at its last bake | A new tile of its terrain, water and plants, as for a region whose structures are omitted. It follows the region's edits |

- One warning names the region, what it needs at least, the limit and which of the two it got.
- Its parents are made from what is published: the kept structures, or its ground alone. The tileset is complete either way.
- **No record.** The reuse record of a kept tile stays, and still names that tile and its inputs: the region changed back is reused without a bake. The next update of the region, the next
  start, and so a machine with more memory, tries again. A region that is skipped costs each start its bake up to where it stops.
- The 2D tile is drawn as before. `auto` has no such limit: its budgets are far below.
- **Not covered:** a parent's bake and a 2D tile without budgets still run alone whatever they need. A region past the limit is drawn in 2D before its 3D bake.

**Subdivision could follow**: the same region as squares of 128 or 64 m, each with a grid, a surface and an atlas of its own, so the need of one bake falls with the
square and only the sources are read for each. The seam bands of 0063 would then run along the squares' edges, and the children would replace the region's one structure content. The limit
and its counts would decide per square, and skipping stays for a square that is still too large.

### Reuse when the setting changes

A region bake that no standard limit touches gives the same bytes in both modes, and it is known after the bake whether one did: a standard bake knows
what it left out, and an unlimited one compares its counts with the standard lines. The reuse record says so (`limit-free` after its format
number). Such a region keeps the standard key in both modes and is reused across a change. A touched one has a key of its own under unlimited, so each
mode bakes it after the other. A region with a sculpt counts as touched, as its grid differs. A record written before this one does not say, so
**switching to unlimited bakes every region last baked by an earlier build once**; a standard run goes on reusing it. An earlier build does not read
the new records and bakes such regions again.

Parents do not record what coarsened them, so all of them are made again after a change of mode (the index's `tilesetVersion` ends in `-unlimited`);
unchanged ones keep their names. 2D tiles are drawn at every start in either mode.

## Consequences

- The costs are the operator's to accept: a crowded region takes several times as long, many GiB for the largest, larger files and a 3D page with more
  to load. Two regions that fit side by side may run one after the other.
- 2D detail also follows `PixelScale`: 0.25 m a pixel is 1024.
- **Still short of 0.25 m in unlimited:** a circle has 12 sides, so a 20 m cylinder is up to 0.34 m from round; a prim texture is kept at 32 texels a
  side, so a repeat longer than 8 m is coarser than 0.25 m. Both are choices of 0026 and 0027 for every tile, not budgets, and changing them would
  redraw every region.
- A mesh over 131,072 triangles or vertices is refused by the parser in both modes, with a warning.
- `RenderTimeoutSeconds` no longer ends a runaway tile. Database commands and asset reads keep their own timeouts and cancellation is checked in every
  loop, so the operator can always stop it.
- `MeshLimits` is the one place a later kind of mesh takes its output budget from.

Alternatives not taken: larger budgets set one by one (the operator would have to know each); a memory figure in the configuration (the available memory
is measured, and a wrong figure coarsens or fails); splitting a region into several structure contents (the pages already split what grows; 2 GiB is far
off); redrawing everything at every change of mode (the touched regions are known).

## Evidence

- Standard mode against `8675a24e`, the same probe built on both and run in Release: four 2D tiles (256 and 1024 px, 7 and 61 meshes, sculpts and boxes,
  lit and shadowed; one omits 42 prims) and three regions published with their zoom 2 and 3 parents (an ordinary one, the same with void edges, and a
  city that coarsens to 0.5 m): the pixel hashes, reuse keys, file names, sizes and hashes and the index are identical, 40 lines of 40. A reuse key and
  the standard lines are pinned by `UnlimitedDetailTests.StandardLinesAndKeysAreWhatTheyWere`.
- The city (784 textured towers of 5 x 5 x 14 m, one region, each mode in its own process, on a busy machine):

  | | Standard | Unlimited |
  | --- | --- | --- |
  | Voxel and texel | 0.5 m | 0.25 m |
  | Triangles | 61,246 | 123,886 |
  | Atlas | 8,388,608 texels, 2 pages | 16,777,216 texels, 4 pages |
  | Structure file | 3,198,144 bytes | 8,456,320 bytes |
  | `3d/` with two parents | 7,782,130 bytes | 13,196,571 bytes |
  | Bake with its drape | 25 s | 64 s |
  | Peak resident memory | 1,293 MiB | 4,177 MiB |

- The estimate against the need by the bake's counts: the city 6,564 and 3,802 MiB, 40 sloped sheets of 60 x 60 m 7,302 and 5,078, 31 meshes with boxes and
  sculpts 729 and 587, 6,000 small boxes 714 and 472.
- A structure file of 312 MiB, over the earlier reader's bound, is published, read back and composed into its parent.
- [UnlimitedDetailTests](../../Source/UnitTests/Rendering/UnlimitedDetailTests.cs), [MemoryGateTests](../../Source/UnitTests/Rendering/MemoryGateTests.cs) and
  [DetailLimitsSettingTests](../../Source/UnitTests/Configuration/DetailLimitsSettingTests.cs).
- Amendment of 2026-12-22: [BakeMemoryTests](../../Source/UnitTests/Rendering/BakeMemoryTests.cs), with an injected memory figure. A region of eight sheets estimated at 306 MiB and counted at
  71 bakes at a limit of 71 MiB to the same bytes, and is stopped at every lower limit tried where a phase passes it: before the grid, in the flood, in the surface; the atlas is asked
  apart. The runtime was seen to report 1,536 MiB in a scope limited to 2 GiB.
- Not run: a real grid, the 3D page on unlimited output, a container with a memory limit, a real region that needs more memory than the machine has.
