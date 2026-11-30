# 0049. The default environment follows EEP: no calibration to it, no classic water when enabled

- Status: Accepted
- Date: 2026-11-30
- Recorded: 2026-11-30
- Kind: Change
- Historical evidence: Not applicable
- Implementation: Brief 04 stage E6 (owner direction 2026-11-30): `SkyLight`, `LightGrade`, `DisplayTransform`, `Haze`, `WaterFog.Deep`, `EnvironmentLook.VoidOcean`, `PixelEnvironment`, `OBBRenderer`, `SurfaceRasterizer`, `TileGenerator`, `SuperTileGenerator.OceanFill`, `MapUpdateCoordinator.VoidOceanRedraw` and its wiring in `Program`; container-free unit and render tests with goldens re-recorded after image review; a before/after render of the development grid at 512 px (Evidence); not compared with a running viewer, not run on an operator grid
- Supersedes: [0033](0033-region-environment-frame-and-water.md), only that a frame replaces the MapTileInfo palette "inside that region" while the default frame and the void ocean tile keep the configured colours, and that the configured `WaterOverlay` is composited over fogged water while environments are enabled; [0034](0034-environment-light-and-haze.md), only its normalization (the gain relative to flat ground under the default frame and the gamma ratio relative to the default's), its E3 calibration relative to the default (`a = atten.r / atten.r(default)`, `b = haze colour - haze colour(default) * a`) and the haze skip that came with it, its moon light scaled by `moon_brightness`, its unscaled sunlight colour and plain ambient (the viewer's `pow(ambient, 0.9) * 0.57`, luminance and sunlight scaling are now modelled), its "sky gamma as a soft clip inside the light grade", and the `WaterOverlay` composite in the water step while enabled; [0035](0035-environment-shadows-from-a-height-field.md), only the shadowed direct term `max(n . L, 0) * (1 - shadow)` (now the viewer's `min(n . L, 1 - shadow)`) and "The gain normalization ... is unchanged"; [0036](0036-parcel-environments-as-a-per-pixel-frame-field.md), only what [0043](0043-light-and-shadow-every-region.md) left of the default-frame pixel's own pipeline, its palette water; [0043](0043-light-and-shadow-every-region.md), only its "What is kept" bullets on the gain normalization, the default frame's palette water, the default-haze skip and the void ocean tile's configured colours, and the Consequences' "only flat unshadowed ground in the default sky is" the old picture. Everything else in those records stands; [0048](0048-environment-auto-detects-eep.md) says nothing this record contradicts and is not superseded
- Superseded by: [0050](0050-water-surface-wavelets.md), only that the void ocean "has no position, so it is one colour" without waves and its value `(11, 36, 58)`: it stays one colour, now bottomless water under a flat water surface with the viewer's surface terms. Water everywhere else gains E7's surface; everything else here stands

## Context

[0043](0043-light-and-shadow-every-region.md) lit and shadowed every frame, Halcyon's default included, but kept three things calibrated to the
default frame: E2's gain normalization (flat, unshadowed ground under the default sky kept its exact texture colour), E3's haze taken relative to the
default haze (so the default sky's own haze was the identity and was skipped), and the default frame's water drawn from the configured
`[MapTileInfo]` ocean and beach palette and `WaterOverlay`. The void ocean tile kept the configured colour and `OceanOverlay`.

Owner direction, 2026-11-30 (restated here so this record does not depend on the external brief): "water and everything should be fully following
EEP even for the default environment"; and, later the same day, "when environment rendering is enabled, EEP wins over classic rendering, with no
exceptions. The void ocean uses the grid's default EEP, with no separate ocean configuration. Old ADRs are not a reason to keep the classic look when
enabled: supersede them." The last answer replaces an earlier idea of optional EEP-style configuration for the void ocean: there is **no new
ocean configuration**, and the classic water keys stay, for the disabled path only. An alternative map style ("pirate map") may come back later in
a brief of its own; nothing here builds hooks for it. The owner's standing decisions apply: one renderer evolving in place, shading baked into the
base tiles, no readability floor.

Without the normalization something has to set the absolute exposure, and the decision below must not invent a constant for it. So this stage read
how Firestorm 26.5.0 (`e5a7184a`, read only, nothing copied) takes a diffuse surface from its sky values to an 8-bit pixel.

## Decision

**Every frame is drawn by its own values, the default's included.** With `[Environment] Enabled` resolved true there is no reference frame, no
gain, no identity skip and no palette: the default frame is one frame among others, and `EnvironmentFrame.IsDefault` changes no pixel.

**The viewer path that applies.** Every sky of Halcyon's default day stores `reflection_probe_ambiance` 0 (Halcyon `DefaultEnvironments.cs` 342 and
`bin/assets/EnvironmentAssetSet/halcyon-day.llsd`, `b8677802`). Because the key is present, the viewer can neither auto-adjust the sky nor run its
classic mode (`llsettingssky.cpp` 1177-1185, 1825-1833; `llsettingsvo.cpp` 810), and because its value is 0 the tonemap pass runs with `NO_POST` and
`LEGACY_GAMMA` whatever the user's HDR, exposure and tonemap settings (`pipeline.cpp` 7908-7915). The stages, read against the viewer's defaults in
`app_settings/settings.xml`:

| Stage | Viewer (Firestorm `e5a7184a`) | The map |
| --- | --- | --- |
| Light colour | sunlight colour scaled to a largest channel of at most 1, clamped (`pipeline.cpp` 6426-6440); the moon uses the same colour (`llsettingssky.cpp` 1686-1689), `moon_brightness` is never read by the deferred shaders; none when no body is up (6443-6449) | followed |
| Sunlit | that colour times `exp(-light_atten / max(1e-6, L.z))` (`atmosphericsFuncs.glsl` 66, 75-76), `srgb_to_linear`, times `RenderHDRSkySunlightScale` 1.0 (158, 163; `settings.xml` 13370) | followed |
| Amblit | `pow(ambient + (1 - ambient) cloud_shadow 0.5, 0.9) * 0.57` (113, 125) times `ambientLighting = 1 - (0.5 min(abs(n . L), 1))^2` (137-152), `srgb_to_linear`, luminance (156-157), times `RenderSkyAmbientScale` 1.0 (164; 13381); with probe ambiance 0 the probes return this amblit (`reflectionProbeF.glsl` 569-571, `llreflectionmapmanager.cpp` 1142, 1220) | followed |
| Surface | legacy (non-PBR) branch, outside classic mode: `albedo * (amblit + min(da, scol) * sunlit)` (`class3/deferred/softenLightF.glsl` 208-240), final scale 1 (279-283); local lights add linear light, unscaled (`pointLightF.glsl`, `multiPointLightF.glsl`, `spotLightF.glsl`) | followed; `scol` is E4's `1 - shadow`; prim lights and projectors as in [0034](0034-environment-light-and-haze.md) and [0047](0047-projectors-as-textured-frustum-lights.md) |
| Haze | `srgb_to_linear(2 * additive) * sky_hdr_scale` blended as `source + destination * atten.r` (`hazeF.glsl` 89-91; `pipeline.cpp` 9966); `sky_hdr_scale` is 1 for probe ambiance 0 (`llsettingsvo.cpp` 856) | followed, for E3's nominal overhead camera |
| Exposure | `RenderExposure` 1.0 (clamped 0.5..4) times an auto-exposure map measured from the screen (`pipeline.cpp` 7776-7887, 7937-7945) | **not applied by the viewer on this path**: `NO_POST` never calls `toneMap` (`postDeferredTonemap.glsl` 58-62), so the scale is exactly 1 and no camera measurement exists to imitate |
| Tonemap | ACES (`RenderTonemapType` 1) mixed by `RenderTonemapMix` 0.7 (`tonemapUtilF.glsl` 121-150; `llsettingsvo.cpp` 812-815) | **not applied by the viewer on this path**, for the same reason |
| Display | clamp to 0..1 (`postDeferredTonemap.glsl` 61), `linear_to_srgb` (65), `legacyGamma = 1 - (1 - c)^gamma` with the sky's gamma (67-68, 44-50; `llsettingsvo.cpp` 868), clamp (73); the default sharpening pass applies the same gamma (`pipeline.cpp` 8136-8142) | followed (`DisplayTransform`); Halcyon's gamma is 1, so the identity there |
| Sharpening, glow bloom | CAS sharpening and a 512-wide blurred glow buffer added after the tonemap (`pipeline.cpp` 8010-8125) | **dropped**: screen-space effects of the viewer's window, with no top-down equivalent |

So the absolute exposure is the viewer's own: none. For Halcyon's default midday (sun 73.3 degrees) flat ground receives about
`(0.82, 0.66, 0.48)` of a white surface's linear light; flat white ground displays as `(233, 212, 185)` before haze and `(229, 209, 183)` after it,
and black ground as `(7, 10, 21)`.

**Composition.** Unchanged from [0034](0034-environment-light-and-haze.md): surface colour, light, water fog if submerged, haze, each stage 8-bit sRGB in and
out; the display step (gamma) now runs once, inside the last stage, as the viewer runs it on the finished picture, instead of inside the light grade. The
light stage clamps at 1 before encoding; the viewer clamps once at the end, so a pixel lit above white and then fogged or hazed can differ (lamps,
very bright skies). The `PixelEnvironment` haze pass covers every frame.

**Fullbright and glow, re-derived.** A fullbright face is unlit in the viewer: its texture colour in linear light, hazed, then displayed. With no exposure
and gamma 1 that is its own colour, which is what the map's emissive exemption gives. A glowing face is *not* exempt in the viewer: it is lit like any face,
and its glow adds a bloom of its displayed colour, blurred in screen space (`LLDrawPoolGlow`, `glowExtractF.glsl`, `glowF.glsl`). The bloom has no
top-down equivalent (its size and strength are set by the window's glow buffer), so the map keeps [0034](0034-environment-light-and-haze.md)'s binary glow
exemption as its stand-in, a stated deviation: at night a glowing face is brighter on the map than its lit colour plus a bloom would make it in-world.

**Shadow (E4).** The direct term is the viewer's `min(clamp(n . L, 0, 1), 1 - shadow)` instead of `max(n . L, 0) * (1 - shadow)`; they agree for a fully
lit and a fully shadowed surface and differ only within E4's soft edge. Projector shadows ([0047](0047-projectors-as-textured-frustum-lights.md)) are
unchanged.

**Haze (E3).** Absolute, from the same nominal overhead camera for every sky: `out = in * atten.r + b`, `b = srgb_to_linear(2 * additive)`. The default sky
hazes a little; dense fog still greys a region out. The glow term still uses the viewer's default glow, not the sky's own `glow` (the frame carries none).

**Water (E1).** Every frame fogs its submerged terrain and prims with its own water settings, the default's included: no ocean or beach palette and no
`WaterOverlay`. Shallows are the lit bed seen through the default water fog; there is no beach colour.

**The void ocean.** The tile outside every region (also the placeholder of an offline region without an earlier tile) is bottomless water under the
grid's default environment, drawn by the same functions as a region's pixels: `WaterFog.Deep` (the limit of E1 as depth grows: no surface, in-scatter
`min(kd / (kd + ks), 1)^(1/1.7)`) then the default sky's haze and display step. Without waves (E7) it has no position, so it is one colour, `(11, 36, 58)`. Zoom
ancestors (`SuperTileGenerator`) fill empty grid space with that same colour when enabled, and with the configured `OceanColor` only when
disabled. Every output carries the resolved value it was drawn with: when `"auto"` resolves differently at a server's membership refresh, the
next serialized update (`MapUpdateCoordinator`) redraws the ocean tile and regenerates every live zoom ancestor from all members, bottom-up, with
the new value, inside the serialized update and output lease of [0018](0018-update-queue-and-output-lease.md), through the same atomic file replacement as every tile; a failed redraw is retried by
the next update. Region tiles are not redrawn on such a change and take the new picture when they next render
([0048](0048-environment-auto-detects-eep.md)), so an offline region's earlier placeholder tile keeps the colour it was drawn with.
A default region's deep water tends to the same colour, so a default coast shows no seam in the water model; where a region's bed still shows through,
the edge is the bed, as in-world. A region with custom water meets the ocean at a hard seam.

**The grid's default EEP.** Halcyon (read at `b8677802`) has no grid-level default environment to read: the default day is built in code
(`DefaultEnvironments.DefaultDayCycle()`, used by `EnvironmentState.DefaultDay`), the environment module reads no configuration (`ExtEnvironmentModule.Initialize`:
"Nothing to read"), and the core database has no environment table. The grid's default is therefore Halcyon's built-in default day, which the map
already embeds ([0033](0033-region-environment-frame-and-water.md), `HalcyonDefaultEnvironment`; its values for the keys the map uses are unchanged from
`d881bc44` at `b8677802`).

**What `Enabled = false` keeps.** Everything: no environment read, the configured `OceanColor*`, `BeachColor*`, `WaterOverlay` and `OceanOverlay`, byte-identical
to the starting commit's classic path (the existing golden hashes pin it). The keys stay valid settings, are not converted or removed ([0031](0031-removed-settings-fail-loading-but-convert.md)
does not apply), and are ignored while enabled; startup logs one info line naming those set to non-default values.

## Consequences

Default regions now look as the viewer draws them under Halcyon's default midday: land somewhat darker and warmer than its texture colours, a faint
haze, and water that is the default water's dark blue-green over a visible bed in the shallows, instead of the configured palette with its beach band.
Custom-environment regions change too: absolute light (their own sun and ambient, no division by the default's), the viewer's moon (the sunlight colour,
whatever `moon_brightness` says), the sky's gamma applied to the whole picture, absolute haze and no overlay. Operators who tuned the ocean colours see
them only with environments off; the startup line tells them.

Limits, stated: skies whose `reflection_probe_ambiance` is absent (the viewer's classic mode: `sunlit * 1.35`, a different ambient mix, final scale 1.1) or
above 0 (the viewer's HDR path: sky HDR scale, reflection-probe ambient, auto-exposure and the ACES tonemap) take other viewer paths. The frame does not
carry that key, so such a sky is drawn by the path of Halcyon's default skies (probe ambiance 0, which Halcyon's own presets and a sky built from the
viewer's defaults store). Glow bloom and sharpening are not modelled; glow keeps the binary exemption. Intermediate stages clamp at 1. Region tiles, offline placeholders
included, are not redrawn when the resolved value changes (0048); the ocean tile and the zoom tiles are.

## Evidence

- Source: [SkyLight and LightGrade](../../Source/Anaximander/Environment/LightGrade.cs), [DisplayTransform](../../Source/Anaximander/Environment/DisplayTransform.cs),
  [Haze](../../Source/Anaximander/Environment/Haze.cs), [WaterFog](../../Source/Anaximander/Environment/WaterFog.cs),
  [EnvironmentLook](../../Source/Anaximander/Environment/EnvironmentLook.cs), [PixelEnvironment](../../Source/Anaximander/Environment/PixelEnvironment.cs),
  [OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs), [SurfaceRasterizer](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs),
  [TileGenerator](../../Source/Anaximander/Renderers/TileGenerator.cs), [Program](../../Source/Anaximander/Program.cs).
- Tests: [pure light, haze, display, water and void ocean](../../Source/UnitTests/Environment/LightAndHazeTests.cs) (the irradiance against an independent
  write-out of the viewer chain for many frames, normals and shadows; pinned default values; sunlight above 1; the moon; monotonic and finite from
  night to blinding skies; the display step at gamma 1 and its legacy gamma; default water without a palette; the void ocean colour),
  [zoom ancestors and the flip](../../Source/UnitTests/Rendering/VoidOceanZoomTests.cs) (an all-ocean region's ancestors are the void ocean
  everywhere when enabled and byte-identical to the classic output when disabled; a change of value redraws every ancestor and raw cache and back),
  [water renders](../../Source/UnitTests/Rendering/EnvironmentWaterTests.cs) (disabled still the starting commit's hashes; the default drawn by its own
  values with the palette keys and overlay ignored; the beach slope; the void ocean tile enabled and disabled; the ignored-keys line),
  [light](../../Source/UnitTests/Rendering/EnvironmentLightTests.cs), [shadows](../../Source/UnitTests/Rendering/EnvironmentShadowTests.cs),
  [parcels](../../Source/UnitTests/Rendering/EnvironmentParcelTests.cs), projector and plant goldens; every re-recorded hash is listed in Goldens below.
- Goldens (every changed hash re-recorded only after the before and after review images were compared side by side; the
  disabled-path hashes `GoldenPlain` and `GoldenOverlay` of the starting commit, and the plants' disabled `grove-default`, are unchanged):
  `EnvironmentWaterTests` `GoldenDefaultLit` and `GoldenDefaultLitOverlay` became one `GoldenDefault` (the default frame's water is now the default
  water fog, its land absolutely lit and hazed, and the overlay is ignored); `EnvironmentLightTests` the four water-only cases (the default sky's
  absolute light and haze on land; with the overlay ignored, the murky pair now share one hash), the eight `ReviewGoldens` and the five
  `ShadowlessReviewGoldens` (noon and dusk darker and warmer, the moonlit scene lit by the sunlight colour, lamps relatively brighter against a
  dimmer ambient, the fog strip's absolute haze; the unused shadowless strip entries were dropped); `EnvironmentShadowTests` its four review hashes;
  `ProjectorRenderTests` and `ProjectorShadowRenderTests` (lamp and projector light no longer divided by the default's flat-ground irradiance, so
  brighter pools); `PlantReviewTests` six of seven tree hashes and the three grass hashes (default-sky scenes: absolute light and haze).
- Development grid (the 13-region grid, 12 region renders, 512 px PNG, read-only, Release, one run of the starting commit exported with `git archive` and one of this
  change, `[Environment] Enabled` resolved true by auto, default `[MapTileInfo]` keys so no ignored-keys line): every rendered tile changed. Default
  regions lost the cyan palette ponds and beach bands: their ponds are the bed seen through the faint default water, the land is warmer and darker;
  the shallow-water test region shows its submerged bed and prims instead of a cyan sheet; the night region is darker with brighter lamp pools;
  the void ocean tile and the offline placeholder went from `(0, 0, 255)` to `(11, 36, 58)`; zoom-3 tiles still filled empty quadrants with
  `(0, 0, 255)` in that first run; after `SuperTileGenerator` followed the switch, a third run of the same grid (512 px, enabled) left no
  `(0, 0, 255)` pixel in any of its 32 zoom tiles, and their empty space and the ocean tile are `(11, 36, 58)`. Render times per region rose from 1.2 to 3.4 s to 1.6 to 3.8 s on a shared, loaded machine
  (the per-pixel ambient conversion and the haze pass that now runs for every frame).
- Upstream (read only): Firestorm `e5a7184a`: `pipeline.cpp`, `llsettingsvo.cpp`, `llinventory/llsettingssky.cpp`, `llreflectionmapmanager.cpp`,
  `app_settings/settings.xml`, `shaders/class1/windlight/atmosphericsFuncs.glsl`, `shaders/class3/deferred/softenLightF.glsl`, `hazeF.glsl`,
  `reflectionProbeF.glsl`, `shaders/class1/deferred/postDeferredTonemap.glsl`, `tonemapUtilF.glsl`, `exposureF.glsl`, `luminanceF.glsl`,
  `shaders/class1/effects/glowExtractF.glsl`, `glowF.glsl`, `lldrawpoolsimple.cpp`; Halcyon `b8677802`: `DefaultEnvironments.cs`, `EnvironmentState.cs`,
  `ExtEnvironmentModule.cs`, `SettingsAsset.cs`, `bin/assets/EnvironmentAssetSet/halcyon-day.llsd`, `database/halcyon-core-base.sql`.
- Not verified: no viewer was run, so nothing was compared with a viewer picture; the reading of which viewer path applies rests on source alone. Not run
  against a live Halcyon or an operator grid.
- Supersedes only the parts named in the header; their reasoning is unchanged and stays where it was written.
