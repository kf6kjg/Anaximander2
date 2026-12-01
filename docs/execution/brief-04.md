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
| E2 light/night/prim lights, E3 haze (pure function + wiring behind flag) | R+E1 reviewed and fixed | verified for scope, committed `c58d5d2` and `311b9aa` (ADR 0034; container-free 928/928; Debug+Release clean; focused 249/249; goldens unchanged; review images inspected by coordinator; no fresh reviewer per plan; not run: integration, viewer comparison, live Halcyon) | worker E (Sonnet, high) | Default byte equivalence, golden renders, night/fullbright/glow, dense-fog fixtures, `render-review.py` |
| E2 prim lights | `ExtraParams` light (0x20) read | committed `c58d5d2`; small/untextured/phantom lamps are served by the light-only query `311b9aa` (ADR 0034 amendment) | — | — |
| E4 shadows | E2/E3; height field added inside the rasterizer (it kept only per-row scratch depth) | verified for scope (ADR 0035; committed `171eb03`; container-free 1003/1003; focused 761/761; builds clean; review images inspected by coordinator; 5 E2/E3 hashes regenerated because their frames have a body up, old values pinned as shadows-off; not run: integration, viewer comparison; no fresh reviewer per plan) | worker E4 (Sonnet, high) | O(pixels) sweep, 256 m reach, 340-390 ms at 4096 px in Debug |
| E5 parcel overrides | R+E1..E4; parcel_environment schema landed; bitmap layout verified in Halcyon source | verified for scope, committed `4424159` (ADR 0036; container-free 1035/1035; focused 812/812 incl. Docker MySQL reads; builds clean; images inspected by coordinator; not run: integration, live Halcyon, viewer comparison) | — | Parcel overrides with hard seams, bitmap/orientation/override fixtures, default equivalence, render review |
| P1 projectors: viewer-faithful `0x40` read, textured frustum lights | E2, E4 (committed); ADR 0043 | ready (added to Brief 04 on 2026-11-29; sequenced after Brief 03 stage E; planned on branch `brief/04-projectors`, stacked on `brief/03-live-maps`) | Deep worker | per the updated brief's P1 row; new ADR |
| P2 projector shadows: per-projector depth map | P1 | pending | same | per the updated brief's P2 row; dev-grid step (Map Lab Night objects, Halcyon handoff 107 stage 2e) cannot be done until those objects exist and is not reported done; synthetic fixtures meanwhile |
| F day-cycle relight layers | separate owner request | deferred | — | Not in scope |

## Contracts and decisions

- 2026-11-29 update to Brief 04 (owner): stages P1 and P2 (projectors) added. Direction: a non-null `0x40` texture makes a projector; viewer-faithful read; missing/undecodable texture projects the viewer's generated 0x7f grey at 128 px; point lights cast no shadow; every projector the map renders casts shadows via a per-projector depth map (not the height field); a prim with any non-finite projector value gives no light. Brief 04 hash at that update: `d37cab914bc01565…`.

- `[Environment] Enabled` (default false) is the opt-in. Off is byte-identical to today.
- ADR 0032: `Environment` change category and `EnvironmentUpdate` rule; scoped supersession of ADR 0006.
- Decisions 2026-11-28 (owner said EEP landed and midday may have no marker; coordinator resolved): midday = ground-track position with the highest interpolated sun elevation (Halcyon default peaks near 0.268; 0.5 is sunset there), fallback 0.5; script overrides are applied (they persist and viewers see them); water fog follows Firestorm 26.5.0 (`e5a7184a`); parcel overrides remain E5; default-environment regions render exactly as today.
- Evidence: Halcyon `d881bc44` (clean at read time; land/parcel semantics identical at HEAD `75d9dac3`), Firestorm `e5a7184a` 26.5.0. Halcyon fixtures are BSD-3, Anax MIT: synthesize, do not copy.
- Open owner decisions: (a) closed: prim-light read added under E2 per owner 'continue to E2'; closed 2026-11-28: lights come from a dedicated light-only query (ADR 0034 amendment), so small/untextured/phantom lamps light the map without geometry and default renders are untouched; observation for the owner: the geometry query's `0x40000|0x20000` exclusion (group-owned, transferable) drops those prims from the picture, which is Brief 01 territory and unchanged; (b) closed 2026-11-28: the owner authored Halcyon's defaults, so the embedded values need no BSD-3 notice (review F6 dropped).
- Review 01 (fresh, Opus): 0 blocker, 0 high, 3 medium, 5 low, 5 nit. ks-axis claim verified against Firestorm; default pixels reproduced byte-identical from the starting commit. Dispositions: F1 fix (overlay on submerged prims), F2 doc fixed here, F3 fix (missing script_overrides column behaves like a missing table), F4 narrow ADR wording (hand-edited rows only), F5 fixed here, F6 dropped (owner authored the defaults), F7/F8/N1 fix; N2-N5 accepted.

## Checks

(Commands, candidate identity, results.)

## Reviews

- Review 01 (R+E1, fresh Opus): see `brief-04-review-01-findings.md`; all fixes landed in `d74a455`; no second fresh review of those fixes.
- Review 02 (E2-E5, `c58d5d2..4424159`, fresh Opus): `brief-04-review-02-findings.md`. 0 blocker, 0 high, 1 medium, 6 low, 5 nit. 48 default-path scenes rendered at `926edee` and HEAD matched by hash. Dispositions: M1 fixed (shadow directions swept one at a time; peak 192 MiB with one direction, 256 MiB with 2-4 at 4096 px, was 384 MiB), L1 fixed (water overlay was mirrored between prims and terrain in custom-water regions; test fails without the fix), L2 fixed (parcel second read bounded in SQL), L5 test added, L6 fixed (cancellable sweep), nits fixed; L3 accepted (analytic tests carry the geometry claim), L4 accepted (goldens depend on platform exp/pow; noted in docs/rendering.md). Proposal not implemented: a process-wide semaphore limiting concurrent 2048 px+ renders; `MaxParallelism` is the documented operator control. No second fresh review of the review-02 fixes.

## Handoff

Checkpoint 2026-11-29: Brief 04 stages N, config opt-in, R, E1, E2, E3, E4 and E5 are implemented, reviewed and committed on `brief/04-region-environment` (`2324f1b`, `d74a455`, `c58d5d2`, `311b9aa`, `171eb03`, `4424159`, plus the review-02 fix commit). F (day-cycle relight layers) is deferred by the brief and not started. Nothing is pushed or published.

Last verified on the final tree (worker run, disposable ArtifactsPath, snapshot captured-02 / `14ace1aa...`): `mise run build` and `build-release` 0 warnings, 0 errors; focused Eep/Environment/Parcel/Shadow/Rendering/Light 819/819 including the Docker MySQL read tests; full container-free `mise run test` 1041/1041.

Not verified: `mise run test:integration` (fresh publish, Docker) was not run for Brief 04; the 6 published-app process tests in `DatabaseTests` fail without a fresh publish, which is expected. `python3 eng/release.py --version VERSION --verify` is pending until the owner supplies a version. No comparison with a real viewer, no run against a live Halcyon region with EEP rows, no viewer-saved day cycle. The embedded default frame values are transcribed from Halcyon (owner-authored), not checked against a live instance. Review-scene pixel hashes for non-default frames depend on the platform's exp/pow and may need regenerating on CI.

Open owner items: (1) closed 2026-11-29: the `0x40000|0x20000` exclusion was a slip for Physics/Temporary/TemporaryOnRez (owner confirmed); corrected for both prim queries by ADR 0038; (2) optional process-wide limit on concurrent 2048 px+ renders (peak per render 192-256 MiB at 4096 px; `MaxParallelism` is the operator control); (3) the Halcyon-side `Environment` notifier does not exist (Halcyon brief region-services/05-map-service.md); until it does, environment edits appear at the next render for another reason; (4) provisional constants: 256 m shadow reach, 0.3 m edge softness, 128 lights, 128 parcels, 32 frames, 4 shadow directions, lowest-parcel-id overlap rule.

Reproduce: `mise run build`, `mise run build-release`, `mise run test` with `HalcyonLibraryRoot=$PWD/artifacts/vendor/halcyon/captured-02` and `HalcyonSnapshotId=14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9`; review images are produced under the scratchpad by the rendering tests (`ANAX_RENDER_REVIEW_DIR`), indexed by `scripts/render-review.py`.

## Checkpoint 2026-11-30 (branch `brief/04-projectors`, stacked on `brief/03-live-maps`, `brief/05-linden-plants`, `brief/04-region-environment`)

Added after the first checkpoint, all implemented, reviewed by fresh reviewers where the plan assigned one, and committed: `[Environment] Enabled` auto-detection (ADR 0048), lighting everywhere (ADR 0043), prims kept when any axis exceeds 1 m (ADR 0044), P1 projectors as textured frustum lights and P2 projector shadows by per-projector depth maps (ADR 0047; reviews 03), E6 the default environment follows EEP (ADR 0049; review 04), E7 water wavelets (ADR 0050), the ocean ring and repeating far tile (ADR 0051; review 05). Owner direction 2026-11-30: EEP wins over classic rendering when enabled, no exceptions; the void ocean uses the grid default EEP; glow-bloom approximation, a light-direction replacement for the sun-shadow height field, and Brief 06 are deferred.

Verification: container-free suite (main 1397+, LiveMap 399, Relay 153), builds 0 warnings, and the first real `mise run test:integration` for this brief: 53/53 after one stale test was corrected (4bd1016). Dev-grid renders at 512, 1024 px read-only; the 1024 px render is at `artifacts/dev/host/maps`. Not verified: any viewer comparison, an operator grid, a live `"auto"` flip, the coordinator's ring step against a live server, Halcyon-side `Environment` notifier. F (day-cycle relight layers) stays deferred.

