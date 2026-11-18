# Review packet 05c: closure review (05a fixes, 05b fix, durable store wiring)

Fresh adversarial reviewer, no worker history. You review only. Write only the new file
`/home/kf6kjg/develop/dev_halcyon/Anaximander2/docs/execution/brief-01-review-05c-findings.md`.
Do not edit implementation or tests, build the repository, run its tests, commit, push, or spawn
agents. Scratch experiments live outside the repository (the session scratchpad; Python with -I; a
scratch C# harness is fine if it does not touch the repository) and may only read repository files.
Write the findings file EARLY (a first version within your first third of the work) and then deepen it,
so an interruption cannot lose your work.

## Candidate (frozen snapshot, read THIS copy, not the live checkout)

`/home/kf6kjg/develop/dev_halcyon/Anaximander2/artifacts/brief-01/step5c-source`, an export of the git
tree in `artifacts/brief-01/step5c-source.tree` (HEAD `1a478fa` plus steps 5a, 5b, the 05a/05b fixes and
step 5c). The coordinator runs the fresh-publish integration suite on this same tree concurrently; do not
touch artifacts/brief-01/tmp or the integration outputs. Claimed result for the snapshot: container-free
`artifacts/brief-01/verify/after-5c.trx` (verify against the trx; expect 703 tests, 0 failed).

## What is under review (earlier full reviews exist; this is the closure pass)

1. Review 05a F1 (High) and F2 (High) fixes plus F3/F5/F10: Geometry/MeshSimplifier.cs (hub cost, budget
   charging, tombstones, valence skip), OBBRenderer.cs (per-render asset-geometry triangle share of half of
   SurfaceRasterizer.MaxTriangles, prim-order omission, per-render negative set), Texture/TextureCache.Mesh.cs
   (last-waiter cancel), Geometry/MeshAssetParser.cs (empty slots/buffers). Findings: docs/execution/
   brief-01-review-05a-findings.md; dispositions in docs/execution/brief-01.md.
2. Review 05b F1 (Medium) and F5/F6/F8: Texture/MaterialLookup.cs (a mask face with TE alpha < 0.999 now
   returns ordinary combined alpha), TextureCache.Mask.cs (last-waiter cancel), MaskVariantCodec.cs
   (RGB 0 where alpha 0, shared level chain, exact parent for all-0/all-255 children). Findings:
   brief-01-review-05b-findings.md.
3. NEW and unreviewed: the durable processed-store wiring. Texture/TextureCache.Region.cs (RegionScope:
   retained values, registration at cache-hit, store-hit and live-waiter completion, loading all kinds,
   discard-whole-file on any invalid entry, deterministic commit, overflow/file-limit rule, ProcessorVersion
   4), Geometry/GeometryGroupCodecs.cs (sculpt group AXSG v1, mesh group AXMG v1), Geometry/AssetGeometryCache.cs
   (IGeometryScope provider, store lookups), TextureCache.Mask.cs hooks, the existing ProcessedData/
   RegionTable.cs and ProcessedRegionStore.cs (read-only; ADR 0025 is the store contract). Tests:
   UnitTests/Rendering/ProcessedGeometryStoreTests.cs, UnitTests/Geometry/GeometryGroupCodecTests.cs, plus
   the existing RegionReuseTests/ProcessedProcessTests.

## Read first

AGENTS.md; docs/execution/brief-01.md (all, especially owner decisions, review dispositions and the
step 5a/5b/5c reports); docs/execution/brief-01-step5c-assignment.md (the wiring contract and the
coordinator decisions); ADR 0024, 0025 (processed store: ownership, atomic replace, lease, authoritative
membership, no failure stored as success, late reads without authority), 0027, 0028, 0029.

## Questions

1. Store authority and integrity (the highest risk, new code): can any path store a failure, miss,
   omission, cancelled or late result as a success; commit from a render that did not complete; register a
   value from a caller that was cancelled or from a shared flight whose caller left; write a file whose
   content depends on iteration order (determinism, prim order, concurrency); write a partial/invalid group;
   exceed RegionTable limits and lose the whole commit (the worker mirrors RegionTable's private constants:
   check the arithmetic and the largest-first drop rule against the real writer); leak memory in RegionScope
   (retained values until commit; eager decode of the loaded file) for a region with thousands of sculpts or
   meshes? Does a stale/old/forged stored group ever get served for a different variant (key collisions:
   sculpt type/mirror/invert/sides, mesh detail, mask threshold; mesh mirror/invert not in the key)?
   Does loading a stored mesh/sculpt bypass any validation the live path applies (limits, face ordinals,
   finiteness, area gate)? Can a corrupt-but-valid group poison rendering (huge bounds, NaN, wrong face
   count) rather than degrade?
2. Concurrency: scope read on the caller's context via IGeometryScope (AsyncLocal), flights shared across
   regions/callers, two renders of different regions in parallel, the surviving-waiter versus cancelled-waiter
   registration, last-waiter cancel (sculpt, mesh and mask paths: look for the same race class found in the
   sculpt cache by review 04b), disposal drain ordering with three new drain sets.
3. Codecs: GeometryGroupCodecs and MaskVariantCodec: validate-before-allocate, bounds arithmetic, trailing
   bytes, ordering rules, count limits, endianness, version. Forged payload that passes framing but violates
   invariants.
4. 05a F1/F2 closure: is the simplifier now truly bounded (try to construct a within-limits mesh that still
   burns CPU or memory: hubs with many valences, long thin fans, many boundary loops, near-degenerate
   input) and is it still coverage-preserving after the tombstone/valence-skip change? Is the per-render
   asset triangle share correct (counted like the rasterizer pre-check, deterministic, applied to sculpt and
   mesh together, parametric unaffected, tile no longer aborts) and are there ways the rasterizer budget or
   the 268M pixel-test budget can still abort a tile with only asset prims? Is the per-render negative
   set render-local?
5. 05b F1 closure: re-derive from the pinned viewer (/home/kf6kjg/develop/dev_halcyon/viewers/
   phoenix-firestorm at f0d759899192a4e33269a879aae299b4f1a7c76b, llvovolume.cpp ~5316-5320, 6776-6870,
   deferred/materialF.glsl ~536-545 and ~768) that a mask-mode face with TE alpha < 0.999 is drawn as ordinary
   alpha blend, and that nothing else about prims without materials changed.
6. Tests: oracles independent of the code under test; the worker's mutation tables (22 in 5c, 22 in the 5a
   fixes); gaps (service-level, real-asset corpus, restart across a real process).

For each finding: severity, path:line (in the snapshot), violated requirement, evidence, concrete
suggested check. State what you examined and found sound. Return promptly after writing the file; reply
with a short summary (severity, location, one line each).
