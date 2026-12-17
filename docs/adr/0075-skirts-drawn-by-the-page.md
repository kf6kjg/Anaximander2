# 0075. Skirts drawn by the page

- Status: Accepted; partly superseded by 0077
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/TileMesh.cs` (`SkirtVertex` with a drape coordinate and a depth,
  `AddWall`; `SkirtShade`, `SkirtColumns`, `EdgeColour` and `Linear` are gone), `Tiles3D/DrapeEdge.cs` removed, `Tiles3D/Glb.cs` (`SkirtAttribute`, `WriteSkirt`,
  `WriteSkirtPrimitive`, `WriteSkirtMaterial`; `Read` returns `SkirtTexCoords` and `SkirtDepths` in place of `SkirtColors`), `FileIO/RegionTilesetOutput.cs`,
  `Structures/StructureBake.cs` (`BakeVersion` 9, so every region tile is drawn again once), `eng/map-demo/view3d-skirt.js` (the arithmetic),
  `view3d-skirt-glsl.js` (the GLSL), `view3d-tiles.js` (`skirtMaterial`, `prepareModel`), `view3d-page.js` (`?strata=off`, `anax3d.setStrata`),
  `view3d-logic.js` (`skirtColorsToDisplay` removed), `eng/fidelity/fidglb.py`. Tests: `OceanTilesTests` (`SkirtBottomsFollowTheirOwnEdgeVertexNotTheRegion`,
  `SkirtsFaceOutwardAndTheTerrainMaterialIsSingleSided`, `SkirtsCarryTheEdgesDrapeCoordinateAndTheirDepthBelowTheirTop`,
  `ASkirtDepthIsMeasuredFromItsOwnColumnsTopWhereTheEdgeSlopes`, `TheTerrainPrimitiveHoldsNoWallsAndTheSkirtPrimitiveRoundTrips`, the parent floor test),
  `view3d-skirt.test.js` (golden vectors), `eng/test-demo-browser.mjs --only-3d` (drawn pixels against the reference). Dev-grid render, glTF-Validator and
  headless-Chrome screenshots, below
- Extends: [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md) (the bottoms' rule stands),
  [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md) (the page's colour convention: display values drawn raw; the opaque pass the haze pass reads)
- Supersedes: in part, [0074](0074-outward-skirts-as-a-darkening-cross-section.md): the baked `COLOR_0` (the mean of the drape along the edge in 8 m columns,
  stored in linear light), the four rows per column (the rows at 10 m and 20 m), `DrapeEdge`, the page's `skirtColorsToDisplay`, and `BakeVersion` 8. Its gradient
  rule, the skirt as a primitive of its own, the unlit single-sided material, the outward winding, the bottoms and "no new data" stand
- Superseded by: in part, [0077](0077-skirts-built-by-the-page.md): the server's skirt primitive and its `_ANAXSKIRT` attribute, `TEXCOORD_0` at the edge and the tile's own wall vertices (the page builds the walls, with the border vertex's terrain UV and a depth computed per vertex, and ignores the server's primitive until [0078](0078-3d-output-trimmed-for-the-reference-page.md) stops shipping it). The page's skirt material (the edge colour at a coarse mip, the gradient, the strata, the skirt module and its GLSL) is unchanged and stands

## Context

[0074](0074-outward-skirts-as-a-darkening-cross-section.md) baked the skirt's look into the tile: a colour per 8 m column, darkened on three rows and blended
by the graphics hardware between vertices. The owner looked at it (2026-12-16) and found "a LOT of blur", soft vertical smears that "don't look like a slice
of ground", and said that "this could easily be a client effect". The look is a viewer's choice: a vertex colour at 8 m cannot hold a sharp edge colour or a layered
texture, and every byte of it was spent on a look only this page draws.

## Decision

**The server ships geometry and one number.** The skirt stays a primitive of its own: unlit, single-sided, outward, hanging to 0072's bottoms. Its vertices
are `POSITION`, `TEXCOORD_0` and `_ANAXSKIRT` (a glTF attribute with the `_` prefix that the specification allows for application data; float32, one per vertex).

- `TEXCOORD_0` is the drape coordinate of the edge point the vertex hangs from: the same value at the top and at the bottom of a column, so the wall shows the
  drape's edge texel at every height. It is the coordinate the terrain primitive has at that vertex, so the wall adds no data the tile does not already ship.
- `_ANAXSKIRT` is the vertex's depth in metres below its column's edge top: 0 at the top vertex, the wall's height (at least 1 m) at the bottom. The depth is linear
  in the plane of the wall, so the hardware's interpolation across a wall whose two ends hang to different heights is exact.
- The skirt material is the terrain's own picture (texture 0: the drape, or the bed in a tile with water), unlit and single-sided. A client that ignores
  `_ANAXSKIRT` shows the edge texel's colour down the wall, the look 0074 replaced.
- No `COLOR_0`, no columns of 8 m and no rows at 10 m and 20 m: a top and a bottom vertex per surface vertex on the edge, shared by the walls that meet there.
  A tile's height range still includes the skirts. `StructureBake.BakeVersion` is 9, so every region tile and parent is drawn again once.

**The page draws it** (`view3d-tiles.js` `skirtMaterial`, GLSL in `view3d-skirt-glsl.js`). A mesh whose geometry has `_anaxskirt` (three's loader lower-cases
the name) is tagged `userData.anaxKind = 'skirt'` and given an unlit `RawShaderMaterial` built from the loader's own material for the primitive (its `map` and
sidedness). It is drawn in the opaque pass, so the haze pass ([0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md)) hazes it like any surface and the depth readback behind picking sees it. Per pixel:

1. **The edge colour** is the drape at the skirt's coordinate read with `textureLod` at the level the screen would pick (never below 0) plus `MIP_BIAS` 4.5 levels,
   at most `MIP_CAP` 6. At 0.25 m a texel the colour averages about 6 m of edge, with no per-texel stripes; the cap keeps a skirt seen from afar from taking the
   colour of land far inland. A parent's drape has coarser texels, so its average is longer, and parents are seen from further away.
2. **The gradient** is 0074's rule unchanged: `1 - 0.65 * min(depth, 20) / 20`, multiplied into display values (the page draws display values raw, ADR 0073).
   At the top it is 1 and from 20 m down 0.35, exactly what 0074 showed at those depths. A shallow wall is only a touch darker at its foot.
3. **The strata**, a lightness factor of the grid position alone. Three layers of 3.1 m, 0.95 m and 0.33 m (a layer's lightness is a hash of its number, blending
   into the next layer over a quarter of its thickness), their boundaries bent by slow noise so the thickness varies and by two wave fields of the grid's x and y
   (plane waves of 128, 43 and 26 m and similar, at most 1.55 m of height) so they undulate along the wall, and two grains of smooth noise at 6 cm and 2.4 cm.
   The amplitudes are 0.045, 0.032, 0.02, 0.012 and 0.01: at most plus or minus 11.9 % lightness, a few percent as a rule. It is a multiplier, so the layers keep the
   edge colour's hue. It is deterministic (integer hash arithmetic, the same in JS and on the GPU), takes nothing from the region but the edge colour, and is periodic
   over 1024 m in x and y with a coordinate reduced into that period before any float arithmetic, so it is continuous across tile and region seams and keeps its
   precision at grid coordinates of 256000 m. The engine origin's remainder modulo 1024 is a uniform (`u_gridOffset`).

`/3d?strata=off` and `anax3d.setStrata(false)` draw the edge colour and gradient without the strata (`anax3d.strata` reports it); the shots below show both.

**Where the arithmetic lives.** `view3d-skirt.js` is the arithmetic (`shade`, `mipLevel`, `hash`, `noise`, `band`, `waves`, `strata`, `skirtColour`), engine-free, with golden
vectors in `view3d-skirt.test.js`; `view3d-skirt-glsl.js` is the same text in GLSL with the constants interpolated from it. The test pins the constants, the hash's
multipliers and shifts and the structure of the shader; `--only-3d` compares drawn pixels on a fixture wall with `skirtColour` for the picked point (strata on and off).

## Consequences

- The skirt's look is the page's to change; a later look (a second palette, a lit cross-section) needs no server change and no new tiles. The wire format
  (`TEXCOORD_0`, `_ANAXSKIRT`) is a convention recorded in `docs/map-demo.md`.
- Bytes. Terrain tiles of the development grid: leaves 3,724,612 B (0074: 3,926,336; before 0074: 3,690,092), parents 2,503,476 (0074: 3,004,048; before: 2,287,952),
  the whole 3D folder 22,776,666 B (0074: 23,478,962 in the same session; before 0074: 22,522,862). A skirt vertex is 24 B (position, drape coordinate, depth) and an edge needs a top and a bottom
  per surface vertex, where 0074 had four 24 B vertices per 8 m column.
- The page's skirt is a `RawShaderMaterial`, not the loader's `MeshBasicMaterial`; every other client keeps the unlit textured wall. A skirt whose material has no
  texture is left as the loader made it (the server always writes one).
- 2D output is untouched: all 168 PNGs of the development grid render are byte-identical to a render of the commit before.
- Only the shots show what the strata look like, on software WebGL only; a different GPU's derivative and mip rules can shift the edge colour a little.
- The strata are a design constant of the page: their amplitudes, scales and the mip bias are in `view3d-skirt.js` and change the look only.

## Evidence

- Tests above; glTF-Validator (npm `gltf-validator` 2.0.0-dev.3.10) on all 49 terrain tiles of the development grid render: 0 errors, 0 warnings (132 infos, as
  before: an unsupported extension and unused objects). `_ANAXSKIRT` is a valid custom attribute.
- Shots of the development grid (read-only database, disposable output, the page served by the worktree's own `eng/demo.py`) (not
  committed), the four views of 0074 (`1-slab-1010-west`, `2-void-west-of-1000`, `3-cliff-1021-east`,
  `4-slab-1000-west-high`) and two close, low views of a corner, the water slab of region 1010,1000 (`5-slab-1010-corner-close`, the wall filling the frame) and region
  1000,1000, whose land stands only a few metres above the water (`6-slab-1000-corner-close`), each with the strata and plain. The strata were kept: they read as
  faint, wavy sedimentary layers on a wall and do not look fake in any of the six views.
- Checks: see the commit that implements this record.
