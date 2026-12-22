# 0094. Smaller textures in the 3D tiles, with the same picture

- Status: Accepted
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner, 2026-12-22. `Tiles3D/WaterProperty.cs` (new), `Tiles3D/Glb.cs` (`WriteWater`, the reader, `GlbContent.Property` and
  `PropertyPicture`), `FileIO/RegionTilesetOutput.cs`, `Tiles3D/Structures/StructureAtlas.cs` (`HeightOf`, `HalvingMargin`), `Tiles3D/Structures/StructureBake.cs`
  (`BakeVersion` 11); the page's `view3d-water-pass.js` (`propertyPictures`, `preparePropertyPictures`), `view3d-water-glsl.js` (`u_shareTex` and the two masks) and
  `view3d-tiles.js`. Tests: `Tiles3DWaterTests`, `UnderwaterStructureSunTests`, `view3d-water-pass.test.js`, `view3d-water.test.js`,
  `view3d-structure-caustics.test.js` and the ADR 0094 block of `eng/test-demo-browser.mjs --only-3d`. Not run on a phone
- Extends: [0063](0063-textured-lit-structures-and-traced-shadows.md) (the atlas pages), [0087](0087-underwater-sunlight.md) (the sun pages, whose size follows
  their picture's) and [0071](0071-best-effort-3d-tiles-compatibility.md) (what another client sees)
- Supersedes: in part, [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): the water properties in one RGBA picture; and in part, 0087: the bed's sun
  share in that picture's blue channel, and its one fetch of the property texture at a bed hit (now two)
- Superseded by: None

## Context

The 3D page's memory is almost all texture. In the owner's reported view of the showcase the page held 55 tiles of 998 MiB, 967 MiB of it texture:
structure pictures 386, region drapes 293, water properties 216 and sun pages 72 (already one byte a texel since the amendment of 2026-12-21 to
[0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md)). Three wastes in them cost nothing to remove:

- A water property picture is 1024 x 1024 texels of four bytes on the card and holds three values. In a third of the view's tiles one of the three, the
  surface's lit share, is 255 in every texel.
- An atlas page is the smallest power-of-two square that holds its charts, filled in shelves from its first row. 24 of the showcase's 112 pages end in their
  upper half: their lower half is one colour that nothing reads.
- The sun page of such a page is as large as the page.

The tiles may change, but no drawn pixel may.

## Decision

**Water properties: one byte a value.** The depth code is a grey PNG. The lit share and the sun share, where they vary, are one second PNG: grey for one, the red
and green of an RGB picture for two (PNG has no two-channel form without alpha). A share that is 0 or 255 in every texel has no picture: the property texture
leaves it out and its class property states it as `default`, as `EXT_structural_metadata` provides. Only those two values are stated, since a constant and a filtered
constant picture are then the same number exactly. The page uploads each picture with as many channels as are read (`RED`, `RG`), and the shader reads the shares through a mask
each. The filter, the size and the coordinates are the old picture's, so every read gives what it gave. The depth range and the saturated code
(0076 amended 2026-12-21) are untouched.

**Atlas pages: half a square where half is enough.** A page's height is halved while its charts and 32 rows under them fit in the half. The packing, the charts'
places and the texels do not change. The stored texture coordinate is the square's own 16-bit value times the power of two, so it names the same point to the
last bit, and a card's own arithmetic on it is exact. The mip levels hold the same texels, and the 32 rows keep a filtered read inside a chart clear of the
page's lower edge down to level 6 (64 texels, 16 m of a region tile, to a pixel). Beyond level 6 a read already mixes many charts; it may then differ. The sun page takes its page's height. The stop
line on texels counts squares as before, so nothing is coarsened, or no longer coarsened, by this.

**One sampler more.** A region's water and its panes now bind 16 textures with the mirror and the structure field drawn, which is what WebGL2 guarantees and leaves none
spare. 0087's stop line on samplers was for its own stage. A texture array would have kept one free, but needs an upload path and a byte count of its own.

**Old tiles.** The page and the parents read both layouts. In an old tile both masks point at the one RGBA picture. No setting, no migration.

**Every region is drawn again once.** `BakeVersion` 11 is in every region's reuse key and in the index's version, which the parents' reuse reads. A key term for the affected
regions alone would have spared 19 of the showcase's 121, which have neither water nor structures, and left the parents to a rule of their own.

**What another client sees.** The files stay glTF 2.0 with the extension used, not required. A client that ignores it sees what it saw. One that reads it finds
`depth` in channel 0 of a grey picture, `lit` and `sun` in a second picture or in the class's `default`. The atlas pages are ordinary textures.

### Not done, with the numbers

- **Cropping the sun pages to their values.** An exact crop has to be a power-of-two window on whole blocks of the mip chain. It would save 1.5 MiB more in the reported view and
  47 MiB over the whole grid. A tight crop would save about 13 and 78 MiB, but rounds the coordinates, so some reads would change by a 256th of a step, and the
  deep mip levels would differ. No page of the showcase holds one value throughout, so there is nothing to drop. The bake already leaves out a page that is all zero.
- **Cropping the water properties to the wet extent**: 3 MiB in the view.
- **Smaller water properties on coarse tiles**: a parent's picture is the mean of finer ones and uses its resolution, so a smaller one draws something else.
- **Trimming pages to any height.** It would save 37 MiB more in the view, but the coordinates would be rounded anew, by up to a 30th of a texel. When a
  later stage re-encodes the pictures, and so changes pixels anyway, the trim can go with it.

### Ancestors that are loaded and not drawn

After this change 33 of the reported view's 55 tiles, 489 of its 834 MiB, are held and not drawn: coarser tiles whose finer ones are drawn, and 34 MiB of their
children out of view. They buy two things: something to see while the first view loads, and a picture without holes when the camera pulls back or turns, since a
parent is there the moment its children go. The page is
not changed here, because each way of doing without them gives up part of that:

| Option | Reported view, desktop | Same view, phone (390 x 844, 410 MiB budget) | Cost |
| --- | --- | --- | --- |
| As now | 834 MiB, full detail | 394 MiB at an error target of 32 px (45 px with the old tiles) | None |
| `?load=lean`: ancestors never loaded | 345 MiB, full detail | 251 MiB, full detail (8 px) | Nothing coarse is drawn while tiles load, and new ground is empty until its tiles come |
| Hidden tiles leave the card and keep their file in the page | 345 MiB on the card | Not built | A tile that comes back is decoded and uploaded within a frame: 29 ms at the median and 213 ms at the worst on the measuring desktop, more on a phone. The budget would have to count the card and the page apart |
| Only every second level loaded | 556 to 623 MiB, by which levels (added up, not built) | Not built | Each step loads 16 tiles instead of 4, and the coarse picture is twice as coarse |

The second is a switch that exists, and is the largest gain for a phone. It does not bring back the empty view of 0073's amendment: with it the
cache refuses no tile. It is the owner's choice between a sharper view and one that never shows a gap. A middle way, the root's children kept and the levels between
them and the view left out, would hold 360 MiB in the reported view (added up, not built) and is worth a trial with it.

## Consequences

- The reported view holds 834 MiB instead of 998 (16 % less). The textures of the whole grid take 3,139 MiB instead of 3,598 (13 % less). Files shrink by 1 %.
- Under a fixed budget a view keeps more of its detail.
- Region water makes one more texture fetch a pixel at its surface and one more at a bed hit with caustics.
- The next texture a water shader needs has to share one.
- An old copy of the page would read a new tile's shares wrongly. The page and the tiles are served together, and a published snapshot carries its own page.

## Evidence

Measured on the showcase render of 2026-12-21 (121 regions, 242 nodes), MiB as uploaded with mip levels:

| | Reported view, before | After | Whole grid, before | After |
| --- | --- | --- | --- | --- |
| Region drapes | 293 | 293 | 1,291 | 1,291 |
| Structure pictures | 386 | 308 | 1,277 | 1,079 |
| Water properties | 216 | 144 | 816 | 588 |
| Sun pages | 72 | 58 | 215 | 182 |
| All textures | 967 | 803 | 3,598 | 3,139 |
| All, as the page counts | 998 | 834 | | |

- **Same input, same content.** A synthetic grid of six regions (wet, submerged structures, an animated object, a coarsened and an empty one) was rendered through the whole
  bake by the build before (1dd06ca) and by this one, parents to zoom 3 included. All 17 tiles hold the same geometry, drapes, property values, page texels, sun shares and
  texture coordinates; 5 of the 7 atlas pages are halved; the 2D pictures are byte-identical; a second run reuses every region.
- **Same pixels.** The showcase's tiles were rewritten in the new layout by a script, and seven views (the reported one, submerged and partly submerged structures near and
  far, a town, a shore) drawn by the page before with the old tiles and by this page with the new ones: 983,040 pixels a view, none different, on software WebGL and on an
  NVIDIA RTX 4070 Ti (headless, Vulkan), there with reflections off and at `full`. This page with the old tiles gives the same pictures too.
- **Browser check.** The ADR 0094 block of `eng/test-demo-browser.mjs --only-3d` draws pairs of old and new tiles and compares the frames, the terms and the caustic
  diagnostic by hash. It passes on software WebGL and on the GPU.
  The whole `--only-3d` check passes on the GPU, with the driver's own log messages about pixel reads left out of its no-warnings rule. On software WebGL the structure-caustics block,
  run alone, stopped three times out of three because Chrome did not answer in time on the busy machine, before any check of it failed; the rest was not run there.
- The sampler counts were read from the linked programs: 16 at most, of a region's water.
