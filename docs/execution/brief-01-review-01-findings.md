# Brief 01 review 01 findings

Reviewed 2026-11-17 against `eb998b1f78f838f9a890e776cdffdf10d6536787`
plus the working changes named in `brief-01-review-01.md`. This is a fresh
source and fixture review. I read AGENTS.md, the external Brief 01 and EXECUTION,
ADRs 0003/0017/0018/0019/0024/0025, the review packet, source-evidence record,
implementation and relevant fixtures. No implementation changes, commits,
subagents, builds or test runs were made by this reviewer. The coordinator owns
the pending rerun and integration evidence. Line references identify the
candidate inspected, before findings are fixed.

## F1 — High: non-unit rotations can lift buried geometry above terrain

- **Location:** `Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs:308`
  (`IsUsable`), and the transform calls at line 273 and vertex construction at
  line 354.
- **Requirement:** malformed transforms must not bypass terrain/depth visibility;
  uncertain geometry is omitted, and an invalid prim must not suppress valid
  unrelated prims (review contract and ADR 0024).
- **Evidence:** `IsUsable` accepts every finite nonzero quaternion, including
  `(0,0,0,2)`. Vertex construction passes it directly to LibreMetaverse's vector
  rotation, which computes `q * v * conjugate(q)` without dividing by norm
  squared. This quaternion therefore multiplies vertex offsets by four. For a
  blank red box centered at `(128,128,15)`, scale `(32,32,4)`, and flat terrain
  height 20, the identity-equivalent normalized rotation has top Z 17 and is
  buried; the candidate computes top Z 23 and a 128 m footprint. The footprint
  passes the 200 m filter and the raised face passes the terrain depth test.
  This is a source-derived counterexample, not a claimed runtime reproduction.
  `InvalidTransformsAndTextureEntriesDoNotSuppressLaterPrims` currently tests
  NaN but not finite non-unit rotations. Also validate each original root/child
  rotation: reciprocal invalid rotations can produce a unit final quaternion
  while `ComputeWorldPosition` has already scaled the child offset using the
  invalid root.
- **Suggested check/fix:** omit unusable original and composed rotations with a
  documented tolerance for normal persisted float rounding. Add the buried-box
  case above, a child whose invalid root scales its offset while the final
  rotation is unit, and a later valid prim. Assert that invalid geometry paints
  nothing and the valid prim still paints. Exercise near-unit valid data too.

## F2 — Medium: rasterizer exhaustion policies lack boundary fixtures

- **Location:** `Source/Anaximander/Renderers/SurfaceRasterizer.cs:65` and
  `:140`; `Source/UnitTests/Rendering/VisibilityTests.cs:122`.
- **Requirement:** exceeding 16 visible translucent layers preserves only the
  terrain/water baseline for the entire pixel object composite; whole-tile work
  exhaustion aborts publication (review contract and ADR 0024). The packet
  explicitly requires missing runtime cases to be reported, not assumed passing.
- **Evidence:** the source implements distinct triangle-count/pixel-work aborts
  and a special layer-overflow path. The reviewed visibility fixture exercises
  two translucent surfaces and one occluded surface, but no 16/17 layer
  boundary, triangle-count limit or pixel-work limit. A search of the current
  test sources found no fixture using `SurfaceRasterizer` or its exhaustion
  policy. The source appears conservative; this finding is a verification gap,
  not an assertion that its overflow logic is incorrect.
- **Suggested check:** render 16 and then 17 visible layers above an opaque
  object and terrain, in both input orders. At 17 require the original baseline,
  including omission of the opaque object; confirm a neighboring non-overflow
  pixel remains correct and hidden layers do not consume the visible-layer
  budget. Exercise triangle and pixel-work limits separately, retaining the
  preceding public image/lookup and processed file when rendering aborts.

## F3 — Medium: the new persistence authority and lifetime paths need targeted tests

- **Location:** `Source/Anaximander/Texture/TextureCache.cs:112` and `:138`;
  `Source/UnitTests/Rendering/TextureTests.cs:50`;
  `Source/UnitTests/Rendering/RegionReuseTests.cs:90`;
  `Source/Anaximander/Program.cs:75`.
- **Requirement:** a surviving caller may authorize shared raw persistence;
  cancelled sole callers may not; decode failures never become durable success;
  cache/native/write operations drain before private and output leases release
  (review contract, ADRs 0017/0018/0025).
- **Evidence:** the updated sole-waiter late-read fixture checks zero raw writes,
  which addresses one side of the authority rule. The shared-caller fixture
  supplies no persistence callback and therefore cannot prove that a surviving
  waiter authorizes exactly one raw write. The shutdown fixture blocks only an
  unowned transport task; it does not hold an active synchronous persistence
  operation while shutdown attempts disposal. The production disposal order
  appears correct on inspection, but the new private lease is not exercised
  through that blocked-operation boundary. Finally,
  `MissesAndDecodeFailuresNeverBecomeDurableSuccess` supplies only a null asset;
  despite its name, it never exercises a decode failure in a region scope.
  These are verification gaps, not observed lifetime/persistence defects.
- **Suggested check:** extend shared-call cancellation coverage with a counting
  raw persistence callback; block an already-entered persistence callback on a
  controlled gate, initiate disposal, and show that disposal and reacquisition
  of both leases remain blocked until release. Include a corrupt asset in a
  region scope, catch its decode exception as production does, commit the
  otherwise successful render, restart, and prove the corrupt asset is fetched
  again and absent from the processed file.

## Other inspected boundaries

No additional concrete defect was established in known invisible UUID omission,
combined alpha and every-pixel alpha-weighted summaries, two-pass opaque depth
and sorted alpha compositing, water attenuation, texture-entry mask/framing
bounds, whole-table checksum/identity/extent bounds, recursive existing-symlink
ancestor resolution, or explicit used-set commit after image/lookup publication.
Store cleanup follows the DAL cleanup lease and includes offline membership.
This source assessment does not establish runtime correctness or replace the
coordinator's pending build, native fixtures and fresh-publish service checks.

## Follow-up review of F1–F3 fixes (2026-11-17)

Freshly inspected the modified renderer and VisibilityTests, TextureTests,
RegionReuseTests and new RasterBudgetTests. No build/tests were run; runtime
checks remain with the coordinator. Scope is released for the fixes below.

- **F1 remains open — High**, at
  `Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs:315` and `:275`.
  Rejecting original local/root and composed norms outside 0.001 closes the
  gross scaling counterexamples, including reciprocal invalid root/child
  rotations. However accepted near-unit rotations still enter the unnormalized
  position and vertex transforms. With `q=(0,0,0,1.0004f)`, norm squared is
  approximately 1.00080016, so it is accepted and offsets still grow by that
  factor. A box centered at Z -44.05 with scale Z 128 has normalized top Z
  19.95 below flat terrain 20, but candidate top approximately 20.00121 above
  terrain. A 32 m X/Y scale passes the other filters. The new near-unit fixture
  is well above terrain and cannot detect this residual visibility bypass.
  Normalize accepted rotations before applying either root offsets or vertex
  transforms, without changing persisted Prim fields, and add this boundary
  fixture. This remains a source-derived counterexample, not a runtime claim.
- **F2 boundary fixtures are implemented; closure is pending correction of the
  Color4 defect below and runtime results.** The new visibility test exercises
  16/17 layers in both orders, hidden layers, omission of the opaque object at
  overflow, and a neighboring unaffected pixel. RasterBudgetTests separately
  reaches exactly the triangle and pixel-work limits and expects the next
  triangle to throw. Its retained-file assertions surround a direct rasterizer
  call and do not themselves execute production publication; they establish
  the budget boundary while the existing render-before-write/explicit-commit
  source ordering establishes the publication connection. Retain that
  distinction when recording runtime evidence.
- **F3 source/fixture gaps addressed; runtime results pending.** The surviving
  shared waiter now asserts exactly one raw persistence callback. The scoped
  decode-failure test catches a corrupt asset, commits an empty successful used
  set, restarts and requires another fetch. The new controlled synchronous
  persistence gate holds cache work while disposal is initiated and checks
  that private and output leases cannot be reacquired until release. Its
  manually expressed disposal order agrees with the inspected Program finally
  path. No additional concrete persistence or drain defect was established.

### Follow-up N1 — Medium: integer Color4 constants select byte semantics

- **Location:** `Source/UnitTests/Rendering/VisibilityTests.cs:179` and `:196`.
- **Requirement:** F1/F2 regression fixtures must actually paint opaque red and
  green controls, so they exercise geometry/depth and visible-layer policies.
- **Evidence:** Color4 exposes `(byte,byte,byte,byte)` and
  `(float,float,float,float)` constructors. Calls `new Color4(1,0,0,1)` and
  `new Color4(0,1,0,1)` select the byte overload, producing alpha 1/255 and
  channel intensity 1/255. These faces are omitted by the effective-transparent
  check. Thus the F1 fixture's valid red control cannot become SKColors.Red,
  and F2's green opaque base is absent. Mixed calls ending in `0.1f`/`0.5f`
  already select the intended float overload.
- **Suggested check/fix:** use explicit float constants for all normalized
  Color4 fixture channels, rerun the affected visibility fixtures, and inspect
  the control pixels as well as the omission assertions.

## Second follow-up disposition (2026-11-17)

Narrowly re-read the normalization change and F1/F2/F3 fixtures. The renderer
now also contains the subsequent geometry integration; its mesher, face/UV
mapping and whole-stage behavior are outside this follow-up's scope and need
their separate review. No implementation edits, builds/tests or subagents were
used. The review freeze is released.

- **F1 addressed in source; focused runtime result pending.** At current
  `OBBRenderer.cs:271` original local/root rotations are checked before use.
  Lines 276–281 normalize accepted local/root values, transform child offsets
  with the normalized root, and normalize the composed rotation before vertex
  transformation. This closes both the gross and accepted-near-unit scaling
  paths without mutating persisted Prim properties. The helper uses double
  precision for the norm calculation and is reached with validated bounded
  nonzero inputs. The exact near-unit buried case is now present in
  `VisibilityTests.cs:187`, together with invalid-root/child and valid controls.
- **N1 addressed in fixtures; runtime result pending.** Normalized red and
  opaque green controls now use explicit float Color4 arguments. Remaining
  translucent calls include float alpha arguments and select float semantics.
- **F2/F3 remain addressed at the source/fixture level**, with the evidence
  limits recorded in the first follow-up. The independent raster limits,
  surviving-waiter raw-write count, scoped corruption/restart retry and blocked
  persistence/lease-drain fixtures remain present. Program's current finally
  order still awaits texture-cache disposal before releasing either lease.

No new concrete defect was established within this narrow follow-up. None of
these dispositions claims compilation, native pixel success, service runtime
verification or approval of the later geometry integration.
