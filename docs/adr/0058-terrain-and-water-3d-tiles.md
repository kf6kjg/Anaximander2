# 0058. Terrain and water as a 3D Tiles tileset beside the 2D map

- Status: Accepted; partly superseded by 0063, 0067, 0068, 0070, 0074 and 0077
- Date: 2026-12-06
- Recorded: 2026-12-06
- Kind: Change
- Historical evidence: Not applicable
- Implementation: amended 2026-12-06 after a review (findings fixed; by the
  owner's decisions, retention is age-based and RTIN is rewritten from the paper with a true per-sample bound; amended again after
  two further reviews
  (findings fixed)); `Tiles3D/Rtin.cs`, `Tiles3D/TileMesh.cs`, `Tiles3D/Glb.cs`, `Tiles3D/Tileset.cs`, `FileIO/RegionTilesetOutput.cs`, `OBBRenderer.RenderDrapeAsync` (`Renderers/OBBRenderer/OBBRenderer.Drape.cs`, and the haze switch of `DrawObjectsAsync`), `TileGenerator.RenderRegionDrapeAsync`, `[Tiles3D] Enabled` and `RetainHours`, the startup commit in `Program` and the update commit in `MapUpdateCoordinator`. Container-free unit tests, a process integration assertion, dev-grid batch runs with a byte-for-byte 2D comparison and a CesiumJS load in headless Chrome (Evidence); not run against an operator grid, not measured on large grids; reviewed three times, every finding resolved
- Extended by: [0060](0060-structure-mesh-in-3d-tiles.md), static structures as a second content on the same nodes; [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md), the 3D ocean as a second family of owned tiles beside the region tree
- Supersedes: None
- Superseded by: in part, [0063](0063-textured-lit-structures-and-traced-shadows.md): only the drape clause "E4 shadows from the terrain-only height field (terrain self-shadowing; no prim casts a shadow, because no prim is drawn)"; the drape now takes the structures' traced sun and projector shadows. And in part, [0067](0067-constant-quarter-metre-region-drape-stored-as-jpeg.md): "the drape follows `PixelScale`" and the PNG drape (a region tile's drape is a constant 0.25 m per texel stored as JPEG q85; parents keep following `PixelScale`). And in part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): "one unlit material" and the opaque water over the terrain for a region tile with water (the terrain shows the unfogged lit bed under a blended baked-water primitive), and parents without water (their heights now come from the children's terrain, their water is rectangles at each child's height). Everything else stands. In part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): "skirts 1 m below the mesh's lowest point" (skirts now hang to a common floor of 0 m, 1 m below the lowest point only for a region with ground below 0) In part, [0074](0074-outward-skirts-as-a-darkening-cross-section.md): "Skirts show the region's edge colour as a wall" (skirt vertices shared the terrain's vertex list and sampled the drape at the edge, so the texture streaked down the wall; the skirts are now their own primitive, coloured per vertex from the drape's edge and darkening with depth) In part, [0077](0077-skirts-built-by-the-page.md): the server writing the skirts at all (the skirt walls below every boundary edge of the surface): the page builds its own from the terrain mesh's border and ignores the server's skirt primitive until [0078](0078-3d-output-trimmed-for-the-reference-page.md) stops shipping it; the surface mesh, its seams and everything else here stand.

## Context

3D region maps are served beside the 2D tiles. Owner direction (2026-11-16, restated here for completeness):
the format is glTF 2.0 binary tiles organized as a [3D Tiles 1.1](https://docs.ogc.org/cs/22-025r4/22-025r4.html)
tileset; the hierarchy mirrors the 2D zoom quadtree; terrain is a mesh from the 256 x 256 height doubles, simplified so flat areas use
few triangles, draped with the renderer's terrain-only pass (not the public 2D tile, which would paint roofs onto the ground); water is a
flat plane at the region's water height; coordinates are grid metres in a local frame, not WGS84, and the region grid stays the only
coordinate contract; the output is public, under `MapTilePath` in a `3d/` folder, on by default. The pipeline is the 2D one: the same change
notifications, the serialized update and output lease ([0018](0018-update-queue-and-output-lease.md)), per-file atomic replacement
([0017](0017-skia-ownership-and-png-zoom-caches.md)), cleanup only from an authoritative snapshot
([0011](0011-database-compatibility-and-authoritative-snapshots.md)) and only of recognized owned names
([0019](0019-typed-configuration-and-incremental-refresh.md), [0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)).

The risk this stage carries is the torn tileset: an index is read across many files, but writes are atomic only per file. The owner's
standing decisions apply: one renderer evolving in place (no second renderer, no fallback), lighting baked into the picture (no normal
maps or height maps for viewer lighting), and the default environment drawn by its own values ([0049](0049-the-default-environment-follows-eep.md)).
Structures are later work and not part of this record.

## Decision

**Frame.** The tileset frame is the grid frame: right-handed, z up, metres; x grid east, y grid north, z the simulator's height. Its origin
is region (0,0)'s south-west corner at height 0, so region (X,Y) covers x in [256X, 256X+256] and y in [256Y, 256Y+256]. The content-less root
carries an explicit identity `transform`; every other tile carries the translation from its parent's frame to its own south-west corner, and
its bounding `box` is in its own frame. A viewer places the grid with its own model matrix; nothing here is geographic. glTF content is y up as
glTF requires, and 3D Tiles' fixed y-up to z-up rotation applies, so a glTF position is (east, up, -north) in tile-local metres. Image row 0
of a drape is north, as in the 2D tile. In a region tile each height sample s (0 to 255; the 257th repeats the 256th) takes the centre of the
pixel the tile renderer draws it at: u = (min(s, 255) x (W-1) / 255 + 0.5) / W, and v the same from the north edge, so the drape's colours,
shadows and shoreline sit on the geometry (amended after review). Parent tiles map their square onto the unit square
(u = east / size, v = 1 - north / size).

**Tree.** Nodes are the 2D quadtree's: zoom 1 is one region, zoom z covers 2^(z-1) regions per side aligned as the 2D zoom tiles
([0005](0005-coordinate-tiles-and-zoom-hierarchy.md)), up to `HighestZoomLevel`. A content-less root holds the top-zoom nodes. Refinement is
`REPLACE`; geometricError is 0 for a region tile and 8 x 2^(z-1) m above it (a refinement hint, not a measured error), twice the top's for the
root.

**Region tile.** A 257 x 257 grid of the terrain's heights (sample i at i metres, the 257th row and column repeating the 256th so the mesh
reaches the region's edge), simplified by a right-triangulated irregular network (RTIN) so that every sample lies within 0.25 m of the
triangle covering it (amended after review: a triangle's error is the largest vertical distance of any sample it covers from its
plane, and the error at a hypotenuse midpoint is the largest over both triangles sharing it and their descendants, so the mesh has no
cracks; it was the midpoint's error alone), plus skirts 1 m below the mesh's lowest point along every boundary edge, so neighbouring
tiles and levels never show gaps; and a
water quad over the whole region at its water height. Heights stay doubles through meshing and simplification and become float32 only in the
written accessors. One unlit material (`KHR_materials_unlit`, double-sided) carries the drape as its base colour texture, embedded as PNG,
for both primitives at the same UVs: the opaque water quad therefore shows exactly the 2D map's water (the fogged bed and wavelets) and hides
the terrain below it, and where terrain meets water both show the same texel.

**The drape.** The tile renderer's own passes with an empty prim list, at `PixelScale`: the terrain pass, E1 water fog, E2 light grade
(hillshade, night, prim lights from the light query), E4 shadows from the terrain-only height field (terrain self-shadowing; no prim casts a
shadow, because no prim is drawn) and E7 wavelets on water; E3 haze is skipped because it models the map's overhead camera. With
environments disabled it is the classic terrain pass and palette water. This is the one renderer, called with no prims; nothing new decides
how ground looks. The lighting is baked into these pixels.

**Parent tile.** A 257 x 257 grid at 2^(z-1) m spacing sampled from the children's published files: the highest of each child's terrain and
water triangles at each point (skirts are vertical and add nothing), NaN where no child exists, simplified by RTIN with every sample
within 0.25 x 2^(z-1) m. RTIN splits every triangle that mixes empty and present samples, and only fully present triangles are kept, so
empty quadrants have no geometry
and the edge meets the present child exactly. Its drape is each child's drape scaled into its quadrant with linear sampling. Parents carry no
separate water: the opaque, drape-textured water is already the visible surface they sample. Like 2D parents, they are composed from
published children (here float32), not from source data. The texels of an empty quadrant are the present quadrants' adjacent edge extended
into it (a horizontal neighbour's edge column, else a vertical neighbour's edge row, else the diagonal one's corner texel), so trilinear
mipmaps never darken the border of what is drawn (amended after review). Because a whole region drape is scaled into its quadrant,
parent drapes keep the region drape's half-pixel offset (it spans the renderer's pixel centres rather than exactly 0 to 256 m): under one
parent texel, so the sample-to-pixel mapping is exact only for region tiles.

**Names.** `3d/tileset.json`, and `3d/<z>-<x>-<y>-<hash>.glb` where z is the zoom (1 to 24), x and y the node's aligned south-west region
coordinates in decimal without leading zeros, and hash the first 16 lowercase hex digits of the SHA-256 of the file's bytes. The writer is
deterministic, so unchanged content keeps its name and file. Nothing else this application writes ends in `.glb` or lives in `3d/`, and 2D
cleanup never enters `3d/`, so the names cannot collide with 2D or other owned names.

**Write order**, inside the serialized update and the output lease, and alike at startup before the coordinator exists:
1. Each rendered region's tile is written under its content name (atomic, unreferenced) and staged; staging is cleared at the start of
   every coordinator update, so a failed or cancelled update's tiles are never published by a later one. The tiles staged for a 3D commit
   that failed and was deferred are kept for a later commit, even if that update then fails at a later step (its processed-data cleanup or
   cancellation): they were fully rendered and their 2D tiles already written by that update.
2. After the 2D zoom and the 2D cleanup, every ancestor whose children changed (every ancestor at startup) is recomposed bottom-up, each
   under its content name. An existing regular file with that name whose bytes match its hash is kept.
3. Cancellation is checked, then `tileset.json` is replaced atomically, last. The in-memory index becomes the new one.
4. Only with an authoritative membership snapshot, under the database's cleanup lease, the content files of ours that the new index does not
   name and that have been unreferenced for longer than the retention period are removed.

**Retention** (owner decision after review). A content file the published index stops naming stays on disk for `[Tiles3D] RetainHours`
(default 24, 1 to 720). The age is an extra condition on top of the ownership rules above, never a replacement: whatever the age, only our
names, only non-empty regular files, only from an authoritative snapshot. The current index always protects its own names, and a name it
names again leaves retention; superseded again, its clock starts over. When each unreferenced name became unreferenced is kept in memory
only, as a monotonic timestamp (`TimeProvider.GetTimestamp`), so a wall-clock step, forward or back, cannot remove a file early;
a suspended host's monotonic clock may pause, which only keeps files longer. The clock starts for a name a commit supersedes
at that commit; for every unreferenced owned name on disk when the process starts, at the start; for anything else a cleanup pass finds,
then. There is no manifest, so after a restart nothing is removed sooner than the retention period after the
start. Cleanup runs on every authoritative commit and removes only expired names.

**Viewer contract.** A reader sees the old tree or the new one at any moment, and a viewer that reloads `tileset.json` at least once per
retention period never meets a missing file. An operator who puts a cache or CDN in front should serve `3d/tileset.json` with a max-age (or
revalidation) well below the retention period. The `.glb` files may be served as immutable with a long max-age, because their names change
whenever their content does.

Once the index is replaced, cleanup is deferrable: cancellation then stops it quietly and `Commit` returns normally; a later authoritative
commit removes what has expired (amended after review). The coordinator's next step, the processed-data cleanup, still observes the
cancellation, so that update as a whole is reported as cancelled and its 2D bookkeeping is retried by the next update; nothing is torn and
the retry converges. A file that cannot be removed is warned about and the rest are still removed; any other cleanup failure
stops cleanup with a warning. Neither fails the commit, which has already published.
`Commit` also takes a non-authoritative mode (no region tile dropped, nothing removed). It is reachable only from tests: startup and every
update refuse to render at all without an authoritative snapshot (amended after review). An offline member keeps its published
region tile; a member never rendered from data has none. A full rebuild (startup) verifies every carried-over region tile (a regular
file whose bytes match its hash) before keeping it, so damage from outside never stays published even without parents (amended after review).
While a parent is composed, a child written or composed for this same commit that cannot be read back fails the 3D commit, which
the next update retries (amended after review). A carried-over parent child that cannot be read is derived data and is rebuilt from
its own children, which stay in the tree, but only when its file is missing or a damaged regular file. A name now taken
by a link, directory or special file is the operator's and is never rebuilt over: like a carried-over region child that cannot be read, or
a parent with nothing left to rebuild from, it leaves the new index with a warning naming the path, together with the subtree that can no
longer be published under it, and the parent being composed goes on with its other children. Nothing is published broken,
and the in-memory index matches the published file. At startup the published index (a regular file of at most 64 MB) is read as "the one it replaced"; an unreadable index is ignored with a warning.

**3D is isolated from 2D** (amended after review). Isolated: (a) the drape render and staging of a region: any failure
other than the caller's cancellation (the drape's extra database reads, its own render deadline, a content name taken by a link) is a
warning naming the region, which keeps its published 3D tile; (b) the 3D commit, at startup and in every update: any failure other than the
caller's cancellation (a tile that cannot be read back, a parent's content name taken by a directory, the index write, the cleanup) is a
warning; the published index is not replaced, the regions staged for it are kept, and a failed startup rebuild is owed. Neither fails or
stalls the 2D update or startup. The retry runs inside the next update, so it waits for the next notification: on a quiet grid 3D can lag
2D until one arrives. A batch run has no next update: the next run, which rebuilds everything, converges, and its exit code does not
report the 3D failure, only the warning does. While a commit is deferred, an update with no newly staged region skips it
until 5 minutes have passed on the monotonic clock since the failure, warning once per failure. This bounds a persistent
fault's cost to one full attempt per update that draws a region, plus one per 5 minutes, instead of the whole 3D rebuild in every
serialized update. Not isolated: the caller's cancellation, which propagates as before.
When `3d` or `tileset.json` belongs to the operator no drape is rendered at all. A swallowed drape failure is not retried by itself:
the region's 3D tile stays behind its 2D tile, with a warning each time it happens, until the region is rendered again by its next change
or the next restart.

**Ownership.** Ours: `3d/tileset.json` (replaced, never deleted) and non-empty regular files in `3d/` whose names match the content pattern.
Never touched: symbolic links, directories, empty or special files, every other name and anything outside `3d/`'s top level. A `3d` that is a
link or not a directory, or a `tileset.json` that is a link or not a non-empty regular file, is the operator's: 3D output is skipped with one
warning and nothing in `3d/` is written or removed. A content name taken by a non-regular entry fails that region's staging or the 3D
commit with a warning naming it, never the 2D update.

**Configuration.** `[Tiles3D] Enabled`, default `true`. False does no 3D work and leaves an existing `3d/` folder as it is.
`[Tiles3D] RetainHours`, default 24, 1 to 720 (Retention). The drape follows `PixelScale` and the tree `HighestZoomLevel`.

## Consequences

Every region render also draws its ground once more (terrain pass, grading and a terrain-only shadow sweep, without the prims) and reads its
terrain, environment and lights again; startup reads back every 3D tile to compose the ancestors. Measured on the development grid (12
rendered regions, `PixelScale = 512`, JPEG 2D tiles): 44 nodes, 5.3 MB of 3D output, region tiles 0.19 to 0.43 MB, the startup 3D commit about
1 s (0.85 to 1.3 s on a shared machine). The per-sample RTIN bound added 0.4% triangles and 0.16% bytes over the midpoint measure on
that grid (127,263 against 126,735 triangles; 5,336,452 against 5,327,944 bytes). Not measured on a large grid. The drape is PNG at
`PixelScale`, so 1024 px would make region tiles roughly four times larger; the
size budget remains unset.

2D output is unchanged byte for byte: the drape is a separate bitmap and the renderer's only change is a switch that skips haze for it.

Skirts show the region's edge colour as a wall where a region borders open ocean or a neighbour at a different height. The water quad covers the
whole region, also where the terrain is everywhere above it (two hidden triangles). Lights from prims that are not drawn in 3D still light
the ground they reach, as in the 2D tile. Retention costs disk: roughly one region tile plus its ancestor chain (a few hundred kB to a few
MB at `PixelScale = 512`) per region edit within the retention period. A viewer that keeps an index longer than the retention period can
meet missing files and must reload the index. Turning the feature off leaves the folder for the operator to delete. The tree uses the 2D zoom
depth even for a small grid (a chain of single-child parents), which costs a few small files.

ADR 0018 leaves running a batch process against the output of a live server to the operator. With 3D this has one more consequence: each
process's cleanup keeps only the files named by its own in-memory indexes, so a concurrent second writer deletes files named by the other's
live index once they are older than its retention period, counted from its own in-memory clock. `BeforeIndexReplaced` is a test hook. It
is internal, visible only to the test assemblies, and production never assigns it.

`Tiles3D/Rtin.cs` is written from the published algorithm (Evans, Kirkpatrick and Townsend, "Right-Triangulated Irregular Networks",
Algorithmica 30(2), 2001), not from another implementation (owner decision after a review, which found the first version a close port of
Mapbox Martini's ISC-licensed code). Its error pass is a memoized recursion over the triangle hierarchy in a fixed order with plain IEEE
operations, so its output is deterministic; it carries no third-party expression, so no third-party notice applies. With the midpoint
measure it reproduced the first version's triangles exactly on the test grids before the measure was changed.

Alternatives not taken: writing WGS84 or a geographic root transform (rejected by the owner's coordinate rule); a separate water mesh per
parent (the max-of-surfaces sampling shows the same thing with fewer files); keeping child heights in a private cache (published children
are the source of truth, as for 2D parents without raw caches); a separate drape renderer (one renderer only).

## Evidence

- Code: [rtin](../../Source/Anaximander/Tiles3D/Rtin.cs), [mesh](../../Source/Anaximander/Tiles3D/TileMesh.cs),
  [glb](../../Source/Anaximander/Tiles3D/Glb.cs), [tileset](../../Source/Anaximander/Tiles3D/Tileset.cs),
  [output](../../Source/Anaximander/FileIO/RegionTilesetOutput.cs),
  [drape](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.Drape.cs),
  [coordinator](../../Source/Anaximander/MapUpdateCoordinator.cs), [program](../../Source/Anaximander/Program.cs).
- [Tiles3DTests](../../Source/UnitTests/Rendering/Tiles3DTests.cs): RTIN coverage, orientation and every sample within the tolerance
  (0.25 m for a region tile, 0.25 x 2^(z-1) m for parents, also around holes); empty samples cut exactly at
  their boundary; region mesh bounds, skirts, water and UVs; glb parse-back (axes, unlit, PNG, deterministic bytes, truncation and corruption
  refused); names (content addressing, refused shapes, never a 2D or operator name); parent-last order checked at the moment before the
  index is replaced; unchanged content keeping its names and superseded files kept through the retention period and removed by the first
  authoritative commit after it, while files the index names are never removed however old; a name named again leaving retention and a
  second supersession restarting its clock; a restart restarting the clock (with an injected clock); cleanup never touching an operator
  file, a link, a directory, an empty file, a FIFO or our pattern outside `3d/`; non-authoritative commits dropping and removing nothing;
  cancellation keeping the old index, the in-memory index and every published file, with no temporary file; the operator's linked folder or
  linked index left alone; a restart reading the published index and leaving a damaged child out; the classic drape equal to the tile's
  ground pass byte for byte and the environment drape lit but without the tile's haze. First review additions: a failed drape (read error,
  own deadline, file error) is a warning and keeps the published tile, while caller cancellation propagates; no drape is rendered
  when the operator owns the index; a tile written in the commit that cannot be read back fails it, and a damaged carried-over parent
  leaves with its subtree, memory matching the file; a cancel after the index is replaced returns normally and defers cleanup; a
  restart's rebuild drops deleted or damaged carried region tiles at `HighestZoomLevel = 1`; renderer-pixel UVs; empty quadrants
  filled from their neighbours' edges, and no black in a parent drape. Second review additions: a damaged carried parent rebuilt from its
  children under the same name while a damaged carried region tile leaves alone; a failed commit deferred, the index and memory
  unchanged, and the next commit publishing the staged tile without a re-render, a failed full rebuild owed once, cancellation still
  propagating; retention on the monotonic timestamp; a non-finite tolerance refused. Third review additions: a published
  parent replaced by a directory or a link left alone and dropped while the commit succeeds; the deferred-commit backoff with a fake
  clock; a wall-clock-only step past retention removing nothing; a cancelled commit's tile never published later.
- [Process smoke test](../../Source/UnitTests/Database/ProcessSmokeTests.cs) (`test:integration`): a batch and a server process against
  disposable MySQL write the tileset, every named file exists, and a terrain update gives the region a new content name while the superseded
  file stays. `UpdateFailureTests.AFailed3DCommitDoesNotFailThe2DUpdateAndTheNextUpdateRetriesIt` (`test:integration`): with the index
  write failing, a coordinator update completes its 2D work and leaves no index; the next update publishes the tileset.
  `Tiles3DRetentionTests`: `RetainHours` default, binding, the sample's statement and its 1 to 720 validation.
- Development-grid check: the development grid rendered concurrently by `346b91b` and this change in
  disposable folders, 165 2D files (environments on) and 59 (off) byte-identical; and a throwaway CesiumJS 1.148.1 page in headless Chrome
  loading the tileset (16 tiles, region tiles included, no failure).
