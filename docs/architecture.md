# Architecture

For developers: the parts of Anaximander, how data flows through them, and the rules a change must keep. For what is drawn and how, see
[rendering](rendering.md). For the reasons, see the [architecture decisions](adr/README.md).

Anaximander is a program of its own, not a plug-in of the simulator. It uses no simulator assembly, and it only reads the grid's databases.

## The parts

| Part | What it does |
| --- | --- |
| Configuration | Reads the settings into typed options: defaults, file, environment, command line |
| DataReader | Finds the grid's regions and reads their data from MySQL |
| Anaximander | Reads assets, draws regions, writes the files, and ties the rest together |
| RestApi | Listens for notifications and runs the queue of updates |
| LiveMap, LiveMap.Relay | A separate program that passes live positions to browsers. See the [live map relay](live-map-relay.md) |

[Building](building.md#the-projects) lists all projects, with the tests.

## From a region to a tile

1. **Discovery.** `RDBMap` reads which regions belong to the grid, which are online, and which database holds each. A region that
   goes offline stays a member. [Database compatibility](database-compatibility.md) has the details.
2. **Comparison.** Each region is compared with the record of what its tile was drawn from. Unchanged ones are left out
   ([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)).
3. **Reading.** Terrain, objects and the environment come from the region's database. Textures, sculpts and meshes come from the
   WHIP servers, through the Chattel library, which can keep them in a local folder.
4. **Drawing.** Objects become meshes, and a buffer of heights decides what is seen from above
   ([ADR 0026](adr/0026-coarse-prim-meshes-and-depth.md)). SkiaSharp and CoreJ2K decode and compress the pictures. What cannot be
   decoded, or whose visibility is unknown, is left out.
5. **Writing.** `TileImageWriter` replaces each tile and its `by_uuid` file in one step.
6. **Zooming out.** `SuperTileGenerator` makes the zoomed-out tiles from the ones below, using lossless PNG copies so that quality is not lost at each level.
7. **3D.** With `Tiles3D` on, the same reading and the same meshes also give the [3D tiles](rendering.md#3d-tiles-terrain-and-water).
8. **Cleanup.** Files of regions that left or moved are deleted, if all of the above succeeded.

A batch run, a server's start and a notification all go this way. They differ in which regions they look at.

## Rules to keep

- **One writer.** One process holds the lock on the output folder, and one worker in it handles updates one after another. The lock is held until all
  work has ended, so that nothing writes late ([ADR 0018](adr/0018-update-queue-and-output-lease.md)).
- **Whole files, not a whole map.** Each file is replaced in one step. The map as a set of files is not: a run that fails leaves some tiles new and others old, and the
  next one completes it.
- **Never delete on doubt.** Only a complete, successful read of the list of regions and a successful run may lead to a deletion, and only of files whose
  names the program recognizes as its own.
- **204 means done.** A notification is answered when the map is up to date, not when it is queued. The one exception is a change that is only to an
  environment, which [waits](http-api.md#environment-changes-wait). The queue is bounded, and answers 429 when it is full.
- **Missing is not failed.** An asset that is missing or damaged is left out or replaced, and tried again later. A read that fails or runs out of
  time stops that region's tile, and the old tile stays.
- **Dispose images.** The code that makes a Skia image disposes it. Work that was canceled may not write to a cache afterwards.
- **Keep the stored formats.** Terrain heights are 256 × 256 little-endian doubles, x first; texture entries keep Halcyon's bytes.

[How a run works](configuration-and-lifecycle.md#how-a-run-works) states the behavior of a run in more detail.

## Where the decisions are

Records 0001–0006 cover the early limits of the project, 0008–0013 the toolchain and the services, and 0017–0021 ownership, caches, updates and
integration tests. The [index](adr/README.md) lists all, with the code that carries out each.
