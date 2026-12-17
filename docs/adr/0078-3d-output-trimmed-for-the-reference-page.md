# 0078. 3D output trimmed for the reference page

- Status: Accepted
- Date: 2026-12-17
- Recorded: 2026-12-17
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/OceanMesh.cs`
  (rewritten: the plain ocean's geometry only), `Tiles3D/Glb.cs` (`WritePlainOcean`, `WriteWater` with a flat colour, no skirt, no ramp, no `bed` property; the reader),
  `Tiles3D/TileMesh.cs` (no skirts; panes without texture coordinates), `Tiles3D/PaneRamp.cs` (deleted), `Tiles3D/Tileset.cs` (the plain ocean name and node, the ring and far names
  kept as superseded owned names), `FileIO/RegionTilesetOutput.cs` (`BuildOcean`, `WaterTile`, `Compose`), `FileIO/OceanRingOutput.ThreeDInput` (the far tile only),
  `Tiles3D/Structures/StructureBake.BakeVersion` 10, `Environment/WaterView.cs` (`BedTrust` and its inputs removed); the page's `view3d-water-pass.js` (no `bed`
  fallback), `view3d-water.js` (`bedTrust` removed), `view3d-tiles.js` (flat colours converted to display values, the plain ocean node's meshes marked), `eng/demo.py` (the
  plain ocean name is served). Tests: `OceanTilesTests` (rewritten), `Tiles3DTests`, `Tiles3DWaterTests`, `WaterViewTests` (the golden file regenerated),
  `OceanRingTests` (the golden reference no longer reads a mesh), `view3d-ocean.test.js`, `eng/test-demo.py`, `eng/test-demo-browser.mjs --only-3d`. Dev-grid render before
  and after in disposable folders: 2D tiles byte-identical, 3D output 34.8 % smaller (numbers below). Verified by the checks; the owner's own
  look at the page on the hardware GPU is not part of this record
- Extends: [0071](0071-best-effort-3d-tiles-compatibility.md) (what a generic client loses is accepted), [0076](0076-water-and-ocean-drawn-by-the-page.md) (the page draws the water,
  the panes and the ocean), [0077](0077-skirts-built-by-the-page.md) (the page builds the walls)
- Supersedes: in part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): the baked water picture as the water primitive's `baseColorTexture` (a plain glTF viewer
  "still shows today's baked water"), the `bed` property of the structural-metadata schema and the bed image's second texture entry, the baked pane ramp (a depth ramp PNG
  from the look file's values and the panes' texture coordinates), and `Glb.WriteWater`'s picture arguments. In part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md):
  the ring tiles (`ocean-ring-<x>-<y>-<hash16>.glb`) and the far tile (`ocean-far-<hash16>.glb`) with their pictures, `_ANAXWATER` ocean values and property texture, the skirt floor
  of 0 m (there are no skirts), `BedTrust` on the C# reference, and the ocean's `kind` values `ring` and `far`. What stands: the ocean's height, the owned-name rules
  (written before the index, kept 24 h, removed from an authoritative snapshot only), the water fogged along the view path, `WaterView.Shade` as the straight-down reference
- Superseded by: None

## Context

The page draws everything the server's 3D output once carried as a fallback: the water (its colours, waves, fog and glint, [0076](0076-water-and-ocean-drawn-by-the-page.md)), the side
panes, the ocean ([0076](0076-water-and-ocean-drawn-by-the-page.md)), the skirts ([0077](0077-skirts-built-by-the-page.md)) and the bed trace (the drape and the property texture's depth).
[0071](0071-best-effort-3d-tiles-compatibility.md) lets generic clients stop constraining fidelity, bytes and simplicity. The output still shipped the fallbacks: a baked water
picture and a `bed` property in every water tile, a depth ramp PNG for the panes, a skirt primitive in every tile, and 72 ring tiles and a far tile of ocean imagery (6.1 MB on the
development grid, 28 % of the tileset's referenced bytes), none of which the page reads. The owner's plan was to remove them after the page had its own versions ([0076](0076-water-and-ocean-drawn-by-the-page.md)).

## Decision

For the renderer's **3D output only** (the 2D output and the 2D ocean ring are untouched, byte for byte):

1. **One plain ocean node.** The ring and far tiles are no longer written. One owned tile `ocean-<hash16>.glb` holds the old far layout: rectangles over every cell that is not a
   region (the 2D ring's cells included) within 128 cells (about 32 km), flat at the ocean height (20 m). It is one opaque, unlit, double-sided primitive with positions only: no
   texture, no texture coordinates, no marker attribute, no property texture; one constant colour (`baseColorFactor`), the mean of the 2D far tile's picture. Its node carries
   `extras.anaximander.ocean = {kind: "plain", source}`; the root's `extras.anaximander.ocean.height` is unchanged. Superseded ring and far names stay owned, so retention and
   cleanup remove them like any other superseded name. **Protection follows the published index**: every ocean name the published `tileset.json` lists
   (the plain tile, or the ring and far tiles of an index from before this stage) is protected from the moment it is read at startup and until a commit replaces that index;
   each name that commit no longer lists then gets its full `RetainHours` from that commit, as for any other name. Only the plain tile is reused as the current ocean
   (`Tileset.ReadOcean`); the names are read separately (`Tileset.ReadOceanNames`). Without this, an upgrade run whose first commit came more than `RetainHours` after start
   could delete the old ring and far tiles in the very pass that replaced the index a client may still hold.
2. **Flat water.** The water primitive has no baked picture. Its material is a flat colour, the mean (display bytes) of the drape over the region's submerged texels, written as a
   linear `baseColorFactor` (glTF's convention; alpha 1, `BLEND`). A parent's colour is the mean of its water children's colours: **one colour per tile, the unweighted mean**, each water child counting once
   whatever its water area (for a child from before this stage, the mean of its whole baked picture). Not weighted by water area: a tile records no water area, a parent of parents would
   need one, and only generic clients see this colour (the page draws its own water). The consequence is accepted under 0071: in a generic client the water of every region inside a
   zoom 2 or coarser tile shows as one colour at a distance, and the colour changes where the client refines to leaves (a small pond weighs as much as a sea region). The property texture keeps `depth` and `lit`
   (two entries: the bed as drawn, mipmapped, and the property PNG, unmipmapped); **`bed` is dropped**.
3. **Flat panes.** A pane has positions and `_ANAXPANE` only, and the flat colour of the water; opaque, unlit, no texture coordinates. `PaneRamp` is deleted.
4. **No skirts.** `_ANAXSKIRT`, the skirt primitive and the 0 m floor go. A tile's height range is the surface's and the water's, so a bounding box no longer reaches 0 m (the page's
   walls hang below the boxes already, as [0077](0077-skirts-built-by-the-page.md)'s record notes). The reader skips a skirt primitive in older output.
5. **The bed trace reads the drape.** `view3d-water-pass.js` has no fallback to a `bed` property; a water mesh with no sibling terrain picture has no bed trace. `WaterView.BedTrust`,
   its constants, the `Path` input and the golden "paths" vectors are removed, with the page's `bedTrust`.
6. **`BakeVersion` 9 to 10.** Every tile and structure is re-baked once; superseded files are left to the 24-hour retention.
7. **Page.** The plain ocean node is skipped like the old ocean nodes (`ANAX_SKIP_OCEAN` matches `kind` and the name `ocean-<hash16>.glb`). When it is loaded (skipping off, no water
   look), its meshes are tagged as ocean so no walls are built on it, and flat colours (water, panes, ocean) are converted once from linear to display values, since the page draws raw.
   The `_ANAXSKIRT` removal code stays (output folders made before this record, and the test fixtures, still carry skirts); it counts 0 on current output.

**What a generic 3D Tiles client now sees:** the terrain textured with the bed; the water as flat colour (not the 2D map's water; one mean colour per parent tile, so water colours merge at a distance and change at level-of-detail switches); flat-coloured panes; one flat-coloured sea
plane at 20 m beyond the regions; **no skirts, so cracks between levels of detail and the paper edge of a region beside the void show** (accepted under 0071); no haze, sky, waves,
reflections or refraction (the page's, as before). The glTF and 3D Tiles remain valid.

## Consequences

- Dev-grid bytes (before to after, the tileset's referenced files): total 21,481,360 to 13,995,880 (-34.8 %); ocean 72 ring tiles and the far tile, 6,099,980 B, to one tile, 1,832 B;
  12 water leaves, 302,011 to 243,382 B each on average (-19.4 %); 32 water parents, 74,507 to 54,536 B (-26.8 %); structures unchanged (9.10 MB). The 2D output is byte-identical
  (182 files compared).
- The generic-client picture is flatter than it was (accepted, 0071). The cracks the skirts hid appear in plain clients only.
- The look-salt, the look file and the bed (the drape) are unchanged, so the page's shading matches what it was.
- The page's `_ANAXSKIRT` drop stays as a compatibility path; deleting it once no old output remains is a later clean-up.
- Not changed: `WaterView.Shade` and `ShadeOcean` (the straight-down reference the 2D water and the golden vectors use); the 2D ocean ring and its ripple weight (`OceanRing`).

## Evidence

- Records superseded in part: [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md), [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md); extended: [0071](0071-best-effort-3d-tiles-compatibility.md),
  [0076](0076-water-and-ocean-drawn-by-the-page.md), [0077](0077-skirts-built-by-the-page.md).
- The upgrade and retention path, the reader's compatibility with
  tiles from before this record and the water colours are guarded by `Tiles3DWaterTests` with the committed fixture `tests/fixtures/tiles3d-bake9/water-region-bake9.glb`, and the ocean names by `OceanTilesTests`.
- Tests: `Source/UnitTests/Rendering/OceanTilesTests.cs`, `Tiles3DTests.cs`, `Tiles3DWaterTests.cs`; `Source/UnitTests/Environment/WaterViewTests.cs`, `OceanRingTests.cs`;
  `eng/map-demo/view3d-ocean.test.js`, `view3d-water.test.js`; `eng/test-demo.py`; `eng/test-demo-browser.mjs --only-3d`.
