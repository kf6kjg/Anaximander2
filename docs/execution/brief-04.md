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
| R (reads) | actual EEP schema from Halcyon; durable store contract | blocked | — | Needs Halcyon handoff 16 schema. Next action: re-inspect `../halcyon/database/upgrades/rdb/` when it lands |
| R-prov: frame contract, bounded LLSD settings parser, ground-track midday interpolation | evidence sweep; owner go-ahead (token cost, provisional) | ready, awaiting owner | worker R-prov (Opus, high) — provisional | Fixtures built from viewer-source shapes; malformed/oversize/cancel cases; label provisional, not upstream-verified |
| E1 water, E2 light/night, E3 haze (pure function + wiring behind flag) | R-prov contract | pending | worker E (Sonnet, high) — provisional | Default byte equivalence, golden renders, night/fullbright/glow, dense-fog fixtures, `render-review.py` |
| E2 prim lights | `ExtraParams` light (0x20) read | blocked | — | Missing Brief 01 read; owner decision whether to add it here |
| E4 shadows | E2/E3, height buffer verified | pending | — | Direction/height golden fixtures |
| E5 parcel overrides | verified parcel env schema | blocked (bitmap layout known: 512 B, 64x64 cells of 4 m, row-major y outer, LSB first, row 0 south; no parcel env schema) | — | No upstream schema |
| F day-cycle relight layers | separate owner request | deferred | — | Not in scope |

## Contracts and decisions

- `[Environment] Enabled` (default false) is the opt-in. Off is byte-identical to today.
- ADR 0032: `Environment` change category and `EnvironmentUpdate` rule; scoped supersession of ADR 0006.
- Open owner decisions: (1) midday definition: position 0.5, or the day-cycle position where the sun is highest (recommended; the format has no noon marker); (2) whether to add the prim-light `ExtraParams` 0x20 read (16 bytes: RGB+intensity bytes, then radius, cutoff, falloff floats) for E2 night rendering; (3) go-ahead for the provisional wave (parser, frame, E1-E3 pure functions against synthetic fixtures), since Halcyon has no EEP to feed it.

## Checks

(Commands, candidate identity, results.)

## Reviews

(Candidate reviewed; findings and dispositions.)

## Handoff

Checkpoint 2026-11-18: N and config verified container-free (744/744); evidence sweep done. Dirty files: AppConfiguration.cs, sample toml, Program.cs, ChangeInfo.cs, RulesModel.cs, AuthenticationTests.cs, ADR 0006 header, ADR index, ADR 0032, configuration-reference.md, configuration-and-lifecycle.md, http-api.md, docs/execution/brief-04*.md. Nothing committed. Not verified: Docker integration tests, real notifier. Next ready action: owner decisions above, then R-prov (Opus, high) followed by E1-E3 (Sonnet, high) and a fresh parser review. Re-inspect `../halcyon/database/upgrades/rdb/` for EEP tables when Halcyon lands them.
