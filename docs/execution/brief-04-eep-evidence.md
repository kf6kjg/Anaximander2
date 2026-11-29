# Brief 04: upstream EEP evidence sweep

Read-only sweeps: first 2026-11-18 (before Halcyon's EEP existed), **refreshed 2026-11-28** now that it has landed. Nothing was built or run
(one throwaway script computed sun elevations from the shipped default day cycle), and nothing outside this file was changed.
Viewer code is LGPL, so it is described here (names, shapes, formulas in words, file and line ranges), never copied.

## Sources and revisions

| Source | Revision | Notes |
| --- | --- | --- |
| `../halcyon` | branch `modernize/dotnet11`, HEAD `d881bc44cd9d010b3a6a43bf8859d4a487c60a95` (2026-11-28 18:13) | `git status --short` was empty when read (the request said dirty; it may have been committed since). Read: `docs/environment.md`, `docs/database.md`, `database/upgrades/rdb/0002-0004`, `database/halcyon-rdb-base.sql`, `src/Halcyon.Region/CoreModules/World/Environment/*`, `Framework/Interfaces/StoredEnvironment.cs`, `Data/MySQL/MySQLRegionData.cs`, `src/Halcyon.Framework/LlsdGuard.cs`, `bin/assets/EnvironmentPresetsAssetSet/*`, tests. |
| `../halcyon-modernization` | git `e3843b8d` (2026-11-27); `handoff/16-eep-environment.md` last changed in `a31cbb6` | Now a git repo. Superseded by the landed code above; not re-read beyond that. |
| `../viewers/phoenix-firestorm` | git `e5a7184ae263644d4d65d0c6d0a9ab227f9696b8` (2026-11-23), `VIEWER_VERSION.txt` = `26.5.0`; one staged unrelated deletion in the working tree | **Primary viewer evidence now.** Has `indra/llinventory/llsettings*.cpp`, `indra/newview/llenvironment.cpp`, `llsettingsvo.cpp`, shaders, and the OpenSim-specific branches. The first sweep found Firestorm at a 2020 revision with no EEP; that is no longer true. |
| `../viewers/typhoon/viewer` | not a git repo; `VERSION 6.4.4` (SL viewer, 2020) | The first sweep's only source. Used now only to say what changed. |
| `kokua`, `coolvlviewer`, `inworldz3_viewer` | not inspected | Not needed once Firestorm 26.5.0 was read. |

## Corrections to the first sweep (typhoon 6.4.4 notes that are superseded)

1. **Halcyon's EEP has landed** (rdb 2, 3, 4; `ExtEnvironment`; the settings uploaders; default assets). Section 1 replaces "nothing has landed".
2. **"Midday = 0.5" is wrong for Halcyon's default** and the viewer's built-in default is no evidence (section 4). The first note's claim that the viewer's default
   cycle has its sun high near position 0.06 is retracted: that cycle is a code artifact (arguments swapped, and a static cache makes every frame identical), not a convention.
3. Viewer default sky asset id is `651510b8-5f4d-8991-1592-e7eeab2a5a06` in Firestorm 26.5.0 (typhoon: `3ae23978-ac82-bcf3-a9cb-ba6e52dcb9ad`). Day and water ids are unchanged
   (`5646d39e-d3d7-6aff-ed71-30fc87d64a91`, `59d1a851-47e7-0e5f-1ed7-6b715154f41a`). OpenSim grids have none of them (Halcyon serves its own, section 1).
4. **Water `water_fog_density` validated range is 0.001..100** in Firestorm 26.5.0 (`llsettingswater.cpp:318-355`); typhoon had -10..10. Halcyon clamps 0.001..100 too.
5. **`density_multiplier` lower bound is 0.0000001** in Firestorm (a Firestorm change, FIRE-29682); typhoon 0.0001 (upper 2 unchanged). Other `legacy_haze` ranges unchanged
   (`haze_density`, `haze_horizon` 0..5; `distance_multiplier` 0.0001..1000). **Halcyon clamps `haze_density` 0..4 and `haze_horizon` 0..1**, tighter than the viewer: do not rely on viewer ranges when parsing Halcyon data.
6. **Sky blend:** `rayleigh_config`, `mie_config` and `absorption_config` **are interpolated** in Firestorm 26.5.0 (`llsettingssky.cpp:671-674`), not copied from the `after` frame. A new optional key `reflection_probe_ambiance` (0..10); when a frame lacks it the viewer auto-adjusts. Irrelevant for a map.
7. **Water fog shader** (`class1/environment/waterFogF.glsl:25-80`) changed: the in-scatter weight is raised to the power 1/1.7 and the fog colour is converted from sRGB to linear first (section 6).
   Also corrected from the first note: `ks` uses the **light direction** (sun, else moon, else straight down). Its region z is clamped at -0.1, then the vector goes through `toLightNorm`, which permutes the axes to (y, z, x) (`llenvironment.cpp:1667-1671`, `getClampedLightNorm` `:1724-1732`), and `ks = 1/max(mV[2], 0.3)` reads index 2 (`llsettingsvo.cpp:1123`), which is the region **east** (x) component, not z. Anax follows the viewer as written, though it is physically odd, not the sun direction.
8. **`gammaCorrect`** (CPU helper, same in typhoon and Firestorm, `llsettingssky.cpp:1619-1633`): the "scale down to 0..1" step computes a value that is then **discarded**; the result is `1 - (1 - saturate(2c))^gamma`. The first note described the soft clip as applied. Firestorm 26.5.0's real rendering goes through a tonemapper, so `gamma` is not a faithful single formula there.
9. **Haze shader altitude axis** (first note's open question): resolved. The shaders work in OpenGL axes where `y` is up (`toLightNorm`, `llenvironment.cpp:1667-1672`, maps region (x, y, z) to (y, z, x)), so the clamp of `rel_pos.y` to `max_y` is on the vertical component relative to the camera.
10. Light `ExtraParams`: layout confirmed unchanged; new kinds `0x80` render material and `0x90` reflection probe exist (section 7).

## 1. Halcyon's landed EEP

Evidence: `database/upgrades/rdb/0002-extended-environment.sql`, `0003-script-environment-overrides.sql`, `0004-terrain-pbr-materials.sql`; `database/halcyon-rdb-base.sql:354-389` (the two tables as the base dump
has them), `:425-428` (`schema_version` rows `('rdb', 2, 'extended-environment')`, `3 'script-environment-overrides'`, `4 'terrain-pbr-materials'`); `docs/database.md` rows `rdb 2` and `rdb 3`;
`docs/environment.md`; `src/Halcyon.Region/Framework/Interfaces/StoredEnvironment.cs`; `Data/MySQL/MySQLRegionData.cs:1236-1380`; `tests/Halcyon.IntegrationTests/ExtEnvironmentStoreTests.cs`.
Halcyon's own docs label every viewer claim Documented or Recalled; nothing in them is Measured against a real grid except the `llSetEnvironment` behaviours it names.
Charset of every text column: `utf8mb4` / `utf8mb4_unicode_520_ci`. The tables are InnoDB. A region database that has not had the upgrade has no tables (detect with the `schema_version` rows).

### Tables (SQL as shipped)

```text
region_environment   PRIMARY KEY (region_id)
  region_id             char(36)            NOT NULL
  env_version           int                 NOT NULL DEFAULT 1
  day_cycle             mediumtext          NULL
  day_asset_id          char(36)            NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000'
  day_name              varchar(63)         NOT NULL DEFAULT ''
  day_length            int                 NOT NULL DEFAULT 14400
  day_offset            int                 NOT NULL DEFAULT 57600
  track_alt1            double              NOT NULL DEFAULT 1000
  track_alt2            double              NOT NULL DEFAULT 2000
  track_alt3            double              NOT NULL DEFAULT 3000
  flags                 int unsigned        NOT NULL DEFAULT 0
  allow_parcel_override tinyint(1)          NOT NULL DEFAULT 1
  source                tinyint unsigned    NOT NULL DEFAULT 1
  updated               int unsigned        NOT NULL DEFAULT 0
  script_overrides      mediumtext          NULL            (rdb 3, last column)

parcel_environment   PRIMARY KEY (parcel_id), KEY parcel_environment_region (region_id)
  parcel_id             char(36)            NOT NULL        (= land.UUID)
  region_id             char(36)            NOT NULL
  env_version, day_cycle, day_asset_id, day_name, day_length, day_offset, flags, updated   as above
  script_overrides      mediumtext          NULL            (rdb 3)
  (no track_alt*, allow_parcel_override or source)
```

UUIDs are stored as lower-case hyphenated text (`UUID.ToString()`). `updated` is the database clock's `UNIX_TIMESTAMP()` at the last write.
`region_id` equals `regionsettings.regionUUID` and `land.RegionUUID`.

### Column semantics

| Column | Meaning for Anax |
| --- | --- |
| `day_cycle` | **The whole day cycle, inline.** Halcyon's own serialisation, as LLSD notation **without** the header line, of the viewer's day-cycle settings map: `type 'daycycle'`, `name`, `tracks` (array of at most 5 arrays of `{key_keyframe, key_name}`; track 0 water, 1 to 4 sky) and `frames` (map of name to a complete inline sky or water map, each with its own `type`). At most 512 KiB, at most 300 frames. It is what Halcyon stores **after** parse, check and normalisation (`SettingsAsset.CheckParsed`, `SettingsAsset.cs:82`, `NormaliseDayCycle` `:460`): known keys only, reals everywhere a number is expected, quaternions normalised, `hash`/`id`/`asset_id` removed, keyframes carry only `key_keyframe` and `key_name` (a `key_id` keyframe is refused, so it never reaches the column), track 0 and track 1 are non-empty. Never asset ids for frames. Texture ids inside frames are irrelevant. |
| `day_cycle` NULL | **Region:** "the shipped default day cycle" (below). **Parcel:** "no environment of its own: the region's applies" (the row still exists so the version rises). A non-NULL value that no longer passes Halcyon's check (hand-edited) is read by Halcyon as NULL (`EnvironmentState.Wrap`, `:109-141`); Anax should do the same. |
| `day_asset_id` | Provenance only: the id of the day-cycle asset that was applied **whole** (`day_asset` in the request); zero for an inline cycle, for a sky, water or single track applied to the cycle, and for conversions. **The cycle is never only an asset reference:** Halcyon reads the asset when the request is made and stores the result inline (`ApplyAsset`, `EnvironmentState.cs`), and its read path never fetches assets. Anax never needs Chattel for the cycle. |
| `day_name` | Display name (at most 63 characters). Ignore. |
| `day_length`, `day_offset` | Seconds (4 h to 7 d, 0 to 24 h). Irrelevant to a midday render; the parcel row has its own. Only the deferred stage F needs them. |
| `track_alt1..3` | Region only. Strictly rising, each in (0, 10000]. Altitude in region metres where sky tracks 2, 3, 4 **start**: track 1 up to and including `alt1`, 2 up to `alt2`, 3 up to `alt3`, 4 above. Same as the viewer's pick (section 4: the viewer compares the **agent's absolute region z**). The shipped default cycle has **tracks 2 to 4 empty**, so every altitude falls back to track 1. |
| `env_version` | `1` when a row is first made, `+1` per stored change, never falls (parcel versions are what `ParcelProperties` carries). The viewer-side `-1` unset and `-2` invalid are not stored. A restored backup or a deleted-and-recreated parcel row can show a lower number, so **do not use it as identity or as the only change signal**; hash content (see recommendations). |
| `flags` | Low 16 bits of the settings flags the viewer sent (no-modify, no-transfer). Stored and echoed for the viewer's display; no decision in Halcyon reads it. Ignore. |
| `allow_parcel_override` | **Region-wide** estate switch (`REGION_FLAGS_ALLOW_ENVIRONMENT_OVERRIDE`, bit 9), kept in the region's own row, default 1. A row with no day cycle exists to hold it. **While 0, Halcyon hides every parcel's environment** (a read answers as if none; the parcel rows are kept and show again when the switch is turned back on). No per-parcel flag exists. |
| `source` | `1` a viewer (or a script, or an archive load) set it; `2` converted once from the region's legacy Windlight row (`StoredEnvironment.SourceConvertedWindlight`). A row made only to hold the switch is `1` with no day cycle. |
| `updated` | Seconds, last write. |
| `script_overrides` | NULL = none. See below. |

### The shipped default day cycle (what NULL means)

- Generated by code, `DefaultEnvironments.DefaultDayCycle()` (`src/Halcyon.Region/CoreModules/World/Environment/DefaultEnvironments.cs:398`), and shipped as asset files:
  **`bin/assets/EnvironmentPresetsAssetSet/halcyon-day.llsd`** (7570 bytes, identical to `bin/assets/EnvironmentAssetSet/halcyon-day.llsd`), plus `clear-day-sky.llsd`, five `preset-*.llsd` skies,
  and `bin/assets/EnvironmentAssetSet/calm-water.llsd`. A test fails if a file differs from the code. These files are on the **grid host's** disk and in its asset store, not in the region database.
- Asset ids are version 5 UUIDs of a name in a fixed namespace (`c1d6f7a0-3a52-5b0e-9d6c-4e0a1f2b7c93`), verified here by recomputation against `AssetSets.xml`:
  default day cycle (version 2, current) **`44928d3b-c6de-5c5f-8d76-7c349e8cf782`** (`daycycle:halcyon-day:2`); version 1 `513448de-c4fb-55a6-8207-0588766a03f2` (same content now, frozen id);
  default sky `f3c17b89-6e71-5833-b1cd-992a5df4fa4a`; default water `bba468d9-d840-557b-825f-eba336ecb704`. Asset type 56. They reach the asset store from `bin/assets/AssetSets.xml` on first start, so a grid that overrides that file may lack them.
- Content: water track 0 has one keyframe at 0 (frame `water:Halcyon Calm Water`); sky track 1 has four keyframes, **0 sunrise, 0.25 noon (`sky:Halcyon Clear Day`), 0.5 sunset, 0.75 night**; tracks 2 to 4 empty. Frames are complete sky and water maps.
- An Anax reader **cannot** get it from the database (NULL) and must not reference Halcyon assemblies. Options: **embed** the needed values (it is Halcyon's code-generated data, BSD-3; see section 3d), or fetch asset `44928d3b-...` through Chattel (asset type 56 is served by Aperture). Embedding is the safer default because the asset can be missing and Halcyon's rule is "a changed default takes a new id", which a NULL row cannot reveal.
  For the brief's calibration rule NULL needs **no** reading at all: it means "render as today"; the embedded default is only the baseline that explicit cycles are compared against, and the base for `script_overrides` on a NULL row.
- Default **noon frame** values (Halcyon's own choices): `sunlight_color` (0.95, 0.94, 0.90), `legacy_haze.ambient` (0.82, 0.88, 1.0), `blue_density` (0.22, 0.42, 0.76), `blue_horizon` (0.42, 0.56, 0.82),
  `haze_density` 0.7, `haze_horizon` 0.20, `density_multiplier` 0.0002, `distance_multiplier` 0.8, `max_y` 1500, `gamma` 1, `cloud_shadow` 0.2699; water `water_fog_color` (0.03, 0.18, 0.28), `water_fog_density` 2.0.
  These differ from the viewer's own fallbacks (density multiplier 0.0001, `max_y` 1605, water fog colour (0.0156, 0.1490, 0.2509)).

### `script_overrides` (llSetEnvironment layer)

Format: LLSD notation (no header) of `{ 'sky': { 'all': {...}, '1': {...}, '2': {...}, '3': {...}, '4': {...} }, 'water': {...} }`, every inner map holding **settings keys with their normal values**
(`legacy_haze` is a nested map; `glow` a 3-element list of size, a frame-kept middle value, focus). Test example: `{'sky':{'all':{'gamma':r7}},'water':{'blur_multiplier':r0.25}}`.
Slots: `all` = every sky track; `'1'`..`'4'` = that track; **a track's own slot beats `all`**; water keys apply to the water track whatever the altitude. Calls accumulate key by key.
A frame of a track that has an override plays it **at every keyframe** (overridden keys held constant all day, the rest follows the cycle); a frame shared by tracks is copied for the track that has one
(`ScriptEnvironmentRules.Apply`, `ScriptEnvironment.cs:463`; reader `TryLoad` `:391`, which drops anything that is not what a change writes). A viewer or reset by a person sets the column NULL; a parcel row without its own day cycle has none (nulled on load).
The ExtEnvironment read and `llGetEnvironment` return the **layered** day, so a visitor's viewer shows it.
**Recommendation: a static map applies them.** They persist across restarts and are part of the environment every viewer is shown; ignoring them would draw something no visitor sees. Apply in this order: overlay the `all` keys then the `'1'` keys on every keyframe frame of track 1,
overlay the `water` keys on every frame of track 0, **then** choose the midday position and blend. (Overlay-then-blend equals blend-then-overlay for plain keys because every keyframe holds the same value, but the midday choice reads the overlaid `sun_rotation`.)
Merge `legacy_haze` key by key; for `glow` replace elements 0 and 2 only (E2 and E3 do not use `glow` for the baseline; it can be skipped). Ignore slots `'2'` to `'4'`. Include the column text in the input hash. On any parse failure treat as no overrides, with a warning.

### Parcels, legacy conversion, notifications

- `parcel_environment.parcel_id` is **`land.UUID`** (`land` is unchanged: `UUID varchar(255)` primary key, `LocalLandID int(11)`, `Bitmap longblob`, `RegionUUID varchar(255)`; `halcyon-rdb-base.sql:25-60`). The viewer's `parcelid` is `LocalLandID`; Anax joins on `UUID`.
  Parcels removed (a join, a land reset) delete their row; a **parcel made by subdividing has a new UUID and no environment of its own**; the donor keeps its own. A parcel row with a non-NULL `day_cycle` exists only if someone set it; a parcel with no day of its own starts from the region's day when first set.
  **Rule for Anax:** apply a parcel record to its bitmap cells iff the region row's `allow_parcel_override` is 1 (default 1 when the region has no row) **and** the parcel row has a valid non-NULL `day_cycle`. This settles the first note's open "gate or display" question: Halcyon gates display, not just editing.
- **Legacy conversion (`source = 2`):** at the first start of a region that has a legacy `regionenvironment` row and no EEP row holding a day cycle or a change, `WindlightConverter` (`WindlightConverter.cs:27`) turns the verbatim Windlight message into a day cycle
  named "Region (converted from Windlight)": sky frames `sky:<legacy sky name>`, keyframes at the legacy day times (Windlight convention: **0.5 is noon**, e.g. keys like 12AM at 0 and 12PM at 0.5), one water frame `water:Region Water`, sun and moon from `east_angle`/`sun_angle`, other keys defaulted to Halcyon's default sky.
  The old row is kept untouched. Day length and offset are left at their defaults. **Legacy `waterFogDensity` is copied as is** (Windlight's default is 16, EEP's 2, clamped at 100 by Halcyon), which Halcyon's docs mark "not decided": a converted region may carry a much denser water fog than a default one, and the map shows what viewers show.
- `regionsettings.water_height` is still the water level (EEP does not carry it). The legacy `regionsettings` sun fields (`use_estate_sun`, `fixed_sun`, `sun_position`) and the legacy `regionenvironment` table are not read by the EEP modules (`grep` of `Environment/` finds none); Anax must not use them (the brief's EEP-only rule).
- **Notification hook:** still no sender of `/updateregion` or `/maprules` anywhere in Halcyon (grep of `src`, `docs`, `tests` is empty). Every environment write (capability, `llSetEnvironment`, archive load, legacy conversion, estate switch) funnels through `EnvironmentState.Store` (`EnvironmentState.cs:733`), and parcel row removal through `EnvironmentState.ParcelRemoved`; those are the natural hook points. Halcyon itself only re-sends `RegionInfo` and `ParcelProperties` to agents.

## 2. Legacy `land` and parcel bitmap layout (re-confirmed, unchanged)

`Halcyon.Region/CoreModules/World/Land/LandObject.cs` (`containsPoint` `:101-110`, `convertLandBitmapToBytes` `:970-990`, `convertBytesToLandBitmap` `:993-1015`) and `Data/MySQL/MySQLRegionData.cs` (`DefaultRegionBitmap` `:1868-1874`, bitmap read `:1889-1890`).

| Property | Value |
| --- | --- |
| Size | exactly 512 bytes = 4096 bits = 64 x 64 cells of 4 m x 4 m |
| Bit order | least significant bit first: bit `k` of byte `n` is cell number `8n + k` |
| Cell order | row-major, **y outer, x inner**: cell number = `y_cell * 64 + x_cell`; byte `(y*64 + x) / 8`, bit `x % 8` |
| Orientation | x east, y **north**; row 0 is the **south** edge. A north-up image flips y. |
| Meaning | set bit = the cell belongs to this parcel. NULL `Bitmap` is read as all 0xFF (whole region). Parcels partition the region. |

Halcyon quirk (not ours): `containsPoint` tests `x <= RegionSize` twice and never `y` (`:103`), so do not copy its bounds check. A decoder must validate length 512 and reject other lengths.

## 3. EEP settings LLSD (Firestorm 26.5.0; typhoon 6.4.4 where it differs)

Files: `indra/llinventory/llsettingsbase.cpp`, `llsettingssky.cpp` (key constants 71-140, legacy haze validators 160-190, sky validators 735-825, defaults 885-955, getters/loader 1160-1260, `getColor`/`getFloat` 1388-1415),
`llsettingswater.cpp` (keys 40-65, defaults ~90-110, validators 318-355), `llsettingsdaycycle.cpp` (constants 98-125, `initialize` 195-400, `defaults` 417-460, validators 470-600).

A settings asset is asset type 56, **LLSD notation with the header `<? llsd/notation ?>`** (viewer writes notation, reads any LLSD format: `llsettingsvo.cpp:250,283,335`).
Common keys on every setting: `type` (`sky`, `water`, `daycycle`), `name` (at most 63 chars), optional `id`, `hash`, `asset_id`, `flags` (int).

### 3a. Sky (`type = 'sky'`)

| Key | Type | Viewer range | Use for a static map |
| --- | --- | --- | --- |
| `sunlight_color` | 3-4 reals | 0..3 | E2 direct light colour (the moon reuses it) |
| `sun_rotation` | 4 reals `[x,y,z,w]`, unit quaternion | normalised | E2/E4 sun direction |
| `moon_rotation`, `moon_brightness` | quaternion; real 0..1 | | night |
| `gamma` | real | 0..20 | E2 optional (section 4: not a single formula in the newest viewer) |
| `max_y` | real | 0..10000 | E2/E3 altitude cap in the atmosphere math |
| `cloud_shadow` | real | 0..1 | E2 optional |
| `legacy_haze` | **map** | | holds the haze fields below; may be absent |
| in `legacy_haze`: `ambient`, `blue_density`, `blue_horizon` | 3-4 reals | 0..3 | E2 (ambient), E3 |
| in `legacy_haze`: `haze_density`, `haze_horizon` | real | 0..5 (Halcyon clamps 0..4 and 0..1) | E3 |
| in `legacy_haze`: `density_multiplier` | real | 1e-7..2 (typhoon 1e-4..2; Halcyon clamps 1e-4..2) | E3 |
| in `legacy_haze`: `distance_multiplier` | real | 1e-4..1000 | E3 |
| clouds, textures (`*_id`), `star_brightness`, `glow`, `sun_scale`, `moon_scale`, `dome_*`, `planet_radius`, `sky_*_radius`, `sun_arc_radians`, `moisture_level`, `droplet_radius`, `ice_level`, `reflection_probe_ambiance`, `rayleigh_config`/`mie_config`/`absorption_config` | | | **Ignore.** The three configs are required by the viewer's validator, so real assets carry them; a parser must not demand them (Halcyon fills them if absent). |

Lookup (`llsettingssky.cpp:1388-1415`, `1250-1259`): `legacy_haze.<key>` first, then top-level `<key>`, then a hard-coded default: `ambient` (0.25, 0.25, 0.25), `blue_density` (0.2447, 0.4487, 0.7599), `blue_horizon` (0.4954, 0.4954, 0.6399),
`haze_density` 0.7, `haze_horizon` 0.19, `density_multiplier` 0.0001, `distance_multiplier` 0.8. `gamma`, `max_y`, `sunlight_color`, both rotations and `cloud_shadow` have no fallback (a parser should default them: gamma 1, `max_y` 1605, identity quaternion, `cloud_shadow` 0).
Halcyon-stored frames always have all of these.

### 3b. Water (`type = 'water'`)

Only `water_fog_color` (3-4 reals 0..1) and `water_fog_density` (0.001..100) matter (E1). Viewer defaults: colour (0.0156, 0.1490, 0.2509), density 2.0, `underwater_fog_mod` 0.25 (only for a camera below water; ignore). Halcyon's default: colour (0.03, 0.18, 0.28), density 2.0.
Everything else (blur, fresnel, scales, wave directions, `normal_map`, `transparent_texture`) is ignored.

### 3c. Day cycle (`type = 'daycycle'`)

`tracks`: array of at most 5 (extras trimmed; 0 water, 1 to 4 sky), each at most 56 keyframes `{key_keyframe (real, clamped 0..1), key_name}`; `frames`: map of name to inline sky or water setting. The viewer drops a keyframe whose `key_keyframe` is not a real (an integer is dropped) or that has neither `key_name` nor `key_id`.
**`key_id` is still not resolved** (`llsettingsdaycycle.cpp:512` is its only use); a `key_id` keyframe plays nothing. A keyframe on the wrong kind of track is dropped. The viewer treats a cycle with an empty water track or empty track 1 as invalid
(`llenvironment.cpp:1898-1912`); Halcyon refuses to store one. Keyframes closer than 0.02501 are nudged only in the editor path; the playback path uses positions as given.
Defaults: day length 14400 s (min 14400, max 604800), offset 57600 (max 86400): outside the map, in the row.

### 3d. LLSD notation features, the parser Anax needs, fixtures and licence

**What Halcyon writes to `day_cycle` and `script_overrides`** (`OSDParser.SerializeLLSDNotation` from LibreMetaverse; `SettingsAsset.ToStoredText`, `SettingsAsset.cs:120`): no header line; maps with single-quoted keys; arrays; single-quoted strings; reals as `r<number>`
(may use exponents, e.g. `r-4e-05`, `r-6.666666666666667e-05`, `r-0.000125` in the shipped default); UUIDs as `u<36 chars>`; no whitespace. The shipped default day cycle uses **only** maps, arrays, strings, reals and UUIDs (no ints, booleans, dates, binary).
Other kinds can survive in rows because unknown top-level keys of a frame are kept when they are a boolean, UUID, int, real, short string (<= 256) or short list of numbers (`KeepUnknown`, `SettingsAsset.cs`): integers (`i<n>`) and booleans can therefore appear under unknown keys; dates and binary never persist (binary is refused by the guard, other unknown types dropped). Known numeric keys are always normalised to reals.
Writer details **not verified from source** (LibreMetaverse is a package): escaping of a quote or backslash inside a name (the LLSD spec uses a backslash), and how `NaN`/infinity would print (Halcyon refuses non-finite numbers before storing).

**Guard Anax should mirror** (`src/Halcyon.Framework/LlsdGuard.cs`): reject empty or non-UTF-8; at most 512 KiB (`SettingsAsset.MaxBytes`); scan nesting depth on the raw text before parsing (`[`/`{` outside quotes, at most **16**, `ScanNotation` `:145`, skipping quoted text and sized `s(n)"..."`/`b(n)"..."`);
after parsing at most **152000** nodes (`MaxNodes`, `:30`), strings at most 1024 characters (`MaxStringLength`), refuse binary values. XML documents with a doctype, entity, comment or CDATA are refused; XML is only needed for viewer bodies, **not for the database** (Anax can be notation-only for the columns).
Settings-specific bounds: at most 5 tracks, 56 keys per track, 300 frames, name 63 characters, frame name 128 characters, at most 8 layers per atmosphere config. Anax should additionally refuse non-finite reals, quaternions of near-zero length, arrays of the wrong length for known vectors, and duplicate or unknown frame names in keyframes.
Features a tolerant notation reader should accept even if rarely written: `!` (undef), booleans `true`/`false` (and `1`/`0`, `t`/`f`), `i<int>`, `r<real>`, `u<uuid>`, single- and double-quoted strings with backslash escapes, `s(n)"..."`; it may refuse `b...`, `d"..."`, `l"..."`.

**Fixtures.** Authoritative shapes, all **generated by Halcyon code and not captured from a real viewer or Second Life** (Halcyon's docs say values were chosen there, cloud values were measured in Second Life as facts):
`bin/assets/EnvironmentPresetsAssetSet/halcyon-day.llsd` (a complete day cycle with header), `preset-*.llsd` and `clear-day-sky.llsd` (single skies), `bin/assets/EnvironmentAssetSet/calm-water.llsd` (water).
Test constants: `tests/Halcyon.IntegrationTests/ExtEnvironmentStoreTests.cs` (the row sample `{'name':'Day <emoji>','tracks':[[{'key_keyframe':r0,'key_name':...}]]}` is **not** a valid day cycle and not authoritative; the script-overrides sample is), `tests/Halcyon.Region.Tests/CoreModules/SettingsAssetTests.cs`, `ScriptEnvironmentRulesTests.cs`, `WindlightConverterTests.cs`, `EnvironmentStateTests.cs`.
No viewer-saved or Second Life asset exists in the Halcyon repo. **Licence:** Halcyon is BSD 3-clause (`LICENSE`: Copyright (c) 2015, InWorldz Inc.; source headers "InWorldz Halcyon Developers"); Anax is MIT. A verbatim copy is allowed if the copyright notice, conditions and disclaimer travel with it (Anax already has `third-party/`).
Recommendation: **synthesise small hand-written fixtures** (different numbers, minimal frames) for parser and interpolation tests, and keep at most one verbatim `halcyon-day.llsd` under `third-party/` with Halcyon's notice, for the default-calibration test, which needs the real noon frame.

## 4. Choosing a frame: viewer interpolation semantics (Firestorm 26.5.0)

Files: `indra/newview/llenvironment.cpp` (helpers `104-215`; `LLTrackBlenderLoopingTime` `197-290`; `onAgentPositionHasChanged` `2567-2588`; `calculateSkyTrackForAltitude` `2590-2600`; `DayInstance::animate` `2922-2965`; day-cycle validity `1895-1912`),
`llsettingsbase.cpp` (`interpolateSDMap` `229-322`, `interpolateSDValue` `325-385`), `llsettingssky.cpp` (`blend` `579-690`, sun direction `1338-1352`, `getLightDirection` `1355-1370`, `calculateLightSettings` `1709-1762`), `indra/llmath/llquaternion.cpp:649-695` (slerp).
**Every claim of the first sweep's section 4 was re-verified and holds**, except the corrections listed at the top (configs are blended; `gammaCorrect`; light direction for `ks`). Summary:

- **Time to position:** `position = ((now + day_offset) mod day_length) / day_length`, in [0,1). The viewer blends in single precision and clamps the blend factor to 0.999 when starting a span.
- **Bracketing keyframes** (one track, sorted): `before` = largest position <= p (wrap to the last keyframe if none), `after` = first position > p (wrap to the first). Span = `after - before`, or `1 - (before - after)` when it wraps; a single keyframe gives span 1 and returns that frame. `t = (p - before)` (plus 1 when p < before) divided by span.
- **Blend:** real and integer linear (integer rounded); arrays of numbers component-wise (the longer length wins); **`sun_rotation` and `moon_rotation` by spherical linear interpolation, shortest arc** (negate when the dot product is negative; near-identical, `1 - dot < 1e-5`, falls back to linear), not renormalised at blend time; maps recursively; UUIDs take `before`; bools and strings switch at t > 0.5;
  a key missing on one side is blended against the parameter default, else the present side is kept; `flags` OR, `hash` skipped. `legacy_haze` fields blend with the fallback defaults above; the three atmosphere configs are blended too (irrelevant). Halcyon's `llGetEnvironment` uses a normalised linear rotation blend instead; **Anax follows the viewer (slerp)**.
- **Ground track:** the viewer picks from the agent's **absolute region z** with altitudes `{0, a1, a2, a3}`: z <= a1 track 1, <= a2 track 2, <= a3 track 3, else 4. If the chosen track is empty it uses the next lower non-empty one down to 1 (`selectTrackNumber`). For a top-down map use **track 1**, and note: terrain above `track_alt1` (default 1000 m, rare) would put a viewer on track 2 but Halcyon's default has it empty anyway.
- **Water** is one track (0), same position, same blend, independent of altitude. **Layering** priority edit, local, pushed, **parcel**, **region**, default; sky and water resolve independently; a parcel's environment replaces the region's for points in it, with its own length and offset.
- **Sun direction** = the x axis rotated by `sun_rotation`, normalised; components in region axes (x east, y north, z up); sun is up when z >= 0. Moon likewise. **Lighting body:** sun if up, else moon if up, else straight down (0,0,-1).
- **Sun elevation of a quaternion** (rotating the x axis): `z = 2(xz - wy)`; elevation = asin(z). Verified against Halcyon's own `Rotation(azimuth, altitude)` (default sunrise `[0, -0.045681, 0.173574, 0.983761]` gives 5.16 degrees, the 0.09 radians its code names).
- **CPU light values** (`calculateLightSettings`): `light_atten = (blue_density + 0.25*haze_density) * density_multiplier * max_y`, `transmittance = exp(-(blue_density + haze_density) * density_multiplier * max_y)` per channel, `lighty = 1/|light_dir.z|` (floored), `sunlight_atmos = sunlight_color * exp(-light_atten * lighty) * transmittance`,
  `ambient_cloud = ambient + (1 - ambient) * cloud_shadow * 0.5`, sun scaled by `(1 - cloud_shadow)`. Moon: same chain times `moon_brightness` (0.001 when the moon is down); moon ambient fixed 0.0125 x (0.66, 0.66, 1.2).

### Midday: the format has no noon marker

There is **no noon marker** anywhere: no key, flag or convention in the day-cycle map. Keyframe positions and `sun_rotation` quaternions alone define the sun. Windlight-converted cycles follow the legacy convention (0.5 is noon, `days/Default.xml` of Firestorm: 12PM at 0.5), but a Halcyon-made or user-made EEP cycle follows nothing.

**Halcyon's shipped default** (`halcyon-day.llsd`, ground track): keyframes 0 sunrise (sun elevation 5.16 degrees), 0.25 "Clear Day" (71.62), 0.5 sunset (5.16), 0.75 night (-90). Sun elevation of the viewer-interpolated cycle (slerp of the file's quaternions, computed in double precision; viewer single precision differs by about 1e-4 degrees):

| position | 0 | 0.05 | 0.10 | 0.15 | 0.20 | 0.25 | 0.268 | 0.30 | 0.35 | 0.40 | 0.45 | 0.50 | 0.54 | 0.60 | 0.75 | 0.90 | 0.986 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| elevation (deg) | 5.2 | 18.4 | 31.7 | 45.0 | 58.3 | 71.6 | **73.3** | 68.4 | 51.5 | 33.3 | 17.1 | 5.2 | 0 | -18.5 | -90 | -32.7 | 0 |

- **Highest elevation: 73.35 degrees at position 0.2681** (grid of 1024 steps: 0.26855; of 256: 0.26953; of 64: 0.2656). It is not at the 0.25 keyframe because the quaternion interpolation between noon and sunset first climbs a little.
  The sun is up from 0.986 (wrapping) to 0.540. At 0.268 the blend is 7.2 percent of the way from the noon frame to the sunset frame.
- **0.5 is not noon for the default: it is exactly the sunset keyframe** (sun 5.2 degrees and setting, sunlight (1.40, 0.80, 0.45)). Rule A ("position 0.5") would render every default region at sunset.
- The viewer's own built-in default cycle (`LLSettingsDay::defaults`, `llsettingsdaycycle.cpp:417-460`) is no evidence: it builds 8 frames from `LLSettingsSky::defaults(position)`, which calls its quaternion helper with swapped arguments and caches the first result in a function-local static, so by my reading all 8 frames are the same sky.
  The real Linden default asset is still not available locally; its noon position is unverified.

## 5. `ExtEnvironment` capability shapes (Firestorm 26.5.0)

Files: `indra/newview/llenvironment.cpp` (keys `70-100`, `EnvironmentInfo::extract` `2366-2445`, request/update/reset coroutines, `extractLegacy` `2448-2477`), `llviewerparcelmgr.cpp:1761-1762` (`ParcelEnvironmentBlock`), `llmessage/llregionflags.h:58`, `newview/roles_constants.h:105`.
Unchanged from the first sweep. **GET** `{cap}` (region) or `{cap}?parcelid={local id}` returns `{ environment: {...} }`; PUT and DELETE take the same query and optional `trackno` and answer `{ success, message?, environment? }`.
Fields: `is_default` (absent means true), `parcel_id` (-1 for the region), `region_id`, `env_version`, `day_length`, `day_offset` (only read with a `day_cycle`), `day_cycle`, `day_hash`, `day_asset`, `day_names`, `track_altitudes` (3 reals; the viewer stores `{0, a, b, c}`), `flags`.
**Firestorm's OpenSim build:** a region answer without `day_cycle` is taken as "no environment of its own" for a parcel and, for a region, the viewer keeps its built-in default only in Second Life and **does nothing in OpenSim** (`llenvironment.cpp:1895-1906`), which is why Halcyon always sends a region's day cycle inline.
With no `ExtEnvironment` capability the OpenSim build asks the legacy `EnvironmentSettings` capability and offers legacy Windlight presets from its own `app_settings/windlight/{skies,water,days}`; `extractLegacy` accepts the legacy array (header map, keyframe list, skies map, water map). Halcyon no longer offers the legacy capability.
Permission model (unchanged; Halcyon documents it): region edit by estate manager or god; parcel edit needs the group power 46 or ownership **and** the region flag bit 9; a god can always edit.

## 6. Haze to aerial perspective and water fog (inputs only; Firestorm 26.5.0)

Files: `indra/newview/app_settings/shaders/class1/windlight/atmosphericsFuncs.glsl` (`calcAtmosphericVars` `46-124`), `class1/windlight/atmosphericsF.glsl:25-45` (`atmosFragLighting`), `class1/environment/waterFogF.glsl:25-80`, `indra/newview/llsettingsvo.cpp:916,1123-1131` (water fog uniforms).

**Haze.** Unchanged in substance. Per channel: the view vector's vertical component is clamped so the point is within `max_y` of the camera; `tau = (blue_density + haze_density) * density_multiplier * distance_multiplier * d`, `atten = exp(-tau)` (`combined_haze` floored at 1e-6);
weights `blue_density / (blue + haze)` and `haze_density / (blue + haze)`; additive = `(blue_horizon * blue_weight * (cs + ambient_c) + haze_horizon * haze_weight * (cs * glow_term + ambient_c)) * (1 - atten)` with `cs = sunlight * (1 - cloud_shadow)` and `ambient_c = ambient + (1 - ambient) * cloud_shadow * 0.5`,
additive clamped at 10. `glow_term` = `((1 - angle_term) * glow.x)^(glow.z)` plus 0.25, times a sun/moon glow factor; it depends on the view-to-sun angle and the first and third `glow` components.
**What changed:** the final blend is `surface * atten.r + srgb_to_linear(additive * 2) * sky_hdr_scale` in a linear pipeline with a tonemapper; the earlier note's "additive * 2" is still there but absolute colours now depend on the viewer's HDR settings, so the map can only be **calibrated against the default**, which the brief already requires.
For a nominal camera `H` = 256 m above the point, `tau` stays about 0.02 to 0.03 for default values (Halcyon's default has `density_multiplier` 0.0002, doubling that: still about 0.05), so only dense fog moves the picture.

**Water seen from above** (camera above water, straight down view, `es` = 1, eye depth term 0): thickness `l` = water depth along the ray (at least 0.1), `kd` = `water_fog_density` (`underwater_fog_mod` only for a camera below water),
`ks = 1 / max(light_east, 0.3)` where `light_east` is the lighting body's region **east (x)** component (sun, else moon, else down; the region z is clamped to at least -0.1 first, then the viewer's `toLightNorm` permutes axes to (y, z, x) and the shader input reads index 2: `llenvironment.cpp:1667-1671`, `llsettingsvo.cpp:1123`), `F` = 0.98 constant.
In-scatter weight `L = min( kd/(kd + ks) * (1 - F^((kd + ks) * l)), 1 )` raised to **1/1.7** (new in Firestorm; typhoon 6.4.4 uses the weight unraised); surface transmittance `D = 0.98^(l * kd)`; result `surface * D + srgb_to_linear(water_fog_color) * L`.
Typhoon form: colour used as is, no exponent. Treat the exact form as a reading of the shader, not a verified reproduction; whether Anax follows the old or new form is an owner calibration choice (the new form is Firestorm's, the viewer Halcyon targets). Never run in this sweep.

## 7. Lights and other `ExtraParams`

`ExtraParams` wire layout, re-verified in Firestorm 26.5.0 (`llviewerobject.cpp:1625-1650`, `llprimitive.cpp:1706-1772`): `u8 count`, then per parameter `u16 type` (little endian), `s32 size` (little endian; the viewer reads it as a signed int and rejects negative), then `size` bytes.
Known types: `0x10` flexible (16), **`0x20` light (16)**, `0x30` sculpt (17), `0x40` light image (28), `0x50` reserved server-side, `0x60` mesh, `0x70` extended mesh (4), **new `0x80` render material (size > 1), `0x90` reflection probe (9)**. Unknown or wrong-size entries are skipped, so a reader must frame by the length field (Anax's `ExtraParams.TryRead` already does).

**Light (`0x20`), 16 bytes, confirmed unchanged:** offset 0 to 2 red, green, blue as `u8` /255; offset 3 intensity as `u8` /255 (the colour's alpha); offset 4 radius `f32` (clamped 0..20, constructor default 10); offset 8 cutoff `f32` (0..180, default 0); offset 12 falloff `f32` (0..2, default 0.75).
The viewer reads the colour bytes as **linear** values (it offers an sRGB conversion only in its editor). UI-default constants in `llprimitive.cpp:82-90` (radius 5, falloff 1) are editor defaults, not the wire defaults.
Anax's reader keeps only kind `0x30`; a light needs a new read of `0x20` (`Source/Anaximander/Geometry/ExtraParams.cs`). `prims.ExtraParams` is a `longblob` already delivered as `Prim.ExtraParams`.

**Texture entry (fullbright, glow), confirmed:** field order per face group is image id (16), colour (4), scale s (4), scale t (4), offset s (2), offset t (2), rotation (2), **bump (1)**, **media/texgen (1)**, **glow (1)**, then optional material id groups of 16 bytes (`llprimitive.cpp:1270-1295`, `1428-1450`; glow is the last required field).
**Fullbright is bit 5 (0x20) of the bump byte** (`(bump >> 5) & 1`, `lltextureentry.h:52-57`; the bump value itself is the low 5 bits, shininess bits 6 to 7). **Glow is the `u8` of the glow field divided by 255.** Anax's `HasValidTextureEntry` field widths (16, 4, 4, 4, 2, 2, 2, 1, 1, then glow, then up to two optional 16-byte groups) match.

## Contract recommendations (for the frame contract of stages R to E3; not upstream-verified)

A resolved frame is one value per region or parcel, after picking track and time. Types: `float` = single precision, colour = linear RGB in the viewer's ranges.

```text
EnvironmentFrame (immutable, serialisable for the cache)
  schema_version        int      cache boundary
  source_hash           bytes    hash of the inputs below (input hash for Brief 01 region files)
  is_default            bool     NULL day_cycle and no overrides => calibration baseline, render as today
  sun_direction         float3   unit vector, region frame (x east, y north, z up), from slerped sun_rotation
  moon_direction        float3   unit vector, same frame
  sun_up                bool     sun_direction.z >= 0
  light_direction       float3   sun if up, else moon if up, else (0,0,-1)
  sunlight_color, moon_brightness, ambient, gamma, cloud_shadow
  blue_density, blue_horizon, haze_density, haze_horizon, density_multiplier, distance_multiplier, max_y
  water_fog_color, water_fog_density
  day_position          float    the midday position used (diagnostic)
  sky_track             int      1
  overrides_applied     bool     script_overrides contributed (diagnostic)
```

`day_length`, `day_offset`, `track_alt*`, `flags`, `day_name`, `day_asset_id`, `env_version` do **not** belong in the frame (irrelevant to a midday render). Keep `day_length` and `day_offset` in the parsed environment record only if stage F is built.

**Inputs and the input hash (Brief 01 region files).** Region: `day_cycle` text, `script_overrides` text, `allow_parcel_override` (none of `track_alt*` matter while track 1 is always used, so omit them). Each parcel row with a valid non-NULL `day_cycle`: `parcel_id`, `day_cycle`, `script_overrides`, plus its `land.Bitmap`.
Hash **content**, not `env_version` or `updated`, which change without affecting the render and can go backwards on a restored backup. Add `day_length`/`day_offset` to the hash only when F exists.

**Reads (R).** Read-only SQL on `region_environment` (one row by `region_id`) and `parcel_environment` (`WHERE region_id = ?`); absence of the tables (no `schema_version` `('rdb', 2)`) or of the row means "default environment" with one warning for a missing table. Never fall back to the legacy `regionenvironment` table.
Parse `day_cycle` and `script_overrides` as notation only, with the guard of section 3d. Invalid, oversized or unparsable text gives the default frame with a warning and never fails a tile. Do not fetch assets: the cycle is inline. Parse tracks 0 and 1 only (keep the others only if 3D later needs them).

**Midday rule (backed by section 4): choose the position on track 1 where the interpolated sun is highest.** Recipe: apply the overrides (if any) to track 1 and track 0 frames; sample the viewer interpolation at positions `i/1024` for i in 0..1023 **plus every track 1 keyframe position**; take the highest `sun_direction.z`;
ties (equal to within 1e-6 in `sun_direction.z`) go to the sample **closest to 0.5**, then the lowest. Then blend track 1 and track 0 at that single position. If the maximum elevation is below 0 (sun never up) or the sun is fixed (spread of elevations under 0.5 degrees), use position 0.5 (the Windlight convention and the neutral choice).
For the shipped default this yields about 0.2686 (73.3 degrees, mostly the Clear Day frame with 7 percent of the sunset frame). Rule A (0.5) is rejected: for the default it is sunset. Pure keyframe pick ("the keyframe with the highest sun", 0.25 here) is simpler and exactly reproducible but loses a cycle whose highest sun falls between keyframes; either is defensible, the ADR must state which.
The calibration baseline must be computed by the same rule from the shipped default, so default regions render as today by construction. **Provisional:** until an owner decision, treat the rule and the embedded default as proposals.

**`EnvironmentFrame.Default` / baseline:** the resolved midday frame of Halcyon's shipped default cycle (values above), embedded in Anax with a test fixture; the calibration compares explicit cycles by value against it, so a region that explicitly stores the default content renders as default too. Mark it Halcyon-version dependent and keep the asset id `44928d3b-c6de-5c5f-8d76-7c349e8cf782` next to it.
The provisional "viewer fallbacks" constant proposed earlier is no longer needed.

**Script overrides:** apply (section 1). **Parcel overrides (E5):** per section 1's rule; a parcel with an invalid cycle falls back to the region's frame; seams are hard.
**Failure:** missing, unparsable or invalid data gives the default frame with a warning, never fails a tile. **Parser limits:** section 3d plus: reject non-finite numbers and zero-length quaternions; keyframes must name existing frames of the right kind; positions clamped to 0..1; ties of equal positions keep the later keyframe (the viewer's map semantics).

**Stage inputs.** E1: `water_fog_color`, `water_fog_density`, the lighting body's region east (x) component (for `ks`; see section 5), water depth from `regionsettings.water_height` and terrain (the one still-legacy read; EEP carries no water level). E2: `light_direction`, `sunlight_color`, `ambient`, `sun_up`, `moon_brightness`, attenuation terms, `gamma` optional. E3: the haze fields and the E2 values; nominal camera height a config constant (default `min(256, max_y)`).

## Blocked / unknown

1. **Notification hook:** Halcyon still has no sender for `updateregion`/`maprules`; the funnel is `EnvironmentState.Store` (section 1). Brief 04 stage N stays Anax-side only until the map-service brief designs Halcyon's side.
2. **The Linden default day cycle** is not in any local source, so where noon sits in a real Second Life default is unverified; legacy-converted regions follow Windlight's 0.5. The midday rule above does not need it.
3. **No real viewer-authored settings sample** exists locally (every fixture is Halcyon-generated). Parser behaviour against a real Firestorm- or Second Life-saved day cycle (extra keys like `flags`, integers for keyframes, `key_id`) is unverified; Halcyon strips such data before storing, so database rows are cleaner than assets.
4. **LLSD notation writer details** (quote and backslash escaping in names, non-finite numbers) were not verifiable from source (package). Treat the reader as tolerant of both quote styles and escapes.
5. **Water formula choice:** old (typhoon) versus new (Firestorm 26.5.0) in-scatter weight, and whether to model the viewer's linear pipeline; owner decision for E1 calibration. Legacy-converted regions may carry `water_fog_density` near 16, which Halcyon's docs list as undecided.
6. **Sky gamma and tonemapping** in Firestorm 26.5.0 are not modelled; `gamma` and the 2x additive are best treated as calibrated against the default.
7. **Parcel permission and override edge cases** (resident-owned land, estate-manager rights) are Halcyon's rules; they do not affect reading.
8. **Light bytes sRGB versus linear** for the map's own drawing: the viewer reads them as linear; a map should treat them as direct display colour. Unchanged.
9. **LibreMetaverse source** is not local; light layout verified against Firestorm 26.5.0 and Halcyon's `PrimitiveBaseShape.cs`.
10. **Not inspected:** Kokua, Cool VL, Second Life's current viewer; later Linden releases (PBR sky additions) may differ in details irrelevant here.
