# Rendering

What Anaximander draws, and exactly how. The [first section](#what-the-map-shows) is for operators who want to know what to expect on the map. The
rest is the precise record for developers: the rules in brief, then each part in detail, with the
[decision](adr/README.md) behind it.

- [What the map shows](#what-the-map-shows)
- [The rules in brief](#the-rules-in-brief) and [which prims are drawn](#which-prims-are-drawn)
- [Animated objects](#animated-objects-animesh), [Linden trees and grass](#linden-trees-and-grass)
- [Region environments](#region-environments): water, ocean, light, haze, shadows, parcels, memory and speed
- [3D tiles](#3d-tiles-terrain-and-water)
- [Cell size](#cell-size), [assets, failures and time limits](#assets-failures-and-time-limits),
  [zoom caches and file output](#png-zoom-caches-and-atomic-output)
- [Checking the pictures](#checking-the-pictures)

## What the map shows

A region tile is the region seen from straight above, north up. It shows:

- **the ground** with its textures, and **water**;
- **objects** made of prims, sculpts and meshes, with their textures, colors, transparency and PBR materials;
- **Linden trees and grass**, the plants that are built into the viewers;
- **light and shadow** of the region's own environment (EEP) at the time of day when its sun stands highest, if
  [environments](configuration-and-lifecycle.md#region-environments) are on. Lamps and projectors shine too.

It leaves out, on purpose:

- avatars, and objects that are physical or temporary, since they will have moved. The [live map relay](live-map-relay.md) can show those;
- prims that are 1 m or smaller on every side, unless they are part of an animated object;
- prims whose center is 256 m or more above the region's lowest ground, such as most skyboxes;
- faces that are invisible, and faces it cannot draw with certainty: a missing picture, a damaged mesh, or a kind of texture mapping it does not know.
  A gap is better than a wrong guess;
- movement. Water, animated objects and everything else are one still picture.

The same data makes the [3D tiles](#3d-tiles-terrain-and-water). In an extremely crowded region the program leaves out what goes over a fixed budget, and
says so in the log; a [cell size](#cell-size) lifts those budgets.

## The rules in brief

The sections below give the detail. Where they and a linked decision differ, the decision counts.

- **One renderer, one switch.** `[Environment] Enabled` (`true`, `false` or `"auto"`, default `"auto"` = on when a region database has `region_environment`, [ADR 0048](adr/0048-environment-auto-detects-eep.md)) chooses the picture. **Resolved true: the resolved environment (EEP) always wins** over the classic look, for the default environment too, with no calibration to it ([ADR 0049](adr/0049-the-default-environment-follows-eep.md)). **Resolved false: the classic picture only**: `OceanColor*`, `BeachColor*`, `OceanOverlay` and `WaterOverlay`, flat water, no lighting, no shadows, no wavelets, no ocean ring; byte-identical to the renderer before environments. The palette and overlay keys are ignored when enabled (one startup info line names those set to non-default values).
- **Terrain.** Enabled: the viewer's legacy terrain at map scale, its composition (Elevation 2 a range, the glibc-seeded noise of Firestorm on Linux), an analytic fit of its alpha ramp and the four detail textures at 12 m per repeat from mips up to 64 per axis, in the 2D tile and the 3D drape alike ([ADR 0065](adr/0065-viewer-terrain-composition-and-detail-textures.md)). A region with four PBR terrain materials is drawn with those ([ADR 0086](adr/0086-pbr-terrain.md)). Disabled: the classic HSV bands over texture means, byte-identical.
- **What is drawn, in order.** Terrain; opaque prims through the top-down depth buffer, then translucent faces; Linden trees and grass (always, no setting); the water surface. Per pixel when enabled: surface color, light (sun or moon, shadow, prim lights, projectors), water fog if submerged, haze, display step ([ADR 0034](adr/0034-environment-light-and-haze.md), ADR 0049). Every frame, the default's included, is lit, shadowed and hazed by its own values ([ADR 0043](adr/0043-light-and-shadow-every-region.md), ADR 0049).
- **PBR materials.** A face with a PBR (glTF) material is drawn with that, not with its older texture entry, and omitted when the material is missing or malformed ([ADR 0083](adr/0083-pbr-materials.md)).
- **Water.** Submerged terrain and prims are seen through the frame's water fog; there is no beach color. Every water pixel gets the viewer's wavelets, fresnel, refraction, sky reflection and sun glitter at a fixed phase ([ADR 0050](adr/0050-water-surface-wavelets.md)). Parcels with their own environment show it on 4 m cells with hard seams ([ADR 0036](adr/0036-parcel-environments-as-a-per-pixel-frame-field.md)).
- **Ocean.** The void ocean is bottomless water under the grid's default environment, not a flat color: the `OceanTileName` tile is a seamlessly repeating **far tile**; each empty position next to a region (diagonals included, one tile) is a real **ring tile** whose waves continue from the neighboring water and crossfade into the far tile; zoom tiles fill other empty space with the far tile. No new keys; above 2048 ring positions the ring is not drawn ([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)).
- **Lights, shadows, projectors.** Sun (else moon) shadows come from a per-render height field of the picture's own top surface, swept along the light direction ([ADR 0035](adr/0035-environment-shadows-from-a-height-field.md)); they remove the direct term only. Prim lights (PCode 9 only, at most 128 per render, not plants) have their own query. A light with a non-null light image is a **projector**: a textured frustum light with its own 256 x 256 depth-map shadow over the visible opaque triangles, never the height field ([ADR 0047](adr/0047-projectors-as-textured-frustum-lights.md)).
- **Plants.** Trees (PCode 255) and grass (95) are drawn from the viewer's species templates and cast shadows; their texture entry and scale axes do not define them ([ADR 0039](adr/0039-linden-plants-as-top-down-templates.md)). PCode 111 (NewTree) is not drawn: no viewer creates an object for it ([ADR 0081](adr/0081-pcode-111-is-not-drawn.md)).
- **Which prims.** The geometry query keeps a non-plant prim with a texture entry when its **largest** axis exceeds 1 m ([ADR 0044](adr/0044-keep-prims-with-any-large-axis.md)); plants skip that test and the renderer keeps a plant when, on every axis, `max(prim scale, rendered extent) > 1 m`. A rigged mesh of an animated object is measured as its skeleton draws it ([animated objects](#animated-objects-animesh)). Moving prims are excluded ([ADR 0038](adr/0038-exclude-moving-prims-by-real-flags.md)).
- **3D tiles.** On by default (`[Tiles3D] Enabled`): a 3D Tiles 1.1 tileset of terrain, water, structures and plants in `3d/`. The terrain is draped with the region's ground as the tile draws it before any prim, with the paths, floors and other surfaces that lie on it ([ADR 0097](adr/0097-ground-hugging-surfaces-painted-into-the-ground.md)), lit, without haze and with the display step, at 0.25 m per texel ([ADR 0058](adr/0058-terrain-and-water-3d-tiles.md), [0064](adr/0064-aerial-perspective-sky-and-display-step-in-3d.md), [0067](adr/0067-constant-quarter-metre-region-drape-stored-as-jpeg.md), [0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md); see [3D tiles](#3d-tiles-terrain-and-water)); haze and sky are drawn by the 3D page from a derived look file, and with environments enabled the page draws view-dependent water over the bed while plain glTF viewers see flat water and a flat ocean, with no skirts ([ADR 0068](adr/0068-view-dependent-demo-water-over-a-baked-fallback.md), [0078](adr/0078-3d-output-trimmed-for-the-reference-page.md)). 2D output is unchanged.
- **Budgets.** Rasterizer: 262,144 triangles and 268,435,456 pixel-test units per tile, over which the tile fails (trees may use a quarter, grass an eighth); projector shadows 262,144 caster triangles and 268,435,456 texel tests; 128 lights; a 4096 x 4096 environment render holds 192 to 256 MiB beyond its bitmap, so set `Startup.MaxParallelism` on large-tile hosts. These and the 3D bake's are the default; a size in `[MapTileInfo] DetailCellSize` lifts them, see [cell size](#cell-size).

## Which prims are drawn

First, the geometry query decides (see [database compatibility](database-compatibility.md#objects)). A prim is kept when its **largest** axis exceeds 1 m and it
has a texture entry ([ADR 0044](adr/0044-keep-prims-with-any-large-axis.md)). So a 10 x 10 x 0.1 m plate or a 0.1 x 0.1 x 5 m pole shows, and only a prim no
larger than 1 m on every axis is dropped.

The renderer adds no size test of its own for ordinary prims. It omits non-positive scales and prims wholly off the tile. A prim's top-down footprint only
chooses sculpt and mesh detail, never whether it is drawn.

A thin face that covers no pixel center of a coarse tile can still draw nothing, because the rasterizer samples pixel centers: a 0.1 m pole at 2 px per meter
is hit only by chance.

Shapes come from the prim's own parameters as the viewer builds them, with hollows, cuts and face numbers, or from its sculpt or mesh. A buffer of heights decides what is on
top. Translucent faces are blended in order of height, and terrain hides what is below it. Unsupported or uncertain geometry is omitted.

Two known limits:

- Prim faces with spherical or cylindrical texture mapping are omitted, because it is uncertain what they show
  ([ADR 0024](adr/0024-top-down-visibility.md)). Only default and planar mapping are drawn.
- The altitude rule uses the prim's center and the lowest ground of the region it belongs to plus 256 m. An object that crosses a border between regions of very different
  height can therefore be left out by its own region and still be drawn, in part, by the neighbor. `AdjacentTerrainTests` pins this behavior.

## Animated objects (animesh)

A rigged mesh is drawn as the viewer draws it ([ADR 0092](adr/0092-animated-objects-as-a-still-frame.md)). In a linkset whose root is not marked an animated object it is an
ordinary mesh in its prim's box. In a marked one it stands on the viewers' standard skeleton at the root prim, whatever its own prim's place and scale, in one still frame:

| The linkset's inventories hold | Pose |
| --- | --- |
| One distinct animation (in one prim or several) | The start of its loop; its first frame if it does not loop |
| None, or several distinct ones | At rest: the skeleton with the mesh's own joint positions |
| One that is missing, damaged or too large, or the inventories cannot be read | At rest, with one warning |

Which animation really runs is stored nowhere, so an object with several shows none of them. The frame depends on stored data alone and is the same at every render.

- **Reach.** A creature is culled, shadowed and handed to neighboring regions by where its pose reaches, not by its prim's box. The viewer's limits apply: at most 64 m on its
  longest side, and within 3 m of its root prim.
- **Detail.** It is drawn unsimplified, up to 131,072 triangles, in both detail modes. It counts against the tile's share of sculpt and mesh triangles like any other mesh.
- **Height.** The skeleton's pelvis is at the root prim, as in the viewer, not at a standing avatar's 1.067 m.
- **Left out, with a warning:** a rigged mesh whose skin makes no sense. An unknown joint is taken for the pelvis, as in the viewer.
- **Too many.** A region draws animated objects up to 33,554,432 vertices together (256 of the largest meshes, more than Halcyon's 100 running objects can have), its own first; the rest are left out with
  one warning. With a [cell size](#cell-size) there is no such share.
- **3D reuse.** Swapping the animation in the object's inventory bakes its region again at the next render. A region baked by a build that left rigged meshes out is baked once more.

The skeleton is `linden/character/avatar_skeleton.xml` beside the application, part of every build and release; without it such meshes are omitted.

## Linden trees and grass

Trees and grass that are built into the viewers are drawn by species ([ADR 0039](adr/0039-linden-plants-as-top-down-templates.md)), always: there is no setting.

### Trees

Rows of PCode 255 (Tree) draw as the viewer's species. PCode 111 (NewTree) is not drawn, because no viewer draws it ([ADR 0081](adr/0081-pcode-111-is-not-drawn.md)). The species is
`primshapes.State` (a value the table does not define falls back to the lowest defined species, as the viewer does; a NULL State is species 0), and the prim's own
texture entry, scale axes and materials are not used.

- **Geometry.** The committed species table gives a skeleton in unit-radius tree space; `TreeTemplateBuilder` makes the bark as coarse tapered cylinders
  (3, 4 or 5 sides by the projected footprint: under 32 px, under 64 px, else 5, as sculpts) and each leaf cluster as one square card that turns about its branch axis
  to face up. A tree is placed at `position + rotation * (radius * p) + (0, 0, -0.1)` with `radius = |scale| * 0.05` (position and rotation of a child prim as for
  any prim) and fed to the one rasterizer beside every other surface. Plants are never light sources (the light query is PCode 9 only).
- **Texture.** Both faces (0 bark, 1 leaf) use a synthesized texture entry: the species' library texture, white, full alpha, no material, not fullbright, no glow. It goes through
  the one per-face sampler path with an alpha-mask material at cutoff 128 (the viewer's 0.5), reusing the processed store's mask variants. **The cutoff is applied to the alpha actually
  sampled at the mip level in use** (see the next point): a sampled alpha of 128 or more is fully opaque and anything below is fully clear, at every
  scale, so a plant has no translucent band; opaque pixels enter the depth test, the opaque pass and the shadow height field like any opaque surface. One sampler per species is shared
  by the whole render. A texture that is missing, undecodable, or has no texel at 128 or more omits the species' trees for that render with one warning, never with a color
  fallback; it is not remembered, so a later render with the asset present draws them.
- **Plant mask cutoff at the sampled level.** The mask variants (ADR 0030) hold the fraction of source area passing the cutoff as each mip cell's alpha, and their RGB is the average of the passing
  texels only. Left as an alpha, a plant a few pixels wide sampled from a coarse mip got fractional alpha everywhere: it drew as a soft translucent blend and, because translucent fragments never
  enter the height field (ADR 0035), cast no shadow at all (a scale 14 palm and a 24 m oak at 2 px per meter cast nothing). For plants only, `FaceTextureSampler` now cuts the sampled alpha
  at 128 (after the face color's alpha, which is 1 for plants), so a mip cell whose coverage is at least 128/255 is solid and below it is clear. Ordinary prims with alpha-mask
  materials (`Materials` blob) are untouched and keep the coverage alpha of ADR 0030, as does every translucent face; the height-field density, sweep and memory are unchanged.
  Consequence: a plant's picture no longer fades with distance but steps. Foliage whose texture covers more than half of its area becomes solid and shades fully when small; foliage that
  covers less than half (a sparse leaf or a thin blade) disappears when small, because every cell it fills is under the cutoff. Edges of larger plants are crisp, and canopy shadows are one
  connected mass instead of streaks.
- **Scale filter.** The geometry query's size test (its largest axis above 1 m, ADR 0044; earlier, every axis) cannot judge a plant by its prim scale (a tree's size comes from |scale| alone), so plants skip it in SQL and the
  renderer tests, per axis, `max(prim scale, rendered extent) > 1 m` (unchanged by ADR 0044: a plant's own rule stays all three axes) where the rendered extent is the species' template bounds at unit radius (in its own rotated frame) times
  the radius. A 0.6 m prim of a large species stays; a tree that is small in both is omitted without reading its texture.
- **Budgets.** A render's trees may use at most a quarter of the rasterizer's triangle budget (65,536 of 262,144; sculpts and meshes keep their own half, so parametric prims
  keep at least the other quarter) and a quarter of its pixel-test budget (a very large tree's cards could otherwise abort the tile). Triangles are counted as the rasterizer
  counts them. A tree that would pass a share is omitted whole, in query order (GroupPositionZ, PositionZ, UUID, then neighbors), never simplified; so is a tree whose template exceeds the
  8192-triangle per-plant cap. One warning per render says how many were omitted. Templates are built once per (species, sides) per render in a bounded, thread-safe cache that lives
  and dies with the render.
- **Known limits.** The height field treats everything below the top surface as solid, so a canopy's shadow smears from the trunk to the canopy's offset (ADR 0035). Plants are lit by the card or bark normal under the light grade, not the viewer's crossed-quad lighting. Wind, LOD
  switching, radius noise and billboards are not reproduced. Nothing here was compared with a viewer, and the library textures' presence in a grid's asset store is unverified.

### Grass

A grass row (PCode 95) is drawn from its species (`State`; an undefined value falls back to species 0, as the viewer's grass does) and the committed
**fixed blade layout** (`GrassLayout.g.cs`, version 1, written by `eng/plant-templates/grass-layout/generate.py` from a fixed seed and checked byte for byte with `--check`). The
viewer draws each grass object's 32 blades from an unseeded generator once per session, so its layout cannot be copied; the committed layout is one draw from the
distributions the viewer describes (offsets Gaussian with SD 0.15 per axis in units of the prim's scale, heading uniform in [0, pi), size factor w uniform in [0.5, 1.5)) and every
grass object uses it, as the viewer's objects share theirs within a session. All 32 blades are used (the viewer's count for a near camera; it thins them with distance).

- **Blades.** Each blade is one flat card, `0.25 x blade_size_x x w` wide and `0.5 x blade_size_y x w` long (the viewer's blade width and height), at its heading, with the
  whole texture on it (U 0..1, native V 0..0.98 from base to tip, so image-row V 1.0 at the base and 0.02 at the tip). It is centered on the blade's base point, which is the prim's
  X and Y plus the layout's offset times the prim's scale per axis, at the **terrain height under that point plus half the blade's height**, which keeps it clear of the surface.
  Like the viewer's, grass ignores the prim's rotation and Z. The card is flat: on a steep slope its uphill end can dip under the terrain.
- **Terrain.** The height is the same blended-height sample the terrain pass and the depth test take (the last meter clamped to 255). A blade whose base point is outside the
  region, or over a sample with no finite height (a void, which the depth test treats as covering everything), is left out and counted, never placed at a guessed height; an
  object left with no blade is omitted. Blades over water are drawn through the water like any prim (fog and overlay).
- **Texture and alpha.** As for trees: the species' grass texture through the one sampler path with the alpha-mask material at cutoff 128; a missing, undecodable or fully transparent
  texture omits the object (no color fallback, not remembered across renders). Grass species 0 and 2 share one texture and so one read.
- **Scale filter.** The grass patch is region-aligned: X and Y are the extent of every blade card around the prim position at the prim's scale, Z the tallest blade. Per axis
  `max(prim scale, patch extent) > 1 m`, so a 0.1 m prim of the largest species stays and a prim that is large only in X and Z but whose patch is small in Y is omitted.
  Note that the scale test is strict: a prim of scale `Z = 1` of a species whose blades are shorter than 1 m (species 1 and 3) does not pass.
- **Budget.** Grass has its own share, an eighth of the rasterizer's triangle budget (32,768) and of its pixel-test budget, apart from the trees' quarter and the assets' half, so a meadow
  (rows come in `GroupPositionZ` order) cannot starve the trees and the trees cannot starve a meadow; parametric prims keep at least the remaining eighth. An over-share object is
  omitted whole, in query order, never thinned.
- **Known limits.** Blades are small: a card of the larger species is 2 to 4 pixels at 4 px per meter and a fraction of a pixel at 256 px per tile, where most blades miss every
  pixel center and the rasterizer drops them (a coarse tile shows little or no grass). Under the plant mask cutoff a blade cell at its mip is solid or clear: the part of a blade
  that fills at least half of a mip cell is drawn and casts its small shadow, and a narrower part is not drawn at that scale. Cards are flat sheets; the viewer's blade lean, wind and per-vertex terrain heights are not reproduced.

### Pictures to check

Review images (`plants-*.png`, from `ANAX_RENDER_REVIEW_DIR`) are synthetic: a texture per species with the viewer's layout (bark left, leaf art upper right) served under the
species' library UUID, in single-species renders with a morning sun and a mixed grove on rolling ground at default, noon and morning with and without shadows. The tests pin their pixel
hashes after inspection (exact on the recording platform only, like the environment goldens). Grass has `plants-grass-flat.png` (a patch of every species, at 8 px per meter), `plants-grass-slope.png`
(a steep plane) and `plants-grass-grove-morning.png` (a grove with a scattered meadow, with `-noshadow` beside it).

## Region environments

With `[Environment] Enabled` on (`true`, or `"auto"` on a grid whose region databases have the `region_environment` table; `"auto"` is the default,
[ADR 0048](adr/0048-environment-auto-detects-eep.md)), each region's EEP environment is resolved to one still frame
([ADR 0033](adr/0033-region-environment-frame-and-water.md)). The day cycle is read inline from `region_environment.day_cycle` (NULL is Halcyon's
shipped default) with the llSetEnvironment layer from `script_overrides`; no settings asset is fetched. A database without the table or the column
(rdb upgrade 2 or 3 not run) renders the default environment, as Halcyon serves it, with one warning per region and process.

A bounded LLSD notation parser (512 KiB, nesting 16, 152,000 values) validates it as the viewer and Halcyon do.

Script overrides are layered on every keyframe first; then the ground sky track (1) is sampled at 256 positions and the position with the highest sun
is used (0.5 if the sun never rises or never moves), blending keyframes as the viewer does (linear values, shortest-arc slerp for the sun and moon).

### The default environment

The default environment follows EEP ([ADR 0049](adr/0049-the-default-environment-follows-eep.md)): a region whose frame equals Halcyon's default (row
absent, NULL cycle, or the same values) is drawn by the default's own values exactly like any other frame. Nothing is calibrated to the default: its
land is lit by its own sun and ambient (flat ground does not keep its texture color), it is hazed by its own sky, and its water is fogged by the
default water settings with no ocean or beach palette. When environments are enabled, EEP wins over the classic look with no exceptions; only
`Enabled = false` (or `"auto"` resolved to false) renders the classic picture from the `[MapTileInfo]` water keys, which tests pin against pixel
hashes.

The default is the **grid's** ([ADR 0066](adr/0066-default-environment-from-the-grid.md)): Halcyon publishes its default day cycle (with its sky,
water and water normal map) as a library asset of a fixed id, `9d9d1bce-5423-5afe-b01a-ef4cef2cca61`, and the map reads it through the asset reader
like a texture, once per process, so a region with no row (or a stored cycle that cannot be read) follows what the grid says, including a renamed
normal map.

The built-in transcription of Halcyon's default (`HalcyonDefaultEnvironment`, current at Halcyon `d1dbe379d`) answers only when that asset cannot be
read (no asset source, missing, unreadable, unusable), with one warning naming why; a failure is retried after 60 seconds. When the water of a region
(or the void ocean) is drawn with the viewer's gray image because a normal map is missing, each such render warns naming the region, and the end of a
batch of renders logs one summary naming them all.

### Water: what lies under it

In every frame, the default's included, submerged terrain is drawn as its own terrain color (the viewer-composed color of ADR 0065), lit, seen
through the frame's water fog (Firestorm 26.5.0 straight-down form: linear light, transmittance `0.98^(depth * density)`, in-scatter of the fog
color, minimum 0.1 m). There is no beach color: shallows are the bed seen through little water. Submerged prim fragments (opaque and translucent)
use the same function.

`OceanColor*`, `BeachColor*`, `WaterOverlay` and `OceanOverlay` apply only with environments disabled (where the overlay is oriented as it has always
been painted: the pixel at image row `r` shows overlay row `H - 1 - r`); with environments enabled they are ignored, and startup logs one info line
naming those set to non-default values.

### The ocean outside the regions

The **void ocean** (outside every region) is bottomless water under the grid's default environment, drawn by the same functions as a region's pixels.

Its reference color ([ADR 0050](adr/0050-water-surface-wavelets.md) amendment) is the mean displayed pixel of the default water's bottomless fog
under its wavelets at the configured pixel scale (65,536 virtual pixels over a 1257 m square, each computed as the surface pass computes a pixel; the
default normal map the grid's default names, read through the texture cache, the viewer's gray when missing; cached per water, map and scale),
averaged as bytes, as a tile's pixels are averaged into its zoom ancestors, so it equals what bottomless default water inside a region averages to at
that scale (tested within a level at 512 and 1024 px).

**The far tile.** The void ocean is drawn, not flat ([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)). The **ocean
tile** (`OceanTileName`, also the placeholder of an offline region with no earlier tile) is the *far tile*, the same water with its wavelets on a
periodic lattice (every wave layer stretched to a whole number of periods per 256 m: 25.6 m, 2.226 x 1.113 m, 9.85 x 4.92 m; the sweep warp with 3 and
1 cycles per 256 m), so it repeats seamlessly in both axes; its mean is the reference color within a level (tested).

**The ring.** Every empty position next to a region, diagonals included (one tile, a fixed constant, not a key), holds a real **ring tile** in the
tile naming scheme: that water at the tile's global grid coordinates, so the waves carry on out of a neighboring region's water, crossfaded into the
far tile by `smoothstep(0, 256 m, d)` of each pixel's distance `d` from the nearest region, so it meets the far tile beyond it without a seam.

Ring tiles are zoom leaves; zoom tiles fill other empty space with the far tile, reduced as a tree of far tiles would be.

**Files.** As tile names everywhere (ADR 0011), a regular file with the current scheme's tile name at a ring position is this application's and is
redrawn; links, directories, FIFOs, empty files and names that are not tile names are left alone with a warning. `.anaximander.ocean-ring` in the tile
folder records each ring tile's naming scheme, neighbor mask and content key (default frame, normal map, scale, format), so a restart or an update
redraws only the tiles whose neighbors, key or file changed, and removes stale ring tiles of earlier schemes; its lines carry no file names (ADR 0051
amendment).

**Cost.** A grid of `N` ring positions costs `N` tile renders once (about 0.35 s each at 512 px and 0.7 s at 1024 px, Release, on the development
machine) and `N` more public files of textured water (the development grid: 64 ring tiles, 150 files instead of 45, 59 MB at 512 px and about 204 MB
at 1024 px instead of a few MB of flat ocean); each update that draws logs the ring's size and an estimate of its bytes. Above 2048 ring positions
(`OceanRingOutput.MaxRingTiles`, a constant: about 4.4 GB of PNG at 1024 px) the ring is not drawn and the far tile serves all ocean, with one
warning.

While environments are enabled the ring tiles, the far ocean tile and zoom tiles holding the far fill are written as PNG at zlib level 1 with the Sub
filter (about 4.5 times faster to encode than Skia's default for 3 to 6 % more bytes; classic output keeps the default encoder).
`ImageFormat = "JPEG"` makes this water about eight times smaller.

**Seams.** The match between a region's water and the void ocean holds only where nothing shows beneath the water: a sea bed still visible through the
default water (its fog density 2 lets 45 % of the bed through at 20 m) meets the void ocean at a visible step, which the viewer shows too, since its
void water has nothing beneath it. A region with custom water meets it at a hard seam, as in-world.

Zoomed-out tiles fill empty grid space with the far tile (the configured `OceanColor` only when disabled).

**Changes.** When `"auto"` resolves to a different value at a membership refresh, that update also redraws the ocean tile, adds or removes the whole
ocean ring and redraws every live zoom tile with the new value, inside the same serialized update as every other write (region tiles take the new
picture when they next render, ADR 0048). A region appearing, leaving or moving redraws only the ring tiles within one tile of the positions whose
occupancy changed.

### The water surface

With environments enabled ([ADR 0050](adr/0050-water-surface-wavelets.md)) every pixel whose top surface is the water (terrain or an opaque fragment
below the water level) gets the viewer's wavelets (Firestorm 26.5.0 `waterV.glsl`/`waterF.glsl`) at a fixed phase (`time = 0`, so re-renders are
byte-identical and the wave directions move nothing), in global grid coordinates (waves carry on across region edges where the settings agree; seams
between different water stay hard).

Per sample: the frame's normal map read three times at the warped position, the viewer's fresnel `df2` (flat water seen straight down: 0.03 and 0.1),
the refracted picture under the water moved by the wobble for the haze's nominal camera (256 m up, 60-degree view: `110.85 * scale_above` meters per
unit of wave slope), the sky above the reflected normal (the viewer's legacy sky color, no scene reflection) and the sun glitter (`pbrPunctual`,
metallic 1, roughness `2 * blur_multiplier`, times the sunlight and the sun shadow); prim lights and projectors add no specular.

**What shades the glint.** The glitter is multiplied by the sun shadow's lit share at the water surface, as the viewer multiplies it by its sun shadow
map (`waterF.glsl` 248-253, 323), for every pixel whose top surface is water, whatever its frame (default, custom water, a parcel's own frame).
Structures, plants and terrain above the water shade it with the shadow's soft edge; a submerged object casts no glint shadow (the caster field is
clamped to the water surface).

At night the moon is the light body, so its glints follow the moon's direction and the same shadow. The cloud shadow does not dim the glitter (the
viewer's `sunlit` carries no cloud term), and prim lights and projectors add no specular (the water shader has no local lights). The void ocean's mean
is for open, unshadowed water.

The shaded color is averaged over the pixel's footprint (`n x n` jittered samples, `n = clamp(ceil(4 * pixel metres), 1, 8)`), then translucent
fragments above the water are composited over it and the haze and display step follow.

Normal maps come through the texture cache (finest kept level, bilinear, wrapped); a missing or undecodable map is the viewer's gray default image
(water that is mostly sky reflection, no glitter) with one warning per map. Disabled environments draw no surface.

Measured cost at 4096 px on a synthetic scene about 85 % water: the pass 4.2 s of a 90.4 s render (86.2 s without it).

### Light and haze

Every frame ([ADR 0034](adr/0034-environment-light-and-haze.md), in the absolute terms of ADR 0049), the default's included, lights its surfaces and
hazes the picture by its own values. Per pixel the order is surface color, light, water fog (if submerged), haze, display: the viewer lights a
surface before fogging it, and water keeps its fog color at night.

**Normals.** A mesh, a sculpt, a posed mesh and a round prim are lit with the normal interpolated between their vertices, as the viewer lights them,
and everything flat with its triangle's ([ADR 0099](adr/0099-surfaces-lit-with-their-own-smooth-normals.md); the same code lights the 3D structures,
the ground paint and the live sprites). A prim's normals follow the viewer's rule: each of its faces is smooth in itself, round and along the path,
and hard against the next.

**Under water.** A submerged surface's lit color reaches the water fog in linear light, unclamped, as in the viewer. In a **wet** region (the lowest
of its 256 x 256 terrain samples under the water) that color is the light under the water ([ADR 0087](adr/0087-underwater-sunlight.md), the same code
as the 3D drape): the sun bent at the surface with its transmittance and the beam's spread, the sun's and the sky's light dimmed per channel by the
region's own water over the depth (a terrain pixel's, and a prim fragment's), and the sun's shadow asked where the bent ray enters the water, softened
by eight rays spread by the waves' slopes (the 2D height field holds what stands above the water, so the part of a ray under water is not walked:
neither terrain nor a submerged prim shades what lies under it in 2D, and an entry pixel under land or a prim above the water blocks the ray).

The water surface is drawn over the bed and no caustics are drawn in 2D. A dry region, and flat land at exactly the water's height (less than 1
micrometer under it), is lit as dry land. The stored stages are 8-bit, so a dry surface lit above white is clamped before the haze (a few levels in
very bright skies, ADR 0049 amendment).

**The light** is the viewer's deferred chain for a legacy diffuse surface under a sky whose `reflection_probe_ambiance` is 0 (every sky of Halcyon's
default day): linear albedo times `amblit + min(n . L, lit fraction) * sunlit` plus the prim lights, where `sunlit` is the sunlight color (scaled to
a maximum channel of 1) through the atmosphere, converted to linear, and `amblit` the luminance of `pow(cloud-adjusted ambient, 0.9) * 0.57`, slightly
less on faces along the light's line, converted to linear. The moon lights with the same sunlight color (the viewer's deferred shaders never read
`moon_brightness`). No gain, no reference: Halcyon's default midday lights flat white ground to about `(233, 212, 185)`. Slopes are hillshaded from
the terrain normal (prim faces use their own normal), and a darker sun darkens everything with no floor.

**The display step** is the viewer's for such a sky: no exposure scale and no tonemap (the tonemap pass runs in its no-post mode, so neither
`RenderExposure` nor auto-exposure applies), a clamp to 0..1, the sRGB encoding and the sky's legacy gamma `1 - (1 - c)^gamma` (the identity at
Halcyon's gamma 1).

**Other skies** take the viewer's other paths, chosen by `reflection_probe_ambiance` (ADR 0049 amendment): a sky **without** the key (the viewer
erases it when it saves a sky converted from Windlight) is drawn in the viewer's classic mode (colored ambient, `sunlit * 1.35`, the classic combine,
final scale 1.1, prim lights x 0.9, the same display); a sky **above 0** takes the HDR path (haze and sky radiance x `sqrt(gamma) * 2`, the ACES
tonemap mixed 0.7 at exposure 1, no legacy gamma; its auto-exposure and reflection-probe ambient are not modeled). Each region with such a sky is
named once per renderer in the log. The haze's glow term uses the sky's own `glow`.

### Prim lights and projectors

Fullbright and glowing faces skip the light grade. Prim lights (`ExtraParams` 0x20, color bytes read as linear like the viewer, radius up to 20 m, at
most 128 per render) add light with the viewer's radius and falloff.

A light whose prim also carries a light-image parameter (`ExtraParams` 0x40) with a non-null texture is a **projector**
([ADR 0047](adr/0047-projectors-as-textured-frustum-lights.md)): it lights only the frustum along the prim's local -Z (vertical FOV from the
parameter, aspect `scale.x / scale.y`, origin behind the -Z face) within the same 1.5 x radius sphere, with the texture's colors (linear, blurred
from the focus distance toward the far plane, faded at the border; a missing or undecodable image projects the viewer's constant `0x7f` gray) and the
viewer's legacy ambiance, which reaches only surfaces facing away from it.

A null texture is an ordinary point light, whatever its other values; a light image without a light parameter is no light, and so is a projector
(non-null texture) with a non-finite FOV, focus or ambiance.

Every projector is **shadowed** (ADR 0047 amendment) by a depth map of its own, a 256 x 256 perspective raster from the projector (near `dist + 0.01`,
far `dist + 1.5 x radius`, as the viewer's) over the visibly opaque triangles the picture draws that face the projector inside its frustum, never over
the sun shadow's height field, so a projector under an eave is not blocked by the roof above it.

Terrain casts shadows onto terrain and prims (a ridge shades its lee): each receiver's segment to the projector is tested against the picture's own
terrain surface, so a surface point is never shadowed by its own surface (no sampling-mismatch acne); the depth map compares receiver-plane depths, so
a planar receiver has no such acne either, at any FOV.

The shadow removes the diffuse term only; ambiance and point lights are never shadowed. A per-tile budget (262 144 caster triangles, each counted once
per projector that sees it, and 268 435 456 shadow-map texel tests) fails the tile when exceeded, as the rasterizer budget does, with a message naming
the counts; every render with projectors logs its counts. Sun and moon shadows come from the [height field](#sun-and-moon-shadows) instead.

### Haze

Haze is the viewer's blend `surface * atten.r + srgb_to_linear(2 * haze colour)` for a camera 256 m (or `max_y`) above every point, absolute and the
same for every sky (the default sky hazes too, a little: black ground shows as `(7, 11, 21)`), so dense fog grays the region out. A water-only frame
is the default's light and haze over its own water.

### Sun and moon shadows

In every frame, the default's included ([ADR 0035](adr/0035-environment-shadows-from-a-height-field.md)), whose sun (else moon) is up, structures,
plants and terrain relief shade what lies away from the light.

The rasterizer captures a **height field** of the picture's own top surface (meters at each pixel center, row 0 north: the terrain, or the highest
visibly opaque fragment found by the picture's own depth test, so translucent, alpha-masked, invisible and omitted surfaces do not cast (a plant's
alpha-mask texels are the exception: a sampled alpha of 128 or more is opaque, see the plant mask cutoff above); clamped up to the water surface), and
`HeightShadow` sweeps it once along the light's horizontal direction (a running shadow height per ray falling by `tan(elevation)` per meter, so cost
is linear in pixels at any pixel scale, 0.35 s of a 4096 x 4096 sweep measured in a Debug build, and cancelable within a step; capped at 256 m, with
a 0.3 m soft edge; no shadow for a light at or below the horizon, a vertical light or a light with no color).

A shadowed pixel loses the sun's direct term only: the ambient, prim lights and emissive faces are untouched. Order per pixel: surface color, light
with shadow, water fog, haze; a shadowed shallow-water pixel is darker, in deep water the fog color hides it. A night with no body up casts nothing,
and with `Enabled = false` nothing is cast and the picture is the classic one. The height field is not an output; it exists only during the render.

### Parcel environments

A parcel with its own day cycle ([ADR 0036](adr/0036-parcel-environments-as-a-per-pixel-frame-field.md); `parcel_environment`, joined to `land.UUID`)
shows it on the 4 m cells of its `land.Bitmap`, with **hard seams** (nearest cell, no blending). The bitmap is Halcyon's: 512 bytes, 64 x 64 cells,
row-major with y outer, least significant bit first, row 0 south (the north-up image flips it), NULL meaning the whole region; one that is not 512
bytes is ignored with a warning.

Parcels are read only when the region allows them (no `region_environment` row, or `allow_parcel_override` = 1, Halcyon's default; with the switch 0
no parcel row is read at all). A parcel with no cycle, or an unusable one, shows the **region's** frame, not the default, and a script layer needs the
parcel's own cycle (Halcyon discards it otherwise).

Bitmaps that overlap give each contested cell to the lowest parcel id with a warning; cells no parcel claims show the region's frame. Frames are
deduplicated by value in a table of at most 32, and each pixel takes the frame of its cell: a default-frame pixel renders as the default frame's own
uniform render (lit, shadowed, hazed, default water) even inside a custom region and the reverse, and every stage (water, light, haze, shadows) uses
the pixel's frame while the water height, terrain, prims and lamps stay region-wide.

Cast shadows run one sweep per distinct light direction among the parcels' frames (at most 4; a frame beyond them is lit but casts none), each pixel
using its own frame's sweep, so a tower can shade a neighboring parcel in that parcel's sun direction. A region with no distinct parcel environment,
`Enabled = false` or `allow_parcel_override` = 0 renders as if there were no parcels. Reads are bounded: 128 parcel rows, 512 KiB per text column and
4 MiB of text over all parcels of a region ([database compatibility](database-compatibility.md#parcel-environments)); more degrade with warnings,
never a failed tile. Review images are `environment-parcel-*.png`.

### Memory at large tiles

Counted for 4096 x 4096 = 16 777 216 pixels, 64 MiB per 4-byte array. An environment render holds, beside the caller's 64 MiB bitmap, the 64 MiB of
unfogged terrain colors and, while the shadows are swept, the 64 MiB caster field and, with more than one light direction, one more 64 MiB planes
array (directions are swept one at a time into it): **192 MiB** at most with one direction, **256 MiB** with two to four, falling back to 192 MiB once
the sweeps are done (ADR 0035).

Projector shadow maps add 256 KiB per kept projector, at most 32 MiB at the 128-light cap, independent of the tile size, plus the collected caster
triangles while the maps are built: about 144 bytes per triangle and projector that sees it, so about 36 MiB at the projector shadow budget and up to
about 72 MiB while a list grows, per concurrent render (ADR 0047). Since ADR 0043 every enabled render, default regions included, holds that memory; a
render with `Enabled = false` holds only the bitmap.

**What to do.** One shared renderer serves every parallel region render and `Startup.MaxParallelism` defaults to unbounded, so the process total is
that figure times the concurrent large renders: on large-tile (`PixelScale` 2048 and up), many-core hosts with `[Environment] Enabled`, set
`MaxParallelism` so that the concurrent renders fit the memory. Which directions a region has is up to its parcel owners, so the operator's
`MaxParallelism` is the bound.

### Work inside a render, at the same time

The per-pixel ([ADR 0085](adr/0085-row-parallel-passes-and-direct-pixel-access.md)) passes (terrain, grading, the rasterizer, the water surface,
display and haze, the drape bed, the ocean tiles) split their rows over the shared thread pool, and a zoom level's 3D parents are composed at once.
Both are bounded by the same `Startup.MaxParallelism` (else the processor count), shared among the region renders or ring tiles running at once, so
the bound also caps the work inside a render; there is no thread per region.

Row splitting adds only per-worker scratch (the rasterizer's row buffers, a few rows of the tile each), never a second copy of the tile; the classic
terrain (`[Environment] Enabled = false`) holds 5 bytes a pixel more while it is drawn (80 MiB at 4096 px). Composing parents at once holds, per
composition running, the parent's drape, one decoded child drape at a time and the children's structures and plants; parent structure bakes stay at
two at a time.

Measured on the development grid (15 regions, 32 threads, `MaxParallelism` -1): a full 1024 px run with 3D peaked at 2.0 to 2.3 GiB resident (2.1 GiB
before ADR 0085), a 256 px run without 3D at 0.45 to 0.56 GiB. A host short of memory lowers `MaxParallelism`, which now also lowers the work inside
each render.

### The same pixels on every machine

The graded pixels pass through `Math.Exp` and `Math.Pow` (sky light, haze, water fog, gamma), which .NET takes from the platform's C library, so a
golden hash of a non-default scene is exact on the platform that recorded it (this Linux x64 host, glibc) and can differ by one rounding on another
libm without any change in the code (the water-fog and default prim paths use `Math.Pow` too). The goldens have been run on no other platform yet
(including CI): treat a mismatch there as a prompt to re-inspect the review images before re-recording.

### How prim lights are read

Prim lights come from their own read-only query, not from the geometry pass (ADR 0034, amendment 2026-11-28). A lamp that is too small (1 m or less),
untextured, phantom, fully transparent, group-owned or off the region square still lights its surroundings, and its geometry is not drawn. The query
selects prims (`PCode` 9, not attachments) whose `ExtraParams` contain a light parameter, at most 4096 rows (and 1024 bytes of `ExtraParams` each) per
region database, neighbors included and shifted like prims, and runs for every render with `[Environment] Enabled`, the default frame included (ADR
0043); with `Enabled = false` nothing extra is read. The geometry query is unchanged by it. It also returns each prim's own rotation and scale, which
only a projector uses (ADR 0047); a projector's image is read through the texture cache like a face texture (its existing color summary, no new
processed content), and only for the projectors that survive the 128-light cap, which ranks a projector as the point light it would be.

### Pictures to check

Fixtures are synthesized ([environment fixtures](../tests/fixtures/environment/README.md)). Review images are written as `environment-*.png` (water,
default, default-lit (ADR 0049: the default environment by its own values), void-ocean, noon, dusk, night, moonlit, fog, hillshade, water and fog
strip, night-small-lamps, deep-default-water), `water-surface-*.png` (ADR 0050: default and custom water with and without the surface, the missing
map), `ocean-ring-*.png` (ADR 0051: a bottomless default region, the ring tile east of it and the far tile) and `projector-night*.png` and
`projector-shadows.png` (ADR 0047) when `ANAX_RENDER_REVIEW_DIR` is set.

## 3D tiles: terrain and water

[ADR 0058](adr/0058-terrain-and-water-3d-tiles.md) writes a [3D Tiles 1.1](https://docs.ogc.org/cs/22-025r4/22-025r4.html)
tileset beside the 2D map, on by default (`[Tiles3D] Enabled = true`). A **node** of the tileset is one region or one zoomed-out tile, and its **drape** is the picture laid over its ground. Static structures
(buildings and other objects) are a second content on the same nodes ([ADR 0060](adr/0060-structure-mesh-in-3d-tiles.md), textured and lit by [ADR 0063](adr/0063-textured-lit-structures-and-traced-shadows.md);
see [Structures](#structures)). Linden plants are a third content, instanced species models ([ADR 0080](adr/0080-linden-plants-as-instanced-species-models.md); see [Plants](#plants)).

### Files

`MapTilePath/3d/tileset.json` and `MapTilePath/3d/<z>-<x>-<y>-<hash>.glb`: z is the 2D zoom (1 = one region), x and y the node's south-west region
coordinates aligned as the 2D zoom tiles, hash the first 16 hex digits of the file's SHA-256.

Serve the folder as static files; a client loads `3d/tileset.json`.

### Frame

Grid meters: x east, y north, z up (simulator heights), origin at region (0,0)'s south-west corner at height 0; region (X,Y) spans x 256X to 256X+256.

The root has an identity transform and each tile a translation to its own south-west corner.

It is not geographic: a viewer chooses where to put it (in three.js, a group matrix such as an east-north-up frame at any point).

glTF content is y up, as 3D Tiles expects.

### Region tile

The 256 x 256 height doubles as a 257 x 257 grid reaching the region's edge, simplified by RTIN with every sample within 0.25 m of its triangle, and
an opaque water quad at the region's water height.

There are **no skirts** ([ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md), the page builds its walls,
[ADR 0077](adr/0077-skirts-built-by-the-page.md)); the surface mesh ends at the region's edge, so a generic client shows the cracks between levels of
detail and the paper edge beside the void (accepted under [ADR 0071](adr/0071-best-effort-3d-tiles-compatibility.md)).

The surface and the water quad both use one unlit (`KHR_materials_unlit`) material whose texture is the drape (an embedded KTX2 picture), so the water
shows the 2D map's water look and hides the terrain under it.

With environments enabled and water in the region ([ADR 0068](adr/0068-view-dependent-demo-water-over-a-baked-fallback.md)) the tile has two
primitives instead: the terrain textured with the **bed** (the same drape with the submerged ground lit but not fogged and no water surface; under the
water it, and every submerged structure texel, is lit by the sun bent at the surface and dimmed per channel along the sun's and the sky's legs through
the water, its shadows' edges softened by the share of eight rays spread by the waves' slopes, [ADR 0087](adr/0087-underwater-sunlight.md); the 2D
tile takes the same light since ADR 0087's 2D lighting, from the same light model), and the water quad with its own material (`alphaMode` `BLEND`,
alpha 1) whose picture is **one flat color**, `baseColorFactor`, the mean of the drape over the region's submerged texels (a plain glTF viewer shows
flat water, not the 2D map's water; ADR 0078), the `_ANAXWATER` marker attribute, and `EXT_structural_metadata` (used, not required) with a lossless
property texture: the `depth` code in a gray PNG, and the sunlit fraction `lit` and the bed's sun share `sun` in a second PNG that holds the ones that
vary (gray for one, red and green for two); one that is 0 or 1 all over the tile has no picture and is its class property's `default`
([ADR 0094](adr/0094-smaller-textures-in-the-3d-tiles.md)).

The unmipmapped linear sampler is their own; the page reads the bed from the terrain's drape and the schema has no `bed`. Depth codes are
`round(255 sqrt(min(d, r) / r))` meters, with the range `r` 64 m, or the region's deepest bed where that is deeper, which the water primitive then
states as `extras.anaximander.depthRange` (ADR 0076, amended 2026-12-21; a parent takes its children's largest range and recodes the others).

Where the water stands more than 0.25 m above what lies across a region edge (the neighbor's terrain or water, or 20 m, the default water height,
over the void), a third primitive, the **side panes** (`_ANAXPANE`), closes the side from the water down to that level: opaque, unlit, no texture and
no texture coordinates, the flat color of the water (no baked depth ramp). Where the levels are about the same nothing is added; the [ocean](#ocean)
covers the void side of such an edge.

Environments disabled and dry regions keep the single-material tile. A parent's water color is the mean of its water children's colors, equal
weights.

### Skirts, in older output

Until [ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md) (`BakeVersion` 10) a tile also carried a skirt primitive (`_ANAXSKIRT`,
[ADR 0074](adr/0074-outward-skirts-as-a-darkening-cross-section.md), [0075](adr/0075-skirts-drawn-by-the-page.md)).

The demo page has built its own walls since [ADR 0077](adr/0077-skirts-built-by-the-page.md): as each terrain tile loads it builds them from the
border of the terrain mesh, hung to one depth for the whole grid (the ocean's height less the fade depth of the default look's water, 120 m under the
sea on the development grid).

A tile's height range is now the surface's and the water's; the bounding box no longer reaches 0 m.

The page still removes a mesh that has `_ANAXSKIRT` from output made before ADR 0078, and the reader skips such a primitive.

### Ocean

Decided in [ADR 0070](adr/0070-the-3d-ocean-and-a-common-skirt-floor.md), trimmed by [ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md).
With environments enabled the tileset also has **one plain ocean tile**, a child of the root beside the region tree: `ocean-<hash16>.glb`, rectangles
of flat water at 20 m (the default water height) over every cell that is not a region (the 2D ring's cells included), out to 128 region widths (about
32 km) past the grid.

It is one opaque, unlit, double-sided primitive with positions only: no texture, no texture coordinates, no marker and no property texture, one
constant color in `baseColorFactor`, the mean of the 2D far ocean tile's picture. Its node has `extras.anaximander.ocean.kind = "plain"` and a
`source` hash; the root's `extras.anaximander.ocean` holds the `height`.

The 3D ring tiles (`ocean-ring-<x>-<y>-<hash16>.glb`) and far tile (`ocean-far-<hash16>.glb`) of ADR 0070 are no longer written; the 2D ocean ring is
unchanged. The names are owned like the others: written before the index, kept 24 h after the index stops naming them (the superseded ring and far
files too, once), removed only from an authoritative snapshot.

Environments disabled, no look file or no regions: no ocean tile.

### Drape

The same renderer and passes as the region tile, called with no prims, at a constant 0.25 m per texel (1024 px for the region's 256 m) whatever
`PixelScale` is ([ADR 0067](adr/0067-constant-quarter-metre-region-drape-stored-as-jpeg.md)), stored as KTX2
([ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md), see [Pictures](#pictures)): terrain color, water fog, light grade (sun or
moon, hillshade, night, prim lights), shadows of the terrain on itself, wavelets on water.

The overhead haze is left out because a 3D view is not overhead; the display step is applied last, per pixel with its cell's frame, as for structure
texels (ADR 0064: the identity for gamma-1 legacy and classic skies, so those tiles are unchanged).

No prim is drawn but what lies on the ground ([Ground paint](#ground-paint)), and the structures cast their shadows on it: the sun's (or moon's) and
projectors' shadows are traced through the region bake's voxel grid and the terrain (ADR 0063), so the drape is drawn with its region's structures;
each ray meets the terrain from the drape point's own height and, for the sun, for 256 m across, as the 2D height shadow does, so a terrain shadow is
as long as in 2D at any bake voxel, in the order base color, light grade with shadows and local lights, water fog, water surface.

The 2D tile keeps its own height-field shadows. Environments disabled: the classic terrain and palette water.

The lighting is baked; there is no normal map or height map for viewer lighting.

### Ground paint

Decided in [ADR 0097](adr/0097-ground-hugging-surfaces-painted-into-the-ground.md). Paths, plazas, floors, rugs and whatever else faces up within
**0.25 m** of the ground are painted into the drape with their own opacity and left out of the structures, sides and undersides included.

The height is measured over the higher of the terrain and the simplified mesh drawn for it. It is decided for each 0.25 m column, so a path is painted
while it is low and a structure once it lifts off, for example onto a bridge. Near the limit a column goes with its own surface round it, so a flat
slab over bumps does not break into patches.

Several surfaces are painted from the lowest up; under water they go into the bed; a floor nobody can see is not painted. What stands on paint reaches
down to the ground, and where a path turns into structure the structure goes on under the paint for two columns and sinks into the ground, and where
paint ends at something standing it goes on a little way under it, so no bare ground shows between the two.

Paint casts no shadow and lies in those of everything else. Curbs, steps and platforms up to 0.25 m high become flat.

An opaque surface that comes up out of the ground and leaves it, such as the flank of a mound or a rock, stays a structure down into the ground
([ADR 0102](adr/0102-structures-meshed-on-into-the-ground.md)), and nothing more than 1 m over the ground is painted. The limit is the constant
`GroundPaint.Limit`, the same at every cell size.

### Parents

One per 2D zoom tile: the children's visible surfaces (the higher of terrain and water) resampled at the parent's spacing and simplified with a
proportionally larger tolerance; the children's decoded drapes scaled into its quadrants (area-averaged when the reduction is more than 2 : 1) in a
drape of `PixelScale` pixels, also KTX2. Empty quadrants have no geometry.

When a child has view-dependent water (ADR 0068) the parent's surface is its terrain only, textured with the composed beds, and each child's water is
a set of flat rectangles at that child's own water height over the parent cells whose center is under it, with a property texture composed of the
children's (texels outside the water filled from the nearest water texel), so the page's water reaches every zoom; parents get side panes by the same
rule along each region's water edges.

### Updates and safety

Rendered regions' tiles are written first under new content names, then the changed ancestors, then `tileset.json` is replaced last; a reader sees the
old tree or the new one.

A superseded file stays for `[Tiles3D] RetainHours` (default 24) after the index stopped naming it, so a viewer that reloads `tileset.json` at least
that often never meets a missing file; the clock is in memory and restarts with the process. Expired files are removed only after an authoritative
membership snapshot.

A cache in front should give `tileset.json` a short max-age; the content-addressed `.glb` files can be immutable.

Only our names in `3d/` are ever removed: links, directories, empty or special files and other names are never touched, and a `3d` that is a link or a
file, or an index that is not our regular file, makes the application skip 3D output with a warning.

Cancellation before the index is replaced leaves the published tree as it was; after it, cleanup is simply deferred.

### Failures stay apart from 2D

A failed drape render or staging never fails a region's 2D update or a startup run: it is a warning naming the region, which keeps its published 3D
tile until the region is next rendered.

A failed 3D commit is a warning too: the published index stays, and the next update retries the commit (with nothing new drawn, at most every 5
minutes), so on a quiet grid 3D can lag 2D. Only cancellation propagates. No drape is drawn while the operator owns `3d/` or its index.

### Plants

Decided in [ADR 0080](adr/0080-linden-plants-as-instanced-species-models.md). Linden trees and grass are not part of the structure bake: a node with
plants lists `3d/<z>-<x>-<y>-plants-<hash>.glb` last in its `contents`.

The plant set is the 2D tile's (the 2D plant pass decides it at `PixelScale`, with its scale filter, template cap, shares and texture omission); a
tree is delivered by the region that owns it, a grass patch as its blades that 2D draws, one instance each.

Each species present is one model (the viewer's skeleton: bark at 5 sides, each leaf cluster two crossed quads; a blade one quad) under glTF
`EXT_mesh_gpu_instancing` (required), each instance a translation, rotation and scale from the prim (y up as every content: `(east, up, -north)`, the
rotation `(x, z, -y, w)`, the scale `(sx, sz, sy)`).

Its texture is the species' (not user data), decoded from the asset itself (not the 2D pass's 32-texel chain), lit and shipped as a PNG of at most 256
texels a side, alpha-masked at 0.5 (2D's 128), with the opaque color bled 8 texels outward; its light is baked per environment frame, averaged over
headings (ADR 0057) with the frame turned so the light is in the east: the texture lit under the brightest of 33 normals, each vertex's `COLOR_0`
(normalized bytes) the share kept at its normal's up component, `extras.anaximander.plant.light` the 33-step table. Bark is single-sided, leaves and
blades double-sided, all `KHR_materials_unlit`.

Each placed plant also carries its own light ([ADR 0082](adr/0082-linden-plants-lit-by-per-instance-light-grids.md), in the extension
`ANAX_plant_light`, which a client may ignore): a tree a 4 x 4 x 4 grid over its model's box in the model's frame, a blade one sample, each sample the
sun's visibility (8 rays through the structures' grid, the terrain and every placed plant's masked leaves) and the local light (point lights without
shadows, projectors with traced shadows) as a share of the reference color; `_AMBIENT` is the sky-only vertex light beside `COLOR_0`'s full-sun one,
and the page lights a texel `mix(ambient, full, visibility) + local`, sampling a content's one 3D grid texture by the model-frame position.

A node with a plant whose middle is under its region's water also carries the instance attribute `_WATER`
([ADR 0087](adr/0087-underwater-sunlight.md): the tint the water's sun and sky legs give it, white above the water), and the page lights it
`mix(ambient, full, visibility) · water + local`.

Every kept plant (a neighbor's tree that 2D draws too) shadows the region's drape: the drape's sun shadow and its projectors' light trace each texel
through the placed models' triangles with their masks, as well as the structures' grid; the structures' texels are shaded by the plants the same way
(sun and projectors). Plants do not shade the water.

A parent (zoom 2 and up) composes its children's plants with the cheaper models (bark at 3 sides on segments at least a quarter of the trunk's width),
keeping those at least `GeometricError(zoom) / 4` tall (grass never), at most 4,096, the tallest first, with their light grids.

A region with plants takes the plant rows, the plant version, the 2D size and the shares into its reuse key and writes reuse record format 5 (with the
plant content's name and extent); a region without plants has a format 4 record.

### Structures

A node with structures lists two contents, terrain first, and the second is `3d/<z>-<x>-<y>-structure-<hash>.glb`: one unlit mesh with a texture atlas
(KTX2 pages up to 2048 texels, square, or a square's upper half where the charts end there, 0.25 m texels at a region tile, the parent's cell at a
parent) whose color is the source surface's own, graded by the 2D map's light code at each texel's 3D point and the source's own smooth normal
([ADR 0099](adr/0099-surfaces-lit-with-their-own-smooth-normals.md); sun or moon, night, prim lights, projectors; fullbright unshaded; the display
step after the grade, emissive texels included; no haze or ambient occlusion), with hard sun shadows traced through the voxel grid and the terrain and
projector shadows cast by the source triangles under ADR 0047's rules (ADR 0063).

Charts have 4-texel gutters on 4-texel blocks, so mip levels 0 to 2 never mix charts.

It is not the prims: the region's visible static surface (the same prim loop, face sampler and omission rules as 2D, every facing, an 8 m margin, 9 to
64 m with voxels from 0.5 m up, plants skipped, and of the neighbors' prims only those that can reach that margin, each placed in its own region's
frame so that both regions get the same points) is sampled (but for what is painted into the drape, see [Ground paint](#ground-paint)) turned into
0.25 m voxels with thin sheets thickened to two voxels, cut at the terrain (not at the water plane since ADR 0068: what is under water is published
and the page's water draws over it; bake version 6) but meshed on for two voxels under it, so that no rim hangs over the ground (ADR 0102), its
enclosed interiors filled, remeshed by marching cubes and simplified to within half a voxel (0.125 m).

Parents cluster their children's structure files on a grid of 0.25 m doubled per zoom (mean positions, a light simplification), textured from the
children's pages (not relit), and are kept when those files are unchanged.

Along an edge or corner with a neighbor region both regions bake the same solid near the edge and cut it exactly at the edge, so they meet on the
same vertices (a face lying in the edge plane belongs to the region owning the object that made it, and the bake reads its adjacent regions' terrains
for the ground there, the shadows they cast and the altitude rule), and parents keep their shared edges identical too; over the void a region's own
prims are drawn whole and closed however far they reach (the void has no ground or sea floor), and every node's bounding box is fitted to its content
and its children's boxes.

Meshes above the 2D 8,192-triangle cap are used in 3D under their own budget and cache (an [animated object's](#animated-objects-animesh) in 2D as
well), and a bake takes at most half the texture decoders; 2D is unchanged byte for byte.

Bounded per tile by stop lines derived from a 1.5 GiB memory budget per bake (two bakes at once) and the render deadline (neither with a [cell
size](#cell-size)); a prim past the input bound is omitted with a warning, a tile past a memory bound is baked again with larger voxels or cells (with
a warning, and the larger geometric error that implies published on its node; such a tile meets only neighbors baked with the same voxels at the
seam), and a failed region bake keeps the region's published tile; a failed parent keeps its last structure once and then has terrain only until a
bake succeeds.

A region's drape and structures are one bake: a region whose inputs (prims, terrain, environment, lights, neighbors) are unchanged reuses both
published files at startup (an input key in the processed store's `<region>.structure3d`, which since ADR 0100 holds all the 2D tile is drawn from as
well, the code included; without that store, a region that did not [change](configuration-and-lifecycle.md#partial-updates) keeps them), and a
neighbor appearing or leaving, or a neighbor's terrain changing, bakes it again (so every update reads the eight neighbors' terrains before it can
reuse, an accepted cost).

A file an operator puts in `3d/` that matches the structure name is treated as owned, and a downgrade to a build without structures leaves structure
files in place.

Measured on the geometry fixtures, drape included: Region A 5.0 s and about 0.29 GB, 202 KB; `lab-04` 12.5 s and 0.75 GB, 0.86 MB.

### Look file

Decided in ADR 0064. `3d/environment-<hash16>.json`, named by the index's root `extras.anaximander.environment` and written before it: derived,
integer-coded aerial values per distinct environment (extinction, scatter at nine glow knots, reach, light direction, a tone table of the display
step, HDR scale), quantized and roughed up by a repeatable jitter, keyed on each value's own code under a private per-installation salt (ADR 0069;
derived from the configuration, ADR 0072), so the source settings cannot be read back and a setting shared by many looks ships as one number; a sky
table from the grid's default environment; and per region its lowest terrain, its water height and 64 x 64 map of cell environments (parcels and
regions alike); schema 4 (shape of 3, ADR 0069), which adds per look its derived, integer-coded water values (fog, thickness, a coarse 9-point
reflection curve of the fresnel term at 1/64, wave lean, light direction in quarters of a degree, glint base and sunlit color and glint alpha on a
coarse log scale; ADR 0068).

No raw environment field, texture or UUID. Owned, retained and cleaned up like the tiles; none with environments disabled.

On the 3D page every region and parcel cell area is a fog box from its lowest terrain to its water plus the environment's reach (at most 256 m); with
the 3D ocean (ADR 0070) the void has one too, the grid default's look from the ocean's height up, and the sightline's walk past its 64-column bound
runs on through the void to the horizon.

The page undoes the display step, applies each box the sightline crosses by Beer-Lambert over the exact length inside it, nearest first and with no
cap (the 2D haze terms per box), draws the grid-wide sky and redisplays: a dense-fog region is a white box from afar. The bake's lighting version is 3
(ADR 0099).

### Water normal map

Decided in ADR 0068. `3d/water-normal-<hash16>.png`, 256 x 256, generated by our own code (layered value noise scaled to a fixed RMS slope; never a
region's or the grid's custom map), named by root `extras.anaximander.waterNormal` and written with the look file; owned, retained and cleaned up like
it.

On the 3D page a custom shader confined to the water primitives evaluates the 2D map's water (its fog and its surface, three static wave layers) for the
real view from the shipped values, the depth and lit codes and the bed, and blends over the bed so straight down it reproduces the 2D water
(development grid measurements in ADR 0068).

The fog runs along the view ray to the scene depth the opaque pass drew behind the surface (the page's own scene pass, ADR 0076); since ADR 0078 the
tiles ship no baked water picture and no `bed` property, so the page reads the bed from the terrain's drape and a generic client sees flat water.

No animation.

### Pictures

Decided in [ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md). The drapes and the structures' atlas pages are KTX2
(`KHR_texture_basisu`, required: there is no other picture beside it), which a graphics card keeps compressed: a byte a texel instead of four.

They are UASTC blocks (level 1 for the pages, level 0 with optimization 1 for the drapes) with every mip level in the file, made from the lossless
bake, each level the mean of 2 x 2 stored values of the one above, and Zstandard on each level. basis_universal's own WebAssembly modules make and
read them, run by Wasmtime inside the service (`BasisTextures`), so the bytes do not depend on the processor or the number of threads and a fault in
them is an ordinary error. At most `MaxParallelism` strips of 256 rows are encoded at once in the process.

A parent reads its children's published pictures. The water properties, the sun pages and the plants' pictures stay PNG.

Without the modules (a source build that could not fetch them) the service says so once and writes JPEG drapes and PNG pages; a region is drawn again
once when they come or go. A drape whose `PixelScale` is not a multiple of 4 stays a JPEG. Tiles of either kind are read.

### Structure vertices

Decided in [ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md). Positions are 16-bit (`KHR_mesh_quantization`, required) on a lattice
of 1/128 m in a region tile, twice that a zoom level, whose points are the same places in every tile of the zoom, so neighbors still meet bit for
bit. The bake puts the mesh on it.

Each atlas page is one primitive, or several where it has more than 65,535 vertices, with vertices and 16-bit indices of its own; a node holds what
lies within 512 m (doubled per zoom), and what stands farther off, a skybox, has another node; a longer triangle is halved. The terrain and water keep
float32.

### File size

The region-leaf drape is 1024 px at any `PixelScale`, about 0.1 to 0.5 MB as KTX2 (ADR 0067 and 0096 have the numbers), and the drape work per region
update is about four times that of a 512 px drape. Parents follow `PixelScale` squared.

## Cell size

`[MapTileInfo] DetailCellSize` ([ADR 0093](adr/0093-a-cell-size-instead-of-unlimited-detail.md)) is `auto` or a size in meters: 0.25, 0.5, 1, 2, 4 or 8. `auto`, the default, is what the rest of
this document describes: 0.25 m inside budgets that coarsen or thin out a crowded region. A size is exact: every region's structures are baked at that voxel and texel, their parents at
twice it a zoom, and neighbors meet at their edges. It also lifts every detail budget, in 2D and 3D ([ADR 0091](adr/0091-unlimited-detail.md) lists them): every sculpt and mesh of a region,
meshes up to the parser's 131,072 triangles, every light, plant, translucent layer and projector shadow.

With a size, three things are drawn for the cell (the 3D voxel; in the 2D tile its own pixel, 256 m over `PixelScale`: 1024 is 0.25 m):

- **Round prims** (cylinders, spheres, rings, tubes, round holes, circular paths) keep 12 sides while those are within half a cell of the true curve and otherwise get the viewer's finest: 24
  sides, and up to 48 steps round a twisted ring. At 0.25 m that is a cylinder over 7.3 m across. Past 29 m the viewer's own 24 sides are more than half a cell from a circle.
- **Textures** keep as many texels as the face needs for none to be larger than a cell, up to the picture's own resolution, and each cell takes the mean of the picture over it. A picture
  repeated once over a 64 m floor is so read at 256 texels at 0.25 m, not 32. The finer levels live in a cache of 256 MiB and, while in use, in the memory a bake asks for.
- **Sculpts** are built on the viewer's finest grid, 32 sides, or 8 when the whole sculpt is no larger than a cell.

**The costs are real at 0.25 m.** On one synthetic city region (784 towers) the 3D bake needed 4.5 GiB of memory where `auto` needed 1.5 GiB,
and its structure file grew from 3.7 to 16.2 MB (at 1 m: 0.5 GiB and 1.7 MB); a real crowded region can need several times that. The 3D page has that much more to
download, decode and draw, which a phone or an old graphics card may not manage.

- **Memory.** Work asks one gate for the memory it expects to need and waits until it fits in three quarters of what is available (other programs and a
  container's limit count). Large bakes so run one at a time. The log gives the estimate of every bake from 1.5 GiB up, what it counted afterwards, and each wait.
- **A region too large for the machine.** A 3D bake that needs, by what it counts as it goes, more than three quarters of all the memory of the machine (56 percent of a container's limit)
  is skipped: one warning names the region, the need and the limit. The region keeps its published 3D tile when that has structures, and otherwise gets a tile of its terrain, water and
  plants without them; its parents show the same. The next update of the region or the next start tries again. The 2D tile and the parents have no such limit: they are tried whatever they need.
- **Time.** No deadline ends a tile or a bake. Cancellation does, as always, and database commands and asset reads keep their timeouts.
- **What stays.** Guards against damaged and hostile assets, the size of one array or file, visibility rules such as the altitude rule, the viewer's own finest shapes, and the terrain
  drape's 0.25 m. What a remaining limit cuts is named in the log; a structure that cannot be made at the size is left out, never made coarser.
- **Switching.** Every 2D tile, region bake and 3D parent is made again.

## Assets, failures and time limits

The renderer samples small area-averaged RGBA mip levels of each texture (at most 32 pixels per axis, the 1x1 mean being the summary level and the
classic terrain level, [ADR 0027](adr/0027-area-averaged-texture-mips.md)). With environments enabled the four terrain slots are decoded through their
own path with levels up to 64 per axis (processed kind 5), averaged with alpha ignored as the viewer ignores terrain alpha, and sampled at the level
closest to the pixel's footprint ([ADR 0065](adr/0065-viewer-terrain-composition-and-detail-textures.md)).

TextureCache shares one in-flight task per ID and retains at most 4096 decoded textures (their mip levels) in LRU order. Decoded SKBitmaps are
immediately disposed; no cached native bitmap lease can outlive an eviction. Up to four decodes run concurrently by default.

Misses, corrupt assets and per-caller fallback colors are never memoized under a real ID. A missing asset can be found later. Zero IDs return the
caller's fallback.

Chattel's Task-returning overload preserves local folder-tree reads and serial parallel upstream groups. Reads use SkipWrite: late shared transport
results cannot write after application cancellation. Only tracked, successfully decoded results may be persisted to the unchanged .pbasset folder-tree
layout. Existing immutable files are not rewritten. Cache shutdown cancels and drains tracked work.

Raw persistence requires a surviving caller at its authorization boundary; a late read whose only caller canceled may seed process memory but cannot
write storage.

Optional [private processed region files](configuration-and-lifecycle.md#private-processed-data) carry successful summaries across restarts. They
remain separate from raw Chattel assets, public tiles and png-v1 zoom caches.

A true miss uses the existing terrain fallback and omits an uncertain prim face. Corrupt or unsupported image data logs a decode warning with the same
respective behavior, without caching it. Known invisible textures are rejected before any asset read; the verified white built-in needs no lookup.

Upstream errors/timeouts abort the tile and retain its prior complete output. Cancellation propagates through asset waits, terrain columns, prims,
zoom traversal and pre-publication checks.

Caller cancellation does not poison a shared read needed by another caller.

JPEG 2000 codestream/JP2 and JPEG signatures are checked before AssetTools decoding; unsupported TGA stays a retryable decode failure, rather than a
silently cached color.

The following settings are available in [TOML configuration](configuration-and-lifecycle.md):

| Section / setting | Default | Meaning |
| --- | --- | --- |
| AssetsRead / ReadTimeoutSeconds | 60 | Shared texture read/decode budget |
| AssetsRead / ReadGroupTimeoutSeconds | 30 | Chattel deadline for each parallel upstream group |
| AssetsRead / DecodedColorCacheEntries | 4096 | Maximum retained decoded textures (the name predates the mip levels) |
| AssetsRead / MaxConcurrentTextureDecodes | 4 | Maximum concurrent texture and sculpt-map decodes. Each can use about 200-250 MB at the 4096x1024 bound (pooled buffers stay until trimmed), so plan memory for roughly this value times 250 MB |
| MapTileInfo / RenderTimeoutSeconds | 120 | Cancellation budget propagated through a render; with a cell size it bounds only the reads before a 3D bake |
| MapTileInfo / DetailCellSize | auto | The 3D structures' cell in meters (0.25 to 8), exact for every region and without detail budgets ([below](#cell-size)) |

Values must be positive.

Existing synchronous codec/local disk calls cannot be interrupted midway; cancellation is checked before/after and shutdown
drains accepted work. WHIP cannot abort every accepted transport request, so shutdown retains connector ownership until work drains; late reads have
no write authority. See [configuration and lifecycle](configuration-and-lifecycle.md) for shutdown limits.

## PNG zoom caches and atomic output

Zoomed-out tiles are made from lossless copies, so that quality is not lost at each level
([ADR 0017](adr/0017-skia-ownership-and-png-zoom-caches.md)). The caches, of batch runs and servers alike, live in `raw/png-v1/<PixelScale>/<zoom>-<x>-<y>.png`, with PNG
signature and twice-PixelScale dimensions checked on load. Old `raw/*.tiff`
files of version 2.x are never read, renamed, converted or deleted. Public
JPEG/PNG filenames and by_uuid X,Y text remain unchanged.

A missing/corrupt required raw cache triggers rebuilding all known zoom trees
from existing public base tiles. This preserves unmodified distant children even
on the first partial update after migration. A base tile that cannot be loaded
aborts its composition instead of replacing good public output with ocean. A
cache lost after preload aborts that update; retry preloads and reconstructs it.
Raw-cache presence never authorizes public cleanup. Membership-driven cleanup
requires a successful [authoritative database snapshot](database-compatibility.md).

**To draw everything again**, run once with `[Startup] Update = "full"` to regenerate base tiles, 3D tiles and zoom trees. A zoom
tile that was deleted is composed again at the next start from the existing base tiles.
Changing PixelScale selects a new cache directory and likewise reconstructs it.
Going back to version 2.x requires a full rebuild with that version, because its TIFF files may be stale.

Failed image encodes/copies/renames propagate instead of being logged as
successful writes.

Images, raw caches, placeholder copies and UUID files are written to a temporary file of a unique name in the same directory, flushed, and then moved
into place in one step. Failure or
cancellation before replacement retains the previous file. Cleanup removes only
the exact temporary path created by that operation. Each file is atomic; image
and UUID lookup are not a multi-file transaction. The public image commits first.
An already-open reader can finish reading its old complete inode.

## Checking the pictures

The drawing tests check pixels, and can write pictures to look at:

```sh
export ANAX_RENDER_REVIEW_DIR="$PWD/artifacts/render-review"
mise run test-rendering -- -c Release -- NUnit.NumberOfTestWorkers=1
```

They cover the decoding of JPEG and JPEG 2000, shared and canceled reads, missing and damaged assets, time limits, cache bounds and local asset storage. They compare the drawing of
terrain, linked prims, water, transparency and zoom tiles with values calculated independently, and check reads during a replacement, failures, and rebuilt caches.

**What they allow.** Opaque and flat colors, water blended over ground and lossless pixels have to match exactly. A JPEG fixture may differ by 2 levels per channel between decoders, a newly encoded flat
JPEG (quality 75) by 3, and an independent bilinear sample by 1. Edges of polygons and seams of resampling can differ from other rasterizers.

**What they do not show.** The scenes are synthetic. Compare tiles of a real grid by eye before a release; [fidelity capture](fidelity-capture.md) describes how to compare
with a viewer.

To check a published build without test tools, a database or a WHIP server:

```sh
mise exec -- dotnet publish tests/Rendering.Smoke -c Release -r linux-x64 \
  --self-contained false -p:RestoreLockedMode=true -o /tmp/anax-render-smoke
mise exec -- dotnet /tmp/anax-render-smoke/Rendering.Smoke.dll
```

This small program uses the real application. It checks asset storage, a JPEG 2000 texture, terrain, rotated linked prims, and the public and raw PNG files.
