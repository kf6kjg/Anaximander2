# Brief 01 review 02 findings

Fresh source and fixture review on 2026-11-17 of starting commit
`eb998b1f78f838f9a890e776cdffdf10d6536787` plus the working candidate named
in `brief-01-review-02.md`. Read repository instructions, external Brief 01,
README/EXECUTION, ADRs 0003/0024/0025/0026, execution/source evidence and
review-01 dispositions, current implementation and fixtures, and the pinned
PrimMesher and viewer sources. No implementation changes, commits, subagents,
builds or tests were performed. The coordinator's concurrent native suite is
separate runtime evidence. Line references below identify the reviewed candidate.

## F1 — High: mixed angle units fill hollow caps and mis-scale side UVs

- **Location:** `Source/Anaximander/Geometry/ParametricMesher.cs:75`, `:121`
  and `:140`; upstream pinned `artifacts/brief-01/source/PrimMesher.cs:637`,
  `:886`, `:954` and `:980`.
- **Requirement:** preserve hollow openings and outward topology, never paint
  surfaces absent from the shape, and provide usable normalized per-face UVs
  for step 3. A coarse circular resolution must not change TE repeat counts.
- **Evidence:** sides 12 takes `AngleList.makeAngles`' generic branch, which
  stores `Angle.angle` in radians; its 3/4/24-side branches store fractions of
  a revolution. `Profile` both copies those values to `us` and compares outer
  and hollow angle values during cap triangulation. With a circular outer and
  square hollow, these comparisons mix 0..2π with 0..1. The inner index reaches
  its final corner while the outer contour is still around 120 degrees;
  subsequent triangles fan across the hole. A concrete source-derived example
  is `PrimShape.Box with { ProfileCurve=0x20, ProfileHollow=20000 }`.
  It produces a positive-Z cap triangle with approximately
  `(0.2,0), (-0.5,0), (-0.433013,-0.25)`, which covers `(0,-0.05)` inside
  the hollow. This is a geometric derivation, not a claimed runtime result.
  Square outer/circular hollow has the inverse mismatch. Independently, the
  adapter consumes `us` without normalization: ordinary cylinder side U spans
  approximately 0..2π, and sphere U is transformed from radians by `2*u-1`.
  Tests currently check finite UVs and cap UV orientation; the boundary matrix
  checks bounds rather than mixed-profile hole coverage.
- **Suggested fix/check:** normalize angle metadata consistently before
  `Profile`'s cap triangulation and U construction, preserving radians only
  for trigonometry. Dividing adapter U alone cannot fix the hole. Add both
  mixed-profile combinations, multiple hollow sizes and partial cuts; require
  no cap coverage inside the hole, positive/negative cap windings and compact
  face ordinals. Add independently specified quarter-turn side-U values for
  cylinders and spheres, including cut and hollow cases. Include native pixels
  through the opening with distinct cap tint and both cap orientations.

## F2 — Medium: the dependency retains an unbounded second shape cache

- **Location:** `Source/Anaximander/Geometry/ParametricMesher.cs:75`;
  upstream pinned `artifacts/brief-01/source/PrimMesher.cs:434`, `:464`,
  `:558` and `:672`.
- **Requirement:** bounded process caching and bounded resource use under
  arbitrary persisted shape parameters.
- **Evidence:** the application evicts its mesh LRU at 256 entries, but each
  `new Profile` calls the dependency's `AngleList.makeAngles`, which populates
  a process-static `ConcurrentDictionary<AngleCacheKey,(Angle[],Coord[])>`.
  There is no eviction. Changing profile begin/end values retains angle and
  normal arrays after the corresponding mesh is evicted. Independent outer
  and hollow contour variants add entries too. The current cache fixture only
  proves that the outer mesh object was evicted; it does not establish a
  bound on the dependency cache.
- **Suggested fix/check:** use a checked implementation path with no unbounded
  hidden cache, or an explicitly bounded cache with supported ownership. Avoid
  reflection or concurrent clearing of another library's process-global state.
  A pinned, minimally vendored BSD primitive implementation with notices and
  this cache removed is a reasonable route. Exercise substantially more than
  256 distinct profile cuts and establish that retained cache state stops
  growing, alongside the existing hit/miss cancellation and output bounds.

## F3 — Medium: an uncut solid sphere is treated as profile-cut geometry

- **Location:** `Source/Anaximander/Geometry/ParametricMesher.cs:69`, `:114`
  and `:135`; `Source/UnitTests/Geometry/ShapeMeshTests.cs:156`.
- **Requirement:** viewer face ordinals and outward topology must follow the
  original sphere profile's openness; numerical seam surfaces must not acquire
  independent visible TE faces.
- **Evidence:** the sphere's full raw profile range 0..1 is remapped to
  0.5..1 for the library, then `cut` is derived from that remapped range.
  It is therefore always true for spheres. A default uncut solid sphere
  stitches center-to-pole edges as cut faces 1 and 2. The pinned viewer handles
  a full solid half-circle profile specially (`llvolume.cpp:1076–1087`), sets
  its profile closed and emits no profile-cut faces. Generic 12-step trig and
  quaternion rounding leave small nonzero radial pole components; the adapter
  can retain these almost-degenerate walls because its absolute cross-length
  cutoff is only 1e-8. The coordinator reports an actual strict outward-dot
  failure of about -1.65e-22 in this sphere/torus fixture. That magnitude alone
  does not establish a substantial reversed outer shell, but the incorrect
  topology/face classification is independently visible in source. Unbounded
  prim scale also makes normalized seam sizes insufficient evidence that a
  surface can never cover map pixels.
- **Suggested fix/check:** separate original profile openness from the
  half-circle parameter remapping and preserve the viewer's full solid sphere
  special case. Require a full solid sphere to contain only its actual outer
  face when the path is closed. Test genuinely cut spheres separately, with
  hollow and path-cut variants, outward shell windings and distinct face
  colors. Diagnose the failing triangle's face and geometry before applying a
  tolerance; do not simply weaken winding assertions for substantial faces.

## F4 — High: a cylinder's square hollow is too small

- **Location:** `Source/Anaximander/Geometry/ParametricMesher.cs:72–75`.
- **Requirement:** preserve the viewer hollow boundary; a cap must not paint
  inside the actual opening. This is independent of F1's triangulation error.
- **Evidence:** for a linear circular profile with square hollow, the adapter
  leaves `hollow` unchanged. `Profile` uses the outer circle's 0.5 coordinate
  scale for the square inner vertices too. The pinned viewer's `genNGon`
  uses radius 0.707107 for a square and 0.5 for a circle, then `addHole`
  multiplies by hollowness (`llvolume.cpp:567–597`, `:693–724`, `:1011–1016`).
  Thus raw hollow 20000 (0.4) requires a square inner +X extent approximately
  0.282843, while the candidate produces 0.2. The facade contains a linear
  24-side special case multiplying hollow by 1.414; selecting 12 sides and
  implementing only the circular-path compensation loses this normalization.
  Once F1 is fixed, the annulus between these boundaries will still paint.
- **Suggested fix/check:** normalize hole size according to the actual outer
  and hollow contour scales, independent of circular sampling count. Add
  cylinder/square-hole geometry coverage at `(0.24,0)` with hollow 0.4 and a
  native pixel in that opening, upright and inverted. Keep separate checks
  for square/circle, triangle/square and circular-path combinations so a
  normalization change does not silently alter the other families.

## Other inspected boundaries and evidence limits

No additional concrete defect was established in signed SQL-to-packed shape
conversion, exact blob forwarding, read-failure versus invalid-shape behavior,
bounded ExtraParams framing/UUID handling, unsupported/sculpt/mesh omission,
original-root/local rotation validation and normalization, transformed finite
vertex validation, terrain depth, alpha composition, local altitude policy or
removal of the guessed 200 m filter. The before/after four-shape and megaprim/
sky fixtures are present. Existing budget fixtures establish their direct
raster boundaries rather than a full publication transaction, as recorded by
review 01. The application-owned mesh cache key is the complete immutable raw
record and generation/cancellation work is finite for its admitted parameters,
subject to the dependency-cache finding above.

Construction domains and viewer clamping remain worth targeted follow-up:
the current scalar bounds admit circular non-sphere hole sizes outside viewer
`setRatio` limits and do not validate coupled radius/skew constraints. No
runtime viewer comparison was performed in this review. The source and
synthetic fixtures do not prove viewer pixel equivalence, service/database
integration, release notices, representative-map performance or native memory
behavior. Native suite results and required build/fresh-publish integration
checks remain coordinator-owned.

Implementation review freeze is released with this report. Substantive fixes
need focused checks and fresh follow-up review before closing steps 2a–2c.

## Follow-up disposition of F1–F4 (2026-11-17)

Independently inspected the stable revised adapter, vendored
`Source/Anaximander/Geometry/PrimMesher/Primitives.cs`, updated
`ShapeMeshTests.cs`, dependency/notice wiring and retained subset diff. No
implementation edits, builds, tests or subagents were used. Actual vendored
SHA-256 is
`ecdbe5c6ba7e61f1c6e2051db81aba2ec73935789075b1f3fb991609f85e7faf`, matching
the worker packet. Direct comparison with the pinned original confirms the
recorded subset changes; the retained diff omits only the necessary closing
namespace brace added after truncation of the original file.

- **F1 addressed in source and geometry fixtures; native verification remains
  coordinator-owned.** Vendored `Primitives.cs:530–539` converts generic
  metadata to turns after completing all radian-based trig/intersections.
  Both `Profile` cap triangulation and its `us` values therefore receive the
  same units as square/triangle tables. The original mixed-shape cap fan
  counterexample no longer follows from the source. The new mixed-hole fixture
  tests circular/square, square/circular and triangle/square openings, three
  hollow sizes, full/cut profiles, both cap directions and normal signs.
  Separate side-U fixtures specify cylinder quarter/half-turn values, cut and
  hollow cylinder values, and sphere equatorial U=0.5. The native mixed-hole
  tint/pixel extension suggested above is not present in `ShapeRenderTests`;
  geometry checks directly test the defective boundaries while the full native
  pipeline rerun remains pending.
- **F2 addressed in source, with retention fixture present.** The vendored
  types are internal to the private namespace; the global cache/key/read/write
  logic and unused facade are removed. Remaining static geometry data consists
  of fixed lookup arrays. The adapter's 256-entry LRU is now the only dynamic
  shape cache in this path. The new fixture generates two successive sets of
  5,000 distinct profile cuts and bounds retained managed growth after a full
  collection. Its runtime result is not independently asserted by this review.
  The direct PrimMesher package reference is removed, and the project explicitly
  copies the retained BSD license and provenance notice into build/publish
  output. Actual publish/archive inspection remains a separate check.
- **F3 addressed in source and focused fixtures.** `ParametricMesher.cs:117–120`
  derives openness from raw cuts and the viewer's hollow-half-circle rule.
  Full solid spheres no longer receive profile-cut TE faces. The relative
  degeneracy check at `:173–177` omits float-scale seam/pole slivers without
  relaxing the strict outward-winding assertion. The sphere/torus fixture now
  requires exactly outer face 0 and retains strict positive outward dot
  products. Existing genuine cut-sphere fixtures remain present.
- **F4 addressed in source and geometry fixtures.** `ParametricMesher.cs:71–77`
  uses the ratio of actual inner/outer contour radii, with the triangular
  outer-profile hollow factor and square-hole clamp, for both path families.
  The cylinder/square-hole +X extent is now approximately 0.282843 for raw
  hollow 20000. The original `(0.24,0)` counterexample is explicitly checked
  for both cap directions, independently of the general interior-hole points.
  Mixed-hole extent and square-hole clamping checks guard the normalization.

The coordinator subsequently reported that the strengthened cap-winding
fixture fails. Independent algebra establishes the additional N1 defect below;
the F1 angle-unit fix does not by itself establish correct mixed-cap topology.
The construction-domain/clamping risk recorded above remains outside these four
fixes and should be considered before making viewer-compatibility claims.
`brief-01-source-evidence.md:225` also still describes a direct public package
reference; update that implementation paragraph to match the private vendoring
already accurately recorded in ADR 0026. This is documentation drift, not a
remaining geometry-fix defect.

The implementation review freeze is released. F2–F4 and F1's original angle-unit
counterexample are addressed at the source and fixture level; mixed-cap
acceptance remains open because of N1. This disposition does not claim
compilation, native test success, service runtime verification, release packaging
or viewer equivalence.

### Follow-up N1 — High: nearest-angle hollow cap merge crosses the opening

- **Location:**
  `Source/Anaximander/Geometry/PrimMesher/Primitives.cs:809–833`
  (`numOuterVerts < numHollowVerts` cap branch), consumed by
  `ParametricMesher.cs:127–130`.
- **Requirement:** preserve hollow openings and outward cap winding; changing
  triangle orientation must not cause an internal overlap to become visible.
- **Evidence:** after the angle-unit correction, the retained nearest-angle
  merge is still invalid for some nested contours. For
  `PrimShape.Box with { ProfileCurve=0x22, ProfileHollow=30000 }`, the outer
  triangle has a lower vertex `a=(-0.25,-sqrt(3)/4)` and the square hole has
  vertices `b=(r,0)`, `c=(0,-r)`, where `r=0.6*0.5*0.707107`, approximately
  0.212132. At inner angle 0.75 the merge has not advanced outer index 2 and
  emits `(a,b,c)`. Its signed area is
  `0.5*r*(sqrt(3)/4-0.25-r)`, approximately -0.003089. It crosses onto the
  interior side of the hole's bottom/right edge. Rotation of the profile
  preserves this defect. The target cap area is outer area minus inner area,
  approximately 0.2347595; absolute triangle area exceeds that by approximately
  0.00618. Thus the failure is overlapping/cross-hole geometry, not merely an
  outward-normal convention issue. The worker independently reports signed
  area 0.234759468, absolute area 0.240936628 and expected area 0.234759471.
  Those worker measurements are corroborating reported evidence, not tests
  performed by this reviewer.
- **Suggested fix/check:** replace the nearest-angle heuristic with a bounded
  ordered merge of the two nested contours (or omit unsupported cases). Retain
  cancellation and count bounds. Validate positive nondegenerate top-cap
  triangle winding and independently compute outer-minus-inner polygon area;
  both signed and absolute emitted area must agree with it within a documented
  float tolerance. Include this exact counterexample, both contour-count
  directions and partial cuts. Do not repair negative triangles simply by
  swapping their vertices, since that promotes cross-hole overlap to visible
  surfaces. Add native opening pixels for both cap orientations.

Freeze released for the N1 implementation; fresh follow-up is required.

## Final cap-fix follow-up (2026-11-17)

Independently inspected the stable N1 fix, all earlier geometry-fix boundaries,
updated geometry/native fixtures and corrected source-evidence paragraph. No
implementation edits, builds, tests or subagents were used. The final vendored
file SHA-256 is
`b499ee8b9d7bc97b0a3668cdf3437ca1a14365409dc640b899a6523295cf658a`, matching
the packet. Comparison to the pinned source matches the recorded subset diff
apart from the required final namespace closing brace, as in the prior check.

**N1 addressed in source and focused fixtures.** At
`Primitives.cs:787–809` the merge now advances whichever contour has the next
earlier angular endpoint; it does not reverse invalid triangles. Both contour
indices advance monotonically, each iteration advances one bounded index, and
adjacent triangles share their internal bridge in opposite orientation. For
the admitted nested convex contours, this gives an ordered strip between the
outer CCW and inner CW boundaries rather than the old nearest-angle fan. The
exact triangle/square hollow 0.6 case now advances the inner bottom corner
before connecting to the next outer vertex, eliminating the negative wedge
derived above.

`ParametricMesher.cs:83` validates the cap before extrusion. `ValidCaps` at
`:190–208` checks every index, finite positive expected polygon area, finite
nonnegative individual triangle areas, and agreement of signed and absolute
triangle-area sums with a separately computed boundary shoelace area. The
boundary includes the outer contour, reverse inner contour and endpoint joins,
so this also checks cut profiles. Its tolerance is one part per million of
the area plus 1e-10 in doubled normalized area units. Zero-area bookkeeping
triangles are subsequently omitted by `Add`; invalid caps omit the shape.
The area check is used alongside the ordered contour topology, rather than
claimed as a general proof for arbitrary unrelated triangle collections.

The new independent full-profile area tests specify circle-12, square and
triangle polygon areas analytically and subtract square/circular hole areas.
They require positive top-cap area and equal signed/absolute sums, including
the exact N1 case. Existing mixed-family fixtures still exercise three hollow
sizes, full/cut profiles, both cap directions, hole coverage and normals.
The retained `shape-tests/shape-mesh.trx` reports all 15 geometry cases passed;
this is inspected coordinator/worker test evidence, not a test run performed
by this reviewer.

The native `MixedSquareHollowPreservesViewerSizedOpeningOnBothCaps` fixture at
`ShapeRenderTests.cs:63` tests the F4 boundary in upright and inverted views.
Its opening pixel samples approximately local `(0.2422,-0.0078)`, inside the
corrected square hole but outside the former undersized hole; the further
pixel checks a painted-cap control. Its runtime result and the full native
suite remain coordinator-owned and were pending at review time.

F1's angle normalization/UV correction, F2's removal of the dynamic static
cache, F3's raw sphere openness/relative sliver filtering and F4's independent
contour-radius normalization remain intact. The private vendoring paragraph
in `brief-01-source-evidence.md` now matches the source and ADR. No additional
concrete defect was established in this bounded follow-up.

The implementation review freeze is released. F1–F4 and N1 are addressed in
source and focused fixtures. Full build/native rendering, service integration,
packaging, representative-map performance and viewer-equivalence claims still
require their separately recorded evidence; the earlier construction-domain
follow-up risk is not converted into an approval of every admitted parameter.
