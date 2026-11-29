# Brief 05 execution

- Owner instruction (2026-11-29): execute the not-yet-implemented briefs (02, 03, 05) from `../anaximander2-design-briefs`, committing logically. Briefs run one at a time, one branch each; Brief 05 first because it has no open gate. Pushing and publication remain owner actions.
- Branch: `brief/05-linden-plants`, based on `brief/04-region-environment` at `08c5851` (Brief 05 uses ADR 0034/0035 light and shadows, which live only on that branch). Starting HEAD: `08c5851`.
- Pre-existing dirty files: untracked `.vscode/` only. Protected: `.vscode/`, configuration, assets, maps, caches, legacy `bin/`. Halcyon and viewers are read-only evidence.
- Models: coordinator Sonnet 5.5; T1 Deep worker Opus; T2/T3 Coding worker Sonnet; reviewer fresh Opus.
- External instruction SHA-256: README `7d32cf24…06a8aaf`; EXECUTION `28a78248…c91d3`; Brief 05 `af09f45a…6d9e`.
- Viewer evidence: `../viewers/phoenix-firestorm` at `e5a7184ae263644d4d65d0c6d0a9ab227f9696b8`; tools: g++ and cmake present.

| Task/stage | Dependencies | Status | Worker and owned paths | Acceptance/evidence |
| --- | --- | --- | --- | --- |
| T1 generator, species table, template builder | viewer source pinned | verified for scope, committed `f15a677`, `76edccb` (ADR 0039; fresh Opus review 01: 0 blocker/high, 4 medium, 7 low, 5 nit, all fixed or accepted; independent oracle matches all 21 species; `--check` byte-identical; Plants tests, Debug+Release 0 warnings) | T1 worker (Opus) | `brief-05-review-01-findings.md` |
| Billboard leaf cards (owner suggestion 2026-11-29) | T1 | verified for scope, in `76edccb` | same worker | cards turn about their branch axis toward the map camera; flat fallback within 15 deg of vertical |
| T2 query, trees, textures, shares | T1 | verified for scope, committed `2150e5a`, `779db49` (container-free 1145/1145 at the time; 38 MySQL tests; goldens for plantless scenes unchanged; images inspected by coordinator; no fresh reviewer per plan) | T2/T3 worker (Sonnet) | |
| T3 grass | T2 | verified for scope, committed `086a124`, `18f5f0c` | same worker | seeded 32-blade layout, terrain-following cards, own share (1/8) |
| Mask cutoff (owner-approved 2026-11-29) | T2 | verified for scope, in `18f5f0c` | same worker | plant mask faces cut at 128 on the sampled alpha so small plants cast; ordinary mask prims unchanged; final container-free 1188/1188 |

## Contracts and decisions

- Interface for T2 (from T1): tree space = origin at prim, unit radius, prim rotation not applied, viewer 90 deg Z turn baked in; `world = pos + rot*(radius*p) + (0,0,BaseOffsetZ)`, radius = |scale|*0.05, BaseOffsetZ = -0.1. `TreeTemplateBuilder.Build(species, sides 3..5, maxTriangles=8192)` returns null for undefined species or over-cap; `GetBounds(species)` gives the OBB for the scale filter; faces BarkFace=0, LeafFace=1, both use the species texture. Not cached (T2 caches per render).
- Regeneration needs the viewer's local autobuild packages and the same g++; `--check` fails on a different compiler banner. Viewer-derived code lives only under `eng/plant-templates/` (LGPL-2.1, own NOTICE).
- ADR 0039 allocated.

- Query keeps the raw scale/texture filter for every non-plant PCode (not only PCode 9) so other PCodes are not newly admitted; plants are scale-filtered in the renderer by max(prim scale, rendered OBB) per axis.
- Plant triangle shares: trees 1/4, grass 1/8 of the budget; whole-object omission, never simplification.
- Owner direction 2026-11-29: leaf cards as axis-constrained billboards; the mask cutoff fix instead of a denser height field. A shadow-map-from-light approach (canopy gaps, partial opacity) is a possible later design for the owner to open; overlaps Brief 04 stage F.

## Checks

## Reviews

## Handoff

Checkpoint 2026-11-29: Brief 05 T1, T2, T3, the billboard cards and the mask cutoff are implemented and committed on `brief/05-linden-plants` (`f15a677` to `18f5f0c`, plus this record). Nothing pushed. Last verified: Debug/Release builds 0 warnings; full container-free `mise run test` 1188 passed, 0 failed; `generate.py --check` identical. Not verified: `mise run test:integration` (fresh publish, Docker), real library textures or a real grid asset store/database, any viewer comparison, goldens on other libm platforms. Known: plant size steps rather than fades because of the cutoff; sparse foliage under 50% cell coverage casts nothing when small; the canopy shadow smear from the height field remains; a coarse 256 px tile shows little grass. Open for the owner: shadow-map approach (see above), the 'sides' interpretation, process-wide render concurrency.
