# Brief 04 review 02: E2+E3, light query, E4, E5 (c58d5d2..4424159)

Reviewer: fresh-context adversarial pass, 2026-11-28. Scope: `git diff d74a455..4424159` (c58d5d2, 311b9aa, 171eb03, 4424159). The R+E1 baseline
(d74a455, review 01) was not re-reviewed except where the later commits interact with it. Nothing in the repository was edited except this file;
every probe ran in disposable `git archive` exports in the session scratchpad with `-p:ArtifactsPath=<scratchpad>/art-review2/{base,head}`,
`HalcyonLibraryRoot=artifacts/vendor/halcyon/captured-02` and `HalcyonSnapshotId=14ace1aa...a9`.

Counts: blocker 0, high 0, medium 1, low 6, nit 5.

## Default equivalence: verified by rendering

A scratch NUnit probe (`ReviewProbe`, built from `EnvironmentScene` plus `Fixtures`, which use only APIs that exist at both commits) rendered 48
default-path scenes through `OBBRenderer.RenderAsync(terrain, location, prims, bitmap)`, both in an export of the starting commit **926edee** and in an
export of **HEAD 4424159**. The scenes: the E1 islands scene, and a 46-prim scene (random rotations and heights, 1/3 translucent, fullbright faces,
glow faces, valid 16-byte light parameters, malformed 12-byte light parameters, six coplanar boxes on the same top row to exercise the depth/Order
tie-break and the cached sort) over islands, flat ground just above water and a submerged slope. Each at pixel scales 2, 16, 128, 256, 512 and 1024,
with no overlay and with a **non-uniform gradient** water overlay. **All 48 SHA-256 pixel hashes are identical** between 926edee and HEAD
(the islands 256 px plain hash is `BA0FC6CE...A60A`, the committed `GoldenPlain`). A second HEAD-only probe rendered the 46-prim scene through the new
entry point with `field = null`, `EnvironmentField.Uniform(EnvironmentFrame.Default)` and a parcel field of all-default frames (a NULL-bitmap parcel and a
half-region parcel); at 2, 128, 256 and 512 px all three hashes equal the null-path hash. Code reading agrees: with `pixels == null` the terrain pass,
`DrawObjectsAsync` (`faceEmissive` null, `if (sampler == null) continue;` equivalent to the old guard, `BuildLooks`/`SceneLightsOf` not evaluated behind
`?.`), `SurfaceRasterizer.Draw` (`Grade` returns the fragment colour for a null light; the overlay delegate, now always passed, is only used when a frame is
non-null) and the haze are byte-identical; the light, parcel and shadow reads are never reached (`ResolveFieldLightsAsync` returns before `LightSource`,
`ResolveRegionEnvironmentAsync` returns null before any read). With `Enabled=true` and a default region, the parcel query does run (documented cost).

## Findings

### M1 (medium) 4096 px cost is per render, multiplied by default full parallelism, and the worst case is chosen by parcel owners

- Where: `Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs:580-586` (field plus `field.Clone()` per extra direction, all kept in
  `PixelEnvironment` until `Draw` finishes), `OBBRenderer.cs` `RenderAsync` (`terrainColors = new SKColor[w*h]`), `EnvironmentField.MaxShadowDirections`;
  ADR 0036 line 99.
- Requirement: 2 (resource cost at pixelScale 4096; can a hostile region cause unbounded memory/CPU).
- Evidence: `ConfigurationValidation.cs:13` allows PixelScale up to 4096; `Program.cs:169` renders regions with `Parallel.ForEachAsync` and
  `Startup.MaxParallelism` defaults to -1 (unbounded); one `OBBRenderer` instance is shared (`TileGenerator.cs:52`). Per non-default render at 4096 px
  the new allocations are `terrainColors` (16.8 M x 4 B = 64 MiB) plus one float plane per shadow direction (64 MiB each, up to 4 = 256 MiB) on top of the
  64 MiB bitmap and the rasterizer's own arrays: roughly 320 MiB extra per render, times the number of concurrent renders. The 4-direction case needs only
  four parcels with different sun azimuths, which parcel owners (not the operator) set through the viewer. Nothing bounds the aggregate. The figures are
  extrapolated, not measured (ADR 0036 says so); ADR 0036's own arithmetic ("256 MiB of planes, plus 64 MiB for the field and one transient clone") double
  counts: the field is consumed by the last sweep and *is* the fourth plane, so the planes total 256 MiB including the field, but `terrainColors` is
  omitted from that sentence. Bounded per render, so not a blocker; it is a capacity hazard on large-tile, many-core deployments with environments on.
- Suggested fix/check: measure one 4096 px render with 4 directions (peak RSS) and record it; scale the direction cap by pixel count (for example a
  budget of 2 x 16.8 M plane floats per render) or store planes as `Half`; document the per-render peak and advise `MaxParallelism` for large tiles in
  `docs/rendering.md` / operations docs.

### L1 (low) The custom-water overlay is mirrored between terrain and prims (E1 baseline, carried into E2 and claimed by E5 tests)

- Where: terrain pass `OBBRenderer.cs:401` and E2 `GradeTerrain` `OBBRenderer.cs:648` call `OverlayWater(..., x, y)` with `y` the south-origin loop
  index (the pixel is written at image row `yr = H-1-y`); the rasterizer's overlay delegate `OBBRenderer.cs:593` receives `y` = the **image row** from
  `SurfaceRasterizer.CompositeRow`.
- Requirement: 1/8 (E1 pixels, overlay "as before"); 6 (tests pin the claim).
- Evidence: code reading. `_waterOverlay[x, y]` is indexed in overlay-image coordinates; for the same image pixel the terrain uses overlay row `H-1-r`
  and a submerged prim uses row `r`. With a non-uniform overlay, a sunken prim in a custom-water region shows the vertically mirrored overlay of the water
  around it. Default-path prims are consistent (they fog toward the painted terrain pixel). Every overlay test (`EnvironmentScene.WriteOverlay`, E5
  "with and without the overlay") uses a **uniform** 16x16 overlay, so the mismatch cannot be detected; my gradient-overlay probe exercised only the
  default path, which is unaffected. The delegate was introduced by the review-01 F1 fix in d74a455; E2's `GradeTerrain` copied the terrain convention.
- Suggested fix/check: pass `H-1-row` (or the terrain's `y`) to `OverlayWater` in the rasterizer delegate, and add a custom-water render with a gradient
  overlay and a submerged prim whose overlay must match the neighbouring water pixel.

### L2 (low) Phase 2 transfers before it checks; the "race costs a parcel, not memory" claim is not what the code does

- Where: `Source/DataReader/Entities/ParcelEnvironment.cs:163-166` (SQL guard is the per-column 512 KiB only), `:107-109`; ADR 0036 line 52.
- Requirement: 2 (4 MiB cap).
- Evidence: phase 1 budgets 4 MiB on measured lengths; phase 2 selects each chosen parcel's text with `CASE WHEN OCTET_LENGTH(...) <= 512 KiB`, so if
  columns grow between the phases up to 128 x 2 x 512 KiB = 128 MiB is transferred and decoded (about 256 MiB of UTF-16) before the C# budget drops the
  parcel. Also, the C# re-check uses `continue`, so a later, smaller parcel can still be included, while phase 1 and the ADR say the first parcel past the
  budget "ends the list". Needs concurrent writes inside one render's window; Halcyon validates each column at 512 KiB, so this is a contrived race.
- Suggested fix/check: bound phase 2 by the phase-1 size (`CASE WHEN OCTET_LENGTH(day_cycle) <= @len_i`, or one `IN` list per parcel with its measured
  length), and make the C# re-check `break` to match the documented order; or reword the ADR.

### L3 (low) The "sweep equals the definition" test re-implements the digitization it checks

- Where: `Source/UnitTests/Environment/HeightShadowTests.cs:205-261`; ADR 0035 lines 64-65 ("an independent per-pixel march of the definition").
- Requirement: 3, 6.
- Evidence: the reference `Raw` walks the *same digital ray* (`upMinor = minor0 + R(n) - R(n - m)`, same `stepLength`, same step axis) and applies the
  same sub-pixel blend, so it proves the O(pixels) recurrence equals a brute-force max over the digital ray, not that the digital ray approximates the
  geometric ray. The geometric check is `ObliqueLightsShadowTheGroundWhereTheRayHitsTheBox` (ten azimuths, ray-box intersection, +-2 px margins) and the
  analytic `h / tan(e)` length tests (four axes, tolerance about one pixel). Together these are adequate, and my reading of `Sweep` agrees (bin bijection
  per step, `bin` continuity across steps so no stale carry, light-side start `s = steps-1-n` for `major > 0`, east = +column, north = -row, reach on the
  maximum's age). The digital pixel can be up to about one pixel (two half-pixel roundings) off the true ray in the minor axis, not half a pixel.
- Suggested fix/check: reword ADR 0035 ("checks the recurrence against a brute-force march along the same digital ray; geometry is checked against
  ray-box intersection") and state "about one pixel" for the minor-axis error.

### L4 (low) Golden hashes of non-default scenes depend on libm

- Where: `Source/UnitTests/Rendering/EnvironmentLightTests.cs:445-467`, `EnvironmentShadowTests`, parcel review goldens.
- Requirement: 6.
- Evidence: the graded pixels go through `Math.Exp` (`SkyLight`, `Haze.Terms`), `Math.Pow` (`WaterFog.SrgbToLinear/LinearToSrgb`, gamma soft clip, the
  haze glow) before 8-bit rounding; .NET defers those to the platform C library, so a different glibc or Windows CRT can flip a rounding tie and break a
  hash without any code change. Same pattern as the E1 goldens, and the tests pass here; not run on CI or another OS.
- Suggested fix/check: run the golden tests on the CI image once and record that it is the reference platform, or add a tolerance-based comparison
  for non-Linux runs.

### L5 (low) Parallel-render tests never share one renderer instance, which is the production topology

- Where: `EnvironmentLightTests.cs:285`, `EnvironmentShadowTests.cs:308` (each render constructs its own `OBBRenderer`); production shares one
  (`TileGenerator.cs:52`).
- Requirement: 5.
- Evidence: by reading, no pixel-affecting state is shared: per-render objects only, the statics are immutable `Lazy` defaults, the new dictionaries
  are `ConcurrentDictionary` used only for warning de-duplication (a check-then-set race can at worst repeat a warning). But the tests would not catch a
  future shared-state regression, and `LastShadowMilliseconds` (see N2) is shared.
- Suggested fix/check: run the parallel cases through one renderer instance.

### L6 (low) The shadow sweep is not cancellable inside a pass

- Where: `Source/Anaximander/Environment/HeightShadow.cs:140-189`; `OBBRenderer.cs:583-587` checks only between directions.
- Requirement: 5.
- Evidence: one sweep is 0.34-0.39 s at 4096 px (ADR 0035, Debug), so a cancelled render can run on for up to about 1.5 s with four directions.
  `BuildHeightField`, `GradeTerrain` and the haze loops do check per row/column. No partial output can be persisted (cancellation still throws after the
  sweep), so this is latency only.
- Suggested fix/check: pass the token into `Cast` and check it every few hundred steps.

### N1 (nit) Brief status rows are stale

- `docs/execution/brief-04.md:33` and `:36` say "uncommitted" for stages that are committed; `:34` (E2 prim lights) still records the limitation that
  small lamp prims never reach the map, which the 311b9aa amendment closed.

### N2 (nit) `LastShadowMilliseconds` is a per-render diagnostic on a shared instance

- `OBBRenderer.cs:71, 575, 588`: concurrent renders overwrite it, so a reading belongs to an arbitrary render. Harmless to pixels; tests read it only
  with private renderers. Return it with the render result, or document it as test-only.

### N3 (nit) ADR 0034 says "the viewer's CPU light values" but follows the shader

- `docs/adr/0034-environment-light-and-haze.md:47`. Firestorm `LLSettingsSky::calculateLightSettings` (llsettingssky.cpp:1733-1734) also multiplies the
  sunlight by `getLightTransmittance(max_y)` = `exp(-(blue+haze) * density_multiplier * max_y)`; the implemented direct term matches the shader
  `calcAtmosphericVars` (`sunlight *= exp(-light_atten / max(1e-6, lightnorm.y))`), not the CPU. Choosing the shader is reasonable. Say so explicitly, and
  note that dense air therefore dims the sun less than the viewer's CPU values would.

### N4 (nit) ADR 0036 memory sentence (see M1)

- `docs/adr/0036-...md:99-100`: the field is the last plane, not an extra 64 MiB, and the `SKColor[]` terrain colours (64 MiB at 4096) are the item to add.

### N5 (nit) Light direction geometry assumes a unit vector

- `HeightShadow.TryGetLightGeometry` (`HeightShadow.cs:70-78`): a finite but huge vector overflows `horizontal` to infinity, so east and north become 0
  and `slope` is NaN. The plane is then NaN and `Occlusion` returns 0 (lit), which is harmless; frames always carry unit directions (the frame codec checks
  `Unit()`). Guard with `double.IsFinite(horizontal)` for robustness.

## Verified OK

- **Default equivalence** (requirement 1): 48 rendered hashes identical between 926edee and HEAD, plus new entry points with default frames and
  all-default parcel fields equal to the null path (above). E1 water-only goldens, `GoldenPlain`/`GoldenOverlay` and the parcel "byte-identical to the
  starting commit" tests are unchanged lines in the diff. `Fragment.Index`, the cached `Sort()` (same input order and the same algorithm, so the same
  permutation; `IsAbove` is a total order on (Depth, Order), so the list order cannot change a winner) and `FaceNormal` add data only. `LightGrade.Irradiance(n, 0)`
  multiplies by exactly 1.0, so the shadows-off picture is the pre-E4 arithmetic bit for bit, which is what the regenerated-golden test pins.
- **Regenerated goldens** (6): noon, dusk, moonlit, strip-b and strip-c changed; night (no body up), fog and strip-a kept their hashes. Fog is plausible
  because the dense-fog haze map has `a` near 0, so shadows under it round away. `EnvironmentShadowTests` asserts that `CastShadows = false` reproduces the old
  values, so the only E4 change to those pictures is the shadow layer.
- **Full container-free suite at HEAD** in the scratch export: see "Test run" below.
- **ExtraParams** (2): sculpt framing and refusals unchanged (`count > 64`, `> 65536`, trailing bytes, sculpt length 17, type 1..5, non-empty asset);
  light length must be exactly 16; NaN/Inf refuse only the light; radius 0..20, cutoff 0..180, falloff 0..2 clamped; a repeated light spoils both; a malformed
  light never refuses the blob; the old overload ignores lights. Colour bytes are linear: Firestorm `LLLightParams::unpack` calls `setLinearColor(LLColor4(color))`.
  Attenuation matches `calcLegacyDistanceAttenuation` (deferredUtil.glsl:95-104), with size `1.5 * radius` and falloff `0.5 * falloff`.
- **Light query** (2): parameterised region id, byte bounds and LIMIT; `LOCATE(0x200010000000, ...)` is a binary pattern (kind 0x0020, length 16 LE), a
  prefilter only, with the true parse in C#; PCode 9 and State 0; same 766 m bound; `ORDER BY pr.UUID` plus `LIMIT 4097` gives a deterministic, reported cut;
  an orphaned child (NULL joined root) is skipped and a present but malformed root still throws; neighbours are shifted like geometry; the renderer keeps the
  geometry loop's in-region altitude bound; it runs only when some frame is non-default and not light-neutral.
- **Parcel reads** (2): three phases on one connection with the linked deadline; phase 1 only for non-NULL `day_cycle`, 128+1 rows in `parcel_id` order;
  per-column oversize measured and never transferred; bitmap transferred only when `OCTET_LENGTH = 512`, NULL means the whole region, other lengths are
  reported; missing `land` row is `NoLand`; 1146/1054 handling probes once and lets a second 1054 or a missing `land` table fail; other failures go through
  `ReadFailed`. `parcel_environment` is utf8mb4, so `OCTET_LENGTH` equals the UTF-8 byte count used in C#. `parcel_id` ordering under
  `utf8mb4_unicode_520_ci` agrees with C# ordinal ordering of lowercase `Guid.ToString("D")` (fixed hyphen positions, `0-9 < a-f` in both).
- **Bitmap decode and orientation** (2): `Contains` is bit `cell & 7` of byte `cell >> 3`, cell `y*64+x`, row 0 south, as in Halcyon
  `LandObject.convertLandBitmapToBytes` (y outer, x inner, LSB first, read at 75d9dac3). `CellColumn`/`CellRow` are exact integer maps of the pixel centre,
  in range for 2..4096, and flip row 0 to north. `PixelEnvironment` and the tests use the same functions.
- **Overlap, dedupe, caps** (2): lowest ordinal id wins whatever the arrival order; a parcel that owns no cell is never resolved; dedupe by value
  (`HasSameValues`) and the region frame at index 0; past 32 frames a parcel shows the region's frame with one warning; past 4 directions a frame is lit
  without cast shadows; all loops are bounded (128 x 4096 cell tests, at most 128 resolutions under the 4 MiB text budget, at most 4 sweeps).
- **Gate** (2): no row or `allow_parcel_override = 1` reads parcels, 0 or a missing EEP table/column reads none, matching Halcyon
  `EnvironmentState.AllowLocked` (`m_region == null || Row.AllowParcelOverride`); a parcel whose cycle is NULL, oversized or unusable shows the region's
  frame and its script layer is dropped (Halcyon `EnvironmentState.cs:135`, `day == null && !region`).
- **Shadow sweep** (3): reading of `Sweep`: the per-step bin map is a bijection; a bin's line changes by 0 or 1 per step, so no ray re-enters and no
  carry goes stale; the light-side start and the sign convention (east = +column, north = -row) are right; `NoCaster` clamping and the `Valid` threshold
  keep non-finite or very low inputs out of the blend; tangent is clamped to at least 1e-3 and the vertical, below-horizon and non-finite cases return
  `None`; indexing stays in bounds (`shift` covers the most negative intercept). No float self-shadowing on flat ground: the minimum drop
  (`0.0625 m * 1e-3`) exceeds the float half-ulp of heights under about 1000 m, and the smoothstep makes any residual invisible. Receivers use the same
  terrain sample as the field (`TerrainDepthAt`) and are clamped to the water.
- **Light math** (4): flat ground in the default sky has gain exactly 1 and the default elevation at another azimuth is byte-identical on flat ground
  (identical expressions, so the ratio is exactly 1 and the sRGB round trip is the identity); neutral-stage skipping uses the same 1e-6 tolerance as
  `IsDefault`; the order is light (with shadow), then water fog, then haze in both `Compose` and the renderer; emissive faces skip the grade and the shadow,
  and haze still applies to them; the 128-light cap ranks by power with a total canonical tie-break, then sums in canonical order; the grid is bounded by the
  30 m reach; channels are clamped 0..1 before rounding; the haze glow term matches `calcAtmosphericVars` for a straight-down view
  (`pow(glow.x, glow.z) + 0.25`); the moon uses the sunlight colour (Firestorm `getMoonlightColor` returns `getSunlightColor`).
- **Face normal orientation**: the rasterizer's positive-area test on `(a, c, b)` in the y-flipped image is the z component of `cross(b - a, c - a)`, so
  every drawn face has a normal with positive z, consistent with `FaceNormal`.
- **E5 per-pixel**: a default-frame pixel takes every untouched branch (palette water, no grade, no haze, no shadow) inside a custom region; the terrain
  pass records `terrainColors` in both of its custom branches, so `GradeTerrain` never reads an unset entry; lights are region-wide and graded per frame.
- **Concurrency/disposal** (5): no new SKBitmap or SKImage in production code; no new mutable statics; per-render state only (apart from N2);
  cancellation is checked in the parcel loop, resolver, height field rows, terrain grade columns and haze rows, and throws, so a cancelled render is never
  returned as success.
- **Provenance** (7): `land.sql` equals Halcyon d881bc44 `database/halcyon-rdb-base.sql` lines 25-61 apart from a header comment; the six `provenance.json`
  SHA-256 values match both d881bc44 and 75d9dac3; the new LLSD fixtures are hand-written (CC0, README updated). No viewer code is copied: the cited
  expressions are re-derived and described.
- **AGENTS invariants** (8): no `.csproj`/props changes and no simulator references; notification, output lease, PNG cache, terrain parsing and
  texture-entry bytes are untouched (the TE is only read for fullbright and glow); the float height field is a derived shadow buffer, not terrain data
  (documented in ADR 0035). The ADR index lists 0034 (with the amendment), 0035 and 0036.

## Test run

Container-free suite at HEAD in a scratch export (`dotnet test Anaximander.slnx --filter TestCategory!=Integration`): **1038 passed, 0 failed**
(6 min, Debug, this machine). The count includes the two scratch probe tests (`ReviewProbe`, `HeadReviewProbe`), which exist only in the export.

## Not verified

- The Docker/MySQL tests (`ParcelEnvironmentReadTests`, `LightReadTests`, the other `Integration` tests) and `mise run test:integration`: not run.
  The SQL behaviour above is from code reading.
- Viewer comparison of any scene, a live Halcyon database, a real parcel-split region, operator grids.
- Measured memory or time at 4096 px with 1 or 4 shadow directions (M1 is arithmetic, not a measurement), and the Release build.
- Golden stability on CI (GitHub Actions) or on any OS other than this machine.
- An independent continuous-ray reference for the sweep beyond the committed ray-box and analytic-length tests (L3).
- Whether Halcyon will notify `Environment` for parcel environment or parcel boundary (bitmap) changes; if it does not, parcel edits reach the map
  only on the next render for another reason. The Halcyon notifier is outside this repository.
- The calibration constants (reference irradiance, haze map, glow, gamma soft clip, prim-light scale against sky irradiance): provisional by the ADRs,
  and judged here only for internal consistency.
