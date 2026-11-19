# Brief 04: upstream EEP evidence sweep

Read-only sweep, 2026-11-18, before stage R. Nothing was built or run, and nothing outside this file was changed.
Viewer code is LGPL, so it is described here (names, shapes, formulas in words, file and line ranges), never copied.

## Sources and revisions

| Source | Revision | Notes |
| --- | --- | --- |
| `../halcyon` | branch `modernize/dotnet11`, HEAD `9aa84f0a6a29b8818c2035fdbc4566b37b02ef75` (2026-11-18); working tree has one unrelated change (`docs/containers.md`) | Searched HEAD, all local branches and `git log --all -S ExtEnvironment`. |
| `../halcyon-modernization` | not a git repo; `handoff/16-eep-environment.md` mtime 2026-11-16 20:53 | `handoff/STATUS.md` has no brief 16 entry (only a line saying EEP keys are deliberately not announced in SimulatorFeatures). |
| `../viewers/typhoon/viewer` | not a git repo; `indra/newview/VIEWER_VERSION.txt` = `6.4.4` (Second Life viewer, 2020; build notes `../typhoon.build.20200520.txt`) | **The only viewer here with EEP.** All EEP evidence below is from it (`indra/llinventory/llsettings*.cpp`, `indra/newview/llenvironment.cpp`, `llsettingsvo.cpp`, shaders). |
| `../viewers/phoenix-firestorm` | git `f0d759899192a4e33269a879aae299b4f1a7c76b` (2020-05-23) | **No `llsettings*` files, no EEP.** Only the legacy `EnvironmentSettings` path. |
| `../viewers/inworldz3_viewer` | not a git repo | No EEP. |
| LibreMetaverse | not present as source under `../`. Halcyon's own `Halcyon.Framework/PrimitiveBaseShape.cs` is used for the light wire layout. | |

Caveat for everything from the viewer: 6.4.4 is early EEP. Later Linden releases changed things (advanced atmospherics
tuning, `key_id` handling, PBR sky additions). Where it matters this is flagged as uncertain.

## 1. Halcyon's current state of EEP

**Nothing has landed.** Evidence:

- `database/upgrades/rdb/` holds only `0001-utf8mb4-resident-text.sql`. No rdb 0002. `database/halcyon-rdb-base.sql` has
  `schema_version` row `('rdb', 1, 'utf8mb4-resident-text')` as its last entry and no EEP table. `docs/database.md` documents
  rdb 1 only (it names `regionenvironment.llsd_text` as one of the 10 widened columns).
- `git log --all -S'ExtEnvironment' -- src database tests` finds nothing. In the whole tree `ExtEnvironment` appears only in
  `docs/viewer-support.md:44` (row "Environment": EEP column says "**16**: EEP, with conversion...; **19** retires the legacy capability").
  `tests/Halcyon.ViewerTests/capability-names.txt` lists `EnvironmentSettings` and no `ExtEnvironment`.
- Aperture already lists asset type 56 as a viewer-fetchable kind (`src/Halcyon.Aperture/AssetKinds.cs:64`, `settings_id`, and `"56"` in
  `DEFAULT_VALID_ASSET_TYPES`, line 92). So a settings asset could be stored and served, but nothing creates one. The system inventory
  "Settings" folder (type 56) exists (`docs/viewer-support.md:41`).
- No default sky, water or day-cycle library assets exist. No `UpdateSettingsAgentInventory` or `UpdateSettingsTaskInventory`.
- Handoff 16 is still a plan: item 2 says "new tables", with no column list. It says the new tables take rdb 0002, with the base dump,
  `docs/database.md`, a `schema_version` row, and `TextColumns.tsv` for any resident-writable text column.
  The handoff itself does not list the tables or columns Anax would read.

**Missing, exactly:** the region and parcel environment tables and their columns; the stored form of "day cycle or settings asset
reference"; day length, day offset and track altitudes storage; the parcel-override flag; the default asset UUIDs; the
`ExtEnvironment` capability; the notification hook.

What does exist (legacy, per region):

- `regionenvironment (regionUUID varchar(36) PK, llsd_text text utf8mb4)`. The text is the **verbatim POST body** the viewer sent to the
  legacy `EnvironmentSettings` capability (`EnvironmentModule.cs`: `SetEnvironmentSettings` stores `request` unchanged, `GetEnvironmentSettings`
  returns it unchanged). When absent the module answers with an "empty settings" LLSD array.
  `RegionEnvironmentData.cs` (the typed legacy shape: ambient, blue_density, haze_*, water fog...) is wrapped in
  `#if USE_REGION_ENVIRONMENT_DATA`, a symbol defined nowhere, so it is dead code and not a contract.
- `regionsettings` (PK `regionUUID char(36)`): `water_height double`, `use_estate_sun int`, `fixed_sun int`, `sun_position double`,
  `sunvectorx/y/z double`, plus terrain textures and elevations (Anax already reads those).
  `water_height` is the water level EEP does **not** carry, so Anax keeps reading it from here.
- Per the brief, Anax must not read the legacy tables for environment. They are recorded here only to distinguish them from EEP.

## 2. Legacy `land` and parcel bitmap layout (independent of EEP, needed by E5)

`database/halcyon-rdb-base.sql:25-69` (`land`): `UUID varchar(255) PK`, `RegionUUID`, `LocalLandID int`, `Bitmap longblob`, `Name`, `Description`,
`OwnerUUID`, `IsGroupOwned`, `Area int`, `LandFlags int unsigned`, `LandStatus`, `SnapshotUUID`, landing and media columns, `Dwell`, and others.
One row per parcel. There is **no** environment column and no parcel "allow environment" column.

Bitmap layout, from `Halcyon.Region/CoreModules/World/Land/LandObject.cs` (`convertLandBitmapToBytes` ~969-1000,
`convertBytesToLandBitmap` ~1002-1024, `containsPoint` ~101-110) and `MySQLRegionData.cs` (`BuildLandData` ~1991-1997, `DefaultRegionBitmap` 1974-1980):

| Property | Value |
| --- | --- |
| Size | exactly 512 bytes = 4096 bits = 64 x 64 cells |
| Cell size | 4 m x 4 m (`containsPoint` tests index `x/4`, `y/4` of region metres); 256 m / 4 = **64 cells per side** |
| Bit order within a byte | least significant bit first: bit `k` of byte `n` is cell number `8n + k` |
| Cell order | row-major with **y as the outer index and x as the inner**: cell number = `y_cell * 64 + x_cell`. So byte index = `(y_cell*64 + x_cell) / 8`, bit = `x_cell % 8` |
| Row orientation | region coordinates: x east, y **north**. Row 0 (`y_cell = 0`) is the **south** edge. A top-down image with north up must flip y. This is the SL `ParcelProperties` wire layout too. |
| Meaning of a set bit | the cell belongs to this parcel. A NULL `Bitmap` is read as all bits set (0xFF x 512), meaning "the whole region". Parcels partition the region; each cell belongs to exactly one row. |
| Parcel identity for the override | `LocalLandID` (the viewer passes the parcel's local id as `parcelid`, Q5). `UUID` is the global id. |

Halcyon quirk, not our problem but worth knowing: `containsPoint` checks `x <= RegionSize` twice and never tests `y` (line 103 of the file),
so do not copy its bounds test. A decoder must validate length 512 itself and treat other lengths as an error.

Parcel flags: `LandFlags` is a `uint` of LibreMetaverse `ParcelFlags`. EEP does **not** use a parcel flag for "allow environment";
see Q5 (it is an estate/region flag plus a group power).

## 3. EEP settings LLSD (viewer 6.4.4)

Files: `indra/llinventory/llsettingsbase.cpp` (common keys), `llsettingssky.cpp` (key list lines 60-123, validation ~548-640, defaults ~700-765,
getters ~1049-1100 and ~1595-1700), `llsettingswater.cpp` (keys 45-70, validation ~220-260, defaults ~98-120), `llsettingsdaycycle.cpp`
(constants 95-127, `getSettings` 141-193, `initialize` 195-390, track and frame validators ~498-590).

Asset form: a settings asset is asset type 56, **LLSD in notation format with the header line `<? llsd/notation ?>`** (`llsettingsvo.cpp:234`, upload;
read at ~306-315 with auto-detecting `LLSDSerialize::deserialize`, so binary and XML are also accepted by the viewer).
Anax's parser should accept notation and XML, and refuse binary unless there is a reason to take it.

Common keys on every setting: `type` (string: `sky`, `water`, `daycycle`), `name` (string, at most 63 characters), optional `id` (UUID), `hash`
(int), `asset_id` (UUID), `flags` (int, bit 0 no-copy, 1 no-mod, 2 no-trans, 3 no-save).

### 3a. Sky (`type = "sky"`)

All reals are LLSD reals. "RGB" arrays are 3 reals (a 4th, alpha, is tolerated and ignored by color getters).

| Key | Type | Validated range | Use for a static map |
| --- | --- | --- | --- |
| `sunlight_color` | array of 3-4 reals | 0..3 each | E2: direct light color (also used for the moon: the moon has no color of its own) |
| `sun_rotation` | array of 4 reals `[x,y,z,w]`, a unit quaternion (normalised on load) | | E2/E4: sun direction (Q4) |
| `moon_rotation` | array of 4 reals, quaternion | | night: moon direction |
| `moon_brightness` | real | 0..1 (optional) | night: moonlight scale |
| `star_brightness` | real | 0..500 | ignore for the map (default 250) |
| `gamma` | real | 0..20 | E2: grade exponent (default 1.0) |
| `glow` | array of 3-4 reals | | sun halo shape; ignore |
| `max_y` | real | 0..10000 | E2/E3: altitude cap in the atmosphere math (default 1605) |
| `cloud_shadow` | real | 0..1 | E2 optional: raises ambient and dims the sun (Q4) |
| `cloud_color`, `cloud_pos_density1/2`, `cloud_scale`, `cloud_scroll_rate`, `cloud_variance`, `cloud_id` | various | | **Ignore** (clouds are out of scope) |
| `sun_id`, `moon_id`, `bloom_id`, `rainbow_id`, `halo_id`, `sun_scale`, `moon_scale`, `dome_offset`, `dome_radius` | UUID / real | | Ignore (sky dome art) |
| `rayleigh_config`, `mie_config`, `absorption_config` | arrays of layer maps (`width`, `exp_term`, `exp_scale`, `linear_term`, `constant_term`, plus `anisotropy` for Mie) | | Advanced atmospherics. **Ignore** (Q6); required by the viewer's validator, so a real asset has them, but a parser must not demand them |
| `planet_radius`, `sky_bottom_radius`, `sky_top_radius`, `sun_arc_radians`, `moisture_level`, `droplet_radius`, `ice_level` | real | | Ignore |
| `legacy_haze` | **map** | | **Holds the haze fields** below |
| inside `legacy_haze`: `ambient`, `blue_density`, `blue_horizon` | RGB arrays | 0..3 | E2 (ambient), E3 (the others) |
| inside `legacy_haze`: `haze_density`, `haze_horizon` | real | 0..5 | E3 |
| inside `legacy_haze`: `density_multiplier` | real | 0.0001..2 | E3 |
| inside `legacy_haze`: `distance_multiplier` | real | 0.0001..1000 | E3 |

Important details:

- In EEP the haze fields are **scalars inside `legacy_haze`**, not the 4-vectors of legacy WindLight (which put the real in element 0). A top-level
  `ambient` is also honoured as a fallback. Lookup is: `legacy_haze.<key>` first, then top-level `<key>`, then a hard-coded default
  (`llsettingssky.cpp:1049-1100`): ambient 0.25 grey, blue_density (0.2447, 0.4487, 0.7599), blue_horizon (0.4954, 0.4954, 0.6399),
  haze_density 0.7, haze_horizon 0.19, density_multiplier 0.0001, distance_multiplier 0.8. A sky with no `legacy_haze` is legal.
- `gamma`, `max_y`, `sunlight_color`, both rotations and `cloud_shadow` are read from the top level with no fallback (a missing key yields 0 or a null
  quaternion), so a parser must default them itself (suggested: gamma 1, max_y 1605, quaternion identity, cloud_shadow 0).
- The viewer's `defaults()` sky (the viewer's own constants, not a Halcyon asset): sunlight (0.7342, 0.7815, 0.8999), gamma 1.0, max_y 1605, cloud_shadow 0.27,
  moon_brightness 0.5. Halcyon's default asset values are unknown (Blocked list).

### 3b. Water (`type = "water"`)

Names are snake_case in EEP (the camelCase forms `waterFogColor`, `waterFogDensity`, ... belong to legacy WindLight only).

| Key | Type | Validated range | Use |
| --- | --- | --- | --- |
| `water_fog_color` | array of 3-4 reals | 0..1 | **E1**: fog color; default (0.0156, 0.1490, 0.2509) |
| `water_fog_density` | real | -10..10 | **E1**: density `kd` fed straight to the shader (Q6); default 2.0 |
| `underwater_fog_mod` | real | 0..20 | only applies when the camera is below water (raised to a power); **ignore** for an overhead view; default 0.25 |
| `blur_multiplier` | real | -0.5..0.5 | ignore (refraction blur) |
| `fresnel_offset`, `fresnel_scale` | real | 0..1 | ignore (surface reflectance); defaults 0.5, 0.4 |
| `scale_above`, `scale_below` | real | 0..3 | ignore (refraction distortion) |
| `normal_scale` | array of 3 reals | 0..10 | ignore |
| `normal_map` | UUID | | ignore (wave texture) |
| `transparent_texture` | UUID (optional) | | ignore |
| `wave1_direction`, `wave2_direction` | array of 2 reals | -20..20 | ignore (animation) |

Only `water_fog_color` and `water_fog_density` matter for E1. A map is static, so waves and refraction are dropped.
Note that the viewer's EEP default density is 2.0 while Halcyon's dead legacy struct defaults to 16.0 (`waterFogDensity`); how
Halcyon converts and what its default asset holds is an open conversion question (Blocked list).

### 3c. Day cycle (`type = "daycycle"`)

Top-level keys: `name`, `type`, `tracks`, `frames` (and optional `id`, `asset_id`).

- `tracks`: array, **at most 5** entries. Index 0 is the **water** track, indices 1-4 are **sky altitude tracks** (1 = ground level). Extra tracks
  are trimmed. Each track is an array of at most **56** keyframe maps. A day cycle needs at least one water frame and one sky frame to be accepted.
- Each keyframe map: `key_keyframe` (real, track position, clamped to 0..1) and `key_name` (string naming an entry of `frames`).
  `key_id` (a UUID) is accepted by the validator as an alternative to `key_name`, but **in 6.4.4 nothing resolves it**: `initialize` reads only `key_name`,
  so a keyframe with only `key_id` yields no setting and is skipped. Treat `key_id` as "unsupported, skip with a warning".
- `frames`: **map** of `key_name -> a complete inline sky or water settings map** (with its own `type`). Frames are not referenced by asset UUID inside a day cycle;
  the day cycle is self-contained. Several keyframes (also across tracks of the same kind) may point at one frame name.
  The viewer writes frame names as the decimal hash of the frame (`getSettings` ~170-185), but names are opaque.
- A keyframe whose frame has the wrong type for its track (a sky frame on the water track, or the reverse) is dropped with a warning.
- Keyframes closer than 0.02501 to another on the same track are nudged apart (`DEFAULT_FRAME_SLOP_FACTOR`) when the viewer builds an editable cycle with
  `validate_frames`; the animate-only path does not. Anax should not nudge; use positions as given.
- Day length bounds: min 14400 s (4 h), default 14400, max 604800 s (7 days). Day offset: 0..86400 s, default 57600 (16 h). Both live **outside** the
  day-cycle map, in the `ExtEnvironment` record (Q5).
- Viewer-defined default asset UUIDs (constants in source; OpenSim grids have no such assets): day cycle `5646d39e-d3d7-6aff-ed71-30fc87d64a91`,
  sky `3ae23978-ac82-bcf3-a9cb-ba6e52dcb9ad`, water `59d1a851-47e7-0e5f-1ed7-6b715154f41a`.
  A bare sky or water asset becomes a day cycle by dropping it at position 0 on track 1 (sky) or track 0 (water) of the default cycle
  (`llsettingsvo.cpp:1220-1241`). A region or parcel may therefore point at a **sky or water asset** and not a day-cycle asset; Halcyon's schema decides.

Which fields matter by stage (static top-down map):

| Stage | Fields |
| --- | --- |
| E1 water | water `water_fog_color`, `water_fog_density`; sky `sun_rotation` (the water fog model uses the sun elevation, Q6); region `water_height` from `regionsettings` |
| E2 light, hillshade, night | sky `sun_rotation`, `moon_rotation`, `moon_brightness`, `sunlight_color`, `legacy_haze.ambient`, `gamma`, `max_y`, `cloud_shadow` (optional), plus the atmosphere terms that attenuate the sun (`blue_density`, `haze_density`, `density_multiplier`) |
| E3 haze | `legacy_haze.blue_density`, `blue_horizon`, `haze_density`, `haze_horizon`, `density_multiplier`, `distance_multiplier`, `max_y`; the E2 lighting terms |

## 4. Choosing a frame: viewer interpolation semantics

Files: `indra/newview/llenvironment.cpp` (helpers 104-215, track blender 187-300, `calculateSkyTrackForAltitude` 2262-2272, `DayInstance::animate`
2592-2636), `indra/llinventory/llsettingsbase.cpp` (`interpolateSDMap` 163-260, `interpolateSDValue` 262-335), `llsettingssky.cpp` (`blend` 460-520,
`calculateHeavenlyBodyPositions` 972-987, `calculateLightSettings` 1298-1345), `llmath/llquaternion.cpp:650-695` (slerp).

**Time to track position.** `position = ((now + day_offset) mod day_length) / day_length`, in [0,1). Position 0 is the cycle start. The format does
**not** say position 0.5 is noon: the sun's elevation at a position is whatever the keyframes' `sun_rotation` quaternions encode.
Evidence it is arbitrary: the viewer's own built-in default cycle (`llsettingssky.cpp:~720-735`) has its sun highest near position 0.06 and
down near 0.75. The real Linden default day cycle asset is not in these sources. **"Midday" therefore has to be defined operationally** (see recommendations).

**Bracketing keyframes.** In one track, sorted by position: `before` = the keyframe with the largest position <= p (wrapping to the track's last keyframe if
p is before the first), `after` = the first keyframe with position > p (wrapping to the first keyframe). The span from before to after wraps through 1.0 when
`after.pos <= before.pos`: span = `1 - (before.pos - after.pos)` (a single-keyframe track gives span 1.0). The blend factor is
`t = (p - before.pos, plus 1 if p < before.pos) / span`, in [0,1). A track with exactly one keyframe returns that frame unchanged.

**Blend rule.** Result = copy of the `before` frame with each field moved toward `after` by `t`:

| Value kind | Rule |
| --- | --- |
| real | linear: `a + (b - a) * t` |
| integer | linear on the reals, rounded to nearest |
| array of reals (colors, vectors) | component-wise linear; length is the longer of the two |
| `sun_rotation`, `moon_rotation` | **spherical linear interpolation (slerp), shortest arc** (if the dot product is negative the second quaternion is negated); near-identical quaternions fall back to linear. The blended quaternion is not renormalised at blend time; the direction code normalises the resulting vector |
| map (`legacy_haze`) | recursive, same rules per key |
| UUID | takes the `before` value always |
| bool, string | `before` until `t > 0.5`, then `after` |
| key missing on one side | the other side's value is blended against the parameter default; if no default, the present side's value is kept |
| `flags` | bitwise OR; `hash` skipped |
| `rayleigh/mie/absorption_config` | not blended; the `after` frame's value is copied |
| `cloud_shadow` | linear, with special handling when only one side has a cloud texture (ignore: clouds are out) |

A special case: `ambient` can sit either top-level or in `legacy_haze`, so the sky blend first moves it into the structure of the destination frame
(`llsettingssky.cpp:465-490`). A parser should normalise `ambient` into one place before blending.

**Ground track.** The viewer picks the sky track from the **agent's absolute region Z in metres** (`onAgentPositionHasChanged` passes `localpos.z`, not height above terrain):
with the region's three altitudes `a1 <= a2 <= a3` (the response's `track_altitudes`, Q5): z <= a1 -> track 1; a1 < z <= a2 -> track 2; a2 < z <= a3 -> track 3; z > a3 -> track 4.
The altitudes array is stored with a leading 0 (`{0, a1, a2, a3}`), and z <= 0 maps to track 1. If the chosen track is **empty**, the viewer uses the next lower track that has keyframes
(down to track 1). A day cycle whose water track (0) or ground track (1) is empty is **rejected as invalid** and the viewer falls back to the region environment, and from there to the viewer default.
For the map: any terrain + up to 256 m below `a1` is track 1. If Halcyon's region altitudes put `a1` lower than the highest terrain, the ground track still would be track 1 for ground-level points, so
**use track 1 and note it** (a1's default is not in the viewer source).

**Water.** There is exactly one water track (0); it is blended by the same bracket-and-linear rule with the same day position. The water track does not depend on altitude.

**Layering.** Sky and water are resolved independently down the priority chain: edit, local, pushed (experience), **parcel**, **region**, default. The first
instance that supplies a sky provides the sky; likewise water. A parcel environment replaces the region's for points in that parcel. The parcel's own day length and offset
apply to it (each record carries its own).

**Sun direction.** `sun_direction = normalise(rotate the unit x axis by the quaternion sun_rotation)`. Components are in the region frame: x east, y north, z up. "Sun is up" means `direction.z >= 0`.
The moon is the same with `moon_rotation`. East angle is not applied separately; any legacy east angle was folded into the quaternion on conversion.
`quaternion LLSD` is `[x, y, z, w]` (order from `llquaternion.h:176-195`).

**Which body lights the scene** (`getLightDirection`): sun direction if the sun is up, else the moon's if the moon is up, else straight down (0,0,-1).

**Viewer-side light values** (`calculateLightSettings`, CPU path; the shaders re-derive similar values per pixel):

- `light_atten = (blue_density + 0.25 * haze_density) * density_multiplier * max_y` (per color channel).
- `light_transmittance = exp(-(blue_density + haze_density) * density_multiplier * max_y)` (per channel).
- `lighty = 1/|light_dir.z|` (floored at a tiny epsilon so it stays finite).
- `sunlight_atmos = sunlight_color * exp(-light_atten * lighty) * light_transmittance`. This is the "sun diffuse" the viewer reports.
- `ambient_cloud = ambient + (1 - ambient) * cloud_shadow * 0.5`. The sun is multiplied by `(1 - cloud_shadow)` before adding ambient.
- Moon: `moonlight = sunlight_color * exp(-light_atten * lighty) * light_transmittance * moon_brightness` (moon_brightness is 0.001 if the moon is below the horizon); moon ambient is a fixed bluish 0.0125 x (0.66, 0.66, 1.2).
- `gamma` is applied by the viewer's final soft-clip/gamma step: scale a color above 1 down preserving ratio, then `1 - (1 - 2c)^gamma` on saturated values (`gammaCorrect` 1196-1217). With gamma 1 this is the identity apart from the clipping.

## 5. `ExtEnvironment` capability shapes

Files: `indra/newview/llenvironment.cpp` (key names 70-90; request 1859-1903, update 1905-1975, reset/delete 1977-2025, response parsing 2054-2122,
permissions 954-990), `llviewerparcelmgr.cpp:1640-1735`, `llestateinfomodel.cpp:76-85`, `llregionflags.h:58`, `roles_constants.h:105`.

The capability URL is registered by name `ExtEnvironment` (`llviewerregion.cpp:2900`).

**GET** `{cap}` returns the region environment; `{cap}?parcelid={n}` returns a parcel's. Response LLSD map: `environment` (map, below). Region and parcel GETs
return the same shape. `parcelid` is the parcel's local id.

**PUT** `{cap}[?parcelid={n}][&trackno={k}]` with body `{ "environment": { ... } }`, answered by `{ "success": bool, "message": string (on failure),
"environment": {...} (the new state) }`. **DELETE** with the same query resets to the default/parent and answers the same way (`success`, `message`, `environment`).
`trackno` (1..4) addresses one sky altitude track and then no day length, offset or altitudes are sent.

PUT body fields (`environment` map): `day_length` (int seconds, sent only if > 0), `day_offset` (int seconds, only if > 0), `track_altitudes` (array of exactly **3**
reals, sent for the **region** only), **one of** `day_cycle` (the full day-cycle LLSD of 3c) or `day_asset` (UUID of a stored settings asset, with optional `day_name`
string), and `flags` (int; the settings flag bits of section 3).

Response/GET `environment` fields:

| Key | Type | Meaning |
| --- | --- | --- |
| `is_default` | bool | true: the viewer default applies (absent means true) |
| `parcel_id` | int | the parcel's local id, or absent/invalid for the region |
| `region_id` | UUID | |
| `day_cycle` | map | the inline day cycle (3c); if absent the viewer uses the region's day length and offset and the default |
| `day_length`, `day_offset` | int seconds | only read when `day_cycle` is present (else the region's are used) |
| `day_hash` | int | change-detection hash of the cycle |
| `day_asset` | UUID | the settings asset the cycle came from, if any |
| `day_names` | string or array of strings | names for display |
| `track_altitudes` | array of 3 reals | region only (a1, a2, a3) |
| `env_version` | int | parcel environment version; -1 = unset/default, -2 = invalid |

Thus a record for Anax needs: either an inline cycle or a settings-asset reference, plus day length, day offset, altitudes (region), the parcel local id, and the
version. The viewer treats a response without `day_cycle` as "use defaults".

**Permission and override model.**

- Region environment: edited by an estate manager (`canManageEstate`) or a god. Not a parcel flag.
- Parcel environment: needs the group power `GP_LAND_ALLOW_ENVIRONMENT` (bit 46) on the parcel and the **region's override flag**.
  That flag is estate/region flag `REGION_FLAGS_ALLOW_ENVIRONMENT_OVERRIDE = 1 << 9` (the estate "allow parcel environment override" setting).
  It reaches the viewer in `ParcelProperties` inside `ParcelEnvironmentBlock { ParcelEnvironmentVersion (S32), RegionAllowEnvironmentOverride (BOOL) }`.
  So the "parcel allows environment" setting is **region-wide**, not per parcel; whether a parcel has its own environment is only "a record exists for it".
  Halcyon's `regionsettings` and `land` have no column for it. Where Halcyon will keep the estate flag is unknown (Blocked list).
  Open question for the map: when the override flag is off but a parcel record exists, the viewer would still show the parcel record if the simulator sends it
  (the flag gates editing in the viewer, not display). The most faithful rule is "apply a parcel record when it exists and the region allows overrides". Decision needed.
- The viewer is told a parcel's environment changed through `ParcelEnvironmentVersion` in `ParcelProperties` (it compares with its cached version and re-GETs).
  There is no dedicated event-queue message in this source for region changes; legacy used the estate/region info messages.

## 6. Haze to aerial perspective (inputs only)

Files: `indra/newview/app_settings/shaders/class1/windlight/atmosphericsFuncs.glsl` (haze math), `class2/windlight/transportF.glsl` (final blend),
`class3/windlight/transportF.glsl` (advanced-atmospherics path), `class1/environment/waterFogF.glsl` (water).

Two atmospheric models exist in 6.4.4. The **legacy haze model** (class 1 and 2 shaders, fed by `legacy_haze`) is what the fields above drive.
The class 3 path uses the Rayleigh/Mie/absorption layers and is much heavier. A map cannot know which path a viewer used, so the legacy model is the right one to approximate.

Legacy haze math, in words (per color channel unless noted):

- Distance `d` from the camera to the surface point, with the vertical component of the view vector clamped so that the point's altitude never exceeds `max_y` (the vector is scaled
  down to fit).
- Optical depth `tau = (blue_density + haze_density) * density_multiplier * distance_multiplier * d` (blue_density is per channel, haze_density a scalar).
- Attenuation `atten = exp(-tau)`.
- Weights: `blue_weight = blue_density / (blue_density + haze_density)`, `haze_weight = haze_density / (blue_density + haze_density)`.
- Additive haze color = `(blue_horizon * blue_weight * (sun*(1-cloud_shadow) + ambient) + haze_horizon * haze_weight * (sun*(1-cloud_shadow)*glow_term + ambient)) * (1 - atten)`,
  where `sun` is `sunlight_color` after the attenuation of Q4, `ambient` is cloud-adjusted, and `glow_term` (range about 0.25..1+) depends on the angle between the view ray and the sun and
  on `glow`. For a straight-down view the angle term is a constant that depends on sun elevation; a fixed middle value is a reasonable approximation.
- Final color (class 2): `surface * atten.r + additive * 2` (the red channel's attenuation is used for all channels in class 2).

For a **nominal overhead camera** at height `H` above the surface point, `d = min(H, max_y)`. With the viewer's fallbacks (blue_density about (0.24, 0.45, 0.76), haze_density 0.7,
density_multiplier 0.0001, distance_multiplier 0.8) and `H = 256` this gives `tau` of only about 0.02 to 0.03, so a default sky is nearly invisible at that distance, which is
why a calibration-against-default rule is feasible. Dense fog (large `haze_density` or `density_multiplier`) is what moves it. Caveat: it is an extrapolation of a perspective model to a camera far above
the point; there is no viewer evidence for what a "map" looks like. The scale `H` is a free parameter for Anax (recommendation below). I could not verify from source whether the shader's "y" axis in that math is world-up
or a different axis (the code uses a rotated eye space); the clamp is therefore stated as "the altitude component".

Water fog, seen from above (`waterFogF.glsl`, `llsettingsvo.cpp:925-945`, `lldrawpoolwater.cpp:545-575`): thickness `l` = water depth along the view ray (for a straight-down view, `water_height - terrain_height`,
with a minimum of 0.1); `kd = water_fog_density` (the `underwater_fog_mod` only applies to a camera below water); `ks = 1 / max(sun_direction.z, 0.3)`; `es` = 1 for a straight-down view.
Reading of the shader: transmittance of the surface `D = 0.98^(l * kd)`; in-scattered fog weight `L = min( kd/(kd + ks*es) * (1 - 0.98^((kd + ks*es) * l)), 1)`;
result `surface * D + water_fog_color * L`. The base 0.98 is a constant in the shader. Treat the exact formula as a reading of the shader, not a verified reproduction.

## 7. Lights and other `ExtraParams`

`ExtraParams` wire layout (viewer `llviewerobject.cpp:1530-1553`; `llprimitive.cpp:1615-1630`; Halcyon writer `PrimitiveBaseShape.cs:603-690`, reader `769-830`):

- `u8 count`, then per parameter: `u16 type` (little endian), `u32 size` (little endian), then `size` bytes.
- Types: `0x10` flexible (16 bytes), `0x20` **light (16 bytes)**, `0x30` sculpt (17 bytes), `0x40` light image/projector (28 bytes), `0x60` mesh, `0x70` extended mesh (animesh flag, 4 bytes); `0x50` reserved server-side.
- The viewer validates sizes (flexible 16, light 16, sculpt 17, light image 28, extended mesh 4) and skips others.

**Light (`0x20`), 16 bytes, field order:**

| Offset | Size | Field | Notes |
| --- | --- | --- | --- |
| 0 | 1 | red | `u8`, divide by 255 |
| 1 | 1 | green | `u8` |
| 2 | 1 | blue | `u8` |
| 3 | 1 | intensity | `u8`, the color's alpha; divide by 255 (Halcyon clamps to <= 1) |
| 4 | 4 | radius | `f32` little endian; viewer clamps 0..20 m (default 10) |
| 8 | 4 | cutoff | `f32`; viewer clamps 0..180 (default 0) |
| 12 | 4 | falloff | `f32`; viewer clamps 0..2 (default 0.75) |

Byte order checked on both sides: viewer pack order is color (4 bytes), radius, cutoff, falloff; Halcyon `GetLightBytes` and `ReadLightData` agree.
Whether the bytes are sRGB or linear is a viewer-version detail (6.4.4 reads them as linear and offers an sRGB UI conversion); a map should treat them as direct display color.
Flexible (`0x10`) and sculpt/mesh/projector carry nothing needed for lights.

**Can lights be read in Anax?** Yes in principle: `prims.ExtraParams` (`longblob`, `halcyon-rdb-base.sql:254`; read by `MySQLRegionData.cs:2230` into `PrimitiveBaseShape.ExtraParams`)
already reaches Anax as `Prim.ExtraParams` (`Source/DataReader/Entities/Prim.cs:79`). The Thoosa snapshot also carries separate `LightColor`, `LightRadius`, `LightCutoff`, `LightIntensity`, `LightEntry`
(`PrimShapeSnapshot.cs:152-167`), which is an alternate source if Anax ever reads Thoosa. But Anax's own `ExtraParams.TryRead` (`Source/Anaximander/Geometry/ExtraParams.cs`) frames correctly with the
length field and then **keeps only kind `0x30`**, so a light needs a new read of kind `0x20` there. Halcyon's reader ignores the length field and assumes fixed sizes (it would mis-frame
`0x60`/`0x70`); Anax must keep using the length field.

## Contract recommendations (not upstream-verified; for the frame contract of stages R to E3)

A resolved frame is one value per (region or parcel), after picking track and time. Types: `float` = single precision, color = linear RGB in the viewer's 0..3 range where noted.

```text
EnvironmentFrame (immutable, serialisable for the cache)
  schema_version        int      cache boundary
  source_hash           bytes    hash of the settings that produced it (input hash for Brief 01 region files)
  is_default            bool     true => calibration baseline, render as today
  sun_direction         float3   unit vector, region frame (x east, y north, z up); from slerped sun_rotation
  moon_direction        float3   unit vector, same frame
  sun_up                bool     sun_direction.z >= 0
  light_direction       float3   sun if up, else moon if up, else (0,0,-1)   [the lighting body]
  sunlight_color        rgb      sunlight_color (0..3)
  moon_brightness       float    0..1
  ambient               rgb      0..3
  gamma                 float    >= 0, default 1
  cloud_shadow          float    0..1 (optional, default 0; may be left unused)
  blue_density          rgb      0..3
  blue_horizon          rgb      0..3
  haze_density          float    0..5
  haze_horizon          float    0..5
  density_multiplier    float    0.0001..2
  distance_multiplier   float    0.0001..1000
  max_y                 float    metres, default 1605
  water_fog_color       rgb      0..1
  water_fog_density     float    -10..10 (default 2.0), as the viewer's kd
  day_position          float    0..1, the position used
  sky_track             int      1 (ground)
```

Rules to propose:

- Parse the day cycle into: water keyframes (track 0) and sky keyframes (track 1 only; the other tracks are not needed for 2D, kept for 3D later). Blend per section 4 at `day_position`,
  then derive directions. Do not renormalise before the slerp. Validate the quaternion length and reject zero length.
- **Defining midday.** The format has no noon marker. Two options, to be decided by the owner: (A) position 0.5, which is wrong for any cycle whose sun peaks elsewhere; (B) **the position on track 1 whose
  slerped sun elevation (the z component of `sun_direction`) is highest**, sampled over, say, 256 positions, ties to the lowest position. B matches "the sun is at its highest" and needs no assumption about the cycle's phase.
  Recommendation: B, with 0.5 as the fallback when no frame has the sun up. State the choice in the ADR.
- **Default calibration.** The default frame must be Halcyon's default sky/water asset values, which are unknown today. Until they exist, define a provisional constant `EnvironmentFrame.Default` equal to the
  viewer's fallbacks and mark it provisional.
- **Parcel overrides (E5):** a parcel frame replaces the region frame for cells of that parcel. A parcel with an invalid cycle (no water or no ground keyframe) falls back to the region's.
- **Failure:** missing, unparsable or invalid assets give the default frame with a warning and never fail a tile.
- **Resource limits for the parser** (taken from the viewer): at most 5 tracks, 56 keyframes per track, positions clamped to 0..1, name at most 63 characters; additionally bound total size
  (the viewer does not, so Anax should), frame count, array lengths (3, 4 and 2 for the known vectors), nesting depth and string length. Reject non-finite numbers.

Stage inputs:

- **E1:** `water_fog_color`, `water_fog_density`, `sun_direction.z` (for `ks`), the water depth from `water_height` and terrain.
- **E2:** `light_direction`, `sunlight_color`, `ambient`, `gamma`, `sun_up`, `moon_brightness` and the attenuation terms (`blue_density`, `haze_density`, `density_multiplier`, `max_y`).
- **E3:** the haze fields above plus the E2 lighting values; the nominal camera height is a free parameter (suggest a config constant, default `max_y`-capped 256 m).

## Blocked / unknown

1. **Halcyon EEP schema, assets and capability do not exist** (Q1). R's reads, E5's parcel schema, the notification hook and the default calibration have no upstream contract. Do not invent tables.
2. Halcyon's default sky, water and day-cycle values and asset UUIDs (handoff 16 item 4): unknown. The viewer's built-in constants are not a substitute, and the legacy-to-EEP conversion rules (including legacy water fog density 16 versus EEP default 2) are undecided.
3. Where Halcyon stores the **estate "parcel environment override" flag** (`REGION_FLAGS_ALLOW_ENVIRONMENT_OVERRIDE`) and the default track altitudes: unknown.
4. How Halcyon will reference a parcel's or region's environment (inline cycle versus a settings asset UUID versus a sky/water-only asset) and how `env_version`, day length and offset are stored.
5. The Linden default day-cycle asset is not in the sources, so the typical phase of a real cycle (where noon sits) is unverified. Midday definition needs an owner decision (A or B above).
6. Evidence is from one viewer (SL 6.4.4, 2020, no git revision). Later Linden releases may differ; `key_id` track entries may be resolved by later viewers. Firestorm 7's OpenSim build was **not** inspected for EEP (the local Firestorm tree predates EEP).
7. The aerial-perspective math was read from the legacy-haze shaders; whether "altitude" in the clamp is the world-up component, and the exact water-fog sign conventions, are my reading and unverified by running anything. The advanced-atmospherics (class 3) path is not modelled.
8. Light sRGB versus linear handling for the 4 color bytes differs by viewer version; ambiguous for a map.
9. LibreMetaverse source was not available locally (used Halcyon's own `PrimitiveBaseShape.cs` and the viewer for the light layout; they agree).
10. `LSL llGetEnvironment`/`llSetAgentEnvironment`, inventory/upload capabilities and the notifier are outside this sweep.
