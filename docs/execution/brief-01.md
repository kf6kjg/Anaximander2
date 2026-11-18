# Brief 01 execution

- Owner instruction (2026-11-17): execute all scheduled stages of Brief 01, delegate bounded implementation/investigation/fresh review, resolve findings, verify integrated result, create commits on a dedicated branch. Pushing and publication remain owner actions.
- Branch: `brief/01-shape-approximation`, based on `modernize/dotnet11`.
- Starting HEAD: `eb998b1f78f838f9a890e776cdffdf10d6536787`. Candidate: HEAD plus tracked working changes until checkpoints are committed.
- Pre-existing dirty files: untracked `.vscode/` only. Protect configuration, assets, maps, caches, legacy `bin/`; Halcyon and viewer repositories are read-only.
- Models: coordinator inherits current Deep model/effort; source investigation uses GPT-6.2 Astra high. Planned Coding workers GPT-6.2 Sol high, Deep workers/review GPT-6.2 Astra high; mesher/parser review xhigh where appropriate. Fresh reviewers receive written packets without worker history.
- External instruction SHA-256: README `717774b24ada6166c9f0f370bbce41f61f3b628756c307b3570d781d5708207d`; EXECUTION `28a78248ea105c9b9292aeec58fd438e950a29ca50be92ff6c65cece9cfc91d3`; Brief 01 `96561ae37ce106e034bd080761a204ecd993b04b4bc176f79edfc026fdb432f4`.

| Stage | Dependencies | Status | Worker / ownership | Acceptance |
| --- | --- | --- | --- | --- |
| Source investigation / baseline | none | verified | source_investigation read-only; coordinator environment | Invisiprim IDs, realrender, mesher/license, schema, mesh/material/sculpt encodings; baseline build/test |
| Step 1 visibility | verified IDs/visibility contract | verified | visibility (GPT-6.2 Sol high); fresh reviewer retry inherited model | Combined alpha, opaque share, terrain/water depth, abuse/partial alpha pixels and fresh adversarial review |
| Durable store | summary/cancellation contract; step 1 before closure | verified | store (GPT-6.2 Astra high); coordinator lifecycle; fresh reviewer retry | Managed sorted format/checksum/version/region; private config, lock, render authority, cleanup, restart/corruption/cancellation tests |
| Step 2a reads | step 1, verified schema | verified | shape_reads_mesher_retry, Prim.cs/PrimShape.cs and shape fixtures; provisional | Shape columns, unchanged terrain doubles/TE bytes/coordinates, schema-backed tests |
| Step 2b mesher | 2a contract, license/API | verified | shape_reads_mesher_retry, Geometry and geometry fixtures; provisional | Coarse face/UV meshes; cylinder/hollow/torus/cut-sphere fixtures |
| Step 2c rasterizer | 2a + 2b | verified | coordinator; fresh review_shapes | One renderer, depth/alpha, megaprim/sky fixtures, ADR 0003 supersession, before/after review |
| Step 3 textures | 2c + store contracts/native+DB checks; final service provisional | running | textures_sculpts, Texture/** + renderer sampling + new fixtures | Area-average mip chain, TE transform, processor bump, repeat/cut-out/hidden-picture fixtures and adversarial review |
| Step 4 sculpts | step 3 | pending | to assign | Bounded sculpt sampling/wrapping, invalid omission/no success cache/box fallback, renders and review |
| Step 5 meshes/materials | step 4, verified upstream encodings | pending | to assign | Bounded high-LOD-only parser/simplification, material cutoff, abuse/cancellation/persistence/review |
| Integrated verification | assembled stages | pending | coordinator | Debug/Release, container-free suite, fresh-publish integration, render report/visual inspection |

## Contracts and decisions

Owner direction: one renderer changed in place, coarse triangle geometry and top-down depth rasterization; no old renderer option or geometry box fallback. Omit uncertain visibility. Keep flat ocean/constant tiles. Terrain doubles, serialized texture-entry bytes, UUID/coordinate contracts and png-v1 boundary remain intact. Public tile restart rebuild behavior remains intact.

Processed store: optional private directory separate from both public tile root and raw Chattel storage; one checksummed/versioned flat sorted file per region, whole-file atomic replace after successful render only. An exclusive process lock lasts through draining. Failed/cancelled renders preserve the previous file. Authoritative membership alone permits removal; offline members retain files. No failure/miss is stored as success. Shared immutable assets use bounded process LRU and in-flight sharing. Late reads have no render/store write authority.

ADR allocations reserved: 0024 visibility, 0025 processed region store, 0026 parametric meshes/depth (supersedes 0003), 0027 texture mip sampling (scoped supersession 0017), 0028 sculpts, 0029 meshes/materials. Allocate only as implemented.

## Checks

Docker daemon available (29.9.3). Halcyon snapshot selection being verified from tracked ADR 0009, independent of snapshot manifest; expected ID `14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9`, candidate directory `artifacts/vendor/halcyon/captured-02`. Build/test outputs and review images go under ignored `artifacts/brief-01/` or operation-owned temporary directories, never legacy bin.

## Reviews

Step 1/store fresh review packet: [review-01](brief-01-review-01.md). First reviewer hit a model usage limit before returning findings; a fresh inherited-model reviewer was started. No independent review pass is claimed. The original shape worker also hit the same limit without writing implementation; a fresh inherited-model worker restarted from actual files. Model availability substitutions do not waive acceptance checks.

## Handoff

Current checkpoint commit `bc87159` contains visibility, private store and parametric geometry with ADR0024–26 and reciprocal index/supersession updates. Working follow-up is step3 safe full-resolution decoder/mips, owned by textures_sculpts (Texture/**, renderer/sampler and new texture tests; future SculptMesher/AssetGeometryCache/GeometryCodec reserved to same worker for step4). Root owns docs, shared project/config, existing fixtures/tests, integration and commits. No other worker is editing implementation. Existing `.vscode/` remains untouched/untracked. Native94/94 + DB9/9 + geometry15/15 + fresh-publish service28/28 pass for the checkpoint plus two fixture fixes, as described below. Step3 is running; steps4/5 remain pending on it. Continue through ready stages; no owner decision is pending. Packaging verification requires a chosen version; none supplied, so release packaging is outside completion claims. No pushes/publication.

### Startup checkpoint

Baseline `mise run build` exited 0, 0 warnings/errors (6.26 s); `mise run test -- -c Release` exited 0, 81/81 tests (about 1 minute). Both explicitly selected captured-02 with the independently recorded ADR 0009 ID above. Logs: `artifacts/brief-01/baseline-build.log`, `baseline-test.log`. Baseline native fixtures retained under `artifacts/brief-01/before/`; `python3 scripts/render-review.py artifacts/brief-01/before` exited 0. These establish the prior renderer, not the candidate.

Source investigation established the two legacy invisiprim UUIDs and two transparent built-ins, managed MeshFoundry/PrimMesher 3.3.0 BSD-3-Clause availability, and default viewer water attenuation. The detailed source record is being prepared. Visibility and store core implementations are running in separate owned paths. Coordinator added private path/symlink validation, render-scoped successful-result collection and commit after image+lookup publication, lifetime disposal, authoritative cleanup integration, and restart/cancellation fixtures. These changes are not yet verified. Existing fixtures expecting opaque white for corrupt/missing prim textures are intentionally updated to omission; terrain fallbacks stay intact.

### Step 1/store checkpoint

Visibility native `mise run test-rendering` passed 67/67 (1m30s), `artifacts/brief-01/step1-test.log`; retained images `step1/`. Worker and coordinator inspected crossing-depth, alpha-depth and water images: correct sharp height split, no shared-triangle diagonal alpha seam, underwater contribution attenuated toward water. Subsequent fixes to active-waiter raw persistence, recursive path canonicalization and region reuse are being rechecked through `mise run test -- -c Release` (`checkpoint1-test.log`). No stage is yet verified pending fresh review and applicable process checks.

The store worker identified and coordinator fixed cancellation authority for a sole late asset waiter, LRU seeding from durable summaries, repeated encoding, context capture by shared tasks, and linked-ancestor path aliases. Raw persistence now requires a noncancelled waiter at the persistence boundary within tracked work; a shared operation may seed memory after a caller cancels but cannot persist on that caller's authority. New region tests exercise this. The scope only commits after tile and UUID lookup publication; failed scopes discard their used sets.

Shared shape contract: nullable public Prim.Shape immutable protocol-packed PrimShape plus exact ExtraParams/Materials blobs; invalid/absent production geometry is omitted, synthetic fixtures explicitly use PrimShape.Box. Internal GeometryMesh carries immutable normalized local positions/normals/UVs and triangles with TE face ordinals; CCW outward. ParametricMesher returns null for unsupported geometry and propagates cancellation. Mesher package wrapper defaults and potential missing first cap require fixtures before acceptance.

### Geometry checkpoint and review findings

Current integrated focused run (`mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj -c Release --filter 'TestCategory=Rendering|FullyQualifiedName~ShapeMeshTests|FullyQualifiedName~ProcessedPathTests' --logger 'trx;LogFileName=step2.trx' --results-directory artifacts/brief-01/step2-results`) compiled, passed86 and failed1 (`SphereAndTorusSideWindingsPointOutward`, polar sliver dot about -1.65e-22). All added F1–F3 visibility/store runtime fixtures in this run passed, including normalized near-unit/root transforms,16/17 layers, independent work limits, sole/surviving waiter persistence and active persistence lease draining. Work-limit file-retention assertions prove unchanged fixtures around the bounds; production publication ordering is source-reviewed, not a service runtime budget-overflow claim.

The schema worker separately ran9 real-MySQL shape-read cases successfully (`artifacts/brief-01/shape-tests/shape-reads.trx`). Baseline comparison from an isolated `git archive eb998b1` plus disposable fixture passed1/1; `artifacts/brief-01/before/parametric-shapes-before.png`. No product second renderer was introduced.

Review01 findings [and follow-ups](brief-01-review-01-findings.md): F1 malformed nonunit quaternions fixed by original local/root validation plus normalization before root offset and final composition; nearunit buried boundary fixture added. N1 test byte-overload Color4 controls corrected to explicit floats. F2/F3 coverage gaps addressed; source follow-up found no new defect in that narrow scope, and the focused run above supplies runtime evidence. Geometry integration is independently reviewed by review02.

Review02 investigation found higher-level library defects beyond the facade: process-global AngleCache bypasses bounded LRU, generic12-sided Angle metadata uses radians where Profile assumes fractional turns (also corrupting mixed hollow cap triangulation), sphere raw-open/profile remapping yields spurious cut slots and numerical polar slivers, and mixed circle/square hollow sizing needs viewer compensation. Chosen remedy: vendor only required BSD Profile/Path primitives into a private application namespace, remove hidden cache/unused facade, normalize generic angle metadata before Profile triangulation, and fix checked adapter with direct hole/UV/pole fixtures. Preserve exact source provenance/notices and include them in published output; Halcyon/viewer remain unchanged. Step2 remains provisional until fixes, fresh follow-up and affected tests pass.

CC0 fixture corpus for later stages is complete at `tests/fixtures/brief01/` (58 files,147126 bytes), deterministic over two generator runs,14 JP2s byte-exact via OpenJPEG/Pillow. Source/expected/manifest records are durable there. These synthetic encodings still require native production-decode/parser verification; they are not upstream runtime evidence. Texture/sculpt contracts prepared in [texture contract](brief-01-texture-contract.md).

### First integrated checkpoint

All review02 findings F1–F4 and additionalN1 are resolved: private vendored primitives omit the hidden cache, normalize angle metadata, preserve viewer contour sizing/raw sphere openness, reject relative slivers, and replace mixed cap triangulation with monotonic contour merge. Validation requires positive cap winding and independent polygon-area conservation, preventing cancelled overlaps. Exact pinned subset provenance/notices are in `third-party/PrimMesher/` and copied into publish; final vendor SHA256 `b499ee8b9d7bc97b0a3668cdf3437ca1a14365409dc640b899a6523295cf658a`, upstream source SHA256 `5a790e24e141df65e965b4c4ec616856e12ba9bd05e8dd12acaf6e9a894a7396`. Fresh follow-up independently inspected source and retained15/15geometry results.

Coordinator rerun of the complete relevant rendering/geometry/private-path selection passed94/94 in59s, 0 build warnings/errors (`artifacts/brief-01/step2-fixed-test.log`, `step2-results/step2-fixed.trx`). Both orientations of mixed square hollow native pixels pass; crossing, alpha, water and shape scenes are retained under `step2/`. `scripts/render-review.py artifacts/brief-01/step2 --before artifacts/brief-01/before` generated the report. These tests also pass all review01 authority/lifetime/budget controls. Current source still needs fresh-publish service verification for changed SQL/lifecycle: `mise run test:integration -- --logger 'trx;LogFileName=step2-integration.trx' --results-directory artifacts/brief-01/step2-results` running, log `step2-integration.log`.

The synthetic transport/geometry asset is now uniformly RGB84 at every texel/mip (`solid-gray84.jp2`), preserving exact service geometry assertions when later texture detail arrives. Gradient/source-area tests retain separate nonuniform assets. Updated fixture corpus has15JP2 images; generator output and manifest are deterministic with recorded codec versions. No live data or operator directories are used.

Next: finish service verification and create a checkpoint commit containing ADR0024/25/26 with implementation/index/supersession. Then release step3/4 streak under the written texture contract and decoder evidence. No pushes/publication.

### Checkpoint commit and host-visible integration retry

Created `bc87159` on `brief/01-shape-approximation`: visibility/store/parametric implementation, ADR0024–26/index/0003 supersession, source/review records and deterministic later-stage fixture corpus. No push/publication. `.vscode/` remains untracked and untouched.

First full fresh-publish integration attempt ran28 tests:22passed/6failed (`step2-integration.log`). Docker Desktop29.9.3 cannot bind-mount the host's `/tmp` namespace (five failures explicitly report missing `/tmp/anax-db-test-*`; health test cannot reach its child process). This is an environment failure before isolated published applications can run; not a passing runtime check. An owned bind probe under repository `artifacts/brief-01/tmp` successfully read a token through the pinned runtime image, proving that path is shared.

Retry exports committed `bc87159` to ignored `artifacts/brief-01/checkpoint-source` to prevent in-flight texture edits changing candidate identity, then runs:
`TMPDIR="$PWD/artifacts/brief-01/tmp" HalcyonLibraryRoot="$PWD/artifacts/vendor/halcyon/captured-02" HalcyonSnapshotId=14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9 ANAX_RENDER_REVIEW_DIR="$PWD/artifacts/brief-01/step2" mise exec -- python3 artifacts/brief-01/checkpoint-source/eng/test-integration.py --logger 'trx;LogFileName=step2-integration-hostvisible.trx' --results-directory "$PWD/artifacts/brief-01/step2-results"`. Log `step2-integration-hostvisible.log`. This is the repository integration runner against the committed export, with owned disposable publish/services and explicit trusted snapshot. Result pending.

Step3 worker released after geometry/native/DB contracts and reviews passed; final service acceptance remains provisional. It starts with independent owned decoder fixes. [Decode evidence](brief-01-decode-evidence.md) reproduces CoreJ2K Skia pooled backing alias, Halcyon Copy loss of RGB under alpha0, and reduced-wavelet hidden-picture130.5 versus exactarea128. Direct bounded full-res component extraction with deterministic disposal is selected, with actual per-call decoder limits/cancellation. No Halcyon/viewer files are modified.

### Service verification completed for visibility/store/parametric checkpoint

Host-visible retry reached every process:26/28passed, with two fixture assumptions exposed. NotificationPrim used an unresolvable legacy texture and therefore correctly painted nothing under omit-if-uncertain; changed it to the real WHIP asset with red tint. New restart test stopped WHIP but left its eagerly connecting legacy connector configured; changed the second-process config to no upstreams before stopping the owned server. No raw storage or upstream can now satisfy reads, so identical output verifies processed reuse without claiming the connector can start offline. These are fixture fixes, not production changes.

Rerunning the same exported `bc87159` source with exactly those two test-file updates through `eng/test-integration.py`, explicit trusted snapshot and host-visibleTMPDIR passed28/28 in1m47s (runner141.3s). Evidence `artifacts/brief-01/step2-integration-fixed.log`, `step2-results/step2-integration-fixed.trx`. This verifies fresh Linuxx64 published processes, real MySQL/WHIP, all notification/movement/removal/concurrency/atomic-output cases, corrupt/miss/outage recovery, and new restart/no-upstream/private-store/authoritative-cleanup/offline-retention case. All earlier visibility/store/parametric stages are now verified for this checkpoint. Later renderer stages must rerun affected checks and final integrated verification.

Docker Desktop binds are fixed operationally by selecting an owned sharedTMPDIR, documented in integration-tests.md; no daemon/global setting was changed and no unrelated containers/data were removed. The first environment failure and second fixture failures remain recorded separately from the successful final run.
