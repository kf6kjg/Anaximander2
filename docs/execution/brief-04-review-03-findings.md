# Brief 04 review 03: projectors P1 + P2 (dc1f6e2..8b07a9d)

Reviewer: fresh-context adversarial pass, 2026-11-30. Scope: `git diff dc1f6e2..HEAD` over `Source`, `docs/rendering.md`,
`docs/database-compatibility.md` and ADRs 0034, 0035 and 0047. Candidates were bda7e58 (P1) and 8b07a9d (P2). Nothing in the tree was edited
except this file. Probes ran in a `git archive HEAD` export at `artifacts/brief-04-review/src`, with the throwaway
`Source/UnitTests/Review/Brief04ReviewProbe.cs` added there. The export was built once with
`-p:ArtifactsPath=$PWD/artifacts/brief-04-review/build`, `HalcyonLibraryRoot=artifacts/vendor/halcyon/captured-02` and
`HalcyonSnapshotId=14ace1aa...a9`. It was tested once with
`TestCategory!=Integration&(FullyQualifiedName~Projector|~ExtraParams|~EnvironmentLight|~EnvironmentShadow|~Brief04ReviewProbe|~Plant)`:
**214/214 passed**, log `artifacts/brief-04-review/test.log`. The MySQL `LightReadTests` were not run because they need Docker.

Counts: **blocker 0, high 1, medium 1, low 5, nit 6.**

## Findings

### H1 (high) Terrain shadows itself in every valley under a projector

- Where: `Source/Anaximander/Environment/ProjectorShadow.cs:122-140` (terrain casters on a whole-metre grid) with
  `Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs:708-715` (`TerrainSurfaceAt`). The receivers come from `GradeTerrain`
  (`OBBRenderer.cs:746-773`).
- What it violates: ADR 0047, amendment "The terrain casts": "... so terrain does not shadow itself". The owner's rule is that a shadow
  is never wrong, only absent or present as in-world.
- Cause: the receiver at pixel c sits at region `(c + 0.5)` (at 256 px), at the height of the exact sample c. The caster triangles have
  their corners at integer metres, at the heights of the half-samples `c - 0.5`. So every receiver lies at the centre of a caster cell, on
  its diagonal, and the caster there is the average of two bilinear half-sample heights, not the sample height. On planar ground the two
  agree exactly, which is why `FlatAndSlopedGroundNeverShadowsItselfAtAnyAngle` passes. On concave ground (a valley, a ditch, the foot of
  a slope, the troughs of rolling hills) the caster lies above the receiver. For a V of slope k the gap at the bottom is 0.5 k. The lookup
  absorbs only 0.04 m (normal offset) plus 0.02 m (constant bias) plus a slope term that is near 0 where the ground faces the projector.
- Evidence (probe `P03_TerrainSelfShadowOnCurvedGround`): no prims at all, one downward projector 12 m up (FOV 1.5, radius 20), 256 px,
  each scene rendered with `CastProjectorShadows` true and false. Any difference must be terrain shadowing itself:

  | terrain | lit px | px darker with shadows | darkest ratio |
  |---|---|---|---|
  | flat | 484 | 0 | 1 |
  | plane, slope 0.3 | 7134 | 0 | 1 |
  | ridge, k = 0.5 (convex) | 24286 | 0 | 1 |
  | parabola, c = 0.1 (gap 0.05 m, under the bias) | 276 | 0 | 1 |
  | V valley, k = 0.25 | 372 | 12 | **0.000** (black) |
  | V valley, k = 0.5 | 306 | 22 | **0.000** |
  | sine hills, amplitude 1 m, period 10 m | 556 | **52 (9 %)** | **0.000** |

  The affected pixels lose the whole diffuse term, not a partial edge. Review image: `artifacts/brief-04-review/images/review03-valley-on.png`.
  At other tile sizes the receivers sit elsewhere in the cell. The gap changes but does not go away.
- Suggested fix: make the terrain casters pass through the receivers. Either put their vertices on the picture's own receiver lattice
  (pixel centres, at the heights `GradeTerrain` uses), or give terrain-only comparisons a bias of at least the per-cell triangulation error.
  That error is computable as the maximum, over the cell, of |sample height minus the caster plane|. Or rasterize the bilinear terrain more
  finely near receivers. Whichever is chosen, keep "terrain does not shadow itself" true by construction, not by bias tuning.
- Test: renders over V-valley, parabola (c of 0.2 or more) and sine terrains with no prims, at 256 px and at least one other size
  (e.g. 512 px). Assert shadows-on equals shadows-off byte for byte. The existing planar test cannot catch this.

### M1 (medium) The shadow budget is charged per projector before any frustum or facing test, so ordinary builds can fail a tile, and in batch mode the whole run

- Where: `ProjectorShadow.cs:312-332` (`Reaching` is a sphere-to-bounding-box test; `Add` charges `reaching.Length` per triangle) and
  `OBBRenderer.cs:586-602` (every drawn triangle of a prim, front- and back-facing, is collected before culling). The budget is
  `ProjectorShadowBudget.DefaultMaxTriangles = 262 144`, the same figure as the picture's whole triangle budget.
- What it violates: the brief says the budget bounds "one depth raster of the triangles in its frustum", and "the 128-light cap and the 30 m
  reach already bound the work". The ADR's budget is described as the rasterizer's own triangle budget. The picture charges only
  on-screen, front-facing triangles (`SurfaceRasterizer.cs:97-101`). This budget charges about twice that many triangles for each projector,
  including those behind it and outside its frustum.
- Evidence (probe `P04`): the parametric mesher produces a box at 12 triangles, a cylinder at 48, a hollow box at 32, a sphere at 120 and a
  torus at 288. A 30 m reach covers about a seventh of a region. Twelve thousand triangles within reach (100 cylinders and 60 spheres, probe
  `P05`) passes with 16 projectors at about 192k. The same club fails at 22 projectors. A 30 000-triangle build fails at 9, and a
  sculpt/mesh-heavy one fails sooner. The tile then fails. In batch mode one failed region aborts `Parallel.ForEachAsync`
  (`Program.cs:188`, then `Program.cs:73`), so no zoom tiles are rebuilt for any region. Before P2 these regions rendered.
- Suggested fix:
  - Before charging, test each triangle (or each prim's bounding box) against the projector's frustum (four side planes plus near and far),
    and skip triangles that face away from the origin. Both tests are cheap and exact for culling.
  - Charge each caster triangle once per render, or set the budget on the culled count.
  - Record the expected headroom with a measured region of the development grid, for example a count printed by the dev-grid render.
- Test: a scene with N projectors and a prim set entirely behind them or outside their frusta must not spend any of the budget. A busy-build
  fixture must stay within budget with the 16 projectors a club might have.

### L1 (low) Downward-only faces now read their textures, which adds reads, warnings and timeout failures the picture never needed

- Where: `OBBRenderer.cs:590-599`. When any projector's sphere reaches a prim, `GetFaceTextureAsync` runs for faces with only downward
  triangles. Before, it never ran for them.
- Effect: extra asset reads and decodes, `TextureDecodeException` warnings, and a read deadline (`TimeoutException`) on such a face now fails
  the tile. `scope.Use` also records those textures in the region's processed file. ADR 0047's cost paragraph does not mention any of this.
- Fix or test: document it, or apply the frustum and facing culling of M1 before the texture lookup. Test: a deadline on a downward-only face
  outside every frustum does not fail the tile.

### L2 (low) "The kept set is exactly what it was before" does not hold for projectors that give no light

- Where: `OBBRenderer.cs:686-699` drops a projector with FOV 0, a non-finite value, a missing or non-unit rotation, or a zero x or y scale
  (`Projector.Create` returns null) **before** `SceneLights.Create` ranks and caps. Before P1 such a prim was a point light that held a
  slot, so in a region over the 128 cap another lamp now moves in. Probe `P02` shows FOV 0 yields no scene light.
- Violates: ADR 0047 "Reach, cells and the cap": "the set of kept lights is exactly what it was before this record".
- Fix: qualify the sentence. The behaviour itself is reasonable. The test `AProjectorRanksAsThePointLightItWouldBe...` covers only valid
  projectors.

### L3 (low) Casters omit prims the viewer would cast, and the ADR's list of limits leaves these out

- Small prims are dropped by the geometry query (ADR 0044: no axis over 1 m), so a lattice, railing or plant pot of sub-metre prims never
  shadows a projector.
- Prims wholly off the tile square are skipped before triangles (`OBBRenderer.cs:560`).
- ADR 0047 names translucent faces and neighbours as limits but not these two. The consequence is that a projector's light passes through
  small objects. Add both to the limits.

### L4 (low) A wide FOV detaches shadows from their casters, and no shadow test uses a FOV above 1.5

- Where: `ProjectorShadow.cs:159-163`. The slope bias is 1.5 texels times tan(theta), and texels grow as 1/tan(FOV/2).
- Evidence (probe `P06`): a 0.1 m wall 2 m tall standing 6 m off the axis of a projector 10 m up. The first shadowed ground receiver is:

  | FOV (rad) | leak |
  |---|---|
  | 2.0 | 0 |
  | 2.8 | 0.27 m |
  | 3.0 | 0.52 m |

  Halcyon's ceiling is 3. A few isolated acne receivers also appear on flat ground with a wall present (1 of 6329 at FOV 2, 2 of 16331 at
  FOV 2.8). These are near the shadow edge and may be filter edges.
- The ADR names the coarse texels but not the leak. The tests (`AShadowTouchesItsCasterWithoutPeterPanning`, the acne test at FOV 1.2) do
  not cover wide FOVs.
- Fix: cap the slope term in metres or by texel size, or add a wide-FOV fixture and record the expected leak.

### L5 (low) No memory figure for the caster lists, and they count against every concurrent render

- Where: `ProjectorShadow.cs:290-332`. A `ShadowCaster` is about 144 bytes (a Guid, three `Vec3`, a reference and three
  `TextureCoordinate`), copied into each reaching projector's list.
- At the budget that is about 36 MiB, and up to about twice that during `List` growth, on top of the 32 MiB of maps. Multiply by
  `MaxParallelism`, which is unbounded by default.
- `docs/rendering.md:317-318` says only "bounded by the projector shadow budget". State the figure next to the other large-tile numbers.

### N1 `ChargeTriangles` is dead and its comment is wrong

`ProjectorShadow.cs:123` and `:185-186`. The field is set to false for terrain, but `Raster.Add` never charges triangles, whatever its value.
The comment says it "charges only casters added here (tests without a collector)", which does not happen. Remove the field, or make it do
what the comment says.

### N2 The ADR says a zero scale axis is "evaluated literally", but the map gives no light

ADR 0047 "Limits". With scale.x or scale.y of 0, the aspect or `xScale` is not finite, so `Projector.Create` returns null: no light. For
scale.y = 0 the viewer has aspect infinite, near 0 and `glm::perspective` finite, and lights a fan along the centre column of the texture.
Halcyon's minimum scale makes this unreachable. Reword the limit.

### N3 The width of a missing texture in the viewer is not quite "undefined"

`LLImageGL::getWidth` (`llimagegl.cpp:2034-2042`) returns `max(mWidth >> discard, 1)`, and `mWidth` starts at 0 (`:549`). An image that is
never sized therefore reports width 1, giving `proj_lod` 0. It is the shader's edge fade (`0/0`) that is undefined. The choice of 128 is
still fine, since the grey is uniform and only the edge fade differs. Correct the explanation.

### N4 `docs/rendering.md:275` overstates the non-finite rule

It reads: "a light image without a light parameter, or with a non-finite value, is no light". A null-texture light image with a NaN value is
an ordinary point light (`ExtraParams.TryReadLight`; probe `P01`). Say "a projector with a non-finite value".

### N5 The facing test changed for NaN

`OBBRenderer.cs:591-593`. The old code was `ZOfCrossDiff <= 0 → skip`. The new `upward = ZOfCrossDiff > 0` also skips a NaN cross product,
which the old code passed to the rasterizer. This needs finite vertices whose products overflow (scales near 1e19 and beyond), so it is only
a strict-identity caveat, not a practical one.

### N6 A genuine 32-texel image is treated as a 512-texel one

`Projector.cs:56` (`>= MaximumAxis`). The rule cannot tell a capped chain from a real 32 px image, so a 32 px projector blurs on the scale of
a 512 px one. ADR 0047 already records the cost of not keeping the source size. Mention this edge case there too.

## Viewer and Halcyon claims checked (Firestorm e5a7184a, Halcyon working tree b8677802, whose relevant lines match the ADR's b0b17690)

Confirmed:

- **The parameter.**
  - `LLLightImageParams` defaults to a null texture with (pi/2, 0, 0), and `unpack` reads the UUID then a `Vector3`
    (`llprimitive.cpp:2205-2225`).
  - `verifyLength` runs for unpack too, because a pointer buffer sets `mWriteEnabled = true`. A failed field does not move the cursor
    (`lldatapacker.cpp:639-705`, `.h:212-222`). So an entry of 12 to 15 bytes sets the floats, and one of 16 to 27 sets only the texture.
  - Every entry goes into the one block via `getExtraParameterEntryCreate`, and `unpack`'s result is ignored
    (`llviewerobject.cpp:1634-1647`, `6949-6967`).
  - `isLightSpotlight` is texture not-null (`llprimitive.h:353`). `getIsLight` reads only the light parameter (`llvovolume.cpp:3480-3484`).
- **The frustum.** `setupSpotLight` (`pipeline.cpp:10088-10155`): the axis, `dist`, near `dist`, far `1.5r + dist - scale.z`, fovy and the
  `scale.x / scale.y` aspect, `glm::perspective` and the 0.5 bias all match `Projector.Create` and `TryProject`, including the sign of
  `clipZ` and the strict tests.
- **Lighting and texture.**
  - `clipProjectedLightVars` (`deferredUtil.glsl:138-155`) tests only the sphere and `z < 0`. The legacy branch adds `z > 0` and
    `0 < u, t < 1`. There is no far test.
  - `calcHalfVectors` clamps `n.l` to at least 1e-6.
  - The fade multiplies colour and alpha, so it counts twice.
  - The ambiance is sampled at `proj_lod`, not `proj_ambient_lod`, which is declared but unused. Its formula and its cap at `1 - lit` match
    `AmbianceAmount`.
  - The legacy weight is `max(dot(-l, n), 0)` (`spotLightF.glsl:218`). The final `max(…, 0)` is applied per light.
  - `srgb_to_linear` matches `WaterFog.SrgbToLinear`.
  - Decoded rows run bottom up (`llimagej2coj.cpp:917`). Textures use `GL_RGB8` and wrap by default (`llimagegl.cpp:1406`, `:566`).
  - The default image is generated 128 x 128 `0x7f` under `#if 1` (`llviewertexture.cpp:391-420`). A texture with no GL name binds it
    (`llrender.cpp:248-256`).
- **Shadows.**
  - The spot shadow frustum uses near `dist + 0.01` and far `dist + 1.5r` (`pipeline.cpp:11548-11580`).
  - `GL_CULL_FACE` is enabled in `renderShadow` with `glCullFace(GL_BACK)`, and the light's own drawable is skipped (SL-11353,
    `pipeline.cpp:3480`).
  - The defaults are 0.04 offset and -0.0002 bias, with a 5-tap PCF (`shadowUtil.glsl:73-94`, `197-230`).
  - Alpha cast rules: `minimum_alpha`, then `< 0.05` is discarded and `< 0.88` dithered (`shadowAlphaMaskF.glsl`).
  - Not in the ADR, and irrelevant to a map: viewer spot shadows also fade out with camera distance (`shadow_clip`).
- **Halcyon.** `ReadProjectionData` needs 28 bytes or more. The FOV is clipped to 0..3 (NaN passes) and the ambiance to at least 0 (NaN
  passes).
- **The ADR's points of difference from the brief.** I confirmed every place where ADR 0047 refines or contradicts the brief, eight in all:
  1. the 12 to 15 byte cursor;
  2. no far gate;
  3. the `n.l > 0` guard is always true;
  4. the double fade;
  5. `l_dist` is measured from the prim's centre;
  6. filtering in encoded values;
  7. the ambiance is at `proj_lod`;
  8. P2's four omissions (culling, own prim, 0.04 offset, 0.598 alpha).

  None is refuted. Two refinements: N3 (the missing texture's width) and the camera-distance fade above.

## Checked and found sound

- **The `0x40` read** (probe `P01` and code). Probe `P01` checked:
  - field-by-field overlay and the last-entry rules (28 then 13 bytes: texture kept, floats replaced; 28 then 20: texture replaced, floats
    kept; under 12 bytes: no change; a 5-byte-only entry gives the default, so a point light);
  - a later null texture reverting to a point light;
  - NaN or infinite values in each field (no light with a texture, a point light with a null texture);
  - count and length fields of 0xFFFFFFFF (refused, no exception);
  - 64 entries of 1000 bytes (the last wins), and 65 entries refused.

  From the code: allocation and looping are bounded by the existing 65 536-byte and 64-entry limits. A `0x40` without a `0x20` gives no
  light. The byte pattern and filters of the light query are unchanged (PCode 9, State 0, the 0x60000001 moving flags on the prim and its
  root, the altitude bound). NULL or out-of-range rotation and scale do not fail the read.
- **Frustum and texture.** Axes and child composition match the geometry loop. The gate's sign is right. Points behind the origin are
  rejected. A frustum with far less than near is evaluated literally and lit nothing reachable (probe `P02`). Wrapping is bilinear, levels
  are trilinear, and the mip-chain mapping (ambiance on the 1 x 1 or 1 x 2 level as in the viewer) is right. Orientation tests fail if the
  image is mirrored or turned 90 degrees (four quadrants checked at two yaws). Grey is used for missing, undecodable and non-texture assets.
  `GetIfPresentAsync` keeps `GetAsync`'s behaviour, does not memoize misses, and keeps cancellation and late-read authority.
  `TextureSummaryCodec` keeps every level, so warm and cold caches give the same projection.
- **The raster.**
  - Near-plane clipping, perspective-correct 1/w, depth and UV are right. The back-face sign is right for counter-clockwise outward winding,
    and terrain winding faces up.
  - Bounds are clamped, and .NET's saturating double-to-int keeps huge or 1e300 casters at at most 65 536 texel tests (probe `P08`).
  - **Determinism holds:** 3000 random casters at FOV 2.5, shuffled three times plus four parallel builds, gave bit-identical maps (probe
    `P07`). The `(float)` store is monotonic, so the minimum is order-free.
  - A budget exception leaves no unmanaged state: the maps and lists are managed and the bitmap stays with the caller.
- **Order and identity.** Lights are resolved before geometry only when the environment is on. With no projector, `casters` is null, the
  geometry loop takes the old path (except N5), and `BindProjectorTexturesAsync` returns the same lights. **The existing EnvironmentLight,
  EnvironmentShadow and plant goldens all pass unchanged at HEAD** (they were not edited in the diff), as do every Projector test and the
  plant tests.
- **Visibility.** Only drawn triangles with a non-null sampler and texels at alpha 255 cast. Invisible, transparent, omitted-mesh,
  failed-sculpt, budget-omitted plant and moving prims never cast. A projector's light follows the light query's rules (attachments and
  moving prims excluded), so a prim the picture omits by ADR 0038 does not light the map. One gap: a sub-metre or off-tile prim can still
  shine without casting (L3).
- **Docs.** The ADR index row, the supersession notes in 0034 and 0035, and `database-compatibility.md` are accurate. ADR 0047 is honest
  that nothing was compared with a viewer, that the database counts are pending, and that the constants are provisional, apart from the
  overstatements noted in L2, N2 and N3.
