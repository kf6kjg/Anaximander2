# Brief 04 execution

- Owner instruction (2026-11-18): merge `brief/01-shape-approximation` into `master` (done, fast-forward to `926edee`), start a new branch, orchestrate agents to implement Brief 04. The environment-driven rendering is an **opt-in configuration setting**; default behavior is unchanged.
- Branch: `brief/04-region-environment`, based on `master` at `926edee`. Starting HEAD: `926edee5f4f7241b7cab11f792a31aaf12aec2bb`.
- Pre-existing dirty files: untracked `.vscode/` only. Protected: `.vscode/`, configuration, assets, maps, caches, legacy `bin/`. Halcyon, viewers and `../halcyon-modernization` are read-only evidence. No commits unless the owner authorizes them.
- Models: coordinator Sonnet 5.5; Coding workers Sonnet; Deep work (untrusted parser, interpolation) Opus; reviewers fresh context.
- External instruction SHA-256: README `717774b2…8207d`; EXECUTION `28a78248…c91d3`; Brief 04 `c52780e8…59dd62`.

## Startup findings (verified in source, 2026-11-18)

- **Halcyon EEP is not implemented.** `../halcyon/database/upgrades/rdb/` holds only `0001-utf8mb4-resident-text.sql`; no EEP tables, no `ExtEnvironment` in source (only `docs/viewer-support.md` mentions it). Handoff 16 exists as a plan, schema undesigned. Stage R's reads and E5's parcel schema have no upstream contract to read. Do not invent tables.
- **`ExtraParams` reads only sculpt params (0x30).** `Source/Anaximander/Geometry/ExtraParams.cs` skips every other kind, so prim lights (0x20) are not available. E2's prim-light brightening is blocked on this missing Brief 01 read; fullbright/glow are read from the texture entry in `OBBRenderer.cs` (glow is the last required TE field).
- `ChangeCategory` today: `RegionStart`, `RegionStop`, `TerrainElevation`, `TerrainTexture`, `Prim` (`Source/RestApi/DataModels/ChangeInfo.cs`).
- Renderer water/beach colors come from `[MapTileInfo]` `OceanColor*`/`BeachColor*` and optional `WaterOverlay` (`OBBRenderer.cs` ~42-104, 198-240). The void ocean tile also uses the `Ocean*` config.
- The rasterizer has per-pixel depth (`SurfaceRasterizer.cs`); whether it satisfies E4's "height buffer" is to be verified.

## Owner-intent interpretation (to be confirmed by the owner)

The owner reads the brief as: an opt-in setting makes the environment replace the config's rendering tuning (ocean/beach colors) with EEP-inspired rendering. The brief itself says: (a) a region on the default environment renders **exactly as today**, (b) the void ocean tile keeps the config colors, (c) seams are hard. Chosen reconciliation, which satisfies both readings:

- New `[Environment] Enabled = false`. Off: byte-identical to today.
- On: a region's resolved environment frame **replaces** the config water/beach colors for that region (water fog color/density drive the in-region water), and adds light/atmosphere grading. The default frame is calibrated so the config colors remain the baseline; the void ocean tile keeps config colors.

## Task graph

| Task/stage | Dependencies | Status | Worker and owned paths | Acceptance/evidence |
| --- | --- | --- | --- | --- |
| Config opt-in `[Environment] Enabled` | none | verified (compiled and passed in worker N's 744/744 container-free run; no INI change needed) | coordinator: `Source/Configuration/**`, sample ini/toml, converter, `docs/configuration-reference.md` | Typed setting, validation, TOML/INI sample, converter, docs, config tests |
| N: `Environment` notification | none | verified (container-free; ADR 0032; no Halcyon notifier exercised) | worker N (Sonnet, medium): `Source/RestApi/**`, notification handling in `Program.cs`, `docs/http-api.md`, ADR 0006 follow-up record, `Source/UnitTests/RestAPI/**` | Accepted via API, `/maprules`; auth, invalid-name, filtering, serialized-update tests; ADR/index |
| Upstream evidence sweep | none | verified (read-only; see `brief-04-eep-evidence.md`; viewer evidence from one viewer, 6.4.4, no git revision) | researcher (Sonnet, read-only): writes only `docs/execution/brief-04-eep-evidence.md` | Viewer-source EEP sky/water/day-cycle field names, keyframe interpolation, `ExtEnvironment` shapes, parcel bitmap layout, Halcyon state; paths/revisions |
| R+E1 (reads, parser, midday frame, water) | landed EEP schema (Halcyon `d881bc44`, rdb 0002/0003); Brief 01 store | verified for E1 scope (container-free 879/879 after review fixes; Debug+Release builds clean; focused Eep/Environment incl. MySQL reads 157/157; fresh review 01 findings F1/F3/F4/F7/F8/N1 fixed, F2/F5 docs fixed; no second fresh review of the fixes, no `test:integration`, no live-Halcyon row, no viewer comparison) | worker R+E1 (Opus, high): `Source/Anaximander/**`, `Source/DataReader/**`, `Source/UnitTests/**`, ADR 0033, rendering/config docs | Default byte equivalence, custom-water goldens, parser failure paths, schema-grounded read fixtures; fresh review to follow |
| E1 water | R | folded into R+E1 (above) | — | — |
| E2 light/night/prim lights, E3 haze (pure function + wiring behind flag) | R+E1 reviewed and fixed | verified for scope, uncommitted (ADR 0034; container-free 928/928; Debug+Release clean; focused 249/249; goldens unchanged; review images inspected by coordinator; no fresh reviewer per plan; not run: integration, viewer comparison, live Halcyon) | worker E (Sonnet, high) | Default byte equivalence, golden renders, night/fullbright/glow, dense-fog fixtures, `render-review.py` |
| E2 prim lights | `ExtraParams` light (0x20) read | folded into E2 (read added; limitation: `Prim` query excludes prims with any scale axis <= 1 m, so small lamp prims never reach the map; owner decision) | — | — |
| E4 shadows | E2/E3; height field added inside the rasterizer (it kept only per-row scratch depth) | verified for scope (ADR 0035; container-free 1003/1003; focused 761/761; builds clean; review images inspected by coordinator; 5 E2/E3 hashes regenerated because their frames have a body up, old values pinned as shadows-off; not run: integration, viewer comparison; no fresh reviewer per plan) | worker E4 (Sonnet, high) | O(pixels) sweep, 256 m reach, 340-390 ms at 4096 px in Debug |
| E5 parcel overrides | R+E1..E4; parcel_environment schema landed; bitmap layout verified in Halcyon source | verified for scope, uncommitted until commit below (ADR 0036; container-free 1035/1035; focused 812/812 incl. Docker MySQL reads; builds clean; images inspected by coordinator; not run: integration, live Halcyon, viewer comparison) | — | Parcel overrides with hard seams, bitmap/orientation/override fixtures, default equivalence, render review |
| F day-cycle relight layers | separate owner request | deferred | — | Not in scope |

## Contracts and decisions

- `[Environment] Enabled` (default false) is the opt-in. Off is byte-identical to today.
- ADR 0032: `Environment` change category and `EnvironmentUpdate` rule; scoped supersession of ADR 0006.
- Decisions 2026-11-28 (owner said EEP landed and midday may have no marker; coordinator resolved): midday = ground-track position with the highest interpolated sun elevation (Halcyon default peaks near 0.268; 0.5 is sunset there), fallback 0.5; script overrides are applied (they persist and viewers see them); water fog follows Firestorm 26.5.0 (`e5a7184a`); parcel overrides remain E5; default-environment regions render exactly as today.
- Evidence: Halcyon `d881bc44` (clean at read time; land/parcel semantics identical at HEAD `75d9dac3`), Firestorm `e5a7184a` 26.5.0. Halcyon fixtures are BSD-3, Anax MIT: synthesize, do not copy.
- Open owner decisions: (a) closed: prim-light read added under E2 per owner 'continue to E2'; closed 2026-11-28: lights come from a dedicated light-only query (ADR 0034 amendment), so small/untextured/phantom lamps light the map without geometry and default renders are untouched; observation for the owner: the geometry query's `0x40000|0x20000` exclusion (group-owned, transferable) drops those prims from the picture, which is Brief 01 territory and unchanged; (b) closed 2026-11-28: the owner authored Halcyon's defaults, so the embedded values need no BSD-3 notice (review F6 dropped).
- Review 01 (fresh, Opus): 0 blocker, 0 high, 3 medium, 5 low, 5 nit. ks-axis claim verified against Firestorm; default pixels reproduced byte-identical from the starting commit. Dispositions: F1 fix (overlay on submerged prims), F2 doc fixed here, F3 fix (missing script_overrides column behaves like a missing table), F4 narrow ADR wording (hand-edited rows only), F5 fixed here, F6 dropped (owner authored the defaults), F7/F8/N1 fix; N2-N5 accepted.

## Checks

(Commands, candidate identity, results.)

## Reviews

(Candidate reviewed; findings and dispositions.)

## Handoff

Checkpoint 2026-11-18: N and config verified container-free (744/744); evidence sweep done. Dirty files: AppConfiguration.cs, sample toml, Program.cs, ChangeInfo.cs, RulesModel.cs, AuthenticationTests.cs, ADR 0006 header, ADR index, ADR 0032, configuration-reference.md, configuration-and-lifecycle.md, http-api.md, docs/execution/brief-04*.md. Nothing committed. Not verified: Docker integration tests, real notifier. Next ready action: owner decisions above, then R-prov (Opus, high) followed by E1-E3 (Sonnet, high) and a fresh parser review. Re-inspect `../halcyon/database/upgrades/rdb/` for EEP tables when Halcyon lands them.
