# Review 05a findings: step 5a mesh assets (high-LOD parser, simplifier, cache, renderer branch)

Fresh-context adversarial review of the frozen snapshot `artifacts/brief-01/step5a-source` (git tree
`984b8a3f7f03289abc81dfdab2fc90217f0c3684`). All `path:line` references are inside that snapshot, relative to
`Source/Anaximander/` unless stated. Reviewer wrote only this file. Nothing was built or run inside the repository.
Scratch experiments live outside it, in
`/tmp/claude-1000/-home-kf6kjg-develop-dev-halcyon-Anaximander2/61b1df50-b444-41f7-9348-77676497ac4e/scratchpad/r05a/h`
(a private harness that compiles copies of `MeshLimits`, `MeshLlsdReader`, `MeshAssetParser`, `MeshSimplifier`,
`MeshGeometryBuilder`, `GeometryCodec` with stub vector types; `Program.cs`, `Fuzz.cs`, `T2.cs`..`T5.cs`; two
env-var hooks were added to the scratch copy of the simplifier only, for measurement).

Claimed result check: `artifacts/brief-01/verify/after-5a.trx` summary is total 536, passed 536, failed 0, error 0.
Matches the claim. Worker mutation log `artifacts/brief-01/step5a/mutation.log` shows 7 of 38 mutants survive (see Q6).

## Summary table

| # | Severity | Location | One line |
| --- | --- | --- | --- |
| F1 | High | Geometry/MeshSimplifier.cs:585,595-603 (budget at 516,558,571,580) | Simplifier work is not bounded by its budgets: a within-limits planar mesh with one high-valence hub burns about 18 s of CPU in one decoder slot (measured); budget not exhausted, deadline/RenderTimeout then fails the tile. |
| F2 | High | Geometry/MeshSimplifier.cs:113-157; Renderers/SurfaceRasterizer.cs:12,77-78; Renderers/OBBRenderer/OBBRenderer.cs:307 | Curved or boundary-heavy meshes are not degraded by footprint (kept at up to 8192 triangles regardless of size); about 64 to 500 such prims exceed the 262,144 raster budget and abort the whole tile. Decision 2 of the assignment is met only for easily collapsible planar meshes. |
| F3 | Medium | Texture/TextureCache.Mesh.cs:84-100; Geometry/AssetGeometryCache.cs:201-230; Renderers/OBBRenderer/OBBRenderer.cs:307 | Omitted-but-valid meshes (rigged, over-cap curved, unsupported) are never negatively cached even inside one render and never persisted: N identical prims cause N upstream reads, N parses and N Warn logs, serially, against a 120 s render timeout. |
| F4 | Medium | Geometry/MeshSimplifier.cs:156-157; MeshLimits.cs:69-70 | Whole class of ordinary content is omitted wholesale: any curved mesh over 8192 triangles or 16384 vertices after cleanup. Contract-consistent but should be reported to the owner as a coverage limit. |
| F5 | Low | Geometry/MeshAssetParser.cs:283-286,299-306 | Viewer draws the rest of the mesh when a face has an empty TriangleList and treats empty Normal/TexCoord0 as absent; implementation omits the whole prim (verified). |
| F6 | Low | Geometry/MeshLlsdReader.cs:206-223; MeshAssetParser.cs:100-101,119-123 | Header leniency/strictness differs from viewer in both directions (marker variants and extra whitespace accepted; real-typed offset/size rejected; real-typed version not checked). |
| F7 | Low | Tests (MeshSimplifierTests, MeshParserTests) | Surviving mutants hide untested guards: ring winding, normal equality, paired orientation guards, one decode cancellation site. |
| F8 | Low | Texture/TextureCache.Mesh.cs:104-108 | `catch (Exception) when not OCE/OOM` is safe for cancellation/OOM/IO, but turns any internal defect into a Warn-level omission retried forever; no fuzz test asserts it never fires. |
| F9 | Low | Geometry/AssetGeometryCache.cs:124,143 | LRU is count-bounded (256) not byte-bounded; 4 detail keys per asset; worst about 168 MB of meshes plus about 100 MB transient per decoder slot. |
| F10 | Info | Texture/TextureCache.Mesh.cs:51-72 | When every waiter leaves, the shared flight is not cancelled and its mesh result is then discarded (there is no TextureCache mesh memory), so abandoned work holds a decoder slot to completion. |
| F11 | Info | various | Deliberate or conservative deviations from the viewer, listed so the owner can confirm (domain bound, rigged, more than 8 slots, duplicate keys). |
| F12 | Info | Geometry/MeshGeometryBuilder.cs:27-33; Renderers/OBBRenderer/OBBRenderer.cs:383-394 | All-or-nothing normals per face; duplicated invisibility predicate. |

## Findings

### F1 (High) Simplifier real work is super-linear and unaccounted: CPU exhaustion within every limit

- Location: `Geometry/MeshSimplifier.cs:595-603` (after each successful collapse, `foreach t in _incident[x]` for every
  ring vertex `x`, calling `Push`), plus `:584-585` (`List.Remove` over the incident lists of `u`, `w1`, `w2`). The budget
  charges are `:370,388` (setup), `:426` (one per successful push only), `:516,558,571,580` (per candidate, in terms of the
  collapsing vertex fan `d` and `u`'s valence). None charges the valence of a ring vertex.
- Requirement violated: contract "Add injected simplifier budgets ... bound difficult rejection workloads" and the
  assignment's "every limit checked inside the work; very large meshes degrade rather than abort the tile". The budgets are
  documented as bounds on work; they are not.
- Evidence (scratch harness, Release, this machine): one planar face, a hub vertex H with `V` neighbours on an inner ring
  and an outer ring (3V triangles, 2V+1 vertices), all inside the limits (V=32000 gives 96,000 triangles, 64,001
  vertices, one face). Every inner-ring vertex is interior, unlocked, valence about 5, so it is collapsible, and H is in
  every one of their rings.

  | V | triangles | Simplify time |
  | --- | --- | --- |
  | 2000 | 6,000 | 0.11 s |
  | 4000 | 12,000 | 0.37 s |
  | 8000 | 24,000 | 1.0 s |
  | 16000 | 48,000 | 4.3 s |
  | 32000 | 96,000 | 18.7 s |

  At V=32000 the run reported pops 65,632 of 524,288 and predicate steps 11.4 M of 16.7 M, collapses 31,217, budget
  not exhausted. Skipping only the re-push scan for ring vertices of valence above 64 (scratch hook) drops the same run to
  475 ms with identical collapse count, so about 18 of the 18.7 s are the unaccounted scan. The result is finally omitted
  (`LimitExceeded`), but only after the time was spent; a variant that ends within the caps is also constructible.
- Consequences: one hostile asset ties up one of at most four shared decoder slots (texture and sculpt decodes wait) for
  well over 15 s; two such faces, or a few distinct assets, exceed the 60 s read/decode deadline (`TimeoutException`
  fails the render, `TextureCache.Mesh.cs:120-122`) or the 120 s `RenderTimeoutSeconds`. Because failures are retried every
  render (spec), a single such asset permanently prevents a region tile from rendering. Cancellation does respond (checked
  every pop, `:492`), so the harm is bounded by those deadlines, not by the budget.
- Suggested check: add the hub fixture (a few lines: see scratch `Program.cs` `Hub`) to `MeshSimplifierTests` with an
  injected small step budget and assert wall time and `PredicateSteps` stay proportional; charge `Spend(valence)` for every
  incident list scanned or `Remove`d (or skip ring vertices whose valence exceeds `MaxLocalFan`, which cannot ever be
  collapsed and need no re-push), and add a per-mesh wall-clock or total-visited-incidences counter independent of
  predicate steps. Re-measure V=32000 and a two-face variant.

### F2 (High) Footprint detail cannot degrade curved or boundary-heavy meshes; raster budget aborts the whole tile

- Location: `Geometry/MeshSimplifier.cs:113-157` (collapses only planar patches; a mesh at or under the hard cap is kept
  whatever the footprint; target is advisory, `:155`), `Renderers/SurfaceRasterizer.cs:12,77-78` (`MaxTriangles = 262_144`
  counts front-facing, on-screen triangles; exceeding it throws `InvalidOperationException` which nothing catches, so the
  render fails), `Renderers/OBBRenderer/OBBRenderer.cs:307`.
- Requirement violated: assignment decision 2: "very large meshes degrade (simplify harder) rather than abort the tile,
  and a mesh that cannot be bounded is omitted". ADR 0029 pattern for sculpts guarantees at most 660 triangles per prim.
- Evidence: (a) a boundary-heavy planar grid cannot reach the small targets: scratch run of the 129x129 grid gives 536
  triangles at detail 0 and detail 1 (all 512 boundary vertices are locked; target 64), 1024 at detail 2, 8192 at detail 3.
  At 536 triangles about 489 on-screen prims exhaust the budget. (b) a curved mesh (no collapse possible) of N triangles
  under the cap is drawn at N triangles at any footprint; 8192 triangles (about 4096 front-facing) means about 64 prims
  abort the region. Real regions routinely hold hundreds of small curved meshes of 1k-8k triangles. (c)
  `ThousandsOfSmallMeshPrimsComplete...` (`UnitTests/Rendering/MeshRenderTests.cs:333-355`) only covers a 16x16 planar
  grid that collapses to the 64-triangle target; the mutation "footprint detail fixed to top" is killed only by that
  one planar test. No test covers curved or boundary-heavy meshes in volume.
- Suggested check: add a region test with, e.g., 400 copies of a curved 2000-triangle mesh (and of the 129 grid) at
  small footprint and require the tile to complete. Fix options consistent with the contract: an aggregate triangle budget
  in `DrawObjectsAsync` that omits further mesh prims once a safe fraction of 262,144 is committed (deterministic order),
  or omit non-reducible meshes whose triangle count exceeds a per-footprint allowance (for example, above the detail target times a small
  factor) instead of drawing them at full size; either must be deterministic and must not throw for the whole tile.

### F3 (Medium) Omitted meshes are not negatively cached within a render and never persisted: N prims cause N full retries

- Location: `Texture/TextureCache.Mesh.cs:84-100` (returns null before the persist at `:112-115`, so rejected assets never
  reach local storage and `SkipWrite` reads always go upstream), `Geometry/AssetGeometryCache.cs:201-230` (nulls and failures
  are not stored), `Renderers/OBBRenderer/OBBRenderer.cs:307` (sequential `await` per prim, so flights never overlap and
  nothing is shared).
- Requirement: "never cached as success, retried on later renders" is satisfied; but nothing limits retries within one
  render. A region with hundreds of copies of an omitted mesh (rigged, over the 8192-triangle cap, unsupported domain, a
  hostile or merely incompatible asset) re-reads the asset from the upstream, re-inflates, re-parses, re-attempts
  simplification and logs a Warn (`:94,99`) for every instance. Measured rejection of a 130k-triangle curved mesh in the
  harness is 120-150 ms and 68 MiB of allocation per attempt (a 20k-triangle one is proportionally less, but the read is
  extra), so 500 instances is tens of seconds before network latency.
- Suggested check: keep a per-render (not process) set of `(asset, detail)` that already produced a null so a later prim
  of the same render is skipped; the set is discarded with the render so nothing is memoized across renders. Add a test
  counting reads for 50 prims of one rejected asset (expects 1 read per render, still retried on the next render) and assert
  one Warn per asset per render.

### F4 (Medium) Coverage limit: all curved meshes above 8192 triangles are omitted

- Location: `Geometry/MeshSimplifier.cs:156-157`, `MeshLimits.cs:69-70`.
- The simplifier exactly preserves coverage and therefore collapses only planar patches. Typical furniture, vehicles,
  plants and avatars-as-objects have high LODs of 10k-100k triangles and are mostly curved, so they are omitted entirely,
  while smaller ones are drawn at full size (F2). This matches the proposed contract ("omit when output caps are unmet") but
  not its stated purpose, and it is the largest practical coverage gap of the stage. No real asset corpus exists to measure
  the fraction. Recommend the owner is told explicitly, and that a measured error-bounded decimator (or an
  outline-coverage hull from the exact projected silhouette, which the contract currently forbids) is a follow-up decision, not a silent limitation.

### F5 (Low) Viewer draws or tolerates what the implementation omits (verified in harness)

- `Geometry/MeshAssetParser.cs:283-286`: a slot without `NoGeometry` and with an empty or absent `TriangleList` makes the
  whole prim `Invalid`. Viewer (`llvolume.cpp` 2444-2448): `if (idx.empty() || face.mNumIndices < 3) { ... continue; }`, so
  the face is skipped and every other face draws. Harness: slot0 empty TriangleList + slot1 valid gives
  `Invalid: A face needs Position, TriangleList and PositionDomain.`
- `:299-306`: an empty (zero length) `Normal` or `TexCoord0` blob is `Invalid`; viewer `llvolume.cpp` 2502 and 2526 treat
  `norm.empty()` / `!tc.empty()` as absent (zero normals, zero UVs). Harness confirmed both rejections. No test pins either.
- All of these are fail-safe (omit) and rare; decide whether to follow the viewer (draw the rest / absent) and add tests.

### F6 (Low) Header and marker leniency differ from the viewer in both directions

- Viewer (`llmeshrepository.cpp` 1898-1945): only the exact string `<? LLSD/Binary ?>` plus exactly one following byte is
  skipped; everything else goes to the LLSD parser. Implementation (`MeshLlsdReader.cs:206-223`) also accepts
  `<?llsd/binary?>`, other spacing/case and up to 16 whitespace bytes. Harness: `<?llsd/binary?>` and `<? LLSD/Binary ?>\n\n`
  parse Ok (the viewer fails the second: its parser reads `\n` as a value token and returns failure). The offset origin
  matches the viewer for the standard `<? LLSD/Binary ?>\n{` and for no marker.
- Descriptor integers: `MeshAssetParser.cs:100-101` requires signed32 `i`; viewer uses `asInteger()`, so a real-typed
  `offset`/`size` draws in the viewer and is `BadDescriptor` here (harness). Conversely a real-typed `version` of 1000.0 is
  skipped (`:120`) and parses Ok here, while the viewer rejects it (`llmeshrepository.cpp` 1932).
- Impact is limited to malformed or exotic producers. Suggested check: pin whichever policy is intended with one test each.

### F7 (Low) Surviving mutants hide untested guards

From `artifacts/brief-01/step5a/mutation.log` (survivors: ring winding==1, old-fan positivity, boundary lock, normal
equality, seed orientation, local fan cap, decode-loop cancellation at one site, NoGeometry ordinal compression).

- ring `winding == 1` (`MeshSimplifier.cs:552-559`): the guard is load-bearing. With it removed my branch-point fan (8
  triangles around v, 720 degrees, every triangle positive, radii 10000/11000, 78 triangles in a face, detail 0)
  collapses (`collapses=1`) where the shipped code rejects (`collapses=0`). My sampled coverage was identical in that
  specific shape, so I cannot show a visible counterexample, but nothing tests the guard. Add that fixture.
- old-fan positivity (`:554`) and seed orientation (`:467`) are mutually redundant (each alone is covered by the other),
  and `boundary lock` (`:380-387`) is redundant with the single-closed-fan test in `TryCollapse` (`:541`) because a
  boundary vertex's fan is never closed; these are likely equivalent mutants. Add a double-sided coplanar sheet (shared vertices,
  opposite winding) fixture so the pair is exercised together.
- `normal equality` (`:476`, `Seed.Usable` `:329-330`): two adjacent coplanar triangles with different constant
  normals should lock the seam; `ANormalChangeBetweenNeighbours...` exists but the mutant survives, so confirm what it
  actually removed. Normals affect only planar-mapped faces today, so impact is low.
- `local fan cap` (`:513`): survives because the 64-bit visited mask (`:532-535`, `1UL << current`) wraps for `d > 64` and
  rejects by accident; the cap is also what keeps the `stackalloc` of `d` ints and the mask valid. Keep a d=66 test.
- `NoGeometry compresses ordinals` is probably an equivalent mutant (`slots.Add(null)` keeps `slots.Count == i`, `:242,246`);
  the mutation ran 41 tests which do not include the render tests (`Face1And2...`), so re-run that mutant with
  MeshRenderTests to confirm it dies.
- decode-loop cancellation (`MeshAssetParser.cs:317,327`): only one of several sites is removed, and survives;
  `ParserChecksCancellationInsideInflateAndLlsdScanningAndDecodeLoops` evidently does not reach it.

### F8 (Low) The `LoadMeshAsync` exception filter: safe in form, silent about defects

- `Texture/TextureCache.Mesh.cs:104-108`. It covers only `Parse`, `Simplify` and `Build`, which perform no IO, so mapping
  unexpected exceptions to omission cannot hide transport errors (those are thrown by `_read`, outside the filter, and
  fail the render as intended); `OperationCanceledException` (deadline and stop) is excluded and reaches the
  timeout/cancel handling at `:120-122`; `OutOfMemoryException` is excluded. Stack overflow cannot occur: LLSD depth is capped
  at 16 and nothing else recurses. `MeshWork` checks make cancellation prompt.
- Residual: an internal defect (for example the heap-capacity `InvalidOperationException` at `MeshSimplifier.cs:266`, an
  index error, `ArgumentOutOfRange` from `MeshLimits.Validate`) becomes a Warn-level omission and is retried on every render,
  indistinguishable from a bad asset. My seeded mutation fuzz (60,000 mutated high-LOD blocks plus recompression, planar 9x9
  grid with normals and UVs; outcomes Ok 22,050, Invalid 22,328, BadBlock 12,362, LimitExceeded 2,811, Unsupported 444,
  simp:Invalid 5, worst 18 ms) produced zero other exception types, so none was found. Recommend adding a small fixed-seed
  version of that property test (only `MeshRejected` statuses or success may escape) and logging the catch at Error with the
  asset id.

### F9 (Low) Memory bounds

- `Geometry/AssetGeometryCache.cs:124,143,267`: 256 entries, keyed by (asset, detail), four details per asset. A full
  detail-3 mesh is up to 16,384 x 32 B + 8,192 x 16 B, about 655 KB, so about 168 MB worst case, shared with sculpt entries.
  One decoder slot transiently holds the 16 MiB asset, the rented 16 MiB inflate buffer (plus a 16 MiB growth copy), the
  decoded `ushort` copies (up to about 16 MiB), cleaned and simplifier arrays: roughly 100 MB peak per slot, 400 MB for four.
  Harness: the maximum 256x256 planar grid (130,050 triangles) parses and simplifies in 0.33-0.53 s allocating 74-76 MiB.
  `ArrayPool.Shared` may also retain 16 MiB buffers. Document these numbers next to the decoder-limit guidance in `docs/rendering.md`.

### F10 (Info) Abandoned mesh flights run to completion and their result is dropped

- `Texture/TextureCache.Mesh.cs:51-72,74-123`: as for sculpts, leaving waiters never cancel the shared flight (only
  `_stop` and the deadline do). For colors the late result seeds memory; for meshes there is no memory at this layer, and
  the `AssetGeometryCache` flight that would store it has already been abandoned (`AssetGeometryCache.cs:238-251`), so the
  result is thrown away and the decoder slot was held for nothing (up to the F1 time). Because a later render for the same
  key joins the still-running flight, this is usually not wasteful; but when the last waiter leaves, cancelling the flight
  is safe (no live waiter means no persistence authority and no consumer).

### F11 (Info) Deliberate or conservative deviations from the pinned viewer (for the owner to confirm)

- Position domain must lie within +/-0.5001 (`MeshLimits.cs:79`, `MeshAssetParser.cs:294-296`); the viewer draws any domain
  (`llvolume.cpp` 2470-2476), so exotic uploads are omitted. The off-region skip uses 0.5 x |scale| (`OBBRenderer.cs:301`) while
  vertices may reach 0.5001; error 1e-4 of the diagonal, negligible.
- Rigged: `skin` descriptor with size>0 (`MeshAssetParser.cs:109-117`, viewer `llmeshrepository.cpp` 1398-1400) and
  non-empty `Weights` (`:282`) omit the prim. In-world rigged meshes are drawn by the viewer; omission is the contract.
- More than 8 slots, duplicate LLSD keys (viewer keeps last), non-`i`/`r` number types inside domains, unknown LLSD tokens,
  and any invalid face (instead of skipping just that face) are all omissions. Out-of-range indices are undefined
  behaviour in the viewer (`cacheOptimize` indexes vertex_data unchecked); omission is correct.
- Strict zlib completeness while ignoring trailing bytes matches the viewer exactly (`llsdserialize.cpp` 2145-2262, loop `while (ret == Z_OK)` at 2219, failure unless `Z_STREAM_END` at 2224; no look at remaining input). Version check `> 999`
  matches (`llmeshrepository.cpp` 382, 1932). Both coordinator deviations in the assignment are confirmed as faithful.

### F12 (Info)

- `Geometry/MeshGeometryBuilder.cs:27-33`: if any one vertex normal in a face has squared length outside [0.8, 1.2], every
  normal of the face is zeroed, so a planar-mapped face is dropped whole (`OBBRenderer.cs:370-378`, which tests vertex A only
  but is consistent because of the all-or-nothing rule). Rare; conservative.
- `OBBRenderer.cs:383-394` duplicates the invisibility predicate of `GetFaceTextureAsync` (`:525-534`); kept in sync today
  by a killed mutant, but a shared helper would remove the drift risk.

## Question-by-question coverage

### Q1 Hostile input: examined and sound

Checked line by line, then fuzzed and measured:

- LLSD scanner (`MeshLlsdReader.cs`): every length and count is compared to the remaining input and to a limit before use
  (`:176-178,232-233,239-240,261-262,292,297,331`), counts of values are charged per value including keys (`:192-195`), depth
  is bounded at 16 (`:273-275`) so recursion and the `stackalloc` of at most 64 ints per map frame are bounded,
  duplicate keys are rejected (`:243-245`), invalid UTF-8 keys rejected (`:242,338-341`), NaN/Inf rejected
  (`:322`), no offset+size or count x size arithmetic is done in `int` (`long` casts at `:232`, `MeshAssetParser.cs:131-134,289`),
  every value runs `MeshWork.Check` (`:193`). No sound-looking path allocates by a declared count.
- Header (`MeshAssetParser.cs:87-139`): 64 KiB cap, exact origin, subtraction-form extent check (`:132`), selected block cap
  (`:133`), no other LOD ever selected, skipped descriptors never followed.
- Inflate (`:181-216`): chunked reads with a check before each, bound enforced inside the loop, bomb rejected (harness: a
  1 GiB-of-zeros block of 1,043,644 compressed bytes is `TooLarge` in 12 ms), exact-limit accept and limit+1 reject, strict
  EOF through the finite input (truncated and checksum cases covered by tests, all proper prefixes), pool buffers returned
  on every path (no double return: growth rents before returning).
- Face decode (`:279-331`): vertex, index, triangle and total limits are checked before any array is allocated; lengths
  required to be exact multiples; index range checked; domain finite, ordered and bounded (zero-width allowed); empty and
  `NoGeometry` slots keep their ordinals; at most 8 slots.
- Allocation and time: maximum 256x256 planar grid (130,050 triangles, 868 KB asset) is Ok in 0.33-0.53 s and 76 MiB;
  maximum non-collapsible grid is rejected `LimitExceeded` in 0.12-0.15 s and 68 MiB.
- Fuzz: 60,000 mutated post-inflate blocks (1-5 byte edits, random truncations, recompressed so the LLSD and face logic
  is reached) produced only handled outcomes; no unexpected exception type, worst case 18 ms. I did not fuzz the compressed
  bytes themselves beyond the existing prefix and checksum tests.
- The one exception to "limits imply bounds" is F1. Everything else I tried is bounded by its limits.

### Q2 Viewer faithfulness (pinned f0d7598)

| Aspect | Viewer evidence | Implementation | Verdict |
| --- | --- | --- | --- |
| (a) high_lod and origin | `llmeshrepository.cpp` 1803-1804 (`header_size + header_lod[lod][offset]`), 1898-1945 (`header_size` = marker+1 then `tellg`); `getActualMeshLOD` 3023-3060 may fall back to lower LODs | exact origin after the closing `}`; never falls back (documented) | matches; fallback intentionally omitted |
| (b) zlib | `llsdserialize.cpp` 2145-2262: failure unless `Z_STREAM_END`, remaining input ignored | strict completeness, trailing ignored | faithful |
| (c) ordinals, NoGeometry | `llvolume.cpp` 2423-2431: presence test, slot stays | presence, ordinal kept (`MeshAssetParser.cs:251,281`) | faithful |
| (d) decode | `llvolume.cpp` 2476-2557: `v/65535*range+min`; normals `n/65535*2-1`; UV in pairs | same in double (`MeshGeometryBuilder.cs:29,54`) | faithful; viewer tolerates empty/missing buffers (F5), implementation omits |
| (e) mirror/invert | `llvolume.cpp` 2628-2674: mirror negates all XYZ positions and normals; invert negates normals; XOR swaps indices | `ApplyModifiers` `:62-77`, identical truth table, no aliasing | faithful |
| (f) rigged | `skin.size > 0` loads skin info; `Weights` presence allocates weights | omit both (non-empty) | conservative |
| (g) version | `> 999` fails | `i` only (F6) | faithful for integers |
| (h) bad faces | empty-triangle face skipped, rest drawn; bad zlib/LLSD fails whole mesh; out-of-range index undefined | whole prim omitted for any invalid face | omits what the viewer draws only for empty-triangle faces (F5) |

Nothing found where the implementation draws geometry the viewer would not, other than the marker/whitespace leniency
and real-typed `version` in F6.

### Q3 Simplifier correctness

Read `MeshSimplifier.cs` fully; checked each guard against the claim "every collapse retriangulates the identical planar
polygon":

- Sound: seed-based membership with exact `long` arithmetic (plane `:471`, affine UV `:474-475,481-482`, normals `:476`,
  orientation `:467`) with magnitudes at most about 6e14 (no overflow); flat domain axes zeroed consistently in cleanup and
  seed; vertex identity includes position, normal and UV so cleanup never welds a seam; seam, crease and boundary edges are
  unmatched directed edges so their vertices are locked; the removed vertex needs one closed simple ring (`:521-541`),
  winding exactly once (`:552-559`, I re-derived that the half-axis crossing count equals CCW turns for positively oriented
  triangles), strictly positive old and new fans (`:554,578`), link condition (`:562-572`), and `d` and survivor valence
  at most 64; commit is all-or-nothing after the checks (`:583-593`); locked or seam vertices only survive. For a simple
  star-shaped ring and a survivor whose fan triangles are all positive, the new fan is a valid triangulation of the same
  polygon, so silhouette, holes, UV field (survivor keeps its attribute on the same affine field) and orientation are
  preserved. T-junctions and non-manifold fans lock or reject. Determinism holds: integer priorities with canonical
  id tiebreak, total-order sort at `:129-132`, first-use compaction (`:608-628`); tests assert byte identity.
- Not sound: work accounting (F1). Large curved meshes: omitted above the caps, kept full-size below them (F2, F4).
- Budget exhaustion keeps an exact partial result when within caps (documented decision); the state is consistent because
  the budget is checked only at iteration starts (`:489`) and in the constructor, and a constructor that throws leaves that
  face unsimplified (`:121,135,145`).
- Raster pixel-test budget (268 M) is not at risk from simplifier output: harness sum of triangle bounding-box area over
  patch area is 2-12 for the 33 and 129 grids at every detail.

### Q4 Cache, concurrency, authority

- In-flight sharing keyed by (asset, detail) at both layers (`AssetGeometryCache.cs:201-230`, `TextureCache.Mesh.cs:48-72`).
  Mirror/invert are normalized out of the key (`AssetGeometryCache.cs:196`) and applied per instance on new arrays.
- Last-waiter race class from review 04b: absent. A flight is unpublished and marked abandoned inside the same lock that
  drops the last waiter (`AssetGeometryCache.cs:238-251`), joiners increment `Live` under the lock, so a joiner either gets a
  live flight or starts a fresh one; an abandoned late success may still enter memory but never inherits a cancel; failures
  and nulls are never cached; a flight that completes is removed in `finally` before its task completes, so
  `IsCompleted` implies unpublished. The `TextureCache` layer never cancels flights on waiter exit, so it cannot give a late
  joiner a spurious cancel; the interaction between an abandoned upper flight and a continuing lower flight was walked through
  (the fresh upper flight joins the same lower flight with a live token).
- Raw persistence: only inside the decoder slot, after success, under the gate, only if the deadline/stop token is clear
  and at least one waiter token is not cancelled (`TextureCache.Mesh.cs:109-115`); nothing is persisted for rejected assets;
  none after stop. Persistence executes under `_gate` as in the existing color and sculpt paths.
- Shared decoder semaphore: one acquisition per load, released in `finally`, no nested acquisition, so no deadlock with
  texture/sculpt loads; starvation is possible only through long CPU in the slot (F1).
- Disposal: `FinishDisposalAsync` awaits colors, sculpts, then `DrainMeshesAsync` before disposing the semaphore and stop
  source (`TextureCache.cs:148-157`); new mesh loads are refused after `_disposal` is set under the same lock, so the snapshot
  taken by `DrainMeshesAsync` is complete.
- Immutability: `GeometryMesh` uses `ImmutableArray`; `ApplyModifiers` returns the same instance only when no flag is set.
- Limits and memory: F9. Raster-side effects of omission without memoization: F3.

### Q5 Renderer integration

- Transform, scale, rotation, root rotation and the bounds test are the shared code before the branch
  (`OBBRenderer.cs:272-286`) and the shared vertex path after it (`:336-345`); mesh vertices are in the same unit-box
  convention as sculpts. Off-region skip, face-0-is-not-enough pre-check (`:383-394`), TE ordinal as `MeshTriangle.Face`,
  lazy per-face texture loading and ADR 0024 visibility via `GetFaceTextureAsync`, planar-without-normals omission
  (`:370-378`), Materials blob unread (`:298-299`, tested) are all as specified. Detail comes from `FootprintPixels` (`:400-405`),
  quantized, and is part of the cache key.
- Findings: F2 (budget abort), F3 (per-render retries, sequential loop), F12 (duplicated predicate). A strictly serial
  `await` per prim over distinct assets also means asset latency adds up across a region; same as sculpts.

### Q6 Test quality

- Oracles are largely independent: `MeshTestAssets` writes assets with its own LLSD writer; simplifier tests recompute
  doubled areas, containment and barycentric UV with their own `Cross`/`Locate` on quantized samples (not the production
  predicates) and probe 400 random points, plus boundary-vertex presence and independent hole pixels; mirror/invert use the
  viewer truth table; UV conversion uses the explicit native-then-flip formula and an asymmetric texture render.
- Killed mutants that matter: link condition, new-triangle positivity, single-patch, UV affine, plane, strict zlib,
  inflate bound, descriptor overflow, index validation, domain bound, duplicate keys, persistence authority, drain hook,
  detail in key, asset type, UV conversion once/twice, mirror point reflection, winding swap, footprint detail, invisibility
  pre-check, modifiers applied. Survivors and what they hide: F7.
- Gaps to add (names): (1) hostile-time fixture for ring vertices of high valence (F1); (2) region volume tests with curved
  and boundary-heavy meshes (F2); (3) per-render read count for repeated invalid assets (F3); (4) empty TriangleList slot,
  empty Normal/TexCoord0 (F5); (5) branch-point fan, double-sided coplanar sheet, coplanar neighbours with distinct normals
  (F7); (6) a fixed-seed mutation fuzz asserting only handled outcomes (F8); (7) a real-world mesh sample is unavailable
  (no corpus), so none of the viewer pixel agreement is anchored to a producer-made asset; (8) tests do not pin the
  timing or step profile of the maximum 130k-triangle inputs (harness: 0.33-0.53 s planar, 0.12-0.15 s rejected).

## Not examined / limits of this review

I did not run the repository's tests or build it. The harness stubs `Vector3/Vector2`; the numbers are this machine's
single-thread Release timings and are for orders of magnitude, not budgets. `GeometryCodec`/`MeshGeometryPayload` was read and
found sound (counts compared with limits and byte length before allocation, trailing bytes rejected, vertex and index
validation, extent check `Valid`); it is not wired. Materials, durable store wiring and ADR text were out of scope.
