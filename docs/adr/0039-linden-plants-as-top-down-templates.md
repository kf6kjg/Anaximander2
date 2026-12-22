# 0039. Draw Linden plants as top-down templates on the viewer's skeleton

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Implementation: trees and grass. Templates: the LGPL generator in `eng/plant-templates/`, the generated
  `Source/Anaximander/Plants/LindenPlantTable.g.cs`, the template builder `Source/Anaximander/Plants/TreeTemplateBuilder.cs`
  and the container-free fixtures in `Source/UnitTests/Plants/`. `generate.py --check` reproduces the table byte for byte on
  the recorded toolchain (see Consequences). Trees: the geometry query selects plants (`Source/DataReader/Entities/Prim.cs`), the
  renderer places and draws trees (`Source/Anaximander/Plants/PlantPlacement.cs`, `Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.Plants.cs`)
  and the fixtures are `Source/UnitTests/Plants/Plant*Tests.cs` and `Source/UnitTests/Database/Plant*Tests.cs` (see "Integration").
  Grass: the committed blade layout `Source/Anaximander/Plants/GrassLayout.g.cs` (written by `eng/plant-templates/grass-layout/generate.py`),
  `Source/Anaximander/Plants/GrassPlacement.cs` and the grass path of `OBBRenderer.Plants.cs`, with `Source/UnitTests/Plants/PlantGrassTests.cs`. Everything was exercised on
  synthetic rows and synthetic textures; nothing here was compared with a viewer, a live Halcyon database or a grid asset store.
- Supersedes: None; applies [0024](0024-top-down-visibility.md), [0026](0026-coarse-prim-meshes-and-depth.md),
  [0030](0030-meshes-materials-and-processed-geometry.md), [0034](0034-environment-light-and-haze.md) and
  [0035](0035-environment-shadows-from-a-height-field.md) to Linden plants
- Superseded by: [0044](0044-keep-prims-with-any-large-axis.md), only the "scale > 1 on each axis" test that every non-plant PCode still passed in the geometry query (now: largest axis above 1 m); the plant rules, including the renderer's all-axes scale filter for plants, stand; [0080](0080-linden-plants-as-instanced-species-models.md), only for the 3D map: a future 3D bake's plant decision (below) is that the plants leave the voxel bake and are instanced copies of their species models in a content of their own, with this record's plant set, templates and budgets; the 2D rules stand; [0081](0081-pcode-111-is-not-drawn.md), only PCode 111 (NewTree): no viewer
  creates an object for it, so the geometry query no longer selects it and it is drawn in neither 2D nor 3D; 255 and 95 stand
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the plants' and the grass's triangle and pixel-test shares do not apply. The default is this record as written

## Context

The map draws no Linden plants. The geometry query drops PCodes 255 (Tree), 111 (NewTree) and 95 (Grass), so a wooded
region renders as bare terrain. Halcyon stores a plant's species in `primshapes.State` and sends it as the object
update's one data byte; the viewer ignores the prim's texture entry and maps the species to a texture and shape through
its built-in `app_settings/trees.xml` (21 species) and `grass.xml` (6 species).

Evidence from the pinned viewer, phoenix-firestorm `e5a7184ae263644d4d65d0c6d0a9ab227f9696b8` (`indra/newview/llvotree.cpp`):

- A tree is a recursive skeleton (`genBranchPipeline`, lines 1020-1117). Each segment is a shared unit reference
  cylinder (lines 737-869: 10, 5, 4 or 3 ring points by level of detail, turbulence noise on the radius, peaked end caps,
  bark UVs in the texture's left half with V repeated `repeat_z` times). Each branch tip gets one leaf cluster: two
  crossed vertical quads (lines 572-728) using the texture's leaf quadrant (lines 61-65). Wind bends the trunk
  (`mTrunkBend`; at rest `droop = mDroop + 25`, line 922).
- The whole tree scales uniformly by `radius = |scale| x 0.05`, is turned 90 degrees about Z and then by the prim
  rotation, and sits 0.1 m below the prim position (lines 886-917). Without wind and noise a species' skeleton is
  therefore fixed up to that one factor.
- An undefined species byte falls back to the lowest defined species (lines 320-327).
- Grass (`llvograss.cpp`) is up to 32 near-vertical blade quads around Gaussian offsets drawn from an unseeded
  per-session random source; its layout cannot be reproduced.

The viewer's plant surfaces are vertical or steeply tilted, so they have little or no area from straight above. The
renderer keeps only upward-facing visible surfaces, and the height-field shadow pass in 0035 uses only opaque fragments
visible from above. A faithful copy of the geometry would therefore draw and shade almost nothing. Owner direction,
2026-11-29: infer a rough mesh from the plants' art that looks close enough top-down and casts plausible shadows; leaf
clusters become flat cards, not domes, because plants are a few pixels across even in a 4096 px render; skeletons come
from a one-off generator kept in the repository under its own LGPL notice, outside the solution and release packages.

## Decision

**Deliberate departure from faithful geometry.** Plants follow the viewer's layout with surfaces readable from above.
The skeleton, tip positions, cluster sizes, footprint and height are the viewer's. Only the leaf (and later blade)
surfaces change orientation. Visitors rarely see plants from straight down; they perceive a canopy, and the map shows
one, in the species' own leaf art.

**Skeleton from the viewer's own code, as numbers.** `eng/plant-templates/generate.py` compiles the viewer's tree and
grass functions, extracted verbatim from the pinned checkout into a disposable build directory, with the unmodified
llmath, llxml and llcommon sources they use, and runs them once per species at rest: no wind bend, no radius noise,
unit radius, identity prim rotation, prim position chosen so the -0.1 m base offset cancels. It records every segment
and leaf-cluster transform (`appendMesh`), the noise-free 5-point reference ring profile, the parsed species values,
texture UUIDs and the grass species table. Running the viewer's code captures its parsing exactly: `trunk_depth`
"3.0", "6.0" and "0.1" load as 3, 6 and 0, and the generator fails on any viewer warning (an unparsed attribute would otherwise leave stale
values), so every species loads complete. The unknown-species fallback for trees is recorded from the viewer's own species
load; the grass fallback (the first entry of the sorted map) is derived as the lowest id. The output, `LindenPlantTable.g.cs`, is
numbers and UUIDs only and records the viewer repository and revision, the blob of every viewer file used, the header
package versions, the compiler banner, libc and architecture, the generator code's SHA-256 and the command.
`generate.py --check` reproduces it byte for byte on the same toolchain; the numbers change only if the viewer's tree code
or settings change. Byte reproduction is conditional: it needs the identical g++ banner, glibc version (the viewer code
calls `cos`, `sin`, `sqrt` and `atan2`) and x86-64 Linux (`-msse2 -m64`), and the viewer's local, git-ignored autobuild
packages (boost, glm, expat), of which only version strings are recorded, not hashes. A different compiler banner or libc
fails `--check` even when every number agrees; compare the numeric lines before concluding that the data changed.

**LGPL aggregation.** The generator and its harness are LGPL-2.1-only (`eng/plant-templates/LICENSE` and `NOTICE`). They
are not in `Anaximander.slnx`, not referenced by any project, and not in release archives or container images
(`eng/release.py` publishes the application, `LICENSE` and `docs/` only). Anaximander never links or loads them. No
viewer code enters the MIT tree: the table is data, and the template builder that reads it is written independently.

**Template geometry.** `TreeTemplateBuilder.Build(species, sides)` is a pure function producing the bark as an
immutable `GeometryMesh` plus the card data (below), in unit-radius tree space: origin at the prim position, prim rotation not applied, the viewer's
quarter turn about Z included. A plant is placed as `position + rotation x (radius x p) + (0, 0, -0.1 m)`.

- Trunk and branches are coarse tapered cylinders on the viewer's reference ring profile without noise: 3 to 5 sides
  chosen from the projected footprint (fewer than 32 px: 3; fewer than 64 px: 4; else 5, the thresholds sculpts use),
  peaked caps, bark UVs U 0..0.49 and the viewer's V repeat. The viewer's own 5-point level has 4 sides; its 3-point
  level is a flat ribbon, which has no area from above, so the minimum here is 3 sides. `sides` counts distinct faces, so
  the maximum (5, a pentagon) is one face richer than the viewer's 5-point level; this is an interpretation of the viewer.
- **Leaf cards are axis-constrained billboards** (owner direction, 2026-11-29: cards turn about their branch axis only,
  toward the map camera, so they stay attached to the branch and face up on tilted plants). Each leaf cluster becomes one
  square card, side `scale x leaf_scale`, anchored at the cluster's middle (local (0, 0, 0.5), its mid-height) and
  keeping its branch axis `a` (the cluster's local Z, unit, in tree space). At placement, after the prim rotation R,
  `a_w = R a`; the card turns only about `a_w`, to face straight up: normal `n = normalize(up - (up . a_w) a_w)`, width
  direction `a_w x n` (always horizontal). The card's extent along the branch stays along `a_w`, so V (the viewer's leaf
  art also runs up the cluster) follows `a_w` and U follows the width, which makes U x V the normal, so the art is not
  mirrored seen from above. UVs are the leaf quadrant (U 0.52..0.98, native V 0.52..1.0). `n.z` equals the horizontal part
  of `a_w`, so it is never negative and no card is back-face culled; an upside-down or sideways tree keeps its cards
  attached and face up.
  **Flat fallback.** When the horizontal part of `a_w` is below sin 15 degrees (0.2588; the axis is within 15 degrees of
  vertical) the rule would give an edge-on card, so a flat card is used: normal +Z, V along the axis's azimuth,
  or, when the axis is exactly vertical, along the cluster's original heading plus a quarter turn. This occurs for deep
  branches of upright trees as well (about 5 percent of clusters in the neutral frame: 42 of the 892 not on the threshold, across all 21 species). **No blend.** The
  billboard's normal is 75 degrees from up at the threshold, so the switch is a jump, but a continuous blend would still
  need a card heading where the billboard's width direction is undefined, adds a third state to test, and buys nothing the
  map shows: the billboard form projects under 26 percent of its area from above at that point. Upright trees' billboard
  cards are tilted (`n.z` is the sine of the axis's angle from vertical, at least 0.42 for a first-level branch of 25
  degrees), so they show less top-down area than horizontal cards would; that is the cost of staying attached.
- **Template interface.** `TreeTemplate.Mesh` is the bark only (face 0, tree frame, placed with R, radius, position and
  `BaseOffsetZ` as before). The cards are data (`TreeTemplate.Cards`: anchor, axis, side, original heading) and
  `TreeTemplate.PlaceLeafCards(rotation, radius, position)` returns them as world-space triangles of face 1 (4 vertices
  and 2 triangles per card, with `BaseOffsetZ` added as for the bark), so the renderer never reimplements the rule.
- Faces: texture-entry ordinal 0 is bark, 1 is leaf. The renderer synthesizes the texture entry (species texture,
  white, full alpha, no material, fullbright or glow) and both faces draw as 0030 source-texel alpha masks with cutoff
  128, matching the viewer's 0.5 (`lldrawpooltree.cpp` lines 62 and 125). A missing, undecodable or fully transparent
  texture omits the plant (0024); there is no colour fallback.
- Bounds in tree space, taken from the full-detail (5-sided) template at unit radius and before the base offset, are the
  plant's OBB in its own frame for the scale filter. They hold the bark and each card in both poses at the template's own
  rotation (as the rule places it, and flat at the cluster's heading); billboards under another rotation move their
  corners about the unchanged anchors by at most half the card's diagonal and are not covered. They include the trunk's
  peaked base below the origin and are cached per species. A 3- or 4-sided trunk can reach slightly farther than the pentagon in one direction; the cards dominate
  every species' extent, so the effect is negligible.
- A template above 8192 triangles (the per-mesh output cap of 0030, counting two per card) is omitted, never simplified.
  The largest species, Cypress 2 (160 segments, 324 clusters), has 5448 at 5 sides. Templates count against the tile triangle budget.

### Integration

- **Query.** `PCode IN (255,111,95)` rows are selected by the geometry query without the `scale > 1` and nonempty-texture tests; every other PCode still passes
  those tests exactly as before and a NULL PCode stays excluded. Moving flags (0038), `GroupPositionZ` and the region apply to plants. A plant's texture entry may be
  empty or NULL (the viewer ignores it). `Prim.State` carries the species byte and `Prim.PCode` is read independently of the packed shape.
- **Scale filter in the renderer.** Per axis, `max(prim scale, rendered extent) > 1 m`, the extent being `GetBounds(species).Size * radius` in the tree's own frame.
  Trees whose bounds are unavailable (undefined template or over the cap) are omitted.
- **Texture.** One synthesized entry per species (species texture, white, opaque, no material, not fullbright, no glow) through the one face-sampler path with a forced
  alpha-mask material at cutoff 128; one sampler per species per render, never remembered across renders; a missing, undecodable or invisible texture omits the species'
  trees for that render. Bark and leaf are both masks, so opaque leaf and bark texels cast shadows through the existing height field.
- **Budgets.** Trees have their own share, a quarter of the rasterizer's triangle budget (`OBBRenderer.DefaultPlantTriangleShare`, 65,536) and a quarter of its pixel-test
  budget, counted as the rasterizer counts; sculpts and meshes keep their half. An over-share tree is omitted whole in query order, never simplified.
- **Per render state.** Templates are cached by (species, sides) in a bounded thread-safe `TreeTemplateCache` owned by the render; nothing is static.

### Integration (grass)

- **Layout.** A fixed, versioned set of 32 blades (`GrassLayout.Version` 1, seed 20261129) drawn once by `eng/plant-templates/grass-layout/generate.py` from the distributions the
  viewer describes: offset X and Y Gaussian (Box-Muller) with SD 0.15 per axis in units of the prim's scale, heading uniform in [0, pi), size factor w uniform in [0.5, 1.5)
  (which scales both width and height). The viewer's own layout is unseeded and per session, so it cannot be copied; this is original data (no viewer code, so outside the
  generator's LGPL), reproducible byte for byte (`--check`), and every grass object uses it, scaled by its own prim scale. The blade count is 32, the viewer's count for a near camera.
- **Blades.** One flat card per blade: `0.25 x blade_size_x x w` by `0.5 x blade_size_y x w`, the whole texture (U 0..1, native V 0..0.98 base to tip), at the blade's heading, centred on
  its base point and lifted to the terrain height under the point plus half the blade's height. Grass ignores the prim's rotation and Z. The viewer's blade lean (`dz`) and per-vertex
  terrain heights are dropped; the card is flat, so on a very steep slope its uphill end can dip under the terrain.
- **Terrain, region, void, water.** Heights are the terrain pass's own samples (`GrassPlacement.GroundAt`). A blade whose base point is outside the region or over a sample with no
  finite height is left out (counted, `GrassBladesOmitted`), never placed at a guessed height; an object with no blade left is omitted. Submerged blades draw through the water as any prim does.
- **Texture.** As for trees: species grass texture, synthesized entry, forced alpha mask at cutoff 128, omit on missing, undecodable or transparent texture.
- **Scale filter.** The patch's extent is region-aligned: X and Y are the extent of all blade cards at the prim's scale, Z the tallest blade; the test is `max(prim scale, extent) > 1` per axis,
  evaluated in the renderer (the SQL exempts all plants).
- **Share.** Grass has its own budget, an eighth of the triangle budget (`OBBRenderer.DefaultGrassTriangleShare`, 32,768) and of the pixel-test budget, apart from the trees' quarter: a
  meadow cannot starve the trees (rows come in `GroupPositionZ` order) and the trees cannot starve a meadow. Over-share objects are omitted whole, in query order.
- **Known limits.** Blades are small. At coarse tile scales most miss every pixel centre, and where they are a few pixels the plant mask cutoff (below) decides which part of a blade is solid at that scale.

### Refinement of 0030 and 0035 for plant mask faces (cutoff at the sampled alpha)

- **Problem found in the tree integration.** ADR 0030 turns an alpha-mask face into a mip chain whose cell alpha is the fraction of source area at or above the cutoff, and ADR 0035 lets only fully opaque
  fragments (alpha 255) into the height field. Together, a plant sampled from a coarse mip (a few pixels wide) got alpha 2..254 nearly everywhere: it drew as a soft blend and cast no
  shadow (a scale 14 palm and a 24 m oak at 2 px per metre cast nothing; the same plants larger did).
- **Decision (owner-approved).** For a plant's forced alpha-mask faces, the cutoff of 128 is applied to the alpha actually sampled at the mip level in use: sampled alpha at or above 128 is 255
  (opaque pass, depth test, height field) and below is 0. The viewer's mask is a per-fragment test on the sampled alpha at 0.5, which is exactly this, so the plant is closer to the
  viewer than coverage alpha was. No translucent band exists for plant faces.
- **Scope.** Only the forced-material path (plants, trees and grass): `FaceTextureSampler` takes the cutoff from `GetFaceTextureAsync`'s forced Mask material. Ordinary prims with alpha-mask
  materials keep ADR 0030's coverage alpha (its tests pin that a 1 px prim of the alpha-mask texture shows half coverage), and every non-mask face keeps ADR 0035's rule. The height
  field's density, sweep and memory are unchanged. Mip RGB is the average of passing texels, so a cell cut to opaque carries the colour of what passed.
- **Consequence.** A plant's picture steps rather than fades with scale: foliage covering more than half of its area is solid and shades fully when small, foliage covering less disappears
  when small (a sparse leaf, a thin blade). Large plants have crisp edges and one connected canopy shadow in place of streaks. Review images of the grove before and after, the palm and oak
  at 2 px per metre, and the grass scene were inspected; the pixel-hash goldens of every plant scene were re-recorded for it, and no non-plant golden changed.

## Consequences

- Wooded regions gain canopies with ragged alpha-mask edges, at the viewer's positions and sizes, and the canopies
  shade the ground through 0035. Every tile with plants changes; startup re-renders regions, so `png-v1` is unchanged.
- **Height-field smear.** The height field treats everything below the top surface as solid, so a canopy's shadow
  smears from the trunk out to the canopy's offset where a real canopy leaves a lit gap. The smear is short under a high
  sun. Fixing it needs layered depth, which 0035 deliberately avoided.
- **Lighting.** Cards face as far up as their branch axis allows and are shaded by their own normals under the 0034 grade,
  not by the viewer's lighting of its crossed quads. Acceptable for the midday frame.
- Wind animation, level-of-detail switching, radius noise, billboards and viewer-exact grass layout are not
  reproduced. Cards are tilted or flat sheets, which look wrong from the side, so a future 3D bake needs its own plant
  decision. (Made by [0080](0080-linden-plants-as-instanced-species-models.md), 2026-12-17.)
- Regenerating needs a pinned viewer checkout with its autobuild packages (boost and glm headers, the expat library) and
  the toolchain conditions above; ordinary builds and tests do not. A unit test fails if the generator code changes
  without regenerating the table.

## Evidence

- Viewer source, read only, at the revision above: `indra/newview/llvotree.cpp` (lines 60-79, 112-279, 320-348,
  502-884, 886-969, 971-1153), `llvotree.h`, `llvograss.cpp` (lines 51-60, 106-246), `llvograss.h`,
  `app_settings/trees.xml`, `app_settings/grass.xml`, `lldrawpooltree.cpp` (lines 62, 125).
- [Generator](../../eng/plant-templates/generate.py) and [notice](../../eng/plant-templates/NOTICE);
  [table](../../Source/Anaximander/Plants/LindenPlantTable.g.cs); [records](../../Source/Anaximander/Plants/LindenPlantSpecies.cs);
  [builder](../../Source/Anaximander/Plants/TreeTemplateBuilder.cs).
- [Table fixtures](../../Source/UnitTests/Plants/LindenPlantTableTests.cs) (all 18 parameters and the texture of every
  species against [transcribed trees.xml and grass.xml values](../../Source/UnitTests/Plants/ViewerSpeciesData.cs), parsing,
  part counts including Oak 21/64 and Cypress 1 40/81, branch tilt and tips, leaf sizes, reference rings, generator hash),
  an [independent recomputation](../../Source/UnitTests/Plants/TreeSkeletonOracleTests.cs) of every segment and leaf
  cluster of all 21 species from those parameters, and
  [template fixtures](../../Source/UnitTests/Plants/TreeTemplateTests.cs) (counts, faces, billboarded cards in the
  neutral frame and under sideways, upside-down and arbitrary rotations, the flat fallback and its threshold, UV corners,
  bark winding on every segment, bounds, determinism, cap and failure cases).
- [Query, row and read fixtures](../../Source/UnitTests/Database/PlantReadTests.cs) (real MySQL) and
  [row tests](../../Source/UnitTests/Database/PlantRowTests.cs); [renderer fixtures](../../Source/UnitTests/Plants/PlantRenderTests.cs) (species, masks at cutoff
  127/128, omission on texture trouble, scale filter, rotation, budgets, per-render state) and
  [review scenes](../../Source/UnitTests/Plants/PlantReviewTests.cs) (single species, a grove and grass on flat and sloped ground and in a grove, with and without shadows, with pixel-hash tripwires);
  [mask cutoff fixtures](../../Source/UnitTests/Plants/PlantMaskCutoffTests.cs) (127 and 128 at the sampled level, scope, small plants shading);
  [grass fixtures](../../Source/UnitTests/Plants/PlantGrassTests.cs) (layout, card sizes per species, analytic terrain following, scale filter, omission, shares).
- Unverified: whether a grid's asset store holds the library textures; any visual comparison with a viewer or a live region; how many plant
  rows a real region returns; the look of the real leaf art (the review textures are synthetic).
