# Review 05c findings (closure review: 05a fixes, 05b fix, durable store wiring)

Fresh reviewer, no worker history. Snapshot read: `artifacts/brief-01/step5c-source` (tree file `step5c-source.tree` =
`00c2a9cc361796ddf3c09bc30bbd19aabedc7085`). Source paths below are relative to `Source/` in that snapshot unless stated.
Method: full read of the wiring (`Texture/TextureCache.Region.cs`, `Geometry/GeometryGroupCodecs.cs`, `Geometry/AssetGeometryCache.cs`,
`Texture/TextureCache.Mask.cs`, `.Mesh.cs`, `.Sculpt.cs`, `MaskVariantCodec.cs`, `ProcessedData/*`), the simplifier, the OBB renderer
changes, the new tests; plus scratch experiments outside the repository (`/tmp/claude-1000/.../scratchpad/r05c/sim`: the unmodified
`MeshLimits`, `MeshLlsdReader`, `MeshAssetParser`, `MeshSimplifier` sources compiled in a private project, with synthetic
`MeshFaceData` meshes). I did not build the repository or run its tests.

Severity scale: High = can forge or lose store authority, or hang/abort production renders on within-contract input; Medium = reachable
budget/behavior hole; Low = hardening, defect containment or test gap; Info.

Result: no High findings. One Medium (F1, a residual of 05a F2), several Low. The new store wiring is sound on authority, integrity and
concurrency as designed; the issues are limits-model errors, defect containment and test oracles.

## Verification of the claimed result

- `artifacts/brief-01/verify/after-5c.trx` (the file the packet names) is NOT 703/0: it records 703 executed, 701 passed, 2 failed
  (`SculptCacheTests.GridDetailIsPartOfTheCacheKeyAndDetailsShareOneMapRead` "expected 1 read, was 3" and
  `...CallerArrivingAfterEveryWaiterLeftStillGetsTheSharedReadWithPersistenceAuthority` "expected 1, was 2"). The 703/0 run is
  `verify/after-5c-fix.trx` (13:17-13:19; `step5c-source.tree` written 13:19:21). A trx does not record a tree hash, so snapshot identity
  rests on those timestamps and on the coordinator's statement (brief-01.md, "Step 5c report" now also says this). The two failures are
  test-side races (the geometry flights call the map loader from the pool, so the read gate opened before every flight had registered);
  the fix makes the tests count a flight as requested only after `GetSculptMapAsync` returned. The tests still wait by polling
  (`Eventually`, 400 x 10 ms), see F10.

## Findings

### F1 (Medium) The 268M pixel-test budget still aborts a tile with only asset prims (05a F2 closure is triangle-only)
- Where: `Anaximander/Renderers/OBBRenderer/OBBRenderer.cs:279-396` (the share counts triangles only; `CountRasterized` 403-418 already
  computes each triangle's bounding box and discards its area) versus `Renderers/SurfaceRasterizer.cs:76-77` (`_pixelTests > MaxPixelTests`
  throws `InvalidOperationException`, failing the whole tile and its processed commit).
- Requirement: 05a F2 disposition and assignment decision 2: asset prims that exceed budget are omitted deterministically in prim order
  instead of aborting the tile.
- Evidence: the rasterizer charges the full bounding box of every front-facing triangle. `RasterBudgetTests.cs:29-32` shows 4,096
  full-tile triangles (65,536 px each at PixelScale 256) reach 268,435,456. A full-region top face is two triangles, so 2,049 prims do it
  (the repo's own `TextureSamplingTests.cs:161` computes 2,050). An asset prim reaches this with a mesh of 12 triangles (only 2 counted) or a
  thin diagonal stick whose box spans the tile; 2,049 instances of ONE mesh asset use about 4,100 of the 131,072-triangle share, so the share
  never engages and detail tiers do not help. Precondition: prim sizes the grid allows (megaprims or long diagonals; the repo's fixtures treat
  megaprims as in scope). The worker's note concedes only "dense curved meshes at very large footprints"; the hole is wider (cheap low-poly
  meshes). Parametric prims have the same pre-existing hole.
- Suggested check: charge the pixel cost in the same per-render accounting (`(right-left+1)*(bottom-top+1)` per counted triangle, omit a prim
  that would pass a share of `MaxPixelTests`, skip reading asset prims once spent) and add a region test with about 2,100 instances of one
  large-bbox mesh that must publish with a prefix drawn instead of throwing (mirror `RasterBudgetTests`).

### F2 (Low) `BuildEntries` drops a group only on `ArgumentException`; a mask or color encode failure aborts the whole commit after the tile is published
- Where: `Anaximander/Texture/TextureCache.Region.cs:160-164` (`catch (ArgumentException)`); `MaskVariantCodec.cs:37,95-117` (`Validate` throws
  `InvalidDataException`); `TextureSummaryCodec.cs:14` (same for colors).
- Requirement: "never write a partial or invalid group"; failures degrade (ADR 0025: cache failures warn and recompute).
- Evidence: the geometry encoders throw `ArgumentException` (group dropped and logged), but `MaskVariantCodec.Encode` validates each variant with
  `InvalidDataException`, which `Add` does not catch, so it escapes `Commit` (`Program.cs:269`) after `WriteTile` ran. Live builder output satisfies
  `Validate` by construction (re-derived: byte rounding keeps every parent within `children` of the child sum; all-0 and all-255 children give
  exact parents; RGB is zeroed when alpha rounds to 0), so this is defect containment, not a reachable bug today.
- Suggested check: also catch `InvalidDataException` in `Add`; unit test registering a hand-built invalid `MaskVariant` through `UseMask` and
  asserting the other groups are still written and a warning logged.

### F3 (Low) The mesh-group size model is wrong: a curved mesh keeps its full size at every detail tier, so multi-tier groups of heavy meshes are silently never stored
- Where: `Geometry/GeometryGroupCodecs.cs:120` (value-cap check), test `UnitTests/Geometry/GeometryGroupCodecTests.cs:157-166`
  (`EveryMeshGroupFitsTheStoresValueCapAtTheLargestSimplifiedMesh`), claim in brief-01.md ("mesh group maxima about 780 KB").
- Evidence: the test (and the claim) assume tier d holds at most `DetailTriangles[d]` triangles. `MeshSimplifier.Simplify` treats the target as
  advisory: only exact planar collapses reduce, and only `MaxOutputTriangles`/`MaxOutputVertices` (8,192 / 16,384) are hard (`Geometry/MeshSimplifier.cs:162`).
  A curved mesh of 8,192 triangles and 16,384 vertices encodes to 630,811 bytes per tier, so two tiers (1,261,616 bytes) exceed the 1 MiB value cap (scratch run: a non-planar 63 x 63 grid of 7,938 triangles simplifies to 7,938 triangles at detail 0, 1, 2 and 3 alike); with
  8,192 vertices three tiers do (computed arithmetic, no run needed). `Encode` throws `ArgumentException`, `BuildEntries` logs and drops the whole group,
  so the heaviest (most expensive to recompute) meshes used at two footprints are never persisted and are re-parsed and re-simplified at every restart.
  Graceful (no corruption, no lost commit), but the stated maxima and the test oracle are wrong, and the four tiers of one unreducible mesh are
  identical copies in memory and on disk.
- Suggested check: replace the test oracle with the real worst case (3 x triangles bounded by the 16,384-vertex cap at every tier) and either store one
  mesh per (asset, detail) with an alias for identical tiers, or store tiers as separate entries; add a test that a two-tier group of an unreducible 8,000-triangle mesh round trips.

### F4 (Low) No bound on retained values, and `FitToStoreLimits` is quadratic
- Where: `Texture/TextureCache.Region.cs:55-59,111-123` (retained dictionaries; eager decode of the whole loaded file in the constructor), `185-194`.
- Evidence: retention is by design (eviction must not lose a used value) but the scope has no entry or byte cap while the render runs, and sub-pixel
  sculpts/meshes cost no triangle share (`CountRasterized` returns 0 for them), so the share does not bound the number of distinct assets read and
  retained. The constructor decodes every entry of a file up to 32 MiB (about 1.1x in objects plus the raw blobs; roughly 70 MB transient per
  concurrently rendering region). `Total()` is an O(n) LINQ sum recomputed once per removed group, so exceeding the 65,536-entry limit by k costs O(k x n).
- Suggested check: test with about 70,000 distinct tiny registered groups (via `Use`, no rendering) asserting commit time and a valid result; keep a running total.

### F5 (Low) Codec validity is looser than the live path's validity (corrupt-but-valid group)
- Where: `Geometry/GeometryGroupCodecs.cs:35` (sculpt limits `512, 1024, 0, 1f`), `GeometryCodec.cs:101-107`, `MeshGeometryBuilder.cs:99-106` (`MeshGeometryPayload.Valid`).
- Evidence: live sculpt positions are within +-0.5; the sculpt group accepts +-1.0. Mesh group re-checks `MaxPositionExtent` 0.5001 but accepts any finite UV (live
  bound 4096) and any normal of length up to about 1.0 (live: unit or exactly zero). Nothing ties a stored variant to its key (grid size for `sides`, tier for `detail`).
  A hand-forged but checksummed file (the SHA-256 is integrity, not authentication) can serve a mis-scaled or mis-keyed value. Rendering is not poisoned in the crash sense: the rasterizer
  rejects non-finite UV (`SurfaceRasterizer.cs:54`), `FaceTextureSampler.WrappedIndex` clamps, positions are finite and bounded, the triangle share still applies.
- Suggested check: sculpt coordinate limit 0.5001, sculpt vertex/triangle counts equal to `SculptMesher.GridSize` for `sides`, mesh UV within `MaxTexCoordExtent`; one rejection test each.

### F6 (Low) Nothing forces a processor-version bump when mesher, simplifier, mask-builder or decoder output changes
- Where: `Texture/TextureCache.Region.cs:25`; ADR 0025 "Algorithm/summary changes bump the processor version".
- Evidence: stored values are keyed by asset and variant only; a later change to `SculptMesher`, `MeshSimplifier` (including `DetailTriangles`/`DetailFootprintPixels`/limits),
  `MaskVariantBuilder`, `MeshAssetParser` or `BoundedTextureDecoder` would keep serving stale values forever from v4 files (and the scope re-commits what it loaded, so stale entries
  perpetuate). Tests prove rejection of other versions only; the determinism test compares two runs of the same code, not a golden.
- Suggested check: golden SHA-256 of the encoded group for one fixed sculpt, mesh and mask input, with a failure message naming `ProcessorVersion`.

### F7 (Low) Authority tests cover the mask path only; the geometry registration paths have no cancelled-caller or shared-flight test
- Where: `UnitTests/Rendering/ProcessedGeometryStoreTests.cs:244-266` (one test, `GetMaskAsync`); `Geometry/AssetGeometryCache.cs:139-142` (geometry equivalent, untested).
- Evidence: no test runs two scopes over one shared sculpt or mesh flight with one caller cancelled; no test asserts the memory LRU is seeded by a geometry store hit
  (`AssetGeometryCache.cs:112`; the mask equivalent is asserted via `CachedMaskCount`); no test of the entry-count limit (`RegionScope.MaxEntries` mirrors a private constant of `RegionTable` that no test pins,
  only the layout constants are checked by `TheBudgetConstantsMirrorTheRealRegionFileLayout...`). The cancelled-after-completion line `AssetGeometryCache.cs:140` is a belt-and-braces check (a cancelled caller means the render
  fails and cannot commit) but would survive its own removal. See Q6 for the mutants I expect to survive.

### F8 (Info) Share exhaustion makes the stored set (and file bytes) depend on prim order
- `OBBRenderer.cs:308`: prims after the share are skipped before reading, so not registered. Order is deterministic (`DataReader/Entities/Prim.cs:49`: ORDER BY GroupPositionZ, PositionZ, UUID),
  so one region state gives one file, but `ASecondCommitFromStoredValuesAndAnIndependentFirstRenderAreByteIdentical` reverses prim order only in a region below the share. The claim "deterministic regardless of draw order" holds only below the share.

### F9 (Info/Low) Sculpt-map flights never cancel when the last waiter leaves
- `Texture/TextureCache.Sculpt.cs:42-104`. Unlike mesh (`TextureCache.Mesh.cs:56-91`) and mask (`TextureCache.Mask.cs:68-120`) flights, the map flight holds a decoder slot until it finishes or its 60 s deadline even after
  every waiter (including the geometry flight whose token `AssetGeometryCache.Leave` cancelled) has left. 05a F10 was fixed one layer up for meshes only. No correctness impact (persistence authority is checked at the boundary).

### F10 (Info) Test timing and documentation
- Tests still poll with `Eventually` (400 x 10 ms, `SculptRenderTests.cs:556`, `MeshRenderTests.cs:414`) and one `await Task.Delay(100)` (`MeshRenderTests.cs:631`); the 05b F6 mask test avoids both.
- `Geometry/AssetGeometryCache.cs:11` says implementations "are called under the cache's lock": true only for the cache-hit `Use` (line 119); `TryGet` (111) and the post-flight `Use` (142)
  run outside `_gate`. Lock order (`_gate` then `RegionScope._used`) is consistent, so no deadlock; fix the comment.
- The 16.7M predicate budget has about 15% headroom on the densest regular planar mesh (measured 14.2M of 16.78M steps for a 255 x 255 grid, 130,050 triangles); other dense planar shapes with many
  mid-valence hubs may be omitted as `LimitExceeded` instead of slow. Safe direction; record it as a limit of the contract.

## Answers to the packet questions

### Q1 Store authority and integrity
Examined and sound:
- No path stores a failure, miss, omission, cancel or late result: `GetAsync`/`GetMaskAsync` register only after `WaitAsync` completed and `ThrowIfCancellationRequested` passed on the CALLER's own token
  (`AssetGeometryCache.cs:139-142`, `TextureCache.Mask.cs:104-107`); null/throw happen before any `Use`; cache and store hits register at call time (the caller is live). A cancelled render never reaches `Commit`
  (`Program.cs:266-269`: `WriteTile` then `Commit(ct)`, which re-checks the token), and a scope that is only disposed never commits.
- The scope is read on the caller's context (AsyncLocal) before any flight starts; flights start under `ExecutionContext.SuppressFlow`, so shared work never sees or writes a scope.
- Determinism: `RegionTable.Write` sorts keys; groups are ordered by asset id, variants by (type, flags, sides) / detail / threshold with strict comparers; values are immutable and produced
  deterministically per key; first-registered wins on equal keys (equal content). Below the share, prim order and concurrency do not affect bytes (F8 for above).
- Limits arithmetic: `FileOverheadBytes` 68 = header 36 + digest 32; `IndexRowBytes` 25; `MaxEntries` 65,536 equal `RegionTable`'s private constants (header/overhead checked by test, entry count not: F7);
  `Total() <= MaxFileBytes` is exactly the writer's per-blob test (`blob.Length > MaxFileBytes - 32 - cursor`) summed over blobs, so a set that passes `FitToStoreLimits` cannot throw in `RegionTable.Write`;
  each group is capped at `MaxValueBytes` before entry; the drop loop terminates; colors are never dropped (colors alone over a limit fail the commit exactly as before 5c). Largest-first/ties by kind then id is deterministic.
- Partial groups: every encoder throws before returning bytes; a group is written whole or not at all (`Add` catches only after the whole encode failed). A group with more than the maximum variants is dropped whole (tested for masks).
- Key collisions: sculpt key is (asset, type, mirror, invert, sides), mesh key (asset, tier) with flags normalized because modifiers are applied per instance to a copy (`MeshGeometryBuilder.ApplyModifiers`); mask key (asset, effective threshold byte);
  sculpt and mesh groups of one UUID live under different kinds, and a mesh and sculpt entry cannot collide because mesh type 5 is rejected by sculpt keys; decoded variants are unique inside a group by strict ordering, so `Dictionary.Add` cannot throw out of the constructor.
- Loading degrades: every decoder throws only `InvalidDataException` and the constructor catches it, clears all three loaded sets and warns (unknown kind, bad group, bad inner payload, old/new version via `RegionTable`).
Findings: F2, F3, F4, F5, F6.
Eager decode and retention: see F4. A mesh/sculpt loaded from the store passes the codec's validation only (F5); the live path's mesher/area gate ran when the value was first produced.

### Q2 Concurrency
- Flights shared across regions: waiter removal, abandon decision and unpublication happen in one `_gate` critical section; cancel is issued after unpublish (`AssetGeometryCache.Leave`, `TextureCache.GetMeshAsync` finally, `GetMaskAsync` finally), so a joiner never inherits a cancel
  (the review-04b race class is absent in all three). A completed flight is never abandoned (`!Task.IsCompleted`); `Leave` is idempotent per waiter (`Interlocked.Exchange`). A late `Remember` by an abandoned geometry flight is benign (a valid immutable mesh).
- Two regions in parallel: each region's caller registers independently; a cancelled caller of region A cannot stop region B's survivor (Live counter), and only region B registers (`ALateReadAndACancelledCaller...` for masks; geometry by reading).
- Disposal: `DisposeAsync` sets `_disposal` under `_gate`; every `Get*Async` checks it under the same lock before creating a flight, so no flight can start after the drain snapshots; the drains (`_pending`, `_sculptFlights`, `_runningMeshFlights`, `_runningMaskFlights`) include abandoned flights; order color, sculpt, mesh, mask, then semaphore and stop source.
  `AssetGeometryCache` flights (CPU mesher, bounded) are not drained by the texture cache (pre-existing).
- Note: `RegionScope.Dispose` clears the loaded dictionaries without a lock while readers are lock-free; only safe because all callers have returned (sequential render). Info.

### Q3 Codecs
`GeometryGroupCodecs` and `MaskVariantCodec` check header length, magic, version, count range, per-entry header room, ordering and key validity, then `length <= remaining` before slicing, then the inner codec checks counts against its limits and exact byte length
before allocating; trailing bytes and over-cap totals are rejected; little endian throughout (`BinaryPrimitives`); the mask codec re-derives alpha-reduction and RGB-0 invariants. Forged-length tests assert allocation under 256 KiB. Sound; weaknesses are semantic (F5).

### Q4 05a F1/F2 closure
- F1 (simplifier): re-read in full. Tombstones plus `_valence` keep removals O(1); the re-push skip for `valence > MaxLocalFan + 1` is exact (a vertex at 65 can still survive a 3-fan collapse, and 65 is not skipped; 66 cannot; `_valence[x]` is read after the collapse decrement, so a hub that drops to 65 is re-pushed
  when it is a ring vertex). Every scan and purge is charged; early rejections (valence checks) are uncharged but O(1) and bounded by `MaxCandidatePops`. Scratch measurements (unchanged sources, synthetic within-limit inputs, default limits, ms / steps): planar grid 255 x 255 (130,050 triangles) 436 ms / 14.2M; random-diagonal
  variants about 410 ms; 8 faces of 90 x 90 267 ms / 14.9M; single 48,000-triangle hub `LimitExceeded` in 79 ms; 65,000-triangle hub 91 ms; 900 isolated hubs of valence 60-70 about 80 ms; concentric rings 120 x 64 29 ms; 40,000-triangle sliver strip 27 ms; grid with 4,400 holes 126 ms; zigzag (nothing collapsible) 56 ms.
  Allocation about 79 MB for the largest mesh. No construction burned CPU or memory beyond a few hundred ms and 80 MB.
- Coverage: a fuzz of 400 random planar meshes (random diagonals, holes, 60-110 valence hubs, random z jitter making locked vertices), detail 0/1/3, 1,200 runs and 688,376 collapses: projected signed area of the output equals the input exactly in all cases, every output triangle has positive orientation, and every output vertex is an input vertex. 0 mismatches.
- F2 (share): the counter uses the rasterizer's own constant, the same projection, vertex order, front-facing test and bounding-box pixel-centre test (verified line by line against `SurfaceRasterizer.AddTriangle`), so it never undercounts a triangle the rasterizer would count (faces later judged invisible are counted too: conservative). Sculpt and mesh prims share one total in prim order; parametric prims are unaffected; omission happens before the asset read once the share is spent
  and after the read when the prim would pass it (not a strict prefix: a later smaller prim may still fit; deterministic). The negative set is a local in `DrawObjectsAsync` (render-local, keyed (asset, detail)). The tile can still abort on the pixel budget (F1).
- A tile with asset prims plus more than 131,072 parametric triangles still aborts (pre-existing parametric budget).

### Q5 05b F1 closure
Re-derived against the pinned viewer (`f0d759899192a4e33269a879aae299b4f1a7c76b`): `llvovolume.cpp` deferred branch 6776-6870: with a material and mode MASK, `fullbright` + not opaque (`te alpha < 0.999f`, line 6776) registers `PASS_ALPHA` (6787-6789);
the non-fullbright branch reaches `else if (te->getColor().mV[3] < 0.999f) registerFace(PASS_ALPHA)` (6821) before the material pass; `no_materials` is only ever FALSE (`llspatialpartition.h:660` default, call sites 6217-6223). Forward branch (6866-6870) sets `mode = BLEND` when alpha < 0.999 before testing for MASK,
and `is_alpha || alpha < 0.999` registers `PASS_ALPHA`. `registerFace` (5316-5320) gives `PASS_ALPHA` batches `getShaderMask(BLEND)` as `mShaderMask`, which `lldrawpoolalpha.cpp:495` uses to pick the program; `materialF.glsl` 536-545 applies the cutoff discard only under `DIFFUSE_ALPHA_MODE_MASK` and 768 outputs `al = max(diffcol.a, glare) * vertex_color.a`. So a mask-mode face below 0.999 is ordinary alpha blending without a cutoff:
`PrimMaterials.Resolve` returning `Plain` is correct. Nothing else changed for prims without materials: the `OBBRenderer.cs` diff against HEAD for the non-material path is identical (`id == BlankTextureId ? DEFAULT : GetAsync`), `Resolve` returns `Plain` for an empty `MaterialID` before any blob read, and the only behavior change is the intended PBR omission.

### Q6 Tests
- Independent oracles: the durable tests compare production output with production output (round trip, restart identity, byte identity across two runs); that is the right oracle for persistence but gives no golden (F6). The budget-arithmetic tests use the real `RegionTable.Write` as oracle (good). The group-cap test's oracle is wrong (F3). The mask codec tests force each F8 rejection with hand-built bytes.
- Mutation tables: neither the 22 mutants of 5c nor the 22 of the 5a fixes are recorded as a list or script in the snapshot (the brief reports counts), so I cannot re-run them and did not build. By reading, these mutants would likely SURVIVE: remove `AssetGeometryCache.cs:140`; make the geometry store hit (`:112`) not seed the LRU; change the entry-count branch of `FitToStoreLimits`; swap the kind tie-break; catch only `ArgumentException` (already the code, F2);
  change `_usedGeometry.TryAdd` to overwrite (equivalent mutant). These would be killed by the checks in F2, F7.
- Gaps: no service-level test renders a sculpt, mesh or mask face through the published process, and `Database/ProcessedProcessTests.cs` commits an empty entry set only, so no real-process restart of kinds 2-4; no real Halcyon asset corpus; no two-region parallel geometry test; no 65,536-entry test; a documented (and fixed) race in two cache tests suggests keeping the deterministic gate style.

## Residual risks for the owner
- A tile with a few thousand large-bbox asset prims still fails (F1). A region whose heavy curved meshes appear at several footprints loses their persistence (F3). A future algorithm change without a version bump serves stale values (F6).
