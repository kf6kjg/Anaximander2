# 0082. Linden plants lit by per-instance light grids

- Status: Accepted
- Date: 2026-12-18
- Recorded: 2026-12-18
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/Plants/PlantLighting.cs` (the grids and the
  blades' samples: the sun's visibility traced through the structures, terrain and plants, the point lights and the projectors with their traced
  shadows), `Tiles3D/Plants/PlantLook.cs` (the sky-only light table and `PlantLookLight`, the local light's share), `Tiles3D/Plants/PlantContent.cs`
  (`ANAX_plant_light`: the grids packed into one 3D texture, `_LIGHTGRID`, `_LIGHT` and `_AMBIENT`; read back; parents), `Tiles3D/Plants/PlantShadows.cs`
  (`PlantOccluder`; the plants shade the projectors' light on the drape too), `Tiles3D/Plants/RegionPlants.cs` (the delivered plants and their frames;
  `Version` 2), `Tiles3D/Structures/StructureLighting.cs` (the plants cast on the structures' texels, sun and projectors),
  `Tiles3D/Structures/RegionStructureBaker.cs` (the plants built before the structures, the grids baked after them), `Environment/LightGrade.cs`
  (`ShadeUnder`); the species pictures at their own resolution: `Texture/TextureCache.Plant.cs`, `Texture/MaskVariant.cs`,
  `Texture/TextureMipBuilder.cs` (`PlantPictureAxis`), `Renderers/OBBRenderer/OBBRenderer.Plants.cs`; the page's `view3d-plants.js` (new),
  `view3d-tiles.js`, `view3d-field.js`, `view3d-page.js`. Tests: `Source/UnitTests/Plants/PlantLightTests.cs`, `PlantPictureTests.cs`,
  `PlantInstanceBakeTests.cs` (the night grove fixture), `view3d-plants.test.js`, `view3d-field.test.js`, `eng/test-demo-browser.mjs --only-3d`
  (`eng/map-demo/testdata/night-grove-*`). Verified on unit fixtures and the browser fixtures; not rendered on the development grid
  Amended 2026-12-18 (below): `eng/map-demo/view3d-tiles.js` (the leaves cut boolean,
  no alpha to coverage), `view3d-plants.js` (`coverageMips`, `preserveCoverage`), `view3d-engine.js` and `view3d-page.js` (`anax3d.readCoverage`),
  `view3d-water-glsl.js` (the ocean compiles with refraction off). Tests: `view3d-plants.test.js` (the coverage-keeping chain against a plain box
  chain), `view3d-ocean.test.js` (the refraction switch's names), `eng/test-demo-browser.mjs --only-3d` (the grove's ground wholly covered under
  its crowns; its crowns the same with the ocean on and off, with refraction on and off and with everything behind them hidden),
  `PlantLightTests.MeasureLeafVisibilityAgainstTheGrid` (explicit). Seen on the owner's development-grid render in headless Chrome (software WebGL)
  Amended by [0087](0087-underwater-sunlight.md) (below): the submerged plants' tint `_WATER` in `Tiles3D/Plants/PlantContent.cs`,
  `PlantLighting.cs` and `PlantLook.cs` (`PlantLookLight.WaterTint`), the page's `view3d-plants.js` and `view3d-field.js`
- Extends: [0080](0080-linden-plants-as-instanced-species-models.md) (the plant contents), [0063](0063-textured-lit-structures-and-traced-shadows.md)
  (the tracer and the structures' texel light), [0034](0034-environment-light-and-haze.md) and [0047](0047-projectors-as-textured-frustum-lights.md) (the scene's point lights
  and projectors)
- Supersedes: in part, [0080](0080-linden-plants-as-instanced-species-models.md): "plants do not shade one another, themselves, the structures or
  the water" (they now shade one another, themselves and the structures' texels; the water still not), "light baked yaw-averaged per environment
  frame" as the whole of a plant's light (each placed plant now carries its own sun visibility and local light), and "the first mip level that fits"
  (the picture is decoded from the asset itself at up to 256 texels a side, below); and, by the 2026-12-18 amendment (below), 0080's alpha to
  coverage for the leaves (the page and its "Alpha to coverage" consequence): the leaves are cut boolean at their mask, as the viewers do
- Superseded by: None

## Context

ADR 0080 lit every plant of a species alike: the species texture under the region's frame, yaw-averaged, in full sun, with no local light. A tree
in a building's shadow, under a lamp or in a projector's beam looked as one in the open, and its crown never shaded its own far side or its neighbours.
The 2D tile shows those differences (the drape's traced shadows, the lights' pools), so the 3D plants stood out at night and in built-up places.

The page draws the plants unlit (`KHR_materials_unlit`, ADR 0080): no live lights, no shadow maps. The light must come baked, per placed plant, and
stay yaw-invariant in the model's frame so the cheaper parent models share it.

Separately, ADR 0080's build shipped every species texture as a single texel (found on the development grid's output: all 24 pictures of region
1020,1010 were 1 x 1). `PlantLook.Of` took "the first level of at most 256 texels a side" from the 2D sampler's chain, whose levels are ordered
coarsest first, so it took the 1 x 1 mean; and that chain is capped at 32 texels for 2D anyway (ADR 0027).

## Decision

Owner, 2026-12-17: per-instance light grids, with one value per instance as the pre-agreed fallback.

1. **The species picture at its own resolution.** The 3D bake reads each species texture from the asset itself, decoded in full and reduced by the
   same exact-coverage area mask builder 2D uses (`MaskVariantBuilder`) to at most 256 texels a side (`TextureMipBuilder.PlantPictureAxis`), and
   ships its finest level that fits. The 2D chain (32 texels, ADR 0027) and the 2D tile are untouched; the picture is not persisted in the region
   store (only Linden plant textures go through this path, and they are not user data, ADR 0080). If the asset cannot be read a second time the
   2D chain's finest level is the fallback.
2. **A light grid per tree.** Each delivered tree carries `4 x 4 x 4` samples over its species' level 0 model box, in the model's own glTF frame
   (x east, y up, z south for an unturned tree), so the grid turns and scales with the instance and serves the parents' level 1 model too. Each
   sample is four bytes:
   - **A: the sun's (or moon's) visibility**, the share of 8 rays toward the light body, from points spread a quarter of a cell about the sample,
     that meet neither the structure solid nor the terrain (`ShadowTracer.SunBlocked`, ADR 0063) nor an opaque texel of any placed plant
     (`PlantOccluder`: the crowns shade their own far side and their neighbours). It scales only the sun's share of the vertex light.
   - **RGB: the local light**, the region's point lights (without shadows, as ADR 0063 lights the structures) and its projectors (with their
     traced shadows through the structures, terrain and plants), as the share of the look's reference colour it adds to the species' mean colour on a
     side face (`PlantLookLight.LocalShare`: graded and displayed with and without it), stored as `round(255 sqrt(share / 16))`. A leaf is lit from
     both sides, so a point light's facing is a half, and a projector's the mean of its light on a face toward it and one away from it.
   A grass blade carries one such sample at its middle.
3. **Grid size: 4.** Measured on a 24-tree grove under a low sun with a lamp among the trees, against a 16-sample grid read as the page reads it:
   the lamp's light is within 0.3% of its largest share on average at 4 (0.7% at 2, 0.1% at 8); the sun's visibility is off by 0.15 on average at 4
   (0.25 at 2, 0.09 at 8), most of it leaf-scale holes no grid this coarse can hold, while the crown-scale shading (a building's shadow edge, the
   crown's far side) is kept. 256 bytes a tree; 8 would be 2 KiB a tree for a smaller gain. The fallback (one value per instance) was not needed.
4. **The vertex light splits.** `COLOR_0` stays the full-sun light (what a client that ignores the grids sees, as ADR 0080 drew it); each mesh adds
   `_AMBIENT`, the same table with the light body shadowed (sky only). A texel's light is `mix(ambient, full, visibility) + local`.
5. **Format.** The light rides in the extension `ANAX_plant_light` (used, never required). The root's extension names `localRange` (16) and the grid
   texture: one buffer view of RGBA bytes laid out as a 3D texture of `4a x 4b x 4` texels holding the node's trees' grids, `a = ceil(sqrt(n))`
   columns and `b = ceil(n / a)` rows, a tree's grid in slot `s` at texels `(4 (s mod a), 4 (s div a), 0)`. A tree node's instances carry their slot
   as the float instance attribute `_LIGHTGRID`; a grass node's instances carry their sample as the normalised byte instance attribute `_LIGHT`
   (VEC4); each node's extension gives `mode` (`grid` or `instance`) and `box`, the grid's extent in the model's glTF frame. A content baked without
   an environment carries none of it.
6. **Parents.** A parent's plant content keeps its trees' grids (the level 1 model reads the level 0 box): 256 bytes a tree, at most 4,096 trees.
7. **The plants cast on the structures.** The structures' texel light (ADR 0063) takes the placed plants (level 0, masks respected) as sun and
   projector casters, from one voxel off the face; the drape's projector light is shaded by them too (the drape's sun shadow already was, ADR 0080).
8. **Page.** A loader plugin reads the grid texture into a `Data3DTexture` (RGBA bytes, linear filtering, clamped) and gives each lit plant mesh a
   clone of its material, patched at compile: the vertex shader passes the model-frame position (before the instance matrix), `_AMBIENT` and the
   slot or sample; the fragment shader samples the grid trilinearly (each coordinate kept half a texel inside the slot) and replaces the vertex
   colour's product with the baked light's. The texture is named on the material so the tile renderer disposes it with the tile. The structure
   fields colour the plants the same way; haze, fog and mirrors take the drawn colour as before. `?plantLight=off` and
   `anax3d.setPlantLight(false)` draw the plants as ADR 0080 did, for comparison.
9. **Reuse.** `RegionPlants.Version` is 2: regions with plants re-bake; plant-free regions write the same key and record and keep their bytes.

## Consequences

- Every region with plants re-bakes once; its plant content grows by 260 bytes a tree (the grid and its slot) and 4 a blade, plus `_AMBIENT` (4
  bytes a model vertex), and its structure texels change where a plant shades them. On the unit grove (176 trees, 512 blades) the light grids are
  one 56 x 52 x 4 texture of 46,592 bytes.
- The species pictures now ship at up to 256 texels a side (PNG); a region using many species carries a few hundred KB of pictures more than ADR 0080's
  single texels. This is what ADR 0080 meant; its 1 x 1 output was a bug.
- Bake time grows with the trees: 64 samples of 8 rays each, traced through the structures and a BVH of every placed plant (about 8 ms a tree on
  one core; the bake runs them in parallel).
- What is approximated: leaf-scale light (holes in a crown finer than a quarter of its box) is averaged away; a sample's local light is a side
  face's whatever the leaf's turn; projector patterns finer than a cell are averaged; point lights cast no shadows on plants (as on the structures);
  a tree's tilt does not enter its vertex light (still yaw-averaged in its frame); the plants still do not shade the water; the parents' level 1
  models read the level 0 box.
- A client that ignores `ANAX_plant_light` sees the plants as ADR 0080 drew them (full sun, no local light).

## Evidence

- Owner decision, 2026-12-17 (grids, the fallback pre-agreed, the measurement to choose the size).
- Tests: `PlantPictureTests` (a species picture ships at its own resolution, capped at 256; fails with the coarsest-first pick), `PlantLightTests` (a
  building shades the crown cells behind it and no others; the crown shades its own far side; a lamp and a projector light the cells near them, a
  roof shadows the projector; a turned tree under a turned sun has the same grid; packing, read-back and parents; an unlit content carries no light;
  a crown shades the structure texels behind it; the grid-size measurement, run by hand), `PlantInstanceBakeTests` (the night grove fixture: a
  building, a lamp and a projector), `view3d-plants.test.js` (texture coordinates against the server's packing, the shade, the shader patch, the
  loader plugin), `view3d-field.test.js`, and the browser check of the night grove (light on against off: the shaded crown darker, the lamp's
  warmer, the projector's bluer than the control's).

## Amendment 2026-12-18: the crowns over the sea

**Report.** The owner, on the development grid's render, looking at Map Lab Parcels (1020, 1010) from over the water by its west and south edges:
hard-edged shapes inside the tree crowns, "a corner of some part of the land" in one view, and across the region a band through the crowns between
two near-horizontal lines (the far horizon and, lower, the region's far edge where land meets sea); the crowns very dark olive overall. The owner's
bisection: present with `?plantLight=off` and `?aerial=off`, gone with `?refraction=off`.

**Cause: the leaves' fractional alpha, not the grids.** The opaque target A is cleared to the sky's horizon colour at alpha 0, and the water and
ocean passes read A's resolved alpha as the share of the pixel the scene covered (ADR 0076): below 1, the ocean takes the pixel for a
silhouette and blends its own colour into the uncovered share (`sceneSeen + (1 - a)(ocean - horizon colour)`). That held while every opaque material
wrote alpha 1. The leaves were drawn with alpha to coverage (ADR 0080), under which three.js turns their alpha into a one-pixel ramp at every texel
edge (`smoothstep(alphaTest, alphaTest + fwidth(a), a)`) and the hardware writes that alpha into the samples it covers: a crown pixel wholly covered
by leaves resolved below 1. Wherever that pixel's ray met the sea plane outside every region square, the ocean blended into it the colour of the sea
behind. (The owner's bisection by `?refraction=off` found a second fault: since the structure fields the ocean's shader named `refrShare` in its bent
branch but declared it only under `REFRACT`, so with refraction off the ocean's program failed to compile, WebGL logged "useProgram: program not
valid", and no ocean was drawn at all: the void showed the sky's clear colour, and with no ocean nothing blended into the crowns. Fixed in
`view3d-water-glsl.js`; with it, refraction on or off changes no crown pixel.) Inside a region square the ocean discards and the crown is left alone, and above the horizon
there is no sea plane. So the band runs from the horizon down to the region's far edge, and the corner is a region square's corner on the sea
plane, both seen through the crowns. On a view of the region's south-west corner, 36,094 pixels of A read as partly covered with alpha to coverage;
1,292 with the fix (the true silhouettes).

**Decision: the plants use boolean alpha, as the viewers do.** (Owner, 2026-12-18: "The SL-class viewers render these trees with boolean alpha.")
Every leaf, blade and bark fragment is kept or discarded at the mask's cutoff (0.5, as 2D cuts at 128) and a kept one is opaque: the page turns
alpha to coverage off for every plant material (`view3d-tiles.js`), so three.js's alpha test discards under the cutoff and writes alpha 1 otherwise
(its `OPAQUE` path). No pass has fractional leaf coverage: the opaque pass, the mirrors and refraction planes (the same materials) and the structure
fields (`view3d-field.js`, already `discard` under the cutoff) cut alike. Every sample of a kept leaf pixel holds the leaf's colour, depth and alpha
1, so the post-passes that read A's depth and alpha (haze, underwater fog, water, ocean, refraction) see a crown as solid; the only mixed pixels are a
crown's true one-pixel rim, which ADR 0076's silhouette handling already covers. This supersedes 0080's alpha to coverage on the page and its "Alpha to
coverage" consequence.

**Distance: a coverage-keeping mip chain.** A boolean cut on a plain box-filtered chain thins the crowns with distance: the species pictures are
sparse (12 to 48% of a leaf quadrant opaque on the development grid), their 2 x 2 means fall under the cutoff, and the leaf quadrants lose coverage
from mip level 5 and are empty by level 6. The page therefore builds each plant picture's chain itself (`view3d-plants.js` `coverageMips`,
`preserveCoverage`; Castaño's coverage-preserving mipmaps): each level is the 2 x 2 alpha-weighted mean of the one above, its alpha scaled so the
share of its texels at or over the cutoff is level 0's (of the scales that do, the one nearest 1), and texels with no alpha take the level's mean leaf
colour so no dark fringe filters in. It is done once per picture on the page because the content's PNG carries one level; the server, the plant
contents and `RegionPlants.Version` are unchanged.

**Measured on the owner's render** (headless Chrome, software WebGL, 1292 x 755):

- Nothing behind a crown shows through it (each frame drawn four times, plants and the rest of the scene each on and off; the share of the
  background's change that shows through crown pixels): inside the crowns 0.0%, 0.1% and 0.4% on average at 110, 300 and 700 m (median 0), against
  0.3%, 1.3% and 2.9% through alpha to coverage's sample masks alone (measured with this round's interim coverage seal holding the water's blend
  off; the seal, a full-screen pass writing alpha 1 on every drawn sample, was the first fix and is not kept: boolean alpha leaves it nothing to do).
- A big tree's box (the middle half each way, level from over the sea) is covered 0.55, 0.63, 0.65 and 0.65 at 60, 300, 600 and 1,200 m; with alpha
  to coverage and three.js's chain it was 0.50, 0.52, 0.43 and 0.35 (the crowns thinned with distance; now they hold).
- The crowns of the south-west view are about 6% lighter (mean RGB 44.9 / 46.7 / 28.0 against 42.1 / 44.0 / 26.7).
- The guard tests: `view3d-plants.test.js` (the chain keeps a sparse picture's coverage where a box chain loses it), `view3d-ocean.test.js` (every
  name the `REFRACT` branch declares is declared without it), and the browser check's grove (A wholly covered under the crowns; the crowns in
  front of the ocean the same with the ocean on and off, with refraction on and off and with all else hidden; no WebGL warning).
- The crowns are the same with the ocean drawn behind them and not: on three views across and around the region, of 22,501 to 119,375 crown
  pixels (less a one-pixel rim) 40 to 85 change by more than 6 of 255 (at most 0.4%); with the leaves' alpha to coverage restored at run time on
  the same page, 2,708 of 114,063 to 12,376 of 81,119 (2.4% to 15%). With the shader fix, refraction on or off changes none of them, before or after.

**The grids were checked and kept.** Suspicion 1 (the grid's samples sit at cell centres inside the crown, where the tree's own leaves block
them) was measured (`PlantLightTests.MeasureLeafVisibilityAgainstTheGrid`, explicit): for lone trees of the three fixture species under a sun 30
and 60 degrees up, the grid read at each opaque leaf point gives it more sun than the leaf sees from its own surface, not less (sun side 0.55 to
0.86 against 0.36 to 0.66; far side 0.31 to 0.78 against 0.12 to 0.37), so the probes stay where they are and the pre-agreed fallback was not taken.
The all-dark trees in the owner's content stand under much larger neighbours (the tree at glTF (251, 31.9, -48) is 9 m from two trees 32 and 41 m
tall; the one at (84, 31.9, 0) stands between trees 36 and 41 m tall, 12 and 4 m away), the grids' packing decodes as the page reads it, and the
shapes persist with the light off. The grids darken the crowns of the reproduction view by about 8% against `?plantLight=off`; the rest of their
darkness is this change's recorded gap against 2D (the side-lit crossed quads' vertex colour), unchanged.

## Amendment 2026-12-20 (ADR 0087): `_WATER`, the submerged plants' tint

Owner decision (2026-12-20, [0087](0087-underwater-sunlight.md)): a plant under the water loses light, hue first, on the sun's and the sky's
way down, and only nodes that have such a plant carry anything new.

- **Grid A keeps its meaning** (the sun's visibility, traced along the bent ray under the water since ADR 0087). The colour the water takes is a
  per-instance tint: a lit node with at least one plant whose model box's middle lies under its region's water carries the normalised byte
  instance attribute `_WATER` (VEC4, beside `_LIGHTGRID` or `_LIGHT` in `EXT_mesh_gpu_instancing`'s attributes): R, G and B the tint, A 255, and
  `(255, 255, 255, 255)` for its instances above the water. A node with no submerged plant has no `_WATER` and its bytes are what they were; a
  dry region's plant contents are byte-identical. A parent keeps the tint of a submerged plant it keeps.
- **The tint** is `PlantLookLight.WaterTint`: per channel, the look's mean colour on a side face lit at the middle's depth by the one renderer's
  submerged light (the refracted sun with its beam, the sun's leg and the sky's leg through the water, ADR 0087) over the same colour above the
  water, at the instance's mean visibility, each displayed (in doubles, then one byte). A derived value: no fog field ships (the artist-data rule).
- **Page.** A mesh with `_WATER` gets its own program (`anax-plant-light-<mode>-water`): the texel's light is
  `mix(ambient, full, visibility) · water + local` (the local light, which the water does not dim, is added after); the structure fields read the
  tint the same way (white for a mesh without it). `?plantLight=off` draws the plants without it, as a client that ignores `ANAX_plant_light` does.
- **Approximated:** one tint per plant, at its middle and at its mean visibility, applied in display values to the sun-and-sky mix, while the true
  loss differs between the sun's share and the sky's and along a tall plant's height; a plant whose middle is above the water takes no tint even
  where its lower samples are under it. Recorded; below the detail bar for the pond's kelp and the grid's plants.
- **Tests:** `UnderwaterShadowTests.ASubmergedPlantCarriesTheWatersTintOnItsOwnNodeAndADryOneNothing` (a dry region and a plant above the water
  carry nothing and change no byte; a submerged tree's tint loses red first and reads back; only its node has `_WATER`; a parent keeps it),
  `view3d-plants.test.js` (the shade with and without the tint; only a mesh with the attribute reads it, in its own program) and
  `view3d-field.test.js` (the fields' tint switch).
