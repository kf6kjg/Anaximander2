# 0087. Underwater sunlight

- Status: Accepted (all parts implemented, with the review's fixes); partly superseded by 0094
- Date: 2026-12-20
- Recorded: 2026-12-20
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the bend in the bake (owner decisions of 2026-12-20). New
  `Source/Anaximander/Environment/Underwater.cs` (Snell's law, the unpolarized Fresnel transmittance, the beam factor, the wet-region test, the
  key's `Version`); `Environment/LightGrade.cs` (`SkyLight.SunUnderWater`, `SkyLight.Irradiance(..., submerged)`, `SurfacePoint.Submerged`, the
  PBR entries); `Environment/PbrShade.cs` (`ShadeLinear(..., submerged)`); `Environment/ShadowSources.cs` (`IDrapeShadows.Sun` takes the water
  height); `Tiles3D/Structures/ShadowTracer.cs` (`SunBlockedBent`, `SunVisibility` and `DrapeSunBlocked` with a water height, the drape's sun);
  `Tiles3D/Structures/StructureLighting.cs` (the structure texels); `Tiles3D/Plants/PlantShadows.cs` (`PlantOccluder.SunBlocksBent`, the plants
  on the drape's shadow) and `PlantLighting.cs` (the grid's samples); `Renderers/OBBRenderer/OBBRenderer.cs` (`GradeTerrain`);
  `Tiles3D/Structures/RegionStructureBaker.cs` (the conditional key term, the wet region's water height). Tests:
  `Source/UnitTests/Environment/UnderwaterTests.cs`, `Source/UnitTests/Rendering/UnderwaterShadowTests.cs`, every existing golden unchanged.
  Verified on unit fixtures, the browser fixtures and a development-grid render (Evidence); no page change for the bend.
  The legs through the water: `Environment/Underwater.cs` (`Extinction` by rule B, `SunLeg`, `SkyLeg`,
  `SkyTransmittance`, `SkyPath`; `Version` 2); `Environment/LightGrade.cs` (`SurfacePoint.Depth` in place of the bend's flag, `SkyLight.WaterExtinction`,
  the legs on the legacy, HDR and classic paths); `Environment/PbrShade.cs` (`ShadeLinear(..., depth)`, the legs on the PBR sun and sky terms);
  `Renderers/OBBRenderer/OBBRenderer.cs` (the bed's depth); `Tiles3D/Structures/StructureLighting.cs` (the texel's depth); the plants' tint
  `_WATER` (ADR 0082, amended): `Tiles3D/Plants/PlantLook.cs` (`PlantLookLight.WaterTint`), `PlantLighting.cs`, `PlantContent.cs`, and the page's
  `eng/map-demo/view3d-plants.js` and `view3d-field.js`. Tests: `Source/UnitTests/Environment/UnderwaterLegsTests.cs` (golden vectors written out
  independently), `UnderwaterTests` and `UnderwaterShadowTests` (adapted and extended), `view3d-plants.test.js`, `view3d-field.test.js`
  Depth softening: new `Source/Anaximander/Environment/SunSpread.cs` (`SunSpread`, the waves' spread of the sun's
  under-water directions; `WaveSlopes`, the code-made map's slope statistics); `Environment/ShadowSources.cs` (`IDrapeShadows.Sun` takes the spread
  per pixel; `IBentSunShadow`, a traced shadow that lets another caster block each of its rays); `Tiles3D/Structures/ShadowTracer.cs` (`SunBlockedBent`,
  `DrapeSunBlocked` and `SunVisibility` take a ray's under-water direction; the drape's `Occlusion` and the structure texels' visibility are the share of
  the spread's rays); `Tiles3D/Structures/StructureLighting.cs` and `Tiles3D/Plants/PlantLighting.cs` (a frame's spread, the plants' 8 rays taking its 8);
  `Tiles3D/Plants/PlantShadows.cs` (the plants block each ray, `PlantOccluder.SunBlocksBent` with a direction);
  `Renderers/OBBRenderer/OBBRenderer.cs` (the drape's spreads per frame); `Tiles3D/Structures/RegionStructureBaker.cs` (a log line per region with its
  lit phases' times, the measurement); `Underwater.Version` 3. Tests: `Source/UnitTests/Rendering/UnderwaterSpreadTests.cs`
  Bed caustics: the bake's `Environment/Underwater.cs` (`SunShare`; `Version` 4), `Tiles3D/DrapeWater.cs` (`Sun`),
  `Renderers/OBBRenderer/OBBRenderer.cs` (`GradeTerrain` grades the submerged bed once more without the sun's direct term),
  `FileIO/RegionTilesetOutput.cs` (`EncodeProperty`: blue), `Tiles3D/Glb.cs` (the schema's `sun` property, channel 2; ADR 0068 amended); the
  page's `eng/map-demo/view3d-water.js` (`causticLayer`, `causticRead`, `causticFocus`, `causticGain`, `causticFade`, `causticFactor`, the constants
  `CAUSTIC_DISC`, `CAUSTIC_FOCUS`, `CAUSTIC_LAYER`, `CAUSTIC_LEVELS`), `view3d-water-glsl.js` (`CAUSTICS`: `u_normal` a texture array,
  `w_causticGain`, the gain at bed hits, mode 6, B's alpha marks), `view3d-water-pass.js` (`normalPixels`, `causticTexture`, `CAUSTIC_TIERS`,
  `causticTier`, `setCaustics`, `caustics`, the `caustic` mode), `view3d-engine.js` (`readWaterMarks`) and `view3d-page.js` (`?caustics=`,
  `anax3d.setCaustics`, `anax3d.caustics`; ADR 0076 amended). Tests: `Tiles3DWaterTests` (the sun share and the blue channel),
  `view3d-water.test.js` (a brute-force photon count, written first and independently of the gain, against `causticGain`; the layer, the fade,
  the level of detail, the shader's text), `view3d-water-pass.test.js` (the switch), `eng/test-demo-browser.mjs --only-3d` (the caustic
  diagnostic against the JS reference)
  Caustics as photon-traced line networks (the owner's decision as amended): new `eng/map-demo/view3d-caustics.js` (the per-layer photon
  patterns `causticPatterns`, their reading `causticGain`, the procedural tier, the constants `CAUSTIC_SLICES`, `CAUSTIC_SPREAD`, `CAUSTIC_WASH`,
  `PROCEDURAL`, the tiers `CAUSTIC_TIERS`, `CAUSTIC_CODES`, `ladderCaustics`); `view3d-water.js` (the linear model removed; `causticFade` and
  `causticFactor` kept); `view3d-water-glsl.js` (`CAUSTICS` carries the tier, `w_causticLayer`, `w_procedural`, the brackets' blend uniforms);
  `view3d-water-pass.js` (the 13-layer array, `setCausticArray`, `setCausticLadder`, `causticDrawnTier`); `view3d-page.js` (the patterns traced
  after the map loads, the ladder's tier passed on, the address that follows the camera); `destination.js` and `view3d-logic.js` (the view's
  pose in the address: `z`, `heading`, `pitch`; `hasPose`, `toHashView`); `eng/demo.py` (serves the module); `eng/measure-3d.mjs` (waits for the
  patterns, reports the tier). Tests: `view3d-water.test.js` (the photon count's conservation, the line statistics per tier against the count,
  the large-area mean per tier, the mip test, the patterns' structure, the shader's text per tier), `view3d-water-pass.test.js` (the switch and
  the ladder), `view3d-logic.test.js` (the address round trip), `eng/test-demo-browser.mjs --only-3d` (each pinned tier against the JS reference,
  the close view's pattern, the shared link's view)
  2D lighting under water (which supersedes an earlier owner decision; review fixes): `Environment/Underwater.cs` (`MinDepth`, `DepthBelow`,
  `IsSubmerged`: the one depth threshold; `Version` 5); new `Environment/WaterEntryShadow.cs` (`IWaterEntryShadow`, `WaterEntryShadow`: the 2D height-field
  shadow asked where a submerged receiver's bent ray enters the water); `Renderers/OBBRenderer/OBBRenderer.cs` (`DrawObjectsAsync`: the region's wet test,
  the water height given to the drape's tracer only for a wet region, the entry shadows and their coverage mask; `GradeTerrain`: the submerged depth for 2D too,
  `SpreadsOf`, `TileSpreadRays`); `Renderers/SurfaceRasterizer.cs` (`GradeAndFog`: a submerged prim fragment's depth and entry shadow);
  `Tiles3D/Structures/ShadowTracer.cs` (`DrapeSun.Occlusion` takes the shared threshold);
  `Tiles3D/Structures/RegionStructureBaker.cs` (`WriteUnderwaterKey`: the version and the code-made map's fingerprint); `Environment/SunSpread.cs`
  (`WaveSlopes.CodeMadeFingerprint`). Tests: `Source/UnitTests/Rendering/Underwater2DTests.cs`; the goldens of every wet 2D scene re-recorded (Evidence)
  Caustics on structures and plants: bake: `Environment/Underwater.cs` (`Version` 6), `Environment/LightGrade.cs`
  (`ShadePbrTexelLinear`, the PBR texel's linear colour), `Tiles3D/Structures/StructureLighting.cs` (`Bind(..., packSun)`: a submerged texel's sun share in
  the colour's top byte), `StructureAtlas.cs` (`AtlasPage.Sun`, `SampleSun`), `StructureMesh.cs` (`SunAt`), `StructureBake.cs` (`TextureParent`
  composes the share), `RegionStructureBaker.cs`, `Tiles3D/Glb.cs` (`EncodeSun`, `DecodeSun`, the `structure` class and `sun` property texture, written
  only for a page with a submerged texel; read back by `ReadStructureChecked`); page: new `eng/map-demo/view3d-structure-caustics.js`
  (`STRUCTURE_CAUSTIC_GLSL`, `patchStructureShader`, `createStructureCaustics`), `view3d-water-glsl.js` (`LOOK_GLSL`, `CAUSTIC_GAIN_GLSL`, `DISPLAY_GLSL`
  extracted, the water's shader text unchanged), `view3d-water-pass.js` (`u_structureOffset`, `onCaustics`), `view3d-field.js` (`TOP_FRAGMENT` applies the
  gain), `view3d-plants.js` (`anaxSunShareOf`), `view3d-page.js`, `eng/demo.py` (serves the module). Tests: `Source/UnitTests/Rendering/UnderwaterStructureSunTests.cs`
  (the texel's packing, the page and file round trip, a dry file without the extension, the parents' share, the version), `view3d-structure-caustics.test.js`,
  `view3d-field.test.js`, `eng/test-demo-browser.mjs --only-3d` (sun-lit and shaded plates and walls)
- Extends: [0063](0063-textured-lit-structures-and-traced-shadows.md) (the tracer: "water never blocks light" now also means it bends it; the
  structures' and the drape's texel light) and [0082](0082-linden-plants-lit-by-per-instance-light-grids.md) (the plants' grids: their sun
  visibility is traced along the bent ray)
- Supersedes: None
- Extended by: [0095](0095-the-3d-page-keeps-drawing-while-it-loads.md): the patterns are traced in a worker
- Superseded by: in part, [0094](0094-smaller-textures-in-the-3d-tiles.md): the bed's sun share in the water property picture's blue channel and its one fetch at a bed hit (the shares
  now have a picture of their own, read through a mask, and the water shaders bind one sampler more), and a sun page as large as a whole square
- Extended by: [0098](0098-one-sea-at-a-regions-edge.md): the ocean shows caustics on the ground and the shelf beside a region at its level

## Context

The owner's request (2026-12-18) is sunlight reaching what lies under water, in 3D only: the bend of the sun's
light at the surface and the shadows it casts, the softening of those shadows with depth, the colour lost with depth and the caustics. The detail bar
puts **in** the bend, the softening and the colour loss, and **out** dispersion; the principle is that reality, within the region's environment
settings, wins over the viewer's gaps.

What the code did before this record (read, 2026-12-20):

- A submerged drape texel was lit by the air sun at its own terrain sample and the bed's shadow traced straight from the bed (ADR 0063: "water never
  blocks light"); a structure texel under water likewise, with one binary ray; a plant's grid sample likewise. The water fog (E1) acts on the view
  path only. Nothing dimmed, tinted or bent the sunlight on its way down, in our bake or in the viewer (Firestorm `f73fec741f`:
  `softenLightF.glsl` declares `waterPlane` and never uses it for the sun; no shader names a caustic).
- The page's water (ADR 0068, 0076) has its own waves: a code-made normal map scaled by each look's derived `lean`. The region's own EEP normal map
  reaches only the 2D bake, so a caustic on the page can only come from the page's waves.
- The water primitive's property PNG (ADR 0068, 0078) is RGBA at the drape's size with blue 0 and alpha 255: a free lossless channel for the bed's
  sun share.
- No decision about 2D caustics was found in any ADR or note: 2D draws none today.

## Decision

The sun's light reaches a submerged point along one path: through the surface (bent and partly reflected), down through the water (dimmed and
tinted), past whatever casts on it. What does not change with the view or with time goes into the bake, where light already lives;
only the waves' instantaneous focusing is the page's.

| Part | Where | Status |
| --- | --- | --- |
| The bend: the sun's direction under water, bent shadows, slope lighting, the surface's transmittance, the beam's spread | Bake | **the bend (this record's first implementation)** |
| The colour lost with depth (the sun's and the sky's legs, Beer-Lambert per channel from the region's fog) | Bake | **the legs (implemented)** |
| Depth softening (the time average of the waves' bending: a fractional visibility) | Bake | **softening (implemented)** |
| Caustics on the bed (a gain with mean 1 on the baked sun share) | Page; the bed's sun share in the property PNG's blue channel | **bed caustics (implemented)** |
| Caustics on structures' tops and sun-facing sides | Bake (the structure texel's sun share, a property texture) and page | **structure caustics (implemented)** |

### The bend

For a submerged receiver (one whose point lies below its **own region's** water height) with the air direction to the sun `l` (zenith angle `θi`):

- **Direction.** `l_r` by Snell's law at the flat surface: `sin θr = sin θi / n`, the same azimuth, `n` = 1.333. From air there is no total internal
  reflection. The index is `WaterView.Ior`, the page's `IOR` in `view3d-water.js` (a unit test reads the page's constant so the two cannot drift).
- **Beam.** The beam enters with the unpolarized Fresnel transmittance `T_F(θi)` (one minus `WaterView.Fresnel`, the reflectance the page's surface
  and panes already use) and widens, so its irradiance across the beam is `S T_F cos θi / cos θr`. A horizontal bed therefore receives
  `S T_F cos θi`, the flux crossing the surface (the energy identity, tested at every angle). The factor `T_F cos θi / cos θr` (0 to 1) is
  `SunInWater.Beam`.
- **Light.** The substitution is made where each light path's own direct term was, and nowhere else:
  - the legacy and HDR paths: `da = clamp(n . l, 0, 1)` becomes `min(max(n . l_r, 0) Beam, 1)` inside `min(da, lit)`;
  - the classic path: the same `da` inside its `min(da^1.2, lit)` and its sRGB mixing;
  - PBR (faces, texels and terrain): `n . l` and the half vector use `l_r` (the view as before); the sun's term takes `Beam` (in classic mode on
    `n . l` inside `min(n.l^1.2, scol)`, where the viewer's `da` is).
  The sky's own terms (the ambient and the PBR image-based light) are unchanged, and local lights and projectors are not bent: both are the legs' business or
  outside the detail bar. No colour is lost with depth in the bend.
- **Shadows.** The shadow ray is **bent**: from the receiver along `l_r` up to the plane of the water's top, then on along `l` through the air.
  Both legs meet the structure solid and the terrain exactly as a straight ray does (a structure receiver's leading run of its own solid is
  skipped on the first leg only); water never blocks, it bends and dims. A face counts as turned toward the light by `n . l_r`, not `n . l`: a
  face tilted away from the air sun can face the refracted one.
- **Where.** The drape's bed texels (`ShadowTracer`'s `DrapeSun` is given the region's water height; the water surface's own glint share, asked
  at the water height, is traced straight as before), the structure texels (`StructureLighting` with the wet region's water height: classic,
  PBR and plants-as-casters alike), the drape's plant shadows (`PlantShadows`) and the plants' grid samples (`PlantLighting.Sampler`, the grid's
  alpha is the bent visibility; its colour under water is the legs'). A ray bends once, at its receiver's own water top: a ray that leaves a region
  through a pane into a neighbour with other water is not bent again. A receiver within one voxel under the surface whose lifted ray start is
  above it is traced straight (the receiver's offset along its normal), while its light is the submerged one: a sub-voxel inconsistency, recorded.

### The legs through the water

A submerged receiver `d = h - z` metres under its own region's water top `h` (the drape's bed: the water height less the ground; a structure texel:
the water height less its point's height) takes, besides the bend, the light lost on the way down:

- **Extinction** (rule B), per channel from the receiver's frame's own water fog (each 4 m cell's frame, as every light term):
  `σ = kd ln(1/0.98)`, the viewer's grey extinction; `c` the fog colour in linear light (`srgb_to_linear`), each channel floored at 1/255;
  `K_c = σ (1 + ln(c_max / c_c))` (`Underwater.Extinction`, `SkyLight.WaterExtinction`). The grid's own water, (0.03, 0.18, 0.28) at density 2:
  `K` = (0.153, 0.075, 0.040) per metre; Map Lab Fog's murky water, (0.15, 0.35, 0.1) at 40: (2.13, 0.81, 2.67). The grid's red, 0.03, is
  0.0023 in linear light, under the floor (0.0039), so its `K` is the floor's 0.153; an earlier table's 0.174 was worked without the floor that its
  own rule states. The rule as written is followed (see the Evidence).
- **The sun's leg:** `T_c(L_s) = exp(-K_c L_s)` along the bent path `L_s = d / cos θr` (`Underwater.SunLeg`).
- **The sky's leg**: `0.934 T_c(1.193 d)` (`Underwater.SkyLeg`): 0.934 is a uniform sky's share that crosses the flat surface
  (the unpolarized Fresnel transmittance weighted by `cos θ` over the hemisphere, 0.93359) and 1.193 its mean path per metre of depth (the mean of
  `1 / cos θr` over the light reaching a horizontal bed, 1.19303; the earlier "1.19" is this to two places, 0.003 short of the integral, so the code
  carries three). Both are integrated in a unit test, independently of the code. It is the thin-water limit: at an optical depth of 0.5 the best
  single factor is 1.188, a difference below the detail bar.
- **Where the factors go** (on the colours, never inside `min()`):
  - legacy and HDR paths: `albedo (amblit ⊙ sky leg + sunlit ⊙ sun leg · min(da_w, lit))`, the ambient grey before and now tinted;
  - classic path: `amblit ⊙ sky leg` and `sunlit ⊙ sun leg`, both in their sRGB-like scale inside `srgb_to_linear(amblit 0.9 + linear_to_srgb(...)
    sunlit 1.35 0.7)`;
  - PBR (faces, texels and terrain): the sun term on `sunlit ⊙ sun leg`; the image-based diffuse and specular (the sky's terms) times the sky leg;
    in classic mode the ambient's colour times the sky leg before its `srgb_to_linear` and the sunlit colour times the sun leg inside its mixing.
  - Unchanged: the emissive, the local lights and projectors (outside the detail bar, as in the bend), and every dry receiver (the dry branch is the code
    it was, so its bytes are).
- **A light body not above the horizon** sends no direct light under water (the bend kept the straight air term there): the beam factor runs to 0 at
  a grazing sun, so this is its limit. Such a frame casts no shadows and is lit by its sky alone in every case the grid has.
- **Plants**: grid A is unchanged in meaning; a plant whose model box's middle lies under the water gets a per-instance tint,
  `_WATER`, only on the nodes that have such a plant (ADR 0082, amended): the look's mean colour on a side face lit at the middle's depth by this
  same submerged light, over the same colour above the water, at the instance's mean visibility, displayed. The page multiplies the sun-and-sky
  mix by it (`mix(ambient, full, A) · water + local`). One tint per plant is an approximation (the sun's share and the sky's lose differently, and a
  tall plant's top less than its foot), recorded in ADR 0082.
- **Key:** `Underwater.Version` is 2, so the wet regions re-bake; dry keys, `RegionPlants.Version` and every other version are unchanged. 2D is
  unchanged then (the 2D amendment supersedes it): the 2D grade was never given a depth.

### Depth softening

Under water a shadow's edge is soft: each point sees the sun through a surface that the waves tilt, so the sun's light arrives along the bent
directions of all the slopes the waves have, and what the bed keeps is the average over them. The page's water is static, so its
time average is its spatial average, which the bake takes as a fixed set of rays. A submerged receiver's visibility is therefore the **share of `N`
bent rays that reach the sun** (`N` = 8, `SunSpread.Rays`), where ray `i` goes along its own under-water direction up to the plane of the flat water
top and then on along the air direction, exactly as the one bent ray of the bend (a ray bends once, at its receiver's own water top). A receiver above the
water, a dry region and a frame with no lean are the one ray of before: 0 or 1.

- **The distribution**: the waves as the surface shows them, the page's three layers of the code-made normal map combined as
  `wavef = (w1 + 0.4 w2 + 0.6 w3) / 2` and leaned by the receiver's frame's own lean (the normal scale's ratios `(x, y) / (2 z)`,
  `WaterLook.Exact`), at their full slope (the slope the sky's reflection reads; not the refraction's half or the glint's cut). The three layers are
  independent samples of one map, so the combined slope is a zero-mean Gaussian with the map's own covariance times the layers' weights squared
  (`0.5² + 0.2² + 0.3² = 0.38`), the lean on each axis, over the mean height of the normal squared. The map's variance and covariance are read from
  `WaterNormalTexture.Rgb()` (the code-made map, decoded as the page decodes it: `byte / 255 * 2 - 1`; `WaveSlopes.CodeMade`), so no region texture,
  no fog or normal-map field and no artist value enters, and nothing new ships. At the default normal scale (2, 2, 2: lean 1) the surface's slope is 0.065 per
  axis (an earlier estimate was 0.046, which is 0.065 over the square root of two: apparently the combined slope's two axes taken as one); each frame
  (each 4 m cell's own, as every light term) has its own.
- **The strata** (deterministic, no random source): radii at the midpoint quantiles of the Gaussian's radial distribution, one per antipodal pair of
  rays (so the mean slope is exactly zero), at angles `π frac(0.1 + k φ⁻¹)` so every direction across a shadow's edge is covered, then whitened so the
  set's second moments equal the distribution's exactly (a Cholesky factor, then the slope covariance's). For a slope `s` the surface normal is tilted
  to `(s, 1)` normalised and the sun's air direction refracted at it (`WaterView.Refract`); a tilted surface that lets no ray through (a sun nearly
  grazing) falls back to the flat refracted direction. The beam factor and the legs' dimming of the bend and the legs stay the flat surface's (they are means).
- **Where:** the drape's bed (`ISunShadow.Occlusion`, the spread asked per pixel for the pixel's own frame; the water surface's own glint share,
  asked at the water height, is still the one straight ray), the structure texels (a face along which a ray turns from the light counts that ray as
  blocked), and the plants' grid samples, whose 8 rays take the 8 of the spread (ray `j` the spread's `j`, so a sample with a different count wraps).
  The plants cast on every ray, on the drape's bed and the structure texels too (`IBentSunShadow`).
- **Cost:** `N` rays instead of one for a submerged receiver only; the dry branches are the code they were. A frame's spread is built once per bake.
  The stop line (a wet-region bake over 125 % of the legs version's → `N` 4; still over → hard refracted edges, recorded) is measured in the Evidence;
  `SunSpread.For(..., rays: 0)` is the hard refracted edge.
- **Key:** `Underwater.Version` is 3: the wet regions re-bake; dry keys and every other version are unchanged. 2D was unchanged then (the 2D amendment supersedes it).

### Bed caustics

(The photon-traced caustics retired this section's gain, the linear model, and its caustic layer: the next section. The sun share `f`, the geometry, the fade,
where the gain applies, the texture array, the switch's report and the key stand.)

The bake has given the bed its time-averaged sun (the bend, the legs and the softening). What the static waves add on top is a pattern with mean 1: the waves focus
the sun's light here and spread it there. That gain is the page's, from the page's own waves; the bake tells the page how much of a bed texel's light
the sun gave, so a gain can scale only that.

- **The sun share `f`** (the property PNG's blue channel, ADR 0068 amended): for a submerged drape texel, `f = 1 - Y(without) / Y(with)`, `Y` the
  Rec. 709 luminance in linear light of the texel's graded light with and without the sun's direct term (the same `SurfacePoint` with its shadow 1:
  every light path's direct term is `min(da, 1 - shadow)`, so the sky, the emissive and local lights stay), clamped to 0..1 and stored as
  `round(255 f)` (`Underwater.SunShare`); 0 on land, at night and in full shadow, so a shadow carries no caustic. A derived render value: no field,
  texture or asset ships with it. Parents compose it by area as they compose the other channels.
- **The geometry.** The sun's refracted ray to a bed point `p`, `d` metres under its water's top, crossed the flat surface at
  `x_s = p + l_r d / l_r.z` (`l_r` the refracted direction to the sun) and ran `L_s = d / cos θr` in the water. A wave slope `s` at `x_s` (the slope
  field the surface shows, `s = -(lean ⊙ wavef.xy) / wavef.z`, the leaned layers at full slope, an owner decision) moves where the ray lands by `d G s`, with `G`
  the derivative of the refracted ray's horizontal run per metre of depth with respect to the slope. Linearising Snell's law `t = η i + (η c - w) n`
  (`η = 1 / n`, `i = -l`, `c = cos θi`, `w = cos θr`) about the flat normal for a tilted normal `(-s, 1)`, the oblique sun gives
  `G = g0 I + g1 l_xy l_xyᵀ` with `g0 = (cos θr - η cos θi) / cos θr` and `g1 = η (η - η² cos θi / cos θr) / cos² θr` (`l_xy` the air direction's
  horizontal part); a vertical sun gives `G = (1 - 1/n) I`. The landing map's Jacobian is `J = I + d G S`, `S` the slope's derivative across the
  surface, and the light's focusing is `1 / |det J|`.
- **Stop line (b) was hit; the linear model is drawn.** The full `1 / |det J|` failed the photon count (the Evidence): the page's finest layer at full
  slope focuses within about a metre, so at 2, 5 and 10 m a ray bundle has folded over (a developed caustic network: the photon map's contrast is 0.5
  to 1.1 at 2 cm bins) and no local reading predicts it; past 2 m its mean over a period ran from 1.3 to 13 and its correlation with the count was at
  most 0.08 (at 2 m, 1.0 to 6.6 and at most 0.68). The pre-agreed fallback is the linear (divergence) model, clamped at 0: `k = max(0, 1 - d tr(G S))` (`causticGain`). To keep its clamp rare
  and its mean 1, each layer's derivative is read at a level of detail no finer than the greatest of the pixel's footprint on the bed (`foot`, the
  fragment's own, grown along the view path), the refracted sun disc's blur `L_s tan 0.2°` (`CAUSTIC_DISC`) and a **focus limit**: the least level at
  which the layer's root mean square focusing over the depth, `d gMax w_i leanMax |T_i| rms(L) / z`, is `CAUSTIC_FOCUS` 0.3 (`causticFocus`; `w_i`
  the layer's weight, `T_i` its texture coordinate per metre with the warp, `rms(L)` the layer's level `L` root mean square, `z` the map's mean `z`).
  The gain is the waves' focusing as far as a local reading can tell it, blurred where it cannot.
- **The caustic layer** (`causticLayer`): derived on the page from the code-made normal map when it loads (the bytes the canvas reads, as
  `normalVariance` reads them; never shipped): per texel the central differences of the decoded normal's x and y along the texture's u and v, four
  channels about 128 (`128 + 127 v / scale`), in a mip chain whose every level is box-filtered from the full-precision values and rounded once, so no
  level gathers a rounding bias (cascaded byte mips moved the coarse levels' mean by about a byte, which moved `k`'s period mean by up to 0.3); the
  levels are uploaded as computed, since a GPU's own mip filter may round with a bias.
- **The fade.** Only the sunlight that reaches the bed unscattered is focused: `k' = 1 + (k - 1) 0.98^(kd L_s)` (`causticFade`, the viewer's falloff
  with the bed's own look's `kd`). In Map Lab Fog's murky water the caustic is gone within a metre or two.
- **Where.** At a bed hit of the bent view ray on a surface and on a pane (the drape read at the hit; the edge fade's share `bedShare` scales it), the
  bed's light is multiplied in linear light by `1 + (k' - 1) f` (`causticFactor`), on the light through the water (`through`). One fetch of the
  property texture at the bed point gives the depth and `f`; the bed point's own look gives the sun, the lean and `kd`. Structures, the ocean
  (bottomless) and a ray that leaves the water show none.
- **No sampler is added.** The normal map and the caustic layer are the two layers of one texture array; with `CAUSTICS` defined `u_normal` is that
  array (the waves read layer 0) in every shader of the pass, the oceans' too since they share the uniform. Without it every shader is the one before
  the bed caustics with the 2D map.
- **The switch**: on by default; `?caustics=off` or `anax3d.setCaustics(false)` draws the water as before the bed caustics. The gain sits behind one
  function in the JS (`causticGain`: bed point, depth, sun, lean, footprint in; `k` out) and one in the GLSL (`w_causticGain`), the fade and the sun
  share outside both, and the switch takes a tier's name (`CAUSTIC_TIERS`: `off`, `gain`; the `CAUSTICS` define carries the tier), so a cheaper
  tier can be added beside this one. `anax3d.caustics` reports `on`, `tier`, `requested`, `layer` and the share of drawn region water with a bed hit
  (`bedShare`, from B's alpha, 253 at a bed hit and 254 elsewhere, which nothing else reads). The diagnostic `anax3d.setWater('caustic')`: red `k' / 4`,
  green `f`, blue the fade.
- **Key:** `Underwater.Version` is 4: the wet regions re-bake (their property PNGs gain blue, so their glbs and names change); dry keys and every
  other version are unchanged. 2D was unchanged then (the 2D amendment supersedes it).

### Bed caustics as photon-traced line networks (the owner's decision as amended)

The owner compared the bed caustics with photographs of sunlit shallows (2026-12-20): reality draws thin bright lines in a connected network over a
darker floor; the linear model drew a soft grain. The review showed that the bed caustics' stop line had judged the model too kindly: it was read only at
8 cm bins and at the flat surface's preimage; at 25 cm bins the linear model correlates 0.76, 0.68 and 0.49 with the photon count at 2, 5 and
10 m, and at the bins a pixel covers its pattern is not the network's. Pointwise correlation is not the bar either (no tileable image can
reproduce three incommensurate layers under a warp point for point). The owner's decision, as amended, sets the bar on **the look**: against the photon count through
all three layers at 1, 2, 5 and 10 m under both suns, the intensity statistics (the share of light in the brightest 10 % of the area, the skew,
the standard deviation and the cell size by autocorrelation length) each within 25 %, the mean 1 within 0.02. **The linear model is retired**
(`causticLayer`, `causticFocus`, the old `causticGain` and the constants `CAUSTIC_DISC`, `CAUSTIC_FOCUS`, `CAUSTIC_LAYER`, `CAUSTIC_LEVELS` are
gone); the photon counter stays as the tests' reference.

- **Per-layer photon patterns** (`view3d-caustics.js`). Each of the page's three wave layers is periodic on its own, so its caustic is. When the
  normal map loads, the page traces the sun of the camera's region's look through each layer alone (exact Snell at the layer's leaned normal with
  its weight, the other layers flat at the map's mean `z`), from a regular grid of 2 x 2 photons a texel over one period, down to a flat bed at
  five depth slices `0.2, 0.5, 1.2, 3, 7` times the layer's focal depth `F_i = z / (g leanMax w_i |s_i| / √2 rms(∂n))` (`g` the geometric mean of
  `G`'s eigenvalues; 30.7, 4.3 and 12.9 m under the high sun, 12.5, 1.75 and 5.25 m at 30 degrees), indexed by where the flat surface's ray to the
  bed point crossed the surface, splats them bilinearly with wrap (the mean is exactly 1), blurs each slice by the refracted sun disc's footprint
  (a Gaussian of half its radius, 0.25 degrees in the air) and box-filters it into a mip chain. Neighbouring slices share a texel (16 bits each:
  red and green the shallower slice, blue and alpha the deeper; 1.0 coded exactly), so a layer is one read; the 3 x 4 brackets are array layers 1
  to 12 of the texture the shader already binds (`u_normal`; layer 0 is the map). Nothing is shipped: the images are derived on the page from the
  code-made map's bytes, in the background after the map loads (about 0.7 s in Node, yielding after each slice). One look is traced; the shader
  scales a bed point's depth by its own look's refraction and lean against the traced one's (`de = d gMax leanMax / (gMax leanMax)_traced`).
- **At a bed hit** each layer is read where the sun's ray crossed the surface, through the same warp the surface uses, at the bracket about `de /
  F_i`; the two slices are blended linearly with their contrast kept (the blend's deviation from 1 scaled by `sqrt(target / blended)` from the
  slices' variances and covariance), and a depth shallower than the first slice scales its deviation down to 0 at the surface. Two corrections,
  both measured against the full photon count: a finer layer deflects the light a coarser one focuses, so a coarser layer is read no finer than 3
  times the finer layers' slope spread over the depth (`CAUSTIC_SPREAD`); past a coarser layer's focus several sheets of the surface reach one
  bed point, each with its own fine network, which washes a finer layer's contrast by `1 / sqrt(1 + 0.2 Σ (de / F_coarser)²)` (`CAUSTIC_WASH`).
  The layers' gains multiply (a renormalised product: each has mean 1 and the large-area mean of the product stays within 1 ± 0.01). The mip
  level is the footprint's (with a bias of -1 at 2.5 cm and finer, -0.5 from 5 cm: the trilinear read is wider than a pixel's box), so a line stays
  while it spans a pixel or two and then averages to 1; this replaces a taper.
- **Tiers**: the caustics follow the mirror ladder (`view3d-reflect.js` `TIERS`): `best` and `full` draw every layer (`layers`, three
  reads), `reduced` the finest layer alone (`fine`, one read; a look-alike with the network's scale and less contrast), `off` procedural lines
  (`procedural`, no read: one octave of three-cosine ridges per layer in its own coordinates, `exp(-((cos a + cos b + cos(a + b) + 1) / 0.15)²)`
  with integer wave vectors so it tiles with its layer, contrast 2.2 rising to its layer's focal depth, washed and faded by the same footprint
  and spreads; the octaves' deviations are summed, since their product drifted 1 to 2 % from 1 where the layers' harmonics meet). The ridges are
  point-sampled, not filtered: a ridge narrower than a pixel lands on either side of the pixel's centre with float rounding, so the GPU and the
  JS reference agree at about nine pixels in ten, and far views can shimmer. A band-limited ridge (widened by the footprint) was tried and
  rejected: it lowered the standard deviation by 30 to 43 %, grew the cell size by 70 to 140 % and drew the mean at depth down to 0.947. The ladder
  starts at `off`, so a slow page shows the procedural lines until it climbs (this amends an earlier owner decision, "the same cost at every tier").
  `?caustics=layers|fine|procedural` and `anax3d.setCaustics(<tier>)` pin a tier, `auto` (or `true`, `on`) follows the ladder again, `off` draws
  none (the shader without `CAUSTICS`, the 2D map, as before the bed caustics). The `CAUSTICS` define carries the tier (1 `layers`, 2 `fine`, 3
  `procedural`); `anax3d.caustics` reports the tier drawn, the switch, the ladder's tier followed, whether the patterns are in place, their trace's
  time and the traced look. No sampler is added (stop line (c)).

### Dry regions are untouched

Every new branch is entered only for a **wet** region: the environment is enabled and the lowest of its 256 x 256 terrain samples lies under the
water height (`Underwater.IsWet`; the drape's bilinear heights never fall below that sample). A dry region is given no water height (negative
infinity) and writes no new key term, so its keys, files and bytes are what they were and it is reused. A wet region writes `Underwater.Version`
(1 for the bend, 2 for the legs, 3 for the softening, 4 for the bed caustics, 5 for the 2D lighting, 6 since the structure caustics, with a fingerprint of the code-made normal map beside it) into its drape key (and with it the structures' and plants' record: one region record covers the drape, structures and plants), so a change that
changes submerged light re-bakes the wet regions once per raise and nothing else; `BakeVersion`, `LightingVersion`, `GeometryVersion`,
`PbrLightingVersion`, `RegionPlants.Version`, the look schema and the PNG cache `png-v1` are unchanged. The classic drape (environments disabled)
needs a frame and is unchanged.

### 2D lighting under water (supersedes an earlier owner decision)

An earlier owner decision left 2D with the straight, undimmed sun: a wet region's 2D tile and its 3D bed straight down then disagreed about the water's light, and the water
seam's baselines had to be re-taken. The owner's decision (2026-12-20) supersedes it: **2D takes the lighting shifts** (the bend's brightness, the colour
lost on the sun's and the sky's legs, the depth softening) from the same code as the 3D bake, and **no caustics** (static 0.5 m texels would show grain; a later
call). The 2D and 3D beds agree again from straight above.

- **One light model.** `GradeTerrain` gives a submerged terrain pixel `SurfacePoint.Depth` (the water's top less its ground) in the 2D tile as in the drape,
  and `SurfaceRasterizer.GradeAndFog` gives a submerged prim fragment its depth, so the substituted light (the bend and the beam, the legs, the PBR terms) is
  `LightGrade`'s, the one the drape and the structure texels use; there is no second implementation of any of it. A texel's depth is the water's height less the
  ground at the drape's sample (a prim fragment: less its own height). The 2D water layer is drawn over the bed as before.
- **The 2D shadow.** The tile's height field is clamped up to the water, so it holds what stands above the surface and nothing below it. A submerged receiver `d`
  metres down is reached by the sun along the bent ray: under water along `l_r` to the plane of the top, crossing it `d l_r.xy / l_r.z` metres toward the sun,
  then through the air. `WaterEntryShadow` asks the height field the air leg's question (the water's height, as the surface itself is asked) at the pixel where
  the ray enters, for each of the `SunSpread`'s eight rays (the receiver's frame's own spread, `TileSpreadRays` = 8; the share is the softening, the same
  distribution as the 3D bake); where the spread is null (no lean) it is the one flat refracted ray. An entry pixel under land or a prim above the water blocks the
  ray (it enters inside the solid; the receiver's own pixel never does: its terrain sample is under the water whatever its centre's height). Everything not
  submerged asks the height field as before. The pre-agreed fallback for the stop line (a wet tile over 125 % of its parent's time: hard refracted edges in
  2D only) is `TileSpreadRays` 0; it was not needed (Evidence).
- **Limits, recorded.** (1) The part of the ray under water is not walked: the 2D field clamps terrain and prims below the water, so in 2D neither the bed's own
  relief nor a submerged prim shades what lies under it (the 3D tracer does both); a bed in a steep pit is therefore lit where 3D shadows it. (2) A ray that enters
  across a parcel border asks its own frame's direction, so a wet region with several shadow directions holds one plane per direction over the whole tile (at
  most four; ADR 0035's one plane stays for dry regions). (3) The entry is quantised to the tile's pixel (0.5 m at 512; the drape's at 0.25 m).
- **Who is affected, and the key.** Only a wet region's 2D tile changes: a dry region (the lowest terrain sample not under the water) is lit and shadowed by
  exactly the code it had, and flat land at the water's height is dry (the review fix below). The 2D tile has **no reuse key of its own** (it is rendered when its
  region is, and the `raw/png-v1` caches hold its output), so the versioned PNG cache boundary is untouched; what the wet-region term of the 3D record's key
  (`Underwater.Version` 5, now with the code-made map's fingerprint) re-bakes is the 3D tile. Raw caches written by an earlier build keep a wet region's old 2D
  tile until that region is next rendered.
- **Review fix (flat land at exactly the water's height).** The submerged branch was entered per texel (`ground < WaterHeight`; `DrapeSun.Occlusion`
  `receiver < waterHeight`), and a flat region at the water's height has bilinear heights that fall a few 1e-15 below it (about 1.9 % of a 1024 grid's texels at
  20 m), so a region that `IsWet` calls dry (it compares the exact integer samples) was speckled with submerged light without a key change. One threshold,
  `Underwater.MinDepth` (1e-6 m), `DepthBelow` and `IsSubmerged`, is used by the 2D tile, the drape and the tracer, and the water height is given to the drape's
  tracer and to the 2D tile's pixels only for a wet region. In a wet region the same texels (land flush with the water) are lit as dry too: the 3D tile of the
  two development-grid regions that have such texels changed by a few hundred texels each (Evidence).
- **Review fix (the code-made map in the key).** The softening reads the code-made normal map's statistics (`WaveSlopes.CodeMade`); a change to the map
  would have changed every wet region's shadows without a key change. `WaveSlopes.CodeMadeFingerprint`, a SHA-256 of the map's bytes, is part of the wet term
  (`RegionStructureBaker.WriteUnderwaterKey`), so a change to the map re-bakes the wet regions.

### Caustics on structures and plants

The bed's caustic is a gain `1 + (k' - 1) f` on the bed's own sun share. The structure caustics give a structure texel and a plant sample the same gain on
its own sun share, on its tops and on its sun-facing sides alike (a vertical wall's lit face sees the sun through the surface as a bed does; no
`n . l_r` weight is added, because `f` already carries the facing: a side turned from the sun has `f` 0).

- **The share is baked, per texel.** A submerged structure texel's `f` is `1 - Y(without the sun) / Y(with the sun)` in linear Rec.709, the share of
  its own luminance the sun adds (the bed's `Underwater.SunShare`, quantized to a byte), computed in `StructureLighting` from the two light terms the
  bake already evaluates, for the legacy and PBR paths alike; an emissive texel, an above-water texel and a dry content have none. The bake passes it
  in bits 24 to 31 of the colour the atlas takes (`StructureAtlas.Bake`), and `AtlasPage.Sun` holds it per texel (null where no texel is submerged).
  A parent re-colours its pages from its children's, and composes the share the same way (`StructureMesh.SunAt`, bilinear like the colour): the
  share is per texel, not per object, so no object is separated out of a baked tile. `Glb` writes a page's share as a grey PNG beside its picture
  and names it by an `EXT_structural_metadata` property texture (class `structure`, property `sun`, channel 0) on the page's primitive, **only
  for a content that has a page with a submerged texel**: a dry content's file carries no extension and is byte-identical. The sampler is linear and
  unmipmapped, as the extension allows; the page mips it as it loads. The derived share is a render value, not artist data (the 2D and the
  property PNGs ship the same kind). `Underwater.Version` 6: the wet regions re-bake once, dry keys unchanged.
- **Plants take it from their light split.** A plant's tint node (`_WATER`, 0082 amended) already has `ambient` (the sky's light only) and `full`
  (the sun's and sky's) per sample; its sun share is `1 - Y(sky) / Y(full)` computed in the plants' shader patch, with nothing baked and nothing
  shipped. It is the share of the vertex's light luminance, a coarser measure than a texel's (the grid is 4 x 4 x 4; recorded below).
- **The page applies it per fragment, reading the water's own tables.** `view3d-structure-caustics.js` patches (with `onBeforeCompile`, as
  `view3d-plants.js` patches the plants' light) only the materials that carry a sun page or a submerged plant's tint, and only while a tier is
  drawn (the `CAUSTICS` define follows `water.onCaustics`); with the tier off the shader is exactly what it was, and a dry content is never patched.
  The fragment finds its region's water height and look from the same tables the water pass reads (`u_regionTex`, `u_cellTex`, `u_waterTex`,
  `u_lookTex`), takes the sun's refracted ray from the look (`w_water` rows 1 to 3), and reads the gain **where that ray meets the surface**:
  `x_s = p + l_r (h - p_z) / l_{r,z}`, depth `h - p_z`, by `w_causticGain`, the water shader's own function (moved to `view3d-water-glsl.js`
  as `CAUSTIC_GAIN_GLSL`, with `LOOK_GLSL` and `DISPLAY_GLSL`, and included by both: one model; the water's shader text is byte-identical to
  the photon-traced caustics', checked). The fade is `0.98^(kd L_s)` as the bed's, the gain `1 + (k' - 1) f`, applied in linear light through the fragment's look's
  display step (`w_displayed`). The footprint is the fragment's own `max(|dFdx|, |dFdy|)` of its world position, so the patterns' mip level follows the
  pixel as the bed's does. The tier is the water pass's (`layers`, `fine`, `procedural`, off), following the ladder and the pins.
- **Which route tops take: the same chunk in the field's own top pass; the water shader is not touched.** The structure fields (0076) draw the
  tops the bent ray hits with an override material of their own, so the structure materials' patch never runs for them. Two routes were open: (A)
  run the shared chunk in the field's top fragment shader, at the texel; (B) write the texel's gain into a spare channel of the field (RG) and
  apply it in the water shader where the bent ray hits a top. B evaluates the same chunk in the field (the gain needs the sun page and the water
  tables there either way) and then also changes the water shader's composite, which is at the 16 samplers WebGL2 guarantees and is compiled in
  four kinds. A applies the gain to the top's colour where the field computes it: no change to the water shader (stop line b cannot be reached),
  no channel, one model in every place. Recorded cost of A: the field's texels are nearest-sampled (at least 1/32 m), so a top's caustic is drawn at the
  texel's footprint rather than the bent ray's per pixel: softer than the bed's. Sides, which the water takes from the opaque pass's pixel
  (`sideSeen`, 0076 amended), carry the gain from the patched structure materials. With refraction off or seen through a pane, every
  structure pixel is the opaque pass's, patched as the sides are.
- **Limits.** A plant's share is from vertex light, not traced per texel; a structure's page texel is nearest to the field's texel (a top seen through
  the field is coarser than the opaque pass's); the gain is evaluated at the fragment's own surface point, not where the bent view ray leaves the
  water (the bed's hit is where the view ray lands, a structure's is where it is); the patterns are the camera's region's look (the photon-traced caustics' limit
  applies to the structures of a neighbour region of another look).
- **Stop lines:** (a) a material's gain costing over 10 % of the frame, or the materials running out of samplers, would leave tops through the
  field alone and sides on their baked light; (b) the field's passes costing over 10 %, or any sampler added to the water shader, would leave
  bed caustics only. See the Evidence for what was reached.

### The owner's decisions of 2026-12-20 that shape the later parts

- **Extinction:** per-channel extinction from the region's own fog, rule B: `sigma = kd ln(1/0.98)`, `K_c = sigma (1 + ln(c_max / c_c))` with the fog
  colour in linear light floored at 1/255. **Sky light:** the sky's light under water is dimmed too (0.934 transmittance, 1.19 times the depth).
  **Static water:** the page's water is not animated. **Caustics always on:** with `?caustics=off` and `anax3d.setCaustics(false)`. **Wave slope:** the
  waves bend the sun at the slope the surface shows them (the leaned layers at full slope; the softening uses it, the bed caustics will). **Structure caustics:** caustics on structures' tops and sun-facing
  sides. **Plant tint:** a per-instance `_WATER` tint on submerged plants, only on nodes that have them. **Review:** one fresh review after the bed caustics.
  **2D unchanged** is superseded by **2D lighting** (2D takes the bend, the legs and the softening; no 2D caustics), built with the 2D amendment.
  **Photon-traced caustics** (amended after the owner's comparison with photographs): the caustics are drawn as line networks from per-layer photon patterns, judged
  on their intensity statistics against the full photon count rather than point for point; the tiers follow the mirror ladder; the linear model
  is retired. Built with the photon-traced caustics.
  Each part amended this record when it landed.

## Consequences

- A submerged bed, structure texel and plant sample now see the sun where reality puts it: shadows through the surface are shorter and shifted
  toward the object (a post's shadow tip at `d tan θr` under water and the air leg beyond; a deck at the surface shifts its shadow's edge by
  `d (tan θi - tan θr)`, 0.79 m at the grid's midday sun 10 m down), and a horizontal bed gets the flux that crosses the surface (2 % less at
  midday, 6 % less at 30 degrees up). The flat water colour shipped for generic clients (ADR 0078's mean of the fogged drape) moves where the bed does.
- Wet regions re-bake once; dry regions and parents holding only dry children are byte-identical and reused. The cost is one Snell evaluation per
  bent ray and a second walk of the same voxel grid, only for submerged receivers.
- The sub-voxel inconsistency at the surface, the single bend per ray at the receiver's own water top and the unbent local lights are recorded
  limits; they are below the detail bar.
- With the bend alone a deep bed was lit as at the surface, only at the bent angle and with the surface's loss. With the legs the sun's and the sky's light
  are dimmed per channel by the region's own water: in the grid's water a bed 10 m down keeps (0.21, 0.46, 0.66) of the sun's light along its leg
  and (0.15, 0.38, 0.58) of the sky's, and red is gone by 40 m; in Map Lab Fog's murky water a bed 1 m down keeps (0.11, 0.44, 0.06) of the sun's,
  and almost nothing by 5 m. With the softening a shadow's edge under water is soft by the waves' spread (a penumbra that grows with the depth: about 0.09 m wide in standard deviation at 10 m,
  0.36 m at 40 m, under the grid's midday sun). With the bed caustics the page draws the waves' caustics on the lit bed (a gain about 1, never on a shadow, fading
  with the sunlight's unscattered share), and with the structure caustics on a submerged structure's or plant's sun-lit tops and sides as well. At first they were the linear model's, blurred to what a local reading can tell (the
  stop line's fallback): a soft pattern where reality's network at 2 to 10 m is sharper and folded. With the photon-traced caustics they are thin bright lines in a
  connected network over a darker floor, with the photon count's statistics at the `best` and `full` tiers, the finest layer's network at
  `reduced` and procedural lines at `off`; a pixel wider than a line sees its mean, 1. The patterns are traced on the page after the normal map
  loads (one look: the camera's region's), so the first frames after a load draw no caustics until they are in place. The 3D page's address
  now follows the camera, so a reload or a shared link opens the same view.
- The flat water colour shipped for generic clients (ADR 0078's mean of the fogged drape) darkens with the bed since the legs. Between the legs and the 2D lighting the 3D bed straight
  down differed from 2D's, which kept the straight, undimmed sun; with the 2D lighting the two take the same light and agree again (Evidence: the water seam).
- **Alternatives rejected:** a hand-tuned "underwater sun" direction (physics decides it); tracing the straight ray and shifting the shadow after
  the fact (a face's lighting, a shadow's tip and a cast onto a wall would disagree); one record for all of it (the decisions are one design).

## Evidence

The bend (2026-12-20, working tree on `1ee84db`):

- Unit vectors (`UnderwaterTests`, `UnderwaterShadowTests`; the oracles are written from the formulas, not from the code): Snell's directions at 0,
  16.66, 30, 60, 80 degrees (unit, `sin θi = n sin θr`, the same azimuth) and at a grazing sun (the critical angle, no flux); `T_F` against the
  transmitted-power closed form to 1e-12 over 0 to 89.9 degrees and against the earlier 0.980, 0.979, 0.940, 0.652; `S T_F cos θi` on a horizontal
  bed at every angle; the page's `IOR` read from `view3d-water.js`; the legacy, HDR, classic and PBR light paths against hand-written
  substitutions; shadow tips of a wall through the surface over a flat bed at 5 and 10 m under 30 and 60 degrees zenith against the analytic answer
  (`depth` and `above` known, within one drape pixel); a deck at the surface shading the bed with its edge shifted by `d (tan θi - tan θr)`; a box
  wholly under water casting the straight shadow of `l_r`; a plant's crown shading the bed along the bent ray; dry receivers, and a water height of
  negative infinity, equal to the straight tracer on 400 random rays.
- Development grid (read-only database, 14 region tiles; two are dry, 1010,1030 and 1040,1010), a render of `1ee84db` against a render of this tree,
  byte for byte, folders `artifacts/baselines/1ee84db` and the candidate's:
  - 2D: 187 env tiles in the default parallel render, 182 identical; the 5 that differ are the objects layer of region 1001,1000 and its ancestors,
    the drift an unmodified rerun of `1ee84db` shows too (7 of 187 differ between two renders of it; the 6671d5c record has the same drift). The
    drift is the grid, not the renderer: a few of that region's prims move under script control, so each render reads them where they are at
    the moment (owner, 2026-12-20). A pair rendered with `--Startup.MaxParallelism=1` happened to match in all 187 of 187. Classic: 52 of 58 identical, the 6 that differ the same
    1001,1000 family, exactly the tiles an unmodified classic rerun differs in as well.
  - 3D, environment on: the two dry regions' files and every ancestor holding only dry children (2-1010-1030, 2-1040-1010, 3-1008-1028, 3-1040-1008,
    4-1008-1024, 4-1040-1008, 5-1008-1024, 5-1040-1008, 6-992-1024, 7-960-1024, 8-896-1024) are identical; the look file, the ocean files and the water
    normal are identical; every wet region's tile and its ancestors changed (content-named files replaced, `tileset.json` renamed accordingly).
    Classic 3D: identical except the 1001,1000 drift.
  - Bake time: the full-resolution phase took 50.2 s against 48.4 s (about 1.04) in the parallel render and 129.9 s against 128.6 s (about 1.01)
    serial; the 3D composition phase 4.26 s against 4.29 s parallel. The sun's second leg and the water test add one more terrain walk to the
    submerged texels only; no per-region timing is logged, so a wet region's own ratio is not measured apart.
  - Unit and fixture checks: `mise run build` and `build-release` 0 warnings, `mise run test` 0 failures (LiveMap.Tests 401, LiveMap.Relay.Tests 157,
    IntegrationTests 1,914 of which 26 are the two new fixtures), `mise run test:demo:browser -- --only-3d` green (435 s, no retries).
  - Shots (software WebGL, 1600x900): the pit (1010,1000: a 40 m water depth, an oblique view) and the pond (1021,1001) before and after, with
    difference images; the bed's shadow edges move and the lit share on the bed follows the refracted sun, a change of a few percent of the
    pixels, as the bend alone (no colour loss) should give.
  - Not verified: a wet region's bake time apart from the rest; the processed store's reuse of a dry region's record under the new key rule (the
    development config has no processed store, so no record was reused or re-baked); the page's own water over the new bake beyond the 3D check.

The legs (2026-12-20, working tree on `7326760`):

- Golden vectors, written out independently of the code from the rule as first written (a short script: rule B, `exp(-K d / cos θr)` and
  `0.934 exp(-K 1.193 d)`) for both development-grid waters at 1, 5, 10 and 40 m under the grid's midday sun (73.3 degrees up), pasted into
  `UnderwaterLegsTests` and met to 1e-9 relative: the grid's water `K` (0.1531, 0.0748, 0.0404), sun leg at 10 m (0.209, 0.465, 0.661), sky leg
  (0.150, 0.383, 0.577), at 40 m (0.0019, 0.047, 0.191) and (0.0006, 0.026, 0.136); Map Lab Fog's `K` (2.129, 0.808, 2.671), sun leg at 1 m (0.113,
  0.437, 0.065), at 5 m (1.8e-5, 0.016, 1.1e-6). The graded colours, written by hand from the viewer's chain with the golden legs on its colours,
  agree with the code within one level after the display step on every case (legacy and HDR: 384 each over four albedos, four normals, three
  shadow shares and the four depths of both waters; classic: as many; PBR and classic PBR: the sun and sky terms to 1e-9 in linear light and the
  displayed colour within one level). No vector disagreed by more than 1/255: the stop line was not reached.
- The sky's constants, integrated in the test from the Fresnel power ratio (not the code's reflectance): the diffuse transmittance 0.933594 (the
  earlier 0.934 within 0.0005) and the mean path 1.193033 per metre (the earlier 1.19 is 0.0030 short of it, outside the 0.002 asked, so
  the code carries 1.193, 0.00003 from the integral).
- Rule B's floor: the grid's water's red channel, 0.03, is 0.0023 in linear light, under the 1/255 floor the rule states, so its `K` is 0.153, not
  the 0.174 of the earlier table (worked without the floor). The rule's text is followed; the grey fallback was not needed.
- Development grid, a render of `7326760` against a render of this tree, byte for byte, folders `artifacts/baselines/7326760` and the candidate's:
  - 2D: 182 of 187 env tiles identical; the 5 that differ are region 1001,1000's family, whose scripted prims move between any two renders (an
    unmodified rerun of `7326760` differs from its baseline in exactly those 5). Classic: 52 of 58 identical, the 6 that differ the same family.
  - 3D, environment on (134 files each side): the two dry regions' files and every ancestor holding only dry children (the same eleven as the bend's)
    are identical; the look file, the ocean files and the water normal are identical; every wet region's tile and its wet ancestors changed. All
    nine region plant contents carry `_WATER`, on 7 of their 27 (one of 30) instanced nodes each, the nodes holding a submerged plant; the 19
    parent plant contents carry none and are identical. Two renders of this tree are identical to each other, 187 of 187 and 134 of 134. Classic
    3D: identical except the 1001,1000 family.
  - Bake time: the full-resolution phase took 49.3 s and 53.2 s in two renders of this tree against 52.3 s for a rerun of `7326760` (50.2 s in
    its baseline), a ratio of about 1.00: the legs are a few exponentials per submerged sample. No per-region timing is logged, so a wet
    region's own ratio is not measured apart.
  - Unit and fixture checks: `mise run build` (a full rebuild) and `build-release` 0 warnings, `mise run test` 0 failures (LiveMap.Tests 401,
    LiveMap.Relay.Tests 157, IntegrationTests 1,927); the page's tests, `node --test` over `eng/map-demo` and `eng`, 265 of 265;
    `mise run test:demo:browser -- --only-3d` green (432 s, no retries).
  - Shots (software WebGL, 1600x900, not committed): the pit (1010,1000, an oblique view down a 40 m
    floor) and the kelp shore (1021,1001) before and after, with difference images. In the pit the warm floors turn blue-green and darken
    (617,592 of 983,040 view pixels change by more than 6 levels; the mean view colour goes from (94, 102, 106) to (76, 92, 102)); on the shore
    the submerged bed loses its pink cast to blue (140,497 pixels). A view into Map Lab Fog (1021,1000) changed 82 pixels: the page's own
    region fog hides the bed at any useful distance, so it is not kept.
  - Not verified: a wet region's bake time apart from the rest; the processed store's reuse of a dry record under the new version (the
    development config has no processed store); one tint per plant against a per-vertex reference; the submerged plants' look on the page
    beyond the page tests and the shots.

Depth softening (2026-12-20, working tree on `07ddc5c`):

- Strata (`UnderwaterSpreadTests`, 22 tests; the oracles are the target covariance and the geometry, not the code's tables): the eight, four and
  sixteen slopes have mean zero and a sample covariance equal to the distribution's (map covariance times 0.38 times lean squared over the mean
  `z` squared) to 1e-9, at lean 1 and at an unequal lean; the default sigma is 0.065 per axis (the earlier 0.046 is that over the square root of
  two, the note under "Depth softening"); an odd count adds the flat slope; no lean, a sun below the horizon, or `rays: 0` gives no spread; each
  ray obeys Snell's law about its own normal at four zeniths.
- Penumbra under a straight deck edge at the surface over a flat bed (the drape tracer, the edge's visibility traced across the bed, its spread
  taken as the standard deviation of the visibility step, against the first-order spread `d (sin a / cos^2 a) sigma_s` of the refraction
  through a tilted surface): at 16.7 degrees zenith, 10 and 40 m: measured 0.0872 and 0.3547 m against analytic 0.0874 and 0.3561 m
  (2 m is covered too, within the tolerance); at 45 degrees, 2 m: 0.0283 against 0.0295 m (the assertion allows 6 percent and 3 mm). At 30 degrees zenith the traced penumbra width is 0.130, 0.770 and 3.170 m at 2, 10 and 40 m, growing with depth. Visibility is monotone
  non-increasing across the edge at every depth, and each step is the predicted share of rays; fully lit and fully shadowed receivers stay 1 and
  0 (no ray is added or lost); a receiver above the water, or a tile with no spread, gets the binary result; the drape asks for a spread only
  below the water. A drape, structure texels and plant grids baked at `MaxParallelism` 1 and 8 are identical, byte for byte; plant grids differ
  between `spreadRays` 8 and 0, so the plants take the spread.
- Development grid, a render of `07ddc5c` against a render of this tree (eight rays), byte for byte, folders `artifacts/baselines/07ddc5c` and
  `artifacts/baselines/candidate`:
  - 2D: 182 of 187 env tiles identical; the 5 that differ are region 1001,1000's family (the scripted prims, the drift the bend recorded; excluded
    by rule, not investigated). Classic: 54 of 58, the 4 that differ the same family.
  - 3D, environment on (134 files each side): the two dry regions' files and the eleven ancestors holding only dry children are identical; the
    look file, the ocean files and the water normal are identical. Of the twelve wet regions, 1000,1000 (Test Region A, which has no shadows)
    is identical and 1001,1000 is in the excluded family; the other ten changed: 1010,1000 in its drape only; 1021,1000 in its plants only; the
    rest in drape and plants, with the structure content of 1020,1000, 1020,1010 and 1021,1001 as well. Wet ancestors changed accordingly. Classic 3D: identical except the 1001,1000 family. A render at
    `MaxParallelism` 1 against one at the default parallelism: 3D identical except the 1001,1000 family.
  - Bake time, the per-region line `3D bake of region ...` (kept in the tree), a build of `07ddc5c` carrying the same line against this tree,
    serial (`MaxParallelism` 1), the machine otherwise idle. The twelve wet regions' bake time summed: 114,480 ms at `07ddc5c`, 133,742 ms at
    eight rays, a ratio of 1.168 (texel phase 1.040, plant light 0.982, drape phase 1.492); at four rays 1.069 (drape 1.214). With the default
    parallelism 88,469 ms and 95,888 ms, 1.084. The ratio of each wet region's total, eight rays serial: 1000,1000 1.03; 1001,1000 1.04;
    1010,1000 2.84; 1010,1010 1.07; 1010,1020 1.14; 1020,1000 1.12; 1020,1001 1.08; 1020,1010 1.14; 1021,1000 1.08; 1021,1001 1.08; 1022,1001
    1.10; 1030,1010 1.15; the two dry regions 1.00 and 0.98. The pit (1010,1000) is a 40 m deep, 69 percent wet region with only the drape
    to bake: 4,843 ms became 13,778 ms (2.84; 1.79 at four rays, 1.80 in the parallel render under contention). The stop line is read
    over the wet regions' bake time as a whole (1.168 against 1.25), so eight rays stay; the pit alone would exceed it even at four. The
    rest of a region's bake (texel work, plant light) is unchanged to within the run-to-run noise (a few percent). One constant, `SunSpread.Rays`,
    sets the count (0 is the hard refracted edge).
  - Unit and fixture checks: `dotnet build` of the solution (no incremental), `mise run build` and `mise run build-release` 0 warnings, `mise
    run test` 0 failures (LiveMap.Tests 401, LiveMap.Relay.Tests 157, IntegrationTests 1,949 of which the 22 are new); `mise run test:demo:browser -- --only-3d` green (437 s, no retries).
  - Shots (software WebGL, 1600x900, not committed): the pond (1021,1001), straight down and oblique, with the
    plank's shadow on the bed, and the pit, before and after, with difference images. The shadow edge on the bed is soft where it was
    hard (changed pixels over 6 levels: pond straight down 27,676, oblique 58,004, close 2,327; pit 92, pit close 50); the pit's 36 to 40 m
    of water fogs the view, and a penumbra of 0.09 m at 10 m is about one drape texel, so the change shows most on the deeper and wider shadows.
  - Not verified: the processed store's reuse of a dry record under the new version (the development config has no processed store); one tint
    per plant against a per-vertex reference; a per-region bake time with the whole grid under load (the parallel numbers are noisy); the pit's
    own bake time against the stop line, which exceeds it (2.84).

Bed caustics (2026-12-20, working tree on `f5c3385`):

- The sun share (`Tiles3DWaterTests`): `SunShare` against `1 - Y(without) / Y(with)` written from Rec. 709 (0 for no light, a clamp at 0 and 1);
  a drape over a submerged bed with a sun and with the sun shadowed keeps `f` in the property PNG's blue (a lit texel near its expected share,
  a shadowed one 0) and the schema's `sun` property names channel 2.
- The photon count (written before the gain, `view3d-water.test.js`): rays from the sun through the page's own waves (region 1010,1000's phases,
  lean 1, the code-made normal map rebuilt in the test) refracted at the true surface normal, landed on a flat bed and counted in 8 cm bins over a
  2 m patch, against `causticGain` at each bin's centre. The full `1 / |det J|` model failed it: past 2 m its mean over the patch was 1.29 to 13
  and its correlation with the count at most 0.08; at 2 m, mean 1.0 to 6.6, correlation at most 0.68 (the photon map at 2 cm bins has a contrast
  of 0.51, 0.92 and 1.07 at 2, 5 and 10 m: a folded network). Stop line (b) was hit and the clamped linear model with the focus limit is drawn:

  | sun (degrees up) | depth (m) | mean of `k` | correlation with the count |
  | --- | --- | --- | --- |
  | 73.3 | 2 | 0.9992 | 0.673 |
  | 73.3 | 5 | 1.0021 | 0.476 |
  | 73.3 | 10 | 1.0018 | 0.353 |
  | 30 | 2 | 1.0009 | 0.355 |
  | 30 | 5 | 1.0030 | 0.290 |
  | 30 | 10 | 1.0137 | 0.333 |

  At 0.25 m (high sun) the correlation is 0.852. The means meet 1 ± 0.02; the correlation stays under 0.9 at every depth, which the fallback
  accepts: the count's network is finer than a local linear reading can place. Without the focus limit the clamped linear model's mean at 10 m
  was 1.30 (high sun) and 2.32 (30 degrees). A flat normal map gives `k` 1 and a count of 1 per bin (within the count's noise).
- The page's tests: the caustic layer against central differences at texel centres and its level means unbiased; the focus limit; the shader
  text (the same samplers with and without `CAUSTICS`, one property fetch, the mode 6 diagnostic before mode 4.5's, the alpha marks, no caustic
  term in the ocean or the flat ocean); the switch (`off`, `gain`, unknown names refused).
- `mise run test:demo:browser -- --only-3d` green, no retries. With a one-normal map caustics on and off draw the same bytes (0 differ). With a
  rippled 64 x 64 normal map the diagnostic `caustic` against `causticGain` in the JS at the same bed points: lit bed n 13,736, worst 1.40 levels
  of 255 (`k'` 0.737 to 1.280; 2,815 points with `|k' - 1|` over 0.1, 5,719 whose drawn colour moved by more than 2 levels against caustics
  off), shadowed bed (`f` 0) n 13,534, worst 1.07, the drawn colour changed by 0 levels; straight
  down n 192, worst 0.76.
- Cost (`eng/measure-3d.mjs`, SwiftShader 1600x900, two passes, haze on, the frame median of the last pass, the candidate render; caustics on
  against `?caustics=off`): reflections `off`: pit 753 against 794 ms, pond 1,183 against 1,305; reflections `best`: pit 791 against 766 ms
  (+3 %), pond 1,337 against 1,484. Every difference is inside the run-to-run noise of software WebGL (about 10 %; the `off` runs had the busier
  machine); stop line (a), 15 % of the frame, was not reached, and the 10 % budget was not seen to be exceeded. No hardware GPU was measured.
- Development grid, a render of `f5c3385` against a render of this tree, byte for byte, folders `artifacts/baselines/f5c3385` and
  `artifacts/baselines/candidate`:
  - 2D: 182 of 187 env tiles identical; the 5 that differ are region 1001,1000's family (the known drift, excluded). Classic: 54 of 58, the 4
    that differ the same family.
  - 3D, environment on (134 files each side): the two dry regions and the eleven dry-only ancestors identical; the look file, the ocean files
    and the water normal identical; every structure and plant content identical. Each of the 12 wet regions and 32 wet ancestors has exactly
    one changed file, its terrain-and-water glb, and in it only the property image's blue channel (red, green and alpha identical texel for
    texel; the glTF JSON identical apart from the schema's `sun`); the 1001,1000 family's drape differs too (the drift). Classic 3D: identical
    except the 1001,1000 family. The highest `f` is about 210 to 220 of 255 in most wet regions, 65 in 1020,1000, 93 in 1020,1001, and 2 in
    1021,1000 (Map Lab Fog) and 1030,1010, whose water lets almost no direct sun through. Full-resolution phase 52.6 s, 3D 4.2 s
    (`f` is one more light evaluation per submerged texel).
  - Unit and fixture checks: `mise run build` and `mise run build-release` 0 warnings; `mise run test` 0 failures (LiveMap.Tests 401,
    LiveMap.Relay.Tests 157, IntegrationTests 1,951); `mise run test:integration` 61 of 61; the page's tests, `node --test` over `eng/map-demo`
    and `eng`, 271 of 271.
  - Shots (software WebGL, 1600x900, not committed), caustics on and off with difference images; pixels in
    the view changed by more than 6 levels: the pit's 3 to 4 m platform (1010,1000) 357,429 of 983,040, a fine cellular pattern a few pixels
    across over the lit platform, as many pixels lighter as darker, where the off shot is smooth; the pond (1021,1001) 16,781, on the sunlit bed
    only, none under the trees' shadows; Map Lab Fog (1021,1000) 80, as its `f` of at most 2 of 255 predicts.
  - Not verified: a hardware GPU's cost; the processed store's reuse of a dry record (the development config has none); the gain's look beyond
    the shots (the pattern at 40 m reads as a grain, not as a network: the linear model blurred to what a local reading can tell).

Review of the bend, the legs, the softening and the bed caustics (a fresh-context pass, 2026-12-20; no blockers) and what became of its findings:

- Flush-flat land at exactly the water height entered the submerged branch: the per-texel tests `ground < WaterHeight` and `receiver <
  waterHeight` read bilinear doubles of four equal heights that can fall 4e-15 below the water, about 1.9 percent of a 1024-grid's texels at 20 m,
  and the region's key did not change: fixed with the 2D lighting, one threshold and the region's wet test (the Underwater section above).
- The caustic gain is drawn at the footprint's Nyquist and reads as grain at 40 to 100 m: superseded by the owner's shots of 2026-12-20, which
  show the gain itself makes the grain; the photon-traced caustics replace it with filtered per-layer patterns.
- The code-made normal map drives the softening but was not in the wet key: fixed with the 2D lighting, its SHA-256 is in the wet term.
- Recorded as the review gave it: "the stop line was judged only at 8 cm bins and at the flat-surface preimage; at 25 cm bins the linear model
  correlates 0.76 / 0.68 / 0.49 at 2 / 5 / 10 m". With the owner's comparison against photographs it retired the linear model in the photon-traced caustics, whose
  bar is the line statistics (their evidence below).
- The gain's mean drifts 0.7 to 1.3 percent at 20 to 40 m under a 12 to 30 degree sun, inside the 0.02 allowed: no action.
- Why the full caustic model failed: physics, not a bug (the gain matches finite differences of the exact refraction to five digits; the
  photon counter is independent and sound). The surface's three layers have rms focal depths of 25.8, 2.9 and 8.6 m under the high sun and about
  2.5 times shallower at 30 degrees: the full model holds to about one focal depth and fails past it. The linear model stays. The grain: level
  of detail, not depth, not a mip bug. A photon-splat pattern tier: cannot match by construction (three incommensurate layers under a
  warp no tileable image holds); the photon-traced pattern is a look-alike, the accurate tier stays on top.

2D lighting (2026-12-20, working tree on `f81bba5`):

- Unit tests (`Underwater2DTests`, 18; the oracles are geometry and the 3D path, not the 2D code): the entry point of a bent ray for a receiver 5
  and 15 m under the top at three sun elevations (the receiver's pixel centre plus `d tan θr` along the sun's azimuth) and the covered-entry and
  clamp rules; the spread's mean of its eight rays, with a penumbra; a wet region's 2D tile equals the drape's texel at the same point
  (same colour, same `Compose` with depth 15 and not the straight sun's); a dry region's 2D tile is the straight sun's; a deck above the water
  shades the bed along the bent ray (a point under the deck shaded, one beside it lit); the depth threshold; a region filled flat at exactly the
  water height renders as the dry path in 2D and in the drape (at 20.0 and 17.3 m); flat land beside a real bay
  equals a flat dry region in 2D and in the traced drape; the code-made map's fingerprint is the SHA-256 of its bytes; the wet key term depends
  on the fingerprint and the version (`Underwater.Version` 5). Discriminating: with the old per-texel test the flat-region tests fail; with the
  threshold at 0 the bay and the threshold tests fail. The existing wet 2D tests' expected points now carry the depth (the substituted light);
  the goldens of the wet 2D scenes (`EnvironmentLightTests`, `EnvironmentShadowTests`, `EnvironmentWaterTests`, `WaterSurfaceRenderTests`,
  `PbrRenderTests`, `PbrTerrainTests`) were re-recorded; every dry-scene golden is unchanged.
- Development grid (read-only database), a render of `f81bba5` against a render of this tree, byte for byte, folders
  `artifacts/baselines/f81bba5` and `artifacts/baselines/candidate`:
  - A rerun of `f81bba5`'s code against its own baseline is identical except region 1001,1000's family (the known drift), in 2D (183 of 188
    identical) and in 3D.
  - 2D, env: 153 of 188 tiles identical; 35 differ: the family (5) and 30 tiles holding wet regions: 1000,1000; 1010,1000; 1010,1010; 1010,1020;
    1020,1000; 1020,1001; 1020,1010; 1021,1001; 1022,1001 and their ancestors. Map Lab Fog (1021,1000) and 1030,1010 are unchanged (their fog
    hides the bed); the two dry regions (1010,1030 and 1040,1010) and every dry-only ancestor are identical: the stop line (any dry byte) was
    not reached. Classic: 58 compared, 53 identical and the same 5 of the family.
  - 3D, env: dry regions, dry-only ancestors, the look, ocean and water-normal files, and every structure and plant content are identical. Six wet
    terrain-and-water glbs differ (1-1000-1000, 1-1010-1000 and the wet ancestors 2-1010-1000, 3-1008-1000, 4-1008-1000, 5-1008-992): a few
    hundred texels by at most 3 levels and a few tens of sun-share texels, the texels that sit within 1e-6 m of the water and are now lit as
    dry land. A build with the threshold at 0 gave a 3D byte-identical to the baseline, so the threshold is the whole of it. Classic 3D:
    identical except the family and `tileset.json`.
  - Time: the full-resolution phase 53.3 s against 57.5 s (parallel, noise) and, with `MaxParallelism` 1, 152.9 and 152.8 s against 151.3
    and 152.5 s; a wet region's own 2D render time (the log's per-region line, two runs each) is 0.93 to 1.06 of the old, the slowest being
    the pit at 1.03 (963 and 962 ms before, 1,051 and 987 after); the 125 percent stop line was not reached and the eight rays stay in 2D.
  - Shots (not committed): the pit (1010,1000), pond (1021,1001), the shore (1020,1001) and Map Lab Fog,
    before, after and a difference times six. The pit's floor turns from a warm brown to a blue-grey with its shadows in place (180,738 pixels of
    its tile change, the mean colour (146, 139, 121) to (121, 125, 115)); the pond's disc changes (7,624 pixels) and the tree shadow's gap stays;
    Map Lab Fog changes none.
  - Seam (`eng/measure-3d.mjs --seam`, region mean CIEDE2000 of the page's straight-down water shot against the 2D tile, the bar 1.2):
    before, `f81bba5`: 1010,1000 12.49, 1000,1000 7.24, 1001,1000 3.88; after: 0.55, 0.89, 0.95. The oblique `water-down-1010-1000` preset went
    from 10.16 to 2.07. The land seams are unchanged (1040,1010 0.24; 1010,1000's land 0.38 to 0.44, a shore-pixel change not investigated,
    1000,1000's 0.08, 1001,1000's 0.10).
  - Unit and fixture checks: `mise run build` and `build-release` 0 warnings; `mise run test` 0 failures (LiveMap.Tests 401, LiveMap.Relay.Tests
    157, IntegrationTests 1,969 of which 18 are new); `mise run test:integration` 61 of 61; `mise run test:demo:browser -- --only-3d` green (470 s, no
    retries).
  - Not verified: a 2D tile's wet light against a viewer's frame (the 2D has no water-leg walk, the limit recorded above); the processed store's
    reuse of a wet record under the new key (the development config has none); the raw caches' old wet tiles, which are replaced only when the
    region renders again.

Photon-traced caustics (2026-12-20, working tree on `785010e`):

- The line statistics (`view3d-water.test.js`): the full photon count through all three layers (the bed caustics' counter, region 1010,1000's phases, lean
  1) at 2.5 cm bins over six patches per case against each tier's `causticGain` at the same bins; the share of light in the brightest 10 %
  (`top`), the skew, the standard deviation (`sd`) and the cell size (`cell`, the autocorrelation length; `efold` its 1/e length). Differences
  from the reference, in percent, as `sd / skew / top / efold / cell`:

  | sun | depth (m) | reference `sd`, skew, `top`, `cell` (cm) | `layers` | `fine` | `procedural` |
  | --- | --- | --- | --- | --- | --- |
  | 73.3 | 1 | 0.353, 1.10, 0.173, 4.9 | -3 / +13 / -1 / +10 / +23 | -13 / -4 / -5 / -6 / -25 | -24 / +16 / -8 / +16 / +33 |
  | 73.3 | 2 | 0.657, 1.97, 0.246, 5.5 | -7 / -6 / -3 / +7 / +25 | -18 / -19 / -10 / -10 / -29 | -19 / -35 / -11 / +6 / +20 |
  | 73.3 | 5 | 1.097, 2.72, 0.347, 9.6 | -7 / +14 / -6 / -1 / +16 | -28 / -33 / -20 / -24 / -36 | -31 / -65 / -28 / +31 / +54 |
  | 73.3 | 10 | 1.047, 2.24, 0.341, 19.7 | -8 / +15 / -4 / +6 / +10 | -30 / -51 / -25 / -30 / -38 | -12 / -59 / -16 / -3 / +6 |
  | 30 | 1 | 0.840, 2.19, 0.290, 6.4 | -11 / -6 / -8 / +6 / +24 | -24 / -30 / -16 / -11 / -32 | -30 / -45 / -21 / +3 / +15 |
  | 30 | 2 | 1.119, 2.54, 0.352, 9.6 | -12 / -7 / -8 / +1 / +21 | -27 / -35 / -19 / -21 / -31 | -33 / -63 / -29 / +36 / +53 |
  | 30 | 5 | 1.042, 2.34, 0.341, 24.7 | -22 / -6 / -13 / -10 / -6 | -32 / -51 / -25 / -38 / -42 | -18 / -58 / -15 / -29 / -17 |
  | 30 | 10 | 0.843, 1.37, 0.284, 34.8 | -24 / +20 / -15 / -11 / -14 | -37 / -47 / -27 / -49 / -23 | -1 / -31 / -7 / -36 / -20 |

  The `layers` tier meets the bar (each statistic within 25 %) at every depth and both suns; the closest are the cell size at 73.3 degrees and
  2 m (+25 %, inside by the test's rounding) and the standard deviation at 30 degrees and 10 m (-24 %). Stop line (b) was not reached; the five
  slices per layer were the design, not a fallback. The `fine` and `procedural` tiers are look-alikes and are held only to a pattern of the
  right kind (more than 0.4 of the reference's `sd`, a positive skew).
- The mean (40,000 points over a large area, `causticGain` per tier, depths 0.5, 1, 2, 5, 10, 20 and 40 m): high sun `layers` 0.9998 to 1.0082,
  `fine` 0.9978 to 1.0037, `procedural` 0.9908 to 1.0065; 30 degrees `layers` 0.9964 to 1.0075, `fine` 0.9941 to 1.0027, `procedural` 0.9964 to
  1.0019. Every tier is within 1 ± 0.02.
- The mip: at footprints of 5, 10, 15 and 30 cm the pixel-to-pixel standard deviation of every tier is below the reference's binned at that size
  (for `layers`, at 73.3 degrees and 5 m: 0.770, 0.612, 0.496, 0.367 against 0.938, 0.712, 0.570, 0.378; at 30 degrees and 10 m: 0.620, 0.587,
  0.557, 0.501 against 0.807, 0.780, 0.755, 0.687).
- The patterns' build: 0.7 s in Node for the 256 x 256 code-made map; in the page 38 ms for the browser fixture's 64 x 64 map and 0.9 to 4.9 s on
  the development grid's map under SwiftShader with other work on the machine (the page draws no caustics until it is done).
- `mise run test:demo:browser -- --only-3d` green (627 s, no retries). With a one-normal map every pinned tier draws the same bytes as caustics
  off (0 differ), the default follows the ladder (`off`: `procedural`), `sparkle` and the retired `gain` are refused, and `?caustics=off` with
  `reflections=best` draws none. With the rippled 64 x 64 map, straight down at 700 m, the diagnostic against the JS reference at the same bed
  points: `layers` lit n 13,736, worst 2.17 levels of 255 (`k'` 0.618 to 1.531; 6,832 points with `|k' - 1|` over 0.1, 10,209 whose colour moved
  by more than 2 levels), shadowed n 13,534, worst 1.60, colour changed by 0; `fine` worst 0.30 (its layer at level 5.6 there, `k'` 1); `procedural`
  12,747 of 13,736 lit and 13,291 of 13,534 shadowed points within 3 levels (worst 12.5 and 7.7: the point-sampled ridges), shadow unchanged.
  Close (4 m above the water, 10 m over the bed) the lit bed is patterned at each tier: `layers` 584,718, `fine` 460,537, `procedural` 717,914 of
  768,200 lit pixels leave `k' = 1` by more than 6 levels. The page's own address with the pose, opened as a new navigation, restores the view;
  a reload restores the tab's kept pose and the address then follows it.
- Cost (`eng/measure-3d.mjs`, SwiftShader 1600x900, two passes, haze on, the median frame, the scratch copy of the development grid's tiles, the
  machine's load average 8 to 17 throughout; caustics off measured first and last): reflections `off`: pit off 872 and 792 ms, `layers` 769,
  `fine` 896, `procedural` 753; pond off 1,230 and 1,287, `layers` 1,293, `fine` 1,256, `procedural` 1,155. Reflections `best`: pit off 883 and
  840, `layers` 807, `fine` 881, `procedural` 1,372 (a three-pass rerun of the pit at `best`, back to back twice: off 856 and 855, `procedural`
  865 and 755, `layers` 887 and 804); pond off 1,329 and 1,435, `layers` 1,523 (+10 % against the two offs' mean), `fine` 1,509, `procedural`
  1,470. Every difference is inside the run-to-run noise (about 10 % to 15 % here); stop line (a), 15 % of the frame at `best`, was not reached.
  No hardware GPU was measured.
- Unit and fixture checks: `mise run build` 0 warnings; `mise run test` 0 failures (LiveMap.Tests 401, LiveMap.Relay.Tests 157,
  IntegrationTests 1,969); the page's tests, `node --test` over `eng/map-demo` and `eng`, 273 of 273. No C# changed, so no development-grid render.
- Shots (software WebGL, 1600x900, not committed; each view at `layers`, `fine`, `procedural` and caustics
  off): the address given as the owner's pond (`pond-down`, `pond-oblique`, `pond-close-down`, which by its coordinates lies in region
  1010,1000), region 1021,1001's pond (`pond-1021-1001`), the pit (`pit`) and its platform by the column (`pit-platform`). With caustics on, the
  lit platform and bed carry a fine bright network that the off shots do not have; shadows are unchanged. `layers` and `fine` read as irregular
  grain-sized cells at these ranges; `procedural` reads as a visibly regular lattice of thin lines (its integer wave vectors), the weakest look of
  the three.
- Not verified: a hardware GPU's cost and look; the patterns' look against photographs beyond the owner's comparison; a second look traced
  (one look is traced, the others scaled by their refraction and lean).

Structure caustics (2026-12-20, working tree on `92f8385`):

- **Route for tops: the field's own top pass (route A).** Chosen over carrying a gain in a spare field channel to the water shader (route B) because B
  changes the water shader's composite (16 of the 16 samplers WebGL2 guarantees) and A does not; the water shader's text for every kind (surface, pane, ocean, flat)
  was extracted to shared constants and compared byte for byte before and after (identical). The cost recorded in the design above: a top's caustic is at the field's
  texel footprint (nearest, at least 1/32 m), softer than the bed's.
- Unit and fixture checks: `UnderwaterStructureSunTests` (4: a submerged texel's packed share against the formula for the legacy and PBR paths and a side
  facing away; the page and the glb round trip, a dry file with no `EXT_structural_metadata`; a parent's `SunAt`; `Underwater.Version` 6), with the
  structure and 2D underwater suites 70 of 70; `view3d-structure-caustics.test.js` 9 (the water shader's sampler counts unchanged at 16, 16, 14 and 8,
  the chunk's 5 samplers, the patch, the controller's rules, the field's top pass text), `view3d-field.test.js` 19, the whole `node --test` run 285 of 285.
- Browser (`eng/test-demo-browser.mjs --only-3d`, green, no retries): in the rippled water tile four submerged textured contents with a sun page
  (a plate 4 m by 3 m with `f` 1 and one with `f` 0, a wall 8 m by 9 m with `f` 1 and one with `f` 0), pixels of each content by showing against hiding it.
  Pixels that change between caustics off and each pinned tier (`layers`, `fine`, `procedural`), top view: with refraction on (the field's top pass) the sun-lit
  plate 19,615, 19,421 and 19,734 of 19,810 (99 %, 98 %, 99.6 %), the shaded plate 0 of 18,852 at every tier; with refraction off (the opaque pass) 15,826,
  15,492 and 15,983 of 16,106 and 0 of 15,898; wall view (a side): refraction on the sun-lit wall 55,926, 55,315 and 56,381 of 56,701 and the shaded wall 0 of
  53,179; refraction off 76,048, 75,250 and 76,527 of 76,998 and 0 of 71,323. Two frames of the same state are identical (0 bytes differ). `?caustics=off` draws the
  contents with a sun page as the same contents without one (the frame's SHA-256 equal in the top and wall views; `anax3d.caustics.structures.structures` 4
  against 0), and the contents without a sun page change by 0 pixels at `layers`.
- `mise run build` and `build-release` 0 warnings; `mise run test` 0 failures (LiveMap.Tests 438, LiveMap.Relay.Tests 160, IntegrationTests 1,975, of which 4 are new);
  `mise run test:integration` 61 of 61.
- Development grid (read-only database; a Release publish of this tree against `baselines/785010e`, byte for byte, `artifacts/baselines/candidate`; the 1001,1000
  family excluded as always): 2D env 183 of 188 identical (the 5 differing are the family), classic 53 of 58 (the same 5); no dry region's 2D or 3D byte changed.
  3D env, 322 files each side: 282 identical, among them the look, ocean and water normal files, every plant content, every terrain-and-water glb outside the family
  and both dry regions' files; the changed files are 18 structure contents outside the family (the five wet regions with texels under water, 1020,1000, 1020,1010,
  1021,1000, 1021,1001 and 1030,1010, and their 13 parents) and the family's 16, plus `tileset.json`. 20 of the 45 structure files carry a sun page (one page each).
  3D classic identical except the family. The other wet regions' structure contents (1022,1001, 1010,1010, 1010,1020, 1020,1001) have no texel under water and are
  unchanged. The whole batch took 1 min 5 s on a loaded machine. **The grid's database was withdrawn after this render; the bake code did not change after it.**
- Cost (`eng/measure-3d.mjs`, SwiftShader 1600x900, haze on, median frame; the machine's load average 8 to 35 throughout, run-to-run noise 10 % to 15 %; runs in which
  no tile loaded are discarded). Caustics off against `layers` back to back over the same tiles (the page of this tree): pit (no structure content) 755, 771 off and 752 on at
  reflections `off`, 857, 868 and 860, 838 at `best`; pond (1021,1001, the most submerged structure in view): `off` 1,159 and 1,146 against 1,269 (+11 %); `best`
  1,483 and 1,303 against 1,475 (+6 %). To tell the structures' share from the bed's, the page of `92f8385` (without this change) was run against this tree
  on the same tiles at `layers`: reflections `off`, old 1,212, 1,282, 1,310 (median 1,282) against 1,376, 1,444, 1,386, 1,482 (median 1,415, +10 %); `best`,
  old 1,294, 1,490, 1,498, 1,510 (median 1,494) against 1,477, 1,693, 1,513 (median 1,513, +1 %); a later run (load 20 to 35), `off`, old 1,531, 1,552, 1,572, 1,616, 1,752
  (median 1,572) against 1,619, 1,674, 1,694, 1,696, 1,699, 1,720 (median 1,695, +8 %), and with the plants' patch left out 1,535 to 1,861 (median 1,667, +6 %: the
  plants are not the cost). So the structures' caustics cost about 5 % to 10 % of the frame in the view with most structures under water and less elsewhere, on
  software WebGL; this is inside the noise and at the edge of stop line (a), whose fallback (tops through the field only) was **not** taken. No hardware GPU was measured.
- Shots (software WebGL, 1600x900, not committed; each at `layers` and caustics off): `pond-redblock` (the submerged
  red block seen from above and in front of the orange plank: with caustics a bright and dark network over its top, 84 % of the pixels over its top differ by
  more than 2 levels, the plank face above the water unchanged), `pond-overview` (region 1021,1001's pond with its tree, block and plank, the changes confined to the pond),
  `owner-url-down` and `owner-url-oblique` (the owner's address, region 1010,1000's pit: the bed with its caustics; the pit has no structure content, so the blocks on its floor
  are the drape's and are not changed). No wet region with a low sun was found in the development grid, so no shot of a real structure's sun-facing side was taken; the fixture's walls are the check of sides.
- Not verified: a hardware GPU's cost and look; a low sun on a real structure's side; the page's `fine` and `procedural` tiers on real structure content beyond the
  fixtures; the plants' share against a traced one; the processed store's reuse of a wet record under `Underwater.Version` 6 (none in the development config); the dev-grid
  comparison again once the grid returns, should the bake change.
