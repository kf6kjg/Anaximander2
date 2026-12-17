# 0074. Outward skirts as a darkening cross-section

- Status: Accepted; partly superseded by 0075 and 0077
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/TileMesh.cs` (`SkirtVertices`, `Skirt`, `AddWall`,
  `SkirtShade`, `SkirtColumns`, `SkirtDarkenDepth`, `SkirtDeepestShare`, `EdgeColour`), `Tiles3D/DrapeEdge.cs` (the mean drape colour along an edge),
  `Tiles3D/Glb.cs` (`WriteSkirt`; `Write` and `WriteWater` add the skirt primitive last; `Read` returns `SkirtPositions`, `SkirtColors`, `SkirtIndices`),
  `FileIO/RegionTilesetOutput.cs` (`StageRegion` and `Compose` pass the edge colour from the picture the terrain shows), `Structures/StructureBake.cs`
  (`BakeVersion` 8, so every region tile is drawn again once), `eng/map-demo/view3d-logic.js` (`skirtColorsToDisplay`) and `view3d-tiles.js` (`prepareModel` calls
  it). Tests: `OceanTilesTests` (`SkirtBottomsFollowTheirOwnEdgeVertexNotTheRegion`, `SkirtsFaceOutwardAndTheTerrainMaterialIsSingleSided`,
  `SkirtShadeFallsLinearlyToTheDeepestShareAtTwentyMetresAndHolds`, `SkirtsShowTheEdgesOwnDrapeColourAtTheTopAndDarkenWithDepth`,
  `ASkirtShallowerThanTwentyMetresIsOnlyAsDarkAsItsOwnDepth`, `TheTerrainPrimitiveKeepsItsDrapeCoordinatesAndHoldsNoWalls`, the parent floor test with its colour
  check), `view3d-logic.test.js`. Dev-grid render to a disposable folder, glTF-Validator and headless-Chrome screenshots, below
- Extends: [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md) (the bottoms' rule stands),
  [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md) (the page's colour convention: display values drawn raw)
- Supersedes: in part, [0058](0058-terrain-and-water-3d-tiles.md): "Skirts show the region's edge colour as a wall", that is the skirt vertices sharing the
  terrain's vertex list and sampling the drape at the edge (the texture streaked down the wall), and the skirts being triangles of the terrain primitive. In part,
  [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md): "the terrain primitive (surface and skirts) is single-sided"
  (the skirts are now their own primitive, still unlit and single-sided), and its open owner question about the streaked wall seen from the void (answered here;
  the walls are kept, as owner decided)
- Superseded by: in part, [0075](0075-skirts-drawn-by-the-page.md): the baked `COLOR_0` and the colour columns, the rows at 10 m and 20 m, `DrapeEdge`, the page's
  `skirtColorsToDisplay` and `BakeVersion` 8 (the skirts are now drawn by the page from the drape at the edge, the depth and the strata); the gradient rule, the
  bottoms, the primitive of its own, single-sidedness and the outward winding stand
  In part, [0077](0077-skirts-built-by-the-page.md): the server's skirt primitive and its bottoms (the page builds its own walls from the terrain mesh's border, to one depth, and ignores the server's until [0078](0078-3d-output-trimmed-for-the-reference-page.md) stops shipping it); the gradient rule, the outward winding and single-sidedness stand

## Context

A skirt hung under every boundary edge of a tile and shared the terrain's vertices and material, so a wall's top vertices carried the drape coordinate of the
edge and the bottom vertices the same coordinate: the drape's edge texels were smeared down the whole wall. Seen from the void side of a region (a 25 m land
edge over a 20 m ocean), or from a cliff edge 142 m high, the wall read as a streaked vertical texture. ADR 0072 recorded the owner's report, single-sided the
terrain, and left removing the streaks to the owner.

The owner decided (2026-12-16) on a cut-paper cross-section look, the slice of land held up as if by magic: the skirt shows the edge's own drape colour at its
top, darkens with depth on a simple gradient, has no streaked texture, and carries no new data. Inward skirts are mostly hidden and get the same treatment.

## Decision

**A primitive of its own.** The skirts leave the terrain primitive. A tile with skirts has a last primitive with its own vertices: `POSITION` and `COLOR_0`
(float32 RGB), no texture coordinates, and its own material: unlit (`KHR_materials_unlit`), white, `doubleSided` false, as the terrain's. The walls keep their
outward winding (ADR 0072). The terrain primitive is the surface alone and its vertices, positions and drape coordinates are unchanged. A tile with no
triangles has no skirt primitive. A tile's height range (the index's `MinUp` and `MaxUp`) includes the skirts' vertices.

**Colour at the top.** The wall is cut into columns along its surface edge, at most 1/32 of the tile's width apart (8 m in a region tile), with a column at
every surface vertex on the edge and the vertices shared by walls that meet. A column's top colour is the mean of the drape's texels on the line along the
edge, centred on the column and that column spacing long, one sample per texel, each the texel the coordinate falls in. It reads the bitmap the terrain
primitive is textured with before JPEG encoding: the drape, or the bed picture in a tile with water; a parent's composed drape after its empty quadrants are
extended. The mean is taken in display values, as 2D and the page filter the drape. Nothing but the shipped drape goes in: no raw environment value, no
region colouring rule, no UUID.

**The gradient rule.** Brightness, as seen, falls linearly from 100 % at the top to 35 % of the top colour at 20 m below it and holds there:
`1 - 0.65 * min(depth, 20 m) / 20 m` (`TileMesh.SkirtShade`). It is in absolute metres, not a share of the wall's height, so a shallow wall is only a touch
darker at its foot (5 m: 84 %) and a deep cliff reads as a dark cross-section. It was chosen on the owner's starting point and kept after looking at the dev
grid: from a void edge the visible part of a wall is the part above the ocean, and the colour there stays near the land's own. It holds with the ADR 0072 bottoms
`min(0, edge - 1 m)`: the depth is measured from the column's own top, and every wall has height, 1 m at least. Each column has four vertices: its top, 10 m and
20 m under it where the wall is deeper than 20 m (equal thirds of the wall where it is not, which are exact for the linear part), and its bottom. The row
colours are display values multiplied by the share; they are stored in linear light, as glTF's `COLOR_0` is, so a generic client shows the same colours. The
graphics hardware blends between rows in linear light, which is within 0.03 of the rule at 10 m spacing.

**The page.** three.js draws `KHR_materials_unlit` primitives as `MeshBasicMaterial` with `vertexColors` on, and nothing tints it (no light, no tone mapping, no
fog; the haze and water passes of later stages act on the finished picture). The page draws display values raw (ADR 0073: texture colour space `NoColorSpace`,
output colour space linear), so a linear `COLOR_0` would draw too dark. `prepareModel` encodes a float32 three-component `color` attribute to display values
once as the tile arrives (`skirtColorsToDisplay`); the structures' `COLOR_0` (normalized bytes) is left as it is. No other page change; the multi-contents
plugin and picking (`sampleHeight`, depth readback) are unchanged and a vertical wall adds no pick of its own.

**Reuse.** `StructureBake.BakeVersion` is 8, so every region tile and parent is drawn again once and old tiles do not survive; their names change with their
content.

## Consequences

- A void-side or cliff wall no longer streaks. It shows a smooth gradient from the edge's colour to a dark base. Colour along an edge follows the drape in 8 m
  columns (the hardware blends between columns).
- Bytes. Every region tile gains about 15 to 25 KB (a region's perimeter in columns, four rows each) and a parent about 2 to 43 KB (a parent beside missing
  children has a staircase edge with a column per surface vertex). Terrain tiles of the development grid: leaves 3,690,092 B before, 3,926,340 after (+6.4 %);
  parents 2,287,952 before, 3,004,048 after (+31 %); the whole 3D folder 22,522,862 B before, 23,474,066 after (+4.2 %). The positions are unquantized float32 and the colours are float32: a
  smaller encoding is possible later if bytes matter.
- The sampling window and the 8 m columns are design constants; a different `SkirtColumns` changes every tile again.
- 2D is untouched: the output is byte-identical to a render of the commit before, except the region 1001,1000 family (an object moves on the grid, the known
  drift).
- Tests do not establish what the pictures show; the shots do, on software WebGL only.

## Evidence

- Tests above; glTF-Validator (npm `gltf-validator` 2.0.0-dev.3.10) on all 49 terrain tiles of the development grid render: 0 errors, 0 warnings (132 infos, as
  before: an unsupported extension and unused objects).
- Before and after shots of the development grid (read-only database, disposable output, the page served by the worktree's own `eng/demo.py`):
  `1-slab-1010-west` (the water slab of region 1010,1000 from the void), `2-void-west-of-1000`,
  `3-cliff-1021-east` (edge terrain 142 m high), `4-slab-1000-west-high`.
- Every terrain vertex of the 49 tiles after has the position and drape coordinate it had before.
- Checks: `mise run build` 0 warnings; `mise run test` 401 + 157 + 1694 passed; `test:demo` Node 106 passed (the Python run has one failure that predates this change: the base commit still tracks `eng/vendor-cesium.py` and `third-party/CesiumJS`); `test:demo:browser` passed; `test:fidelity` 26 passed. 2D: 161 of 168 PNGs byte-identical to a render of the commit before and the other 7 are region 1001,1000 and its six ancestors, which two renders of the commit before also disagree on (5 of them in the pair compared).
