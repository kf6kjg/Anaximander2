# Brief 04 review 04: E6, the default environment follows EEP (96aad7d..6d4ac45)

Reviewer: fresh-context adversarial pass, 2026-11-30. Scope: `git diff 96aad7d..6d4ac45 -- Source docs` (candidates cf2ce51 and 6d4ac45),
ADR 0049 and the parts of 0033-0036 and 0043 it supersedes, the brief's "The default follows EEP (2026-11-30)" section, E6 row and owner
answers. The working tree was not read for `Source/Anaximander/Environment/**` or the renderers (E7 is editing them). Everything was read from
`git show 6d4ac45:...` or from a `git archive 6d4ac45` export at `artifacts/brief-04-e6-review/src`. The only file written in the tree is this one.

Build and tests: the export was built and tested once with `-p:ArtifactsPath=$PWD/artifacts/brief-04-e6-review/build`,
`HalcyonLibraryRoot=artifacts/vendor/halcyon/captured-02` and `HalcyonSnapshotId=14ace1aa...a9`, `--filter TestCategory!=Integration`:
**1866/1866 passed** (IntegrationTests 1322, LiveMap.Tests 399, LiveMap.Relay.Tests 145), log `artifacts/brief-04-e6-review/test.log`.
After that one throwaway harness, `Source/UnitTests/Environment/ReviewE6Dump.cs`, which exists only in the export, was run alone. It dumps 11
frames, 126 surface samples and 35 water samples per frame, plus two timings, to `artifacts/brief-04-e6-review/review-e6.json`.
`artifacts/brief-04-e6-review/oracle.py` is an independent float64 write-out of the Firestorm chain, taken from the GLSL and C++ rather than the
map's C#. It compares the dumped bytes. The viewer was read at `e5a7184a` (HEAD of `../viewers/phoenix-firestorm`) and Halcyon at `b8677802`.
`DefaultEnvironments.cs` and `halcyon-day.llsd` are unchanged between `b8677802` and Halcyon HEAD `df93e6fd`.

Counts: **blocker 0, high 0, medium 1, low 6, nit 6.**

## Findings

### M1 (medium) Skies without `reflection_probe_ambiance`, or with it above 0, are drawn by the probe-0 path, and nothing detects them

- Where: `Source/Anaximander/Environment/EnvironmentSettings.cs`. The key is not parsed, and `EnvironmentFrame` (schema 1) does not carry
  it. `LightGrade.cs:62-86` and `DisplayTransform.cs:6-30` hard-wire the probe-0 path. ADR 0049 "Limits, stated".
- What it violates: the owner direction "every frame ... drawn by its own values ... EEP wins with no exceptions". The ADR states the limit,
  so it is honest but not met. Nothing in the logs tells an operator which regions are affected.
- Evidence (viewer, read):
  - Key **absent**. `mCanAutoAdjust = !settings.has(...)` (`llsettingssky.cpp` 1177-1185). With the default `RenderSkyAutoAdjustLegacy` 0
    (`settings.xml` 13282-13291), `classic_mode = canAutoAdjust && !should_auto_adjust` (`llsettingsvo.cpp` 810). The display step is
    unchanged: `getReflectionProbeAmbiance(false)` returns the stored 0, so the pass is still NO_POST and LEGACY_GAMMA. The surface is not:
    - `calcAtmosphericVarsLinear` skips `srgb_to_linear` and the luminance. The ambient is **coloured**, sRGB (`atmosphericsFuncs.glsl` 154-159).
    - `sunlit *= 1.35` (`softenLightF.glsl` 159-160).
    - `color = srgb_to_linear(amblit*0.9 + linear_to_srgb(min(pow(da,1.2), scol)) * sunlit * 0.7)` (226-233).
    - `final_scale = 1.1` (279-283).

    This is not a corner case. The viewer **erases** the key whenever it saves a sky it can auto-adjust (`llsettingssky.cpp` 1267-1269). So
    every sky built from a legacy Windlight preset and re-saved has no key, and in-world it is drawn brighter and with a coloured ambient,
    unlike the map's tile.
  - Key **above 0**: the HDR path.
    - The ACES tonemap is mixed by `RenderTonemapMix` (`llsettingsvo.cpp` 811-815).
    - Exposure and auto-exposure apply (`pipeline.cpp` 7937-7945, 7776-7887).
    - The haze takes `sky_hdr_scale = sqrt(gamma)*2` (`llsettingsvo.cpp` 831-834), so it is **twice** as strong at gamma 1.
    - The ambient comes from the probes.
- Suggested fix: parse the key (present / value) into the frame and bump `SchemaVersion`. Implement classic mode: it is deterministic and
  needs no screen measurement (the four formulas above). For a value above 0, apply at least `sky_hdr_scale` to the haze, and log one info
  line per region naming the unmodelled HDR path. Update ADR 0049's limit accordingly.
- Test: a frame with the key absent, against an oracle of the classic chain (coloured ambient, 1.35, 1.1). A frame with ambiance 0.5 shows
  doubled haze and logs one line. Re-saving a Halcyon default sky with the key removed changes the tile.

### L1 (low) A flip that fails half-way and then flips back leaves the ocean tile and some zoom tiles in the abandoned style

- Where: `Source/Anaximander/MapUpdateCoordinator.cs:71-80` with `Program.cs:213-220`.
- What it violates: ADR 0049, "a failed redraw is retried by the next update". ADR 0018/0049 also require that output follows the drawn
  value.
- Repro (by reading):
  1. `_drawnEnvironment = true`.
  2. Update U1 resolves false: auto, and membership changed so that no EEP endpoint remains.
  3. `environmentChanged(false)` writes the **classic** ocean tile.
  4. `RegenerateAncestors` then throws (IO error or cancellation) after some levels. `_drawnEnvironment` stays `true`.
  5. Update U2 resolves true again.
  6. `VoidOceanRedraw(true, true)` reports no flip, so the classic `(0,0,255)` ocean tile and the half-regenerated ancestors stay until
     another flip or a restart. Only ancestors of `_pending` coordinates are repaired.

  This needs auto, a membership change and a failure, so it is rare. The `_found` cache in `EnvironmentSchema` makes true sticky while an
  EEP endpoint is in use.
- Suggested fix: set `_drawnEnvironment = null` (unknown) before invoking `environmentChanged`, so any later value differs and redraws.
  Alternatively, keep a separate "void ocean dirty" flag that is cleared only after `RemoveDeadTiles`.
- Test: a coordinator with a fake switch and a writer that throws on the second zoom write: flip true→false, fail, flip back to true. Assert
  that the ocean tile and every ancestor are the void ocean.

### L2 (low) The flip wiring in the coordinator is untested

- Where: `Source/UnitTests/Rendering/VoidOceanZoomTests.cs` tests the pure `VoidOceanRedraw` and `SuperTileGenerator` directly. No test
  constructs `MapUpdateCoordinator` with `environment`/`environmentChanged`. The only constructor use is `UpdateFailureTests.cs:30`, without
  a switch.
- What it violates: the brief asks for evidence for the flip redraw. Unverified are:
  - the order (resolve, then render, then redraw);
  - that `_drawnEnvironment` advances only after success;
  - the retry after failure;
  - that `environmentChanged` is not called when nothing flips.
- Suggested test: a fake switch flipped between two `UpdateAsync` calls. Assert one `environmentChanged` call with the new value, ancestor
  colours, and the retry after an injected failure (see L1).

### L3 (low) "A default coast shows no seam" is not what the code does, and the test that seems to show it is circular

- Where: ADR 0049 "The void ocean" ("A default region's deep water tends to the same colour, so a default coast shows no seam in the water
  model"), `docs/rendering.md` (same sentence), `VoidOceanZoomTests.cs:24-31,62-67`. The fixture paints the region tiles with
  `EnvironmentLook.VoidOcean` itself, then asserts "the region's own deep water included, so there is no seam".
- Evidence (map output, default frame, flat lit bed, fogged, hazed). The void ocean is `(11, 36, 58)`.

  | depth | black bed | grey 128 bed | green (90,120,40) bed |
  |---|---|---|---|
  | 5 m | (10,29,47) | (106,98,93) | (75,93,53) |
  | 20 m | (11,35,56) | **(80,78,82)** | (55,74,59) |
  | 50 m | (11,36,58) | (45,53,67) | (31,52,58) |

  With `water_fog_density` 2 the transmittance at 20 m is 0.98^40 = 0.45. A typical Halcyon sea bed 10-20 m down therefore meets the void
  ocean at a clearly visible seam. This is faithful to the viewer, whose void water has nothing beneath it. But the claim and the test
  overstate it, and the brief's "Default coastlines then show no seam" is not met for any visible bed.
- Suggested fix: reword the ADR and docs as "matches only where the bed no longer shows (black, or deeper than about 50 m)". Replace the
  circular assertion with a real render of a deep default region next to empty space, asserting the measured edge difference. If the owner
  wants no seam, that is a design question (for example the bed fading to the void at region edges), not a wording change.

### L4 (low) Clamping each stage at 1 costs up to 18 levels under water in bright skies

- Where: `LightGrade.cs:223-227` (clamp and encode to 8 bits), then `WaterFog.Shade`, then `Haze`. ADR 0049 "Composition" says only that the
  results "can differ".
- Evidence (oracle): frame `hotsun` (sunlight (2.4,1.2,0.3), ambient (3,2,0.1), sun 8°; flat irradiance 1.19). A white bed under 5 m of
  water: map `(230,232,232)`, viewer `(248,248,248)`, **18 levels**. Dry: 4 levels. Ambient up to 3 is in range for legacy-converted skies,
  so irradiance above 1 is not limited to lamps.
- Suggested fix: inside one pixel, carry the linear (unclamped) value from E2 through E1 to E3 instead of 8-bit sRGB between stages. This is
  the same pixel, so it costs no memory: a `WaterFog.ShadeLinear` and a haze that takes linear input. Otherwise, state the measured
  magnitude in the ADR.
- Test: a hot frame with a submerged white bed, matched to the oracle within 1 level.

### L5 (low) The 4096 px cost of E6 was not measured; the haze pass now runs for every default region through GetPixel/SetPixel

- Where:
  - `Haze.cs:322-327` and `PixelEnvironment.cs:521-531`: per-pixel `GetPixel`/`SetPixel`. Before E6 this pass was skipped for the default
    frame.
  - `LightGrade.cs:137-142`: three `Math.Pow` for the ambient per lit pixel, plus three more in `Channel`.
- Evidence: harness timings, Debug build, shared loaded machine. Absolute values are inflated; the ratios matter.
  - `Haze.Apply` on a 4096² bitmap: **22.7 s**.
  - `LightGrade.Shade` with varying normals on 4096² pixels: **10.1 s**.

  ADR 0049 reports only 512 px times (1.2-3.4 s rising to 1.6-3.8 s). ADR 0043 had measured 4096 px.
- Suggested fix:
  - Apply the haze tables through `GetPixelSpan`/`Pixels`, or fold them into the final write.
  - `AmbientIrradiance` depends only on `|n·L|`, so a 256- or 1024-entry table removes the per-pixel `Pow`.
  - Record a Release 4096 px time.
- Test: a Release benchmark note in the ADR. Golden hashes must stay unchanged after the optimisation.

### L6 (low) The ADR index still presents superseded behaviour as current

- Where: `docs/adr/README.md` rows:
  - 0033 ("default calibration");
  - 0034 ("overhead haze, calibrated to the default frame");
  - 0043 ("default water keeps the palette; flat default ground unchanged").

  All are plain "Accepted". The index has a convention for partial changes ("Superseded in scope by 0026", "Accepted; extended by 0042").
- What it violates: AGENTS.md ("update the ADR index"), and a reader of the index is misled.
- Suggested fix: add "partly superseded by 0049" (and 0043/0048 where applicable) to those rows' status or summary.

### Nits

- **N1** Stale comments. `EnvironmentFrame.cs:24` still says `IsDefault` means "render exactly as without environments"; it now changes no
  pixel. `SurfaceRasterizer.cs:312-316` still describes the overlay composited over a frame's fog, which the renderer never passes with
  environments now. The test name `EnvironmentResolverTests.ExplicitDefaultContentIsCalibratedAsDefault` is stale.
- **N2** E3 uses the viewer's default glow (5, -0.4799). Halcyon's own default day stores glow (4, 0.002, -0.45) for every sky
  (`DefaultEnvironments.cs` `SkyOf`, line 328 at `b8677802`). The glow term is 0.712 against 0.786. Measured effect on the default frame:
  at most 1 level, and stated in the ADR. Carrying `glow` in the frame would make the default frame truly "its own values".
- **N3** A sky gamma above 1 amplifies the 8-bit intermediate quantization. Gamma 20 differs from the oracle by up to 5 levels (dark
  albedo); gamma 2 by at most 1. This goes away with the L4 fix.
- **N4** ADR 0049's "with probe ambiance 0 the probes return this amblit" holds for automatic probes and probe prims with ambiance 0 only.
  `llreflectionmapmanager.cpp` 1220 uses `max(minimum_ambiance, refmap->getAmbiance())`, so a reflection-probe prim with its own ambiance
  raises the ambient locally. SSAO (`adjustIrradiance`, `softenLightF.glsl` 109-117) is also not modelled. Worth one line in Limits.
- **N5** `Source/Anaximander/Anaximander.sample.ini:65-71` (legacy sample) still describes `OceanColor*`/`OceanOverlay` without the
  "only when environments are disabled" caveat that the TOML sample now carries.
- **N6** The brief's E6 milestone row still asks for "optional EEP-style configuration and an ADR 0031 upgrade path". Owner answer 6
  replaced that. ADR 0049 records the replacement; the brief's row and the void-ocean paragraph ("unless the operator configures it
  otherwise", "Default coastlines then show no seam") were not marked superseded. The brief is out of tree; this is for the owner.

## Checked and found sound

- **Path selection (probe 1), attempted refutation failed.**
  - `LLPipeline::tonemap` (`pipeline.cpp` 7907-7915): `no_post` and `legacy_gamma` are true when `getReflectionProbeAmbiance(RenderSkyAutoAdjustLegacy)`
    is 0. That setting defaults to 0, and `sAutoAdjustProbeAmbiance` is used only when it is set and the key is absent.
  - `renderFinalize` (8968-8992), with the default CAS 0.4: `tonemap(..., gamma_correct=false)` uses `gNoPostTonemapProgram` (NO_POST: clamp
    0..1 only, `postDeferredTonemap.glsl` 58-62). Then `gCASLegacyGammaProgram` does `linear_to_srgb` and `legacyGamma`
    (`CASF.glsl` 2552-2571). This is the same display step plus the sharpening the ADR drops.
  - With HDR off, `gammaCorrect` uses `gLegacyPostGammaCorrectProgram` (`postDeferredGammaCorrect.glsl`), again the same.
  - Exposure and auto-exposure are reached only through `toneMap`.
  - The `gamma` uniform is the raw sky gamma, not inverted (`llsettingsvo.cpp` 868). `legacyGamma` is `1-(1-c)^g` in all three shaders.
  - `RenderTonemapType` and `tonemap_mix` are uniforms unused under NO_POST.
- **Light (probe 2).**
  - Sunlight is scaled to a largest channel of at most 1 and clamped (`pipeline.cpp` 6426-6440). Neither body up gives black (6443-6449).
  - `bindDeferredShader` binds first and then sets `SUNLIGHT_COLOR`/`MOONLIGHT_COLOR` from those (9194-9408). `applySpecial` sets the raw
    colour only for `SG_SKY`.
  - The moon colour is the sunlight colour (`llsettingssky.cpp` 1686-1689). `moon_brightness` reaches only the glow factor (1320-1324).
  - `sunlit`/`amblit`/luminance/scales are as cited (`atmosphericsFuncs.glsl` 62-164). The legacy branch is
    `albedo*(amblit + min(da,scol)*sunlit)` (`softenLightF.glsl` 206-240).
  - Haze is `srgb_to_linear(2*additive)*sky_hdr_scale`, with `sky_hdr_scale` 1 for a sky with ambiance 0 and the key present
    (`llsettingsvo.cpp` 853-857), and the blend `ONE, SRC_ALPHA` (`pipeline.cpp` 9966).
  - The map clamps `2*additive` to 1 before linearising, which is equivalent after the final clamp: `densefog` and `extremeair` match the
    oracle exactly.
- **Numbers (independent oracle).**
  - Default, moonlit, pitch-black, dense fog, gamma 0.3 and 2, Halcyon night and sunrise: every surface, water and void-ocean byte is within
    **1 level** of the viewer chain.
  - The ADR's pins are reproduced: sun elevation 73.33°, flat irradiance (0.8187, 0.6569, 0.4837), white (233,212,185) lit and
    (229,209,183) hazed, black (7,10,21), void ocean (11,36,58).
- **Halcyon.** All four default skies come from `SkyOf` with `reflection_probe_ambiance` 0 and gamma 1 (`halcyon-day.llsd` agrees). There is
  no grid-level default: `ExtEnvironmentModule.cs:65` "Nothing to read", and `EnvironmentState.DefaultDay`.
- **Untrusted input.** The LLSD parser refuses non-finite reals (`LlsdNotation.cs:221-224`), and values are range-clamped. `DisplayTransform`,
  `LightGrade` and `WaterFog` guard NaN. The extreme frame stays finite (white).
- **`Enabled = false`.**
  - `GoldenPlain`/`GoldenOverlay` and the disabled plant `grove-default` are unchanged.
  - `OceanFill(false)` is the old colour.
  - Classic zoom output is byte-identical to the null-value generator (test).
  - `GenerateOceanTile(false)` is the configured colour.
  - The ignored-keys line is tested (`EnvironmentWaterTests`), and the TOML sample and both configuration docs agree.
- **Output rules.**
  - The ocean tile is written through `WriteOceanTile` and zoom tiles through `WriteTile`/`WriteRawTile`, the existing atomic replacement.
  - Everything runs inside `_serial` under the process lease.
  - `RemoveDeadTiles` is unchanged.
  - No operator file is deleted by the flip.
  - Auto true is sticky per endpoint (`EnvironmentSchema._found`), so a transient probe failure cannot make the zoom tree flap.
- **ADR 0049.** It is reciprocally linked from the `Superseded by` headers of 0033, 0034, 0035, 0036 and 0043. Its limits and "Not verified"
  sections are honest, apart from L3's seam sentence and M1's frequency. No other in-tree doc or code still says "calibrated to the default"
  or "flat ground keeps its colour", apart from the index (L6) and N1.
