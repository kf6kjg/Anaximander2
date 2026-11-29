# 0035. Cast structure and terrain shadows from the render's own height field

- Status: Accepted
- Date: 2026-11-28
- Recorded: 2026-11-28
- Kind: Change
- Implementation: Brief 04 stage E4; container-free unit and render tests with reviewed synthetic scenes; not compared with a viewer, not exercised against a live Halcyon or an operator grid; the edge softness, reach and the direct-term-only reading are provisional
- Supersedes: None; extends [0034](0034-environment-light-and-haze.md) (the E2 light grade), which stays accepted as written
- Superseded by: None

## Context

[0034](0034-environment-light-and-haze.md) lights a non-default region from its sun or moon but leaves every surface lit as if nothing stood
between it and the light. Brief 04's E4 asks for shadows from structures, cast in the light's direction over a height buffer, as a pure
function of the surface, its height and the frame, so a later browser shader can implement the same math and the server render can be its
reference ("Following the day cycle"). The owner's standing decisions apply: one renderer evolving in place, shading baked into the base
tiles (no height or normal output), everything behind `[Environment] Enabled`, and a region on the default frame renders exactly as today.
Stage F (relight layers, surface-colour tiles, height tiles) stays deferred; nothing here publishes a height field.

The brief names "Brief 01 step 2's height buffer". Established from source (2026-11-28): the rasterizer holds a per-pixel depth, but only as one
row's scratch array (`baseDepth`, terrain first, then the highest opaque fragment) that is discarded after the row is composited; nothing
exposes a field. A minimal capture was therefore added inside the existing rasterizer: no second renderer, no new output file.

## Decision

**What the height field is.** `SurfaceRasterizer.BuildHeightField` fills a `float[width * height]` laid out like the tile (row 0 north, column
0 west; pixel pitch `256 / width` m east and `256 / height` m south) with, for every pixel centre, **the height in metres (region axes, z up) of the
top of the highest visibly opaque surface**:

- *Terrain:* the blended height at the pixel centre, the same sample the depth test uses (`SurfaceRasterizer.TerrainDepthAt`; the terrain pass and
  the E4 receivers use it too, so a pixel is never its own shadow by a sampling mismatch). A non-finite sample is the floor.
- *Prim tops:* an opaque fragment of a drawn triangle (combined face and texel alpha 255) found by the picture's own depth test: strictly above the
  terrain at that pixel, ties by submission order. The field runs the picture's opaque pass again (`DrawRow(opaque: true)`), so it follows
  exactly the rules of [0024](0024-top-down-visibility.md) and [0026](0026-coarse-prim-meshes-and-depth.md): front faces only (a vertical wall has no
  area from above and contributes nothing but its roof), a prim buried under terrain is absent, texel-level alpha masks are honoured per texel,
  and anything the renderer omits (invisiprim and the transparent built-ins, fully transparent faces, uncertain geometry, mapping it cannot
  sample) never reaches the rasterizer and so never casts.
- *Not in the field:* translucent fragments (alpha 2 to 254) and invisible texels (alpha 1 or less). Only what visibly blocks casts, as in the
  picture; a glass roof draws and is lit, but it does not shade what is under it. (A partial-opacity shadow would need a second plane; recorded as a
  limit.)
- *Water:* every value is clamped up to the water surface. Bed relief and prims under the surface do not shade the water, and a pixel whose
  surface is submerged is a receiver standing on the water surface.

Verified by `HeightFieldTests` (terrain-only field equals the terrain samples with north at row 0; a roof above the ground and a buried one;
overlap with either submission order; translucent, near-opaque (254), nearly clear and invisible quads not in the field; a 4-texel mask with opaque,
clear and half-transparent texels; the water clamp and non-finite terrain; building the field changes nothing `Draw` produces, may be repeated and
sees triangles added later).

**The shadow function** (`HeightShadow`, `Source/Anaximander/Environment/HeightShadow.cs`). Pure, deterministic, no clock or randomness. For the unit
vector `L` toward the lighting body (the frame's `LightDirection`: the sun if up, else the moon if up), `d` its horizontal unit direction and
`s = tan(elevation)`: a pixel `q` at horizontal distance `t` from `p` along `d` casts onto `p` the height `h(q) - t * s`. The **shadow plane**
at `p` is the highest such value over the pixels met walking from `p` toward the light for at most the reach, `p` itself excluded. A receiver at
height `z` on `p` has `Occlusion = smoothstep((plane - z) / 0.3 m)` clamped to 0..1: 0 lit, 1 shadowed. The plane, not a mask, is what is stored:
a receiver at any height (a roof beside a tower, a translucent layer, a submerged bed) asks the same plane. `HeightShadow.Mask` gives the mask of a
field's own surface for tests and for any caller with no other receivers.

**Cost: one pass.** The walk is a digital line: the step axis is the one the light's horizontal direction is longer along, one step moves one pixel
along it and `slope` (at most 1) pixels along the other, and a pixel's ray is its intercept `line + round(slope * n)`, which maps the pixels of
a step onto the rays one to one. The plane then obeys `C(p) = max(h(p), C(p_up) - step * s)`, so one running maximum per ray replaces a march per
pixel (`step` is the metres between samples along the ray). Time is O(width x height), extra memory O(width + height) beyond the one array, for any
elevation and any number of structures; no pixel is visited twice. A **sub-pixel correction** interpolates each pixel's plane once, by the digital
ray's offset from the pixel centre (at most half a pixel), toward the neighbouring ray at the same distance from the light, never along a ray, and
never with a pixel or neighbour that has no caster: without it a sloping terminator shows stripes (seen in the first hill render, gone after), and
with it nothing is smeared and a shadow's own edge does not move. `HeightShadowTests` check the O(pixels) sweep against an independent
per-pixel march of the definition, in 14 azimuths and three elevations, equal to float precision (and, with the reach capped, never longer).

*Measured* (Debug build, one thread, this machine, a rolling field with 400 structures; the sweep alone): 512 x 512 5 ms, 1024 x 1024 21-23 ms,
2048 x 2048 85-100 ms, 4096 x 4096 (the configured maximum) 340-390 ms, the same at elevations 60, 12, 1 and 0.05 degrees. In the renderer
(`EnvironmentShadowTests`): a 1024-pixel tile with 400 prims spends 155 ms in field and plane of a 7.4 s render (7.1 s with shadows off); at 512
pixels 40 ms of 1.85 s. The extra memory is one `float[width * height]` per render (64 MiB at 4096), alive until the render finishes, beside the
`SKColor[]` of unfogged terrain colours E2 already holds. These measure the synthetic scenes only and set no general limit.

**Reach and the horizon.** The reach is a constant, `HeightShadow.DefaultMaxReachMetres = 256` m along the ray (a region's width, since nothing beyond
the tile is known), not a setting. It is applied to the age of each ray's running maximum, so once a ray's dominant source is out of reach it is
dropped, even if a lower, nearer one is not: a shadow is never longer than the definition, and can only be shorter on rays longer than the reach, that is on
the diagonals of a full-width tile. A light grazing the horizon is clamped to `tan = 1e-3` (0.06 degrees), so its shadows are long but finite
and no division or overflow occurs; a body at or below the horizon, a vertical light (horizontal part under 1e-6), a non-finite direction or no
reach give no shadow at all (`HeightShadow.None`). Non-finite heights cast and receive nothing; heights are limited to +-1e6 m. Light from below the
horizon has no direct light in 0034's model, so there is no cast term; the moon's and the ambient light stay as E2 has them.

**Integration with E2.** `SurfacePoint` gains `Shadow` (0 to 1, default 0). `SkyLight.Irradiance(normal, shadow)` is
`ambient + direct * max(n . L, 0) * (1 - shadow)`: a shadow removes the direct term, never the sky's ambient and never a prim light (a lamp's
light is not the sun's). With `shadow = 0` the arithmetic is the old expression bit for bit. The gain normalization (flat ground under the default
frame) is unchanged, so a shadowed surface is darker than today's flat ground by exactly the default's direct share. Emissive faces (fullbright, glow) skip the grade and
ignore shadows. The terrain pass (`GradeTerrain`) and the compositor's `Grade` ask the plane at the pixel for the receiver's own height clamped up
to the water: terrain at its water-clamped height, an opaque or translucent fragment at its depth.

**Neutral skipping, as in E1 and E2.** `LightGrade.CastsShadows` is true only when the lighting is not the default's (`!IsNeutral`), the light body
is above the horizon and has colour. Otherwise the field is not even captured: a null frame (`[Environment] Enabled = false`), the default frame, a
water-only or horizon-only frame, a pitch-black night, and a body with no colour are byte-identical to the E1 and E2 pictures, and the pixel hashes
of all earlier goldens that have no light body up are unchanged. A frame just off the default turns shadows on at once (a hard jump, like the light grade).

**Order.** Per pixel: surface colour, E2 light *with the cast shadow*, E1 water fog if submerged, E3 haze. A shadowed submerged pixel loses the
direct term at the bed colour first (the sun reaches the bed through the surface, and the surface is what the shadow falls on), then the water fog
colour takes over as distance in the water grows: the fog colour is never dimmed by a shadow (0034), so a shadow reads in shallow water and
fades into the fog colour in deep water. The haze is last and covers shadows as it covers everything.

**Reference function.** `EnvironmentLook.Compose(colour, water depth or none, surface point)` already takes the whole chain as one pure function; the
shadow arrives in the surface point. A browser shader implements the same definition (the plane as the maximum over a bounded march per pixel
of `h(q) - t * s`, then `Occlusion`) from the same height values, the frame's light direction and the same constants; the server render is its reference. No
height tile, relight layer or surface-colour tile is produced or specified here (stage F).

**Constants** (provisional, not configuration): edge softness 0.3 m of height; minimum tangent 1e-3; reach 256 m; height limit 1e6 m. If shadow reach seems
essential to operators it can become a setting later; none is added.

## Consequences

An opted-in region with a sun or moon up now shows towers, roofs, pillars and terrain relief throwing shadows, over land and over water, long at dusk and short at noon, and
a hillside behind a ridge sits in its lee. Ordinary regions do not change. In the default sky the ambient is strong, so shadows are subtle by day and strong
at dusk or under a dim ambient (the review images use dusk-like frames to show them). Earlier review hashes for frames with a body up changed
(noon, dusk, moonlit and the two lit-water strips in `EnvironmentLightTests`) and were regenerated after inspecting the images; the earlier values
are kept as the shadows-off pictures and `EnvironmentShadowTests` asserts that switching shadows off (a test seam) reproduces them exactly, so the
shadow layer is the only thing the stage adds. Limits: structures in neighbouring regions and trees or grass do not cast (not drawn); translucent
and alpha-faded surfaces do not shade; sub-pixel structures cast one pixel; the penumbra is a fixed 0.3 m of height, not the sun's disc; shadows come from a
digital ray, accurate to about half a pixel; shadows in deep water are invisible by design; the viewer's own shadow maps, cloud shadows and
ambient occlusion are not modelled; nothing was compared with a viewer.

## Evidence

- Functions: [HeightShadow](../../Source/Anaximander/Environment/HeightShadow.cs), [SkyLight, SurfacePoint and LightGrade](../../Source/Anaximander/Environment/LightGrade.cs),
  [height field capture and shadowed grade](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs), [wiring](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).
- Tests: [pure shadow function](../../Source/UnitTests/Environment/HeightShadowTests.cs) (flat field, single column at four axes and ten oblique azimuths against ray-box
  geometry, `length = height / tan(elevation)` at five elevations, scale independence, ridge self-shadow against a row march, sweep against the definition, reach cap,
  horizon-grazing and near-vertical lights, NaN and huge heights, determinism, sun over moon, grade arithmetic, cost at 512 to 4096),
  [height field](../../Source/UnitTests/Rendering/HeightFieldTests.cs), [render scenes](../../Source/UnitTests/Rendering/EnvironmentShadowTests.cs)
  (tower over land in eight azimuths, over shallow water, a submerged pillar that does not cast, night with lamps, moon with a lamp inside its shadow,
  emissive, translucent and invisible casters, default, disabled and neutral frames byte-identical, determinism across prim order and concurrency, 128 to 512 pixels,
  a 1024-pixel tile with 400 towers; review images `environment-shadow-*.png` inspected before the hashes were recorded).
- Calibration and order inherited from [0034](0034-environment-light-and-haze.md); visibility rules from [0024](0024-top-down-visibility.md) and
  [0026](0026-coarse-prim-meshes-and-depth.md). No viewer code was consulted or copied for this stage; the shadow is the geometric definition above.
- Pending: a comparison with a viewer, a live Halcyon region, and the owner's review of the look.
