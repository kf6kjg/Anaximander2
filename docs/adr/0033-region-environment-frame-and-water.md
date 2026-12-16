# 0033. Resolve one environment frame per region and fog its water

- Status: Accepted
- Date: 2026-11-28
- Recorded: 2026-11-28
- Kind: Change
- Implementation: E1; container-free unit/render tests and a narrow MySQL read check; not exercised against a live Halcyon, a real viewer-made cycle or an operator grid
- Supersedes: None; refines the water behavior of [0024](0024-top-down-visibility.md) only while `[Environment] Enabled` is true and a region's frame is not the default, and adds one read to the [0002](0002-read-core-and-region-databases-directly.md)/[0011](0011-database-compatibility-and-authoritative-snapshots.md) boundary
- Superseded by: [0066](0066-default-environment-from-the-grid.md), only the last sentences of the frame contract that make the embedded default Halcyon's transcribed, provisional default (it is now a fallback for the grid's own default, read from the asset server); [0048](0048-environment-auto-detects-eep.md), only the default of `[Environment] Enabled` ("default false" below: now `"auto"`); [0043](0043-light-and-shadow-every-region.md), only its calibration rule that a region whose frame equals the default's renders exactly as with the setting off, as far as lighting goes (hillshade, face shading, cast shadows, prim lights); the default frame still keeps the configured water and beach palette and the void ocean tile still keeps the configured colors; [0049](0049-the-default-environment-follows-eep.md), only that a frame replaces the MapTileInfo palette "inside that region" while the default frame and the void ocean tile keep the configured colors (every frame, the default's included, now fogs its own water and the void ocean is the grid's default water and sky), and the configured `WaterOverlay` composite while environments are enabled (it now applies only with them disabled); extended (not superseded) by [0050](0050-water-surface-wavelets.md): the frame gains the water surface keys (schema 2) and E1's fogged water gains the viewer's wavelets; refined (not superseded) by [0065](0065-viewer-terrain-composition-and-detail-textures.md): the bed under E1's fog is the viewer-composed terrain colour instead of the terrain-palette colour

## Context

Halcyon's EEP has landed (region database upgrades 2 and 3, Halcyon `d881bc44`). A
region's whole day cycle is stored inline in `region_environment.day_cycle` as LLSD
notation, NULL meaning Halcyon's shipped default, and llSetEnvironment keys are layered
from `script_overrides`. A map tile is a still image, so it needs one frame per region.
The format has no noon marker: Halcyon's default cycle has its sun highest near position
0.268, and 0.5 is its sunset. The owner selected an opt-in setting, default calibration,
the highest-sun midday rule, applying script overrides, and the Firestorm 26.5.0 water
fog. Evidence: [environment settings](../evidence/environment-settings.md).

## Decision

**Opt-in and calibration.** `[Environment] Enabled` (default false). Off: no environment
row is read and every pixel is as before. On: a region whose row is absent, whose day
cycle is NULL without overrides, or whose resolved frame equals the embedded default
within 1e-6 on every rendered value, renders exactly as with the setting off. Any other
frame replaces the MapTileInfo ocean/beach palette inside that region. The void ocean
tile keeps the configured colors. Seams between regions are hard. Parcel environments
(E5) are not read.

**Reads.** One read-only query of the region's `region_environment` row on every render,
cancellable, under the region's command timeout. Text over 512 KiB is measured with
`OCTET_LENGTH` and never transferred. A database without the table (upgrade 2 not run)
means the default environment with one warning per region and process. So does a table
without the `script_overrides` column (upgrade 3 not run): Halcyon `d881bc44` selects that
column unconditionally, so on such a database its `EnvironmentState.Load` fails, logs that the
upgrade must be run and keeps an empty state, and its visitors see the default day. A row
there describes no environment anyone is shown, and drawing its cycle would paint water no
visitor sees. Only a Halcyon build before the column existed could have written such a row.
Any other
read failure fails the tile and revokes cleanup authority, like terrain and prim reads:
a transient outage must not publish a tile drawn with the wrong environment.
`day_asset_id`, `env_version`, `day_name`, `day_length`, `day_offset`, `track_alt*` and
`flags` do not affect a midday ground-track frame. No settings asset is fetched.

**Bounded parser.** Application-owned LLSD notation reader (no viewer or LibreMetaverse
code): at most 512 KiB of UTF-8, nesting 16, 152,000 values, 1,024 characters per string
or key, 8,192 elements per container. Finite reals only; binary, dates, URIs, duplicate
keys, invalid Unicode and trailing content are refused. Cancellation is observed while
parsing and propagates; every other failure is a format refusal.

**Day-cycle model.** Viewer validation and playback (Firestorm 26.5.0): 2 to 5 tracks,
at most 56 keyframes per track and 300 frames; track 0 water, tracks 1 to 4 sky; positions
clamped to 0..1, a later keyframe at an equal position wins, a non-real position is
dropped; `key_id` keyframes, missing or wrongly typed frames, missing required keys
(sun/moon rotation, sunlight colour, gamma, max_y, cloud_shadow, water fog colour and
density), non-real scalars, vectors of the wrong length and zero-length rotations refuse
the whole cycle. Values are clamped to the viewer's ranges;
rotations are normalised. Blending is linear with wrap-around and one keyframe playing
alone; sun and moon rotations use shortest-arc slerp. Sun and moon directions rotate the
x axis; the light is the sun if up, else the moon if up, else straight down.

Agreement with Halcyon's own load-time re-check (`SettingsAsset.Check`, `ScriptEnvironmentRules`)
is exact for rows Halcyon wrote. For hand-edited rows these divergences are known and
accepted, and none can fail a tile: an integer scalar refuses the cycle here but Halcyon
accepts it; an integer `key_keyframe` drops the keyframe here but Halcyon keeps it; `!`
(undefined) in an optional key refuses the cycle here but Halcyon and the viewer use the
field's default; an unknown key inside an override map is ignored here but Halcyon refuses
the whole document; and haze values (including overridden ones) are clamped to the viewer's
ranges here but to Halcyon's tighter 0..4 and 0..1. This record does not mirror the re-check.

**Midday.** Sample the ground track (1) at `i/256`; choose the highest interpolated sun,
ties to the lowest position; use 0.5 when the sun is never above the horizon or never
moves. Halcyon's default resolves to 69/256 (sun 73.3 degrees). Track 1 is always used.

**Script overrides.** Overlay `sky.all`, then `sky.1` (track slot wins), on every ground
keyframe and `water` on every water keyframe, key by key inside `legacy_haze`, **before**
the midday search. Slots 2 to 4 and keys a map does not use are ignored. An unknown slot
or section, or a used key of the wrong shape, ignores the whole layer with a warning.

**Frame contract.** `EnvironmentFrame`: schema version 1, a SHA-256 source hash, the
default flag, sun/moon/light directions and up flags, sunlight colour, moon brightness,
ambient, gamma, cloud shadow, the legacy haze fields, max_y, water fog colour and
density, plus diagnostics (position, track 1, overrides applied). A fixed-layout codec
validates every field on decode. A frame is immutable: its source hash is copied on
construction and the embedded default's tracks are immutable arrays, so the shared default
cannot be changed through any reference. The embedded default is Halcyon's shipped default cycle
(asset `44928d3b-c6de-5c5f-8d76-7c349e8cf782`) transcribed as values and resolved by the
same rules. It is provisional: not verified against a live Halcyon, and a changed
Halcyon default is followed only by updating those values and the schema version.

**Fallbacks.** Missing, NULL, unparsable, oversized or invalid day cycles resolve to the
default cycle (with any valid overrides still applied), with a warning; bad overrides are
ignored with a warning. Untrusted text never fails a tile; warnings never echo it. An invalid or oversized input
warns once per region and distinct stored content (source hash) rather than on every
render; the renderer keeps one entry per region, so the memory is bounded by the region count.

**Input hash and caching.** The source hash covers the schema version and each text
input's exact content or NULL/oversize state, not `env_version` or `updated` (they change
without changing the picture and fall after a restored backup), and not `day_length` or
`day_offset` (irrelevant at midday). ADR 0025's region files have no region-level input
hash: their entries are keyed by immutable asset UUID, and nothing skips a render.
Because the mutable row must be read on every render anyway and resolution costs
milliseconds, the frame is resolved per render and not stored; a content-hash key in the
asset-keyed store would add a second key meaning for no measurable gain. Every update,
including an `Environment` notification ([0032](0032-environment-change-notification.md)),
therefore reads the current row.

**E1 water.** A pure function of (surface colour, depth, frame), following Firestorm
26.5.0 `waterFogF.glsl` for a camera straight above the water: thickness
`l = max(depth, 0.1)`, `kd = water_fog_density`, in-scatter
`L = min(kd/(kd+ks) * (1 - 0.98^((kd+ks) l)), 1)^(1/1.7)`, transmittance
`D = 0.98^(l kd)`, result `surface D + srgb_to_linear(fog) L` in linear light.
`ks = 1/max(c, 0.3)` where, as re-verified in `llsettingsvo.cpp` and
`LLEnvironment::toLightNorm`, `c` is the light direction's region **east** component (the
OpenGL permutation puts it third), not its vertical one; Anaximander2 follows the viewer.
Submerged terrain uses its own terrain-palette colour as the bed, then the configured
WaterOverlay is composited over the fogged water as before. Submerged prim fragments, opaque
and translucent, are fogged by the same function instead of toward the painted palette and
then get the same overlay composite at their pixel, so the overlay shows over them as it
does in the default path (where the fog tends to the already overlaid background) and a
sunken prim does not punch a hole through it. The overlay is affine in the colour beneath
it, so overlaying each fogged translucent layer and then blending equals overlaying the
blend. The default path and `Enabled=false` are unchanged.

## Consequences

Opted-in regions with their own water show it; ordinary regions do not change. A region
that changes only its sky also leaves the palette, because any non-default frame replaces
it; a near-default frame is drawn with the physical model, not the palette, so the
transition is discontinuous by design. Reflections, refraction, tonemapping and the
viewer's single-precision arithmetic are not modelled. The midday grid can miss a peak by
up to 1/512 of a cycle. Every render costs one more small query when enabled. The
light and haze effects (E2, E3), shadows (E4) and parcel overrides (E5) build on this
frame and function; prim lights still need the ExtraParams 0x20 read.

## Evidence

- [Parser](../../Source/Anaximander/Environment/LlsdNotation.cs),
  [settings and overrides](../../Source/Anaximander/Environment/EnvironmentSettings.cs),
  [playback](../../Source/Anaximander/Environment/DayCycleBlender.cs),
  [frame and codec](../../Source/Anaximander/Environment/EnvironmentFrame.cs),
  [embedded default](../../Source/Anaximander/Environment/HalcyonDefaultEnvironment.cs),
  [resolver](../../Source/Anaximander/Environment/EnvironmentResolver.cs),
  [water function](../../Source/Anaximander/Environment/WaterFog.cs),
  [row read](../../Source/DataReader/Entities/EnvironmentRow.cs),
  [renderer wiring](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).
- Tests: [parser](../../Source/UnitTests/Environment/LlsdNotationTests.cs),
  [day cycles](../../Source/UnitTests/Environment/DayCycleTests.cs),
  [resolver, codec and water](../../Source/UnitTests/Environment/EnvironmentResolverTests.cs),
  [render goldens](../../Source/UnitTests/Rendering/EnvironmentWaterTests.cs) (pixel
  hashes captured from the starting commit `2324f1b`), [row mapping](../../Source/UnitTests/Database/EnvironmentRowTests.cs)
  and [MySQL reads](../../Source/UnitTests/Database/EnvironmentReadTests.cs);
  synthesized [fixtures](../../tests/fixtures/environment/README.md) and
  [DDL](../../tests/fixtures/database/region-environment.sql).
- Upstream: Halcyon `d881bc44` (rdb upgrades 2 and 3, default cycle); Firestorm
  `e5a7184a` (26.5.0) `waterFogF.glsl`, `llsettingsvo.cpp` (`WATER_FOG_LIGHT_CLAMP`,
  `waterFogKS`), `llenvironment.cpp` (`getClampedLightNorm`, `toLightNorm`, track
  bracketing), `llquaternion.cpp` (slerp), `llsettingssky.cpp` and `llsettingswater.cpp`
  (validators). Read only; no code copied.
- Pending: a live Halcyon row, a viewer-saved cycle, and visual comparison with a viewer.
