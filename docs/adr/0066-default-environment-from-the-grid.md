# 0066. The default environment is read from the grid; the built-in transcription is only a fallback

- Status: Accepted
- Date: 2026-12-15
- Recorded: 2026-12-15
- Kind: Change
- Historical evidence: Halcyon `a908d62ee` (2026-11-30) dropped the revision from every default environment asset name, which changed their
  ids. The built-in transcription still named the old day cycle (`44928d3b-...`) and water normal map (`60c1bc21-...`), neither of which the
  development grid has; its water then drew with the viewer's grey image (flat blue, no wavelets) from the next full render. The
  development grid's 3D drapes of the all-water region 1010,1000 show wavelets at 2026-12-14 17:08 and 2026-12-15 13:15 and flat blue from
  2026-12-15 19:02, and every 2D tile re-rendered at 20:49 was flat; the 2026-11-30 tile of the same water had wavelets. Worker test setups
  used an empty asset cache, so no earlier check could see water lose its map.
- Implementation: owner direction 2026-12-15 ("doesn't really matter the cause as long as we find a fix, preferably one that won't break against
  future changes" and "shouldn't we be pulling those values from the grid not hardcoding them?"): `GridDefaultEnvironment` and
  `DefaultEnvironment` (`Environment/GridDefaultEnvironment.cs`), `EnvironmentResolver` (the default is a parameter), `TextureCache.GetAssetBytesIfPresentAsync`,
  `OBBRenderer` (`GridDefault`, `DefaultFrameAsync`, the water fallback warning and summary), `TileGenerator`, `RegionTilesetOutput.GridDefault`,
  `MapUpdateCoordinator` (`rendersDone`), frame schema 4; tests `WaterMapGuardTests`, `GridDefaultEnvironmentTests`.
  Read against the development grid only; no viewer comparison.
- Supersedes: [0033](0033-region-environment-frame-and-water.md), only its last two sentences of the frame contract, that the embedded default is
  Halcyon's shipped default cycle (asset `44928d3b-...`) transcribed as values and "provisional: a changed Halcyon default is followed only by
  updating those values and the schema version": the default is the grid's, read from the asset server, and the transcription is a fallback;
  [0049](0049-the-default-environment-follows-eep.md), only "The grid's default EEP" paragraph, that Halcyon has no grid-level default
  environment to read and the grid's default is therefore the built-in day; [0050](0050-water-surface-wavelets.md), only the default normal map's
  id `60c1bc21-...` (now `44452053-...`, and read from the grid's default). Everything else in these records stands
- Superseded by: None

## Context

A region with no `region_environment` row (and a row whose cycle is NULL or unusable) shows Halcyon's default day. Anaximander2 resolved
that to `EnvironmentFrame.Default`, built from `HalcyonDefaultEnvironment`: numbers transcribed from Halcyon by hand, and the id of its water
normal map. ADR 0033 declared the transcription provisional and followed a Halcyon change only by editing it. Halcyon then renamed its
environment assets, the map id the transcription named stopped existing on the grid, `ReadWaterNormalMapAsync` fell back to the viewer's grey
image as ADR 0050 specifies, and every no-row region's water (and the void ocean's) went flat. The only trace was one warning per map and
process, and earlier checks could not see it because their asset caches were empty.

Halcyon does publish its default. `DefaultEnvironments` makes the default sky, water and day cycle library assets of type 56 with **fixed ids**:
version 5 UUIDs of a name inside a fixed namespace (`daycycle:halcyon-day` is `9d9d1bce-5423-5afe-b01a-ef4cef2cca61`), shipped in
`EnvironmentPresetsAssetSet` and stored in the asset server when a region first starts. `EnvironmentState` answers a region with no day cycle of
its own with that cycle and reports the id as `day_asset`. The asset is the viewer's header line and LLSD notation of the same document a region
row stores. On the development grid the WHIP store holds the day cycle, the sky, the water and the normal map `44452053-...`, and holds neither
`44928d3b-...` nor `60c1bc21-...`. The core database has no environment table and there is no configuration to read.

## Decision

**The grid is the source.** With environments enabled, the default environment is the asset `9d9d1bce-5423-5afe-b01a-ef4cef2cca61`, read through the
same asset reader as every texture (WHIP or the local asset folder), parsed with the stored cycle's own bounded parser and rules (512 KiB, the
header line skipped, asset type 56), and resolved to a frame. It is read once per process and kept: an asset id never changes content, so a changed
Halcyon default arrives under a new id and a new Anaximander2 release names it (a Halcyon that stopped serving this id falls back below). Its frame is
the frame of a region with no row, of a row Halcyon would read as having none, of a stored cycle that cannot be read (it is replaced by the default
cycle, with the warning ADR 0033 already gives), the default the `IsDefault` flag compares with, the void ocean, the far ocean tile and the ring
tiles, and the 3D look file's void look. The frame's source hash covers the asset's bytes, so a changed grid default is a different frame.

**The built-in transcription is a fallback.** When the asset cannot be read (no asset source is configured, the asset server has no such asset,
the read fails or times out, the asset is not a settings asset, or it is over the limit or unusable) the built-in frame, which is
`EnvironmentFrame.Default`, answers, and one warning names the reason and says the grid's default is not being followed. A failure is kept for 60
seconds so that a burst of renders shares one attempt and one warning, then the grid is asked again, so a grid that starts later is followed from
then on. The transcription now names Halcyon's current ids (day cycle `9d9d1bce-...`, normal map `44452053-...`; every value is unchanged from the
first transcription, read again at Halcyon `d1dbe379d`), and `EnvironmentFrame.SchemaVersion` is 4. Only cancellation propagates; an unreadable
default never fails a tile.

**A lost water map is loud.** Each render whose water binds the viewer's grey image names its region in one warning
(`Region 1010,1000: its water is drawn with the viewer's grey image ...`), and the end of a batch of renders (the startup batch, an update's
renders) logs one summary naming every region, and the void ocean and ring, whose water fell back. ADR 0050's per-map warning stays (once per map
and renderer) and now names which map is missing; the summary names who paid for it.

**A guard test** (`WaterMapGuardTests`) renders a no-row region and a region with a stored cycle, on the production resolution and render path,
with a real non-flat normal map served through the texture cache: the grid's default naming a map the built-in does not (the water must follow the
grid), the built-in fallback with the map the development grid serves, and a stored cycle naming its own map; each fails when the water equals
the grey-image render or is no more varied than it.

Artist data does not ship: the default's values reach published output only as derived render values (the frame's codes in the look file, the
rendered pixels), as ADR 0064 requires; the asset id and the map id appear in logs and the render-cache key, as they did.

## Consequences

- A region with no row follows the grid's default through an asset rename or a changed default, without a code change, as long as the asset id is
  the one Halcyon publishes. If Halcyon ever renames the day cycle itself, the fallback warns on every attempt and the transcription answers until
  `HalcyonDefaultEnvironment.AssetId` is updated; the warning names the id it asked for.
- One more small asset read per process (lazily, on the first render with environments enabled), and one per minute while the grid has no such
  asset. A deployment with no asset source logs the fallback warning once a minute while it renders.
- The render of every region reads the default before its own row, so a render waits for it once; the 3D look file takes the default most
  recently resolved by a render (the built-in one if none has run).
- A grid whose default day cycle differs from Halcyon's (a changed library) is drawn with its own values.
- Not done: following an `ExtEnvironment` capability answer (it needs a viewer session and a region simulator); a region-specific asset id
  (`day_asset_id` of a row names the cycle the row stores, which the row already carries inline).

## Evidence

- Halcyon `d1dbe379d` (read only, nothing copied): `DefaultEnvironments.cs` (`AssetId`, the ids and the default cycle), `EnvironmentState.cs` 73 and
  327 (the default cycle answered for a region with none, `day_asset`), `bin/assets/EnvironmentPresetsAssetSet/` (`halcyon-day.llsd` and the set file),
  `docs/environment.md` (the ids), `a908d62ee`.
- Development grid, 2026-12-15 (WHIP store searched read-only; the region database `region_environment`: four lab regions have rows, unchanged
  since 2026-12-01, naming `44452053-...`).
- Source: `Environment/GridDefaultEnvironment.cs`, `Environment/HalcyonDefaultEnvironment.cs`, `Environment/EnvironmentResolver.cs`,
  `Renderers/OBBRenderer/OBBRenderer.cs`, `Texture/TextureCache.cs`.
- Tests: `WaterMapGuardTests`, `GridDefaultEnvironmentTests`, the existing `WaterSurfaceRenderTests` and `EnvironmentWaterTests`.
