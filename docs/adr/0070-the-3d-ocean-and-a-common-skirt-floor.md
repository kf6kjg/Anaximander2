# 0070. The 3D ocean, water fogged along the view path, and a common skirt floor

- Status: Accepted; partly superseded by 0073, 0076, 0078, 0098 and 0101
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner design 2026-12-14; owner 2026-12-16 for the skirt floor and for the two water-surface
  reports: `Tiles3D/OceanMesh.cs` (new), `Glb.WriteOcean`, `Tileset` (owned names `ocean-ring-<x>-<y>-<hash16>.glb` and `ocean-far-<hash16>.glb`, root
  children, `extras.anaximander.ocean`), `FileIO/RegionTilesetOutput.cs` (`BuildOcean`, retention and cleanup), `FileIO/OceanRingOutput.ThreeDInput`,
  `Program` (the `Ocean` hook), `TileMesh.SkirtLevel`, `Environment/WaterView.cs` (ocean, scene-depth path and bed trust in the reference); the page's
  `eng/map-demo/view3d-water.js`, `view3d-aerial.js` (the void's fog box and plane), `view3d-app.js`, and the `/3d/ocean-*.glb` routes in
  `eng/demo.py`. Container-free C# and Node tests (golden vectors from the C# reference), a headless-Chrome check, a read-only development-grid
  publish. Not run on a hardware GPU or an
  operator grid
- Extends: [0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md) (the 2D ring and far tile become the 3D ocean's fallback pictures
  and its ripple fade), [0058](0058-terrain-and-water-3d-tiles.md) (a second family of owned content in `3d/`), [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md)
  (the void gets the default look's fog box), [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md) (the same shader on the ocean; the gap
  at the void closed; the water's fog follows the view ray)
- Supersedes: in part, [0058](0058-terrain-and-water-3d-tiles.md): "skirts 1 m below the mesh's lowest point" (now a common floor of 0 m, below that
  only for a region with ground below 0). In part, [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md): "the void has no fog box" (with the 3D
  ocean it has the grid default's). In part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): "fog by the property texture's depth"
  (the view path from the scene depth where there is one, the property depth otherwise) and "the gap at the void stays until the ocean" (closed)
- Superseded by: in part, [0071](0071-best-effort-3d-tiles-compatibility.md): the generic-client constraint behind this choice is relaxed to best effort (the implementation stands until a later change replaces it). In part, [0072](0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md): "a region below 0 hangs its skirts 1 m below its own lowest point" (now per edge vertex, `min(0, top - 1)`) and the terrain primitive's double-sided material (now single-sided). In part, [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md): the Cesium scene-depth plumbing the water and the ocean's page code used (rewritten for three.js in a later stage; the ocean, the view-path fog and the skirt floor stand). In part, [0076](0076-water-and-ocean-drawn-by-the-page.md): `bedTrust` and the flat-bed path on the page (what is behind is what the page drew there), and the short path where the view through the water reaches nothing (now infinitely deep). In part, [0078](0078-3d-output-trimmed-for-the-reference-page.md): the ring tiles and the far tile with their pictures and ripple values (one plain flat-coloured ocean tile replaces them), the common skirt floor (the server writes no skirts) and `WaterView.BedTrust`.
  In part, [0098](0098-one-sea-at-a-regions-edge.md) (2026-12-22): the ocean has the grid default's look everywhere and lies over nothing beside a region at its level (it takes that region's water look near it; the shelf 0098 laid under it is gone, [0101](0101-a-ray-in-water-ends-at-what-is-there.md)). In part, [0101](0101-a-ray-in-water-ends-at-what-is-there.md) as amended 2026-12-28: the known limit that the ocean has no side over a pit

## Context

**The ocean.** 2D has an ocean (ADR 0051: a repeating far tile and a ring of real tiles next to the regions). The 3D tileset ended at the regions'
edges: over the void the page showed the sky's colour as a flat background, and ADR 0068's side panes left the side under a region's water open
where it stood within 0.25 m of the ocean height. Owner design, 2026-12-14: bottomless water at the default water height (20 m) under the grid's
default environment, reaching the horizon and meeting each region's water at its edge; [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md)'s page shader with ripples strongest at coasts and fading
to open sea, as 2D's ring does; a baked fallback for any other 3D Tiles client (the ring pictures near coasts, the repeating far tile beyond); only
derived values shipped (artist data never raw); owned names, retention and cleanup as 0058 and 0064; generic clients must load it with no
extension they lack.

**The skirt floor.** Skirts hung 1 m below each tile's own lowest point, so the bottoms of neighbouring regions differ. Owner, 2026-12-16: if terrain
cannot go below 0 on a Halcyon grid, every skirt floor is 0 m. The question was settled in Halcyon (read only, commit `d86b4bbb1`):

- The viewer's paint brush cannot go below 0: `Halcyon.Region/CoreModules/World/Terrain/PaintBrushes/LowerSphere.cs:74-78` clamps `newz < 0.0` to 0;
  `NoiseSphere.cs:85-88` and `SmoothSphere.cs:84-87` only write when `newz > 0`.
- Nothing else does: `FloodBrushes/LowerArea.cs` (`map[x,y] -= strength`, the viewer's "lower area"), the indexer of `TerrainChannel.cs` (rejects only
  NaN and infinity), the console and API commands in `TerrainModule.cs` (`Lower`, `Elevate`, `Multiply`, `Fill`, `Rescale` with a negative minimum) and the
  float import of `RAW32.cs` (`ReadSingle`) all store negative heights; only `SetTerrain` (the API path, `TerrainModule.cs:652`) refuses `height < 0`.
  LLRAW bytes are non-negative.
- The estate limits are deltas from the revert map, not absolute (`LimitChannelChanges`, `RegionSettings.cs:302-315`: raise +100, lower -100 by
  default). The server therefore has no absolute lower bound.
- Stored terrain is 256 x 256 doubles (`MySQLRegionData.cs:2211-2228`), exact 0 written as `double.Epsilon`. On the development grid (SELECT only,
  14 terrain rows decoded) the lowest value is 0 and no region has a negative one; two regions have cells at 0.

**The water surface reports (owner, 2026-12-16).** On the page with the shader on, the pond in region 1021,1001 showed lighter and darker rectangles with
straight edges near the shadows of a beam, two posts and a red cube, and the pit and shaft in region 1010,1000 left a dark, blurred impression on the
water over their footprints, not where the eye looks through the water to the floor. Diagnosis:

- The sun's lit share is used only in the glint term (page and reference alike); it is not the cause.
- 0068's page fogged each water fragment by the vertical depth stored under the surface point, as if the bed behind were directly below it. At an
  oblique angle the ray reaches the bed elsewhere, so a deep footprint darkened the surface above it, blurred by the filter (1010,1000).
- The blend (alpha and colour) was made exact at the bed colour in the property texture under the surface point. Where the ray reaches something
  else (the cube's top above a bed picture that holds the cube's own dark footprint: 1021,1001) the actual colour behind differs from that bed colour
  by the cube's brightness, and `alpha C + (1 - alpha) B` is off by `slope (B - b0)`: a lit rectangle over a dark footprint.

## Decision

**The ocean's tiles.** With environments enabled and a look file, the tileset gains children of the root beside the region tree, each a flat opaque,
unlit, double-sided single primitive at 20 m with `geometricError` 0: one **ring tile** `ocean-ring-<x>-<y>-<hash16>.glb` for each position the 2D ring
draws and that is not a region (256 m square, 16 m vertex spacing, the 2D ring tile's picture as a JPEG q85 copy, clamped), and one **far tile**
`ocean-far-<hash16>.glb` (rectangles, runs of a row joined, over every 256 m cell within 128 cells, about 32 km, of the regions and drawn ring tiles
except those cells; the 2D far tile's picture, repeating, one picture per 256 m, row 0 north). The pictures come only from the 2D output's own manifest
entries (ours, the current scheme, regular files), never an operator's file; a ring picture that cannot be read leaves its position to the far tile.
Each primitive carries `_ANAXWATER` = 2 + a ripple strength (1 at a region's edge, 0 from 256 m, `1 - OceanRing.Weight`; 0 on the far tile) and the
water property texture (a 1 x 1 PNG: full depth and lit, `bed` from the picture), so CesiumJS keeps the custom shader on it and a generic client
ignores all of it. The root's `extras.anaximander.ocean` is `{height}`; each ocean node's `extras.anaximander.ocean` is `{kind, x, y, source}`. The
names are content-addressed and owned like terrain names: written before the index, named by it, kept 24 h after it stops naming them (monotonic
clock) and removed only by an authoritative commit from a directory snapshot, never any other name; a tile whose source (ring picture key, mask, layout,
encoding) is the published one's and whose file is intact is kept as it is.

**The ocean's shading.** The page shades an ocean fragment with the water shader over nothing (bed 0, path 4096 m: bottomless), opaque so it writes
depth, with each wave layer's normal scaled by `keep = 0.35 + 0.65 ripple` (`FAR_RIPPLE` 0.35, a design choice of this application, not a viewer
constant). `?water=off` shows the baked pictures. Derived values only: the look file's integer codes, nothing new.

**The void.** The aerial pass gives a column with no region (texel state -3) a fog box and a water plane at the ocean's height with the grid default's look
and `reach`, as a region has (`voidBox`), and takes the walk past its 64-column bound to run on through the void, so the far ocean and the sky above it
are hazed to the horizon and meet the sky table. With no ocean tiles in the index the void has neither, as before.

**The gap.** The opaque ocean covers the void side of a region's edge: no pane is needed where the region's water is within 0.25 m of 20 m, and none is
added. Known limit: where a region's water is more than 0.25 m **below** 20 m at an edge beside the void, the ocean stands above it with no side
(the ocean is the higher), as the viewer's would (a fault by the owner's rule of 2026-12-21, mended on 2026-12-28: the page builds the ocean's side,
[0101](0101-a-ray-in-water-ends-at-what-is-there.md) amended); panes for water above 20 m are ADR 0068's.

**The skirt floor.** Every skirt hangs to 0 m (`TileMesh.SkirtFloor`); a region with ground below 0 hangs its skirts 1 m below its own lowest point
(`SkirtLevel`: `lowest >= 0 ? 0 : lowest - 1`), because the server has no lower bound (above). A wall whose two top vertices are already at the floor
has no triangles. Parents use the same rule on their own surface. Seams stay closed (skirts are vertical and add nothing to the surface); 2D is
unchanged.

**The water's fog follows the view path.** The shader reads the scene depth of the opaque pass behind the surface (`czm_globeDepthTexture`, the
depth the viewer's water also reads) and fogs along the length of the view ray from the surface point to it, clamped to 0.1 to 4096 m, with E1's
terms unchanged. Where nothing was drawn behind (the sky) it keeps the flat-bed path from the property texture's depth. The bed picture's colour under
the surface point is trusted by `bedTrust` (1 where that path is within 5 % of the flat-bed path and the ray runs under 0.25 m sideways, 0 beyond 30 %
and 1.5 m, smoothstep between) and `b0 = 0.5 + (bed - 0.5) trust`; at trust 0 the page assumes a mid grey and lets what is behind show through
linearly. The reference (`WaterView.Shade`, `Inputs.Path`, `BedTrust`) and the page mirror share golden vectors. Straight down onto the bed (path
equal to the flat path) the result is 0068's, exactly.

**A departure from the first hypothesis (2026-12-16).** The suggested post-process (fog each pixel under a region's water plane by its true
length) was not used: the post-process receives the water already blended with the bed, so a fog applied there also fogs the surface's reflection and
glint (at depth the surface would show only fog colour), and un-mixing them needs the surface pass's terms and the surface share, which only the
water primitive has. Reading the scene depth in the water shader gives the same true path with the terms in the one place. The pass's existing
water-plane and fog-box walk is unchanged.

## Consequences

- A region leaf is unchanged except its skirts (0 m instead of 1 m below its lowest point). The ocean adds one tile per ring position (about 100 KB
  each: the 2D ring picture at the configured PixelScale, 512 px on the development grid, as a JPEG) and the far tile (about 97 KB). Development grid: 72 ring
  tiles (7,167,928 B in all, largest 101,236 B) and one far tile (96,580 B). No file is over 2 MB (the largest, a structure file, is 1,989,180 B).
- The far ocean ends at about 32 km: past it the page shows the horizon colour, and the walk past 64 columns assumes void (a region more than 16 km away
  along a sightline, behind others' columns, is not seen by the haze).
- On the page the ocean is the first opaque surface to cover the void: the sky and haze behind it are the default look's. A viewer that supports
  neither the extension nor the marker draws the ring and far pictures flat and lit as baked.
- The skirt floor is 0 on every grid we know; a grid with negative terrain gets per-region floors where needed. Owner decision point if one common
  floor (the lowest of all regions) is preferred for a grid with negative ground.
- Water fog along the true path removes the oblique overdarkening, and bed shadows seen through the water remain (expected: the lit bed is the bed's).
  Where the ray hits a submerged object the object shows with 0068's fog length, not the footprint's. The page needs `czm_globeDepthTexture`, which
  CesiumJS fills with the opaque 3D Tiles depth before its translucent pass (checked on 1.148.1; a Cesium that does not would keep the flat-bed path).
- The ocean has no animation and no refraction, as the water; waves are the same static layers at time 0.

## Evidence

- Halcyon read-only (commit `d86b4bbb1`): the files and lines above. Dev grid `halcyon_rdb`: terrain minimum 0, no negative; limits +100/-100.
- Tests: `OceanTilesTests` (ring and far geometry, ripple fade, marker values, opaque material, owned names, commit, reuse, retention and cleanup that
  never touch operator files, a ring picture that cannot be read, no look file, skirt floor and parents); `WaterViewTests` (ocean, bottomless, ripple
  clamp, bed trust, golden vectors); `Tiles3DTests`; `view3d-water.test.js` (mirror against golden vectors for water, scene path and ocean); `view3d-aerial.test.js`
  (void box, window states, sightline through the void to the horizon).
- Pending: a hardware GPU and an owner viewer comparison of the ocean.

## Amendment 2026-12-22: the ocean's height is fixed

The owner's rules of 2026-12-20 and 2026-12-21, recorded in [0098](0098-one-sea-at-a-regions-edge.md): the ocean keeps one height and never follows, curves or steps toward a region's water; a region at another level stands as a column over it or a pit
under it; and a pane stands only across the span between two different levels. Over a pit that pane is the ocean's own, built by the page since 2026-12-28 ([0101](0101-a-ray-in-water-ends-at-what-is-there.md), amended). What the ocean looks like beside a region at its own level is that record's.
