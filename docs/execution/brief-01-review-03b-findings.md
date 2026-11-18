# Review03b findings: textured rasterization and coordinates

Independent fresh-context source review of `4b08a7b77cfc8884b5cc7e46685748eca8278d67`
plus the frozen working changes described in `brief-01-review-03b.md`.
Read the external Brief 01/README/EXECUTION, repository instructions, ADR 0024–27,
execution and texture/source contracts, implementation and fixtures. Inspected
the local primary viewer at its pinned
`f0d759899192a4e33269a879aae299b4f1a7c76b` revision. No builds, tests, commits,
implementation edits or subagents were run by this reviewer. Decoder findings
and their ongoing 03a fixes are outside this review; this report does not approve
that subsystem.

Three findings remain below. The sampler/geometry freeze can be released for
correction after this report; stage 3 should remain provisional until their
disposition, affected checks and fresh follow-up are recorded.

## F1 — High: lower-cap U is mirrored against the primary viewer

- Location: `Source/Anaximander/Geometry/ParametricMesher.cs:130`,
  `:164`–`:168`; the incorrect expectation is preserved in
  `Source/UnitTests/Geometry/ShapeMeshTests.cs:55`.
- Requirement: geometry/image-row UVs and effective TE sampling must agree
  with the pinned viewer. Alpha cut-outs must not paint where that viewer's
  corresponding texel is clear, including when a rotated prim exposes its
  original lower cap.
- Evidence: vendored `Profile.MakeFaceUVs` produces
  `(.5-profileX, .5+profileY)`. Lower linear caps call `AddCap(...,false)`,
  leaving that U unchanged. In the pinned viewer's generic
  `indra/llmath/llvolume.cpp:5994`–`:5995`, lower-cap native UV is
  `(profileX+.5, .5-profileY)`, hence image-row UV must be
  `(.5+profileX, .5+profileY)`. The default-box fast path independently
  sets the same bottom native coordinates at `llvolume.cpp:5682`–`:5683`.
  Thus a lower cylinder/box point at profile X=+.25 takes U=.25 here
  where the viewer takes U=.75. The existing golden explicitly blesses the
  mirrored U, and current asymmetric renderer fixtures expose only upper caps.
  A 180-degree X rotation makes this lower cap upward-facing; an asymmetric
  alpha texture then moves visible pixels into viewer-transparent locations.
- Suggested correction/check: derive cap coordinates directly from the viewer's
  profile coordinates and cap identity rather than relying on a whole-UV flip
  of the vendor facade convention. Correct the lower-X golden and render an
  upside-down cylinder and box with an asymmetric color/alpha fixture, asserting
  independent source texels on both sides. Include cut/circular-path caps when
  checking the replacement rule. The ordinary upper-cap V correction is sound;
  this finding concerns the remaining lower U error.

## F2 — Medium: missing/fully clear faces now consume the raster work budget

- Location: `Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs:453`–`:461`,
  `Source/Anaximander/Renderers/SurfaceRasterizer.cs:54`–`:60`, `:76`–`:78`.
- Requirement: omit unknown or effectively invisible prim faces; preserve the
  isolation of invalid prims from unrelated valid prims, and preserve the
  rasterizer's deliberate limits for work that remains after omission.
- Evidence: `TextureCache.GetAsync` returns `new Texture(fallback)` on a miss
  (`TextureCache.cs:88`), and the prim caller requests `Color.Transparent`.
  `GetFaceTextureAsync` now wraps this alpha 0 result in a nonnull sampler.
  The sampled `AddTriangle` overload passes `SKColors.White`, bypassing the
  old early alpha rejection and charging triangle bounds before sampling can
  discard alpha 0. Fully transparent decoded textures follow the same path.
  This is a change from the old fixed-color path, which rejected these faces
  before budgeting. For ordinary two-triangle full-region box tops at 256 px,
  each top charges 2*65536 tests; 2048 such missing-texture boxes reach the
  268435456 limit and the next box throws, aborting publication of a tile with
  an unrelated valid prim although every offending face is already known to
  contribute nothing. More cap triangles only reach the limit sooner.
- Suggested correction/check: reject a miss/invisible result before adding
  triangles. If visibility is determined from retained mip data, conservatively
  check all retained levels, since a rounded 1x1 alpha 0 alone does not prove
  that finer levels are clear. Add a production-render regression containing
  enough missing/all-clear full-region faces to cross the former charged work
  boundary plus an unrelated visible blank-texture prim. It should complete
  and preserve the visible prim. Keep the existing genuine visible-work
  exhaustion tests.

## F3 — Medium: finite negative seam coordinates can index past a mip

- Location: `Source/Anaximander/Texture/FaceTextureSampler.cs:67`–`:73`.
- Requirement: signed-repeat wrapping and finite-coordinate sampling must remain
  bounded and cannot abort rendering on a numerical seam.
- Evidence: the expression `u-Math.Floor(u)` is not guaranteed to be less than 1
  in floating-point arithmetic. For finite `u=-double.Epsilon`, floor is -1 and
  the subtraction rounds to exactly 1; `u=-Math.Pow(2,-54)` has the same result
  by rounding to even. A 2x1 mip then computes x=2 and byte offset 8 for an 8-byte
  array, so the subsequent access throws. The same issue for a tiny negative V
  overflows any multirow mip; on some nonfinal rows an overflowing X instead
  samples the next row. Finite vertex UV validation does not exclude these
  values, and interpolation can accumulate small residuals at repeat seams.
  No specific persisted-TE scene reproducer was executed in this source-only
  review; the finite sampler input and resulting invalid index are sufficient
  to demonstrate the missing bound.
- Suggested correction/check: bound/wrap the computed integer indices as well
  as the fractional coordinates, with an explicit policy for nonfinite input.
  Test U and V immediately below zero, exactly at zero/one, and on both sides
  of signed-repeat seams using rectangular and square mips. Include a
  rasterizer fixture with constant finite near-zero-negative UVs to verify
  that the production sampling call cannot throw.

## Checks and reviewed behavior

- Inspected retained `step3-sampling-fixed.trx`: 45/45 passed. The retained
  broader `step3-rendering.trx` records 120/121 passed, with only the historical
  linked-prim color expectation 84 failing against actual 76. These are prior
  coordinator runs, not tests executed by this reviewer. The available scope
  fixtures do not cover the findings above.
- Independently checked that 76 is the correct new sample for that fixture:
  pixel (196,256) on the 512 px image is world (98.25,127.75); the actual fixture
  transforms give center (98,128), rotation 135 degrees and scale (4,2,6).
  Inverse rotation/scaling gives normalized local X=-.088388..., Y=0, hence
  upper image UV (.411612...,.5). Projected derivatives permit 4x4 and reject 8x8.
  The selected cell (1,2) covers original 8x8 source X 2..3, Y 4..5. The generator
  defines gray=16*x+8*y, so its exact area mean is 16*2.5+8*4.5=76. Retaining 84
  would incorrectly preserve the former whole-image mean assertion.
- Ordinary TE conjugation matches primary `llface.cpp:840` onward: native
  centered rotation precedes signed repeats and offsets, followed by conversion
  to image V. Planar binormal/tangent signs, scale application and single V
  conversion agree with primary `llface.cpp:91`–`:125` and `:2065`–`:2073`.
- The Jacobian derivative equations are consistent with the projection's B/C
  swap. Largest-singular-value selection is conservative for anisotropy;
  overflow/nonfinite footprint estimates select the coarsest mean. 1x1 is a
  constant original-area mean even when repeats exceed its nominal density.
- The two raster passes sample the same immutable mip/UV and classify actual
  multiplied alpha; transparent samples do not add fragments. Depth and UV use
  the same covered barycentrics; top-left ownership, ordered partial-alpha
  layers, terrain depth and water composition remain in the reviewed path.
  Known invisible IDs/zero face alpha/invalid mapping metadata are rejected
  before asset lookup. Miss/decode failure persistence and late cancellation
  authority are preserved in surrounding source; F2 concerns their subsequent
  raster work charge, not success caching.
- Visually inspected retained normal asymmetric, fence cut-out, hidden-picture
  gray and mixed-alpha images. They agree with their asserted scenes, but do
  not establish lower-cap orientation, seam-boundary safety, runtime resource
  measurements or resolution of 03a decoder blockers.
