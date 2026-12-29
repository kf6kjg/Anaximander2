# 0101. A ray in water ends at what is there

- Status: Accepted
- Date: 2026-12-27; amended 2026-12-28
- Recorded: 2026-12-27
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the page only; the tiles do not change. `eng/map-demo/view3d-water-ray.js` (new: `waterRay` and its parts), `followRay` and `sunShareAt` in `view3d-water-glsl.js`,
  `view3d-ocean-looks.js` (new: what is left of 0098's module, the water look near land), `view3d-water-pass.js` (`u_bottom`); the shelf is gone from `view3d-tiles.js`, `view3d-engine.js`,
  `view3d-planes.js` and `view3d-page.js`. Tests: `view3d-water-ray.test.js`, `view3d-ocean-looks.test.js`, `eng/coast-seam.mjs` with its fixtures in `eng/test-demo-browser.mjs`. Amended:
  `view3d-ocean-sides.js` (new: `buildOceanSides`), the shader kind `side` in `view3d-water-glsl.js`, `view3d-tiles.js`, `view3d-water-pass.js`, `view3d-planes.js` and `view3d-reflect.js` (`floor`), `view3d-wall.js` (`raiseBoxTop`),
  with `view3d-ocean-sides.test.js` and the fixture of a pit in the browser check
- Extends: [0077](0077-skirts-built-by-the-page.md) (its walls are the cliffs a ray meets), [0087](0087-underwater-sunlight.md) (caustics on any ground seen under water)
- Supersedes: in part, [0098](0098-one-sea-at-a-regions-edge.md): the sea floor drawn outside regions (the shelf), the mirrored bed at an open face, the measure that held an edge to be invisible. In part,
  [0076](0076-water-and-ocean-drawn-by-the-page.md): the edge fade, the ocean's bend within 64 m of land alone, a ray that leaves an open face unbent. In part, as amended, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): no side of the ocean over a pit
- Superseded by: None

## Context

[0098](0098-one-sea-at-a-regions-edge.md) read the owner's remark that ocean and region water did not follow the same rules as a wish for one sea floor, and drew one that does not exist: 64 m of slope outside every region
at the ocean's level, textured with the region's ground mirrored at its edge. A breakwater near an edge had a drowned twin beside it, and where the slope stopped beside a neighbour it left a jagged dark notch.

The owner, 2026-12-27: "just because water is above ocean it shouldn't render using a totally different shader suite than water in regions - some rays might intersect the top of the land, that vertical cliff under it, some
fall into the depths, and some exit the side of elevated water and then potentially intersect with anything." And on the outline a region then shows: "Standing out as raised pillars under the water is expected."

The world behind that: a region ends in a vertical cliff a long way down; the ocean has one height; a wall of water stands only between different water levels.

Where the kinds of water differed, and why:

| What | Region surface and pane | Ocean | Reason |
| --- | --- | --- | --- |
| Finding the ground | The tile's own depth picture | A march through what the camera sees | Physical: the ocean has no tile. Kept |
| Past the tile's edge | An invented floor, a mirrored bed, a 4 m fade to the unbent ray, or the unbent ray, by case | The same march | None |
| Bend | Everywhere | Within 32 m of land, gone by 64 m | Cost |
| Leaving through a side | Unbent, or the bed mirrored in water up to 64 m deep | Unbent | None |
| Caustics | On the tile's bed | On anything within 64 m of a level region | None |
| Waves | Whole | Flatter away from land | The open sea's look ([0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)). Kept |
| Reflection of a face | Fresnel, no waves | The viewer's table | The owner's pane contract ([0076](0076-water-and-ocean-drawn-by-the-page.md)). Kept |

## Decision

**One path for every water.** A region's surface, raised water, a pane and the ocean follow the view ray by the same code. A ray in water ends only at something that exists: the ground, the cliff under a region's edge, a
structure or a plant, or at nothing. Nothing shows the water's own deep colour, never the clear colour, the sky or a texel stretched past an edge.

It runs in legs, at most three in the water and one in the air:

- **In the water** a leg is traced against the bed of the surface's own tile, if it has one, and against the structure field. Past the tile it is marched through the depth the opaque pass drew. It goes through any column whose
  water it enters, a neighbour's or the ocean's, and no farther than the water lets one level in 255 through. A point it meets must stand in the 256 m column the ray is in, so a ray that
  has gone out over an edge does not meet the rim it left.
- **At the water's surface or an open side** it is bent into the air by Snell's law, or reflected whole beyond the critical angle and goes on in the water. Water levels up to 0.25 m apart have no side between them, as they have no
  pane.
- **In the air** it meets what the opaque pass drew (land, buildings), else the next water below, else the sky. That water is drawn flat, under its own look, over what is drawn under it.

So a region ray that leaves its square under water at the ocean's level goes on through the ocean; an ocean ray meets the cliff or passes over the edge onto the bed.

**The shelf is gone**: its geometry, its camera layer, its branches in the shaders and `?shelf=`. Nothing is drawn outside a region's square under water but its cliff.

**A region at the ocean's level shows as a pillar**: its lit ground on top, the cliff at the edge, deep water beyond. That outline is its real shape and is not softened.

**The water's own look still changes over 128 m** between a region and the ocean (0098's `oceanLooks`). It covers the fog, the reflectance, the sun and the display step: two waters of different colour have no line between them at the
surface. It adds nothing under the water and does not hide the pillar.

**Caustics** fall on any ground seen under water. Off the surface's own tile its sun share is not known and is taken as whole; the cliff has none.

## Consequences

What the data cannot say, and what is shown instead:

- The march knows only what the camera sees. Where a ray's first leg goes behind something or off the screen on its way into a region, the unbent ray's pixel is shown: a thing that is there, a little out of place. Near the
  screen's edge the view slides to it over 6 % of the screen. Any other ray that is lost shows the deep colour in the water, and the water or sky ahead in the air.
- The next water below, seen through an open side, has no waves and no reflections of land, and its ground is seen through it unbent.
- A ray reflected at an open side is traced in the tile of the surface it entered. In a neighbour's tile it finds only what the camera sees.
- Of a ray that leaves the water only the part that goes out is followed. What the surface sends back into the water (a fiftieth straight on, all of it at the critical angle) shows as the deep colour.
- With refraction off no ground carries caustics, a region's or the ocean's: the water then does not know what it shows.
- Ground met by the march may lie in shade and still show caustics; a structure met by it may show them twice, its own and the water's.
- A camera under water is not provided for. (In a pit the ocean's cut side had no wall when this was written; it has one since the amendment below.)

Rejected:

- **Softening the pillar's edge**, by a fade or a floor: it hides the region's real shape. The owner expects to see it.
- **A texture of every region's edge heights** for the ocean's shader, to know cliffs the camera does not see: the cliff that matters is the one the camera looks at.

## Evidence

The browser check's fixtures on an NVIDIA RTX 4070 Ti: regions with flat and climbing beds in the ocean, seen from both sides of their edges, across a corner, beside a beach, from low over the ocean and straight down. The
measure (`eng/coast-seam.mjs`) compares the length of water in front of what is seen, pixel by pixel, with a world that holds the regions' ground, their cliffs and nothing else; draws the frame again with another clear colour; and
compares neighbouring pixels across the line.

- Ground, cliff and deep water stand where the reference puts them within 2.3 levels of 255 in all nine views. No pixel changes with the clear colour. Neighbours across the line differ by at most 0.9 levels.
- All nine views fail on the page as it was: what it shows under the ocean is the floor that is not there.
- The drawn water against the reference (`waterRay`), region surface, pane and ocean: worst 2.4 levels, mean 0.4 to 1.4.
- A building behind a column of clear water shows through both its sides at the width Snell's law gives, within 3 pixels.
- Node vectors hold each end of a ray: ground, cliff, nothing, a neighbour, land, a building, lower water, the sky, whole reflection; and that nothing is met outside a region's square under water but its cliff.

Frame cost on the same card, by the card's own timer, both pages at rest and measured in turns while the machine was busy (the median ratio to the page before; milliseconds are the lower quartile). The memory budget for tiles was raised, because without the shelf a view near the
budget is drawn with finer tiles than before:

| View | Before (ms) | After (ms) | Ratio |
| --- | ---: | ---: | ---: |
| The breakwater, a corner of four regions | 12.2 | 12.4 | 1.04 |
| A lagoon from above | 10.2 | 10.4 | 1.04 |
| The ocean close to a cliff | 16.4 | 15.9 | 0.99 |
| Through the side of water 245 m deep | 23.9 | 22.0 | 0.94 |
| The same water from above | 21.1 | 20.7 | 0.95 |
| The open ocean | 21.1 | 19.9 | 0.96 |
| A lagoon's edge from inside | 4.3 | 4.3 | 1.02 |

Compile and link time on that card with the caches off, medians of six: a region's surface 5.4 s before and 4.8 s after, a pane 6.4 and 6.8 s, which is within their scatter; the ocean 2.3 and 3.1 s, which is not, as it now holds the ray's
later legs. All are made in the background ([0095](0095-the-3d-page-keeps-drawing-while-it-loads.md)). The shaders use no more samplers than before.

- Not run: a phone, another graphics driver. The owner has not yet judged the views.

## Amendment 2026-12-28: the ocean has its own sides

The owner's rule of 2026-12-21: the ocean has one fixed height, regions may stand as columns above it or as pits in it, and walls of water stand only between two different water levels. Raised water had its open sides, the panes
in its tile. The reverse was never built: [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) called it a known limit that the ocean over a pit had no side, and this record left it so. Where a region's water or its
dry land lay below the ocean at an edge that faces the ocean, the sky showed through the gap. It was a fault, not a limit.

**What stands where.** Along each edge of a region that faces the void, from the higher of the region's water and its ground at that point up to the ocean's height. The page builds it from the border of the terrain mesh, as
it builds the cliffs ([0077](0077-skirts-built-by-the-page.md)), so it follows the ground at the level of detail drawn. None stands where the land reaches the ocean, where the levels are within 0.25 m, under water on both
sides, or between two regions. Two sides close at a corner. The tiles and the server's output do not change: the look file has each region's water, the index the ocean's height.

**Between two regions** nothing was missing: the higher one's tile has the pane, from its water down to the higher of its own ground and the neighbour's ground or water, and the page draws it from both sides.

**It is water like any other.** A side is drawn by the pane's shader, with the ocean's look and without a tile's bed: the same path, Snell at the face, Fresnel, meniscus and haze. From inside the pit a ray goes into the ocean, to a cliff or to
nothing, or up to its surface, which sends it down again. A ray in the ocean leaves through the side into the pit's air, as it did, and now meets the cliff under the side where it comes to that. A ray in the
air that comes to the side of any higher water shows it as a pane, no longer as a level surface.

**Joins.** The ground's edge covers its last pixels only in part. The side goes on 2 m behind the ground, unseen, and takes the place of the clear colour in those pixels, as the ocean does at a coast. At its top the
ocean fills the hair by which the two could miss each other. The meniscus is spread over the heights a pixel covers: from above it would be a row of dots.

**Mirrors.** The mirrors of the pit's water, of the ocean and of panes hold the sides as the ocean's flat deep colour: without their own reflections or anything seen through them.
A side itself gets no mirror of its plane, as raised water's panes do on `best` and `full`. It was built and measured: two such mirrors drew what stands behind the eye once more, 8 million triangles a frame in place of 0.3 million, and made the frame of a pit two to three times
as long (1.2 to 3.2 ms on the card of the evidence). Its Fresnel reflection is the sky's where the reflected ray clears the ocean's sides, and the deep colour where it falls into the pit or meets the side across.

**The box of a tile over a pit** reaches up to the ocean, or a low view of the side alone would drop the tile.

A grid without such a pit makes no side, no mesh and no shader for them.

Limits:

- A side does not reflect land or buildings: seen at a low angle beside a hill it shows the sky there.
- Near a region at its level the ocean takes that region's look over 128 m; a side has the grid default's look throughout.
- With refraction off, a ray that climbs through a side to the ocean's surface shows the deep colour, as a bent one mostly does, and not the sky it would run into.
- With the water pass off a side is flat in the deep colour, as the ocean is then.

Evidence for the amendment:

- Node vectors: the sides of a pit alone in the ocean, over dry ground, along land that climbs through both waters, at corners, along a parent's edge past several regions, and none beside a region at the same, a higher or a lower level;
  rays through a side both ways, onto the cliff under it, up to the ocean's surface from below, and in the air onto its face.
- The browser check's fixture of a pit 10 m under the ocean, seen from above, from low outside, from inside, with refraction off and with the water pass off: no pixel of a side or of what stands round it changes with the clear colour, and the sides stand within 0.5 % of
  their distance. The pit's water mirrors the side 3 m up on it. The page as it was fails it.
- A showcase of 127 regions, among them six with their water at 0 m, 20 m under the ocean, two of which have open edges at 12 m. No two neighbours in it have waters at different levels, so the pane between regions was checked in the server's
  code (`TileMesh.AddRegionPanes`) and its tests alone.
- Frame cost on an NVIDIA RTX 4070 Ti by the card's own timer, both pages at rest, measured in turns while the machine was busy (tier `best`; the median ratio to the page before):

| View | Before (ms) | After (ms) | Ratio |
| --- | ---: | ---: | ---: |
| The pit's corner from inside, sides across the view | 1.5 | 1.5 | 1.04 |
| The pit from above and near | 2.2 | 1.9 | 0.89 |
| The pit from high above | 2.8 | 2.8 | 1.00 |
| Its six regions | 4.2 | 4.1 | 0.98 |
| Raised water | 20.6 | 20.4 | 1.00 |
| A coast at the ocean's level | 4.9 | 5.1 | 1.04 |

- Not run: a phone, another graphics driver. The owner has not yet judged the views.
