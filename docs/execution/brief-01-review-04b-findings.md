# Review 04b findings: step 4 sculpts

Reviewer: fresh context, review only (no build, no test run, no edits outside this file). Candidate:
HEAD 4b08a7b plus index plus working tree as found on 2026-11-18 07:32 PST. Viewer evidence:
`../viewers/phoenix-firestorm` at f0d759899192a4e33269a879aae299b4f1a7c76b (read-only). Scratch
experiments (outside the repository): `/tmp/claude-1000/-home-kf6kjg-develop-dev-halcyon-Anaximander2/61b1df50-b444-41f7-9348-77676497ac4e/scratchpad/r04b/{probes.py,cnt.c,grid.c}`.

Verdict: no High findings. The sculpt semantics reproduce the pinned viewer for the supported
domain, and every orientation/winding claim I re-derived holds. Two Medium findings are real
(a cancellation race in the shared flight, and the raster budget now being reachable by ordinary
sculpt-heavy regions), one Medium is a configuration bypass (decoder limit), the rest are Low or Info.

## Summary table

| ID | Severity | Where | One line |
| --- | --- | --- | --- |
| F1 | Medium | Geometry/AssetGeometryCache.cs:84-89, 55 | Last-waiter cancel runs outside the lock: a caller that joins in the gap gets a spurious OperationCanceledException |
| F2 | Medium | Renderers/OBBRenderer/OBBRenderer.cs:326, SurfaceRasterizer.cs:78 | About 1,000 mid-size sculpts exhaust the 262,144-triangle budget and abort the whole tile; no adaptive detail, no test |
| F3 | Medium | Texture/TextureCache.Sculpt.cs:124-125, 187 | Hard-coded sculpt decoder limit 2 is additional to the operator's MaxConcurrentTextureDecodes |
| F4 | Low-Med | UnitTests fixtures, TextureCache.Sculpt.cs:217-243 | No sculpt test uses a bare J2C codestream, a 3-component map or a lossy map; all 9 sculpt fixtures are 4-component lossless JP2 |
| F5 | Low | Geometry/SculptMesher.cs:50 | Viewer yields s+2 path points (float accumulation) for some non-square map sizes; mesher assumes s+1 |
| F6 | Low | OBBRenderer.cs:294 | Sculpt prim's own path/profile parameters (path curve, cuts, hollow, twist, taper) are ignored; viewer uses them |
| F7 | Low | SculptMesher.cs:99-108 | Area gate runs on the coarse 16-side grid, not the viewer's grid; the >384 branch has no test |
| F8 | Low | OBBRenderer.cs:300 vs 312 | Cheap omissions (TE validity, face-0 invisibility) happen after the asset read/decode; failures not negative-cached within a render |
| F9 | Low | SculptRenderTests.cs:353, 522-532, 562 | Timing-dependent tests (100 ms deadline with cold decode, unbounded poll, 50 ms negative wait) |
| F10 | Low | UnitTests (gaps) | No oracle for seam/pole normals, non-power-of-two grids, planar TE on sculpts, partial raw codestream sculpt, or the F1 race |
| F11 | Info | process | trx predates two candidate files; stale comment; fixture manifest README hash stale; ADR for step 4 not yet written |
| F12 | Info | GeometryCodec | Sound; wiring conditions listed |

## What I examined and found sound

Viewer semantics, each checked against the pinned source (not against the worker's report):

- `sculptGenerateMapVertices` (llvolume.cpp 3031-3115): integer samples `(U32)((F32)t/(size-1)*(F32)dim)`,
  pole pinch at raw `y==0` and `y==height` to `width/2`, row wrap only for torus (else clamp to
  `height-1`), column wrap for sphere/torus/cylinder, clamp for plane, mirror negates X, reverse
  horizontal = mirror XOR invert. `SculptMesher.Build` lines 67-96 match line for line, including the
  order of the pinch and wrap tests and float32 truncation. I re-implemented the sampling independently
  in Python with explicit float32 rounding and compared it with all 112 `topology_grid9_probes` in
  `tests/fixtures/brief01/expected.json`: 112/112 agree (`probes.py`).
- `sculpt_rgb_to_vector` (2873-2884): `byte * (1/255) - 0.5`, alpha ignored. Matches (SculptMesher.cs:90-92).
- `sculpt_calc_mesh_resolution` (3152-3183) and `sculpt_sides` (3126-3144): the mesher's 16-side cap is
  exactly the viewer's SCULPT_REZ_3 level (detail in (2,3]), so the grid formula is the viewer's, evaluated at
  one fixed medium detail. The (s+1) x (t+1) point count is correct for power-of-two squares (see F5 for the
  exceptions). Rows are the path (s, sampled along y) and columns the profile (t, sampled along x): correct,
  and `GridSize(4096,1024)=(9,33)` is consistent with that.
- `createSide` (6502-6850): quad pattern (BL,TR,TL),(BL,BR,TR) (6700-6706); triangle normal
  `(p0-p1)x(p0-p2)` which equals the CCW normal; the "even out" extra contribution goes to `idx[1]` on even
  triangles and `idx[2]` on odd ones (`switch (i%2+1)`); sculpt stitching order pole average, then X wrap,
  then Y wrap (6949-7007). The mesher reproduces all of it (SculptMesher.cs:112-142). Viewer UV is
  `ss = profile texT` (reversed to `1-ss` for reverse-horizontal) and `tt = path texT` from the bottom row;
  the mesher's `u`, and `v = 1 - row/(rows-1)` for image-row V, are the same mapping.
- Row orientation, the highest-stakes decision (it decides inside-out versus outward): llimagej2coj.cpp
  251-296 copies component rows from `height-1` down to 0 into raw rows 0..height-1, and KDU uses
  `change_appearance(false,true,false)` (llimagej2ckdu.cpp 449), so viewer row 0 is the bottom image row.
  The worker's flip (`imageRow = height - 1 - y`, SculptMesher.cs:87) is right. Independent cross-check not
  in the worker's evidence: Halcyon's own `src/Halcyon.Physics/Meshing/Meshmerizer/SculptMesh.cs` viewerMode
  uses top-first rows with faces `(p1,p3,p4),(p1,p4,p2)` for the non-inverted case; mapping p1/p2 to the row
  above and p3/p4 to the row below, that is exactly the same facing, relative to the displayed image, as the
  viewer's bottom-first rows with (BL,TR,TL),(BL,BR,TR). Invert reverses the winding in both; Halcyon handles
  mirror by toggling invert (equivalent parity to the viewer's reversal plus X negation).
- Winding and culling: the renderer's cull is `ZOfCrossDiff <= 0` (OBBRenderer.cs:319), i.e. keep
  triangles whose projected normal points up. The viewer enables GL_CULL_FACE for the opaque and alpha pools
  (pipeline.cpp 573, 4542; lldrawpoolalpha.cpp 419 disables it only for particles) with the default CCW front
  face (no `glFrontFace` anywhere), and the createSide normal is the CCW normal of the index order. For a
  top-down orthographic view "front-facing" is exactly "normal.z > 0", so a triangle culled here is one the
  viewer also does not draw from above. Default plane, cylinder and torus being inside-out for the synthetic
  fixtures is a property of those maps under that winding, not a mirrored axis: I found no sculpt type, flag
  or axis that is mirrored or rotated against the viewer.
- Omit-instead-of-placeholder: the viewer's placeholder is a 0.3-radius sphere (3001-3028) when the area gate
  fails, the map has fewer than 3 components, or the asset is missing. Omitting is consistent with "omit if
  uncertain" and with ADR 0024. The 16-side cap is the viewer's own mid LOD, not an invention. Seam normals
  being viewer-faithful is defensible, not just aesthetic: planar texture mapping consumes the normals
  (llface.cpp 91-125, 1962-1981, with normalization at llvolume.cpp 6345) and FaceTextureSampler.cs:44-55
  reads `vertex.Normal` for the planar axis choice, so the doubled-corner and pole/seam sums can change which
  axis planar mapping picks.
- GeometryCodec (details under F12), the bounding-sphere skip, the transform path and memory ownership: see
  sections below.

Renderer integration:

- Bounding-sphere skip (OBBRenderer.cs:298-299): sculpt coordinates are `byte/255-0.5`, so every
  component is within [-0.5, 0.5] and `|p * scale| <= 0.5 * |scale|`; rotation preserves length, and the
  skip uses the same `<= 0` / `>= 256` boundary as the exact check at line 311, after the root-offset `pos`.
  It cannot skip a prim that the exact bounds check would have drawn (float rounding aside, which is
  sub-micro-metre and only at an exact tangent). Non-finite scale is already rejected at line 276.
- Transform: sculpt and parametric prims share the same `(p * Scale) * rot + pos` expression (line 306),
  same altitude filter, same root-offset handling, same face-0 TE, same sampler call. Sculpt TE face is 0 and
  the viewer's sculpt volume has one face.
- Ownership: `GeometryMesh` is `ImmutableArray`-backed; the renderer copies positions into a fresh array per
  prim; the decoded RGBA `byte[]` is private to one flight and dies after `Build`. The cache holds at most 256
  meshes, each at most 325 vertices x 32 B plus 512 triangles x 16 B, about 19 KB, so about 5 MB.

Persistence and disposal:

- Raw persistence happens only after a successful decode and only while a live waiter exists
  (TextureCache.Sculpt.cs:199-202, same rule as TextureCache.cs:112-114). The AssetGeometryCache flight token is
  cancelled synchronously when its last waiter leaves, so a cancelled render cannot authorize persistence.
- Dispose: `DrainSculptsAsync` snapshots flights under `_gate`; new flights throw ObjectDisposedException once
  `_disposal` is set (both under `_gate`); `Monitor` re-entrancy covers the synchronous prefix of
  `FinishDisposalAsync`; `_sculptDecoders` is independent of `_decoders` so there is no wait cycle; double
  dispose returns the same task; the sculpt flights end in a bounded time through the stop token. I found no
  race or deadlock here.
- `_sculptDecoders.WaitAsync(ct)` is outside the try/finally that releases it, so a cancelled wait cannot
  over-release.

## Findings

### F1 Medium: a live caller can receive a spurious OperationCanceledException

- Path: `Source/Anaximander/Geometry/AssetGeometryCache.cs:84-89` (`Leave`), joiner test at line 55.
- Requirement (assignment, packet Q2): "shared in-flight flights ... last waiter cancels"; "a concurrent caller
  keeps it alive". `Leave` decrements `Live` under `_gate` but calls `Cancellation.Cancel()` after leaving the lock.
- Evidence: interleaving A: `lock { --Live == 0 }` (Live 0) ... B: `lock { flight found; IsCancellationRequested is
  still false; ++Live }` joins ... A: `Cancel()`. B now awaits a flight whose token is cancelled; the flight
  faults with OperationCanceledException from `_loadMap`, and B's `WaitAsync(B.token)` rethrows it although
  B's token was never cancelled. In production the trigger is a render timeout or shutdown on one region while a
  different region's render requests the same sculpt asset at that instant (sculpt assets are shared widely).
  Callers treat a non-shutdown OperationCanceledException as a render failure (Program.cs:68 only maps it to
  exit 130 when `_renderStop` is requested), so the second region loses a tile update. Probability is low; the
  contract violation is real, and no test touches it (`ConcurrentCallersShare...` cancels while all others
  are demonstrably alive, never in the zero-crossing window).
- Suggested check: mark the flight abandoned and remove it from `_flights` inside the same `lock` that drives
  `Live` to 0 (joiners then test an `Abandoned` flag under the lock instead of `IsCancellationRequested`),
  then cancel outside the lock. Add a deterministic test with a hook or a barrier inside `Leave`, or a stress
  test (many tasks alternately joining and cancelling one reference; assert a caller whose token is not
  cancelled never sees OperationCanceledException).

### F2 Medium: sculpt-heavy regions abort the tile through the raster budget

- Path: `OBBRenderer.cs:326` feeding `SurfaceRasterizer.cs:77-78` (`MaxTriangles = 262_144`).
- Requirement: assignment worker risk list; ADR 0024 "whole-tile work exhaustion aborts publication" (so this
  is designed behavior, but it is newly reachable by ordinary content).
- Evidence: a 17x17 sphere/plane has up to 512 triangles, about half of them up-facing; the budget is
  reached by roughly 800-1,000 sculpts that intersect the tile (plus parametric prims). Before step 4 sculpts
  were omitted, so this limit was not reachable by sculpts. Regions with thousands of sculpt prims (trees,
  clutter) exist; one over-budget region then produces no tile at all, repeatedly, instead of a coarser one.
  There is no test with more than a handful of sculpts, and no measurement is in the execution record.
- Suggested check: render a synthetic region with 1,500 small sculpts (one shared asset) and record outcome and
  time. Owner decision, in the viewer's own spirit: select the side count per prim from its projected pixel
  footprint (SculptMesher already has the grid formula; sides 6/8/16 are the viewer's levels), so small sculpts
  cost 36-128 triangles. If instead fail-closed is intended, say so in the ADR and cover it with a test.
  Note the renderer also awaits every asset serially (OBBRenderer.cs:300), so wall time grows with the number
  of distinct sculpt assets even before the budget is reached.

### F3 Medium: sculpt decode concurrency bypasses the configured limit

- Path: `TextureCache.Sculpt.cs:124-125` (`SculptDecoders = 2`) and 187; limit configured at Program.cs:132-135
  (`MaxConcurrentTextureDecodes`).
- Requirement: assignment "mirror the existing machinery"; operator control of memory (each decode may use
  up to `Jpeg2000Preflight.MaximumDecodeBytes` = 192 MiB, Jpeg2000Preflight.cs:39).
- Evidence: texture decodes are bounded by `_decoders` (default 4) and sculpt decodes by a second semaphore of
  2, so concurrent decodes can reach configured + 2 and an operator who lowered the limit to 1 for memory
  still gets up to 3. The two pools also do not share fairness.
- Suggested check: share `_decoders`, or size `_sculptDecoders` as `Math.Min(2, maxDecoders)` and document the
  worst case; add a test that counts concurrent decodes across both entry points. Because a sculpt map only
  needs at most 17x17 samples (up to 65x5 for extreme aspect ratios), also consider whether a smaller
  per-sculpt memory budget than the texture one is acceptable (the viewer itself samples reduced discard levels).

### F4 Low-Medium: sculpt pipeline never exercised with production-shaped maps

- Path: all of `UnitTests/Rendering/SculptRenderTests.cs`; code under test
  `TextureCache.Sculpt.cs:217-243` (`HasSculptMapShape`).
- Requirement: packet Q2 "1/2-component maps"; Q4 independent oracles.
- Evidence: every fixture in `tests/fixtures/brief01/sculpts/` is 4-component, reversible, JP2-wrapped (I read
  the SIZ Csiz of all 15 JP2s: all 4). Untested through the sculpt path: (a) a bare J2C codestream, the format
  Second Life/Halcyon texture assets are normally stored in; this is the `start = 0` branch of
  `HasSculptMapShape` (line 221) and the decoder's raw branch; (b) 3-component RGB, the most common sculpt map
  (`components is 3 or 4`, line 243, and the alpha=255 fill); (c) irreversible 9/7 lossy encodings with ICT, which
  change coordinate bytes by small amounts and are what most real sculpt maps are. The "N components" omission
  tests only patch the SIZ field of a valid stream, they do not prove a real 3-component map renders.
- Suggested check: generate (Pillow, CC0 content) the plane map as raw J2C RGB 3-component lossless, JP2 RGB
  3-component, and a lossy variant; assert the mesher positions equal the lossless positions within the
  decoder's declared tolerance, and add a sculpt-level case for a raw codestream with a truncated tail that
  pins ADR 0028 behavior for coordinate data (a partial decode yields concealed coordinates; whether the
  sculpt should then be omitted needs an owner decision since ADR 0028's rationale speaks about color).

### F5 Low: viewer path size is not always (sides + 1) rows

- Path: `Geometry/SculptMesher.cs:50` (`return (s + 1, t + 1)`).
- Requirement: Q1 `sculpt_sides`/`createSide` grid; assignment "verify yourself".
- Evidence: `LLPath::genNGon` (llvolume.cpp 1420-1466) quantizes `t = ((S32)(t*sides))/(F32)sides` and then
  loops `while (t < end)` with a float accumulator before a final end point. Emulating that in compiled C with
  float32 (`cnt.c`, `grid.c`; gcc -O0 -ffp-contract=off, so confidence is moderate because the pinned build's
  compiler flags are not reproduced) gives s+2 path points for s in {12, 19, 23, 27, 28, 31, 33, ...}. The
  profile direction is s+1 for every side count below 124 (which covers the grid's t). Map sizes where this
  changes the viewer's row count at the 16-side level (all other sizes are unaffected, including every
  power-of-two square): 8x24, 8x96, 16x24, 24x24, 24x48, 24x64, 32x24, 32x48, 32x64 (rows 25 vs 24), 32x96,
  48x96, 48x128, 64x96, 64x128 (25 vs 24), 96x256, 128x256, 256x512, 512x1024, 1024x2048. The extra row is a
  near-duplicate of the last row, but the viewer then samples `y = row/(sizeS-1)*height` with sizeS one larger,
  so every interior sample row moves slightly.
- Impact: coarse geometry only, a one-row sampling difference on 1:2 maps, never an orientation or winding
  difference. Acceptable under "coarse"; it should be a documented known difference.
- Suggested check: either record it in the ADR as accepted, or emulate the path count in `GridSize` with a
  float32 loop identical to the viewer's and add a test against the table above.

### F6 Low: the prim's own path/profile parameters are ignored for sculpts

- Path: `OBBRenderer.cs:294` (`prim.Shape.PCode != 9` is the only shape check).
- Requirement: omit if uncertain.
- Evidence: the viewer generates the sculpt volume from the object's real params
  (`LLVOVolume::setVolume`, llvovolume.cpp 1109-1245; `sculpt()` calls `mPathp->generate(mParams.getPathParams(), ...)`
  and `mProfilep->generate(...)`, llvolume.cpp 3201-3202). The number of grid points, the UV range
  (`profile[..][2]`, `path texT`), and extra cap faces depend on them: `LLPath::generate` only honors
  `sculpt_size` for `LL_PCODE_PATH_CIRCLE` (line 1622) and gives a two-point path for LINE; a nonzero hollow
  doubles the profile point count (line 794); cut, taper, skew or radius offset open the path and add cap
  faces. A sculpt prim that carries stale non-default shape fields therefore does not look like a
  plain sculpt in the viewer. The mesher assumes a default circle/circle volume.
- Suggested check: run a read-only census of sculpt prims in a real or captured snapshot (PathCurve,
  ProfileCurve, cuts, hollow, twist, taper) to see whether non-default values occur. If they do, omit sculpts
  with non-default shape fields (cheap, conservative) or implement them; if they do not, record the
  assumption in the ADR. Add a render test either way.

### F7 Low: area gate uses a different grid, and its upper bound is untested

- Path: `SculptMesher.cs:99-108`; tests `SculptMeshTests.cs:325-341`.
- Requirement: Q1 area gate.
- Evidence: the gate (viewer 3223-3243, applied when detail > 1) is computed on the viewer's mesh. Here it is
  computed on the 17x17 grid. For smooth maps the difference is negligible. For noisy or hostile maps the
  viewer's finer grid can fall above 384 (placeholder) while the coarser grid stays below it, or the reverse,
  so we may draw geometry the viewer replaces. The tests cover only the lower bound (constant and tiny maps);
  `MaximumArea` and the `IsFinite` branch have no test (grep found none).
- Suggested check: add a high-frequency noise map whose 16-side area exceeds 384 and assert omission, and a
  map just inside and just outside 0.002 at the 16-side grid. Document that the gate is evaluated on the
  coarse grid.

### F8 Low: cheap omissions after the expensive load; no per-render negative memo

- Path: `OBBRenderer.cs:300` (asset load) before `HasValidTextureEntry` (312) and before
  `GetFaceTextureAsync` decides face 0 is invisible (invisiprim, alpha 0, unusable texture).
- Evidence: an invisible or malformed-TE sculpt still reads and decodes its map. Failure results
  (missing, undecodable, gate-rejected) are by design never memoized, but within one render N prims sharing a
  missing/bad map issue N sequential reads (legacy connector upstream fallbacks make a miss expensive) because
  flights only coalesce concurrent callers and the renderer awaits serially.
- Suggested check: test TE validity and face-0 visibility before the asset load (the face sampler is cheap
  and already cached per face); optionally keep a per-render (not per-process) set of failed sculpt references.
  Count reads in a test with 50 prims on one missing asset.

### F9 Low: timing-dependent tests

- `SculptRenderTests.cs:522-532` (`ReadDeadlineSurfacesAsTimeoutAndIsNotMemoized`): the second call must read
  and decode within `readTimeout: 100 ms`, which includes a cold CoreJ2K path when the test is run alone or in a
  small filter, so a slow CI machine can time out the success leg.
- `SculptRenderTests.cs:353`: `while (cache.PendingSculptCount == 0) await Task.Delay(5);` has no bound, so a
  regression that never starts the flight hangs the run instead of failing.
- `SculptRenderTests.cs:562` (`await Task.Delay(50)` then `persisted == 0`) is a negative check that passes
  vacuously for any persistence that happens later than 50 ms; `Eventually` (400 x 10 ms) is bounded and fine.
- Suggested check: give the deadline test a larger deadline for the success leg (e.g. swap the reader to a
  fast one after the first call by a separate TextureCache option), bound the poll with a timeout assertion,
  and replace the 50 ms wait by awaiting the abandoned reader's own completion signal.

### F10 Low: test gaps (oracle quality)

What is independent and good: the 112 fixture probes (I re-derived them, see above), the PNG companion decode
(Skia, not the JP2 codec), the closed-form plane (`AxisColumns`/`AxisRows` with the generator's texture formula),
the ellipse/annulus pixel checks, and the facing-up variants. The mutation results quoted in the report are
plausible for the geometry tests. Gaps:

1. All orientation, wrap and pole oracles share one reading of the viewer (restated integer rules in
   `ViewerSource`, the generator's probes, the facing tables). My Python rederivation and the Halcyon
   `SculptMesh` cross-check support them, but no test uses a real-world sculpt map with a known viewer
   appearance; the fixtures were built so that the sphere faces outward under the chosen rows. Recommend adding
   one checked-in, license-clean real sculpt (or a published reference render) as an independent orientation anchor.
2. No oracle for normals beyond the sign of facing: the doubled-corner quirk, pole averaging and seam sums
   have no expected values, and planar TE mapping on a sculpt (which depends on them) has no render test.
   `SphereFixtureFrontFacesOutward...` and `PlaneFrontFace...` would pass with any normal pointing the right way.
3. Float32 truncation is only exercised where the arithmetic is exact (16x16 map, 8 sides; 32x32, 16 sides).
   No oracle for non-power-of-two grids such as 11x23 (64x32) where the truncation rule matters (the probes
   in `topology_grid9_probes` are power-of-two).
4. `MaximumArea` branch, non-finite area and the `float.IsFinite(length)` return are untested (F7).
5. No TE variants on sculpts (repeat/offset/rotation, planar mapping, translucent tint, water interaction);
   the pipeline is shared with parametric prims, but sculpt UV is reversed for mirror/invert and sculpts produce
   many overlapping translucent layers (MaxTranslucentLayers = 16) which no sculpt test reaches.
6. The F1 window, F4 formats and F5 row counts have no tests (listed there).
7. `GridSizeFollowsViewerResolutionFormulaWithBoundedSides` and the bound tests assert the code's own
   contract (rows x columns <= 330), not the viewer's; the "330/660" in the report is a loose bound (the actual
   maxima are 325 vertices and 512 triangles).

### F11 Info: process and record

- The trx `artifacts/brief-01/verify/after-0028.trx` is genuine: 383/383 passed, 0 failed; by test class
  `SculptMeshTests` 54 + `SculptRenderTests` 36 + `SculptCacheTests` 11 + `GeometryCodecTests` 9 = 110
  (matches the 110/110 claim). But it finished at 07:24:54 and two candidate files were written afterwards, both
  at 07:25:29: `Source/Anaximander/Texture/TextureCache.Sculpt.cs` and `Source/UnitTests/Rendering/SculptRenderTests.cs`.
  The trx therefore does not certify their final bytes. I reviewed the current text and did not run anything;
  re-run the sculpt filter before accepting.
- `TextureCache.Sculpt.cs:131-135` says `DisposeAsync` "does not yet await" the sculpt loads, but
  TextureCache.cs:151 now awaits `DrainSculptsAsync`. Stale comment.
- `tests/fixtures/brief01/manifest.json` records README.md sha256 `9cf2eee2...b897`; the current README hashes
  to `691b624a...dcda23e` (README edited 07:23, after the manifest at 23:02). Only README mismatches among
  59 manifest entries; no test verifies the manifest. Regenerating or updating the entry keeps the "hashes every
  artifact" claim true.
- AGENTS.md requires the ADR and index in the same commit as the implementation. No sculpt ADR exists yet
  (0029 is reserved in brief-01.md), and ADR 0026 line 58 still says sculpt references are omitted. Needed
  before commit; also state the 16-side cap, omit-not-placeholder, F5/F6/F7 differences, F2 policy.
- Viewer detail for the record: ExtraParams reads type as `byte & 0x3f` (ExtraParams.cs:25). Types 6 and 7
  with the flag bits, and set reserved bits 0x08-0x38, are omitted here; the viewer substitutes the default
  sculpt texture with a sphere. Type 0 with a record omits the whole prim here (ExtraParams returns false),
  whereas the viewer would draw a plain parametric volume. Pre-existing behavior in a step 2 file, defensible
  as omit-if-uncertain, not a step 4 defect.
- The viewer applies the sculpt at whatever discard level its raw image reaches (llvovolume.cpp 1314-1396), so
  its own grid varies with decode level; full-resolution integer sampling here is a deliberate fixed choice.

### F12 Info: GeometryCodec readiness for wiring

Sound as written: validates magic, exact version, reserved zero, counts against the caller's limits and
against the byte length (`>=` then `==`, so truncation and trailing bytes are both rejected) before allocating
any builder, uses explicit little-endian reads/writes (no `MemoryMarshal`), checks every index, face range,
NaN/Infinity (so every float bit pattern with an exponent of all ones), position bound and normal bound, and
`TryDecode` converts only InvalidDataException (programmer limit errors still throw). `GeometryLimits.Default`
covers sculpts (max 325 vertices, 512 triangles) and the largest parametric mesh (the 24,576-vertex test).
Round trip is exact bitwise. Conditions for wiring, none are defects today:

1. Bump the processor version in the same change; the encoded form does not carry the mesher algorithm version,
   so any later change to `SculptMesher` semantics (F5/F6/F7) must also bump it or stale meshes will be served.
2. The store key must include asset id, type, mirror and invert (the in-memory key does), and failure results
   must never be written.
3. Decode accepts zero-length normals and unreferenced vertices; harmless for the renderer but not a canonical
   form, so do not compare bytes for equality across versions.
4. `MaximumFace` is 63 in `Default`; the parametric mesher only emits 0..31 and sculpts only 0; step 5 must
   pass its own limits.
5. Until it is wired, every process start re-reads and re-decodes each sculpt asset (nothing offline or
   restart-stable), which is a throughput and availability difference from the texture path's processed store.

## Answers to the packet questions, condensed

1. Semantics: reproduced for types 1-4 and all flag combinations; no mirrored or rotated axis; winding and
   top-down cull equal the viewer's visible set (viewer culls back faces for opaque and alpha pools). Grid cap
   16, omit-instead-of-placeholder and viewer-faithful seam normals are defensible; the exceptions are F5-F7.
2. Fault/omission: type 5, non-prim PCode, wrong asset type, 1/2 components, tiny/huge maps and bad ExtraParams
   are omitted without reading where possible; no box fallback; null results are not cached; transport errors
   throw and fail the tile (consistent with ADR 0024). Cancellation: persistence authority and disposal are
   right; F1 is the exception. Partial raw decodes now succeed per ADR 0028; no sculpt test pins that (F4).
3. Renderer: skip, transform and face-0 sampling are sound; budget (F2), cheap-omission ordering (F8), shape
   parameters (F6). Codec ready with the F12 conditions.
4. Tests: strong geometric oracles; gaps in F4, F9, F10.
