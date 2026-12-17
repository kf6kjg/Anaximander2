# 0064. Aerial perspective, sky and display step on the 3D page from derived environment values

- Status: Accepted; partly superseded by 0073
- Date: 2026-12-15
- Recorded: 2026-12-15
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner approval 2026-12-15, decisions of 2026-12-14: `Environment/AerialLook.cs`, `AerialHaze.cs`
  (with `AerialSky`), `AerialLookFile.cs`, `DisplayStep.cs`; `EnvironmentLook.Display`, `PixelEnvironment.ApplyDisplay`, the drape's last
  step in `OBBRenderer.cs`, the texels' display step in `Tiles3D/Structures/StructureLighting.cs` (`StructureBake.LightingVersion` 2); the
  look file in `FileIO/RegionTilesetOutput.cs` and `Tiles3D/Tileset.cs` (root `extras`, owned name), the field carried by
  `RegionStructureBaker`/`Program`; the page pass `eng/map-demo/view3d-aerial.js` wired by `view3d-app.js`, the `/3d/environment-*.json` route of
  `eng/demo.py`, fog presets in `view3d-presets.js`. Container-free C# and Node tests including golden vectors made by the C# reference and
  checked against the JavaScript mirror, a read-only development-grid publish by the previous commit and by this one, 2D byte identity, page
  screenshots in headless Chrome with software WebGL (Evidence). Not run on a hardware GPU (frame cost there is the owner's to time), an operator
  grid, a grid with a gamma or HDR sky, or with parcel environments seen from inside a split region on the page; the shader is checked against
  the reference only through the seam numbers and screenshots, not pixel by pixel
- Extends: [0034](0034-environment-light-and-haze.md) and [0049](0049-the-default-environment-follows-eep.md) (E3 evaluated per pixel along
  a view path, the reach `min(max_y, 256)` now also the height of each region's fog box above its water), [0036](0036-parcel-environments-as-a-per-pixel-frame-field.md) (its field
  along every view path), [0058](0058-terrain-and-water-3d-tiles.md) (one more owned, content-addressed file in `3d/` and the display step in the
  bake), [0063](0063-textured-lit-structures-and-traced-shadows.md) (the texels)
- Supersedes: in part, [0059](0059-3d-demo-page-with-cesiumjs.md)'s flat background "(`#25484e`, the demo's ocean)" with "no sky": with a look
  file the page draws the grid-wide sky and its background is the sky's horizon colour (without one it stays as 0059 says); and in part,
  [0063](0063-textured-lit-structures-and-traced-shadows.md)'s "No haze, no display step and no water fog, as for the drape": the drape and the
  texels now take the display step; haze is now applied on the page, not baked; water fog stays out. Everything else in both stands.
- Superseded by: in part, [0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md): the jitter is keyed on each value's own quantized code under a private per-installation salt, not on the look's codes (the look file is schema 4). In part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): "the void has no fog box" (with the 3D ocean the void has the grid default's look from the ocean's height up, and a water plane). In part, [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md): the Cesium post-process stage and its `czm_` GLSL (the page pass is rewritten for three.js in a later stage; the arithmetic, look file and fog boxes stand)
- Extended by: [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): the look file's schema 3 carries each look's water values, and the page's water shares its tone tables, sky table and region window

## Context

The 3D page showed the baked tiles with no aerial perspective, a flat background and no display step, so it did not look like the 2D map
straight down (the seam measurement: land region-mean CIEDE2000 1.68 against the 2D tile) and fog regions did not look foggy at all.
The owner decided on 2026-12-14: everything grid-wide (sky,
background) uses the grid's default environment; derived values only, quantized and roughed up irreversibly but repeatably with a stated
Delta E bound; a content-addressed look file; the haze path capped at 256 m; the haze follows the per-4 m-cell environment field
along every view path, regions and parcels alike, with a 64 x 64 cell map per region and one table per distinct environment in the look
file (replacing the two-segment rule); the display step baked into the drape and the atlas and undone on the page before the haze; a
derived sky; clouds dropped. On 2026-12-15, after viewing the first version from far away, the owner replaced the 256 m cap by fog boxes with
ceilings and refined the per-cell haze as stacked boxes with no cap ("Being able to see other regions or sky through a fogged region doesn't make sense.
Looking horizontally through multiple hazes would stack up in some form of reality"; "a region with dense fog ... will appear like a cuboid
of white from a distance and shapes become visible as the camera gets close enough"), and accepted the open choices 2 to 5 as they
stand ("if I need to retune something we can address it then"). The owner's standing rule on artist data: environment settings, textures and assets ship only as derived,
lossy render values, never as raw fields or UUIDs. A spike established the
page mechanisms (a full-screen post-process stage reading depth, camera split into region index and local position).

## Decision

**Derived values.** `AerialLook.Derive(frame)` gives integer codes only, per frame: extinction (log scale, 0.54 % per step), the haze
colour before `(1 - atten)` at nine fixed glow knots, the vertical reach `min(max_y, 256)` to 10 m, the light direction to a degree, a
17-point tone table of the display step on grey, and the HDR sky scale. Each code is quantized many-to-one, then moved by -1, 0 or +1
steps by a SHA-256 stream keyed by a fixed label and the look's own pre-jitter codes, then clamped (amended by [0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md): each value's step is keyed on that value's own code and position under a private salt, so a setting shared by many looks ships as one number and the key cannot be recomputed from public data); the tone table is kept non-decreasing.
The same frame always gives the same codes. The sky table (17 elevations by 8 angles to the light, sRGB8) is the viewer's sky formula with
the dome at infinity, from the grid's default environment only, each value jittered by one level the same way.

**Look file.** `3d/environment-<hash16>.json`, compact JSON in one key order, every number an integer, schema 2 exactly:
`format`, `version` (2), `void` (index of the grid default's look, the surface look of the sky), `sky`, `looks` (deduplicated, default
first) and `regions` (sorted by y then x; `floor`, the region's lowest terrain, and `water`, its water height, each as `round(256 h)`; the
64 x 64 cell map run-length encoded as look index and run pairs). (Schema 1 of the first version had a `cap` and no `floor`.) Nothing
else ships: no frame field, raw value, texture, UUID, region name or id. The index names it in its root
`extras.anaximander.environment`; region leaves carry nothing new (the cell maps replace the per-leaf look index first described).
It is built at each commit from the published region leaves (staged now, else the entry the published file had, also after a restart),
written atomically before the index, and owned, retained and cleaned up exactly as 0058's content names are; a link, directory or special
file at its name fails the 3D commit (isolated from 2D). With environments disabled no file is written and the index has no reference.

**Display step in the bake.** The drape applies the display step last, per pixel with its cell's frame, when the overhead haze is
skipped (the 2D tile's own path, haze and display together, is untouched); structure texels apply it after the grade, emissive texels
included. On the legacy and classic paths it is `legacyGamma` per stored byte, the identity at gamma 1 by construction; on the HDR path it
is per pixel. `StructureBake.LightingVersion` goes to 2 so stored bakes are redone once.

**Page pass: fog boxes (owner, 2026-12-15).** One full-screen post-process stage. Every listed region, default-look regions included, is
a fog box with its own look, and in a parcel-split region every 4 m cell area is one: from the region's lowest terrain (`floor`) up to its
water height plus the look's reach (`min(max_y, 256)` as derived and jittered, so 256 or 246 m for most skies). The void has no box: until
[0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) its air is clear, so a pixel where nothing is drawn and whose ray crosses no box is exactly the grid-wide sky table (until the ocean
is drawn the void shows the sky). The ray from the eye is walked across the 256 m region columns by a 2D DDA, to the drawn depth or, for
the sky, to the 64th column (at most 64 columns either way). For a drawn pixel the first listed column whose water plane the ray crosses
inside that column, before the drawn surface, gives the surface; columns with no region have no water. The drawn colour (or
the sky, with the void's look) is undone through the surface's tone table to linear light, then the boxes are applied from the eye outward
by Beer-Lambert over the exact length of the ray inside each: each piece multiplies the transmittance by `exp(-ext d)` and adds its
in-scatter (the viewer's glow argument and axis mix with the sun angle, per piece) attenuated by every piece in front of it (refined).
A parcel-split column is clipped to the span of its looks' boxes and cut into at most 8 equal parts, each with the look of the cell its
middle crosses and clipped to that look's box, with at most 32 such parts per sightline, then the column's most common look. There is
**no cap**, neither proportional nor per look: the box ceiling replaces the 256 m cap, and washed-out long grazing views are accepted.
The viewer's eye-space reach clamp is not applied either, since the ceiling is the vertical limit it stood for (accepted by the owner,
2026-12-15). The result is displayed through the surface's tone table. So a dense-fog region seen from
outside is a white cuboid with a top, against the sky and against the ground, its shapes appear as the camera nears it and the length
inside shortens, and looking across several regions their haze stacks; inside a box haze grows with distance from the eye. The pass reads
a window of 64 x 64 regions around the pivot (rebuilt when the pivot leaves its middle half); up to 256 parcel-split regions in it get a
cell map, more fall back to their most common look with one console warning; outside the window there is no box. `?aerial=off` leaves the
pass out. The background is the sky's horizon colour. The box top (`boxTop`) and the walk's bounds (`MAX_COLUMNS`,
`SPLIT_PIECES`, `SPLIT_BUDGET`) are single functions and constants of the page (`view3d-aerial.js`, its pure `pathPieces` mirrored in
GLSL); the C# reference (`AerialHaze.Apply`) takes the per-look lengths as input, and the golden vectors check the page's arithmetic
against it. Bounded cost: two walks of at most 64 columns and at most 92 box pieces per pixel (64 columns, of which at most 4 parcel-split
columns spend the 32 split pieces). Both walks stop early once the ray can reach no box of the window (`beyond`): it is outside the
rectangle of the window's listed columns and not heading back, above the highest box top and not falling, or below the lowest floor and
not rising. That stops only walks that would find nothing more, so no result changes.

A fix of 2026-12-15 replaced the first version's 12 equal stretches sampled at their middles, its two-step water plane and its 256 m
cap: from kilometres away those mixed looks in blocks that jumped as the samples crossed regions, and stopped rays over the void on some
region's water plane.

**2D identity.** With the camera 256 m above ground at the water height, straight down, inside a uniform region whose box top
(water + reach) is at or above the eye, the page's haze is `Haze.Terms` at 256 m within one level. With the reach shipped as 256 the box
top is exactly at the eye. Where the jitter moved the reach to 246 the top is 10 m under the eye and the path in fog is 246 m: within two
levels on the test frames ("gamma" is at two, "sunset" within one); the owner accepted two levels there (2026-12-15). Where `max_y` is under 256 m the box
top is at water + `max_y`, so the page matches the 2D tile's `min(256, max_y)` path straight down. Ground above the water shortens the
path in the box by the difference (the land preset: ground 24 m, water 20 m).

**Choices accepted (owner, 2026-12-15).** Choice 1 (a proportional cap) is withdrawn by the fog boxes. Choices 2 to 5 stand as
accepted: (2) straight down with `max_y` under 256 m the page follows the viewer (under the boxes the ceiling now gives the 2D path, see
above); (3) region leaves carry no look index, the cell maps replace it; (4) on the HDR path undoing and redoing the display step is
approximate, recorded as a limit; (5) the jitter covers every code, the tone and sky tables included. After that fix the owner also
accepted (same day): the eye-space reach clamp dropped because the ceiling replaces it, so choice 2's "hazier than 2D" no longer applies;
the identity within two levels where the jitter lowered the reach (246); and default-look regions showing as faint lighter boxes against
the sky.

**Second scoped exception to baked lighting.** As the shadows of 0063 were, this is a scoped exception to "lighting baked into the picture":
the page evaluates, per pixel, aerial perspective and the sky from these derived values only: extinction, scatter at the glow knots, reach,
light direction, tone table, HDR scale, the sky table and each region's water height and cell map. Everything else stays baked.

## Consequences

- The page straight down matches the 2D tile: land region-mean Delta E 0.200 on `land-down-1040-1010` with the fog boxes (target 0.5, was
  1.68; 0.105 with the first version's cap, which counted the full 256 m where the box, ground 4 m above the water, holds 252 m). A
  dense-fog region is a white cuboid from afar, with shapes appearing as the camera nears it; sightlines through several regions stack
  their haze; a pixel over the void whose ray crosses no box is exactly the sky (development grid, 14 presets, no exception).
- 2D output is byte for byte what it was. 3D tiles of regions whose every cell is a gamma-1 legacy or classic sky are byte-identical; regions
  with a gamma or HDR sky are rebaked once and change. `tileset.json` gains the root `extras`.
- The look file is a pure function of the region leaves' fields and water heights and the grid default. The jitter bound is a test:
  the reference haze with the shipped codes against exact doubles, CIE76 at most 1.0 over the test frames (largest 0.72, dense fog).
- Every region's box, default looks included, shows from afar as a faint lighter block against the sky (accepted by the owner); clear
  air over the void is untouched.
- Long grazing views wash out: there is no cap, so a sightline along kilometres of boxes is hazed by all of them (accepted by the owner).
- Moving the camera changes the haze continuously; near a box face seen nearly edge-on the length inside it, and so the haze, changes fast.
- On the HDR path the tone table is a grey curve, so undoing and redoing the display of a saturated colour is approximate.
- The pass walks at most 64 columns twice and applies at most 92 box pieces per pixel, and stops a walk early once no box can be reached.
  In software WebGL at 1600 x 900 it adds about 200 to 240 ms near the ground and up to about 870 ms in a 5 km overview (rays over the void
  between spread-out regions still walk: the early exit saves little on the development grid). A hardware GPU is expected to be far
  cheaper; it is not measured.
- Clouds, sun and moon discs, stars and the reflected sky ([0068](0068-view-dependent-demo-water-over-a-baked-fallback.md)) are not drawn; the sky table is the one 0068 will reflect.

## Evidence

- Firestorm `f73fec741f` (read only): `atmosphericsFuncs.glsl`, `class1/deferred/skyF.glsl`, `hazeF.glsl`, `softenLightF.glsl`,
  `llenvironment.cpp` (`toLightNorm`, `getClampedLightNorm`), `llsettingsvo.cpp`.
- Tests: `Source/UnitTests/Environment/AerialLookTests.cs` (derived values, the page reference against `Haze.Terms`, the bound, repeatability,
  display identity, schema and artist-data test, golden vectors), `Source/UnitTests/Rendering/AerialOutputTests.cs` (output and ownership),
  `eng/map-demo/view3d-aerial.test.js` (JavaScript mirror against the golden vectors), `eng/test-demo.py` (route), `eng/test-demo-browser.mjs`.
