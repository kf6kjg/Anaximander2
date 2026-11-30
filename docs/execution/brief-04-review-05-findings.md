# Brief 04 review 05: the ocean ring and the repeating far tile (dbd5e17..477e73c)

Reviewer: fresh-context adversarial pass, 2026-11-30. Scope: `git diff dbd5e17..477e73c -- Source docs` (candidate 477e73c), ADR 0051, the
superseded parts of 0049 and 0050, 0011, 0017, 0018 and 0025 where they constrain output ownership, and AGENTS.md. Most effort went into
cleanup and ownership safety.

Build and tests: a `git archive 477e73c` export at `artifacts/brief-04-ring-review/src` was built once and tested with
`-p:ArtifactsPath=$PWD/artifacts/brief-04-ring-review/build`, `HalcyonLibraryRoot=artifacts/vendor/halcyon/captured-02` and
`HalcyonSnapshotId=14ace1aa...a9`. The run was filtered to `OceanRing|ReviewRingProbes|VoidOceanZoom|EnvironmentWaterTests`: 56 tests, all
existing ones passed (50 passed, including the probes that only measure). The full suite was **not** run, so the claim that the classic goldens
are unchanged rests on reading the code and the diff (see "Checked and sound"). Log: `artifacts/brief-04-ring-review/test.log`. The throwaway
probes are `Source/UnitTests/Rendering/ReviewRingProbes.cs`, and they exist only in the export. Each asserts the property that *should* hold, so
6 failures are findings P1 to P5. No process was left running, and neither the dev grid nor any private configuration was used. The only file
written in the tree is this one.

Counts: **blocker 0, high 0, medium 3, low 5, nit 6.**

## Findings

### M1 (medium) One manifest line can delete any `.png`/`.jpg` in MapTilePath, even with environments disabled

- Where: `Source/Anaximander/FileIO/OceanRingOutput.cs:107-108` (the stale rule "named by another naming scheme or format than the current
  one"), `:119-128` (the delete), `:139-142` (`Acceptable`, the only check on a name).
- What it violates: ADR 0017/0011, "cleanup limited to recognized owned names", and ADR 0051's own "never deletes an operator file". A
  manifest name is checked only for its suffix, not being hidden and not being the ocean tile. It is never compared with any tile naming
  scheme or with the position it is listed at. If the name differs from the current scheme's name for that position, it is "stale", and the
  file is deleted when it is a regular file and not a current region's name. This happens in classic mode too: `UpdateAsync(false, ...)`
  still processes a leftover manifest.
- Repro: `ReviewRingProbes.P1_AManifestLineNeverDeletesANonTileFile(True|False)`. With `favicon.png` and a manifest
  `anaximander-ocean-ring 1\n500,500 favicon.png\n`, a single update deletes `favicon.png` (it fails in both modes).
- Exposure: the manifest is written only by this application, atomically. It takes a corrupted, hand-edited, restored-from-elsewhere or
  hostile manifest. Anyone who can write MapTilePath could delete files anyway, so this is defence in depth and not an exploit. But the
  manifest is the *only* thing between a stray line and an arbitrary image deletion, in a folder that is often a web root holding operator
  images.
- Suggested fix: record what produced each name. Either put `TileNameFormat` and `ImageFormat` in the header (one scheme per manifest
  generation; a rewrite after a scheme change carries both until the old names are gone), or store the scheme per line. Then treat an entry as
  ours only when `name == PrepareTileFilename(recordedScheme, x, y, 1)`. Failing that, accept only names that match a tile-name regex built
  like `RemoveDeadTiles`' and whose captured X/Y equal the listed position. Refuse the rest with a warning, never delete them.
- Test: P1 in both modes, plus a positive case: a real earlier-scheme ring tile, recorded with its scheme, is still removed.

### M2 (medium) A tile of ours that the ring does not recognize is pinned forever at a ring position: an orphaned region image stays public, and a lost manifest freezes the ring

- Where: `OceanRingOutput.cs:96-102`. An unlisted regular file that is not at a former position is "the operator's". Also
  `TileImageWriter.cs:180` (`keepBase` keeps every ring position whoever holds it) and `Program.cs:184` (former positions come only from
  `by_uuid`).
- What it violates: ADR 0011's ownership of tile-scheme names. Before 0051, `RemoveDeadTiles` deleted any scheme-named base tile at a
  non-region position. Inside the ring that guarantee is now gone, and nothing replaces it for tiles of ours that are not in the manifest or
  `by_uuid`. It also contradicts the intent that public output is current.
- Repro 1, an orphaned region image (`P2_AnOrphanedRegionTileAtARingPositionIsNotPinnedForever`, fails):
  1. Region A moves from (10,10) to (11,10).
  2. Its render rewrites `by_uuid` to `11,10`.
  3. The process stops before the ring step and cleanup: a server update that fails or is killed after `render`, or a startup interrupted
     after the region renders.

  At the next startup `RegionLookupPositions` no longer names (10,10). (10,10) is a ring position, so A's old image is kept: never
  overwritten, never removed, and warned once per process. The zoom shows the far tile there because it is not `Live`, so the base tile and
  its ancestors disagree. Control: `P2_Control_Pre0051CleanupRemovesTheOrphan` passes. The same layout without `keepBase` deletes the file,
  as before 0051.
- Repro 2, a lost manifest (`P3_ALostManifestDoesNotFreezeTheRing`, fails): delete `.anaximander.ocean-ring`, as an operator's dotfile
  cleanup, a deploy or rsync that skips hidden files, or a restored backup would. Every existing ring tile becomes "foreign" and is never
  redrawn while it stays in the ring. Here (11,10) needed a redraw when a region appeared at (12,10) and did not get one. Every startup
  logs one warning per ring position.
- Suggested fix (choose one):
  - Treat a regular file at a ring position whose name is the current scheme's tile name as ours, as 0011 does everywhere else. Keep
    protecting only links, directories and non-regular files, and names outside the scheme (all already handled). That removes the
    asymmetry the ADR lists under accepted limits ("an operator file outside the ring is still removed by 0011").
  - Or keep the operator rule, but make former positions durable. Before `WriteTile` replaces a `by_uuid` entry that names a different
    position, append the old position to a small atomic record in MapTilePath (or to the ring manifest as a "region" entry), and consume it
    in the ring step and in cleanup.

  In both cases a lost manifest should degrade to "re-adopt the current scheme's names at ring positions", not to "freeze".
- Tests: P2 and P3, plus the existing operator link and directory tests (they must keep passing).

### M3 (medium) No bound or estimate on ring size, and every startup redraws the whole ring

- Where: `OceanRingOutput.cs:85-90` (`evaluate == null` considers and rewrites every ring position), `Program.cs:210` (startup always passes
  null), `OceanRing.Positions` (no cap). Also the per-update `ReadManifest` and two `Inspect` passes over every ring entry (`:84-90`,
  `:132`).
- What it violates: the cost statement in ADR 0051 Consequences is honest for the 13-region development grid, but says nothing about how
  cost scales with layout.
- Numbers (`P6_ScaleNumbers`):
  - 1,000 scattered regions give 8,000 ring tiles.
  - 100,000 scattered regions give 800,000 ring tiles (the set takes 132 ms).
  - A 99,856-region block gives 1,268.
  - The same number of regions on every other position gives 300,833.

  A ring tile at 1024 px is about 2.0 MB as PNG (P7) and takes about 0.7 s to draw (ADR figure). An island grid of 2,000 lone regions therefore
  adds 16,000 tiles, about 32 GB, and about 3 h of drawing at MaxParallelism 1 to **every** startup. In server mode each notification also
  re-reads the whole manifest and stats every ring position twice, even when nothing in the ring changes. The manifest for 800k entries is
  about 30 MB, rewritten twice by any update that changes it.
- Suggested fix:
  - A ring tile is a pure function of (far/frame/map key, pixel scale, image format, position, sorted neighbour set). Put the key
    (`VoidOcean.Key` + scale + format) in the manifest header and the neighbour mask (8 bits) per line, and at startup redraw only entries
    whose key or mask differ. Unchanged restarts would then cost nothing.
  - Log the ring count and an estimated size before drawing.
  - Consider an operator-visible ceiling (refuse or warn above N) or at least a documentation line on island grids.
- Test: two consecutive startups with the same inputs draw zero ring tiles the second time. A changed map key redraws all of them. A
  changed neighbour mask redraws only that tile.

### L1 (low) A retried update forgets the stale ring removals of its failed attempt, so their zoom ancestors stay stale

- Where: `MapUpdateCoordinator.cs:114-115`. The zoom coordinates are `_pending`, `affected`, `redrawn` and *this attempt's*
  `ocean.Changed`. The removals happen at `OceanRingOutput.cs:120-128`.
- Repro (`P4_ARetryStillReportsTheStaleRemovalsOfTheFailedAttempt`, fails):
  1. Regions (1,1) and (4,4) have a ring. (4,4) leaves.
  2. Attempt 1 deletes ring tile (3,3) and drops it from the manifest. `Changed` contains (3,3). Then the zoom or cleanup throws.
  3. The retry finds nothing stale, so `Changed` is empty.

  Zoom tile 2-2-2 is still live through ring tile (2,2), but nothing regenerates it, because (3,3) is not in `_pending` (only region
  positions are). It keeps showing the deleted ring tile until the next startup or a change nearby. The flip-off path is safe: with an empty
  ring every live ancestor contains a region and is regenerated.
- Fix: accumulate `ocean.Changed` in a coordinator field (like `_ringPending`) that is cleared only at commit, or add the whole
  `plan.Evaluate` set to the zoom coordinates.
- Test: P4 at the coordinator level, with a zoom step that throws once.

### L2 (low) Ring tiles meet an offline region's far-tile placeholder at a seam

- Where: `OceanRing.cs:63-64` and ADR 0051 "every member with a known location counts as a region, offline ones too". `Program.cs:335-339`:
  an offline member with no earlier tile gets the far tile.
- Effect: the ring next to such a member has weight 0 at its edge, so it shows real global-coordinate waves there, while the placeholder is
  the periodic far tile. The render test measures exactly this pairing at a correlation of -0.03, a visible seam. Before 0051 that member was
  surrounded by flat ocean, and after the first 0051 draft by the far tile, both seamless.
- Fix options:
  - Leave placeholder members out of the ring's region set, so they sit in far space.
  - Draw the placeholder as real water at its own position, crossfaded like a ring tile toward its online neighbours.
- Test: a ring tile beside an offline placeholder member: coast step and correlation within the interior range.

### L3 (low) An operator file can still be overwritten through an offline region adopting it

- Where: `Program.cs:335` together with `OceanRingOutput.cs:96`.
- Chain:
  1. An operator file sits at ring position p (foreign, kept).
  2. An offline region B appears at p. `GetTileModDate != null` and `IsOwnedTile` is false, so the operator file is kept as B's "earlier
     tile" and published as B's tile. No `by_uuid` entry is written.
  3. B leaves. p is in `_committed`, so it counts as a former region position, and the ring overwrites the operator file.

  0011 would have deleted that file long before, so this is not a regression against 0011. It does contradict 0051's "never overwritten".
- Fix: build former positions only from positions whose file this process wrote (for example, record them when `WriteTile` is called with a
  region id), not from every committed location.

### L4 (low) `_owned` is not refreshed after the manifest grows, so a failed update leaves `IsOwnedTile` behind the disk

- Where: `OceanRingOutput.cs:110` (manifest written) and `:131` (`_owned` assigned only at the end).
- Effect: if the update fails after writing ring tiles, renders before the retry read the old `_owned`. An offline member newly at a
  position that just received a ring tile then keeps that ring tile as its "earlier image", without a `by_uuid` entry. This is contrived
  (it needs a failure plus a new offline member at that position before the retry), and it costs a cosmetic tile and a missing lookup.
- Fix: `_owned = pending` right after `WriteManifest(pending)`, since that is what the disk claims.

### L5 (low) Cheaper encodings: the PNG knob does nothing; JPEG is the real lever and the docs could say so

Measurements (`P7_EncodingSizes`, the tests' ripple map, 1024 px):

| Encoding | Ring tile | Far tile |
| --- | --- | --- |
| PNG, as written | 2049 KiB | 1920 KiB |
| PNG, zlib 9, all filters | 2037 KiB | 1901 KiB |
| PNG after 6-bit quantisation | 1680 KiB | 1496 KiB |
| WebP lossless | 1851 KiB | 1807 KiB |
| JPEG 90 | 414 KiB | 416 KiB |
| JPEG 75 (the writer's quality) | 247 KiB | 254 KiB |

At 512 px a ring tile is 540 KiB as PNG and 71 KiB as JPEG 75.

The ADR and rendering.md figures (204 MB at 1024 px for 150 files) agree with these. Textured water is noise-dominated: zlib effort
buys about 0.5 %, and quantisation buys about 18 % at a risk of banding that would have to be judged by eye. `ImageFormat = JPEG`, which
operators can already choose, is about 8 times smaller.

Recommendation, not implemented:

- State in `docs/configuration-reference.md` (ADR 0051 section) that with environments enabled JPEG cuts ring, far and zoom output about
  eightfold.
- The reported zoom-time growth (4.6 to 24.4 s, "mostly PNG encoding") would more likely shrink with a *lower* zlib level (1 to 3) than with a
  higher one. That is worth measuring, since the size cost is small for this content.
- Do not quantise without an owner look.

### N1 (nit) A `TileNameFormat` starting with `.` passes validation, but the manifest refuses its own names on read

`ConfigurationValidation.cs:42` allows `.t-{Z}-{X}-{Y}`, and `Acceptable` (`OceanRingOutput.cs:140`) refuses hidden names. A fresh process
then owns none of its ring tiles, and all of them become foreign. Repro: `P5_AHiddenTileNameFormatStillOwnsItsRingTilesAfterRestart` fails
(Owned = 0). Fix: refuse a leading `.` in validation, or accept exactly the names the current scheme produces.

### N2 (nit) On a case-insensitive filesystem, a case-only `TileNameFormat` change deletes the freshly written ring tile

The old entry `map-...` is stale, and `Inspect` finds the new `Map-...` file, so `File.Delete` removes the tile just written. It self-heals at
the next update, because missing listed tiles are redrawn. The product targets Linux. Fix: skip a stale delete when
`string.Equals(old, current, OrdinalIgnoreCase)` names the same position.

### N3 (nit) `Inspect` classifies FIFOs, sockets and devices as `Regular`

`OceanRingOutput.cs:67-72`. A listed FIFO would be deleted or replaced by rename. This is harmless in practice. A check through
`File.GetUnixFileMode` or `FileStatus` would make "regular" mean regular.

### N4 (nit) `ReadManifest` reads the whole file with no size cap

A huge or garbage manifest is loaded entirely at construction time (`:149`). Cap it, for example at 64 MB, and treat a larger file as
unrecognized.

### N5 (nit) A directory at `.anaximander.ocean-ring` fails every startup and update with an IOException from `File.Move`

This fails closed, but the error does not name the cause. Log a clear error.

### N6 (nit) Classic mode now reads every `by_uuid` file at startup

`Program.cs:184` calls `RegionLookupPositions` unconditionally: O(regions) file reads that a disabled run never needs. It could be skipped
when disabled and no manifest exists. Output stays byte-identical either way.

## Checked and sound

- **Ring pixels equal the surface pass.** `P8_RingRealPixelsEqualTheSurfacePass`: the ring's unblended pixels at (1001,1000) compared with
  an `OBBRenderer` render of a bottomless default region at (1001,1000), 256 px: **0 of 65,536 pixels differ** (maximum difference 0). The
  global pixel index, jitter, footprint, haze and display all agree.
- **Crossfade.**
  - `Weight` is smoothstep: 0 at the coast, 1 at 256 m, monotone.
  - Using neighbours only is exact. A region at Chebyshev distance 2 is at least 256 m from every point of the tile, where the weight is
    already clamped to 1. So no counterexample exists, including two regions two tiles apart with a ring tile between them (both are
    neighbours, the nearest wins).
  - The weight depends on global position only, so it is continuous across ring tiles. Pixel centres never have d = 0 inside a ring tile.
  - Row and orientation conventions agree between `Weights`, `Ring` and `Far`.
- **Far tile periodicity.** Every layer's scale times 256 is a whole number (10; 115/230; 26/52). The warp has 3 and 1 whole cycles. Tile-local
  pixel indices make the jitter repeat with the tile, so a 2 x 2 tiling is seamless by construction. The mean claim is tested (0.23 and 0.28
  levels; exact with grey).
- **Bounds.**
  - `Around` uses `long`, and clipping to 0..16777215 is tested.
  - 16777215 is exactly representable as a `float`, so the `Vector2` round trip is exact.
  - `(long)tile.X * pixelScale` and zoom shifts do not overflow.
  - Duplicate and co-located members collapse in the set.
  - Offline members count as regions, consistently in `RingPlan`, `Positions` and cleanup.
- **Manifest hygiene, except M1.** Names with `/`, `\`, NUL, a leading dot (`.`/`..`), the ocean tile, other extensions, malformed
  coordinates, out-of-range or signed numbers, and unknown headers are refused. A manifest that is a link or a directory is not read, a
  manifest link is never followed, and an empty manifest is deleted only when it is a regular file. Duplicate names are last-wins, which is
  safe because the dictionary is keyed by name and writes override.
- **Positions in the ring.** Links (including dangling ones) and directories at ring positions are never written or deleted, and are not zoom
  leaves (tested). An unlisted operator-named file at a position that was never ours is untouched (tested).
- **Order.** Grow the manifest, write each tile atomically, remove stale tiles (never a current region's name), rewrite the manifest. An
  interruption leaves complete files and at most a superset claim, which converges (tested with cancellation). No temporary file is left
  (`AtomicFile` deletes only its own exact temporary).
- **Coordinator.**
  - The ring step runs after the renders and `PrepareAsync`, before the zoom and cleanup, inside `_serial`.
  - `CanAuthorizeCleanup` is checked before any write in an update. Startup throws before rendering when it is false, so the ring never runs
    on an incomplete membership.
  - `RingPlan`'s `Affected(OccupancyChanged)` is exactly the set of ring tiles whose neighbour set can change. Render-only notifications touch
    nothing. A flip, or an unfinished one, uses the whole ring.
  - `_ringPending` is kept until commit.
  - Flip off removes every tile of ours and the manifest. On a retry every live ancestor contains a region, so all are regenerated.
- **Concurrency.** `_owned` is replaced wholesale (`volatile`). Startup's parallel renders read it while no ring update runs. Server renders
  run inside `_serial`. ADR 0018 leaves batch runs against the same directory as an operator responsibility, and the server lease covers the
  ring as it covers other output.
- **Region appearing at a ring position.** The region is rendered first, the stale entry is dropped and the file is not deleted. An offline
  region there gets the placeholder, not the ring tile.
- **Classic byte identity, by reading the code; goldens not run.** Disabled:
  - The ocean tile path is unchanged.
  - `SuperTileGenerator` gets `_ring` empty and `_fills` null, so `FillEmpty` and `CreateImage` are identical to before.
  - `keepBase` is an empty set, so `RemoveDeadTiles` is unchanged.
  - No manifest is created, because no write happens when old and pending are both empty (tested).

  The only changed test assertions are for enabled-mode ocean tiles.
- **Documentation.** ADR 0051 is indexed. The supersession links to 0049 and 0050 are reciprocal. The configuration reference and
  rendering.md are updated. The size and time figures are consistent with P7's per-tile sizes.
