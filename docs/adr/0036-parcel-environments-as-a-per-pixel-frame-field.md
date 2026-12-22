# 0036. Apply parcel environments as a per-pixel field of frames with hard seams

- Status: Accepted
- Date: 2026-11-28
- Recorded: 2026-11-28
- Kind: Change
- Implementation: E5; container-free unit and render tests, and read tests against disposable MySQL with schema-grounded fixtures; not exercised against a live Halcyon, a real parcel-split region or an operator grid; not compared with a viewer; the caps are provisional
- Supersedes: None; extends [0033](0033-region-environment-frame-and-water.md), [0034](0034-environment-light-and-haze.md) and [0035](0035-environment-shadows-from-a-height-field.md), which stay accepted as written. Only 0033's sentence "Parcel environments (E5) are not read" is overtaken, by this record, while `[Environment] Enabled` is true
- Superseded by: [0043](0043-light-and-shadow-every-region.md), only the default-frame pixel's untouched pipeline (the "Per pixel" default-frame bullet, the light-query gate and "Neutral and default behaviour"): a default-frame pixel is now lit and shadowed, while its water keeps the configured palette; [0049](0049-the-default-environment-follows-eep.md), only that palette water, the last of the default-frame pixel's own pipeline: a default-frame pixel now fogs its water with the default water like any frame
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the caps of 32 frames and 4 shadow directions do not apply; the bounds of the database read stay. The default is this record as written

## Context

Halcyon's EEP lets a parcel have an environment of its own (`parcel_environment`, rdb upgrades 2 and 3), shown to anyone standing on it, unless the
estate's region-wide `allow_parcel_override` switch is off. The map tile is a still image of the whole region, so E1 to E4 (water, light, haze, shadows)
resolve one frame per region ([0033](0033-region-environment-frame-and-water.md) to [0035](0035-environment-shadows-from-a-height-field.md)). The design calls for
parcel overrides with **hard seams** and the owner's standing decisions apply: one renderer evolving in place, shading baked
into the base tiles, everything behind `[Environment] Enabled`, and a region on the default environment renders exactly as today.

Halcyon facts, re-verified in source for this stage (Halcyon `d881bc44`; the files below are identical at `75d9dac3`, the head read):

- `land` (`database/halcyon-rdb-base.sql`): `UUID varchar(255)` primary key, `RegionUUID`, `LocalLandID`, `Bitmap longblob`. The region's parcels are read with
  `select * from land where RegionUUID = ?RegionUUID` (`MySQLRegionData.cs`). A NULL `Bitmap` is read as 512 bytes of `0xFF`, the whole region
  (`BuildLandData`, `DefaultRegionBitmap`).
- The bitmap is exactly 512 bytes, 64 x 64 cells of 4 m, written row-major with **y outer, x inner**, least significant bit first: bit `k` of byte `n` is cell
  `8n + k`, cell = `y * 64 + x`, x east, y north, so row 0 is the **south** edge (`LandObject.convertLandBitmapToBytes`, `convertBytesToLandBitmap`). The region
  maps a point to one parcel through `m_landIDList[x / 4, y / 4]` (`LandManagementModule.GetLandObject`): each cell has one parcel. The land module lets the
  last parcel added win a cell several bitmaps claim; the load order is not stored, so overlap cannot be reproduced and the database is not expected to hold it.
- `parcel_environment.parcel_id` is `land.UUID`, `region_id` the region; a parcel row exists only for a parcel someone set (`EnvironmentState`).
- Which environment applies (`EnvironmentState.cs`): `AllowLocked` is `m_region == null || m_region.Row.AllowParcelOverride`, so **a region with no row allows
  parcel environments** and the column default is 1; with the switch 0 a parcel's environment is hidden (`ParcelVersion` answers "unset", `Describe` returns the
  default for the parcel) and shows again when the switch is turned back on. A parcel row whose `day_cycle` is NULL, or no longer passes Halcyon's check, "has no
  environment of its own: the region's applies", and **a script layer on such a row is discarded** at load (`Wrap`: `day == null && !region` clears
  `ScriptOverrides`). A parcel's script layer therefore means something only on its own day cycle.
- A database where rdb upgrade 2 or 3 was not run makes Halcyon's own load fail and keep an empty state ([0033](0033-region-environment-frame-and-water.md)), so
  its visitors see the default everywhere, parcels included.

## Decision

**Gate.** Parcels are read only when `[Environment] Enabled` is true **and** the region's row allows them: no row (Halcyon's default), or
`allow_parcel_override = 1`. With the switch 0, with a database lacking the EEP tables or the `script_overrides` column, or with environments disabled, **no
parcel row and no `land` row is read** (a test seam counts the calls). Every render reads the current rows; nothing is cached, so an `Environment`
notification re-reads everything, region and parcels, as before.

**Reads** (`Region.GetParcelEnvironmentsAsync`, `ParcelEnvironmentSet`; read-only, parameterised, the same linked deadline, disposal and `ReadFailed` pattern
as the region row). In three bounded phases on one connection:

1. sizes only: `parcel_id`, `OCTET_LENGTH(day_cycle)`, `OCTET_LENGTH(script_overrides)` of the region's `parcel_environment` rows **with a non-NULL
   `day_cycle`**, in `parcel_id` order, at most **128 rows** (one more is requested to learn the cut and reported as `Truncated`). A parcel whose `day_cycle`
   is NULL is not read at all (its row only holds the version and Halcyon discards its overrides);
2. the text of the chosen parcels, each column bounded in SQL by the length phase one **measured for that very parcel and column** (an oversized column, over
   the region's **512 KiB** limit, by 0: it is measured, never transferred), so whatever the rows became in between, no more is transferred than phase one
   budgeted: at most **4 MiB in total** of both columns over all parcels. In phase one the first parcel in id order that would pass the budget ends the list, and
   it and the rest are counted in `SkippedForBudget`. A column that **grew** between the phases comes back NULL and its parcel is left out alone (also counted
   in `SkippedForBudget`; the others are kept); a column that shrank is read as it is. The received text is then totalled once more, in id order, and the first
   parcel that would pass the 4 MiB (which only text that decodes longer than it was measured can do) ends the list: it and the rest are discarded unread and
   counted, as in phase one. So a race costs a parcel, never memory;
3. the chosen parcels' `land` rows (`RegionUUID = region`, `UUID IN (...)`): `OCTET_LENGTH(Bitmap)` and the bitmap only when it is **exactly 512 bytes**. NULL is
   the whole region, any other length is reported (`BadBitmapBytes`) and never transferred, and a parcel with no `land` row (a stale environment row) is
   reported as `NoLand`.

A missing `parcel_environment` table (`NoTable`) or a table without `script_overrides` (`NoOverridesColumn`, probed like the region row so that any *other*
missing column still fails) is an empty set with a status and one warning per region and process, not a failure. Any other failure, including a missing `land`
table, a cancellation or the deadline, throws, fails the tile and revokes cleanup authority like the terrain, prim and region reads. Untrusted text never
fails a tile and is never echoed in warnings.

**Frames.** Each parcel's frame is resolved with the existing resolver from its own cycle and its own script layer (`EnvironmentResolver.ResolveParcel`). A
cycle that is missing, empty, oversized or unusable is **not** the shipped default: it shows the **region's frame**, with a warning, as Halcyon shows the
region's environment on such a row. An unusable script layer is ignored with a warning, as for the region. A parcel with no cycle but a script layer shows the
region's frame (Halcyon discards that layer). A parcel whose frame equals the region's or another parcel's by value (`HasSameValues`) shares its table entry.

**The field.** `EnvironmentField` is a table of distinct frames (index 0 is the region's) and a byte per 4 m cell naming the frame it shows. Parcels are applied in
ascending parcel id (ordinal text, as the database sorts); a cell several bitmaps claim goes to the **lowest id**, with one warning; a cell no parcel claims, and
a parcel that owns no cell, show the region's frame, and a parcel that owns no cell is never resolved. A NULL bitmap claims every cell not already taken. The
result does not depend on arrival order. At most **32 distinct frames** (the region's included); a parcel past that shows the region's frame, with one warning.
A field with one frame is *uniform* and is the single-frame render of 0033 to 0035.

**Per pixel.** `PixelEnvironment` lays the field over one tile: pixel (x, y), row 0 north, takes the frame of the cell holding its centre, **nearest cell, no
blending: hard seams**. Image row `r` of `h` pixels is world y `(h - r - 0.5) * 256 / h`, so the north-up image flips the bitmap's south-origin rows exactly;
the maths is integer (`CellColumn`, `CellRow`), so any pixel scale from 2 to 4096 maps without error, and a centre exactly on a cell edge goes to the east or
north cell. The lookup is two arrays of the tile's width and height plus the 4096-cell table: nothing is allocated per pixel.

**E1 to E4 per pixel.** Every stage reads the pixel's own frame. Region-wide inputs stay region-wide: the water height, the terrain, the prim geometry and the
lights. The void ocean tile is untouched.

- A pixel whose frame is the **default's** takes the untouched pipeline (configured palette, no light grade, no haze, no shadow), **even inside a custom
  region**, and a custom frame renders as its own uniform render does **even inside a default region**. The tests assert exactly that, pixel by pixel: every
  pixel of a split render equals the same pixel of the uniform render of its frame, on land, shallows, deep water, translucent and opaque prims, with and without
  a `WaterOverlay`.
- E1: terrain, the bed and submerged prim fragments fog with the pixel's frame; the overlay is composited as before.
- E2: the light grade, hillshade and emissive rule use the pixel's frame. Prim lights are positional and shared: each pixel adds them through its own frame's
  grade, so a lamp does not light a default parcel's pixels (they are untouched) and does light a custom parcel's. The light query runs when some frame's lighting
  is not the default's.
- E3: haze per pixel, from its frame's table (a uniform field still runs the old whole-tile pass).
- E4: one caster height field per render, as before. A shadow depends on the light direction, so the frames that cast are grouped by direction (within `1e-6`)
  and **one sweep runs per distinct direction**; a pixel asks its own frame's sweep. At most **4 directions** get a sweep (a constant; each costs one pass over the
  tile); a frame beyond them, in table order, is lit but casts no shadow, with a warning. The directions are swept **one at a time**: a single direction
  consumes the field in place, as the single-frame case does (one sweep, no copy); several read the field and each writes the plane of the pixels its frames own
  into one shared planes array (`HeightShadow.CastInto`), so the memory is the field plus **one** plane however many directions, not one plane per direction.
  The pixels' values are those of separate sweeps, byte for byte (a pixel is only asked its own frame's plane). Consequence, by definition and not an accident: a tower casts onto another
  parcel in *that parcel's* sun direction, so a tower in a west parcel can shade the east parcel's ground eastwards (the review image shows both).

**Bounds and cost.** Per render: three small queries (the last two only if a parcel qualifies); at most 4 MiB of parcel text parsed under the parser's limits; at
most 128 x 4096 bit tests to place parcels; per pixel one table read; at most 4 sweeps of O(pixels) each, each cancellable within a step. The single-frame case
allocates and computes exactly what it did. Measured (Debug, one thread, 512 px tile with 60 towers, field capture plus sweeps): 35 ms for 1 direction, 44 ms for 2, 46 ms for 4; 128 parcels of
hostile text 0.2 s. At 4096 px a sweep is 0.34 to 0.39 s (0035), so four directions are about 1.5 s of sweeps. **Memory per render at 4096 px, counted** (4 bytes per pixel = 64 MiB
per array): the caller's bitmap, the unfogged terrain colours (`SKColor[]`) and the caster field are 64 MiB each, and the planes array of a multi-direction render
is a fourth. Peak during the sweeps: bitmap + colours + field + planes = **256 MiB** (with one direction the field is swept in place: 192 MiB); the field is released
after the last sweep and the render then holds 192 MiB. The first implementation kept one plane per direction (the field plus up to three clones, 384 MiB); its
sentence "256 MiB of planes, plus 64 MiB for the field" counted the field twice, since the field is the last plane, and omitted the terrain colours. One measured
4096 px render (0035): 323 MiB peak resident set for one direction and 390 MiB for four, the test host's own 110 MiB included. The renderer is shared by the
parallel region renders (`Startup.MaxParallelism`, default unbounded), so the process total is these figures times the number of concurrent 4096 px renders; nothing
bounds that aggregate but that setting, and the number of directions is chosen by whoever sets the parcels' environments, so the operator's `MaxParallelism` is the
control for large tiles (docs/rendering.md).

**Neutral and default behaviour.** `Enabled = false`, no parcel with its own environment, `allow_parcel_override = 0`, a database without the tables, and parcels
whose frames equal the region's all give a uniform field and are byte-identical to the 0033 to 0035 pictures. Every existing golden hash is unchanged. A default
region with parcels whose frames are all the default's is byte-identical to the starting commit.

**Constants** (provisional, not configuration): 128 parcels, 4 MiB total text, 512 KiB per column (the region's), 32 frames, 4 shadow directions, 512-byte bitmaps.

## Consequences

A region split between parcels with different skies now shows it: a night parcel beside a noon one, a murky-watered parcel in an ocean region, a parcel that
keeps today's palette inside a custom region. Ordinary regions do not change and cost one cheap query per render while enabled (none when the switch hides
parcels). Limits and open points: the seam follows the 4 m cell grid, not the parcel's true edge; a parcel's structures can cast onto a neighbour in the
neighbour's sun direction; a prim straddling a seam is cut at it; parcels without their own environment never claim cells, so a (corrupt) overlap between an
environment parcel and an ordinary one is not seen; overlap between environment parcels goes to the lowest id, where Halcyon would give the last loaded; more than
128 parcel rows, 4 MiB of parcel text, 32 distinct frames or 4 shadow directions degrade in the documented order with warnings, never a failed tile; the shadow
sweep count is the one real cost. A parcel's own water level does not exist (EEP carries none). Nothing was compared with a viewer, and no live Halcyon region with
parcel environments was read.

## Evidence

- Code: [EnvironmentField, ParcelBitmap](../../Source/Anaximander/Environment/EnvironmentField.cs), [PixelEnvironment](../../Source/Anaximander/Environment/PixelEnvironment.cs),
  [parcel resolution](../../Source/Anaximander/Environment/EnvironmentResolver.cs), [reads](../../Source/DataReader/Entities/ParcelEnvironment.cs),
  [renderer wiring](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs), [per-pixel compositing](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs).
- Tests: [bitmap, cell map, frame table](../../Source/UnitTests/Environment/ParcelFieldTests.cs) (bit order, row 0 south, scales 2 to 4096, quadrants, a one-cell stripe,
  overlap in any order, NULL and wrong-length bitmaps, dedupe, the frame and sweep caps, laziness), [render and resolution](../../Source/UnitTests/Rendering/EnvironmentParcelTests.cs)
  (per-pixel equality with each frame's own render for split, single-parcel, default-in-custom, quadrants and stripe renders, with and without the overlay and at six pixel
  scales; default and equal-frame fields byte-identical; shadows per parcel direction and beyond the cap; the read gate, fallbacks, warnings once, cancellation, failures; hostile text),
  [MySQL reads](../../Source/UnitTests/Database/ParcelEnvironmentReadTests.cs) (rows, bitmaps, NULL, wrong length, no land row, another region, oversize text, missing
  table, column and `land`, 5000 rows, the byte budget, text that grows between the size read and the text read, cancellation, the gate through a real render),
  [renders through one shared renderer](../../Source/UnitTests/Rendering/EnvironmentSharedRendererTests.cs) (differing regions and parcel scenes at once equal their solo renders);
  review images `environment-parcel-*.png` inspected.
- Fixtures: [region-environment.sql](../../tests/fixtures/database/region-environment.sql), [land.sql](../../tests/fixtures/database/land.sql) (the base dump's
  statement, unchanged), [provenance.json](../../tests/fixtures/database/provenance.json) (`parcel_environment`).
- Upstream (read only): Halcyon `d881bc44` / `75d9dac3`: `database/halcyon-rdb-base.sql`, `database/upgrades/rdb/0002`, `0003`,
  `CoreModules/World/Land/LandObject.cs`, `LandManagementModule.cs`, `CoreModules/World/Environment/EnvironmentState.cs`, `Data/MySQL/MySQLRegionData.cs`.
- Pending: a live Halcyon region with parcel environments, a comparison with a viewer, the owner's review of the look.
