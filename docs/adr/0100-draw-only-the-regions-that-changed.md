# 0100. Draw only the regions that changed

- Status: Accepted
- Date: 2026-12-26
- Recorded: 2026-12-26
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Reuse/` (new: `RegionState`, `ChangeSketch`, `ConfigurationKey`, `CodeIdentity`, `ReuseRecords`, `RegionUpdater`, `MapPass`), `Renderers/OBBRenderer/OBBRenderer.Rows.cs` (one read of a region's
  rows), `MapUpdateCoordinator.cs`, `EnvironmentRenderScheduler.cs`, `Program.cs`, `FileIO/` (`AtomicFile`, `TileImageWriter`, `OceanRingOutput`, `RegionTilesetOutput`), `TileZooming/SuperTileGenerator.cs`,
  `Texture/AssetMisses.cs`, `Tiles3D/Structures/RegionStructureBaker.cs`, `DataReader/Entities/ScriptedObjects.cs`, `DataReader/SharedRows.cs`, `RestApi/RestAPI.cs` (`force`). Tests: `UnitTests/Reuse/`, `PartialUpdateTests`,
  `PartialUpdateSettingTests`. Run on a copy of a development grid (Evidence)
- Supersedes: in part, [0018](0018-update-queue-and-output-lease.md): "every category currently invokes a full redraw", and that only a server holds the output lease; in part,
  [0019](0019-typed-configuration-and-incremental-refresh.md): neighbours of old and new coordinates "are redrawn", now compared; in part, [0037](0037-delayed-environment-renders.md): that a start is "the initial full
  render"; in part, [0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md): the manifest lists a tile that is yet to be drawn under its new key, now under none
- Superseded by: None
- Extends: [0017](0017-skia-ownership-and-png-zoom-caches.md) (batch runs keep the lossless zoom caches too), [0060](0060-structure-mesh-in-3d-tiles.md) and
  [0063](0063-textured-lit-structures-and-traced-shadows.md) (the rule for missing assets now covers the 2D tile; an unchanged region's 3D tile is kept without the processed store),
  [0012](0012-kestrel-http-contract-and-bounded-updates.md) (`?force=true`)

## Context

A batch run and a server's start drew every region and composed every zoom tile, though most of a grid is the same from one run to the next. A notification drew the region and all its neighbours. The 3D bake was
the only part that could be reused, and only with `Folders.ProcessedDataPath` set, which it is not by default.

Halcyon has no "last changed" column, so the rows have to be read and compared. Many regions also hold objects that scripts move on a timer: doors, windows, windsocks. Every one of those changes is a real change to the
data and almost none is worth a render.

The owner, 2026-12-26: partial is the default, in batch and at a server's start, and can be turned off; how much a region changed should be measured by something that changes little for a small change and a lot for a large
one; most changes by scripts need no render; notifications follow the same rule; a batch run may refuse a folder that a live server uses; missing assets follow the 3D bake's rule.

## Decision

**A record for each region** says what its tiles were drawn from, in two forms, because neither is enough alone.

- *Digests* (SHA-256) say whether anything changed. They cover every input of the 2D tile and the 3D one: `Look` holds what can change every pixel (code, settings, environment, ground textures), `Main` the rest, and `Scripted`
  what a script can change. Assets are immutable, so their ids stand for them.
- *Sketches* say roughly how much and where: 15 sums for each of 16 x 16 cells, to which every object adds its footprint, and that footprint times its place, height and look. The score of a change is the largest
  difference in each cell, at most 1, averaged over the cells. A sketch can miss a change (two can cancel out), so it never decides that nothing changed.

**When a region is drawn.** Any difference in `Look` or `Main` draws it, however small. When only `Scripted` differs it is drawn if the score reaches `[Startup] ScriptedRedrawThreshold`, 0.1 % by default, about 65 m² of the
region. An object is scripted if any prim of its linkset holds a script. Which scripted prims a region has is in `Main`, so one that comes or goes is always drawn.
Scripted lights are in no sketch: one street lamp reaches over 1,000 m², and lamps that switch at dusk would draw every street twice a day.

The comparison is with what was last *drawn*, so a door that opens and closes never adds up, and objects that drift do. The database does not say who moved an object, so a builder's small change to a scripted one waits for the
region's next drawing.

**One decision for 2D and 3D**, from one read of the rows, so that they never disagree: whatever draws one draws the other. If the 3D tile cannot be made, there is no record and the region is drawn at the next chance.

The processed store could still hand an old bake back to a region that was being drawn, under a key of the bake's own inputs and of version numbers that are raised by hand. Those numbers miss code that both tiles share, such as the
terrain pass, the water passes and the image libraries, so a new build could draw a region in 2D and keep its old 3D tile. The region's whole state is therefore part of that key, and an asset that can be read again bakes anew. A bake is
handed back only where nothing changed: after a run that stopped before it recorded the region, or when the 2D file or the records were lost.

No case is known where 3D should be drawn without 2D. Asking for less change before 3D follows a script would bake, which is the expensive part, for the very doors that are to be left alone.

**Each region is read once.** A region is drawn from its own rows and those of its eight neighbours, so each was read up to nine times. While a run compares, while it draws, and during a notification's update, the objects, lights, ground and
scripts read of a region are kept until the last neighbour that needs them is done. Regions are taken in order of place, so few are kept at a time, and never more than about 256 MB; past that they are read again. Every reader gets
its own copies, because drawing shifts and poses objects. Failed reads are not kept. In a notification's update the drawing uses the rows that were compared.

**What a tile depends on besides rows.** The code is identified by the module version ids of the application's own assemblies, which the compiler derives from their content, and the versions of the
drawing libraries. Nothing is raised by hand, since the 2D code changes too often to rely on that; any rebuilt application draws everything once. Every setting is either in the key or in a list that says why not, and a test walks
the options classes.

**Missing assets.** The record lists each read that gave nothing: absent, invalid or over a limit. They are tried again, each once a run, before a tile is kept; one that now works or cannot be checked in time draws the region. More than
128 and there is no record. A 2D render records its misses without taking the 3D bake's share of the decoders.

**Where the records are.** In `MapTilePath/.anaximander.regions`, so that they work without further settings and stay with the tiles they describe. That folder is normally served to everyone, so only the owner can read it, files are
named by position, and each is sealed (AES-256-GCM) with a key derived from the database connection strings. A record that is served by accident tells nothing, and one that was altered does not open. Hashing the asset ids alone was
considered: it hides less and makes the check for missing assets search every texture entry.

**Stopped runs.** A region's record is removed before its tile is written and saved after its 3D tile is ready. A record for the grid says which positions the zoom tiles were composed from; it is removed before the first tile is
written and saved last, after the 3D index. While it is missing, or names other code, settings or ocean, every zoom tile and 3D ancestor is composed again. This is simpler than a mark in each region's record, and costs
one composition of the zoom tiles and 3D ancestors after a stop, much less than drawing the regions.

The ocean ring's manifest used to list a new tile before it was drawn, exactly as if it had been, so a stop in between left the old picture there for good. It is now listed without a key until it is drawn, and a region drawn over a ring
tile is struck from the list first.

**One writer.** A partial run trusts what is on disk, so batch runs take the output lease as servers do, and stop with exit code 2 when it is held.

**Batch runs keep the lossless zoom caches.** Without them a partial run would compose zoom tiles from published JPEGs and lose a little more each time.

**Forcing.** `[Startup] Update = "full"` draws and bakes everything at that start. `POST /updateregion/{uuid}?force=true` does it for a region and those around it, which a plain notification no longer does. Force survives a failed
attempt until one succeeds.

## Consequences

- An unchanged region costs its reads and the comparison. A region that changed costs what it did.
- A scripted object that comes, goes or moves near a border can end at the edge of the neighbour's tile until that is drawn, if it covers less than the threshold there. Counting those that reach over the border was tried:
  a chairlift on the running grid that passes a border then drew the region beside it at every look.
- With a processed store, a new build or a change of `PixelScale`, `ImageFormat` or `DetailCellSize` bakes every 3D tile once, where bakes used to be kept when only 2D changed.
- The largest changes are drawn first, so a stopped run has done the most useful work.
- 204 to a notification means that the map is up to date under this rule, not that something was drawn. `RegionStart` alone draws nothing.
- An edit anywhere in a region's terrain, or to an object near its border, also draws the regions beside it.
- A base tile that was deleted or replaced is noticed. A zoom tile is only checked for being there: one that was replaced by hand stays until something below it changes or a full run.
- A 3D ancestor whose picture could only be stored as JPEG, because the encoder failed, stays so until something below it changes or a full run.
- The records take about 31 kB a region, and batch runs need the disk space of the zoom caches.
- A renderer that runs on another processor must take another name in `CodeIdentity.Executor`.

**Alternatives.** Similarity hashes (SimHash, MinHash, TLSH) compare which items two sets share, not how large they are or where: a moved doorknob and a moved tower score alike. A list of every prim's hash and footprint gives exact
areas, but grows with the prims. Comparing the finished pictures needs the render that is to be avoided.

## Evidence

Measured on 2026-12-26 on a shared, busy 32-thread machine, so times are rough. The data is a copy of a development grid's databases (127 drawn regions, 268,000 prims), with its assets read from the running grid.
Tiles of 256 px.

- **The same files as a full run.** Twelve regions of the copy, JPEG and PNG, 2D and 3D, every scripted change drawn. After a run, a scripted object group moved, a quarter of a region's objects went, a region got other ground, one region moved and one left. A
  partial run (8 of 11 regions drawn as JPEG, 10 as PNG, whose folder had also missed an earlier edit) and a full run into an empty folder then gave the same 202 published files, byte for byte, in both formats. A run with no changes wrote no file.
- **Times, 12 regions in 2D and 3D:** everything 336 s; nothing changed 5 s; one region edited near a border 55 s (that region and the one beside it).
- **Times, 127 regions in 2D:** everything 354 s; nothing changed 25 s, nearly all of it reading rows. Against the running grid's own database, which has 128 MB of memory for 850 MB of data and 125 simulators at work, reading took
  about 150 s while each region was read again for every neighbour. Read once, it took 84 s and 56 s in two runs, and drawing everything 296 s where it had taken 474 s. What is left is
  the database reading each region's objects and lights from disk. A run without changes used at most 0.8 GB of memory.
- **What scripts really do.** The running grid, looked at again after about ten minutes: 53 of 127 regions differed only in what scripts change. Two scored over 0.1 % (0.34 and 0.14), eleven between 0.001 and 0.1, forty less. So the threshold skips 51 of the 53. With the final rules and a shorter wait: 96 regions unchanged, 31 with only scripted changes, two of them over 0.1 % (0.49 and 0.29), and none to draw for any other reason.
- **Score against picture.** Seven edits of increasing size to twelve regions; the score, and the share of pixels that changed visibly (medians): one small object by 0.1 m, 0.000 % and 0.000 %; one large object by 0.5 m, 0.05 % and 0.01 %; one
  large object by 10 m, 0.44 % and 0.00 %; 5 % of the objects by 4 m, 1.4 % and 0.9 %; 25 % by 4 m, 7.8 % and 1.5 %; a quarter of the ground raised 3 m, 25 % and 0.4 %; half the objects gone, 68 % and 4.8 %. Rank correlation over 78 pairs 0.80. The
  score overrates what lies hidden under roofs, and ground, whose rise hardly changes its colour.
- **Tests.** [RegionStateTests](../../Source/UnitTests/Reuse/RegionStateTests.cs) change every field of every row, and every setting, one at a time. [MapPassTests](../../Source/UnitTests/Reuse/MapPassTests.cs) compare partial with full runs, stop a run
  before every step, and cover moved, removed, offline and unlocated regions, each kind of change, and missing and undecodable assets. [PartialUpdateTests](../../Source/UnitTests/Database/PartialUpdateTests.cs) do the same for notifications, failures,
  force and the application itself on MySQL. [OceanRingOutputTests](../../Source/UnitTests/Rendering/OceanRingOutputTests.cs) stop the ring between its list and its tiles.
