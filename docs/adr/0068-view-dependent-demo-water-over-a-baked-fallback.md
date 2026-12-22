# 0068. View-dependent water on the 3D page over an unchanged baked fallback

- Status: Accepted; partly superseded by 0073, 0076, 0078 and 0094; amended by 0087 (the property texture's blue channel)
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: decisions of 2026-12-14:
  `Environment/WaterLook.cs` (new: the shipped water values), `Environment/WaterView.cs` (new: the page's shading as a C# reference),
  `AerialLook` (a look carries its water values) and `AerialLookFile` (schema 3); `Tiles3D/DrapeWater.cs` (new), the drape capture in
  `OBBRenderer.GradeTerrain` and `DrawObjectsAsync`, `DirectBitmap.Water`; `Tiles3D/Glb.cs` (`WriteWater`, the reader), `TileMesh` (water
  rectangles), `Tiles3D/WaterNormalTexture.cs` (new), `Tileset` (owned name, root `extras.anaximander.waterNormal`), `FileIO/RegionTilesetOutput.cs`
  (region and parent water tiles, the normal map with the look file), `Tiles3D/PaneRamp.cs` (new: the side panes' colour),
  `TileMesh.AddPanes`, `DrapeWater.Across` set by `RegionStructureBaker`; `StructureBake` (the water clip removed, `BakeVersion` 6); the page's
  `eng/map-demo/view3d-water.js` (new) wired by `view3d-app.js`, `view3d-aerial.js` (schema 2 and 3; a water plane ends a sightline where only the water was drawn), the `/3d/water-normal-*.png` route and
  `view3d-water.js` in `eng/demo.py`; `eng/fidelity/fidglb.py` reads the water primitive's own vertices. Container-free C# and Node tests with golden vectors from the C# reference, a headless-Chrome check, a read-only
  development-grid publish. Not run on a
  hardware GPU, against owner viewer screenshots (none exist yet), or on an operator grid
- Extends: [0050](0050-water-surface-wavelets.md) (E7 evaluated for the page's actual view, from shipped derived values), [0059](0059-3d-demo-page-with-cesiumjs.md)
  (the page gains a custom shader on the water primitives, `?water=off`, `anax3d.water` and `setWater`), [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md)
  (the look file's schema 3 carries each look's water values; the page shares its tone tables, sky table and region window)
- Supersedes: in part, [0058](0058-terrain-and-water-3d-tiles.md): "one unlit material" and "opaque water hides the terrain under it" for a region
  tile with water (the terrain shows the unfogged lit bed and the water is a second, blended material), and "parents carry no water" (heights
  sampled from the highest of terrain and water). In part, [0060](0060-structure-mesh-in-3d-tiles.md): the water clip ("Ground is every voxel
  under max(terrain, water)" and the visibility test `z >= waterHeight`). Everything else of both stands
- Superseded by: in part, [0094](0094-smaller-textures-in-the-3d-tiles.md): the water properties in one RGBA picture (now the depth in one picture and the shares that vary in another). In part, [0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md): the water values' jitter is keyed per value under a private salt (the look file is schema 4, `BakeVersion` 7). In part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): the water's fog by the property texture's depth (now along the view ray to the scene depth where there is one, with the bed picture trusted only where it is what is seen), and the known gap at the void within 0.25 m of 20 m (closed by the opaque ocean). In part, [0071](0071-best-effort-3d-tiles-compatibility.md): the generic-client constraint behind this choice is relaxed to best effort (the implementation stands until a later change replaces it). In part, [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md): the Cesium custom-material water shader and its pane material (rewritten for three.js in a later stage; the terms, look file and baked fallback stand). In part, [0076](0076-water-and-ocean-drawn-by-the-page.md): "no refraction offset", the blend over the bed picture and the opaque pane ramp on the page (the page draws the water and translucent panes over the scene it drew; the tiles keep `bed` and the ramp until [0078](0078-3d-output-trimmed-for-the-reference-page.md) removes them). In part, [0078](0078-3d-output-trimmed-for-the-reference-page.md): the baked water picture as the water primitive's texture (the water is now one flat colour), the `bed` property and its texture entry, the baked pane ramp and its texture coordinates (panes are flat-coloured)

## Context

ADR 0058 bakes the water into the drape: E1's fog and E7's wavelets seen from straight above, the same pixels the 2D tile shows. From any other
angle the 3D page shows the same flat picture, so shallow water does not look clearer straight down than at a slant, the sky is not reflected,
and the glitter does not move with the view. The owner asked for view-dependent water on the page
over a fallback that keeps every other 3D Tiles client exactly as today, and for parents and submerged structures to follow.

The owner's baked-lighting rule (shading goes into base tiles; no DEM or normal-map output for viewer lighting) holds for terrain, structures and
the 2D tiles. A later owner amendment carves out one scoped exception: the page may shade water from a small set of derived, quantized values plus a lossless
depth and sun-share texture, and a code-generated normal map. Artist data still never ships raw (no EEP field, setting, texture UUID or custom
texture, ADR 0064's rule).

## Decision

**Fallback first.** A region tile with water keeps today's baked water, unchanged, as the base colour of its own water primitive (one quad at the
water height, its own vertices), unlit, double-sided, `alphaMode: BLEND` at alpha 1: a client without the page's shader draws exactly the baked
look (a spike found BLEND at alpha 1 within one level of OPAQUE). Land texels of that picture take the nearest water texel's colour (a breadth-first
fill), so filtering and mipmaps never bring land into the water's edge. A tile with no submerged texel, and every tile with environments
disabled (classic), keeps 0058's single-material layout byte for byte in kind.

**The bed.** The terrain primitive shows the bed picture: the drape itself on land, and under the water the lit bed before any water fog ([0063](0063-textured-lit-structures-and-traced-shadows.md)'s
lighting: the sun's share traced from the bed, point lights and projectors), with the display step. Same size and encoding as the
drape (1024 px JPEG q85, ADR 0067).

**Lossless per-texel values.** The water primitive carries an `EXT_structural_metadata` property texture (used, not required): `depth` and `lit`
from an RGBA PNG at the drape's size (red the depth code `round(255 sqrt(clamp(d, 0, 64) / 64))`, finer near the surface; green the surface's
sun lit share as E7 reads it), and `bed` read from the bed image itself through its own texture entry (texture 3, source 0), so the page's
blend reference is exactly what the terrain draws behind the water and costs no bytes. The property texture's entries use their own linear,
unmipmapped, clamped sampler (EXT_structural_metadata allows only nearest or linear filtering); the bed and the
baked water as drawn keep the mipmapped one. The marker attribute `_ANAXWATER` (scalar 1) confines the page's shader to
water primitives. *Amended 2026-12-20 by [0087](0087-underwater-sunlight.md):* the PNG's blue channel, 0 until then, carries a third
property, `sun` (channel 2): the bed's sun share, `round(255 (1 - Y_without / Y_with))` with `Y` the Rec. 709 luminance in linear light of the
submerged bed texel's graded light with and without the sun's direct term (the same point with its shadow 1), 0 on land, at night and in full
shadow. It is a derived render value (no EEP field, texture or asset ships with it); the page's bed caustics scale the bed's light by it. Alpha
stays 255 and the depth and lit channels are unchanged.

**Derived water values.** Each look of the look file (schema 3) carries a `water` object of integer codes, quantized many-to-one and moved by
-1, 0 or +1 by the content-keyed jitter of ADR 0064 (`anax-water-jitter/1`): `fog` (the water fog colour, 1/1024), `thick` (how fast it
thickens, the extinction's log scale), `reflect` (the reflectance by viewing angle as a coarse 9-point table at 1/64 over the view-normal
cosine, the viewer's `max(0, cos * fresnel_scale + fresnel_offset)` sampled; no fresnel parameter ships), `lean` (how far the reflection normal
leans per unit of wave, the normal scale's `xy / (2 z)` ratios, 1/256), `sun` (the light's azimuth and elevation in quarters of a degree; the
viewer's `waterFogKS` derives from it), `glint` (the glitter's base reflectance and light colour and its GGX alpha, all seven on a log scale of
16 codes per octave, code 0 standing for 0). A fix (owner 2026-12-16) coarsened the table, the glint and the sun
so that no setting converts back exactly: on the test frames a straight-line fit through the shipped table returns the fresnel scale 0.3875 to
0.4135 and the offset 0.4896 to 0.5104 (the EEP defaults are 0.4 and 0.5), the glint alpha returns the blur multiplier 0.0388 or 0.0405 (0.04),
and the sunlight's chromaticity moves by 0.005 to 0.02. The quarter-degree sun puts the light up to 0.375 degrees off (it was about 0.09 at 1/16;
the reflected glitter moves twice that), and the page's straight-down check costs mean CIEDE2000 0.4 to 1.3 against the drape (p95 at most 3.8).
The owner accepted the lean ratios. The reflected sky is the look file's grid-default sky table.
Schema 2 files are still read by the page, which then keeps the baked water; Anaximander's own reader refuses them: on the first
start after this change the previous look file is not read, so offline members with a known position, which are not drawn at startup, have no
look entry until they are next drawn (one warning; their tiles are of the old layout, so nothing on the page reads one).

**The normal map** is generated by Anaximander from code (`WaterNormalTexture`: periodic value noise in four octaves, RMS slope 0.15, 256 px,
tangent-space RGB, row 0 north), published once as the owned, content-addressed `3d/water-normal-<hash16>.png`, named by the index root's
`extras.anaximander.waterNormal`, written with the look file before the index and retained and removed like it. Never a region's custom map,
never an asset; the viewer's own default image was not used (licence unclear for redistribution).

**The page.** A CesiumJS custom shader on the tileset, active only where `_ANAXWATER` is present, computes for every water fragment, at time 0
and with no refraction offset (`WaterView` is the reference; golden vectors check the JavaScript mirror to 1e-9):
E1 along the view path in the water (`l = max(d, 0.1) / max(-v.z, 0.02)`, a flat bed, Beer-Lambert with E1's constants), the viewer's fresnel
from the table at `v.w1`, `v.(w2 + w3)/2`, `v.w3`, `v.wavef`, the grid default's sky reflected about the leaned normal (undone through the void
look's tone table), and the viewer's glitter with its view-dependent normal flattening; then the cell's display step. CesiumJS blends a
translucent fragment with what is behind it in display (sRGB-encoded) values, so the shader returns an alpha and colour whose blend is exact at
the bed colour under the fragment and has the right slope around it (anything else seen through the water, such as a pier, blends with that
slope). Haze stays in ADR 0064's pass, which already ends the view at each region's water plane; because translucent water writes no depth, with a schema 3
look file the pass treats a pixel with no depth whose colour is not the clear colour (by more than 1.5 levels) as drawn water and ends its
sightline at the listed region's water plane (otherwise the water's far edge over the void, where no bed lies behind it, showed the sky). A
pixel with nothing drawn (a tile not loaded yet) stays the sky, and with a schema 2 file the pass is as in 0064. The camera
is kept above the region's water. `?water=off` and `anax3d.setWater(false)` show the fallback.

**Side panes (owner's design of 2026-12-16).** The water is a flat plane, so where it stands above what lies across a
region edge the bed under its edge showed from the side. Where a region's water is more than `TileMesh.PaneThreshold` (0.25 m, one drape texel)
above the higher of its own terrain and what lies across the edge (the adjacent region's terrain or water, whichever is higher; over the void,
the simulator's default water height of 20 m, the level of the planned grid-wide ocean, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md)), the tile gets a vertical pane from the
water down to that floor. A pane behaves like a sheet of smooth clear material showing the water behind it: no wave texture, nothing
streaked down from the surface, only the colour fading with depth. It is a third primitive with its own vertices and the marker `_ANAXPANE`,
unlit and opaque, whose texture is a depth ramp (`PaneRamp`: one column per look, 256 rows at 0.25 m; the bottomless water colour
`fog * min(kd / (kd + ks), 1)^(1/1.7)` in linear light times `0.98^(kd d)` at depth `d`, then the display step), computed from the look file's
shipped values for the region's most common look. The page draws the same baked ramp: a pane must be opaque to write depth and sort with the
water and the structures, and CesiumJS cannot sort a translucent pane's fog per fragment against them (the pre-agreed fallback; a judgement,
not a measured failure). A region's panes follow its neighbours as its structure edges do (the neighbourhood is in the bake's reuse key): they
change when the region is next drawn. Where the levels are about the same (the default-height water at the void), no pane is added, and until
[0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) draws the ocean that gap stays open (known limit).

**Parents.** A parent's heights come from its children's terrain triangles only; its water is one rectangle per run of child regions with
the same water height (each at that child's height), and its bed, water picture and property image are composed from the children's as the drape
is (area-averaged above 2 : 1). Texels of the water picture and property image outside the water rectangles take the nearest water texel's
values, as the leaves' do, so a dry quadrant never bleeds into a child's water edge. Parents get panes by the same
rule along every side of each region cell with water, the level across taken from the neighbour region's look file entry (20 m where no region
is published) and the floor from the parent's own surface; a parent is composed again when a region just outside it changes. A parent none of
whose children has water is written as before.

**Submerged structures.** The structure bake's ground is the terrain alone and nothing under the water plane is clipped (0060's clip is
removed): the page's translucent water shows piers and wrecks; the fallback's opaque water still hides them. `StructureBake.BakeVersion` 6, so
every region is baked and drawn again once (the tile layout changes too).

## Consequences

- A region tile with water holds two JPEGs (bed and baked water) and a PNG property image; on the development grid the
  largest leaf is 0.97 MB with its panes (was 0.67 MB). 2D tiles are unchanged byte for byte.
- The jitter hides a setting in one look only: it is independent per look, so where many looks share one water setting (the development
  grid's 35 looks all have the EEP defaults) the mean of their line fits returns it closely (scale 0.4015, offset 0.4992). The same holds for
  ADR 0064's values; recorded for the owner, not addressed here. **Addressed by [0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md)** (owner 2026-12-16): each value's jitter is keyed on
  that value alone under a private salt, so looks sharing a setting ship one number and the average gains nothing.
- Evidence (development grid, software WebGL): straight down with a near-orthographic camera the page's water matches the 2D tile's at
  region-mean CIEDE2000 0.27 to 0.68 (the baked fallback 0.20 to 0.47); per pixel the glitter differs because the page's waves come from the
  generated normal map. `?water=off` is within mean 0.5 of the previous tileset on water.
- The look file grows by one small object per look; schema 3. Old pages reading a schema 3 file refuse it (ADR 0064's strict reader); the page
  in this repository reads both.
- The classic (environments disabled) tileset has no view-dependent water: it has no look file, so no shader values (known limit).
- The view path assumes a flat bed and no refraction; a steep shelf seen at a slant is fogged by the depth under the surface point, not along the
  bent ray. The camera never goes under the water.
- CesiumJS confines a custom shader by disabling it on primitives without the metadata it reads, and says so once per page in the console
  ("not present for all primitives ... Disabling the custom shader for these primitives"): that is the confinement working, on terrain, dry
  tiles and structures, not a fault.
- The page's shader costs per water fragment (one look lookup, three normal-map reads, a short tone table search); not timed on a hardware GPU.
- Shipping the normal scale as two lean ratios is not in the owner's explicit list of values; it is derived, quantized and jittered like the others,
  and the owner accepted it (2026-12-16).
