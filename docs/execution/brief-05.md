# Brief 05 execution

- Owner instruction (2026-11-29): execute the not-yet-implemented briefs (02, 03, 05) from `../anaximander2-design-briefs`, committing logically. Briefs run one at a time, one branch each; Brief 05 first because it has no open gate. Pushing and publication remain owner actions.
- Branch: `brief/05-linden-plants`, based on `brief/04-region-environment` at `08c5851` (Brief 05 uses ADR 0034/0035 light and shadows, which live only on that branch). Starting HEAD: `08c5851`.
- Pre-existing dirty files: untracked `.vscode/` only. Protected: `.vscode/`, configuration, assets, maps, caches, legacy `bin/`. Halcyon and viewers are read-only evidence.
- Models: coordinator Sonnet 5.5; T1 Deep worker Opus; T2/T3 Coding worker Sonnet; reviewer fresh Opus.
- External instruction SHA-256: README `7d32cf24…06a8aaf`; EXECUTION `28a78248…c91d3`; Brief 05 `af09f45a…6d9e`.
- Viewer evidence: `../viewers/phoenix-firestorm` at `e5a7184ae263644d4d65d0c6d0a9ab227f9696b8`; tools: g++ and cmake present.

| Task/stage | Dependencies | Status | Worker and owned paths | Acceptance/evidence |
| --- | --- | --- | --- | --- |
| T1 generator, species table, template builder, ADR draft | viewer source pinned | implemented, in review (worker report: generator compiles the viewer's own llvotree/llvograss code with g++; `--check` byte-identical x3; Plants tests 17/17; Debug+Release 0 warnings; container-free 1094/1094; not committed yet) | T1 worker (Opus, high): `eng/plant-templates/**`, committed species table, template builder under `Source/Anaximander/Geometry/` (new files), its tests | see brief |
| T1 review | T1 | running | fresh Opus, generator and table vs viewer source | |
| T2 renderer integration, query, textures | T1 | pending | T2/T3 worker (Sonnet, high) | |
| T3 grass | T2 | pending | same worker | |

## Contracts and decisions

- Interface for T2 (from T1): tree space = origin at prim, unit radius, prim rotation not applied, viewer 90 deg Z turn baked in; `world = pos + rot*(radius*p) + (0,0,BaseOffsetZ)`, radius = |scale|*0.05, BaseOffsetZ = -0.1. `TreeTemplateBuilder.Build(species, sides 3..5, maxTriangles=8192)` returns null for undefined species or over-cap; `GetBounds(species)` gives the OBB for the scale filter; faces BarkFace=0, LeafFace=1, both use the species texture. Not cached (T2 caches per render).
- Regeneration needs the viewer's local autobuild packages and the same g++; `--check` fails on a different compiler banner. Viewer-derived code lives only under `eng/plant-templates/` (LGPL-2.1, own NOTICE).
- ADR 0039 allocated.

## Checks

## Reviews

## Handoff
