# 0049. The default environment follows EEP: no calibration to it, no classic water when enabled

- Status: Accepted
- Date: 2026-11-30
- Recorded: 2026-11-30
- Kind: Change
- Historical evidence: Not applicable
- Implementation: amended 2026-11-30 after a review ([below](#amendment-2026-11-30-every-sky-path-and-the-flip-bookkeeping)); E6 (owner direction 2026-11-30): `SkyLight`, `LightGrade`, `DisplayTransform`, `Haze`, `WaterFog.Deep`, `EnvironmentLook.VoidOcean`, `PixelEnvironment`, `OBBRenderer`, `SurfaceRasterizer`, `TileGenerator`, `SuperTileGenerator.OceanFill`, `MapUpdateCoordinator.VoidOceanRedraw` and its wiring in `Program`; container-free unit and render tests with goldens re-recorded after image review; a before/after render of the development grid at 512 px (Evidence); not compared with a running viewer, not run on an operator grid
- Supersedes: [0033](0033-region-environment-frame-and-water.md), only that a frame replaces the MapTileInfo palette "inside that region" while the default frame and the void ocean tile keep the configured colours, and that the configured `WaterOverlay` is composited over fogged water while environments are enabled; [0034](0034-environment-light-and-haze.md), only its normalization (the gain relative to flat ground under the default frame and the gamma ratio relative to the default's), its E3 calibration relative to the default (`a = atten.r / atten.r(default)`, `b = haze colour - haze colour(default) * a`) and the haze skip that came with it, its moon light scaled by `moon_brightness`, its unscaled sunlight colour and plain ambient (the viewer's `pow(ambient, 0.9) * 0.57`, luminance and sunlight scaling are now modelled), its "sky gamma as a soft clip inside the light grade", and the `WaterOverlay` composite in the water step while enabled; [0035](0035-environment-shadows-from-a-height-field.md), only the shadowed direct term `max(n . L, 0) * (1 - shadow)` (now the viewer's `min(n . L, 1 - shadow)`) and "The gain normalization ... is unchanged"; [0036](0036-parcel-environments-as-a-per-pixel-frame-field.md), only what [0043](0043-light-and-shadow-every-region.md) left of the default-frame pixel's own pipeline, its palette water; [0043](0043-light-and-shadow-every-region.md), only its "What is kept" bullets on the gain normalization, the default frame's palette water, the default-haze skip and the void ocean tile's configured colours, and the Consequences' "only flat unshadowed ground in the default sky is" the old picture. Everything else in those records stands; [0048](0048-environment-auto-detects-eep.md) says nothing this record contradicts and is not superseded
- Superseded by: [0066](0066-default-environment-from-the-grid.md), only the paragraph "The grid's default EEP" (Halcyon has no grid-level default to read: it publishes its default day cycle as a library asset of a fixed id, which is now read); [0050](0050-water-surface-wavelets.md), only that the void ocean "has no position, so it is one colour" without waves and its value `(11, 36, 58)`: it stays one colour, now bottomless water under a flat water surface with the viewer's surface terms. Water everywhere else gains E7's surface; everything else here stands; [0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md), only that zoom tiles fill empty grid space with the void ocean colour (now the repeating far tile), and the flip redraw, extended: a flip also adds or removes the ocean ring

## Context

[0043](0043-light-and-shadow-every-region.md) lit and shadowed every frame, Halcyon's default included, but kept three things calibrated to the
default frame: E2's gain normalization (flat, unshadowed ground under the default sky kept its exact texture colour), E3's haze taken relative to the
default haze (so the default sky's own haze was the identity and was skipped), and the default frame's water drawn from the configured
`[MapTileInfo]` ocean and beach palette and `WaterOverlay`. The void ocean tile kept the configured colour and `OceanOverlay`.

Owner direction, 2026-11-30 (restated here): "water and everything should be fully following
EEP even for the default environment"; and, later the same day, "when environment rendering is enabled, EEP wins over classic rendering, with no
exceptions. The void ocean uses the grid's default EEP, with no separate ocean configuration. Old ADRs are not a reason to keep the classic look when
enabled: supersede them." The last answer replaces an earlier idea of optional EEP-style configuration for the void ocean: there is **no new
ocean configuration**, and the classic water keys stay, for the disabled path only. An alternative map style ("pirate map") may come back later in
a design of its own; nothing here builds hooks for it. The owner's standing decisions apply: one renderer evolving in place, shading baked into the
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
| Surface, PBR faces (row added by the 2026-12-18 amendment below) | PBR branch (Firestorm `f73fec741f`): `pbrBaseLight` and `pbrPunctual` with the split-sum IBL in the deferred pass (`OPAQUE`, `MASK`), `pbralphaF.glsl` in the forward pass (`BLEND`); emissive added unlit; fullbright and glow do not apply | followed by `PbrShade` ([0083](0083-pbr-materials.md)): view straight down in 2D, yaw-averaged in sprites, `scol` as above; the probes are a sky stand-in; unlit base colour when environments are disabled |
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

## Amendment 2026-11-30: every sky path and the flip bookkeeping

A review and the owner's dispositions ("EEP wins, no exceptions") prompted this amendment. The decision above
stands except where this section says otherwise; its reasoning stays as written.

**Every sky path.** The frame (schema 3) carries the sky's `reflection_probe_ambiance` (its value, 0..10, and whether the key is present)
and its `glow`, read from frames and from script overrides (a script's `SKY_REFLECTION_PROBE_AMBIANCE` writes the key); blending lerps the value
and takes the later keyframe's presence, as `LLSettingsSky::blend` does (`llsettingssky.cpp` 611-617). The viewer's path follows from it:

- **Key absent: classic mode** (`canAutoAdjust`, `llsettingssky.cpp` 1177-1185; `classic_mode`, `llsettingsvo.cpp` 810, with the default
  `RenderSkyAutoAdjustLegacy` 0). The viewer erases the key when it saves a sky it can auto-adjust (1267-1269), so every sky converted from
  Windlight and re-saved has none. Followed deterministically: the ambient stays coloured and unlinearized (`atmosphericsFuncs.glsl` 154-159),
  `sunlit *= 1.35` (`softenLightF.glsl` 159-160), the surface is `albedo * 1.1 * srgb_to_linear(amblit * 0.9 + linear_to_srgb(min(da^1.2, lit))
  * sunlit * 0.7)` (226-233, 279-283), local lights are scaled by 0.9 (`pointLightF.glsl` 153-156, `multiPointLightF.glsl` 173-176,
  `spotLightF.glsl` 271-275), the water's glitter takes the unlinearized `sunlit` (`waterF.glsl` 217, 256), and the display is the legacy one
  (the probe ambiance reads 0, so `NO_POST` and `LEGACY_GAMMA`). Tested against an oracle written from the shaders.
- **Key 0: the legacy path** of the decision above (Halcyon's default skies).
- **Key above 0: the HDR path.** Followed where it is deterministic: the haze's colour and the sky radiance the water reflects are multiplied by
  `sky_hdr_scale = sqrt(gamma) * 2` (`llsettingsvo.cpp` 831-834; `hazeF.glsl` 89-91), and the display is `toneMap` (`tonemapUtilF.glsl`
  121-150) with the ACES fit (`RenderTonemapType` 1, 37-90) mixed with the exposed colour by `RenderTonemapMix` 0.7 (`settings.xml` 14106;
  `llsettingsvo.cpp` 812-815), then `linear_to_srgb` without the legacy gamma. **Exposure 1**: `RenderExposure` 1.0 times the exposure map,
  which starts at 1 (cleared to 1, `pipeline.cpp` 1699-1704); the viewer's auto-exposure measures its own screen and settles between
  `1 / hdr_scale` and `hdr_scale` (`pipeline.cpp` 7858-7869; 0.5 to 2 at gamma 1), which a map cannot measure. **Residual, not modelled:** that
  settled exposure (up to a factor 2 either way in linear light) and the reflection-probe ambient that the viewer mixes in by the ambiance
  (`reflectionProbeF.glsl` 569-571), which needs a probe capture of the scene; surfaces are lit with the legacy amblit.

A region whose sky (or a parcel's) takes the classic or HDR path is named in one info line per renderer, region and path, so a tile that differs
from the default skies' path is never silent. E3's glow term now uses the sky's own `glow` (Halcyon's default day stores (4, 0.002, -0.45); the
viewer's default (5, 0.001, -0.4799) is the fallback for a hand-written frame without it), which also moves the default frame's haze by at most a
level. The probe claim above holds for automatic probes and probe prims of ambiance 0: a reflection-probe prim with its own ambiance raises
the ambient locally (`llreflectionmapmanager.cpp` 1220), and the viewer's SSAO (`softenLightF.glsl` 109-117) is not modelled either.

**The flip bookkeeping.** `VoidOceanFollower` holds the value the published void ocean was drawn with. On a change it becomes unknown
**before** the ocean tile is redrawn, and is committed only after every write of the update succeeded, so an update that fails anywhere after a
redraw began leaves the next update to redraw the ocean tile and every live ancestor again, whatever value it then sees (a flip that failed and
flipped back no longer leaves the abandoned style). Its order (the membership refresh, the renders, the ocean tile, the zoom, the cleanup, the
commit), the retry after a failure and the commit are tested through it.

**The seam claim.** "A default coast shows no seam in the water model" above is too strong. Bottomless default water matches the void ocean
(now the wave field's mean, [0050](0050-water-surface-wavelets.md) amendment); a sea bed that still shows through the water, which with the
default fog density of 2 lets 45 % of the bed through at 20 m, meets the void ocean at a visible step, as in the viewer, whose void water has
nothing beneath it. The zoom test no longer paints the region tiles with the void colour it then finds.

**Linear light between the light and the water fog.** A submerged surface's lit colour reaches E1 in linear light, unclamped, and the fogged
colour is clamped once when it is stored, as the viewer does; the review's case (a hot sky lighting a white bed to 1.19, under 5 m of water) now
matches the viewer chain within a level (it was 18 levels short). The stored stages remain 8-bit, so a dry surface lit above white is clamped
before the haze: in that hot sky white ground is at most 12 levels (summed over the channels) from the viewer chain, measured in the test; a
sky gamma far from 1 still amplifies the 8-bit step. Carrying linear values through the whole tile would need a float buffer per pixel and
was not done.

**Cost.** Measured once at 4096 px in Release (`EnvironmentCostTests`, explicit) on a shared machine whose load
average was 25 to 48 during the run, so only the large figures mean anything: a land scene (60 towers) rendered in 32.8 s disabled and 67.8 s
enabled, a scene of about 85 % water in 37.7 s and 77.1 s; the shadow field and sweep took 0.43 to 0.48 s, and the water surface pass was within
the noise (5.8 s on land, not resolved on the water scene). On their own, over 4096 x 4096 pixels: the haze and display pass 0.1 s, now that it
maps the tile's pixels through its tables in place (the review measured 22.7 s through per-pixel accessors in a Debug build), and the light grade
2.6 s with varying normals (three powers for the grey ambient and three for the encoding per pixel; a table over `|n . L|` would remove the first
three at the cost of exactness and was not done). The rest of the enabled cost is the terrain grade's per-pixel normal (four height samples) and
the rasterizer's second pass for the caster field, as ADR 0043 measured. The void ocean's mean takes 0.24 s at 256 px per region and 0.77 s at
32 px, once per process, water and map.

Evidence: [LightingPathTests](../../Source/UnitTests/Environment/LightingPathTests.cs) (the path from the key; parsing, blending and overrides;
the codec; classic mode against its oracle, brighter than the legacy path, prim lights x 0.9; the HDR haze and its display against an ACES oracle;
one note per region and path; the hot white bed), [VoidOceanZoomTests](../../Source/UnitTests/Rendering/VoidOceanZoomTests.cs) (the follower),
[EnvironmentCostTests](../../Source/UnitTests/Rendering/EnvironmentCostTests.cs) (explicit). Goldens re-recorded after the before (E7 commit, exported with `git archive`) and after review images were compared: the haze's glow term
and the linear carry move most enabled pixels by at most one level (`EnvironmentLightTests` review and shadowless hashes, `EnvironmentShadowTests`
review hashes, the four water-only cases, `EnvironmentWaterTests.GoldenDefault`, `WaterSurfaceRenderTests.GoldenDefault` and its E1 picture,
nine `PlantReviewTests` hashes); the environment fixtures `murky-water.llsd`, `clear-water.llsd` and `night-only.llsd` store no
`reflection_probe_ambiance`, so their skies are now classic (up to 17 levels: brighter, coloured ambient, stronger glints in
`WaterSurfaceRenderTests.GoldenCustom`); the projector goldens and the disabled hashes are unchanged.

## Amendment 2026-12-18: the surface table's PBR branch (ADR 0083)

The surface table above gains a row for PBR faces. Until then every face took the legacy branch, because the map drew no PBR face (it drew a PBR
face's texture entry before [0083](0083-pbr-materials.md), and then omitted the face until 0083's shading-model amendment). Since then a PBR face is shaded by
`PbrShade` from the same frame values (sunlit, amblit, `scol`, the display), with the viewer's PBR branch in place of the legacy one; its
departures (the sky stand-in for the probes, the G-buffer's precision, the `BLEND` haze ordering and light set) are recorded in 0083's amendments on the baked shading model and
on PBR faces drawn in 2D. Legacy faces, terrain and water are unchanged and every existing golden is byte-identical.
