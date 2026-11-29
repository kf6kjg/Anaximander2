# Brief 04 R+E1: fresh review 01 findings

- Reviewer: fresh-context adversarial review, 2026-11-28. Nothing in the implementation, tests or docs was edited.
- Candidate: branch `brief/04-region-environment`, HEAD `2324f1b` plus the working tree (`git status` as listed in the brief).
- Evidence read: AGENTS.md, ADR 0033, 0032, 0011 (and 0006/0024/0025 headers), `brief-04.md`, `brief-04-eep-evidence.md`; Halcyon `d881bc44`
  (`SettingsAsset.cs`, `ScriptEnvironment.cs`, `EnvironmentState.cs`, `MySQLRegionData.cs`, `LlsdGuard.cs`, `halcyon-day.llsd`, rdb 0002/0003);
  Firestorm `e5a7184a` (`llenvironment.cpp`, `llsettingsvo.cpp`, `llsettingssky.cpp`, `llsettingswater.cpp`, `llsettingsbase.cpp`,
  `llsettingsdaycycle.cpp`, `llquaternion.cpp`, `class1/environment/waterFogF.glsl`). Read only.

## Commands run (all outputs disposable, under the session scratchpad)

1. `dotnet test Source/UnitTests/IntegrationTests.csproj -p:ArtifactsPath=<scratchpad>/art-review -p:HalcyonLibraryRoot=$PWD/artifacts/vendor/halcyon/captured-02 -p:HalcyonSnapshotId=14ace1aa...a9 --filter "FullyQualifiedName~Eep|FullyQualifiedName~Environment"`:
   152 passed, 0 failed, 0 skipped (includes the two MySQL `EnvironmentRead*` tests, which ran against a container).
2. Golden provenance: `git archive HEAD` into the scratchpad, copied the candidate's `EnvironmentScene.cs` plus a throwaway probe test into
   that export, built it with its own ArtifactsPath and printed the hashes. HEAD renders
   `BA0FC6CE...A60A` (plain) and `0CDE5866...D808` (overlay): **identical to the candidate's `GoldenPlain`/`GoldenOverlay`**.
3. Scratch console probe (copies of `Source/Anaximander/Environment/*.cs` except `WaterFog.cs`, plus LibreMetaverse.StructuredData 3.3.0, the
   version Halcyon pins): round-tripped strings/numbers written by `OSDParser.SerializeLLSDNotation` (Halcyon's writer) through
   `LlsdNotation.Parse`; parsed Halcyon's shipped `halcyon-day.llsd` and compared it with the embedded default; ran about 60 hostile inputs.

## Findings

### F1 (medium) Submerged prims in a custom-environment region lose the WaterOverlay

- Where: `Source/Anaximander/Renderers/SurfaceRasterizer.cs:211` (with `:200`, `:203`); `OBBRenderer.cs` custom-water branch.
- Requirement: 1/8 (E1 pixels; "WaterOverlay is composited over the fogged water as before", ADR 0033 E1 paragraph, `docs/rendering.md`).
- Evidence: in the custom path the terrain pixel is `OverlayWater(Shade(bed))`, but a submerged opaque prim pixel is `WaterFog.Shade(prim)` with no
  overlay at all. Before the change (and still on the default path) a submerged prim was fogged *toward the painted background*, which already
  contains the overlay, so the overlay showed over prims too. With an overlay configured, a sunken prim in an opted-in, non-default region now
  punches a clean hole through the water texture. Translucent layers over a bare bed start from `background` (overlay included) and then cover
  it with an un-overlaid fogged fragment, so the overlay is partly hidden there as well. No test combines an overlay with a submerged prim
  (`WaterOverlayIsCompositedOverCustomWater` has no prims; `SubmergedPrimsAreFoggedByTheFrameNotThePalette` has no overlay).
- Suggested fix/check: composite the overlay after fogging submerged fragments (the rasterizer knows `x, y`, the overlay lives in the renderer), or
  record explicitly in ADR 0033 that the overlay is terrain-only in custom regions. Add a golden with overlay + submerged opaque and translucent prims.

### F2 (medium) Evidence doc contradicts the ADR and code on the `ks` axis

- Where: `docs/execution/brief-04-eep-evidence.md:29`, `:254`, `:310` versus ADR 0033 lines 97-99, `WaterFog.cs:16-20,28`.
- Requirement: 3/4/8 (docs consistency; a wrong axis is a correctness bug).
- Evidence: I verified the code's claim. Firestorm `llenvironment.cpp:1667-1671` `toLightNorm(vec)` returns `(vec[1], vec[2], vec[0], 0)`;
  `getClampedLightNorm` (`:1724-1732`) clamps region z at -0.1 and then calls `toLightNorm`; `llsettingsvo.cpp:1112,1123` computes
  `waterFogKS = 1 / max(light_direction.mV[2], 0.3)`. `mV[2]` is region x (east). No other `WATER_FOGKS` writer exists in `indra/newview` or
  `llrender`. So the code (`LightDirection.X`) is right. But the evidence doc, which is part of this candidate and cited by the ADR as its evidence,
  still says three times that `ks` uses the light's **z** ("`ks = 1/max(z, 0.3)`", "`light_z` is the lighting body's z", "the lighting body's z
  (for `ks`)"), while its own item 9 states the (y, z, x) permutation. A later worker reading the evidence could "fix" the code back to z.
- Suggested fix: correct those three lines to the east component, cite `llenvironment.cpp:1667-1671` and `llsettingsvo.cpp:1123`, and note that it is
  followed as the viewer computes it even though it is physically odd.

### F3 (medium) Reading `day_cycle` without `script_overrides` draws an environment current Halcyon does not show

- Where: `Source/DataReader/Entities/EnvironmentRow.cs:54-56`; ADR 0033 lines 35-36.
- Requirement: 5 (evaluate the missing-column choice).
- Evidence: Halcyon `d881bc44` `MySQLRegionData.cs:1239,1286` selects `script_overrides` unconditionally; on any exception
  `EnvironmentState.Load` (`EnvironmentState.cs:80-102`) logs "run `hc-database --upgrade --type rdb`" and keeps an empty state, so the region
  answers with `DefaultDay`. A database at rdb 2 without rdb 3 therefore shows visitors the **default** environment under the Halcyon this brief
  targets; the code comment "the day cycle is still authoritative" is contradicted by the source. Anax would render that region's custom water,
  which no visitor sees (the evidence doc's own principle for applying overrides). Also no warning is logged for the missing column
  (`HasScriptOverridesColumn` is never read outside `EnvironmentRow`), although the brief's requirement 5 asks for one warning.
- Suggested fix: treat a missing `script_overrides` column like the missing table (default frame, one warning per region and process), or keep the
  current choice but correct the comment/ADR reasoning and add the warning. Either way record which Halcyon builds could have written such a row.

### F4 (low) Reader diverges from Halcyon's own re-check for hand-edited rows

- Where: `EnvironmentSettings.cs:101` (integer `key_keyframe` dropped), `:150` (integer scalar refuses the cycle), `:147`/`:151` (`!` undefined in an
  optional key refuses the cycle), `:218-247` and comment `:203-204` (unknown override keys ignored), `:33` (override haze clamps at viewer ranges).
- Requirement: 2/3 (fallback semantics), 8 (ADR line 53 "non-real scalars ... refuse the whole cycle, as Halcyon's check does").
- Evidence: Halcyon re-checks every stored cycle on load and serves the normalised result (`EnvironmentState.Wrap`, `:109-127`, via
  `SettingsAsset.Check`): its `Number` (`SettingsAsset.cs:134-142`) accepts integers and stores reals, `Real`/`Uuid` treat `OSDType.Unknown` as
  missing, and haze is clamped to 0..4 / 0..1. Its overrides reader `ScriptEnvironmentRules.TryLoad` (`ScriptEnvironment.cs:391-458`, `Allowed`)
  **refuses the whole document for any key a change cannot write**. Probe results: `'gamma':i1` -> Anax default cycle with warning (Halcyon shows the
  cycle); integer `key_keyframe` -> keyframe dropped, ground track empty, default (Halcyon keeps it); `'moon_brightness':!` -> default (Halcyon and
  viewer: field default); `{'water':{'water_fog_density':r9,'bogus':r1}}` -> Anax applies density 9 (Halcyon shows no overrides);
  `legacy_haze.haze_horizon` override 3 -> Anax 3, Halcyon 1. Halcyon-written rows never contain these, so only hand edits are affected, and none
  of them can fail a tile. The ADR sentence and the `ScriptOverrides` doc comment overstate the agreement with Halcyon.
- Suggested fix: either mirror Halcyon's re-check (accept integers, treat `!` as missing, refuse unknown override keys, Halcyon haze clamps) or
  narrow the ADR/comment wording to "Halcyon-written rows"; add one test per case.

### F5 (low) `brief-04.md` execution record is internally stale

- Where: `docs/execution/brief-04.md:32`, `:36`, `:45`.
- Requirement: 8.
- Evidence: line 45 still lists the midday definition and the provisional go-ahead "since Halcyon has no EEP" as open owner decisions directly under
  the line that records them as decided; the R-prov row says "no longer provisional" and "provisional" in the same row; the E5 row says the schema
  has landed and "No upstream schema".
- Suggested fix: strike decisions (1) and (3), keep (2) open, fix the two rows.

### F6 (low) Embedded Halcyon default carries attribution but no BSD-3 notice

- Where: `Source/Anaximander/Environment/HalcyonDefaultEnvironment.cs:3-15`; `third-party/` (only `PrimMesher`).
- Requirement: 7.
- Evidence: the provenance is honest and exact. Probe: every value matches `halcyon-day.llsd` at `d881bc44`; `IsDefault` is true for the parsed file;
  quaternions differ only in the last bit (double normalisation, see N2). Halcyon's docs call these values "Halcyon's own choices" (25+ numbers).
  The comment names the copyright holder but the BSD-3 conditions/disclaimer are not carried anywhere, and the evidence doc (section 3d) itself
  recommended a `third-party/` notice if Halcyon data is used.
- Suggested fix: owner call; the conservative option is a `third-party/halcyon/LICENSE` with Halcyon's notice, referenced from the class comment.
  The synthesized fixtures and the DDL fixture are not copies (checked against rdb 0002/0003 and the shipped assets); fixtures README's CC0
  declaration inside an MIT repository is an owner decision, not a problem.

### F7 (low) New schema fixture not recorded in database provenance

- Where: `tests/fixtures/database/region-environment.sql`; `tests/fixtures/database/provenance.json` (unchanged, head `4a29767e`).
- Requirement: 5/7 (ADR 0011 "exact schema/writer provenance").
- Evidence: the DDL comment cites Halcyon `d881bc44`, but `provenance.json` has no entry for rdb 0002/0003 or their hashes.
- Suggested fix: add the two upgrade files and `MySQLRegionData.cs` at `d881bc44` with hashes.

### F8 (low) Unusable stored text warns on every render

- Where: `OBBRenderer.cs:146`, `EnvironmentResolver.cs:19-28,44-56`.
- Requirement: 2 (fallback "with a warning").
- Evidence: the missing-table warning is deduplicated per region, but an invalid or oversized cycle/override warns on every render of that region,
  forever, while the missing column is silent (F3). Not a correctness problem; log volume grows with update frequency.
- Suggested fix: dedupe by (region, source hash), which is already computed.

### Nits

- N1 `EnvironmentFrame.cs:21,78-85`, `HalcyonDefaultEnvironment.cs:36-39`: the shared `Default` frame exposes its `SourceHash` array by reference
  (`With` does not clone) and the static default cycle is backed by mutable arrays typed as `IReadOnlyList`. No current writer; defensive copies or
  `ImmutableArray` would make "no static mutable state" true by construction.
- N2 `EnvironmentSettings.cs:131-132,161-165` and `:29-35`: rotations are normalised twice (`Rotation` then `Create`), which is why the parsed shipped
  default differs from the embedded one in the last bit. Harmless under the 1e-6 tolerance.
- N3 `EnvironmentFrameCodec` and `EnvironmentInputs.Hash` have no production consumer (the ADR decides not to cache); the hash is a SHA-256 of up
  to 1 MiB per render used only as a diagnostic. Fine to keep for E2+, but say so.
- N4 Viewer blend quirk not modelled: Firestorm `llsettingssky.cpp:586-606` fades `cloud_shadow` to/from 0 when one side has no cloud texture.
  Irrelevant to E1 pixels, but it is part of the frame and of `HasSameValues`, so E2 should decide.
- N5 `DayCycleBlender.cs:51`: "never above the horizon" is `best < 0`, so a sun peaking exactly at 0 counts as up; consistent with the viewer's
  `>= 0`, only the ADR wording differs.

## Verified OK

- **Default pixels (req. 1).** Enabled=false returns null before any read (`OBBRenderer.cs:135`); a null or `IsDefault` frame selects the unchanged
  palette and the unchanged rasterizer branch. The `TerrainHsv` extraction keeps HSV receiver mutation through `ref` (land path) and uses copies only
  in the new branch; `hmod`, `low`, `high` keep their double types; `OverlayWater` is the same integer arithmetic. Goldens independently reproduced
  from HEAD (command 2).
- **`ks` axis claim (req. 3/4).** Correct as implemented (F2 is about the doc only). Light selection (sun if z >= 0, else moon, else (0,0,-1)) matches
  `llsettingssky.cpp:1326-1370`; the all-down case gives ks = 1/0.3 in both.
- **Water fog (req. 4).** `waterFogF.glsl` `getWaterFogViewNoClip` with eye above water (e0 = 0) and es = 1 reduces exactly to the implemented
  `L = min(kd/(kd+ks)(1-0.98^((kd+ks)l)),1)^(1/1.7)`, `D = 0.98^(l kd)`, `surface D + srgb_to_linear(fog) L`; density 0.001..100 and fog colour 0..1
  match `llsettingswater.cpp:324-329`; `WATER_FOG_LIGHT_CLAMP` 0.3 (`llsettingsvo.cpp:916`); the underwater fog mod applies only below water.
- **Sun direction and slerp.** `RotatedXAxis` equals Firestorm's `LLVector3 * LLQuaternion` for the x axis (`llquaternion.cpp:571-583`); `Slerp`
  matches `llquaternion.cpp:649-690` (flip on negative dot, 1e-5 linear fallback, not renormalised); only sun/moon rotations are slerped
  (`getSlerpKeys`). Bracketing and span/offset match `llsettingsdaycycle.cpp` `get_wrapping_*` and `LLTrackBlenderLoopingManual::setPosition`.
  Default resolves to 69/256 (probe: 0.26953125, sun z 0.958, 73.3 degrees).
- **Viewer clamps.** Sky ranges (gamma 0..20, max_y 0..10000, cloud_shadow 0..1, sunlight 0..3, moon_brightness 0..1) match
  `llsettingssky.cpp:757-789`; `verifyFloatRange`/`verifyVectorMinMax` clamp rather than refuse, as the code does. Halcyon refuses quaternions
  shorter than 1e-6 (`SettingsAsset.cs:216-229`), matching `MinLengthSquared` 1e-12.
- **Parser bounds (req. 2).** Probe: depth 16 accepted / 17 refused (also a 512 KiB run of `[` refused at offset 17); 512 KiB by chars and by UTF-8
  bytes; lone surrogate refused; string 1024/1025 chars, 1024 `\x41` escapes; sized strings by UTF-8 bytes including split characters, huge and
  overflowing lengths; numbers capped at 65 characters (no BigInteger/decimal path), `1e999999` refused, `1e-999999` -> 0, `rNaN`/`rInfinity`/hex
  refused; int32 overflow refused; duplicate keys refused; 8192/8193 map and array entries; >152,000 values refused in about 14 ms; truncations;
  trailing content; header; binary/date/URI refused. Only `LlsdFormatException` or `OperationCanceledException` escaped; a pre-cancelled token
  propagates as OCE from `Parse` and from `Resolve` with no warning emitted. A worst-case 300-frame, 5x56-keyframe cycle resolves in 6 ms.
- **Writer compatibility.** Everything LibreMetaverse 3.3.0 writes for finite data round-trips: raw UTF-8/emoji, `\'` and `\\` escapes, raw control
  characters, `t`/`f`, `i`, `u`, `!`, `r1e+300`, `r-0`, `r-6.666666666666667e-05`, quoted keys with escapes or emoji.
- **Fallback never fails a tile.** Every non-OCE, non-OOM exception from parse/validation is caught in `TryRead`; nothing after it can throw for
  validated input; override failures fall back to the cycle alone.
- **DataReader (req. 5).** Parameterised SQL with only constant fragments concatenated; connection, command and reader are `await using`;
  `CommandTimeout` plus a linked deadline; 1146 -> `NoTable` without revoking authority; the 1054 retry runs at most once on the same connection
  and a second 1054 becomes a `DatabaseException` (no loop; covered by the rename test); other failures and cancellation invoke `ReadFailed`
  (`Region.cs:81-86`), as terrain and prims do; oversized text is measured with `OCTET_LENGTH` and never selected.
- **Wiring (req. 6).** Each `UpdateRegionTileAsync` -> `RenderTileFromAsync` reads the row after terrain and prims; nothing caches frames; the only
  added instance state is a `ConcurrentDictionary` of warned region ids; `WaterFog` works on `SKColor` values only (no new Skia objects to dispose).
- **Invariants (req. 8).** No new package or simulator reference; notification ownership, output lease, processed-store and PNG cache boundaries,
  terrain doubles and TE bytes untouched; ADR index row added. ADR 0024 is not back-linked, but refinements (e.g. 0030 -> 0025) are not
  back-linked elsewhere either.
- **Fixtures (req. 7).** `tests/fixtures/brief04/*.llsd` use invented names and numbers and minimal frames; the DDL is a restatement of column
  facts, not a copy of rdb 0002/0003 (no comments, quoting or per-column charset clauses copied).

## Not verified

- Behaviour against a live Halcyon region database, a viewer-saved or Second Life cycle, or a visual comparison with Firestorm.
- Whether a MySQL deadline expiry during the environment read surfaces as OCE or `MySqlException` (it follows the terrain/prim pattern; not
  exercised).
- Parallel renders of many regions under load (code-read only), and full end-to-end notification -> render -> write with Enabled=true.
- The whole container-free suite (`mise run test`) and `mise run test:integration`; only the Eep/Environment filter was run.
- LibreMetaverse escaping of characters other than those probed, and how other Halcyon writers (archive load, legacy conversion) format text.
- Tiles other than 256 px (the goldens are 256 px; larger tiles take the same code by reading).
- `scripts/render-review.py` became modified during this review (20:23, adds `environment-*.png` to the figure globs); it was not in the starting
  `git status`, was not changed by this review, and is not covered above.
