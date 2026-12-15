# 0061. A member with an unknown position is skipped, not a reason to stop

- Status: Accepted
- Date: 2026-12-13
- Recorded: 2026-12-13
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner decision 2026-12-13; `RDBMap.GetUnlocatedRegionIds`, `MapUpdateCoordinator` (the warning, the held-back removals), `OceanRingOutput.UpdateAsync` (`cleanup`) and `Program` (startup); container-free tests (`UnlocatedMemberTests`, `OceanRingOutputTests`) and database-backed tests that run a coordinator and the executable's batch mode (`UnlocatedMemberDatabaseTests`, Docker). Not run in server mode as a process, not run on a development or operator grid
- Supersedes: None; replaces only two statements of [0019](0019-typed-configuration-and-incremental-refresh.md): the Decision's "Unknown member coordinates stop output changes until lookup data is available" and the Consequences' "Unknown-coordinate grids require restoring lookup data". Everything else in 0019 stands, including its committed-coordinate rule and the cleanup rule that follows it
- Superseded by: None

Partly supersedes [0019](0019-typed-configuration-and-incremental-refresh.md).

## Context

A member of the estate has a position only if the core's `regions` table has a row for it (it is online or registered), or an earlier
position is known: the reader keeps the last snapshot's position in a running process, and `by_uuid/<id>` holds the `X,Y` written when the
region was last drawn ([0005](0005-coordinate-tiles-and-zoom-hierarchy.md), [0002](0002-read-core-and-region-databases-directly.md)). A region that is
offline and was never drawn while online has neither. Observed behaviour: startup threw "Some estate members have no known coordinates; retain
output and restore coordinate lookup files before retrying", and every refresh in server mode threw "Incomplete member coordinates", so one such
region stopped the whole map. That is the rule 0019 stated: unknown coordinates stop output changes until lookup data is available.

The stop protected one thing: an unknown position means a tile on disk might belong to that region, so no sweep of "tiles no member explains"
could be trusted. That protection is the cleanup rule (a deletion needs a complete authoritative snapshot, [0011](0011-database-compatibility-and-authoritative-snapshots.md),
[0019](0019-typed-configuration-and-incremental-refresh.md)), and the reader already withholds it (`CanAuthorizeCleanup` is false while any member has no position). The stop was
a second, stronger rule on top of it: it also kept every other region from drawing.

Owner decision, 2026-12-13: Anaximander must not crash or fail just because a region is offline.

## Decision

Remove the halt. Keep the safety.

1. **Skipped.** A member with an unknown position is skipped: it has no tile, no `by_uuid` file and no 3D tile, and keeps its membership. Every other
   region draws and publishes as usual, at startup and at every refresh. Members whose position is known, online or from the last snapshot or
   `by_uuid`, behave as before.
2. **One warning.** Each run (at startup) and each refresh logs one warning naming the region IDs, saying that they are skipped, that each will be drawn
   once it comes online or its `by_uuid` file is restored, and that cleanup is withheld. When every member is unknown the warning says so: no region is
   drawn and nothing is removed. Nothing crashes and the exit code is unchanged.
3. **Removal is held back while any position is unknown.** Nothing a possible owner of that position could own is deleted or drawn over:
   - the dead-tile sweep (base tiles, zoom tiles, raw caches, `by_uuid` lookups; `TileImageWriter.RemoveDeadTiles`) does not run, at startup
     (`CleanupTiles`) or in an update;
   - the processed-data sweep (`ProcessedRegionStore.RemoveExcept`) does not run;
   - the 3D tileset commits with `authoritative` false and the retention cleanup is skipped, so no published 3D tile is dropped from the index and no
     superseded file is removed ([0058](0058-terrain-and-water-3d-tiles.md); at startup this was already the case);
   - the ocean ring ([0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)) removes none of its tiles or manifest entries, and does not draw over a regular
     file at a ring position that is not its own, since that could be the last tile of the unlocated member. A ring tile that a region's own tile now
     occupies is still forgotten from the manifest (nothing is deleted), so the region's tile never looks like the ring's. Ring tiles are still drawn
     where nothing is;
   - leases: the cleanup lease is only taken by those sweeps, so it is not taken either.
   These are the cleanup paths of [0011](0011-database-compatibility-and-authoritative-snapshots.md) and [0019](0019-typed-configuration-and-incremental-refresh.md), now also gated in the coordinator, where the halt
   used to make the check unnecessary.
4. **Coming online.** The normal refresh draws the region when it registers (or when its lookup file is restored), writes its `by_uuid` file, and
   redraws its neighbours as for any new member ([0019](0019-typed-configuration-and-incremental-refresh.md)'s rule for new, moved and removed members). When no position is
   unknown any longer, the same update allows cleanup again, so the held-back sweeps run once and the output converges.
5. **Edge cases.** Every member unknown: nothing is drawn, nothing is deleted (including tiles of earlier members that left the estate), startup still writes the
   ocean tile, and the warning says every member is unknown. A member whose position was known and becomes unknown between refreshes keeps it: the
   reader carries the last snapshot's position over when its `regions` row disappears, so it compares equal to its committed entry and is not treated as
   removed. (A process that starts in that state has no memory of it: there it is unknown, and its tile stays by item 3.) Duplicate or invalid
   coordinates and an online registration without coordinates still fail as before; they are not this case.

## Consequences

A grid with an offline, never-drawn region keeps its map current instead of freezing it. The cost is that, while such a region exists, nothing is
cleaned up: stale tiles of removed members, superseded 3D files and ring tiles that are no longer needed stay until its position is known (it comes
online or its `by_uuid` file is restored). The warning is emitted at every refresh, so it repeats as long as the condition lasts. The owner may restore
a lookup file, or remove the member from the estate, to end it.

Limits. An unlocated member's own earlier tile, if one exists on disk with no `by_uuid` file or row to place it, is not part of the zoom pyramid:
ancestors are composed from the located members, so that quadrant shows ocean in them until the position is known. The retained base tile itself is
not changed. Neighbours' prim bounds crossing into an unlocated region cannot be drawn either; that is redrawn as for a new member once it is located.

Held-back removal is conservative: while the condition lasts, a located member that leaves the estate also keeps its tiles. Nothing in this record
changes what counts as a safe deletion once every position is known.

## Evidence

- [Reader](../../Source/DataReader/RDBMap.cs) (`GetUnlocatedRegionIds`, `CanAuthorizeCleanup`, the position carried over from the last snapshot),
  [coordinator](../../Source/Anaximander/MapUpdateCoordinator.cs), [ring](../../Source/Anaximander/FileIO/OceanRingOutput.cs),
  [startup](../../Source/Anaximander/Program.cs), [3D output](../../Source/Anaximander/FileIO/RegionTilesetOutput.cs) (unchanged; called with
  `authoritative` false).
- Tests: [container-free](../../Source/UnitTests/Database/UnlocatedMemberTests.cs) (the list, the warning text),
  [ring](../../Source/UnitTests/Rendering/OceanRingOutputTests.cs) (held-back removals and overwrites), and
  [database-backed](../../Source/UnitTests/Database/UnlocatedMemberDatabaseTests.cs): a refresh with an unknown member (the others draw, one warning, the
  dead-tile, lookup, processed-data and 3D sweeps all held back), the member coming online (drawn, `by_uuid` written, neighbour redrawn, cleanup resumes),
  every member unknown, a position that becomes unknown, and the executable's batch run through all three states. Mutating the coordinator to allow
  cleanup fails the first and third.
- Not verified: server mode as a running process with this condition, an operator grid, or a development grid; Docker-backed tests need
  `mise run test:integration` ([integration tests](../integration-tests.md)).
