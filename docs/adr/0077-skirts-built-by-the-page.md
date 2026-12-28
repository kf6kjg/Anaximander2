# 0077. Skirts built by the page

- Status: Accepted
- Date: 2026-12-17
- Recorded: 2026-12-17
- Kind: Change
- Historical evidence: Not applicable
- Implementation:
  `eng/map-demo/view3d-wall.js` (`fadeDepth`, `wallBottom`, `borderLoops`, `buildWalls`: the geometry, engine-free), `view3d-tiles.js` (`prepareModel` drops the
  server's skirt mesh and adds the walls; `skirtMaterial(map, material)`; `createTileset({wallBottom})`; `tileset.walls`), `view3d-multicontent.js` (`tile.internal.anaxContent`,
  the index of the content being parsed), `view3d-page.js` (`wallBottom(look.parsed)`, `anax3d.skirts`), `view3d-water.js` (`FALLOFF` exported). **No server change:**
  the server still shipped its skirt primitive and its `_ANAXSKIRT` attribute, which the page ignored; [0078](0078-3d-output-trimmed-for-the-reference-page.md) has since stopped shipping them. Tests: `view3d-wall.test.js` (golden
  vectors: the fade depth, the bottom rule, a region tile, a corner, a parent with a hole, an edge below the bottom, no look), `view3d-multicontent.test.js`,
  `eng/test-demo-browser.mjs --only-3d` (the walls' geometry on a fixture, a cliff between two levels with no crack, a parent and its leaves, the GL memory after
  rebuilds). Dev-grid shots and frame times, below
  Amended by the amendment of 2026-12-17 (below): `view3d-wall.js` (`lowerBoxBottom`, `wallBoxPlugin`),
  `view3d-tiles.js` (the plugin registered; `tileset.walls.boxesLowered`). Tests: `view3d-wall.test.js`, `eng/test-demo-browser.mjs --only-3d` (every
  node's culling box reaches the bottom)
- Extends: [0071](0071-best-effort-3d-tiles-compatibility.md) (generic clients lose what the page does better), [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md),
  [0075](0075-skirts-drawn-by-the-page.md) (the skirt material stands), [0076](0076-water-and-ocean-drawn-by-the-page.md) (the look's water values and the ocean's height the rule reads)
- Supersedes: in part, [0058](0058-terrain-and-water-3d-tiles.md): the server writing skirts under every boundary edge of the surface. In part,
  [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md): the server's skirt bottoms, `min(0 m, edge terrain - 1 m)` per vertex.
  In part, [0074](0074-outward-skirts-as-a-darkening-cross-section.md): the server's skirt primitive and its bottoms. In part,
  [0075](0075-skirts-drawn-by-the-page.md): the server's skirt primitive, its `_ANAXSKIRT` attribute and its `TEXCOORD_0` at the edge. What stands from each: the surface mesh of
  0058; the outward winding, single-sidedness and the look-salt decision of 0072; the gradient rule of 0074; the whole skirt material of 0075 (the edge colour at a coarse mip,
  the gradient, the strata, `view3d-skirt.js` and its GLSL)
- Superseded by: None
- Extended by: [0101](0101-a-ray-in-water-ends-at-what-is-there.md): a ray in water meets these walls as the cliff a region ends in. (The shelf [0098](0098-one-sea-at-a-regions-edge.md) built beside them is gone.)

## Context

[0075](0075-skirts-drawn-by-the-page.md) moved the skirt's look to the page but left its geometry on the server: a second primitive per tile, with its own vertices, the drape
coordinate of the edge point and a depth per vertex, hung to [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md)'s bottoms
(0 m, or 1 m under an edge below 0). The owner decided (2026-12-16) that skirts leave the server entirely: a viewer's walls are a viewer's choice, and everything the page needs
to build them is in the terrain mesh it already has. Two things in the old shape also wanted a change:

- **The bottom.** A wall that stops at 0 m, 20 m under the ocean on the development grid, shows its bottom edge through the sea from a high, steep view: the water is
  not yet opaque at 20 m. The wall should hang to where the water has swallowed it.
- **Parents.** A parent tile's skirts hide the cracks between levels of detail, which come from edges, not regions, so they are needed along every tile edge.

## Decision

**The page builds the walls** (`view3d-wall.js`, `view3d-tiles.js` `prepareModel`). As each tile's model is parsed:

1. **The terrain** is the first mesh of a tile's first content (the first primitive of the glb), unless it carries `_ANAXWATER` or `_ANAXPANE`. The multiple-contents plugin sets
   `tile.internal.anaxContent` to the index of the content it is parsing, so structures (a later content) and the ocean's nodes get no walls.
2. **The border** is found from the terrain's indices: every directed edge `a -> b` of a triangle for which no triangle holds `b -> a`. This is the tile's own edge (a region
   tile's four sides; a parent's, simplified or not) and the edge of any hole in a parent where a child region is missing, which the server's skirts also covered. The page
   does not use the tile's box: the topology is exact where a box test needs a tolerance, and it finds the holes. The edges are chained into loops in the triangles'
   direction (lowest vertex first, so the same mesh gives the same loops). The terrain winds counter-clockwise seen from above, and glTF's y-up frame is a rotation of
   the grid's, so the outside of a border edge `a -> b` is on its right.
3. **The wall** has a top vertex at each border vertex (its position and terrain UV, depth 0) and a bottom vertex under it (the same UV, depth = the drop), shared by
   the two walls that meet there, so walls close at corners. Each edge is the quad of the server's skirt (`toTop, fromTop, fromLow` and `toTop, fromLow, toLow`), facing outward
   and single-sided. Its vertices carry `_anaxskirt`, the depth in metres below the column's top, which the server's primitive used to carry and the page now computes.
4. **One depth for every wall:** `bottom = oceanHeight - fadeDepth`.
   - `fadeDepth` is the vertical depth at which the grid default look's water transmittance straight down, `0.98 ** (l * kd)` (the water shader's own falloff, `FALLOFF`),
     falls below 1/255, rounded up to the next 10 m: `l = ln 255 / (kd * -ln 0.98)`.
   - `kd` is `2 ** (thick / 128 - 24)` from the water `thick` of the grid default look (the void's look, `parsed.looks[parsed.void]`) in the shipped, jittered look file
     ([0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md)), not a design constant of the page.
   - The development grid's `thick` is 3200: `kd` 2, `l` 137.1 m, **fade depth 140 m, bottoms at -120 m**.
   - A look with almost no absorption would give a depth of kilometres, so the page caps it at 1000 m (`MAX_FADE_DEPTH`; kd under about 0.28). That cap is the page's own limit.
   - **With no water look (schema 2), no look file or no ocean height in the index, the bottom is 0 m**, the old floor.
5. **Where an edge is already lower than the bottom** there is no wall: a border vertex at or below the bottom has no column, a segment between two such vertices is left out,
   and an edge that climbs through the bottom gets one triangle that ends where it crosses (a vertex of its own at that point, its UV interpolated, depth 0). No wall vertex is
   ever lower than the bottom and none is higher than its terrain.
6. **The material is 0075's, unchanged** (`skirtMaterial(map)`: the page's shader, single-sided, from the terrain's own drape). A terrain whose material has no picture (a test
   fixture) gets a single-sided copy of its own material. The wall is a mesh beside the terrain mesh (same parent and local transform), tagged `userData.anaxKind = 'skirt'`
   and named `anax-wall`, drawn in the opaque pass: the haze pass, the water pass's reading of the opaque layer, the per-plane clip (`u_clip`), picking and
   `sampleHeight` see it as they saw the server's skirt.

**The server's skirt is ignored.** The page recognises the server's skirt primitive by the vertex attribute `_ANAXSKIRT` (lower-cased by the loader) on a mesh. It removes that mesh from the
tile's scene as the model is parsed, before the renderer records the model's resources, so it is never uploaded or drawn, and counts it (`anax3d.skirts.dropped`). The server still writes the
primitive until ADR 0078 drops it (and raises the `BakeVersion`); the `_ANAXSKIRT` row of the conventions table says so.

**Ownership.** The walls' geometry and material are made in the renderer's `processTileModel` hook, so the renderer records them with the tile's own resources and disposes
them with the tile; the drape they read is the terrain's own texture, which the renderer already tracks. The browser check rebuilds the tileset three times and
requires the GL textures, geometries and programs to return to their baseline.

## Amendment 2026-12-17: the boxes reach the walls' bottom

The walls hang below the terrain to the bottom, but the renderer culls a tile by its node's box, which the server draws around what it ships. Once
ADR 0078 stops shipping skirts, those boxes start at the surface (about 21 m on the development grid), so a coastal tile and its walls could be
culled from a low view over the void while its walls are in view. As the renderer reads each node, the page lowers the bottom of
the node's box, and of a content's own box, to the walls' bottom and keeps the top (`wallBoxPlugin`, a `preprocessNode` hook that runs before the
three.js renderer builds the culling volume). A translation's height is taken into account, and a node under a rotation keeps its box (the server
writes none). The page's own reads of the index (`regionTops`, the first view) are unchanged. No server change. The mechanism shows on the test
fixture's boxes, which already start near the terrain, so the guard does not need R's output.

## Consequences

- **Generic clients lose the skirts** once ADR 0078 stops shipping the primitive: cracks show between levels of detail and a region beside the void has the paper edge. Accepted
  under [0071](0071-best-effort-3d-tiles-compatibility.md); [docs/map-demo.md](../map-demo.md) says what the page does so a viewer can do the same. Until R, a generic client still sees the server's.
- **Deeper walls.** A wall beside the void is a cliff from the land down to -120 m instead of 0 m on the development grid. Seen through the ocean from a steep view its foot is
  gone: the water's transmittance straight down is below one level of an 8-bit channel at that depth, so no bottom edge shows through the sea.
- **Cost.** A wall is built once per tile, on the main thread, from arrays the loader already holds: the work is linear in the border's vertex count (a region tile's border is a few hundred
  vertices). The walls' vertices are in memory beside the terrain's. A tile's `boundingVolume` still covers the terrain and the server's skirts; a wall below it is culled with the tile.
- **A parent's holes get walls** (as the server's did), and a parent over regions of different heights gets walls along its own edge, where the server's walls were along the same edges.
- The depth is one number for the grid. A region whose own water is deeper than the ocean's fade still shows its bed's cliff below the sea at that region's own water, not the ocean's.
- 2D output and every 3D file are unchanged (no server change in this stage).

## Evidence

- Tests above. `view3d-wall.test.js`: the fade depth for kd 0.5, 1, 2 (140 m), 4 and the cap; the bottom for the development grid (-120 m), no ocean, no water look and no look; a region
  tile (one loop of 8 border points, 16 vertices, 16 triangles, every face outward, no vertex below the bottom, the terrain's own UVs); a corner; a parent with a missing child (one
  loop of 8 with the hole's walls facing the hole); a tile with a hole in its middle (two loops of opposite sign); an edge below the bottom (no wall; the crossing triangles);
  no look; 32-bit indices.
- Checks (final round): `mise run build` 0 warnings; `test:demo` 157 Node tests (11 new) and 30 Python; `test:fidelity` 26; `test:demo:browser` full passed (a first run failed on an unrelated compass-gesture
  timing; the retry passed). On the real development-grid render the page's walls at bottom 0 equal the server's skirt triangles exactly (14,964 triangles over 49 tiles, same facing); at -120 m the lowest
  vertex is -120. Frame times on the five spike views are unchanged within noise (for example coast 628.6 ms against 629.1 before).
