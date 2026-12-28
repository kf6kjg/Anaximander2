# 0076. Water and ocean drawn by the page

- Status: Accepted; partly superseded by 0098 and 0101
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation:
  `eng/map-demo/view3d-water.js` (`shadeOverScene`, `waterPath` and the constants `REFRACTION`, `REFRACTION_CAP`, `REFRACTION_ON`, `WALK_COLUMNS`, `PANE_STEP`),
  `view3d-water-glsl.js` (new: the surface and pane shaders), `view3d-water-pass.js` (new: the plumbing), `view3d-engine.js` (target B, the depth prime, the
  water layer, picking the nearer depth), `view3d-aerial-glsl.js` and `view3d-haze.js` (the haze reads B's colour and the water's depth; `u_waterTiles` is
  filled), `view3d-tiles.js` (`onModel`, `onDispose`), `view3d-page.js` (`?water=off`, `anax3d.water`, `anax3d.setWater`), `eng/demo.py` (the two new modules);
  `Environment/WaterView.cs` (`SceneInputs`, `ShadeOverScene`, `PathToTop`, with `Fog` and `Surface` factored out of `Shade`, which is unchanged). Tests:
  `WaterViewTests` (`OverTheSceneTheWaterIsTheBlendsTargetWhereThePathIsTheFlatBeds`, `NothingBehindIsInfinitelyDeepAndAPaneShowsOnlyTheViewPathsFog`, the
  `scene` and `climbing` golden vectors), `view3d-water.test.js`, `view3d-aerial-glsl.test.js`, `eng/test-demo-browser.mjs --only-3d` (drawn pixels against the reference).
  Amended by the amendment of 2026-12-16 on one bent ray (below): `view3d-water.js` (`refractedRay`, `refract`, `fresnel`, `surfaceNormal`, `meniscusWeight`, the constants `IOR`,
  `REFRACT_STEPS`, `MIN_FORWARD`, `PANE_REFLECT_CAP`, `PANE_GLINT`, `MENISCUS`, `MENISCUS_WIDTH`, `MENISCUS_PIXELS`; `REFRACTION` and `REFRACTION_CAP`
  removed), `view3d-water-glsl.js`, `view3d-logic.js` (`depthTolerance`), `view3d-engine.js`, `view3d-water-pass.js`, `view3d-tiles.js`, `view3d-page.js`;
  `WaterView.cs` (`Refract`, `Fresnel`, `SurfaceNormal`, `MeniscusWeight`, `RefractedRay`, the pane terms of `ShadeOverScene`). Tests: `WaterViewTests`
  (the `refraction` and `paneSurface` golden vectors), `view3d-water.test.js`, `view3d-water-pass.test.js`, `view3d-logic.test.js`, `eng/test-demo-browser.mjs`
  Amended by the ocean amendment of 2026-12-16 (below): `eng/map-demo/view3d-ocean.js` (new: the coast fade, the occupancy table, the ocean-node rule and plugin, the controller),
  `view3d-water-glsl.js` (the `'ocean'` and `'flat'` kinds of `fragmentShader`, `OCEAN_VERTEX_SHADER`; the tone inverse is a bisection), `view3d-water-pass.js`
  (`oceanMaterial`, the shared uniforms updated with the pass off), `view3d-tiles.js` (`skipOcean`, `oceanSkipped`), `view3d-page.js` (`?ocean=off`,
  `anax3d.ocean`, `anax3d.setOcean`, the ocean as the camera's floor), `eng/demo.py`; `OceanRing.cs` is unchanged. Tests: `OceanRingTests`
  (`TheFarTilesRippleIsZeroAndTheRingsFallsFromOneAtTheCoastToZeroAt256Metres`, `GoldenVectorsForThePageMirrorAreCurrent`, which writes `eng/map-demo/testdata/ocean-golden.json`),
  `view3d-ocean.test.js`, `eng/test-demo-browser.mjs --only-3d` (the ocean section)
  Amended by the refraction amendment of 2026-12-17 (below): `view3d-water.js` (`traceBed`, `bedLimit`, `structureFirst`,
  `exitShare`, `bedRay`, `followWater` with the bed; `REFRACTION_ON` 1, `BED_STEPS`, `BED_REFINE`, `BED_MAX_PATH`, `STRUCTURE_LIFT`, `STRUCTURE_STEPS`,
  `STRUCTURE_REFINE`, `EXIT_FADE`), `view3d-water-glsl.js`, `view3d-water-pass.js` (`tileFrame`, the bed's textures and frame per tile and pane),
  `view3d-page.js` (no region planes; `?refractionPlanes` defaults to 0), `view3d-controls.js` (`lerpView` ends exactly); `WaterView.cs` (`Bed`,
  `BedHit`, `BedLimit`, `TraceBed`, `StructureFirst`, `ExitShare`, `BedRay`, `FollowWater` with the bed; `March` takes its steps). Tests: `WaterViewTests`
  (`TheBedTraceTakesTheNearerOfTheBedAndAStructureAndFadesAtTheTileEdge`, the `bed` golden vectors), `view3d-water.test.js`, `view3d-controls.test.js`,
  `eng/test-demo-browser.mjs` (refraction on by default; the compare traces the fixture's bed)
  Amended by the glitter amendment of 2026-12-17 (below): `view3d-water.js` (`lostVariance`, `layerLod`, `lostAt`,
  `glintVariance`, `glintAlpha`, `GLINT_LEVELS`; `shadeOverScene`'s glitter on the unflattened wave normal with the widened lobe), `view3d-water-glsl.js`
  (`u_glintVar`, `u_glintLevels`, `w_layerLod`, `w_lostAt`, `w_glintVariance`, mode 3), `view3d-water-pass.js` (`normalVariance`, `setNormal`'s table,
  the `'glint'` mode), `view3d-page.js` (`anax3d.water.glintVariance`); `WaterView.cs` (`LostVariance`, `LayerLod`, `LostAt`, `GlintVariance`,
  `GlintAlpha`, `SceneInputs.GlintVariance`). Tests: `WaterViewTests` (`TheGlitterKeepsTheSlopeItsMipLevelAveragesAwayAsABroaderLobeAndAShadowStaysAGap`,
  the `glint` golden vectors), `view3d-water.test.js`, `view3d-water-pass.test.js`
  Amended by the reflections amendment of 2026-12-17 (below): `eng/map-demo/view3d-reflect.js` (new: the quality ladder
  `ladderState`, `ladderStep`, `pinLadder`, `ladderWantsFrames`, `TIER_SETTINGS`; the plane ranking `rankMirrorPlanes`, `viewShare`; the mirror's
  geometry `mirrorAxes`, `mirrorEye`, `mirrorTexel`), `view3d-planes.js` (`mirror`, `setQuality`, `release`, the mirrored camera), `view3d-water-glsl.js`
  (`MIRROR`: `mirrorEye`, `mirrorAt`, `mirrorToward`, `mirrorRead`, mode 4), `view3d-water-pass.js` (`setMirroring`, `bindMirror`, `mirrorUniforms`, the
  `'mirror'` mode, `candidates` with their view share), `view3d-ocean.js` (`bindMirror`), `view3d-page.js` (`?reflections=`, `anax3d.reflections`,
  `anax3d.setReflections`, `stats.mirrorPlanes`), `eng/demo.py`. Tests: `view3d-reflect.test.js`, `eng/test-demo-browser.mjs` (the reflections
  section; every other 3D view pins `reflections=off`)
  Amended by the bloom amendment of 2026-12-17 (below): `view3d-water.js` (`GLINT_SLOPE`, `glintGain`, `glitter`,
  `keptWavef`; `shadeOverScene`'s `glintSlope`, `raw` and `sun`), `view3d-water-glsl.js` (`w_glitter`, `w_glintGain`, the glitter on the layers kept
  at `GLINT_SLOPE`, `u_sun`, `partlyCovered`, `silhouetteDepth`, `coveredColour` and the covered share's blend), `view3d-water-pass.js` (the `'nosun'`
  mode), `view3d-page.js` (`?water=nosun`), `eng/measure-3d.mjs` (`--seam` with `?water=nosun`). Tests: `view3d-water.test.js` (the glitter's light
  against a supersample, the slope and the switch), `view3d-ocean.test.js`, `eng/test-demo-browser.mjs` (the ocean check holds the pixels along the
  skirt wall's bottom edge, no longer left out). The C# reference and its golden vectors are unchanged: the page's mirror keeps the glitter amendment's rule when
  `glintSlope` is absent
  Amended by the reflected-leg amendment of 2026-12-17 (below): `view3d-aerial.js` (`legPieces`, `legEyeDir`, `hazeLinear`,
  `boxStretches` with its cut, `regionWindow`'s `regionRect`), `view3d-water-glsl.js` (`legWalk`, `legAway`, `legHazed`, `legEyeDir`, `w_linearOf`,
  `mirrorReadAt`, the pane mirrors `paneMirrorEye`, `paneSlot`, `paneMirrorDir`, `paneRead`, mode 5), `view3d-reflect.js` (`PANE_SLOTS`,
  `TIER_SETTINGS.panes`, `paneMirrorAxes`, `paneMirrorEye`, `paneKey`, `panePlanesOf`, `rankPanePlanes`), `view3d-planes.js` (vertical planes,
  `PANE_CLIP`, `clipPlanes`, `slots`, `floor`, `sourceForKey`, `drawnPlanes`, `mirrorViews`; `choosePlanes` keeps a plane's fields), `view3d-water-pass.js`
  (`paneCandidates`, `bindPaneMirrors`, the `LEGS` define, the `'legs'` mode), `view3d-tiles.js` (`update`'s mirror cameras), `view3d-skirt-glsl.js`
  (`u_clip` as any plane, `u_clipUnder`), `view3d-page.js` (`anax3d.reflections.panes`, `panesDrawn`, `stats.paneMirrors`). Tests: `view3d-aerial.test.js`,
  `view3d-reflect.test.js`, `view3d-planes.test.js` (`clipPlanes`), `eng/test-demo-browser.mjs` (the reflections section: the leg diagnostic against `legPieces`, the
  pane mirror per tier)
  Amended by the submerged-structures amendment of 2026-12-17 (below): `eng/map-demo/view3d-field.js` (new: `footprint`,
  `overlap`, `fieldFrame`, `nearFrame`, `structureBox`, `createFieldPasses` with `read`; `FIELD_SIZE`, `FIELD_MIN_TEXEL`, `FIELD_REACH`, `FIELD_PLANES`,
  `FIELD_DEPTH`, `STRUCTURE_LAYER`), `view3d-water.js` (`fieldSpan`, `fieldTexel`, `inColumn`, `fieldNormal`, `traceField`, `structureShade`,
  `shadedColour`, `FIELD_STEPS`, `FIELD_REFINE`, `FIELD_NORMAL_REACH`, `SIDE_AMBIENT`; `bedRay` and `followWater` with `scene.field`; `followWater`'s
  `air`), `view3d-water-glsl.js` (the field's trace and colour, the `FIELD` define, no structure march, the ocean's near-land bend, `WALKS`),
  `view3d-water-pass.js` (`bindField`, the field's uniforms; no region refraction source), `view3d-ocean.js` (`OCEAN_BEND_NEAR`, `OCEAN_BEND_FAR`,
  `oceanBendShare`), `view3d-tiles.js` (structure meshes on `STRUCTURE_LAYER`), `view3d-page.js` (`anax3d.refraction.fields`, `structures`,
  `anax3d.readStructureField`, `stats.structureFields`), `eng/demo.py`. The C# reference and its golden vectors are unchanged: without a field the
  page's mirror keeps the refraction amendment's rule. Tests: `view3d-field.test.js` (new), `view3d-water.test.js`, `view3d-ocean.test.js`, `view3d-reflect.test.js`,
  `eng/test-demo-browser.mjs` (a submerged block: its field, and its image through the water whole and steady)
  Amended by the whole-refraction amendment of 2026-12-18 (below): `view3d-field.js` (the bottom pass's back-face
  rule, the floor clear, masked materials as sheets, the coarse cells' pass and target), `view3d-water.js` (`gridWalk`, `coarseCell`, the walking
  `traceField`, `FIELD_COARSE`, `FIELD_CELLS`, `FIELD_PLANE_TOLERANCE`, `fieldFor`; `FIELD_STEPS` and `FIELD_REFINE` removed),
  `view3d-water-glsl.js` (the walk, `u_fieldCoarse`, the plane gate), `view3d-water-pass.js` (`surfacePlanes`, a mesh's largest plane, the coarse
  uniform). Tests: `view3d-field.test.js`, `view3d-water.test.js`, `view3d-water-pass.test.js`, `eng/test-demo-browser.mjs` (a cut cube and a slab
  at the surface refract whole)
  Amended by the submerged-sides amendment of 2026-12-18 (below): `view3d-water.js` (`sideSeen`,
  `sideTolerance`, `SIDE_SEEN_TEXELS`, `SIDE_SEEN_SLANT`), `view3d-water-glsl.js` (`fieldColour` reads a side from the opaque pass). Tests:
  `view3d-field.test.js`, `eng/test-demo-browser.mjs` (a faced cube orbited: its sides on against off)
  Amended by [0087](0087-underwater-sunlight.md), bed caustics (below): `view3d-water.js` (the caustic functions), `view3d-water-glsl.js`,
  `view3d-water-pass.js`, `view3d-engine.js`, `view3d-page.js`. Tests: `view3d-water.test.js`, `view3d-water-pass.test.js`,
  `eng/test-demo-browser.mjs` (the caustic diagnostic against the JS reference)
  Amended by [0087](0087-underwater-sunlight.md), caustic tiers (below): new `view3d-caustics.js`; `view3d-water.js` (the linear model removed),
  `view3d-water-glsl.js`, `view3d-water-pass.js` (the 13-layer array, `setCausticArray`, `setCausticLadder`), `view3d-page.js` (the ladder's
  caustic tier, the address that follows the camera), `destination.js` and `view3d-logic.js` (the pose in the address). Tests:
  `view3d-water.test.js`, `view3d-water-pass.test.js`, `view3d-logic.test.js`, `eng/test-demo-browser.mjs` (each pinned tier, the shared link)
  Amended by [0087](0087-underwater-sunlight.md), caustics on structures (below): new `view3d-structure-caustics.js`; `view3d-water-glsl.js` (the look, caustic-gain and
  display GLSL exported and shared, the water's shader text unchanged), `view3d-water-pass.js` (`u_structureOffset`, `onCaustics`), `view3d-field.js`
  (the top pass applies the gain), `view3d-plants.js` (the sun share of a plant's light split), `view3d-page.js`. Tests: `view3d-structure-caustics.test.js`,
  `view3d-field.test.js`, `eng/test-demo-browser.mjs` (a sun-lit and a shaded plate and wall)
  Amended 2026-12-21 (water deeper than 64 m, below): `WaterView.cs` (`DepthRangeFor`, `DepthRangeOf`, `BedDepth`, `UnknownDepth`, `BedStepsFor`,
  `BedMaxPathFor`, `Bed.Range`), `DrapeWater.Range`, `OBBRenderer.GradeTerrain`, `RegionStructureBaker.WriteDepthRangeKey`, `Glb.WriteWater` and
  `GlbContent.DepthRange`, `RegionTilesetOutput` (`ParentRange`, `Recoded`); `view3d-water.js` (`bedDepth`, `bedSteps`, `bedMaxPath`, the trace's
  `unknown`), `view3d-water-glsl.js` (`u_depthRange`), `view3d-water-pass.js` (`statedRange`), `view3d-field.js` (`fieldDepth`, `reachesPlane`). Tests:
  `WaterViewTests` (the `deep` and `unknown` bed vectors), `Tiles3DWaterTests`, `view3d-water.test.js`, `view3d-field.test.js`,
  `view3d-water-pass.test.js`, `eng/test-demo-browser.mjs` (a bed 245 m down with a block on it; the same tile without a stated range)
  Amended 2026-12-22 (what the plane cuts, below): `view3d-field.js` (`cutByPlane`, `nearness`, `crossesPlane`, `FIELD_FLUSH`, the pass over the plane; `reachesPlane`
  removed). Tests: `view3d-field.test.js`, `eng/test-demo-browser.mjs` (posts, a flush slab, open and inside-out pieces in one mesh, in water 10 and 245 m deep)
  Amended 2026-12-22 (two solids a texel, below): `view3d-field.js` (`gapIn`, `opensAt`, `doubted`, `columnOf`, the passes and their targets), `view3d-water.js`
  (`traceField`'s layers, `soundAt`), `view3d-water-glsl.js` (`u_fieldColumns`, `columnHit`), `view3d-water-pass.js` (the uniform), `view3d-reflect.js`
  (`fieldSolids`), `view3d-page.js`. Tests: `view3d-field.test.js`, `view3d-reflect.test.js`, `eng/test-demo-browser.mjs` (boxes over boxes in water 10 and 245 m
  deep)
- Extends: [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md) (the pass order and the colour convention: display values drawn raw),
  [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md) (the haze pass now ends at the water), [0075](0075-skirts-drawn-by-the-page.md) (panes over the
  page's skirts)
- Supersedes: in part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): "no refraction offset", the blend over the bed picture (`bed`) on this
  page, and the opaque pane ramp on this page (the tiles keep both until [0078](0078-3d-output-trimmed-for-the-reference-page.md) removes them). In part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): `bedTrust`
  and the flat-bed path on this page (the C# reference keeps them until 0078), and the bright band where the view through the water reaches nothing. In part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) again:
  the baked ocean ring and far tiles as the ocean on this page (the server still writes them until 0078), and the 32 km reach of the far ocean
- Superseded by: in part, [0098](0098-one-sea-at-a-regions-edge.md): the edge fade where a ray leaves its tile toward the ocean or through an open face, and "the ocean is bottomless" beside a region at its level;
  in part, [0101](0101-a-ray-in-water-ends-at-what-is-there.md): the edge fade wholly, the ocean's bend only near land, and a ray that leaves an open face unbent (one path for every water)
- Extended by: [0095](0095-the-3d-page-keeps-drawing-while-it-loads.md): the water changes its shaders, and the ladder its tier, only once the programs are ready; frames
  that load something do not move the ladder

## Context

[0068](0068-view-dependent-demo-water-over-a-baked-fallback.md) and [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) shaded the water on the
Cesium page as a blend over the bed picture baked into the tile (`bed`), with the fog along the view path where the page could read the scene depth and the
bed picture trusted only where it is what is seen (`bedTrust`). Where the view through the water reached nothing (sky or void past a region's edge), the
path was short and the water showed a bright band. Side panes were opaque, coloured by a baked ramp (`PaneRamp`) that darkens with depth to near black.
[0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md) moved the page to three.js with the baked water and opaque panes until this record. The
owner (2026-12-16) set the pane contract: a pane is an open face of the water, as if an invisible wall held it back.

## Decision

**The page draws region water and panes over the scene it has already drawn.** The opaque pass draws everything else into target A (colour and depth).
The engine copies A's colour into target B and sets B's depth to A's pushed back by the water's tolerance (`max(2 cm, 2e-4 of the distance)`), so the
hardware depth test keeps banks and posts in front of the water and drops hidden water before it is shaded. The region water surfaces (`_ANAXWATER` 1)
and panes (`_ANAXPANE`) are moved to camera layer 1 and drawn into B with the page's shaders, which read A's colour and depth. The haze pass reads B's
colour and the nearer of A's depth and B's, so the haze ends at the water, and picking returns the water. The ocean's ring and far tiles stayed as baked
until the ocean amendment below.

- **The path in the water** is measured along the view ray from the fragment: through the 256 m region columns (water heights from the look file's region
  window), ending at the first of what A drew (seen), **the water's top plane** for a climbing ray (`WaterView.PathToTop`: `(height − z) / dir.z`; the ray
  leaves into the air there and what lies beyond shows: A's colour, or the sky along the ray where A drew nothing), an open face into air (seen only if A
  drew something beyond), or 8 columns (not seen). **Nothing seen is infinitely deep**: path 4096 m, transmittance about 0, the water's own deep
  colour. This retires the bright band at region edges. The exit through the top plane is deliberately simple (owner 2026-12-16): no refraction there and
  no total internal reflection, which would mirror the water at grazing angles; so a pane seen from below the surface is the fog of the real path over
  what is beyond, not a deep band "as if the water were held from pouring off by magic".
- **The surface** keeps 0068's terms (waves from the normal map, Fresnel reflection of the sky, the sun's glint by the property texture's lit share) with
  the fog of that path over **what A drew behind**, read with a refraction offset: `0.25 × min(path, 6)` metres along the leaned normal's tilt, projected
  at the depth behind, and not used where the shifted sample lies in front of the surface or shows nothing (`REFRACTION_ON` is the switch of the
  pre-agreed fallback and is 1). Straight down this is 0068's water over the flat bed: the reference's `ShadeOverScene` equals `Shade`'s blend target there.
- **The pane** has no surface: no reflection, glint or waves, only the view path's fog over what is behind it. A sliver of water is nearly clear; a long path is
  the deep colour; seen from below the surface, a climbing ray's path ends at the top plane, so a 2 m layer at 5° is about 23 m of water over the sky
  (tinted, not opaque) and steeper rays nearly clear; where the ray runs on with nothing behind, the pane is the deep colour, `PaneRamp`'s top row,
  never darker. The pane's water is the column a
  step of 5 cm along the ray enters, so a pane seen from outside belongs to the water behind it.
- **Switches.** `?water=off` and `anax3d.setWater(false)` draw what the tile carries (the baked picture and the opaque pane ramp, as any client sees);
  `anax3d.setWater('terms')` draws the diagnostic (red the path / 64 m, 1 for nothing behind; green the property depth / 64 m; blue the lit share).
  `anax3d.water` reports `on`, `requested`, `mode` and the number of meshes held (and, from the first amendment, `materials`: the pass's own materials alive).
- **Reference.** `WaterView.ShadeOverScene` is the C# reference of the shading (test-facing; the renderer uses only `DepthCode`, so 2D output does not
  change), with golden vectors (`scene`) that the JavaScript mirror `shadeOverScene` matches to 1e-9. `waterPath` is the walk's mirror; the browser check
  compares drawn pixels with both.

## Amendment 2026-12-16: one bent ray, and a pane with a flat surface

The owner's feedback on the first shots and the fresh review's findings
 change this page's water as follows. The reasoning above stands where nothing here
replaces it; the C# reference changes with the page (test-facing; 2D bytes and the tiles are unchanged).

- **Snell's law at both interfaces** replaces the refraction offset (`REFRACTION`, `REFRACTION_CAP` and their constants are gone). The view
  ray is bent by `IOR` 1.333 where it enters the water: at the surface about the leaned wave normal (`surfaceNormal`, the normal the sky is reflected
  about), at a pane about its flat face normal (the drawn face's normal from the screen derivatives, snapped to the region edge's axis and turned to
  the eye). From air there is no total internal reflection. The top-plane exit of a climbing ray stays as decided above (no refraction there).
- **One ray for the colour, the path and the darkening (the refracted-sample rule).** The bent ray is found in A's depth by screen-space reprojection
  (`refractedRay`, `REFRACT_STEPS` 1): the first guess is where the bent ray reaches as far beyond the interface as the unbent ray's scene point,
  then a Newton step with the depth read held fixed; the last read is the sample. A second, secant step (the owner allowed one or two) converges
  closer on smooth ground but jumped across the depth step at a pit's rim on the development grid and left islands of the rim inside the pit's
  image; by the pre-agreed fallback the page takes one step and the fallback rule. The colour behind is
  A's colour at the sample, and the path in the water is walked along the bent ray to the depth read there. **Where the sample lies in front of the
  water fragment, the unbent ray is used** (its own pixel and path), as it is where the bent ray gains less than `MIN_FORWARD` (0.05) of view depth
  per metre. Where the sample shows nothing, the bent ray runs on with nothing behind (infinitely deep unless it climbs to the top plane). Through a
  pane what is inside looks closer and compressed, and straight lines kink at the face.
- **A pane is a flat interface** (owner item 3, replacing "The pane has no surface"): over the bent path's fog it reflects the sky by the
  air-water Fresnel reflectance (`fresnel`, unpolarized: 2 % straight on, rising at grazing; `PANE_REFLECT_CAP` 1, uncapped), adds the sun's specular at
  `PANE_GLINT` (0.25) of the surface's, and draws a thin meniscus along its top edge: `MENISCUS` (0.6) of the sky reflected about a normal halfway
  between the face and up, fading over `MENISCUS_WIDTH` (3 cm) or `MENISCUS_PIXELS` (1.5 px), whichever is wider. Still no waves and no streaking
  (owner). It reads as clear water held by an invisible wall, never an opaque band.
- **The depth tolerance** is `depthTolerance` (`view3d-logic.js`, one rule for the engine's prime and the shader): the 2 cm or 2e-4 of the distance as
  before, and on the 24-bit buffer at least two depth steps. A water fragment whose own pixel's opaque depth lies more than the tolerance in front of it
  passes A's colour through rather than being shaded (no fragment is killed, so early depth testing stays).
- **Evidence.** Golden vectors `refraction` (30 followed rays over analytic scenes: surface, pane, nothing drawn and fallback cases) and `paneSurface`
  (24 pane colours with Fresnel, specular and meniscus), matched by the JavaScript mirror to 1e-9. The browser check's fixture has a patterned bed
  and a tilted normal map and compares drawn pixels with the bent-ray reference (and checks that the unbent ray's shading is clearly worse), adds a
  far view on the 24-bit buffer, a resource check across tileset rebuilds and a refused-root check.

## Amendment 2026-12-16: the page draws the ocean

The page draws the bottomless ocean itself, through the same water shader as a region's water, so the two are one surface. The server's ring and far
ocean tiles are no longer fetched by the page. Nothing new is written by the server (the index, the look file and the tiles are unchanged; the ring and far tiles
stay in the output until 0078 removes them). The reasoning above stands where nothing here replaces it.

- **One shader, one pass.** Outside every region the ocean is a full-screen quad whose fragment shader intersects each pixel's ray with the plane at the
  ocean's height (`extras.anaximander.ocean.height`, 20 m) and writes `gl_FragDepth`, so it reaches the far plane (the 32 km limit of the far tile is gone).
  With the water pass on, it is drawn in the water layer into target B, with the water shader's own ocean kind (`fragmentShader('ocean')`): the same
  E1 and E7 terms, Snell's law at the surface's leaned wave normal, Fresnel reflection, fog along the bent ray, sun glint and haze as region water, under
  the look the void has (`voidLook`), with nothing but the ocean's own bottomless depth (`OCEAN_DEPTH`) under it, `lit` 1 and the path walked through the
  region columns to what the opaque pass drew (a coast's terrain and skirts show through it near the shore) or to the deep colour. So there is no seam where a
  region's water meets the ocean at a grazing angle (the owner's report: pane 6 and the 1000,1000 corner). Fragments in a region's cell are discarded, as are fragments behind
  what the opaque pass drew (by `depthTolerance`), and the camera at or below the ocean's height or a ray that does not go down draws nothing.
- **Occupancy.** An R8 texture of 512 by 512 region cells (256 KB) built from the look file's region list (`parseLookFile`), centred on the region the view is
  over and rebuilt when it drifts a quarter of the side (128 regions) from the middle; past the texture's rim the ocean is drawn everywhere (the depth test
  puts far tiles over it). No new data: the page already holds the region list for the haze.
- **The coast fade** is `OceanRing.Weight` and `Distance` of the server's ring: the ripple strength is `1 - smoothstep(0, 256, d)`, with d the exact
  distance to the nearest occupied square among the nine cells around the fragment's cell (only those can be nearer than 256 m), and the wave
  layers are flattened to `keep = FAR_RIPPLE + (1 - FAR_RIPPLE) × ripple` (`FAR_RIPPLE` 0.35) of their slope, as the tiles' per-vertex ripple did, so the open sea keeps a faint ripple and
  the coast waves are the region's. The golden file `ocean-golden.json` is written by `OceanRingTests` (the weight at 12 distances, 6 region layouts, the
  ripple of every ring vertex of `OceanMesh.Ring` at 64 m spacing, the far tile's 0) and read by `view3d-ocean.test.js`, which also shows the page's
  `coastDistance` equals the brute-force distance to every region and `waveKeep` equals `flatten`.
- **Skipping the server's ocean nodes.** A tileset plugin (`ANAX_SKIP_OCEAN`, `oceanSkipPlugin`, registered by `createTileset({skipOcean})`) runs in
  `preprocessNode` after the renderer's own: for a node it recognises it deletes `content` and clears the node's `internal` content flags, so the node stays in the tree
  as an empty leaf and nothing is requested. A node is an ocean node when `extras.anaximander.ocean.kind` is a string (`ring` or `far`; 0078's plain tile will
  carry `plain`) or its content name matches `ocean-(ring-<x>-<y>-|far-)<hash16>.glb`. The page enables it only when it draws the ocean (the index names an ocean
  height and the look file has the water values); otherwise the baked tiles still load, as the fallback of a client without the look file. `anax3d.ocean.skipped` counts the nodes.
- **`?water=off`** (and `setWater(false)`, or a look file without water values for the pass): the ocean is drawn flat into the opaque pass (A, layer 0, no
  scene reads): the water's own deep colour (the fog colour's in-scatter over the bottomless path, no waves, no reflection, no glint), one colour, the page's
  plain ocean for the baked-water view. `?ocean=off` or `anax3d.setOcean(false)` draws no ocean at all (a debug and measurement switch; the skipped tiles are not
  fetched either, as the skip is decided when the tileset is built). `setOcean('coast')` draws the fade as a diagnostic (red the ripple strength, green the distance / 256 m,
  blue 1 where a region is near). `anax3d.ocean` reports `on`, `requested`, `drawn` (`'water'`, `'flat'` or `'none'`), `height`, `origin`, `mode` and `skipped`.
- **The ocean is the camera's floor** where the server's ocean tiles used to be: `waterAt` returns the ocean's height for a cell with no region.
- **What the ocean does not do (departures from the region water's contract above).** The side panes read the opaque colour and depth (A), not the water layer (B), so through a pane over
  the void the page shows nothing behind it (the deep colour), not the ocean beyond; the ocean's own refraction reads A as a region's does. The ocean's cost is
  per fragment: on software WebGL it adds 33 % to 71 % to a frame (measured); the fallback of a flat-shaded far band beyond a distance was built and
  measured, saved under 5 % at the horizon view, and was removed as it did not change the answer. Hardware is expected to cost less, since the depth test already drops fragments
  behind the opaque scene; this is unmeasured.
- **Evidence.** `--only-3d` draws a fixture with a ring and a far node (real content, never requested), region 1000's deep water beside region 1001, and
  measures 547 pixel pairs across the region edge at a grazing angle (mean difference 0.19 against 0.45 between neighbours, worst 1; 98.5 with the ocean off), the topmost drawn row at the horizon
  within a pixel of the middle, the fade at 0, 128 and 256 m (255, 127, 0 of 255) and at 276,318 pixels (worst 0.5), the open sea against `shadeOverScene` with flattened waves, and
  the flat ocean against its closed form.

## Amendment 2026-12-16: the march, the second bend, the coast line, and refraction shipped off

The page only; the server, its tiles and the look file are unchanged. The reasoning above stands where nothing here replaces it. This replaces the ocean
amendment's "a pane over the void shows nothing behind it" and the consequence "the water's underside never mirrors the bed".

- **The march.** The bent ray is marched through the depth it reads (`MARCH_STEPS` 8 linear steps over `MARCH_REACH` 3 times the scene distance,
  `REFINE_STEPS` 4 of binary refinement, a thickness rule, and a read nearer than the fragment never a hit), and the crossing is interpolated between
  the bracketing steps, so the ray stops at its first true hit, not on whatever lies at a single reprojected texel. Refraction keeps its own gentler
  wave slope, `REFRACT_SLOPE` 0.5 of the glint's. Mirrored in `view3d-water.js` and `WaterView.cs` with golden vectors.
- **The second bend** (`leaveWater`, `followWater`; IOR 1.333). A bent ray that reaches the top plane from below is bent again by Snell's law at the
  surface's normal into the air (and marched through A to what stands above, else the sky along it), or, beyond the critical angle, totally reflected and
  walked on inside the water to what the march meets under the plane, a side exit, or the deep colour. With refraction on, a pane seen from below the
  water's surface therefore mirrors the bed and never shows a second, lowered image of the sky.
- **A pane over the void shows the ocean.** A ray leaving an open face over a column with no region, descending, meets the ocean's plane: shown as the
  ocean's colour along that ray (`oceanSeen`, flat waves), not the deep colour.
- **The coast line.** The opaque target A is cleared to the background at alpha 0 (the renderer is not premultiplied) and every opaque material writes
  alpha 1, so A's resolved alpha is the share of a pixel the opaque pass covered. At a silhouette the ocean takes the uncovered share's place, written at
  A's depth, instead of the clear colour the resolve blended in. That clear colour was the owner's bright dotted line along the coast.
- **Refraction ships off (the owner's pre-agreed fallback).** The screen-space bend was rejected or fell back where it met something that stands
  above the water, and the owner saw object-shaped distortions crawl over the water as the camera moved. The durable fix asked for was a clipped
  refraction source: the opaque scene drawn again per water height with a clip plane there, read only by the water. It is built
  (`view3d-planes.js`: `createPlanePasses`, `MAX_PLANES` 4 planes a frame chosen nearest first, a plane's share eased over `PLANE_EASE_MS` 400 ms as it
  joins or leaves the cap, a fade to the unbent ray over `EDGE_FADE` 0.06 of the screen at its edges, `keep: 'above'` left for the reflections amendment's mirror; the skirts
  clip themselves by a `u_clip` uniform, as three.js's clipping planes reach only its built-in materials). It did not remove the distortions within
  that amendment: an object half under the water (the pond's plank) stays in the clipped source as a real underwater occluder, the bent ray from the water
  behind it is lost, and both the unbent-ray fallback (a hard band) and the edge of the lost ray (a dark copy of the plank) show its shape. So
  `REFRACTION_ON` is 0: surfaces, panes and the ocean are shaded along the unbent ray (no Snell bend and so no second bend or total reflection; a
  ray that climbs to the top plane shows what was drawn along it or the sky, the original rule), with the darkening, the fog along the path, Fresnel, the
  coast line and the ocean beyond a pane over the void unchanged. The bend's code is compiled in only while refraction is on (a `REFRACT` define): the
  unused march still cost SwiftShader about 15 % of a frame. `?refraction=on` or `anax3d.setRefraction(true)` turns the bend and the clipped sources
  on (`anax3d.refraction` reports `on`, `candidates`, `drawn`, `shares`; `stats.refractionPlanes` the planes drawn; `?refractionPlanes=N` caps them,
  a measurement switch). The clipped source, finished, is a stage of its own; the browser check turns refraction on to compare the bent path, the
  second bend and the clipped source with the references.
- **Evidence.** The browser check's coastline (no pixel on the coastline lighter than the land and ocean beside it) and its water comparisons with
  refraction on, before-and-after owner views, camera sweeps over the pond and the pit, frame times and the clipped source's cost per plane.

## Amendment 2026-12-17: refraction back on, by the bed trace

The page only; the server, its tiles and the look file are unchanged. This replaces the earlier amendment's "Refraction ships off" for the regions' water and
its clipped source as the regions' refraction source. The rest of that amendment stands.

- **The bed trace** (`traceBed`, `bedRay`; `view3d-water.js`, `WaterView.cs`, the GLSL). A region's water bends the view ray by Snell's law at the
  wave normal (or a pane's face) and traces it against the tile's own bed: the water's top less the depth in the water primitive's property texture
  (`64 (code / 255)^2` m), which exists where the camera cannot see. `BED_STEPS` 16 steps spaced quadratically to the deepest bed the code holds,
  `BED_REFINE` 5 bisections, the crossing interpolated; a ray close to level runs at most `BED_MAX_PATH` 512 m. The bed's colour is the tile's drape
  (the terrain's own picture) at the hit, read with the fragment's footprint grown along the path.
- **What stands on the bed.** The bent ray is also marched through the opaque depth A (`STRUCTURE_STEPS` 4, `STRUCTURE_REFINE` 2), and its hit is
  taken only where it is nearer than the bed's and stands more than `STRUCTURE_LIFT` 0.3 m above the bed there (`structureFirst`); a hit above the
  water's plane for a descending ray is never taken. Where the march is lost behind something the camera cannot see past (the pond's half-drowned
  plank), the bed's hit stands: no band and no dark copy. Colour, the path in the water and the darkening follow the one chosen hit. The reflected
  ray of total internal reflection is traced the same way.
- **The tile's edge.** A neighbour tile's textures would pass the fragment shader's sampler budget (12 of 16 in use), so where the trace leaves the
  tile before it meets the bed, the bed is read on past the edge at the edge's height and the bend's share falls to the unbent ray where that hit
  lies `EXIT_FADE` 4 m beyond the edge (`exitShare`): no line where the trace starts to leave. A parent tile is traced over its own, coarser depth
  texture and drape, as it is drawn.
- **No clipped source for the regions; the ocean unbent.** With the bed trace the regions need no clipped source, and the ocean's (the only plane
  left) cost SwiftShader about 60 ms a frame wherever the ocean is in view, past the pre-agreed budget of a quarter of a frame. So by default no
  plane is drawn (`?refractionPlanes=1` draws the ocean's, which bends the ocean through it), and the bottomless ocean shows the unbent ray: the deep
  colour, or terrain beyond through the skirts, as before. `view3d-planes.js` stays for that switch and the reflections amendment's mirror.
- **`REFRACTION_ON` is 1.** `?refraction=off` or `anax3d.setRefraction(false)` draws the unbent ray. The animation helper `lerpView` now ends at its
  end view exactly (the compass check of the browser suite failed at random: the short turn left about one start heading in ten a rounding error off
  north).
- **Evidence.** Golden vectors for the trace (a bed hit, a nearer structure, a hidden one, the edge fade, total internal reflection onto the bed),
  camera sweeps over the pond and the pit, pane 1 from below, frame times on and off.

## Amendment 2026-12-17: the glitter keeps the slope its mip level averages away

The page only, and the C# reference's `ShadeOverScene` (test-facing); the server, its tiles, the look file and 2D's E7 (`WaterSurface`) are unchanged,
and no value is added to what ships. The Cesium-era `WaterView.Shade` keeps its rule and its golden vectors until 0078.

- **The diagnosis** (the owner's Firestorm shots of region 1000,1000, `artifacts/firestorm-ref/`). The sun's direction was right: the azimuth sign,
  the quarter-degree code and the `lit` mask put the glitter where Firestorm has it. The wave pattern is close (Firestorm's waves are a little larger
  and of more contrast; `LAYERS` is shared with 2D and stays). The glitter was not: a few warm pinpricks where Firestorm shows a broad field of white
  sparkles. Two causes. The normal map is mipmapped, so a few metres away a pixel's wave normal is the average of many texels and flatter than the
  waves, and the shipped GGX alpha (about 0.006 for the dev grid's code 268) is a mirror's: only the pixels whose averaged normal happens to point
  at the sun light up (the corner view, 38 degrees down). And below 30 degrees down the rule taken from 0068,
  `normalize(normalize(wavef) + up max(dist, 32) / 32 (1 - vdu))`, flattened the normal further with distance, shrinking the sun's reflection to a
  point exactly where real water shows a long glitter path.
- **The fix** (specular anti-aliasing in the manner of Toksvig and LEAN mapping; nothing copied from a viewer). The flattening is gone: the glitter is
  `pbrPunctual` on `normalize(wavef)`. Its GGX alpha is widened by the slope variance the mip level averages away:
  `alpha' = sqrt(alpha^2 + variance)`, the variance read as Beckmann's mean squared slope. The variance comes from a table the page measures from the
  normal map it loads (`lostVariance`, `normalVariance`: per mip level L, the mean squared distance of a texel's (x, y) from its 2^L block's mean,
  what box-filtered mipmaps lose), indexed per layer by the level the GPU reads it at (`layerLod`: log2 of texels per pixel from the position's
  screen derivatives, the warp's included), linear between levels, and summed over the three layers by their squared weights and the ocean's coast
  fade (`glintVariance`). Near, nothing is lost and the shipped lobe stands; far and low, the lobe widens to the slope the waves really have, so the
  glitter is a path of the sun's width plus the waves', and its brightness spreads instead of vanishing.
- **The `lit` mask stays**: the widened glitter is multiplied by the lit share as before, so a shadow is a gap in it (the golden `shading` cases and
  a C# test hold a shadow at exactly no glitter).
- **`anax3d.setWater('glint')`** draws the glitter (red its brightest channel, green the lit share, blue how far the lobe was widened);
  `anax3d.water.glintVariance` reports the table.
- **Brighter than an exact average.** The viewer's per-texel clamp (10) throws away most of a mirror-sharp lobe's light, which the widened lobe does
  not: against a supersampled average of the clamped texels the widened glitter is about as wide but several times brighter at low sun (measured).
  The owner's Firestorm shot, the reference, shows that brighter field, so the page keeps it.
- **What a shipped value would add.** None was needed. The glitter's colour is the shipped sunlit colour, warmer at the lobe's edges than Firestorm's
  white; a shipped sparkle gain or tint would let a look set it, and is not proposed.
- **Evidence.** Golden vectors `glint` (the tables of a seeded map and of the shipped normal map, 24 mip levels, 32 widened surface cases) and the
  `scene` set regenerated; before and after shots beside Firestorm's and frame times.

## Amendment 2026-12-17: reflections from a planar mirror, chosen by a quality ladder

The page only; the server, its tiles, the look file and the C# reference are unchanged, and no value is added to what ships. The surface's sky
reflection stays where nothing stands above the water.

- **The mirror** (`view3d-planes.js` with `mirror`, `keep: 'above'`). For each chosen water plane the opaque scene is drawn again from the eye
  reflected about the plane (its axes the eye's reflected with right reversed, so it stays a rotation and faces are culled as usual), clipped to
  what lies above the plane, into a colour target cleared to transparent black (alpha is coverage) with a depth texture. Shipped tiles only, as
  the main view loaded them; no coarser level of detail (below).
- **The read** (`mirrorAt`, GLSL). The water point's texel in the mirror (where flat water reflects it) gives the reach of the reflected ray from
  the mirror's depth; the point that far along the reflected ray about the wave normal is read (one reprojection step, so the reflection is
  offset by the waves). It replaces the sky in the surface's radiance by its coverage, before the Fresnel weighting the sky already had, so
  terrain and objects both block the sky and appear in it. The reflected stretch from the water to what it reached is hazed with one piece of the
  haze pass's own scattering in the water's look box, clipped at the box top. A pane reads the mirror of its water for the direction alone
  where its reflected ray climbs (in practice the meniscus), else the sky. The ocean reads the ocean's mirror.
- **Which planes.** The ocean first while it draws, then the other water height covering most of the view (by solid-angle share); only planes the
  eye is above. A region's water at the ocean's height shares the ocean's mirror; regions at further heights reflect the sky.
- **The quality ladder** (`view3d-reflect.js`): `best` (full resolution, the ocean and one other height), `full` (half resolution, the same),
  `reduced` (quarter resolution, the ocean alone), `off` (the sky alone). Unpinned, it starts at `off` and steps from the interval between drawn
  frames: down a tier after 3 slow frames in a row (over 33.3 ms), moving or not; up a tier only when the camera has been still for 500 ms and 4
  fresh frames average under 20 ms, never on the frame after a change (it compiles); a tier that failed is retried after 2 s, doubling to 64 s, and
  the wait resets once a trial holds. `?reflections=` or `anax3d.setReflections` pins it; the tests pin it. `off` releases the mirror's targets.
- **No screen-space reflections**; [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md)'s gate may ask for them.
- **Departures.** No coarser tile level of detail: 3DTilesRendererJS selects one set of tiles for all cameras, so a second selection for the
  mirror would mean a second tileset; the mirror draws what the main view loaded, and terrain outside the main frustum (behind the camera) is
  absent from it. The reflected sky itself is not hazed, as before.
- **Evidence.** Node golden vectors for the ladder (climb, hysteresis, backoff, pinning) and the mirror's geometry; the browser check's block
  reflected at the projection of its mirror image at `best` and `full` and not at `reduced` or `off`, and GL memory back to its baseline; shots
  per tier of the raised pool in 1010,1000, the pond in 1021,1001 and a coast, camera sweeps, and frame costs per tier.

## Amendment 2026-12-17: one bloom, a glitter that conserves light, a seam without the sun, no line at wall edges

The page only; the server, its tiles, the look file, 2D's E7 and the C# reference (`WaterView.Shade` and `ShadeOverScene` with their golden vectors)
are unchanged, and no value is added to what ships.

- **Why the bloom differed** (owner 2026-12-17: the open ocean's compact disc with a hot centre is right, the wide diffuse bloom near land and on
  region water is not). The glitter read the wave normal after the coast fade: the open sea keeps `FAR_RIPPLE` (0.35) of the layers' slope, the
  coast and region water keep all of it. With about 2.9 times the slope, the near-land lobe was about 2.9 times wider and about 8 times dimmer at
  its peak, so it had no hot centre. Pinning the coast's glitter slope to 0.35 alone turned its bloom into the open ocean's. The normal-map scale,
  mip level and the shading path were the same for both.
- **The fix.** The glitter reads every water's layers with the open sea's share of their slope (`GLINT_SLOPE`, equal to `FAR_RIPPLE`), the
  layers as they are before the coast fade, on the ocean too (the fade still shapes the sky reflection, refraction and fog), so the open
  sea's glitter is unchanged in shape. Its lobe is widened by the variance lost at
  that slope, as the glitter amendment says. The sparkle field near land and on region water is now as compact as the open sea's.
- **Light conserved.** The glitter amendment's widened lobe was several times brighter than the clamped glitter it stands for: the base reflectance the look
  ships is large, so most of a sharp lobe's light is lost to the per-texel clamp (10), which a wide lobe escapes. Now, per channel, the glitter
  computes the light the sharp lobe keeps under the clamp (in slope space a lobe `k · D` carries `k`; once its peak passes the clamp `C` it keeps
  `pi a^2 C (2 q - 1)`, `q = sqrt(k / (pi a^2 C))`) and gives the widened lobe an amplitude that carries the same (`glintGain`: the light itself
  where the widened lobe stays under the clamp, else the amplitude whose clamped lobe keeps it). The masking term stays the sharp lobe's. The
  widening stays, the boost is gone. Node vectors hold it within 10 % of a supersample of the unwidened clamped glitter over a seeded normal map
  (two slopes, three sun heights, mip levels 1 to 3). Rendered at 4 times the resolution and box-filtered down, the page's glitter is 11 % and 7 %
  above its supersample over the lobe at 600 m and 150 m. That figure is not the conservation test: the 4x render is itself widened (two mip levels
  less) and clipped at display white.
- **The seam without the sun.** `?water=nosun` (`setWater('nosun')`, the pass's `u_sun` at 0) drops the glitter and the pane's glint and
  changes nothing else. It is a measurement switch: `measure-3d.mjs --seam` loads the page with it. **The water seam still fails** (2.94, 2.96
  and 3.11 against Cesium's 0.266, 0.680 and 0.518). The 2D tile bakes E7's straight-down glitter (sparse sparkles), which the switch takes off
  the page only. It is open for the owner, with the runs that ruled out the haze, refraction and the silhouette handling.
- **The line at underwater wall edges.** A pixel the opaque pass covered only in part (the multisampled target A is cleared to the background at
  alpha 0, so its resolve mixes the background in, alpha the covered share) was shaded as either all wall or all nothing. Where the resolved depth
  was the clear value, the ocean showed the raw, unshaded wall (a dark dotted line). Where it was the wall, the background's colour leaked through
  the water. Now such a pixel takes the nearest neighbouring depth behind the water (`silhouetteDepth`), un-mixes the background from the colour
  (`coveredColour`), shades the covered share through its path and the rest as deep water, and blends the two by alpha. The 2026-12-16 amendment's
  coast fix (the ocean filling a silhouette's uncovered share) is unchanged. The walls themselves (ADR 0077) are unchanged.
- **Consequences.** The broad sparkle field near land (the glitter amendment's corner view, closer to Firestorm's) is narrower and dimmer; the open ocean's bloom is
  smaller at the same sun (its half-power radius at 600 m from 212 to 125 px). The owner's target was the open sea's look, so both are accepted.
- **Evidence.** The Node vectors above; the browser check holds the pixels along the wall's bottom edge between the path's colour and the deep one
  (they were left out since ADR 0077); before and after shots of the open ocean and the coast at 600 m, the glint diagnostic, a low sun-facing view, the
  supersample comparison, and the slab and pit walls.

## Amendment 2026-12-17: the reflected leg hazed, mirrors for the panes, the mirrors' tiles

The page only; the server, its tiles, the look file, the 2D output and the C# reference are unchanged, and no value is added to what ships. Owner
2026-12-17: "water reflections look amazing"; what the reflections amendment drew is kept.

- **The reflected leg's haze.** Light reflected by the water travels two legs: from what it reflects to the water, then from the water to the eye.
  The haze pass (ADR 0064) hazes the second, which ends at the water's depth. The first is now hazed by the water shader with the haze pass's own
  walk (`legWalk`, GLSL; `legPieces` of `view3d-aerial.js`, the same `boxStretches` as `pathPieces`) started at the water point along the reflected
  ray: the region columns, their fog boxes (floor to water plus reach), parcel-split cells and the void's box, Beer-Lambert per box, the glow
  term with the mirror camera's view direction (`legEyeDir`: the reflected ray as the eye reflected about the plane sees it). The walk is cut at
  the mirror's distance: the pieces before the cut haze what the mirror shows, all of them haze the reflected sky. So a far reflected shore fades
  as the real one does when seen from the water, a fog box between the water and what it reflects fogs the reflection, and no stretch is hazed
  twice. The reflections amendment's single piece in the water's own box is gone. The leg is hazed only while the haze pass hazes: the walk is compiled in (the `LEGS`
  define) only then, not with `?aerial=off` or a haze diagnostic, because SwiftShader pays for the walk's code on every water fragment even where a
  uniform skips it. Consecutive pieces of one look are taken as one, and a leg outside the listed regions' rectangle heading away crosses the void's
  box in one stretch (`legAway`, `regionRect`): the same light, at a fraction of the cost. The meniscus takes its face's leg (one walk a fragment).
- **Mirrors for the panes.** On `best` and `full` (`TIER_SETTINGS.panes`, `PANE_SLOTS` 2), each vertical plane of a pane side the eye is outside
  of (by 5 cm) gets a mirror: the mirror of the reflections amendment with the plane x = c or y = c in place of the water plane (`view3d-planes.js`; the camera reflected
  across that axis, right reversed, the scene clipped to the side the pane faces, 5 cm off its plane so the wall under the pane is not mirrored,
  and with the ocean drawn also to what lies above the ocean: no mirror draws the ocean's pass, so what it hides, the region walls hanging under it,
  would show as dark slabs; `clipPlanes`, the skirt shader's second plane `u_clipUnder`).
  The planes come from the pane meshes themselves (`panePlanesOf`, facing away from their water's middle), ranked by their share of the view; a
  box seen from outside shows at most two sides, so two slots. Both are drawn side by side into one target at the tier's scale (one pair of
  samplers for the pane shader, which is near WebGL's limit). The pane reads its plane's slot exactly where its reflection lies (the face is the
  mirror's plane), and the meniscus along its own reflected ray. Without a pane mirror (lower tiers, a plane past the two, the eye inside) a pane
  reflects the hazed sky, or reads its water's mirror for the direction as in the reflections amendment. A pane seen from inside or below keeps its total internal
  reflection.
- **What stands behind the eye.** The mirrors' cameras are also given to the tile renderer (`createTileset().update`'s mirror cameras, at the mirror's
  picture size): a tile one of them sees is loaded and shown, so a mirror shows terrain behind the camera, which a pane's mirror mostly sees. The reflections amendment's
  departure (the mirror drew only what the main view loaded) is withdrawn. 3DTilesRendererJS takes several cameras in one selection, so no second
  tileset is needed; the main pass culls the extra tiles by its own frustum. The cameras given are copies whose projection is made again with the
  ordinary depth convention: the renderer turns a camera's projection to reversed depth as it draws, a flag three.js's `copy` does not carry, and
  the tile renderer builds each frustum by that flag, so a copied reversed projection culled every tile only a mirror sees.
- **Cost.** SwiftShader, three passes: `full` over `off` is +6 to +17 % with the haze, against 0073's +4 to +18 % and a stop line of
  twice that, so the pane mirrors ship on `best` and `full` (the fallback, `best` only, was not needed). The reflected leg's haze is outside the
  tiers. It costs SwiftShader +24 to +38 % of the frame wherever the haze is on and nothing with it off. It has not been measured on a GPU.
- **Evidence.** Node vectors: the leg equals the haze pass's walk from the water point (near pieces to the cut, near and far the whole), each metre
  hazed once over the two legs, a fog box between fogs the reflection, `legEyeDir`, the pane mirror camera against the built camera, a box's pane
  planes and their ranking. Browser check: the `'legs'` diagnostic at the reflected block and beside it against `legPieces` and `along` within 3
  levels (after `apply` over the eye's own leg, as the haze pass hazes the diagnostic too); the fixture's west pane reflects a block behind the eye
  on `best` and `full`, whose tile is shown for the mirror alone, and nothing on `reduced` and `off`, where that tile is not shown.

## Amendment 2026-12-17: submerged structures in the trace, the ocean bent near land, the leg through a pane hazed

The page only; the server, its tiles, the look file, the 2D output and the C# reference are unchanged. Owner 2026-12-17: the bed trace fixed the
off-screen bed, but submerged structures still came through the bent ray by the refraction amendment's screen-space march and broke up in motion (the pond's posts into
blue shards, the pink cube's edges into red streaks).

- **The structure field** (the first route considered; no vendored code). Per water plane in view (nearest first, at most `FIELD_PLANES` 3 a frame) the
  page draws the tiles' structure meshes (every mesh `prepareModel` does not mark as terrain, water, pane, skirt or wall; also on camera layer
  `STRUCTURE_LAYER` 2) with two orthographic cameras over the plane's water in view: down from the plane, writing the colour the opaque pass draws
  (material colour, picture and vertex colours, display values) and the top's height under the plane, and up from `FIELD_DEPTH` 80 m under it,
  writing the bottom's. Where the camera at the plane first sees a back face it is inside the solid, so the column reaches the plane: a post
  standing out of the water is cut there. Each target holds two squares of 1024 texels side by side: a fine one ahead of the eye (its texel the
  least power of two of metres over two pixels' footprint at the eye's height above the plane, at least 1/32 m) and a coarse one over the plane's
  water in view (within 256 m of the eye). Texels are powers of two of metres and squares start on whole texels, with hysteresis, so the field does
  not shimmer as the camera moves.
- **The trace.** The bent ray (and the totally reflected one) is traced through the field to the bed's hit, the nearer winning
  (`traceField`): `FIELD_STEPS` 32 linear steps over its stretch inside the submerged structures' bounding box, the first step inside a column
  refined by `FIELD_REFINE` 6 bisections. A hit whose last point outside lies above the top (below the bottom) of the column entered, less one
  texel, is through the top (bottom) and takes the column's colour; else through a side, which takes the colour shaded in linear light by
  `(SIDE_AMBIENT + (1 - SIDE_AMBIENT) max(n.l, 0)) / (SIDE_AMBIENT + (1 - SIDE_AMBIENT) max(l.z, 0))` (at most 2; `SIDE_AMBIENT` 0.4, a design
  choice, not a viewer constant), its normal from the first moment of what the field holds at the hit's height over the 5 x 5 texels around it
  (`FIELD_NORMAL_REACH` 2): a slanted or round side drawn in texel steps is shaded by its run. The refraction amendment's screen-space march for structures, its
  `structureFirst` rule and constants are gone from the shader; the JS mirror keeps them for the C# golden vectors (no field). The field's code is
  compiled into a material only while its plane has a field (the `FIELD` define; three.js keeps both programs), because SwiftShader pays for
  code on every fragment even where a uniform skips it.
- **The ocean bends near land.** Without a clipped source the ocean marches its bent ray through the scene within `OCEAN_BEND_NEAR` 32 m of a
  region, fading out by `OCEAN_BEND_FAR` 64 m (`oceanBendShare`), so what is seen through it beside a region (the region's walls and what lies
  past them) lines up with the bent region water. Farther out it is unbent: nothing lies under it there, and the march over all the near-land ocean
  (256 m) cost the pit's view a fifth of its frame on SwiftShader. `?refractionPlanes=1` still bends it everywhere through its clipped source.
- **The leg through a pane, hazed** (owner-approved addition). Where a pane's view ray leaves the water into the air (through the top after the
  second bend, or through another pane), the leg beyond, from where it leaves to what it meets or the sky, is hazed by the reflected-leg amendment's walk from there
  (`legWalk`, `legHazed`) with the eye's own view of its direction; the haze pass hazes the eye's stretch to the water, so each metre is hazed
  once (`followWater`'s `air` gives the leg). The pane's one walk runs in a loop a second time only there (`WALKS`). The surfaces and the ocean keep
  the reflected-leg amendment's single walk: the same loop cost them a tenth of the frame on SwiftShader wherever the haze is on, and a surface's ray seldom leaves its
  water into the air.
- **Cost and evidence**: Node vectors: the field's squares, the trace against analytic
  blocks (top, side, bottom, a post thinner than the coarse texel met in the fine square, a tilted top not taken for walls, the moment normal of a
  slanted wall), the bent ray taking a structure behind what the screen shows, the ocean's bend share, the leg in the air meeting the water's
  stretches end to end. Browser check: a submerged block's field and its image through the water, whole and steady as the camera moves.

## Amendment 2026-12-18: submerged structures refract whole

The page only; the server, its tiles, the 2D output and the C# reference are unchanged. Owner 2026-12-18: the cube at 1020,1010 (6 m, its top
6.5 m under the surface) and every similar one is "shredded" by refraction (from above an open, hollow red box; close and low a ragged sheet with a
hole), and the underside of the pier's plank (1 m thick, straddling the surface) is cut. Three causes, found on the development grid's output:

- **The field held an open box as a sheet.** The renderer cuts away what lies under the terrain, so a box standing in the bed keeps no bottom face
  where the ground covers it (the cube's glb has wall stubs and a partial cap at the bed, and a hole across most of its middle). Looking up from
  below, the first version's bottom camera saw through that hole to the top's underside and stored it as the bottom: the field read back top 13.5 m and bottom
  13.5 m across the middle of the cube, a column of no thickness, which the trace passed through to the bed (the hollow box). **Fix:** as the top
  pass already does for a column reaching the plane, a back face seen first from below means the solid is open underneath, and the column reaches
  down to the field's floor (`FIELD_DEPTH` under the plane; the bed ends the trace first). The bottom target is cleared to that floor, so a texel
  with a top but nothing seen below it is a column too, and a texel is empty exactly where it has no top. A masked material (a plant's leaves) is a
  sheet, not a solid's skin: either face is its surface, in both passes.
- **Even steps passed through thin columns.** The first version sampled the ray at 32 even steps over its stretch to the bed (about half a metre each at the
  pond) and refined the first sample inside a column: a column thinner than a step along the ray, such as the plank's half metre under the surface,
  or a sheet, was met only where a sample happened to land in it (the JS reference met 23 of the 44 rays in a metre of water before the plank's end
  that meet it). **Fix:** the trace walks the field's texels (a grid walk, Amanatides and Woo), each texel's column a box the ray is intersected
  with exactly: its entry through the top or bottom plane, or through the texel's side (a side within one texel of the top or bottom is still a top
  or bottom, as the first version's rule kept a tilted top's centimetre steps from reading as walls). The walk skips empty space by coarse cells of
  `FIELD_COARSE` 16 x 16 texels holding their texels' highest top and lowest bottom (a third, 128 x 64 half-float RG target per plane, drawn from
  the two fine targets after them) and walks a cell's texels only where the ray's heights across the cell meet the cell's; `FIELD_CELLS` 160 bounds
  the cells a square's stretch walks (the trace gives up past it: the bed shows). The fine square is walked where the ray is over it, the coarse
  square before and after. `FIELD_STEPS` and `FIELD_REFINE` are gone.
- **A field for a plane no water lies on.** A water mesh can hold surfaces at several heights (a parent tile merges its children's water; on the
  development grid the levels 6 to 8 tiles over 1020,1010 hold one water mesh spanning 20 to 40 m), and the first version took the middle of its box's heights for its plane
  (30 m) and drew the field there. **Fix:** a mesh's planes are its vertices' heights by plane key (`surfacePlanes`), the largest by area its plane
  (the field's and the mirror's), its water box that surface's; a field serves only water at its own plane (`FIELD_PLANE_TOLERANCE` 0.05 m,
  `fieldFor`), so a mesh's other surfaces trace the bed alone.

The first version's gains are kept: the off-screen bed, the ocean's bend near land, no dashed line, the pane's haze. Cost and evidence:
Node vectors: the grid walk, a slab straddling the surface met by exactly the rays that
meet it (its end and its long side), a wall one texel thin and a sheet met at every slant, the coarse cells and their skipping, the plane gate, a
merged water mesh's planes, the passes' back-face rules. Browser check: a 6 m cube cut at the bed (no bottom face) and a slab straddling the
surface in the fixture's water, from above and from low angles, with refraction on and off: what each changes covers at least 90 % of the pixels
whose bent (or straight) ray meets its part under the water, with few others, and the cube is one piece without holes.

## Amendment 2026-12-18: a submerged side shows its own colour

The page only; the server, its tiles, the 2D output and the C# reference are unchanged. Owner 2026-12-18, after the whole-refraction fix: the sunken cube at 1020,1010
is solid, but with refraction on three of its four sides are "painted with black/dark streaks" (broad dark bands, diagonal across the sides).

- **Cause.** The field holds per texel the colour seen from above, and the first version coloured a side hit with its column's colour shaded by the side's facing
  (`structureShade`). The cube's walls lean out by a hair, so the top camera sees a sliver of each wall along the top's edge: the edge texels hold the
  wall's own colour (its baked side light, dark) and a height part way down it (read back: 10.98, 11.96 and 12.9 m against the top's 13.49 m, colour
  0.34, 0.10, 0.04 against the top's 0.65, 0.20, 0.08). A side ray coming in under that height met the edge texel and took the wall's dark colour
  shaded once more; one coming in over it passed over the edge texel into the next and took the top's pink. The height varies along each wall, so
  the boundary between the two runs diagonally across the side (the bands), bent by the waves. Even without the sliver, the top's colour shaded by
  the facing is not the side's: ADR 0063 bakes each face's sun, sky, local lights and traced shadows into its texture, which `structureShade` cannot
  reproduce (the sides showed pink where with refraction off they are dark red). The walk met every side (a diagnostic colouring showed every side
  pixel a side hit with the right normal); the colour was the fault.
- **Fix.** A side hit takes the colour the opaque pass drew at its own point: a side hit is a point of a face that faces the eye (the bent ray
  reached it from the eye's side), so the opaque pass has mostly drawn that very point. The hit is projected to the screen; where the opaque depth at
  its pixel lies within `sideTolerance` of the hit's view depth (the march's thickness at that depth, or `SIDE_SEEN_TEXELS` 2 texels across the face
  at its slant, the slant at least `SIDE_SEEN_SLANT` 0.25) and the pixel is wholly covered, that pixel's colour is the side's (`sideSeen` of
  `view3d-water.js`, `fieldColour` of the shader; no new sampler). Elsewhere (off the screen, hidden from the eye by something above the water, a
  silhouette pixel) the column's colour shaded by the facing stands, as before. The geometry is still the field's alone; only a side's colour is read
  from the screen, and only where the screen shows the same point. Tops keep the field's colour (exact from above).
- **Rejected:** leaving out a wall's edge-on fragments in the field's passes (a face steeper than about 87 degrees). Tried: with the sliver gone, the
  top camera at the edge texel saw the open box's bottom cap from above (a back face), and the rule of a back face seen first made a column up to the
  plane: walls standing out of the water. The sliver is a real, if thin, view of the wall from above; its texel stays.

The earlier gains and checks are kept. Evidence: Node
vectors: the whole-refraction bands reproduced (a side ray under a sliver's height meets the sliver's texel and colour, one over it the top's), `sideSeen` and
`sideTolerance`, the shader's lookup. Browser check: the whole-refraction cube again with each face its own colour (the sides darker than the top) and its
walls leaning 3 cm (the fixture's field shows the sliver: edge texels at 11.63 m with the wall's colour), orbited from the four diagonals: each
side it shows is within 12 (of 255, per channel) of its mean colour with refraction off, and no more than 12 of its pixels are darker than off's
darkest by 24; against the page before every side failed (26 to 35 apart), and with the fix they are 6 to 9 apart (the remaining difference is the
water's fog over the bent path, which is shorter).

## Amendment 2026-12-20 (ADR 0087): bed caustics in the pass

The design and its evidence are [0087](0087-underwater-sunlight.md)'s ("Bed caustics"); what changes in this page's pass:

- **The normal map becomes a texture array while caustics are drawn.** Layer 0 is the normal map (its mips the GPU's, as the 2D texture's), layer 1
  the caustic layer the page derives from it at load (`causticTexture`; its levels uploaded as computed). With `CAUSTICS` defined (its value the
  tier; 1, `gain`, the only one) `u_normal` is a `sampler2DArray` in every shader of the pass, the oceans' too (they share the uniform), and the waves
  read layer 0 through `W_NORMAL` and `W_NORMAL_GRAD`: the sampler count is unchanged. Without it (`?caustics=off`, `anax3d.setCaustics(false)`, or
  no caustic layer) the shaders and the 2D map are those before this amendment.
- **At a bed hit** of a surface's or a pane's bent ray (also the totally reflected ray's and the edge fade's, by its share) the light through the
  water is multiplied by `1 + (k' - 1) f`: one more fetch of the property texture (its blue channel, the bed's sun share) and three reads of the
  caustic layer at their levels of detail.
- **B's alpha**, which nothing read, marks a region water fragment while caustics are drawn: 253 with a bed hit, 254 without (`readWaterMarks`;
  `anax3d.caustics.bedShare`).
- **Mode 6** (`setWater('caustic')`): red `k' / 4`, green `f`, blue the fade.

## Amendment 2026-12-20 (ADR 0087): caustic tiers on the ladder, and the address follows the camera

The design and its evidence are [0087](0087-underwater-sunlight.md)'s ("Bed caustics as photon-traced line networks"); what changes here:

- **The array has 13 layers.** Layer 0 is still the normal map; layers 1 to 12 are the per-layer photon patterns, three wave layers by four depth
  brackets (`causticArrayLayer`), each texel two neighbouring depth slices in 16 bits apiece, their box-filtered mips uploaded by the page
  (`causticTexture(THREE, renderer, rgb, size, patterns)`). The page traces them in the background after the normal map loads and hands them over
  with `setCausticArray`; until then, and with `setCausticArray(null)`, no caustics are drawn and the shaders are those without `CAUSTICS`. The
  the earlier caustic layer is gone; the sampler count is unchanged.
- **The tier follows the reflection ladder** (`setCausticLadder`, called whenever the ladder moves or is pinned): `best` and `full` draw `layers`
  (`CAUSTICS` 1, three array reads at a bed hit), `reduced` draws `fine` (2, the finest layer's one read), `off` draws `procedural` (3, no read).
  `?caustics=` and `anax3d.setCaustics` take `auto` (or `true`, `on`: follow the ladder), a tier's name to pin it, or `off` (none); the earlier tier
  `gain` is refused. A change of tier recompiles the pass's shaders, as a change of the reflection tier already does. `anax3d.caustics` reports
  the tier drawn, the switch (`requested`), the ladder's tier, whether the patterns are in place (`layer`), their build time and the traced look.
- **The address follows the camera.** The 3D page's address carries the view's pose (`z`, `heading`, `pitch` beside `x`, `y`, `zoom`;
  `destination.js` `viewFragment`, `readViewFragment`), written with `history.replaceState` 400 ms after a camera movement settles or
  `anax3d.setView`, and after a reload restores the pose the tab kept (never at the arrival view, never at the ground's adjustment), so a reload or a shared link opens the same view. An address with
  a pose and no preset restores that pose exactly (`hasPose`, `fromFragmentView`); one without keeps the old framing from `x`, `y` and `zoom`.

## Amendment 2026-12-20 (ADR 0087): caustics on the structures the water shows

The design, the route decision and the evidence are [0087](0087-underwater-sunlight.md)'s ("Caustics on structures and plants"); what changes here:

- **The structure field's top pass applies the gain.** The tops the bent ray hits are drawn by the field with its own override material; its fragment
  shader now includes the shared caustic chunk (`STRUCTURE_CAUSTIC_GLSL` of `view3d-structure-caustics.js`, itself assembled from the water shader's own
  `LOOK_GLSL`, `CAUSTIC_GAIN_GLSL` and `DISPLAY_GLSL`) and multiplies a submerged texel's colour by `1 + (k' - 1) f`, `f` the content's sun page (or a
  plant's light split), at the texel's footprint. **No channel is added to the field and the water shader is not changed**: its text is byte-identical,
  and no sampler is added to it. A side keeps taking the colour the opaque pass drew, which carries the gain from the structure materials'
  patch. The field's `bind` hands its top material the content's sun page; the pass shares the water pass's uniform objects (`caustics.uniforms`), so
  one write per frame serves both.
- **Defines follow the tier.** `CAUSTICS` is defined on the patched structure materials and the field's top material only while the water pass draws a
  tier (`water.onCaustics`); with `?caustics=off` or before the patterns are traced every program is the one it was. A content with no sun page and a
  dry content are never patched.

## Amendment 2026-12-21: water deeper than 64 m

The owner's regions with water at 255 m over ground at 4 to 16 m showed a false floor about 64 m under the surface, and black through the panes below it.
The depth code of [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md) reaches 64 m, so every texel there was saturated, and since the refraction amendment the page traced that code as the bed itself.

- **A tile states its own depth range.** A region whose deepest bed lies more than 64 m under its water codes its depths over that depth, `d = range
  (code / 255)^2` (the code stays quadratic), and the file says so: `extras.anaximander.depthRange` on the water primitive, metres, rounded up to 1/64 m so
  the deepest bed is the last code and the number is exact in single precision, at most 4096. The range comes from the 256 x 256 height samples
  (`DepthRangeOf`), which the drape's codes, the file and the reuse key all read. A field of `extras` rather than the property texture's own `scale`:
  that scale is linear, and the code is not. A tile no deeper than 64 m states nothing and keeps its bytes and its name.
- **A deep region is drawn again.** The range is a term of the reuse key of a region deeper than 64 m, and of no other, so its old tile is not reused.
- **A parent holds its children in one range**, the largest stated: a child's codes are recoded before they are scaled into its quadrant (the green and
  blue channels are untouched), and a parent of children that state none is composed as before. Where a child states none and has a saturated code
  (an old deep tile not yet drawn again) the parent states none either, and its deeper beds saturate, so nothing takes 64 m for that child's bed.
- **A saturated code without a range is of unknown depth**, not 64 m (`UnknownDepth`, far under every bed). Where the bent ray ends over it the page
  draws the unbent ray, exactly as with refraction off: whole, with no bend at the top plane and without asking the structure field, since half of a
  structure bent and half not would show a seam at 64 m. A ray that meets a bed the code does hold is bent as before. So a render published before this
  change shows the true floor and what stands on it at once, unbent, and bends once it is drawn again.
- **The trace** takes `BED_STEPS` x sqrt(range / 64) steps (32 at 256 m, at most `BED_MOST_STEPS` 64) and runs at most `BED_MAX_PATH` x range / 64: a
  compromise between the steps' length and their cost. To 64 m both are what they were. At 251 m a rolling bed is met within 1.6 m of its true height,
  of which half a code at the bottom is 1 m.
- **The structure field** reaches the deepest stated range of its plane's tiles in view plus the 16 m it always kept (`fieldDepth`), and stays 80 m where
  none is deeper. Its heights are half floats, exact to 1/8 m between 128 and 256 m under the plane and 1/4 m to 512 m; the orthographic depth
  buffer has 24 bits, far finer.
- **Two of the field's rules are narrowed in a field deeper than 80 m only.** The submerged-structures amendment takes a back face seen first from above for a post cut by the plane,
  and the whole-refraction amendment one seen first from below for a solid open at the bed. The owner's parent tiles hold open pieces (their clustering leaves some), and in a
  267 m field each became a pole up to 200 m tall. There, a mesh that does not itself reach the plane holds no cut post (`reachesPlane`; replaced by a rule for each texel, amendment 2026-12-22), and an
  open underside is a column to the floor only within 80 m of it. An 80 m field keeps both rules for everything, so water of 64 m or less is drawn as it was,
  unless deeper water in view stands at the same height and so shares its field.
- **What is given up.** A bed between 63.75 and 64 m deep has the last code without a range and cannot be told from an old deep tile: it is drawn unbent,
  and a parent with such a child states no range. In a parent of a shallow and a deep region the shallow bed's codes are coarser (0.4 m a step at 10 m
  in a 250 m range, 0.2 m in 64). At 245 m a code is 1.9 m, so what stands less than about a metre over so deep a bed may be hidden by it.
- **Evidence** (synthetic fixtures and the owner's published render, headless Chrome on SwiftShader). Four shallow regions, one of them exactly 64 m
  deep, and their parents to zoom 3 get the same content-hashed names as from commit 0bf190c6, and dry, 11 m and 64 m regions the same reuse keys; the
  245 m region's name and key differ. The browser check's fixture shows the bed 245 m down and a block 225 m down at the reference's path lengths, and the
  same tile without a range equal to refraction off in every pixel. The owner's reported view of the published render, on against off: no pixel differs
  by more than 1 of 255. A re-render was not made: its look was checked on a copy of that render whose property images were worked out again from the
  tiles' own terrain.

## Amendment 2026-12-22: the water plane cuts what goes on through it, texel by texel

The page only; the server, its tiles, the water shader, the 2D output and the C# reference are unchanged. Owner 2026-12-22: at Lantern Deep (1000,988; water at
255 m, bed at 4 to 16 m) refraction drew hundreds of dark poles from small submerged pieces up to the surface.

- **Cause.** The field's top pass takes a back face seen first from above for the inside of a solid the plane cuts, and puts the column's top at the plane.
  The amendment of 2026-12-21 asked whether the face's mesh reaches the plane; a region's builds are one mesh, and a platform there tops out at 258 m,
  so every open or inside-out piece in the region became a pole. In a field of 80 m the rule held for every mesh, and shallow water had the same poles
  (Evensong Lagoon, 986,987: 0.5 to 16 m tall over its corals).
- **The rule.** The plane cuts a texel's column only if a solid is open at the plane from both sides: the first face down is a back face, as before, and
  looking up from the plane the nearest face is a back face too, or more back faces than front ones lie over the plane (`cutByPlane`; the second for a
  post that ends inside its deck, whose underside comes first). Any other back face is an open or inside-out piece and keeps its own height. It holds at
  every depth and in both squares. The look up starts `FIELD_FLUSH` 0.01 m under the plane, so a slab flush with the water is still cut. A masked material
  (leaves) is a sheet, as before, and counts for nothing over the plane.
- **The mirror rule.** A back face seen first from below still makes a column to the field's floor within 80 m of it (the whole-refraction amendment's box cut by the ground),
  but not where the texel's top is itself such a piece: an inside-out box ended at the bed and now ends at its own underside. The top pass marks those
  texels in a second attachment, one byte each.
- **The pass over the plane** (`anax-field-over`, the one new program) draws the structures once more for each square, looking up, with blending and no depth
  test: the nearest back and front face as `1 / (1 + z)` by maximum, their count by sum, into one half-float RGBA target shared by the planes. It is
  skipped where no structure's box in the squares holds the plane's height. So a square whose water a build crosses costs three passes over its
  structures where it cost two; one whose builds stay under water costs what it did.
- **Rejected.** Asking the mesh (above). The nearest face alone, which loses a post that ends in its deck, and the count alone, which loses a post under a
  thing open at the top. Asking also that the faces under the plane add up to a solid: a hull over a box the ground cuts adds up to none.
- **What changes in shallow water.** Only what was a pole. A hull of one skin, open to the sky, seen from inside through its back faces, was taken for a
  solid and is now that skin at its own height. The views compared below show none.
- **What is not changed.** A texel still holds one column, from the lowest underside to the highest top: a platform over a build on the bed fills the water
  between them, which shows as a curtain under Lantern Deep's platform (changed by the next amendment). A post with vertical walls and no underside left at all has no face to
  see from above and is not in the field, as before; the showcase seems to have some (at 1004,998).
- **Evidence.** Node vectors for the rule. Browser check: one mesh with a post, a post ending in its deck, a post the ground cuts, a flush slab, an open
  piece, an inside-out box and one under a box in the air, in water 10 m and 245 m deep: the field's columns in both squares, each piece's pixels by its bent
  rays, and no pixel beside them (13,486 and 43,655 before). Showcase, on the GPU: of
  983,040 pixels, seven views of five shallow regions with posts, quays and hulls at the waterline differ from before by more than 1 of 255 in 0 to 27, and
  in 266, faintly, at 997,1000 (five texels of open pieces about 2 m down); the lagoon loses its poles and keeps its pier and wreck.

## Amendment 2026-12-22 (second): two solids a texel, so that what floats is not joined to what it floats over

The page only; the server, its tiles, the 2D output and the C# reference (which has no structure field) are unchanged. Owner 2026-12-22: refraction draws a
streak between two things over one another: a fish on a pole over a coral (Evensong Lagoon, 986,987), curtains and poles from Lantern Deep's platform and
lamps down to the city about 240 m below (1000,988).

- **Cause.** A texel of the structure field held one span, from the lowest underside to the highest top (the amendment above left it so).
- **The rule.** A texel holds up to two solids, with the tallest stretch of open water of its column between them; each has its top, its underside and its
  colour. The tallest and not the first from above: a gap of a few centimetres in a build would use up the first, and leave the streak. A stretch under
  `FIELD_GAP` 0.25 m is not kept.
- **Finding the water** (`gapIn`, `opensAt`). At `FIELD_SAMPLES` 15 heights, evenly down the column, one draw of the structures adds up the front faces
  over the height less the back ones: how many solids hold it. The count from below is that less the whole column's. A height is open water where the two
  do not agree that something holds it, so a solid with others inside it is not hollow; of those heights the ones with the least count are taken, since an
  open sheet somewhere above shifts it; the longest run of them is the stretch. Then the structures are drawn down from a height in it, which gives the lower solid's
  top and colour, and up from it, which gives the upper's underside, both exactly. It is kept if the faces met are an underside over a top; two of a kind
  (an open or inside-out piece) are believed where nothing is said to hold the height. A stretch shorter than a fifteenth of the column may be missed, and is then filled as before.
  Against the exact faces of the showcase's builds, 16 such heights found 99.8 % of the metres of this water in four shallow squares, nearly all at the
  lagoon, and 96 % in Lantern Deep.
- **What stays.** The rule for what the plane cuts, the posts that break the surface, sheets and open pieces at their own height. A solid open underneath still
  reaches the field's floor near the bed: now the last one of the column. A lone open face that looks up cannot be told from the top of a box the ground
  cuts, so it still reaches down to what is under it.
- **A third solid** is one with its neighbour over the shorter stretch. More layers would not have been enough (a mast at Lantern Deep carries nine rings), so
  such a solid is marked (`doubted`, in the colour's alpha) and the trace asks the opaque pass's depth there (`soundAt`): where the screen shows what lies past a point of
  it, nothing stands there and the ray goes on; where the screen drew that very point, it stands. The screen only ever takes away: what the field does
  not hold is never invented, so nothing breaks into shards as the earlier march did. Where it cannot say (hidden by something nearer, off
  the screen), the solid is kept from its outer end to the first water sample only: a stub of a streak can stay, or a part of a third thing go missing.
  Marked as well, so that a mistake is not a pole hundreds of metres tall, is a solid over `FIELD_TALL` 24 m that stands in one or two texels, or whose
  column's faces do not pair up; the latter is kept whole where the screen cannot say, so single poles remain at the lower edge of a low view over deep
  water. Water of 20 m has none of these two.
- **The passes.** A square is drawn into one shared set of targets of a square's size, and a plane keeps its colours (now a byte a channel, as the opaque
  pass's target; the second solids' beside the first's) and one half-float texture of all four heights (`columns`), which replaces the bottoms' texture:
  no sampler is added. The coarse cells hold a range for each layer, so a ray between the two skips them. New programs: `anax-field-count`,
  `anax-field-gap`, `anax-field-columns`, `anax-field-colour`; changed: `anax-field-top`, `anax-field-bottom`, `anax-field-over`, `anax-field-coarse` and the
  water's and panes' with `FIELD`.
- **Cost.** A square takes five draws of its structures where it took two (six for three where a build crosses the plane), so a frame's triangles go from 3.7 to
  6.8 million at the lagoon and its GPU time from 3.7 to 4.1 ms (at 997,1000 from 2.2 to 4.0 million and 2.7 to 3.5 ms; medians of alternating runs on
  an RTX 4070 Ti, busy machine). Whether a square needs the
  second solid is not known without the counts, and every square looked at with structures under water did. Memory: 32 MiB a plane where it was 38, and 62 MiB
  shared by all where it was 0 or 16. The trace reads one texel of heights where it read two, and one of colour at a hit; a doubted hit reads the depth.
  Alone, the water programs with `FIELD` take about half a second longer to compile: the surface's 4.1 to 4.7 s, the panes' 5.1 to 5.5 s (least of five in turn).
  With caustics as well, 4.3 to 4.8 s and 5.6 to 6.3 s. Most of it is the question to the depth; one trace call for both rays in a loop did not save any. The passes' programs are prepared with the others
  (`programEntries`, [0095](0095-the-3d-page-keeps-drawing-while-it-loads.md)).
- **Weak devices.** The second solid is a step under the reflection ladder (`fieldSolids`): while the camera moves in frames slower than 100 ms with no
  mirror left to drop, the field goes back to one solid a texel; once the camera has settled it holds two again, so a still picture has no streaks. A pinned
  tier keeps two.
- **Rejected.** The first gap from above (above). Peeling face by face: each face is a draw, and builds that run into one another have many. The nearest
  faces without the counts, which hollows a solid with others in it. Telling the solids apart by the opaque depth alone: it says nothing off the screen.
- **Evidence.** Node vectors: `columnOf` (the passes' arithmetic on lists of faces), the trace through a layered field against boxes met exactly, a post over
  a box, the coarse cells, a doubted solid. Browser check: a small box over a big one and three over each other, in water 10 m and 245 m deep, from 45 degrees
  and straight down: at least 98 % of the pixels whose bent ray meets a box, or passes between two, show what it meets at its distance (90 % for the third
  box, part of which the eye does not see), and none of the water between is the upper box's colour; before, next to none of those rays got through.
  Showcase, on the GPU: of 14 shallow views of nine regions the three of the lagoon lose their streaks (its pier, wreck and corals stand), one of 997,1000 changes in
  608 pixels of 936,960, where a thing floats close over another, one of 1013,987 in 48 and of 1013,1009 in 4, and the other eight in none by more than 1 of 255.
- **Found, not changed.** The field covers the plane's water in view, not how far the bent rays run on under it: over a deep bed, what stands beyond that
  square's edge is not drawn with refraction on (two towers in the owner's view of Lantern Deep, 18 m past it).

## Amendment 2026-12-22: one sea at one level

Recorded in [0098](0098-one-sea-at-a-regions-edge.md). What changes in this record's design:

- **The edge fade** is left for a ray that leaves its tile toward another region. Toward the ocean at the same level the ray goes on over the shelf; through an open face beyond the critical angle it is mirrored into the
  tile; through one below it, or under the water of a region at another level, it is the unbent ray. Where nothing is drawn behind the fade the bed shows alone: that pixel holds the clear colour, the sky's, which was the pale
  band at region edges.
- **The ocean** has the region's water look at the edge of a region at its level, fading out over 128 m, and a floor beside it. Its bend (`oceanBendShare`, `OCEAN_BEND_NEAR`, `OCEAN_BEND_FAR`) is unchanged; its march refines a
  crossing 8 times (`OCEAN_REFINE`), and near such a shore the bend no longer fades out at the screen's edge.
- **The pane contract** stands, with the owner's rule in his words: a wall of water only across the span between two different levels, never where both sides are under water, never between equal levels.

## Amendment 2026-12-27: one path for every water

Recorded in [0101](0101-a-ray-in-water-ends-at-what-is-there.md). What changes in this record's design:

- **No floor outside a region.** The shelf of the amendment above is gone, and with it the bed mirrored in an open face.
- **No edge fade.** A ray that leaves its tile under water is marched on through what the opaque pass drew, into a neighbour or the ocean alike.
- **The ocean bends everywhere** and marches where the bent ray gets as far as a region.
- **An open face bends the ray** by Snell's law as the surface does, or reflects it whole; what it then meets in the air may be land, a building, the next water or the sky.

## Consequences

- `PaneRamp` is unused by the page while the pass draws (only `?water=off` and generic clients show it). ADR 0078 retires it with the baked
  water picture and `bed`.
- Seen from below a raised water body's surface (a slab beside lower ground or the void), the pane shows the sky or what stands above, through the fog of
  the path to the top plane: clear near the top edge, deeper lower down. Without total internal reflection, the water's underside never mirrors the bed;
  a later change may add it.
- The C# reference and the page diverge from the tiles' `bed` and `bedTrust` until 0078 (a known risk). Both sets of golden vectors stay until then.
- The ocean is drawn by the page since the ocean amendment above; the tiles' ocean ring and far tile stay in the output, unused by the page, until 0078.
- On software WebGL the pass costs most where water is rasterized, hidden or not (SwiftShader shades a fragment before its depth test fails); on hardware the
  depth prime lets the GPU skip hidden water.

## Evidence

- Tests above; the browser check draws a fixture tile with a 10 m bed, 20 m water and a west pane and compares drawn pixels with `shadeOverScene` and
  `waterPath`: straight down, at a region edge (no band) and through the pane (a sliver nearly clear, the sky through the path to the top plane above the
  eye, not uniform, deep where nothing is behind, never black), in both
  the shaded and the terms modes.
- Cost of each step on software WebGL (1600 x 900, haze on, the five views of [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md)'s gate): the
  ocean +35 to +71 % of a frame, the bent ray against the bed +10 to +22 % (+13 to +40 % with a clipped second source, which therefore went), the widened glitter
  +1 to +8 %, the `full` mirrors +6 to +17 %, the bent ray through structures +18 % at the pond and +3 % at the pit. The whole page draws in 4.1 to 8.4 ms on
  an RTX 4070 Ti.
