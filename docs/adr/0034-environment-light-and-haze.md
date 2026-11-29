# 0034. Grade a non-default region's light and haze as pure functions of its frame

- Status: Accepted
- Date: 2026-11-28
- Recorded: 2026-11-28
- Kind: Change
- Implementation: Brief 04 stages E2 and E3; container-free unit and render tests with reviewed synthetic scenes; not compared with a viewer, not exercised against a live Halcyon or an operator grid; calibration constants are provisional
- Supersedes: None; extends [0033](0033-region-environment-frame-and-water.md) (the frame and the E1 water function), which stays accepted as written
- Superseded by: None

## Context

[0033](0033-region-environment-frame-and-water.md) resolves one frame per region and fogs its water. The owner's direction for
the rest of Brief 04's first streak: a night or foggy region must look that way on the map, with no readability floor;
fullbright and glowing faces and light-emitting prims stay visible; everything stays behind `[Environment] Enabled`; a region on
the default frame, and the void ocean tile, render exactly as today; and the effect is written as a pure function of the surface
colour, the surface and the frame, so a later browser shader can share the math and the server render can be its test
reference (brief "Following the day cycle"). The owner's standing decisions apply: one renderer evolving in place, and shading
baked into the base tiles. Viewer evidence: Firestorm `e5a7184a` (26.5.0) and [brief-04-eep-evidence.md](../execution/brief-04-eep-evidence.md);
described here, never copied.

## Decision

**Where.** `Source/Anaximander/Environment/` holds the functions; `OBBRenderer` and `SurfaceRasterizer` call them for a frame whose
`IsDefault` is false. Default frames, a null frame and `Enabled=false` take no new branch that changes a pixel. Hard seams and the
void ocean colours are untouched.

**Neutral stages are skipped (hard jump, as in E1).** The light grade (hillshade, lights, gain, gamma) runs only when the frame's
lighting inputs differ from the default's by more than `1e-6`; the haze runs only when its calibrated map differs from the identity
by more than `1e-6`. A frame that differs from the default only in water therefore renders exactly the E1 picture; tests pin four such
renders to the hashes of the commit before this change. A frame that differs a little in lighting switches on the full light grade,
but its gain on flat ground is continuous with 1 (below), so the picture near the default is near today's.

**Composition, per pixel: surface colour, E2 light, E1 water fog if submerged, E3 haze.** The viewer lights a surface first and fogs the
lit colour (`waterFogF.glsl` `applySkyAndWaterFog` is handed the lit colour), and the water fog colour is itself never dimmed by the sun,
so a night region's water keeps the fog colour its author chose and is not darkened twice. This reverses the order the stages were built
in. The configured `WaterOverlay` stays part of the water step (composited on the fogged colour), so the light grade is applied to the
bed colour, not to the overlay. The haze lies between the camera and everything, the water surface included, and is the last step.
The viewer's shader applies water fog *instead of* haze to a submerged object seen from above; the map applies both, because the camera
looks through the air to the water surface too. Each stage takes and returns 8-bit sRGB, so every intermediate is a colour a pixel can hold.

**E2 lighting model** (`SkyLight`, `LightGrade`): linear light. Irradiance on a surface with unit normal `n` is `ambient + direct * max(n . L, 0)`
per channel. `L` is the frame's light direction (sun if up, else moon if up, else straight down). The ambient is
`ambient + (1 - ambient) * cloud_shadow * 0.5`; the direct light is `sunlight_color * exp(-light_atten / L.z)` with
`light_atten = (blue_density + 0.25 * haze_density) * density_multiplier * max_y` per channel, zero when the body is at or below the
horizon; with the sun down the moon's light is scaled by `moon_brightness` (0.001 while the moon is down). These are the viewer's CPU light
values and haze shader terms; the viewer's HDR scalings (`pow(ambient, 0.9) * 0.57`, sun/ambient scale settings) are not modelled.
The sun's atmospheric path therefore reads `blue_density`, `haze_density`, `density_multiplier` and `max_y`: a frame that changes only
`haze_horizon`, `blue_horizon` or `distance_multiplier` leaves lighting exactly unchanged, while thickening the air also dims the sun,
as in the viewer. A night is pitch black only if the sky says so; note that a nonzero `cloud_shadow` lifts a zero ambient in the viewer's
formula and here.

**Normalization.** `gain = irradiance(n) / R` per channel, where `R` is the irradiance of flat ground under the shipped default frame
(`SkyLight.Reference`). So flat ground in the default sky has gain exactly 1, a frame with the default's elevation and colours at another
azimuth leaves flat ground byte-identical and shades slopes, a dimmer sun darkens everything, and the grade is continuous with the identity
at the default. The pixel is `srgb_to_linear * gain`, clamped to 0..1, then the soft clip `1 - (1 - c)^g` with `g = gamma / default gamma`
(identity at the default; the viewer's CPU `gammaCorrect` has this shape and newer viewers tonemap instead, so gamma is calibrated, not
absolute), then back to sRGB. Alpha is kept.

**Hillshade.** The terrain normal is a central difference of the blended height over about 2 m, deterministic from the height field.
Prim fragments use their own triangle's face normal (counterclockwise from above) and the depth the rasterizer interpolated as their height,
so roofs and sculpts shade by pitch too; submerged terrain is lit at the bed.

**Emissive.** A face is emissive when its texture entry has the fullbright bit (bump byte, bit 5) or any glow (`glow byte > 0`); it skips
the light grade completely (no darkening, no hillshade, no lights) and is still fogged by water and haze, as in the viewer. Glow is treated
as a binary exemption, so a face with a trace of glow keeps its full colour at night: a deliberate, simple reading of the owner's rule
("fullbright and glow are exempt"), not a model of the viewer's glow buffer. The flag reaches the rasterizer per triangle from the face
(`OBBRenderer` reads it from the texture entry; `FaceTextureSampler` is unchanged).

**Prim lights.** `ExtraParams` gains a bounded read of kind `0x20` (16 bytes: R, G, B, intensity as bytes, then little-endian float radius,
cutoff, falloff; confirmed in Firestorm `LLLightParams::unpack` and the evidence note). The existing sculpt behaviour and signature are kept:
the old overload ignores lights. A light parameter of the wrong length, with a non-finite float, or repeated is ignored without refusing the
blob, so such a prim renders as before; finite values are clamped to the viewer's limits (radius 0..20 m, cutoff 0..180, falloff 0..2).
Colour handling: the bytes are **linear** values divided by 255, multiplied by the intensity byte, which is what the viewer does
(`setLinearColor`, `getLightLinearColor`) and the simplest consistent choice in a linear-light model. The viewer's deferred light then reaches
`1.5 * radius` metres with `falloff * 0.5`, and attenuates as `2 * (1 - clamp((d / size + falloff) / (1 + falloff), 0, 1))^2`, times the
colour and `max(n . direction to the light, 0)`; the map uses exactly that, in 3D against the surface point's position and normal (the viewer's
PBR path's extra `x3` is not modelled). The cutoff is parsed and validated but unused: the viewer's shaders never read it. A light joins
the render only if its prim put at least one triangle into the rasterizer (so an invisible, culled or off-region prim contributes none).
At most 128 lights are kept, ranked by peak colour times size squared with a total canonical tie-break, then summed in canonical position
and colour order through a 16 m grid: the set, the order and the result never depend on prim order, and the work per tile is bounded by the
cap and the 30 m reach. Lights are ignored when the frame's lighting is neutral. The existing prim query still excludes prims with any scale
axis of 1 m or less, so such tiny light prims (common in-world) are not on the map until that query changes.

**E3 haze** (`Haze`): a nominal camera 256 m straight above every surface point (or `max_y` when smaller, the viewer clamps the vertical reach
there), so the effect is one affine map per channel in linear light. From the viewer's legacy haze: `atten = exp(-(blue_density + haze_density) *
density_multiplier * distance_multiplier * d)`; the haze colour is `(blue_horizon * blue_weight * (cs + ambient') + haze_horizon * haze_weight
* (cs * glow + ambient')) * (1 - atten)`, capped at 10, with `cs` the light body after the atmosphere times `1 - cloud_shadow`; the blend is
`surface * atten.r + srgb_to_linear(haze * 2)`. Evidence section 6 describes the transmittance per channel; the shader's final blend scales the
surface by the red component only (`atmosFragLighting`: `light *= atten.r`), which keeps the surface's hue, and that is what is implemented. The
frame carries no `glow`, so the vertical-view glow term uses the viewer's default glow (5, -0.4799) plus its 0.25 floor, times 1 with the sun up,
a quarter of the moon brightness at night, else 0. **Calibration:** relative to the default, `out = in * a + b` with `a = atten.r / atten.r(default)`
and `b = haze colour - haze colour(default) * a`; the identity at the default, grey-out under dense fog (`a` goes to 0), and a slight clearing in thinner air than the default.
The viewer's absolute blend depends on HDR and tonemapping settings a map cannot know. Emissive pixels are fogged. The camera height is
a constant (`Haze.NominalCameraHeight`), not configuration: no setting is added.

**Reference function.** `EnvironmentLook.Compose(surface colour, water depth or none, surface point)` is the whole chain as one pure function
of those inputs and the frame (plus the lights); the renderer runs the same stages at the places the pixels exist (terrain pass, per-fragment
in the compositor, a final whole-tile haze). A browser shader would implement the same expressions with the frame's values.

**State and concurrency.** Everything per render is immutable and local; the only statics are lazily built immutable copies of the default's
lighting and haze terms. Bitmaps are disposed as before; the one new allocation is a per-render array of unfogged terrain colours, only for
non-default frames.

## Consequences

An opted-in region with a different sun, ambient, gamma or air looks like it: dusk is dim and warm, a moonlit or pitch-black night is dark with
its fullbright, glowing and lit surfaces visible, dense fog greys the region out. Ordinary regions do not change. A region that stores the
default's lighting but custom water stays the E1 picture. Frames just off the default turn on hillshade and lights at once (a hard jump), with
flat ground continuous with today. The viewer's clouds, shadows, tonemapping, glow bloom, reflections and its HDR scaling are not modelled;
parcel overrides (E5) and structure shadows (E4) are later stages. Dense fog also dims the sun, as in the viewer, so a fog-only edit that changes
`haze_density` or `density_multiplier` is also a lighting edit. Lights under a prim that never drew, lights of prims the query excludes, and the
128-light cap are known omissions. The constants (reference irradiance, the haze map, the glow term, the glow-as-binary rule) are provisional
until compared with a viewer.

## Evidence

- Functions: [SkyLight and LightGrade](../../Source/Anaximander/Environment/LightGrade.cs), [Haze](../../Source/Anaximander/Environment/Haze.cs),
  [SceneLights](../../Source/Anaximander/Environment/SceneLights.cs), [EnvironmentLook](../../Source/Anaximander/Environment/EnvironmentLook.cs),
  [light read](../../Source/Anaximander/Geometry/ExtraParams.cs), wiring in
  [OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs) and
  [SurfaceRasterizer](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs).
- Tests: [pure light and haze](../../Source/UnitTests/Environment/LightAndHazeTests.cs) (calibration, neutrality, monotonicity, exemption,
  light order independence and bounds), [ExtraParams light](../../Source/UnitTests/Geometry/ExtraParamsLightTests.cs),
  [render scenes and goldens](../../Source/UnitTests/Rendering/EnvironmentLightTests.cs) (pitch-black night with fullbright, glow and lamp,
  hillshade, dense fog, water and haze, parallel renders, E1-only hashes from `d74a455`; review images `environment-*.png` inspected before the
  hashes were recorded).
- Upstream (read only): Firestorm `e5a7184a` `llsettingssky.cpp` `calculateLightSettings`, `windlight/atmosphericsFuncs.glsl`,
  `windlight/atmosphericsF.glsl`, `environment/waterFogF.glsl`, `deferred/deferredUtil.glsl` `calcLegacyDistanceAttenuation` and
  `pbrCalcPointLightOrSpotLight`, `llvovolume.cpp` (`getLightLinearColor`, radius, falloff), `pipeline.cpp` (light size 1.5, falloff 0.5),
  `llprimitive.cpp` (`LLLightParams::unpack` and limits), `llenvironment.cpp` (`getClampedLightNorm`). No code copied.
- Pending: a viewer-side comparison of any scene, a live Halcyon row, and the owner's review of the look.
