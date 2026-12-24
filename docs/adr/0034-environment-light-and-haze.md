# 0034. Grade a non-default region's light and haze as pure functions of its frame

- Status: Accepted
- Date: 2026-11-28
- Recorded: 2026-11-28
- Kind: Change
- Implementation: E2 and E3; container-free unit and render tests with reviewed synthetic scenes; not compared with a viewer, not exercised against a live Halcyon or an operator grid; calibration constants are provisional
- Supersedes: None; extends [0033](0033-region-environment-frame-and-water.md) (the frame and the E1 water function), which stays accepted as written
- Superseded by: [0043](0043-light-and-shadow-every-region.md), only its skip of neutral stages ("Neutral stages are skipped", the light grade for a frame whose lighting equals the default's, and lights ignored when the lighting is neutral) and the amendment's "Defaults are untouched" light-query gate; the haze skip, which is the identity by construction, stands; [0044](0044-keep-prims-with-any-large-axis.md), only the statement that the geometry query excludes prims with any scale axis of 1 m or less (a prim is now kept when its largest axis exceeds 1 m); and [0047](0047-projectors-as-textured-frustum-lights.md), only that every prim light is summed as a point light (a light whose prim has a light-image parameter with a non-null texture is now a textured frustum light) and the amendment's list of what the light query selects (it now also reads the prim's own rotation and scale); [0049](0049-the-default-environment-follows-eep.md), only the normalization (gain relative to flat ground under the default frame, gamma relative to the default's), the E3 calibration relative to the default and its haze skip (the part 0043 kept), the moon's light scaled by `moon_brightness`, the unscaled sunlight colour and plain ambient (the viewer's sunlight scaling, `pow(ambient, 0.9) * 0.57` and luminance are now modelled), the sky gamma as a soft clip inside the light grade (now the viewer's display step on the finished picture), and the `WaterOverlay` composite in the water step while enabled; and [0099](0099-surfaces-lit-with-their-own-smooth-normals.md), in part: "Prim fragments use their own triangle's face normal", now the smooth normal between its vertices where the viewer has one
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the 128-light cap does not apply; the 4,096-row read stays. The default is this record as written

## Context

[0033](0033-region-environment-frame-and-water.md) resolves one frame per region and fogs its water. The owner's direction for
the rest of this work: a night or foggy region must look that way on the map, with no readability floor;
fullbright and glowing faces and light-emitting prims stay visible; everything stays behind `[Environment] Enabled`; a region on
the default frame, and the void ocean tile, render exactly as today; and the effect is written as a pure function of the surface
colour, the surface and the frame, so a later browser shader can share the math and the server render can be its test
reference. The owner's standing decisions apply: one renderer evolving in place, and shading
baked into the base tiles. Viewer evidence: Firestorm `e5a7184a` (26.5.0) and [environment settings](../evidence/environment-settings.md);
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
horizon; with the sun down the moon's light is scaled by `moon_brightness` (0.001 while the moon is down). The direct term follows the viewer's
**atmosphere shader** (`calcAtmosphericVars`: the sunlight attenuated by `exp(-light_atten / max(1e-6, L.z))`), not its CPU-side light values
(`LLSettingsSky::calculateLightSettings`, which also multiplies the sunlight by a transmittance of the sky's `max_y`); the haze terms follow the shader too.
Following the shader is a choice made on purpose, because it is what the viewer draws; the consequence is that dense air
dims the sun here less than the viewer's CPU light values would. The viewer's HDR scalings (`pow(ambient, 0.9) * 0.57`, sun/ambient scale settings) are not modelled.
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
the render only if its prim put at least one triangle into the rasterizer (so an invisible, culled or off-region prim contributes none). *[Amended 2026-11-28: lights now come from their own query and no longer depend on the prim drawing; see Amendment.]*
At most 128 lights are kept, ranked by peak colour times size squared with a total canonical tie-break, then summed in canonical position
and colour order through a 16 m grid: the set, the order and the result never depend on prim order, and the work per tile is bounded by the
cap and the 30 m reach. Lights are ignored when the frame's lighting is neutral. The existing prim query still excludes prims with any scale
axis of 1 m or less, so such tiny light prims (common in-world) are not on the map until that query changes. *[Amended 2026-11-28: the geometry query is unchanged, and a separate light query reads such prims; see Amendment.]*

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
`haze_density` or `density_multiplier` is also a lighting edit. The 128-light cap is a known omission (the two further omissions this paragraph
listed at acceptance, lights of prims that never drew and of prims the geometry query excludes, are closed by the Amendment). The constants (reference irradiance, the haze map, the glow term, the glow-as-binary rule) are provisional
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

## Amendment 2026-11-28: prim lights from a light-only query

Owner direction: a light source's effect on the map does not need its geometry. A lamp that the geometry pass never draws (below the 1 m
rule, untextured, phantom, fully transparent, culled, outside the region) must still light its surroundings. The decision above that a light
joins the render "only if its prim put at least one triangle into the rasterizer", and its consequence that the geometry query's exclusions
hid most lamps, are replaced as follows. Everything else in this record stands.

**A separate, read-only light query.** `Prim.LightQuery` (run by `Region.GetLightPrimsAsync`, with `LoadLightsAsync`'s deadline, cancellation,
disposal and error mapping and the same `ReadFailed` behaviour as every other read) selects only what a light needs: the prim and group ids,
the position fields and the root's rotation for a child (joined from the root's own row exactly as the geometry query does, so a child of a
tiny unlit root is placed correctly; a child whose root row is missing is skipped, and a malformed root still fails the read), and `ExtraParams`. Adjacent regions are read the same way and
shifted by the region offset, so a light within reach of the edge brightens this tile, bounded by the existing 30 m reach. The geometry
query, `GetPrimsAsync`, and so every default render, are byte-for-byte what they were.

**What is filtered, and why.** Only what bears on whether a prim can shine, verified in source (Halcyon at `75d9dac3`, Firestorm 26.5.0):

- Same region and `GroupPositionZ < 766` bounds as the geometry query; the renderer also keeps the geometry loop's altitude bound
  (`terrain.TerrainHeightMin + 256` for a prim inside the region square).
- `PCode = 9` (a prim): only prims carry a light parameter; trees and grass (255, 111, 95) are vegetation.
- `COALESCE(State, 0) = 0`: a root with a non-zero `State` is an attachment (`SceneObjectPart.IsAttachment`). Halcyon never persists
  attachments (`SceneObjectGroup.isTimeToPersist` is false for them) and deletes any stale `PCode = 9 AND State <> 0` row when a region loads
  (`MySQLRegionData.LoadObjects`), and the viewer draws attachment lights only when asked (`pipeline.cpp`, `RenderAttachedLights`); an avatar's
  lamp does not belong on a region map. Attachments can therefore appear in the table only as crash leftovers.
- `ExtraParams` non-null, 23 to 1024 bytes (the count byte, one 6-byte parameter header and the 16-byte light; real blobs are tens of
  bytes, so a larger one is not transferred) and containing the bytes `20 00 10 00 00 00` (kind `0x0020`, length 16, little endian), which every
  valid light parameter has. The pattern can match by chance, so the true parse stays in C#; it cannot miss a valid light. This keeps sculpt-,
  flexi- and material-carrying prims, whose blobs are as long as a light's, out of the result.

**What is not filtered, from Halcyon and viewer source.** `ObjectFlags` is the persisted `PrimFlags` of the part (`MySQLRegionData` writes
`prim.ObjectFlags`; `LocalFlags`, the transient folded permission bits, are never persisted). `0x20000` is `FLAGS_OBJECT_TRANSFER` and `0x40000`
`FLAGS_OBJECT_GROUP_OWNED` (Firestorm `object_flags.h`, bits 17 and 18; Halcyon's `PermissionsModule` uses them as `ObjectTransfer` and
`ObjectGroupOwned` in the flags it sends a client): they tell a client who owns or may take the object. Phantom (`0x400`) only changes the
physics shape (`GeneratePhysicsAddPrimShapeFlags`). In the viewer a volume is a light exactly when it has a light parameter
(`LLVOVolume::getIsLight`); `calcNearbyLights` then excludes it only for avatar muting or complexity, attachments, and distance, never for
scale, texture, alpha or phantom. So the light query ignores these flags, scale, texture and the prim's visibility. (The geometry query's
`0x40000|0x20000` rule was a mistake for the physical and temporary flags; [0038](0038-exclude-moving-prims-by-real-flags.md) corrects it for both queries, and the light query now skips moving prims too.)

**Bounds.** At most `Prim.MaxLightRows = 4096` rows per region database (`LIMIT 4097` learns whether the cap was hit), in UUID order so the cut is
deterministic, each at most 1024 bytes of `ExtraParams`: about 4 MiB per region, and a region has at most eight neighbours. The renderer still
keeps only its 128 brightest lights. A cut read is reported (`PrimLightSet.Truncated`) and logged once per render, never silent. 4096 is a guard
against a pathological region, not a budget: it takes more than 4096 prims each carrying a real light parameter to reach it.

**Renderer.** Lights come solely from the query: the geometry loop no longer collects them, so a lamp that is also drawn is not counted
twice, and the "only if triangles were produced" condition is gone. `ExtraParams.TryRead` still judges the blob: a blob it refuses (a malformed
sculpt parameter, say) gives no light, a light parameter that is itself malformed gives none and never refuses a drawn prim. Positions are
computed as the geometry loop computes them (usable root rotation, normalized, finite). Canonical order-independent summing, the 128 cap and
the reach bounds are unchanged; exact duplicates, being distinct prims, are distinct lights.

**Defaults are untouched.** `OBBRenderer.ResolveLightsAsync` runs the query only for a frame that is non-default *and* whose lighting inputs
differ from the default's (the condition under which the light grade runs at all). With `[Environment] Enabled = false`, a default frame, or
a frame that differs only in water or horizon colour, nothing new is read and every pixel is as before; the E1 water goldens and the default
hashes in `EnvironmentLightTests` are unchanged. A failed light read fails the tile like any other read, so a transient outage cannot publish
a night tile without its lamps.

**Known limits.** Not run against a live Halcyon database or compared with a viewer. A neighbour's lights are limited by the same
4096-row cap, applied before reach (a neighbour full of far lights could displace edge lights; pathological only). A child prim whose root
row is missing (an orphan left by a crash) is skipped with no light rather than failing the tile: a light is cosmetic, and the light query is
broader than the geometry query, so failing would block tiles over a glow. A root row that is present but malformed still aborts the read.

Evidence: [light query](../../Source/DataReader/Entities/Prim.cs), [Region.GetLightPrimsAsync](../../Source/DataReader/Entities/Region.cs),
[renderer wiring](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
[MySQL read tests](../../Source/UnitTests/Database/LightReadTests.cs) (tiny, untextured, phantom, group-owned and transferable lamps read;
non-lights, vegetation, attachments, oversized blobs excluded; child with root rotation; neighbour shift; cap; failure and cancellation; a
night tile lit only by a 0.3 m phantom lamp, and a disabled renderer that never runs the query),
[render tests](../../Source/UnitTests/Rendering/EnvironmentLightTests.cs) (light-only lamp, solely-from-query, no doubling, row order and
duplicates, the query not run for disabled, default, water-only and horizon-only frames; review image `environment-night-small-lamps.png`).
Upstream (read only): Firestorm `object_flags.h`, `pipeline.cpp` `calcNearbyLights`, `llvovolume.cpp` `getIsLight`; Halcyon `SceneObjectPart.cs`
(`ObjectFlags`, `GetEffectiveObjectFlags`, `IsAttachment`), `SceneObjectGroup.cs`, `MySQLRegionData.cs`, `PermissionsModule.cs`.

## Note 2026-12-18: PBR faces (ADR 0083)

The point-light paragraph above leaves the viewer's PBR path aside ("its extra `x3` is not modelled"). That remains true of legacy faces. For a
PBR face, drawn since [0083](0083-pbr-materials.md), the PBR light branches are now modelled by `PbrShade`: the deferred point
lights at 3.25 for `OPAQUE` and `MASK` and the forward branch at 3 for `BLEND` (0083's shading-model amendment corrects the `x3` this record
cites, which is the forward pass's), over the same light set, ranking, attenuation and 128-light cap. Sprites still take no local lights.
