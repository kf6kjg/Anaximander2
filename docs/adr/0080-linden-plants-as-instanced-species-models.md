# 0080. Linden plants as instanced species models

- Status: Accepted
- Date: 2026-12-17
- Recorded: 2026-12-17
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Plants/PlantModels.cs` (the species models and their cheaper
  level), `Tiles3D/Plants/PlantLook.cs` (a species texture's baked light), `Tiles3D/Plants/PlantContent.cs` (the plant content, its glb with
  `EXT_mesh_gpu_instancing`, its reader and the parents' composition), `Tiles3D/Plants/PlantShadows.cs` (the plants' ground shadow traced into the
  drape), `Tiles3D/Plants/RegionPlants.cs` (the region's plant set from the 2D plant pass), `Renderers/OBBRenderer/OBBRenderer.Plants.cs` (the 2D
  pass callable without a raster), `Tiles3D/Structures/RegionStructureBaker.cs` (the plants in the production bake and its
  key), `Tiles3D/Structures/StructureInputKey.cs` (the prim row writer shared), `ProcessedData/ProcessedRegionStore.cs` (reuse record format 5),
  `Tiles3D/Tileset.cs` and `FileIO/RegionTilesetOutput.cs` (the plant content name, the node's third content, parents), `Environment/EnvironmentFrame.cs`
  (`TurnedToEast`), `Program.cs`; the page's `view3d-tiles.js` and `view3d-field.js`. Tests: `Source/UnitTests/Plants/PlantInstanceTests.cs`,
  `PlantInstanceBakeTests.cs`, `view3d-field.test.js`, `eng/test-demo-browser.mjs --only-3d` (the grove fixture in `eng/map-demo/testdata/grove-*`).
  Verified on unit fixtures and the browser fixture only; not rendered on the development grid (owner, 2026-12-17: the owner renders it and looks)
- Extends: [0039](0039-linden-plants-as-top-down-templates.md) (the plant set, templates, species table and budgets), [0057](0057-light-live-sprites-for-every-heading.md)
  (yaw-averaged light), [0060](0060-structure-mesh-in-3d-tiles.md) and [0063](0063-textured-lit-structures-and-traced-shadows.md) (the region's
  contents and its one reuse key), [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md) (the page reads several contents per node)
- Supersedes: in part, the "plants get the same treatment" clause of 2026-12-13 (Linden plant geometry through the
  voxel bake), for Linden plants only; ADR 0039's 3D implications (that the 3D bake would take the
  plants through the structures' emission); the rejected earlier route's ADR 0079 (never accepted)
- Superseded by: [0081](0081-pcode-111-is-not-drawn.md), in part: PCode 111 is no longer a Linden plant (no viewer draws it); the plants are PCode
  255 and 95. [0082](0082-linden-plants-lit-by-per-instance-light-grids.md), in part: each placed plant carries its own baked light (sun
  visibility traced through the structures, terrain and plants; point lights and projectors), the plants shade one another and the structures'
  texels, and the species picture is decoded from the asset at up to 256 texels a side (the first build shipped the 2D chain's 1 x 1 mean: a bug); and,
  by its 2026-12-18 amendment, the leaves' alpha to coverage: the page cuts the leaves boolean at their mask, as the viewers do, with a
  coverage-keeping mip chain
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), a parent keeps every plant tall enough for its zoom, not the 4,096 tallest. The default is this record as written

## Context

The owner decided on 2026-12-13 that Linden plants (PCode 255, 111, 95) go through the same visible-surface bake, voxel remesh and atlas as every other
object, so they do not stand out. That route was built once: the trees' crossed leaf quads and bark
went through the one emission. On the development grid the 3D output grew from 14.1 MB to 30.6 MB, dense lab regions fell to 1 m voxels, and wooded
zoom 1 structure tiles were 0.54 to 2.34 MB. The owner rejected that route on 2026-12-17.

A Linden plant is one of 27 fixed species. Its shape and its texture are the species', from the viewer's built-in table (ADR 0039), not the owner's:
every tree of a species is the same model, scaled and turned.

## Decision

Owner, 2026-12-17:

1. **Linden plants leave the voxel bake.** Each plant is a scaled, rotated copy of its species model, written with glTF `EXT_mesh_gpu_instancing`, in a
   content of its own per node: `<z>-<x>-<y>-plants-<hash16>.glb`, the last of the node's `contents` (terrain, structure if any, plants if any). The
   structure content does not hold them (it never saw Linden plants: `StructureBake.Inputs` skips them, as it always did).
2. **The plant set is exactly 2D's.** The 2D plant pass (`OBBRenderer.PlantPass`) decides it, counted at the 2D tile's size (`MapTileInfo.PixelScale`)
   with the same scale filter, template cap, plant and grass shares and texture omission, over the same rows in the same order. A tree belongs to the
   region that owns it; a neighbour's tree that reaches in casts its shadow here but is delivered by its own region. A grass patch is its blades that
   2D draws (a blade off the region or over no finite ground is left out), one instance each.
3. **"Plants must not stand out" still holds.** The same species models, textures and light the 2D tile uses; no billboards; lit as structures are.
4. **Linden plant textures are not user data.** The species fixes them, so ADR 0039's artist-data rule (and the owner's 2026-12-14 rule that artist
   data never ships raw) does not apply to them: the species texture ships as a picture, lit, at most 256 texels a side (the first mip level that fits),
   its alpha cut at 2D's 128 and the opaque colour bled 8 texels into the clear ones.

As built:

- **Models.** Level 0 is the viewer's skeleton as the 2D builder walks it: bark at 5 sides on every segment (one grid of shared vertices per segment,
  each with its ring's outward normal), and each leaf cluster as two crossed quads. Level 1, for parents: bark at 3 sides and only on segments at least a
  quarter of the trunk's width, leaves kept. A species with no bark (leaf-only) and a grass blade (one quad) have nothing cheaper: level 1 is level 0.
- **Light (baked, unlit on the page).** Under each environment frame of the region, the species texture is lit with the renderer's E2 grade averaged
  over 32 headings (ADR 0057; no scene lights, cast shadows or fog) and the frame's display step, under the reference normal (the brightest of 33
  normals from straight down to straight up); a vertex's colour is the share of that light the texture's mean opaque colour keeps at its normal's up
  component (a leaf's the mean of its two faces'). The frame is first turned about the vertical so the lighting body is in the east: the light is
  then a function of the body's height alone, to the bit. Material: `KHR_materials_unlit`, `alphaMode: MASK` at 0.5, bark single-sided, leaves and
  blades double-sided, display values raw. With environments disabled the texture is shown as it is and there are no vertex colours.
- **Ground shadow: baked into the region's drape.** Each kept plant's level 0 model, placed, is traced (a triangle BVH, its texture's alpha mask
  respected) from each drape texel toward the light, and a hit makes the texel fully shadowed, alongside the structures' traced shadow (ADR 0063). This
  is chosen over shadow geometry in a content (which would need the page to draw a decal or a projected shadow, and to re-solve slopes and water)
  because the drape already carries the structures' shadows under the same grade, the parents inherit it by composing the drapes, and the page needs
  nothing. What is approximated: plants do not shade one another, themselves, the structures or the water; a tree's tilt does not enter its light
  (yaw-averaged light in the model's frame); colours other than the texture's mean are lit by its ratio; a neighbour's tree the 2D pass does not draw
  (wholly off the tile) casts nothing here.
- **Distance.** A parent (zoom 2 and up) composes its children's plant contents with level 1 models, keeping instances at least a quarter of its
  zoom's geometric error tall (4 m at zoom 2, 8 m at zoom 3, 16 m at zoom 4; grass blades never), at most **4,096 instances** per parent, the tallest
  first (ties in child order). The page draws a parent while its children load, as it does for structures.
- **Page.** The loader turns each instanced node into `InstancedMesh`es; `prepareModel` marks them `anaxPlant` (and `anaxStructure`, on the structure
  layer), and turns on alpha to coverage for their masked materials in the opaque pass's 4× multisampled target. They are drawn in the opaque pass,
  hazed by the haze pass, fogged under water and reflected in the mirrors like any structure, and the structure fields draw them through their
  instance matrices with their masks (`view3d-field.js`). The labels' line of sight ignores them (it reads terrain only).
- **Reuse.** A region whose prim rows hold a placed plant takes into its production reuse key the plant content's version (`RegionPlants.Version`, 1),
  the 2D tile size, the plant and grass shares, the template cap and every plant row the 2D pass reads; its record (format 5) names the plant content
  and its extent. A region without plants writes exactly the key and record (format 4) it wrote before, so it is neither re-baked nor changed.
  `StructureBake.BakeVersion` stays 10: the structure contents and parents are unchanged.
- **2D is unchanged.** The 2D pass gained a raster-free mode and two callbacks; the tiles it draws are byte-identical (pinned by test).

## Consequences

- Regions with plants are re-baked once (their key changes); every other region keeps its published 3D tile. Their parents are recomposed (their
  children's names change) and gain plant contents; plant-free parents are unchanged.
- Bytes (unit fixtures; the development grid was not rendered): a lab-sized grove of 192 plants (176 trees of all 21 species, 16 grass patches of all 6,
  512 blades) is 590,588 bytes of plant content (27 species models, 688 instances; its synthetic textures 2,322 bytes) and its zoom 2 parent 274,064
  bytes (114 trees). A real species texture at 256 texels is not measured here; as a PNG of foliage it is likely 50 to 200 KB, so a region using all 27
  species could add a few MB, one with a few species a few hundred KB. The drape grows by the shadows' detail (its encoding is unchanged).
- Bake time: the grove's whole production bake at a 256-pixel drape ran in about 1.8 s in the unit test (the plants, their BVH and the traced drape).
- A generic glTF client must support `EXT_mesh_gpu_instancing` (it is `extensionsRequired`), accepted under ADR 0071.
- Alpha to coverage: in the opaque pass a leaf's edge fragment also writes its coverage alpha, so where the void is behind a leaf's edge the ocean shows
  through a little more than its covered share. Mirrors (no multisampling) cut the leaves at the mask. (Superseded by
  [0082](0082-linden-plants-lit-by-per-instance-light-grids.md)'s 2026-12-18 amendment: the fractional alpha it wrote was the cause of the
  owner's hard-edged shapes in crowns over the sea; the leaves are now cut boolean everywhere.)

## Evidence

- Owner decision, 2026-12-17, and the owner's change of scope the same day: no development-grid render or shots by the change; 2D
  identity and bytes from tests.
- Rejected route: the voxel bake of Linden plants (14.1 MB before, 30.6 MB after).
- Tests: `PlantInstanceTests` (the grove's 2D tile at 256 and 512 pixels, lit and classic, pinned before the change; a plant-free region's key,
  structure and drape pinned before the change), `PlantInstanceBakeTests` (models and the cheaper level, the plant set against 2D, glTF instancing
  against the grid frame, yaw invariance, the parents' bound, the production bake with shadows, index, parent and reuse, the record formats, the browser
  fixture), `view3d-field.test.js`, and the browser check of the grove (drawn as instances, its baked shadow, its mirror image).
