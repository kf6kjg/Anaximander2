# 0043. Light and shadow every region, the default environment included

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `LightGrade`, `EnvironmentField`, `PixelEnvironment`, `EnvironmentLook`, `SurfaceRasterizer` and `OBBRenderer` (Brief 03 branch, owner instruction 2026-11-29); container-free unit and render tests with re-recorded goldens after image review; a before/after render of the 13-region development grid (512 px); not compared with a viewer, not run against an operator grid; the 4096 px cost figures are one noisy machine
- Supersedes: None; replaces only the "default frame renders as before / its light, haze and shadow stages are skipped" parts of [0033](0033-region-environment-frame-and-water.md) (the calibration rule), [0034](0034-environment-light-and-haze.md) ("Neutral stages are skipped", lights ignored for neutral lighting, and the amendment's "Defaults are untouched" light-query gate), [0035](0035-environment-shadows-from-a-height-field.md) ("Neutral skipping") and [0036](0036-parcel-environments-as-a-per-pixel-frame-field.md) (the default-frame pixel's untouched pipeline and "Neutral and default behaviour"). Everything else in those records stands
- Superseded by: [0049](0049-the-default-environment-follows-eep.md), only the "What is kept" bullets on the gain normalization, the default frame's palette water, the default-haze skip and the void ocean tile's configured colours, and the Consequences' "only flat unshadowed ground in the default sky is" the old picture; amended by [0048](0048-environment-auto-detects-eep.md), only "its default stays `false`" (now `"auto"`; the owner's question in Consequences is answered there)

## Context

With `[Environment] Enabled`, a region whose frame equalled Halcyon's default (including a region with no `region_environment` row) was drawn
byte-identically to the renderer before environments existed, and so were default-frame parcels. The light grade (hillshade, face normals,
prim lights, gain), E4's cast shadows and E3's haze were all skipped for such a frame, and so for a frame that differed from the default only in
water or horizon colour. That rule was the Brief 04 owner reading "a region on the default environment renders exactly as today"
([0033](0033-region-environment-frame-and-water.md), [0034](0034-environment-light-and-haze.md)).

Owner instruction, 2026-11-29: "Lighting should be on everywhere, even if it's the default environment. I don't care about being the same as
previous versions." Most real regions are on the default environment, so under the old rule the opt-in changed almost nothing on a typical
grid: of the 13 regions of the development grid, nine are default and four have environments of their own.

## Decision

**Light and shadow for every frame.** With `[Environment] Enabled = true`, every frame is lit and shadowed by the same code, the default's included:
hillshade from the terrain normal, prim faces from their own normals, prim lights, the night grade and gamma as the frame gives, and E4's cast
shadows from the frame's sun (the moon when the sun is down) whenever that body is above the horizon and has colour. The default sun is about
73 degrees up in Halcyon's default cycle, so default-sky shadows are short and subtle by day (a 60 m tower casts about 18 m). Removed as concepts:
`LightGrade.IsNeutral`, `SkyLight.MatchesDefault`, `EnvironmentLook.IsNeutral`, `PixelEnvironment.AnyCustom`/`AnyLight`, the default-frame exclusion in
`EnvironmentField`'s shadow groups and the lighting gate of `OBBRenderer.ResolveFieldLightsAsync`. A frame that differs from the default only in
water or horizon colour has default lighting and is therefore lit exactly like the default frame. Parcels work the same: a default-frame parcel is
lit and shadowed in its own pixels, in its own sun direction, like any parcel frame.

**What is kept.**

- `[Environment] Enabled` stays an opt-in and its default stays `false`. `false` is the old flat path, with no frame, no read, no grade and no sweep,
  byte-identical to the starting renderer (the golden hashes of the starting commit still pin it).
- The gain normalization of [0034](0034-environment-light-and-haze.md) stays: flat, unshadowed ground in the default sky has gain exactly 1 and
  keeps its colour (every 8-bit value round-trips; a test pins it). Only slopes, faces and shadows change, plus lamp light.
- The default frame's **water** keeps the configured ocean/beach palette ([0033](0033-region-environment-frame-and-water.md)); only custom frames replace
  it with their fog. Its water surface is lit flat and can be shadowed: the lit colour shows through the painted water to the degree the prim
  fog's own transmittance `0.98^(16 * depth)` (min depth 0.1 m) allows, so a shadow reads in shallows and vanishes in deep water, as for custom
  water. Submerged prim fragments are graded and then fogged toward the painted water as before.
- **Haze** is still skipped for a frame whose haze map is the default's, because that is the identity by construction: the calibration is
  `a = atten.r / atten.r(default)` and `b = haze colour - haze colour(default) * a`, computed from identical inputs, so `a = 1` and `b = 0` exactly and
  the stage returns its input.
- The void ocean tile, flat renderer output, and anything with no region keep the configured colours. Seams stay hard.

**Cost.** The shadow sweep (O(pixels), 0.34 to 0.39 s at 4096 px in a Debug build per [0035](0035-environment-shadows-from-a-height-field.md)) now runs
for every enabled render, and every default region carries the memory that custom ones did: at 4096 px 192 MiB (bitmap, unfogged terrain colours,
caster field swept in place) instead of the bare 64 MiB bitmap, 256 MiB peak with two to four light directions. The light query (one bounded read
per region database plus neighbours) now runs on every enabled render. In a parcel split a default region frame takes one of the four shadow
directions. `Startup.MaxParallelism` remains the operator's bound on concurrent large renders. Measured figures are in Evidence.

## Consequences

Default regions now show relief and structures: hillside shading, roof pitch, tower and tree shadows and lamp light, on the map as on the
night and dusk regions. The enabled picture of a default region is no longer the old picture, by design; only flat unshadowed ground in the default
sky is. Operators who turned the setting on expecting default regions unchanged will see them change on the next render; the change is global and there
is no per-region opt-out. A frame that differs from the default only in water now also shows hillshade and shadows. The pixel cost, memory
and extra read above are paid by every region when enabled. The default setting stays `false` so that existing deployments change only when their
operator opts in; whether it should now default to `true` is the owner's call and is not made here. Known limits are those of 0034 to 0036: the
sun and the 55-to-73-degree reading of "about 55 degrees" aside, nothing was compared with a viewer, and the default frame values remain
provisional.

## Evidence

- Source: [LightGrade](../../Source/Anaximander/Environment/LightGrade.cs), [EnvironmentField](../../Source/Anaximander/Environment/EnvironmentField.cs),
  [PixelEnvironment](../../Source/Anaximander/Environment/PixelEnvironment.cs), [EnvironmentLook](../../Source/Anaximander/Environment/EnvironmentLook.cs),
  [SurfaceRasterizer](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs), [OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).
- Tests: [pure grade](../../Source/UnitTests/Environment/LightAndHazeTests.cs) (default grade runs, flat ground fixed point, slopes and shadow),
  [shadow function](../../Source/UnitTests/Environment/HeightShadowTests.cs), [field](../../Source/UnitTests/Environment/ParcelFieldTests.cs) (the default takes a sweep),
  [water scenes](../../Source/UnitTests/Rendering/EnvironmentWaterTests.cs) (disabled still the starting commit's hashes; default lit golden recorded after
  `environment-water-default-lit.png` was inspected), [light and goldens](../../Source/UnitTests/Rendering/EnvironmentLightTests.cs),
  [shadows](../../Source/UnitTests/Rendering/EnvironmentShadowTests.cs), [parcels](../../Source/UnitTests/Rendering/EnvironmentParcelTests.cs).
- Development grid (13 regions, 512 px, PNG), renders from before and after: the four custom-environment regions (Night, Fog, Dusk, Parcels Locked)
  are pixel-identical; the nine default regions differ, with hillshade, shadows of trees and prims and shadows on shallow water, and flat default ground
  unchanged.
- Cost, Release build, the same 13-region grid at 4096 px with `MaxParallelism = 1` (`Completed render` log lines, one noisy shared machine; the
  "before" run happened at a load average near 24 and the "after" run near 3, so the real increase is probably larger than shown): the nine default
  regions went from 30-46 s to 55-71 s per render (+17 to +27 s each, about +50 to +90 %), the four custom regions, which already paid for it, were
  unchanged within noise (85-110 s before, 85-97 s after). Peak resident set of the whole process 705 MiB before, 764 MiB after (one region at a time,
  so the +128 MiB of colours and field is partly reused by the garbage collector). The sweep alone is 0.34-0.39 s of that at 4096 px in a Debug
  build ([0035](0035-environment-shadows-from-a-height-field.md)); the rest is the second rasterizer pass that builds the caster field and the per-pixel grade of the
  terrain (four height samples for the normal and one colour conversion per pixel), which custom regions already did. No render-time budget
  exists, so a deployment that rendered large tiles near its `RenderTimeoutSeconds` should re-check it before enabling.
- Supersedes only the parts named in the header; their reasoning is unchanged and stays where it was written.
