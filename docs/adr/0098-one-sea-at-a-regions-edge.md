# 0098. One sea where region water and ocean stand at one level

- Status: Accepted; partly superseded by 0101
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the page only: `eng/map-demo/view3d-shelf.js` (new: the shelf's geometry, `pastEdge`, `oceanLooks`), `view3d-water-glsl.js` and its reference `view3d-water.js`
  (`bedRay`, `traceBed`, `followWater`), `view3d-tiles.js`, `view3d-engine.js` and `view3d-planes.js` (the shelves' camera layer), `view3d-page.js` (`?shelf=off`), `eng/demo.py` (the module). The tiles do not change. Tests: `view3d-shelf.test.js`,
  `eng/coast-seam.mjs` (the measure) with fixtures in `eng/test-demo-browser.mjs`, `Tiles3DWaterTests.PanesSpanOnlyTheStepBetweenTwoWaterLevels`. Seen on a graphics card on the
  showcase's render of 2026-12-22; the owner has not yet judged it
- Extends: [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) (the ocean near a coast), [0077](0077-skirts-built-by-the-page.md) (more geometry built from a tile's border),
  [0087](0087-underwater-sunlight.md) (caustics on the ground the ocean shows)
- Supersedes: in part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): the ocean has the grid default's water look everywhere, and lies over nothing beside a region at its level. In part,
  [0076](0076-water-and-ocean-drawn-by-the-page.md): the edge fade where the ray leaves toward the ocean or through an open face, "the ocean is bottomless", and "a pane over the void shows
  the ocean" for a ray the face reflects whole
- Superseded by: in part, [0101](0101-a-ray-in-water-ends-at-what-is-there.md) (2026-12-27): it misread the owner. The shelf, the bed mirrored in an open face and the measure of an invisible edge are gone; the ocean's change of water look
  (`oceanLooks`), the filled line and the rules of the owner on levels and panes stand

## Context

From the ocean every island stood out as a square: its water clear down to the bed, a pale wall-like band along its edge, and dark water beside it. The owner, 2026-12-20: "The ocean isn't matching the same
rules as the island water's shaders, and the reflective water exists where ocean and island region edge water meet. In addition that inner reflection is not doing a reflection, as much as a distorted stretch."
His rules of 2026-12-20 and 2026-12-21:

1. The ocean keeps one fixed height. It does not follow, curve or step toward a region's water. A region with another water level stands as a column over it or a pit under it, and that is accepted.
2. A wall of water (a pane) is drawn only across the span between two different water levels, region to ocean or region to region. Never where both sides are under water, never between equal levels.
3. Where region water and ocean meet at the same level they look like one sea: near the edge the ocean is shaded by the region water's rules, fading into the open ocean's look farther out.
4. Less important: the raised box's inner pane shows a stretched smear. Fix it if it is cheap, else make it plain and calm.

What the edge was, found by switching parts off and by drawing the shaders' own values. None of it was a pane: no tile of a region at the ocean's level holds one (120 of the showcase's 126 regions).

| What was seen | Cause |
| --- | --- |
| The pale band, from inside; the smear in the raised box | The bent ray leaves the tile, which has no bed beyond. The edge fade mixed the bed's last texel, stretched outward, with the pixel the unbent ray meets. Over the ocean nothing is drawn there, so that pixel held the clear colour, which is the sky's at the horizon |
| Its jagged outer line | Where the fade ends the ray meets nothing, so the path jumps from a few metres to endless |
| The change of colour at the line | The ocean was shaded with the grid default's water look, the region with its own. In the showcase a lagoon's teal met dark blue, 62 of 255 levels apart |
| The dark band outside | Through the ocean one saw the region's bed end at its wall, then nothing |
| The bed's detail ending at the line | Only region water drew caustics |
| A thin dotted line | Some pixels the line crosses belonged to neither. In others the region's shader took the look from 5 cm farther on, in the ocean |

## Decision

**The sea floor goes on.** Outside a region at the ocean's level the page draws a shelf (`buildShelf`), built with the tile's walls from the same border. It starts at the ground's own height at the edge and falls
away, easing over 32 m into a slope of 1 in 2. Its picture is the region's ground mirrored at the edge, so the bed goes on without a line, and fades to black over 64 m, by when the water in front hides
the difference from no floor at all.

- The slope is a limit, not a taste: a ray bent at a glancing angle goes down 0.88 m a metre, and a floor steeper than that would have a far rim beyond which such a ray finds nothing.
- At the end of a coast and at an outer corner a quarter circle about the corner goes on with the same fall, so coasts of different depth meet in a slope and an island's corner is round.
- At a dry edge the floor lies as far under the ocean as the ground stands over it, so it is whole across a beach's shoreline and a cliff stands in deep water.
- A shelf can be in view while its tile is not. It is made with the tile and goes with it, but is drawn on its own (`shownShelves`): those of the tiles in force and, where a tile is only held in memory, the finest that
  makes up its coasts.

**Both sides look at that floor.** The ocean sees it as it sees any ground, in the opaque pass. A region's shader has no room for another texture, so where its ray leaves the tile it goes on over the same floor by the same
arithmetic, from its own depth and drape (`pastEdge`: 'shelf').

**The ocean takes the region's water look.** Within 128 m of a region at its level the ocean is shaded once with each look it has there, the grid default's and at most two regions', and the results are mixed. At the
edge the region's weight is 1. This covers the fog, the reflectance, the sun's glint, the slope of the waves and the display step. A region's look counts by its nearest point, so between two regions the change runs out
from the line between them. Where only the grid default's look applies nothing more is computed.

**Caustics on what the ocean shows** of the ground and the shelf within 64 m of such a region, by the same code. The ocean does not know the bed's baked sun share and takes it as whole: a caustic can lie on a shadow of the bed
in the few metres the ocean shows of a region's ground.

**An open face reflects whole beyond the critical angle.** A ray that leaves a raised region through its side over the lower water does so at more than 48.6 degrees from the side's normal wherever one looks down by more than 28 degrees, and real
water turns that ray back. The bed is then read mirrored at the edge, a true reflection at the cost of one line. Structures and fish are not in that reflection. Below the critical angle the unbent ray shows what is beyond, as before.
So it does in every tile whose water is over 64 m deep (Lantern Deep's block): there most rays cross into the next tile before they meet a face, and the reflection would end in straight lines at the tiles' sides.

**The clear colour is never water.** Where the edge fade between two tiles has nothing drawn behind it, the bed alone shows. Where the ocean's bent ray meets something and its unbent ray nothing, what is met fades out into the deep colour.

**No line.** The ocean also fills the pixels its edge crosses, behind the region's water. A surface takes its look from its own side of the edge.

The pane rule needs no change: the server draws a region's pane down to the higher of the ground and the water across the edge, and none within 0.25 m. The tests now hold each case.

## Consequences

- An island in the open ocean has a shelf, which no viewer draws: a viewer shows nothing under the void's water. It is the owner's rule 3 ("shades by the region water's rules"). It adds no light, and its colours are
  the region's own.
- A square island is still square from high above: its water look fades out over 128 m, and 64 m of shelf with it.
- Regions at other levels, land and water inland, and the ocean more than 128 m from a region at its level are drawn as before.
- In a pit the ocean's cut side has still no wall ([0070](0070-the-3d-ocean-and-a-common-skirt-floor.md), known limit). The showcase has no pit.
- Two regions side by side with different water looks still meet in a line. The rules above are about the ocean.
- The haze over a region and over the ocean beside it are still each its own look's.
- Cost: see Evidence.

Rejected:

- **Growing a tile's box over its shelf**, so that the renderer keeps it. Tried: it draws the whole tile, buildings and all, in every pass for a strip of sea floor. A view of a town, with not a pixel changed, took 40 % longer.
- **The floor in the ocean's shader**, from a texture of every region's edges. The ocean has three texture units to spare, but the edges would have to be drawn into it, kept and evicted, and the march through what stands inside
  the region would still be needed.
- **A floor that falls to the deep within some tens of metres.** It has the far rim described above, which shows as a second edge.
- **Blending the look's numbers and shading once.** The display step is a table of its own for each look, so the result at the edge would not be the region's.
- **Clamping the drape at the edge**, as before: it draws streaks.

## Evidence

The measure (`eng/coast-seam.mjs`) takes the water's pixels by their distance from the line, out to 40 m on both sides, and compares each with the pixel a metre farther. Averaged for each metre, the waves cancel and what follows the
line stays. It gives the greatest change of a colour channel over a metre, the same for the pixels' detail over two, and the difference across the line itself, all in levels of 255. The bound is the change farther than 28 m off plus 6
levels, 2.5 levels of detail, and a quarter more than beside the line plus 2.

The showcase's render of 2026-12-22 on an NVIDIA RTX 4070 Ti, commit `b3185903` and this change:

| View | Greatest change of colour in a metre, before | After | Farther off, after | Change of detail, before | After |
| --- | ---: | ---: | ---: | ---: | ---: |
| Skyreach, a corner from the ocean | 12.9 | 3.4 | 7.3 | 2.1 | 0.8 |
| Skyreach, the corner from inside | 44.4 | 4.7 | 3.7 | 1.5 | 0.5 |
| Lagoonia, a corner from the ocean | 60.7 | 2.4 | 2.9 | 2.2 | 0.5 |
| Lagoonia, an edge 16 m deep, from the ocean | 62.5 | 1.9 | 1.5 | 4.2 | 0.2 |
| The same edge from inside | 67.0 | 2.5 | 2.0 | 4.7 | 0.2 |
| Sugarcloud, a corner from 100 m off | 42.2 | 2.0 | 2.8 | 7.0 | 1.6 |
| Wreck Shore | 12.3 | 4.1 | 4.1 | 1.5 | 1.2 |

The browser check's fixtures, whose waves are flat, so that nothing hides a step. All eight fail on
`b3185903`:

| View | Greatest change of colour in a metre, before | After | Farther off, after | Change of detail, before | After |
| --- | ---: | ---: | ---: | ---: | ---: |
| From the ocean | 15.0 | 1.9 | 1.0 | 0.7 | 0.0 |
| From inside | 122.9 | 5.9 | 0.7 | 3.5 | 0.1 |
| Across the corner | 13.8 | 4.2 | 0.7 | 0.8 | 0.0 |
| Another look, from the ocean | 42.2 | 1.5 | 0.2 | 0.8 | 0.0 |
| Another look, from inside | 61.4 | 1.8 | 1.1 | 1.9 | 0.1 |
| Where two depths meet | 14.4 | 2.8 | 0.4 | 0.7 | 0.2 |
| Beside a beach | 29.7 | 2.3 | 0.3 | 1.1 | 0.7 |
| Straight down | 93.0 | 5.6 | 4.1 | 2.6 | 0.2 |

- Unchanged to the pixel or within 0.2 of a level on average: the open ocean, land inland, and Lantern Deep's column from outside, from its foot, from its top and from over its middle. The check holds the column, the pit and the open ocean to
  the same frame with and without shelves.
- Frame cost on that card, both pages at rest and measured in turns while the machine was busy: within what the runs scatter (0.83 to 1.07 of before) for a lagoon's edge, the mainland's coast, a town and the open ocean;
  0.4 to 2.5 ms more (1.1 to 1.8 of a 3 to 9 ms frame) close over a corner, where the ocean fills the picture with ground, two looks and caustics.
- Compile and link time with every cache off, medians of five: a region's surface 5.0 s before and 5.3 s after, a pane 6.5 and 7.2 s, which is within their scatter, and the ocean 2.0 and 3.1 s, which is not. All are made in the background
  ([0095](0095-the-3d-page-keeps-drawing-while-it-loads.md)). The shelf's own program is the engine's plain material with vertex colours.
- Straight down on Skyreach's corner the sun's glint lies on the line, and the measure is only fair without it (`?water=nosun`): 49.1 before, 3.1 after.
- The pane rule: `TileMesh.AddRegionPanes` for a region over the ocean, level with it, within the threshold and under it, and for two regions both ways; `pastEdge` for the same cases on the page.
- Not run: a phone, another graphics driver, SwiftShader. No grid was running, so the owner's own views of 2026-12-20 (regions 1000,1000 and 1010,1000) were repeated on other regions and on a fixture.
