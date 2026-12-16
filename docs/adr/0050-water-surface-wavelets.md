# 0050. Draw the viewer's wavelets on every water surface, at a fixed phase

- Status: Accepted
- Date: 2026-11-30
- Recorded: 2026-11-30
- Kind: Change
- Historical evidence: Not applicable
- Implementation: E7 (owner direction 2026-11-30): `WaterWaves` and the water keys in `EnvironmentSettings` (frames and script overrides), `HalcyonDefaultEnvironment.CalmWater`, `EnvironmentFrame` (schema 2) and its codec, `WaterNormalMap`, `WaterSurface`, `SkyRadiance`, `WaterSurfaceMask` and `WaterSurfacePass`, `PixelEnvironment.BuildWaterSurfaces`, `EnvironmentLook.VoidOcean`, `SurfaceRasterizer.Draw` and `OBBRenderer` (water mask, normal map binding, the pass); container-free unit and render tests with a synthetic normal map, goldens recorded after image review; a before/after render of the development grid at 512 px (Evidence); not compared with a running viewer, not run on an operator grid
- Supersedes: [0049](0049-the-default-environment-follows-eep.md), only that the void ocean "has no position, so it is one colour" without waves: it is still one colour, now flat water under the viewer's surface terms (below), and only the void ocean value `(11, 36, 58)`. Extends [0033](0033-region-environment-frame-and-water.md): the frame gains the water surface keys and E1's fogged water gains a surface. Everything else in both records stands
- Superseded by: [0066](0066-default-environment-from-the-grid.md), only the default water's normal map id `60c1bc21-...` (Halcyon renamed it to `44452053-...`; the default is now read from the grid); amended 2026-11-30 ([below](#amendment-2026-11-30-the-void-ocean-is-the-wave-fields-mean-and-what-shades-the-glint)): the void ocean is the mean displayed pixel of the wave field, not flat water; "What shades the glint" added; [0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md), only that the ocean tile, the offline placeholder and the zoom fill use the one void ocean colour: they are now a repeating far tile of the default water's wavelets, with ring tiles next to regions (the colour stays the reference mean)
- Extended by: [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): E7 evaluated on the 3D page for the actual view, from derived, quantized values in the look file and a generated normal map

## Context

[0033](0033-region-environment-frame-and-water.md) fogs submerged surfaces with a frame's water (E1) and [0049](0049-the-default-environment-follows-eep.md)
made every frame, the default's included, do so by its own values. Water so far had no surface: seen from above it was the fogged bed and nothing else.
Owner direction, 2026-11-30 (restated here): draw the viewer's wavelets on every water surface,
default water and the void ocean included; animated tiles are out, so tiles show one fixed phase; specular on prims and terrain stays out, water is
the exception because its wavelets supply the varied normals; reflections of prims or terrain in water are out. A missing or undecodable normal map
follows the viewer (the 2026-11-29 rule for projector images); if that cannot be followed, flat water with a warning.

What the viewer draws, read in Firestorm 26.5.0 (`e5a7184a`, read only, nothing copied):

- **Waves** (`class1/environment/waterV.glsl` 89-104). The vertex position `v` gets `v.x += (cos(0.08 v.x) + sin(0.02 v.y)) * 6`, then one normal
  map is read three times: at `v * 0.04` (25 m), `v * (0.45, 0.9)` (about 2.2 by 1.1 m) and `v * (0.1, 0.2)` (10 by 5 m), each drifting by
  `wave_direction * time * k`. Each read is `texture * 2 - 1`; a day-cycle blend mixes two maps by its factor (`class3/environment/waterF.glsl`
  142-160); `wavef = (w1 + 0.4 w2 + 0.6 w3) / 2` (208). The water is 8 x 8 quads of 32 m per region with transparent water on
  (`llvowater.cpp` 140-203), so the warp is evaluated per vertex and interpolated; positions are the agent frame's.
- **Fresnel** (`calculateFresnelFactors`, 162-179) with the view from the eye to the water: `df3 = max(0, (v.w1, v.(w2 + w3)/2, v.w3) *
  fresnel_scale + fresnel_offset)^2`, `df2 = max(0, (df3.x + df3.y + df3.z, v.wavef * fresnel_scale + fresnel_offset))`.
- **Colour** (327, 345): `mix(refracted, radiance * df2.y, min(1, df2.x)) + punctual`, clamped to 0..1. No shoreline fade: `SHORELINE_FADE` is never
  defined (`llviewershadermgr.cpp` 950-961), so `fade` is the exclusion mask alone.
- **Refraction** (221, 244-280): the screen copy under the water read at `distort + wavef.xy * 3 * scale_above * 2 / max(sqrt(distance), 1)`,
  clamped to the screen, and not moved where the moved point is in front of the water (275-278).
- **Reflection** (226-228, 299; `class3/deferred/reflectionProbeF.glsl` 742-792): the probes (the void probe, which holds the sky) in the direction
  reflected about `normalize(wavef * normal_scale` with `z` doubled`)`, blurred by `1 - gloss`.
- **Sun glitter** (289-323; `class1/deferred/deferredUtil.glsl` 457-571): `pbrPunctual` with metallic 1, perceptual roughness the uniform
  `blurMultiplier`, which is `max(blur_multiplier, 0) * 2` (`lldrawpoolwater.cpp` 268), floored at 8/255; base colour `srgb_to_linear(specular)`
  where `specular` is the light body's colour divided by its length and multiplied by `1.5 + 6 (L.x^2 + L.y^2)` (`lldrawpoolwater.cpp` 174-187, 255);
  on `normalize(wavef + up * max(dist, 32) / 32 * (1 - vdu))`, where a view straight down gives `vdu = 1` and so the plain wave normal; the term
  clamped to 0..10 and multiplied by `sunlit`, the sun shadow and `atten`.
- **The normal map.** A null `normal_map` binds the viewer's built-in `822ded49-9a6c-f61c-cb89-6df54f42cdf4` (`indra_constants.cpp` 73;
  `lldrawpoolwater.cpp` 87-93). A texture that has no data (missing, failed) is bound as the viewer's default image (`llrender.cpp` 227-256,
  `LLViewerTexture::bindDefaultImage`, `llviewertexture.cpp` 930-944), a generated 128 x 128 image of `0x7f` in every channel (395-418), the same
  grey [0047](0047-projectors-as-textured-frustum-lights.md) projects. The viewer samples the map with mipmaps by default (`RenderWaterMipNormal` true,
  `settings.xml` 14036-14046, anisotropic filtering, `lldrawpoolwater.cpp` 166, 189).
- **Keys** (`llinventory/llsettingswater.cpp` 37-49, 316-356): all water keys are required with no default; ranges `blur_multiplier` -0.5..0.5,
  `fresnel_offset` and `fresnel_scale` 0..1, `normal_scale` 0..10, `scale_above` 0..3, wave directions -20..20; Halcyon's `SettingsAsset.Check`
  applies the same.

Halcyon's default water (`bin/assets/EnvironmentAssetSet/calm-water.llsd`, `DefaultEnvironments.CalmWater()`, `b8677802`, unchanged at `df93e6fd`)
names Halcyon's own normal map `60c1bc21-3363-5e73-a52b-06e527c48a78`, a procedural 256 x 256 map of four octaves with a root-mean-square slope of
0.15 (about 8.5 degrees, `WaterTextures.cs`); its values: fresnel offset 0.5 and scale 0.4, normal scale 2, scale above 0.03, blur 0.04, waves
(1.05, -0.42) and (1.1, -1.16).

## Decision

**Keys.** The frame carries the water surface (`WaterWaves`): `normal_map` (an LLSD UUID, or a string holding one, as Halcyon's check accepts), the two
wave directions (2 to 4 numbers, the first two count), `normal_scale`, both fresnel keys, `scale_above` and `blur_multiplier`, read in water frames and in
script overrides with the existing bounded parser and clamped to the viewer's ranges; NaN and infinities cannot be parsed (0033). A wrongly shaped key
refuses the cycle (or ignores the override layer) with a warning. A frame without a surface key takes Halcyon's default water's value for it: the viewer and
Halcyon would refuse such a frame, but frames Halcyon wrote always carry the keys, and refusing would turn hand-written cycles the map drew before into the
default (an accepted divergence, like the optional haze keys). Blending keeps the earlier keyframe's map, names the later one's as the next map and keeps the
factor, as `LLSettingsWater::blend` does. `underwater_fog_mod`, `scale_below` and `transparent_texture` matter only under water or for opaque water and
are not read. The frame schema is 2. `HalcyonDefaultEnvironment.CalmWater` carries Halcyon's values.

**Fixed phase.** `time = 0`. The drift terms vanish, so the wave directions are parsed, carried and compared but move nothing; every render of the
same inputs is byte-identical and the PNG caches do not churn.

**Global coordinates.** `v` is the global grid position in metres (the region's grid coordinates times 256 plus the local position), so waves carry on
across region edges where neighbours share water settings. This is a deliberate deviation: the viewer's positions are its agent frame, continuous
across neighbours in one session but re-based when the agent changes region, which a map cannot follow. The warp is evaluated at every sample, not
at 32 m vertices and interpolated as the viewer does; both are the same smooth function where the viewer's quads are small, and its phase is arbitrary
anyway. Seams between different water stay hard: each pixel uses its own frame from E5's field, and a refraction lookup never reaches into another frame.

**Nominal camera.** E3's: straight above every point at `Haze.NominalCameraHeight` (256 m), with the viewer's default vertical field of view
(`CameraAngle` 1.047197551 rad, `settings.xml` 3076-3086; `DEFAULT_FIELD_OF_VIEW`, `llcamera.h` 36) and a square view (a map tile is square). The view
from the eye to the water is `(0, 0, -1)`, so flat water gives the viewer's `df2 = (0.03, 0.1)` for the default fresnel values, and `vdu = 1`. The screen
offset `6 scale_above / sqrt(256)` of a view `2 * 256 * tan(30 degrees)` = 295.6 m tall moves the picture `110.85 * scale_above` metres per unit of
`wavef.xy` (3.33 m for Halcyon's 0.03).

**Per pixel, per sample** (`WaterSurface`): the three layers at the sample's global position, `wavef`, `df2`; the refracted colour is the picture under
the water (E1's fogged, lit bed and submerged prims, before the haze) at the sample's point moved by the wobble, unless that point's pixel is not water
(a prim or shore above it), lies outside the tile or shows another frame; the reflection is the frame's sky above the reflected IBL normal, from the
viewer's legacy sky colour (`skyF.glsl` 107-208 for the frame's values, doubled and clamped to 5, `srgb_to_linear`, `sky_hdr_scale` 1), no scene, no
probe blur; the glitter is `pbrPunctual` as above with the frame's sunlight colour and `sunlit` (`SkyLight.Direct`), times E4's lit share at the
water surface. The colour is the viewer's mix, clamped to 0..1. The haze pass then multiplies everything by `atten.r` and adds the haze, as for every
pixel (ADR 0049): the glitter receives the viewer's `atten`; the reflection, which the viewer does not haze, is hazed too (a difference of at most
`df2.x (1 - atten.r)` of a term that is itself about 0.3 % of the sky).

**Footprint.** The shaded colour, not the normals, is averaged over the pixel: `n x n` samples with `n = clamp(ceil(4 * pixel metres), 1, 8)` (16 per
square metre up to 64 per pixel; one at the centre from 1024 px per region up), stratified and jittered by a hash of the pixel's and the sample's global
index, so every render of a pixel is the same in any order or thread. A glint therefore shrinks to its share of the pixel as pixels grow; zoom ancestors
average further on their own. Note that the viewer itself filters the map with mipmaps, which averages normals at a distance; the chosen rule is kept
because a map pixel stands for a view close enough to see glints.

**Normal maps** come through the texture cache like projector images, with the caller's cancellation (a late read never persists, as for any texture);
nothing new is stored and no store version changes. The finest kept level (at most 32 texels on the longest axis, [0027](0027-area-averaged-texture-mips.md))
is sampled bilinearly with wrapping, `t` from the image's bottom. A missing map, an undecodable one and an asset that is not a texture are the viewer's grey
image, followed exactly, with one warning per id and renderer: every layer leans `(-1/255, -1/255, -1/255)`, so `df2.x` is about 0.755, the water is
three quarters sky reflection and has no glitter, as in the viewer while such a texture has no data. A null map is the viewer's built-in id, read like any
other (on a Halcyon grid it is usually missing, so grey). Maps are read only when the tile has a water pixel.

**Composition.** The terrain pass and the rasterizer record which pixels have the water surface as their top surface; translucent fragments above the water
at such pixels are composited over the shaded surface afterwards, in the same order and arithmetic as before.

**The void ocean.** One tile serves every empty grid position, and the zoom fill is one colour, so the void ocean has no position for waves to follow, and
a wave-field average would need the normal map's texels in the synchronous ocean-tile and zoom-fill paths. It is therefore **flat water with every E7
term**: the bottomless fog under a flat surface (`df2 = (0.03, 0.1)`, the sky straight up, the glitter of a flat surface), hazed and displayed, one colour
(`(28, 42, 60)` for Halcyon's default, was `(11, 36, 58)`: the flat surface's glitter tail alone adds about 0.008 of linear light at the default sun), used by the ocean tile, the offline placeholder and the zoom fill alike. Region water keeps its wavelets, so at a default
coast deep region water and the void ocean agree in fog, fresnel and sky but not in the glints' mean (Consequences).

**Disabled.** `[Environment] Enabled = false` draws no surface and reads no map: the classic path is byte-identical (the starting-commit hashes still pass).

## Consequences

Water now shows the viewer's surface from above: a slightly darker refracted bed (3 % goes to the sky reflection), a wobble of the bed seen through shallow
water, a faint sky tint and, where the sun is high enough, sun glints. With Halcyon's default sun at 73.3 degrees a glint needs a wave normal tilted 8.35
degrees toward the sun, within the default map's range. Cost: the pass is O(water pixels x samples), at most 64 samples per pixel and one from 1024 px per region up; at 4096 px on a synthetic scene that is about 85 % water (Release, one run, shared machine) the render took 90.4 s with the surface against 86.2 s without it, the pass itself 4.2 s (about 0.3 microseconds per sample); a 512 px render of the development grid's regions took 1.8 to 3.7 s each, as before within noise. Limits, stated: the finest kept level is 32 texels, an 8 x box average of Halcyon's
256-texel map, which loses its shortest octave and so some of its steepest slopes (fewer glints than the full map); the reflection is the legacy sky only
(no probes, no scene, no roughness blur, no rainbow or halo); the moving refraction reads the tile's own pixels (a point moved past the region edge or into another frame is not moved); the void
ocean is flat (its mean glitter differs from region water's waves); `scale_below` and under-water views are not modelled. A grid without its default
normal map shows grey water everywhere, as its visitors would see it.

The ocean tile could become the wave-field mean of the default water, which would close the remaining coast difference, once the ocean tile and the zoom
fill are produced on an asynchronous path that can read the normal map (Program and `MapUpdateCoordinator` wiring, outside this stage).

## Evidence

- Source: [WaterSurface, WaterNormalMap, SkyRadiance and WaterSurfacePass](../../Source/Anaximander/Environment/WaterSurface.cs),
  [the keys](../../Source/Anaximander/Environment/EnvironmentSettings.cs), [the frame and codec](../../Source/Anaximander/Environment/EnvironmentFrame.cs),
  [the default water](../../Source/Anaximander/Environment/HalcyonDefaultEnvironment.cs), [the void ocean](../../Source/Anaximander/Environment/EnvironmentLook.cs),
  [PixelEnvironment](../../Source/Anaximander/Environment/PixelEnvironment.cs), [SurfaceRasterizer](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs),
  [OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).
- Pure tests ([WaterSurfaceTests](../../Source/UnitTests/Environment/WaterSurfaceTests.cs)): the warp and the three layers' coordinates of the warped
  global position (the wave directions move nothing at time 0); bilinear wrapped sampling with `t` from the bottom; flat water seen straight down gives
  `df2 = (0.03, 0.1)` for 0.4 and 0.5; the flat-water colour is `0.97 refracted + 0.003 sky + glitter`; at the default sun (73.33 degrees) the glitter
  peaks on normals tilted 8.35 degrees toward the sun (the clamped plateau spans 6.84 to 9.82 degrees); the glitter equals an independent write-out of
  the viewer's chain for four frames and four normals, and is 0 with no body up; the wobble scale (3.33 m per unit for 0.03); the footprint average
  converges (mean squared error 0.0224, 0.0111, 0.00099, 0.00013, 0.0000098 for 1, 2, 4, 8, 16 samples per axis against 48); the same footprint in
  any order and on any thread; the grey image (`df2.x` 0.755, no glitter); every key read from a frame and from overrides, defaults, clamping of hostile
  values (finite results also for a zero normal scale), malformed keys refusing with one warning, keyframe blending and the next map, the codec; the void
  ocean as flat water. The synthetic map ([WaterTestMaps](../../Source/UnitTests/Environment/WaterTestMaps.cs)) is a sum of whole-period sine waves
  scaled to a slope of 0.15, written for the tests.
- Render tests ([WaterSurfaceRenderTests](../../Source/UnitTests/Rendering/WaterSurfaceRenderTests.cs)): the default water byte-identical on re-render,
  only water pixels changed, and with the surface off exactly E6's picture; custom water; a missing map grey with one warning over two renders; an
  undecodable map the same; a dry region and disabled environments read no map; hard seams (no pixel depends on the other frame's water; pixels beyond
  the wobble's reach are their frame's own render); across a region edge with equal settings the mean step between the two tiles' facing columns is
  0.40 levels against 0.39 inside a tile and 1.17 for region-local positions; a translucent prim above the water composited over the surface;
  [EnvironmentWaterTests](../../Source/UnitTests/Rendering/EnvironmentWaterTests.cs) (the void ocean tile; deep default region water over the synthetic
  map averages (47.6, 57.7, 70.4) against the flat void ocean's (28, 42, 60), the glints' mean).
- Goldens: `WaterSurfaceRenderTests` `GoldenDefault` and `GoldenCustom` recorded, and `EnvironmentWaterTests.GoldenDefault` re-recorded
  (`F363A91D...` to `88370437...`), after comparing `water-surface-default.png` with `water-surface-default-e1.png` and `water-surface-custom.png` with
  `water-surface-custom-e1.png` side by side: only water changed (glints in clusters on the 25 m layer's lattice, a slight wobble of the bed and the
  submerged boxes' edges, the water 3 % darker). The tests of E1 to E5 (`EnvironmentLightTests`, `EnvironmentShadowTests`, `EnvironmentParcelTests` and
  E1's arithmetic in `EnvironmentWaterTests`) render with the surface off (`OBBRenderer.DrawWaterSurface`), so their goldens are unchanged; the classic
  disabled hashes are unchanged. The void ocean constant changed from `(11, 36, 58)` to `(28, 42, 60)` in two tests.
- Development grid (13 regions, 12 rendered and one offline placeholder, 512 px PNG, `[Environment] Enabled` resolved true by auto, read-only; one run
  of `HEAD` exported with `git archive` and one of this change, both Release): Halcyon's normal map was read and decoded (no warning). The shallow-water
  test region changed in 148,060 of 262,144 pixels (a field of small glints in diagonal streaks over its submerged prims and bed); nine regions with
  ponds changed in 2,411 to 7,533 pixels; two were unchanged; the ocean tile and the offline placeholder went from `(11, 36, 58)` to `(28, 42, 60)`.
  The 12 renders took 17.0 s before and 17.4 s after in total.
- Upstream (read only): Firestorm `e5a7184a`: `waterV.glsl`, `class3/environment/waterF.glsl`, `class1/deferred/deferredUtil.glsl`,
  `class1/deferred/skyF.glsl`, `class3/deferred/softenLightF.glsl`, `class3/deferred/reflectionProbeF.glsl`, `class1/environment/srgbF.glsl`,
  `lldrawpoolwater.cpp`, `llvowater.cpp`, `llviewershadermgr.cpp`, `llviewertexture.cpp`, `llrender.cpp`, `llenvironment.cpp`, `llsettingsvo.cpp`,
  `llinventory/llsettingswater.cpp`, `llsettingsbase.cpp`, `llsettingssky.cpp`, `llcommon/indra_constants.cpp`, `llmath/llcamera.h`,
  `app_settings/settings.xml`; Halcyon `b8677802` and `df93e6fd`: `calm-water.llsd`, `DefaultEnvironments.cs`, `SettingsAsset.cs`,
  `ScriptEnvironment.cs`, `WaterTextures.cs`.
- Not verified: no viewer was run, so nothing was compared with a viewer picture (the glints' density, the wobble's size at the nominal camera and the
  missing-map look rest on source alone). Not run against an operator grid. The tests use a synthetic normal map, not Halcyon's.

## Amendment 2026-11-30: the void ocean is the wave field's mean, and what shades the glint

Owner direction, 2026-11-30: wavelets on all water, the void ocean included. The flat void ocean of the decision above ("**The void ocean**")
left a coast step: deep default water inside a region averages brighter than flat water because of its glints. Its reason (no normal map on the
synchronous ocean-tile and zoom-fill paths) is gone: those paths now read the map asynchronously (`TileGenerator.GenerateOceanTileAsync`,
`VoidOceanColorAsync`; `Program`, `MapUpdateCoordinator` and `SuperTileGenerator` take the colour). The paragraph above stands as the record
of that first decision; this replaces it.

**The void ocean** (`VoidOcean`) is one colour: the **mean displayed pixel** of bottomless water under the grid's default environment with its
wavelets, at the configured pixel scale. 256 x 256 virtual pixels spread over a 1256.6 m square (four periods of the warp's `sin(0.02 y)`,
sixteen of its `cos(0.08 x)`, about 50 of the largest layer), each snapped to its scale's pixel grid and computed exactly as the surface pass
computes a pixel of bottomless water: the same footprint samples, jitter and global index (`WaterSurfacePass.FootprintMean`), the refracted
colour E1's bottomless fog as the bytes a region pixel holds, the sun unshadowed (open ocean), the footprint's linear mean stored as bytes, then
hazed and displayed. The pixels are averaged **as bytes**, because that is how a tile's pixels are averaged into its zoom ancestors (the tile
resampling works on stored values), so the zoom fill and zoomed-out region water agree. The byte average depends on the scale (sparse bright
glints pull it below the linear mean): with the tests' synthetic map, (42, 54, 68) at 1024 px and (45, 56, 70) at 512 px, against (67, 70, 76)
for the linear mean, which is why the colour is computed for the configured scale. The standard error of the mean is reported (0.11 to 0.18
levels at 512 px with that map) and a brute-force contiguous block of 1024 x 1024 pixels agrees within four standard errors. The map is read
through the texture cache like any water map; a missing or undecodable one is the viewer's grey, consistently. The result is cached per frame
values, map texels (a digest) and scale, so a changed default water or map is recomputed. The ocean tile, the placeholder of an offline region
with no earlier tile (which E6 and E7 draw as the ocean tile) and the zoom fill use it alike; the operator's offline and crashed colours and
images are untouched. The flip redraw of [0049](0049-the-default-environment-follows-eep.md) carries on with the same colour.

The match holds where nothing shows beneath the water: bottomless default water in a region averages to the void colour within a level at 512
and 1024 px (tested). A sea bed still visible through the water meets the void ocean at a step, as in the viewer.

**What shades the glint.** The glitter is multiplied by E4's lit share at the water surface, as the viewer multiplies it by its sun shadow map
(`class3/environment/waterF.glsl` 248-253, 323), on every water pixel whatever its frame (the default, custom water, a parcel's own frame).
Structures, plants and terrain above the water shade it with E4's soft edge; a submerged object casts no glint shadow (E4's caster field is
clamped to the water surface); refraction and reflection are not shadowed, as in the viewer. At night the moon is the light body, so its glints
follow the moon's direction and the same shadow. The viewer's `sunlit` carries no cloud term (`atmosphericsFuncs.glsl` 119-124: the cloud shadow
reaches only the ambient and the haze), so the cloud shadow does not dim the glitter here either. The water shader has no local lights, so prim
lights and projectors add no specular to water. The void ocean's mean is for open, unshadowed water.

Evidence: [VoidOcean](../../Source/Anaximander/Environment/VoidOcean.cs), [the async paths](../../Source/Anaximander/Renderers/TileGenerator.cs);
[VoidOceanZoomTests](../../Source/UnitTests/Rendering/VoidOceanZoomTests.cs) (the mean against a brute-force block; the coast test at 512 and
1024 px; the ocean tile for either value; the zoom fill; the flip), [WaterGlintShadowTests](../../Source/UnitTests/Rendering/WaterGlintShadowTests.cs)
(an 80 m tower's shadow across deep water removes exactly the glitter in its umbra, the same pixels glint without it, the edge lies between; a
submerged pillar casts none; the glitter is linear in the lit share; moonlight glints; the cloud shadow changes nothing); the development grid (512 px, read-only, Release, the E7 commit exported with `git archive` against this change, `[Environment] Enabled`
resolved true, Halcyon's normal map read without a warning): the ocean tile and the offline placeholder went from the flat `(28, 42, 60)` to the
wave field's mean `(38, 50, 65)`, and zoom ancestors fill empty space with it; every region tile changed by at most one level (the 2026-11-30
amendment of [0049](0049-the-default-environment-follows-eep.md)) and no region's sky took the classic or HDR path. The grid's regions meet the
void ocean with land at their edges (their water is inland ponds and one shallow test region), so the grid shows no water-to-water coast to
compare; the coast match rests on the synthetic test above.

