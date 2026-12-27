# 0051. Ocean ripples near the coast, settling into a repeating far tile

- Status: Accepted
- Date: 2026-11-30
- Recorded: 2026-11-30
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner direction 2026-11-30: `WaveLattice`, `OceanRing` and `OceanTiles` (`Environment/OceanRing.cs`), the lattice parameter of `WaterSurface`, `OceanRingOutput` (`FileIO/OceanRingOutput.cs`), `TileImageWriter` (the kept base positions of `RemoveDeadTiles`, the fast PNG level), `TileGenerator` (`GenerateOceanTileAsync`, `RenderRingTileAsync`), `OBBRenderer` (`FarOceanAsync`, `RingOceanAsync`), `SuperTileGenerator` (ring leaves, far-tile fill), `MapUpdateCoordinator` (the ring step, `Commit`) and `Program` (startup ring, offline placeholder); container-free unit and render tests; one batch run of the development grid at 512 and 1024 px (Evidence); not compared with a running viewer, the coordinator's ring step not run against a database or in a live server, the map demo and websites not exercised with ring tiles
- Supersedes: [0050](0050-water-surface-wavelets.md), only its amendment's "the ocean tile, the placeholder of an offline region with no earlier tile ... and the zoom fill use it alike" (they used one colour): that colour stays the void ocean's reference mean, but the ocean tile, that placeholder and the zoom fill are now the repeating far tile below. [0049](0049-the-default-environment-follows-eep.md), only that zoom tiles fill empty grid space with the void ocean colour, and its flip redraw, extended: a flip also adds or removes the ocean ring. Extends [0050](0050-water-surface-wavelets.md) (the same surface arithmetic outside regions). Everything else in both records stands
- Superseded by: [0100](0100-draw-only-the-regions-that-changed.md), in part: how the manifest lists a tile that is yet to be drawn; amended 2026-11-30 after a review ([below](#amendment-2026-11-30-ownership-by-tile-name-a-recorded-manifest-a-ceiling-and-faster-png)): ownership by the current scheme's tile names, a manifest of recorded schemes, neighbour masks and content keys, redraws only of changed tiles, a ceiling of 2048 ring tiles, fast PNG for the feature's tiles
- Extended by: [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): the 2D ring tiles and far tile are the 3D ocean's baked pictures, and the ring's weight fades its ripples on the page; [0100](0100-draw-only-the-regions-that-changed.md): a tile that is yet to be drawn is listed without a key, and one that a region is drawn over is struck from the manifest first

## Context

Owner direction, 2026-11-30 (restated here): wavelets go on all water, the void ocean included
(EEP wins over the classic look when enabled, [0049](0049-the-default-environment-follows-eep.md), [0050](0050-water-surface-wavelets.md)). Until
now the void ocean was one flat tile, the mean displayed pixel of the default water's wave field (0050 amendment, `VoidOcean`), used for the
ocean tile, the offline ocean placeholder and the empty space of zoom ancestors: one tile serves every empty position, so it can have no ripples
or glints that continue a region's water. The owner's design: "a ripple on the perimeter that settles into a repeating tile for all ocean".
Refined the same day: one ring layer only, the empty positions next to a region, merging into the repeating tile at its outer edge, to keep the
cost low while keeping the effect. No separate ocean configuration.

Constraints from earlier records: tiles and lookups are written atomically one file at a time (0017); every output write runs in the serialized
update under the output lease (0018); cleanup is authorized only by an authoritative membership snapshot and limited to recognized owned names
(0011, 0017); `Enabled = false` keeps the classic output byte-identical (0049).

## Decision

**The ring.** `OceanRing.Radius` = 1 tile, a named constant, not a configuration key. The ring is every grid position within Chebyshev distance 1 of
a region (diagonals included) that is not a region and lies inside the grid's coordinates (0..16777215, `RDBMap`'s range). Every member with a
known location counts as a region, offline ones too. Ring count = positions within one tile of a region minus the regions: 8 for a lone region,
12 around a 2 x 2 block, 64 on the development grid (13 regions).

**Ring tiles.** A ring tile is bottomless default water under the default environment (`EnvironmentFrame.Default`: its light, haze and display, as
the void ocean), open and unshadowed, drawn per pixel by `VoidOcean`'s arithmetic, which is the surface pass's for bottomless water
(`WaterSurfacePass.FootprintMean`: the same sample count, jitter and global pixel index, the footprint stored as bytes, hazed and displayed), at
the tile's global grid coordinates. So the waves continue out of a neighbouring region's bottomless default water as they continue across region
edges (0050), and between ring tiles.

**The far tile.** The ocean tile (`OceanTileName`), the source of the offline placeholder, and the zoom fill, is the same water on a periodic
lattice (`WaveLattice.Periodic`), so a 256 m tile repeats seamlessly in both axes. Each wave layer's scale is moved to the nearest whole number of
periods per 256 m: the 25 m layer to 25.6 m (10 periods, -2.34 % in scale, the largest layer error), 2.222 x 1.111 m to 2.226 x 1.113 m
(115 x 230, -0.17 %), 10 x 5 m to 9.846 x 4.923 m (26 x 52, +1.56 %; the nearest per axis, 26 x 51, would break the viewer's 1 : 2 aspect for 0.4 %
less error on one axis). The sweep warp `(cos(0.08 x) + sin(0.02 y)) * 6` becomes `(cos(3 * 2 pi x / 256) + sin(1 * 2 pi y / 256)) * 6`:
0.08 rad/m is 3.26 cycles per 256 m and 0.02 rad/m is 0.81, so 3 cycles (0.0736 rad/m, -8.0 %) and 1 cycle (0.0245 rad/m, +22.7 %; 0 would drop the
term). This is a deliberate deviation from the viewer, whose warp phase is arbitrary anyway (0050); the ring keeps the viewer's lattice. Far
pixels use their position and pixel index inside the tile, so the tile is the same at every position. Its normal map comes through the texture
cache as for `VoidOcean` (a missing or undecodable map is the viewer's grey, consistently). Its mean displayed pixel is `VoidOcean`'s mean within
0.3 levels with the tests' map and exactly with the grey map, so coasts still match on average. Cached per frame values, map texels and scale.

**The crossfade.** A ring pixel is `a + (b - a) w` per channel of the displayed colours, rounded, where `a` is the real (global) pixel, `b` the far
tile's pixel at the same place in the tile and `w = smoothstep(0, 256, d) = t^2 (3 - 2 t)`, `t = clamp(d / 256, 0, 1)`, with `d` the Euclidean
distance in metres from the pixel's centre to the nearest region's square. `w` is 0 at the coast, 1 at 256 m, monotone, smooth at both ends (no
kink at the coast or the outer edge), symmetric, and a function of position and the region set alone, so it is the same whichever tile, order or
thread computes it. Every point of a far position is at least 256 m from every region (it is two tiles away), so the ring's outer edge meets the
far tile at weight 1 (the outer column rounds to exactly the far tile's), and only the eight neighbours can be nearer than 256 m, so a ring tile
needs only its neighbours (tested equal to using every region). Where two regions' rings meet, the nearest region decides. Euclidean, not
Chebyshev, distance rounds the blend around convex corners; both give 1 at every far boundary. A variance-preserving mix was tried and rejected
(it darkens the mid-ring band instead of fading it, since the glints are sparse and bright).

**The pyramid.** Ring tiles are public base tiles in the naming scheme (`TileNameFormat`, `ImageFormat`), without a reverse lookup, and zoom leaves
like regions (`SuperTileGenerator`: tree, live set, regeneration). Empty quadrants of a zoom tile are the far tile reduced as a tree of far tiles
would be (level 1 the far tile, level k the 2 x 2 of level k - 1 reduced), so a zoom tile of ring and empty space shows no seam either.

**Ownership and cleanup.** `OceanRingOutput` alone writes or removes ring tiles, inside the serialized update and the lease:

- A ring tile is ours when its exact file name is listed in `.anaximander.ocean-ring` in MapTilePath (lines `X,Y name`; only plain image file
  names, never a hidden file or the ocean tile; unrecognized lines are ignored with a warning).
- A file at a ring position that is not listed is ours only when that position was a region's tile of ours: the committed membership's and
  uncommitted attempts' positions in an update, the reverse lookups (`by_uuid`) read before a startup's renders. That tile would have been
  removed by 0011's cleanup; the ring overwrites it.
- Anything else at a ring position, a symbolic link or directory included, is the operator's: never overwritten or deleted, reported once per
  position per process, not composited into zoom tiles (they show the far tile there).
- Order: the manifest grows by every tile about to be written; the tiles are written, each atomically; stale tiles of ours (no longer ring, or
  named by an earlier naming scheme or format) are removed, except a name that is now a region's own tile; the manifest is rewritten to exactly
  the ring tiles of ours, and deleted when empty. An interruption leaves complete files only and a manifest that may list a tile not yet written;
  the next update writes or drops it.
- Base-tile cleanup (`RemoveDeadTiles`) keeps every ring position whoever holds it; elsewhere its rule is unchanged.
- A region appearing at a ring position renders over the ring tile and the ring drops the entry without deleting the file. An offline region new
  at a position holding a ring tile of ours gets the ocean placeholder (the ring tile is not its earlier tile). A region leaving or moving
  returns its position to the ring or to far space.

**Incremental updates.** A ring tile depends only on which positions are regions, so an update redraws the ring tiles within one tile of every
position whose occupancy changed since the committed snapshot (`MapUpdateCoordinator.RingPlan`), plus any ring position without a tile of ours;
positions an uncommitted update needed are kept until a commit. Render-only notifications touch no ring tile. A flip of the resolved
`[Environment] Enabled`, or an unfinished one, redraws or removes the whole ring with the ocean tile, with the follower's retry semantics (0049).

**Disabled.** With `Enabled` resolved false there is no ring: nothing is drawn or written, no manifest is created, the classic ocean tile, zoom
fill and cleanup are byte-identical, and a flip to false removes the ring tiles of ours.

## Consequences

The coast continues into the ocean and the ocean is drawn everywhere, at a cost. Per ring tile one render of `P x P` pixels (about 10^6 surface
samples at any scale from 256 to 1024 px per region); on the development grid (Release, MaxParallelism 2, shared machine) the 64 ring tiles took
11.1 s at 512 px and 22.0 s at 1024 px, the far tile included. Output grows: textured water compresses far worse than a flat colour, and the
ring adds base tiles and zoom tiles: the development grid went from 45 public files (12 MB at 1024 px) to 150 (56 MB at 512 px, 204 MB at
1024 px), and its zoom generation from 4.6 s to 24.4 s at 1024 px (mostly PNG encoding). Memory: the far tile is cached as `P^2` colours (4 MB at
1024 px), at most four entries.

Mid-ring, where the weight is near one half, two unrelated wave pictures are mixed and the glints' contrast is lower: a faint band about a third
of a tile wide, visible in the synthetic test map's review images, hardly visible with Halcyon's map on the development grid. A narrower
transition or another blend would be a further owner decision.

Accepted limits: the ring is the default water only, so a region with custom water meets it at a hard seam, as it met the void ocean; a sea bed
visible through region water meets it at a step (as before); ring tiles and the ocean tile are drawn at startup, on a flip and when their
neighbourhood changes, so a default normal map that becomes available later reaches them only then (as the ocean tile before); an operator file
at a position outside the ring is still removed by 0011's rule, and with environments disabled the ring protects nothing; the manifest is not a
transaction across files.

## Evidence

- Source: [OceanRing, OceanTiles and WaveLattice](../../Source/Anaximander/Environment/OceanRing.cs),
  [WaterSurface](../../Source/Anaximander/Environment/WaterSurface.cs), [OceanRingOutput](../../Source/Anaximander/FileIO/OceanRingOutput.cs),
  [TileImageWriter](../../Source/Anaximander/FileIO/TileImageWriter.cs), [TileGenerator](../../Source/Anaximander/Renderers/TileGenerator.cs),
  [SuperTileGenerator](../../Source/Anaximander/TileZooming/SuperTileGenerator.cs), [MapUpdateCoordinator](../../Source/Anaximander/MapUpdateCoordinator.cs),
  [Program](../../Source/Anaximander/Program.cs).
- Pure tests ([OceanRingTests](../../Source/UnitTests/Environment/OceanRingTests.cs)): whole periods per 256 m and the nearest whole numbers,
  the largest layer error 2.34 % and warp errors -7.96 % and +22.7 %; the periodic surface repeats every 256 m within 10^-6; the far tile's wrapped
  columns and rows at 512 and 1024 px lie within the interior neighbours' range of steps and of correlations (512 px: correlation 0.635 east and
  0.664 north against 0.33..0.90 and 0.31..0.84; the viewer's lattice gives -0.13 north), the 2 x 2 tiling likewise, and at 1024 px (one sample per
  pixel) the pixels just beyond the tile equal its first column and row within a level; the far tile's mean against `VoidOcean`'s at 512 and
  1024 px within a level (measured 0.23 and 0.28 levels, grey exact); ring membership (lone region, block, holes, positions 0 and 16777215, never
  a region, the count formula on a random arrangement); the weight (0, 1, 0.5 at 128 m, monotone, flat at both ends), neighbours-only equal to
  all regions, order-independent, mirror-symmetric, continuous across two ring tiles between regions, the diagonal tile's far corner exactly 1; a
  ring tile deterministic in any order, its outer column against the far tile and its shared edge with the next ring tile within the interior
  ranges of step and correlation.
- Render test ([OceanRingRenderTests](../../Source/UnitTests/Rendering/OceanRingRenderTests.cs)): a bottomless default region rendered by
  `OBBRenderer` at 512 px and the ring tile east of it: the step and correlation across the coast (17.8 levels, 0.528) lie within the interior
  neighbours' (11.8..27.4, 0.481..0.710) on both sides, byte-identical on re-render; the far tile in the ring tile's place would correlate -0.03.
  Review images `ocean-ring-*.png` were looked at side by side (region, ring, far, far): no seam at the coast or the outer edge; the mid-ring band
  above.
- File tests ([OceanRingOutputTests](../../Source/UnitTests/Rendering/OceanRingOutputTests.cs)): the whole ring written and owned, no lookups, no
  redraw when nothing changed; an operator file, a directory and a symbolic link at ring positions untouched (and kept by base-tile cleanup, which
  still removes a stray tile elsewhere); a ring tile of ours later replaced by a symbolic link is no longer ours (not a leaf, not removed); stale tiles of ours removed and only those; a region appearing at a ring position (its tile kept, seven
  tiles redrawn, not the far side), leaving (its former tile taken back, five redrawn, the orphaned ring positions removed) and the same file
  without the former position left alone; the flip on and off (no file or manifest while disabled, all tiles of ours removed); cancellation mid-way
  (no temporary file, every written file complete and listed, the next update converges); manifest hygiene (path, hidden and ocean names refused,
  an earlier JPEG ring tile removed); ring tiles as zoom leaves with the far fill (never the colour) and cleanup agreeing; the fill levels equal a
  tree of far tiles; `RingPlan` (render-only notifications touch nothing, a move asks for both neighbourhoods, kept until commit, a flip asks for
  the whole ring); reverse lookups as former positions.
- Existing tests: `EnvironmentWaterTests` and `VoidOceanZoomTests` now check the ocean tile as the far tile (its mean within a level of the void
  colour, its pixels the far tile's); no golden changed; the classic disabled hashes are unchanged.
- Development grid (13 regions at 1000..1030 x 1000..1020, one batch run each at 512 and 1024 px, Release, the grid's normal map read, copies of
  the private configuration with their own output folders, deleted afterwards): 64 ring tiles; a stitched sheet of all zoom-1 tiles with the
  regions marked shows uniform water around every region with no visible tile edge, zoom 3 and 5 tiles likewise. The grid's regions meet the ring
  with land at their edges, so no water-to-water coast was available there; the coast continuity rests on the render test above.
- Not verified: no viewer comparison; the coordinator's ring step against a database and in a live server (its plan is unit-tested, the update
  sequence is exercised only through its parts); the map demo's catalog and overview framing and other websites with ring tiles present.

## Amendment 2026-11-30: ownership by tile name, a recorded manifest, a ceiling and faster PNG

A fresh adversarial review found no blocker or high issue, three medium, five low and
six nits. The decision above stands except where this section replaces it; "Ownership and cleanup" and "Incremental updates" are replaced as
follows.

**Ownership.** As [0011](0011-database-compatibility-and-authoritative-snapshots.md) treats tile names everywhere, a regular file at a ring
position whose name is the current scheme's tile name there is ours: the ring redraws it whether or not the manifest lists it. A moved region's old
image left at what is now a ring position (an interrupted update), and a lost or unreadable manifest, therefore converge instead of pinning tiles;
the former-region rule (committed positions, `by_uuid` read at startup) is gone, and a disabled run no longer reads the lookups. Never touched,
reported once per position and process: symbolic links, directories and anything that is not a non-empty regular file (FIFOs, sockets and devices,
which .NET shows as files of length 0; and empty files, which this application never writes), and every name that is not a tile name. An offline
region that keeps an operator's link or directory as its earlier image and then leaves cannot have it overwritten, because only non-regular entries
are the operator's.

**The manifest.** `.anaximander.ocean-ring` version 2 records naming schemes (`scheme ID FORMAT TileNameFormat`), content keys
(`key ID HEX`) and one line per ring tile, `X,Y MASK SCHEME KEY`: the 8-bit mask of its neighbouring regions and what it was drawn with. No line
carries a file name: an entry's name is computed from its recorded scheme and position, so a manifest line can name only a tile name of a valid
scheme (exactly one each of `{X}`, `{Y}`, `{Z}`, PNG or JPEG) at its own position, never the manifest, the lock or the ocean tile; anything else is
ignored with one warning and its file is never deleted. Schemes starting with `.` are accepted consistently. The first
version's free names are not read. A manifest over 64 MB is ignored. A directory at the manifest path fails an update that must record the
ring with an error naming it, and is ignored otherwise.

**Redrawing.** The content key is a digest of the default frame's values, its normal maps' texels, the pixel scale, the image format and the
ring arithmetic's version (`OceanTiles.RingKey`). Every update computes the whole ring's masks in memory and inspects each ring position once; it
draws only tiles whose mask or key changed or whose file is missing or replaced, so a restart with the same inputs draws nothing, a changed map
redraws all and a region appearing redraws only its neighbours (the incremental scope of the decision above, now derived rather than planned; the
coordinator no longer passes a plan). The manifest is read once per update. Each update logs the ring's size and an estimate of its bytes (2.2 bytes
per pixel as PNG, 0.28 as JPEG, measured) before drawing.

**Ceiling.** `OceanRingOutput.MaxRingTiles` = 2048, a constant like the radius. Above it the ring is not drawn (any ring tiles of ours are
removed and the far tile serves all ocean) and one warning gives the count. 2048 tiles are about 4.4 GB of PNG at 1024 px per region, 1.1 GB at
512 px, 0.6 GB as JPEG at 1024 px, and about 24 minutes of drawing on one core at 1024 px, once: a grid of about 250 islands, or a contiguous grid
of hundreds of thousands of regions (its ring is its perimeter). Without it 2,000 scattered single regions would add 16,000 tiles, about 32 GB.

**Retries.** The positions an update wrote or removed are reported to the coordinator until it commits (`OceanRingOutput.Commit`), so a
retried update regenerates the zoom ancestors of a failed attempt's removals. The in-memory ownership follows the manifest as soon as it grows.

**Case.** A stale entry whose name equals a current ring or region tile name ignoring case is not deleted (on a case-insensitive file system
it is the same file); on a case-sensitive one, the old file of a case-only scheme change is left behind.

**PNG level.** Measured (Release, one run, the tests' ripple map, load average about 2.5 on a shared machine): Skia's default PNG encoder takes
260 ms for a 1024 px ring tile (2049 KiB) and 64 ms at 512 px (540 KiB); zlib level 1 with the Sub filter takes 56 ms (2121 KiB, +3.5 %) and 15 ms
(570 KiB, +5.6 %); levels 2, 3 and 6 lie between; the far tile behaves alike. Ring tiles, the far ocean tile, an offline ocean placeholder and zoom
tiles holding the far fill (and their raw caches) are therefore written at level 1 with the Sub filter while environments are enabled; the pixels are
identical, the format stays PNG, nothing is quantised, and classic output keeps Skia's default encoder byte for byte. JPEG (`ImageFormat`), already
the operator's choice, is about eight times smaller for textured water (247 KiB against 2049 KiB per 1024 px ring tile at the writer's quality 75).

**Accepted limits, added.** The offline placeholder of a member with no earlier tile is the far tile, while the ring next to it starts with real
global-coordinate waves at its edge, so the two meet at a seam (the render test measures that pairing at a correlation of -0.03); the
operator-defined placeholder is kept. An empty file at a ring position stays (it is not treated as ours).

Evidence: [OceanRingOutputTests](../../Source/UnitTests/Rendering/OceanRingOutputTests.cs), with the review's probes as regression tests: a manifest line
never deletes a non-tile file in either mode, the first version's names and invalid schemes, formats, paths and ids refused, and a tile of an earlier
recorded scheme still removed; a moved region's orphaned image at a ring position replaced and cleaned as before 0051; a lost manifest
redraws the ring and its stale tiles are cleaned; a retry still reports the failed attempt's removal (3, 3) until commit; a hidden scheme
owns its tiles after a restart; a restart draws nothing, a changed key redraws all, a new region only the tiles whose mask changed; links,
directories, a FIFO, an empty file and a non-tile name never touched while a regular tile-named file is redrawn; an operator link adopted by an
offline region and left untouched; 257 scattered regions (2056 ring tiles) draw nothing and remove an earlier ring; the ownership after a
cancelled update; an oversize manifest, a directory at the manifest path, a case-only scheme change; the fast PNG keeps the pixels while the
default path is Skia's default encoder byte for byte. Development grid at 512 px (Release, MaxParallelism 2, one run each on a shared machine, load
average about 2.5, the 477e73c code exported with `git archive` against this change, copies of the private configuration deleted afterwards): 64
ring tiles both; ring 10.8 s before, 9.2 s after; zoom 8.4 s before, 6.1 s after; total wall time 34.3 s and 30.6 s; output 56 MB and 59 MB (ring
tiles 33.0 and 34.9 MB, zoom tiles 21.3 and 23.0 MB; the estimate logged was 37 MB); a second run of this change drew no ring tile (19 ms for the
ring step) and took 19.4 s.

