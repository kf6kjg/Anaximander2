# 0073. three.js and 3DTilesRendererJS replace CesiumJS on the 3D page

- Status: Accepted
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the page port:
  `eng/map-demo/view3d.html` (import map), `view3d-app.js` (module shell), `view3d-page.js`, `view3d-engine.js`, `view3d-tiles.js`, `view3d-input.js`,
  `view3d-multicontent.js` (plugin `ANAX_MULTIPLE_CONTENTS`), `view3d-logic.js` (`nearFar`, `viewDepth`), `view3d-presets-page.js`; `eng/vendor-three.py`
  with `third-party/ThreeJS/` and `third-party/3DTilesRendererJS/`; the Content-Security-Policy and static list of `eng/demo.py`; Cesium code removed from
  `view3d-aerial.js`, `view3d-water.js` and `view3d-presets.js`; `eng/vendor-cesium.py` and `third-party/CesiumJS/` deleted. Tests: `view3d-multicontent.test.js`,
  `view3d-logic.test.js`, `eng/test-demo.py` (policy, vendoring, conventions) and the `--only-3d` set of `eng/test-demo-browser.mjs`.
  The haze and sky amendments below: `view3d-haze.js`, `view3d-aerial-glsl.js`, the pass hook in
  `view3d-engine.js`, `view3d-page.js` (`aerial`, `setAerial`, the saved pose), `view3d-logic.js` (`restorePose`), `view3d-aerial-glsl.test.js`, and the haze,
  sky and pose checks of `eng/test-demo-browser.mjs --only-3d`.
  The directory amendment of 2026-12-17: `region-directory.js`, `layer-settings.js` (extracted from
  `app.js`), `view3d-bounds.js`, `view3d-labels.js`, the overlay step of `view3d-engine.js`, `view3d.html`, `view3d.css`, `view3d-page.js`, `view3d-logic.js`
  (`regionFlight`, `nearestRegions`, `regionTops`), `view3d-controls.js` (`projectToScreen`) and `eng/fidelity/capture-presets.mjs`
  The terrain-hides-tags amendment of 2026-12-17 below: `view3d-occlusion.js` and its test, `view3d-labels.js`, `view3d-tiles.js` (`terrainSight`, `terrainStamp`, the
  terrain mark), `view3d.css`, `view3d-page.js` (two lines in `drawFrame`) and the occlusion checks of `eng/test-demo-browser.mjs --only-3d`.
  The tile memory budget (the amendment of 2026-12-21 below): `view3d-budget.js` and its test, `view3d-tiles.js` (`createTileset({budget})`, `stats`,
  `counts`), `view3d-page.js` (`tileBudget`, the loaded state, `anax3d.stats`), `view3d-structure-caustics.js` (`prepareSunPage`) and the budget check of
  `eng/test-demo-browser.mjs --only-3d`.
- Extends: [0071](0071-best-effort-3d-tiles-compatibility.md) (the page is the reference client and `docs/map-demo.md` documents every convention it relies on)
- Supersedes: in part, [0059](0059-3d-demo-page-with-cesiumjs.md): CesiumJS as the engine, its fetched vendoring (`eng/vendor-cesium.py`, 10.1 MB) and the wide
  policy (`unsafe-eval`, `worker-src blob:`), and the extension point's Cesium names; its controls, hand-off, limits and progressive loading stand. In part,
  [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md) and [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md) and
  [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): the page code written against Cesium's post-process stage and custom materials (rewritten for
  three.js in the port's later stages); their arithmetic, look file, fog boxes and output stand
- Superseded by: in part, [0095](0095-the-3d-page-keeps-drawing-while-it-loads.md): tile pictures decoded by an image element from a blob URL, now the fallback, and
  no worker anywhere: the page starts one from a file of its own origin, under the same policy. In part, [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md): "no WebAssembly", now allowed to one worker file by that file's own policy; the pages' policy is unchanged
- Extended by: [0089](0089-a-published-static-snapshot-of-the-demo.md): the page's policy, as a meta tag, is what the published snapshot carries

## Context

The 3D page on CesiumJS 1.148 cost 10.1 MB to fetch (1.98 MB of JavaScript gzipped), a wide Content-Security-Policy (`unsafe-eval`, workers, `blob:`), and a
frame time of 500 to 735 ms with haze on software WebGL. A spike on 2026-12-16 (code and numbers in the ignored `artifacts/threejs-spike/`) drew the
development grid with three.js 0.187 and 3DTilesRendererJS 0.5.5 nearly as Cesium does, ran under a strict policy, let the water read the true opaque colour
and depth, and measured 341 to 577 ms with haze, 1.5 GB against 2 GB resident, and a settle time about a third as long. The earlier plan was a Cesium page
frozen beside the new one until a cut-over stage. The owner decided (2026-12-16) that the two are never kept side by side.

## Decision

**One page, replaced.** The page at `/3d` is now three.js with 3DTilesRendererJS. CesiumJS, its fetch script, its notices and the wide policy are removed in the
same change. The planned engine-neutral host interface and shared haze shader are dropped: controls and passes are written directly for three.js, and
the engine-free logic, presets and look-file code are reused.

**Pins.** three.js 0.187.0 (MIT) and 3DTilesRendererJS 0.5.5 (Apache-2.0), exact, with the npm integrity and a SHA-256 list per file in `third-party/`.
3DTilesRendererJS's package has no NOTICE file. Upgrades are for a needed fix only, one library at a time.

**Vendoring: fetched, not committed.** The npm packages ship unminified ES modules only. The files the page needs total 2.8 MB (two three.js builds, the glTF
loader and three helpers; two 3DTilesRendererJS entry files and four chunks), over the 2 MB the project commits, so the fallback agreed in advance applies:
`eng/vendor-three.py` fetches them (as `eng/vendor-cesium.py` did) into the git-ignored `eng/map-demo/vendor/three/` and `vendor/3d-tiles-renderer/`,
checking the pinned integrity and the recorded hashes and copying each licence beside them. The `demo:vendor` task stays, retargeted.

**Policy.** The 3D page (exactly `/3d` and `/view3d.html`) gets `script-src 'self'` plus the SHA-256 of its one inline `<script type="importmap">`
(computed from the served page) and `img-src 'self' data: blob:`; every other page keeps `script-src 'self'` and `img-src 'self' data:`. No `unsafe-eval`,
`worker-src` or `wasm-unsafe-eval`: glTF textures are decoded by an image element from a blob URL (a `GLTFExtensionsPlugin`-supplied `TextureLoader`), and
no Draco, Basis or KTX2 decoder is used (ADR 0067's JPEG stays).

**Multiple contents.** 3DTilesRendererJS draws one content per tile and the tileset's terrain-and-structures nodes carry `contents` (ADR 0060). The page's
own plugin `ANAX_MULTIPLE_CONTENTS` (`view3d-multicontent.js`, priority 100) fetches every URI and parses each buffer with the renderer's own `parseTile`.
It uses `registerPlugin`, `preprocessNode`, `preprocessURL`, `fetchData`, `parseTile` and the node's `contents`; `missingHooks` names a renderer missing one,
the page refuses to start with that name, and Node tests state the contract.

**Depth.** The renderer uses a **reversed floating-point depth buffer** (`EXT_clip_control` with a float depth texture, three's `reversedDepthBuffer`) when
the browser has it, and a 24-bit standard buffer otherwise (`?depth=standard` forces it). Both use a per-frame near and far from the camera's range: near
`clamp(0.002 x range, 0.3, 100)` m, far `max(150 km, 40 x range)`. Reversed depth was verified on SwiftShader (the test browser) and is the default there.
Screen passes use an `OrthographicCamera`, because a reversed-depth renderer calls `updateProjectionMatrix` on the camera it draws with.

**Picking.** The opaque pass renders into a 4x MSAA target with a depth texture; a one-pixel float readback of that depth (with `EXT_color_buffer_float`)
gives the point under the cursor, and a vertical raycast over the active tiles gives the camera's ground clearance.

**Loading.** `loadAncestors` stays on and `loadSiblings` off (`?load=lean`, `?load=full`): with ancestors off the coarse parent never draws while its leaves
load. `errorTarget` is 8. The 60 s index reload builds a second renderer and swaps it once its root is loaded and its queue has been quiet for 300 ms.

**Reduced until later stages (owner).** From this change until the work that rewrites them (ADR 0076), the page has no haze or sky (done: see the amendment below), draws water as the tiles'
baked picture and the panes opaque as baked, and shows the server's ocean ring and far tiles as the ocean. The page is never half-steerable.

## Amendment 2026-12-16: the haze and sky pass on the page

ADR 0064's derived values, look file, fog boxes and arithmetic are unchanged; this records only how the page does it on three.js.

- **Where it runs.** The page's last pass. The opaque pass (A: 4x MSAA colour and a depth texture) is drawn first and the pass draws the canvas from A's
  colour (`colorTexture`) and depth (`depthTexture`); with no look file, or `?aerial=off`, the target is shown as it is. Until ADR 0076 adds the water pass
  the colour it reads is A's, resolved. `view3d-engine.js` takes the pass's material (`render(pass)`) and nothing else about it.
- **The arithmetic.** `view3d-aerial-glsl.js` is `view3d-aerial.js` in GLSL ES 3.00 line for line (the display step undone through the tone table, the bounded
  2D DDA over the 256 m region columns for the view ray's exact length in each region's and parcel cell's fog box, the void's box and water plane at the
  ocean's height, Beer-Lambert stacked from the eye with no cap, the sky table where nothing was drawn, the display step again). The golden vectors of
  `view3d-aerial.test.js` are unchanged and still pin the JS reference. The browser check compares the pass with that reference on about 2,500 pixels
  (reversed and 24-bit depth, with and without the ocean's void box): the worst difference was under one level of 255 (below the pre-agreed
  float32 tolerance, so none was needed). The plumbing is `view3d-haze.js`: the look, sky, region-window and cell-atlas tables as data textures, the camera's
  position and the eye-to-grid rotation in doubles every frame (positions relative to the camera's region), the window of 64 x 64 regions rebuilt when the pivot
  leaves its middle half.
- **Depth.** The pass decodes depth with `viewDepth`'s two formulas (`u_reversed` selects them) and this frame's near and far (`u_nearFar`, from
  `nearFar(range)`), so reversed floating-point depth and `?depth=standard` give the same distances; "nothing drawn" is the clear value of each buffer (0
  reversed, 1 standard).
- **Departure from the Cesium page.** None in output. `u_waterTiles` is 0: region water is still the tiles' opaque baked picture, which writes depth, so no
  pixel has colour without depth (ADR 0076's translucent water changes that and sets it). The clear colour is the sky's horizon colour while the pass is on, as the
  Cesium page's background was, so an anti-aliased silhouette blends into the sky it is hazed against.
- **`anax3d`.** `aerial` reports `on` (the pass is drawing), `requested`, `mode`, `file`, `looks`, `regions`, `dropped` and `ocean`; `setAerial(true | false |
  'sky' | 'mask' | 'haze')` is as it was on the Cesium page (the diagnostic modes are the tests' read-outs); `?aerial=off` is read.
- The CSP is unchanged (no eval, no workers); the shader is compiled from a string the page builds from its own module.

## Amendment 2026-12-16: a reload keeps the camera

ADR 0059's "the first view looks straight down" still holds for a **fresh visit**: a new tab, a link pasted into the tab, a 2D viewer's link after the view moved
there, a preset. The owner asked that a **reload** (and a history step that loads the page again) comes back to the camera it left: pivot and its height,
range, heading and pitch, which the fragment (a position and a zoom) cannot carry.

- **Where.** `sessionStorage` (per tab, never shared, never sent), key `anaximander.demo.3d.pose`: a schema number, the fragment the page was entered with, the
  fragment its own links carry for the pose, and the pose. Written when the view settles and on `pagehide`; nothing is written before the camera has been placed,
  or by a preset page that did not restore one.
- **When it is restored** (`restorePose`, `view3d-logic.js`): not when a preset or `?camera=` is asked for; and only when the navigation type is a reload or a
  history step and the fragment the page was entered with is the one saved, or when the fragment equals what the 3D page's own links carry for the saved pose (3D, then
  a 2D viewer that did not move, then 3D). The navigation type is what tells a reload from a link pasted into the same tab. A page restored whole from the
  back-forward cache is already live.
- **Safety.** Malformed, old-schema and out-of-range entries are ignored; the pitch is kept between straight down and the tilt limit, the range inside the page's
  limits, and a restored camera is lifted off the ground like any other once the tiles are drawn.
- **Tests.** `view3d-logic.test.js` (match, mismatch, malformed, preset, navigation type) and a browser check: pan, turn and tilt, reload, the pose is back
  within a hundredth of a radian and half a metre; a new navigation, another fragment and a preset give the first view.

## Amendment 2026-12-17: the directory, region bounds and labels

The owner asked (2026-12-16) for the Leaflet viewer's features on the 3D page: a searchable directory of regions, region bounds drawn as mostly transparent
diagonal hatching on each box's sides only (no top), and region labels styled after a viewer's avatar name tags, reproduced as our own design (no viewer
code or art was read or copied). The page is still one renderer; nothing here changes the tileset, the server or 2D output.

- **Shared modules, extracted with no change to 2D.** `region-directory.js` (the `/api/map` catalog, the search index, the Enter rule "`X, Y`, else the exact name,
  else the first match", the metadata and sample polls) and `layer-settings.js` (the `anaximander.demo.layer.<name>` switches and their storage, `storage` and
  `pageshow` handling) come out of `app.js`; Leaflet and Classic use them, with the full 2D browser suite as the guard. `region-list.js`, `labels.js` and
  `destination.js` are reused as they were.
- **The sidebar.** The page has Leaflet's sidebar (list, count, search, Refresh, the two switches). The Region X, Y box is gone: the search takes `X, Y`.
  Choosing a region flies to it in half a second as Leaflet's `fit(bounds, {maxZoom: 1})` frames it (`regionFlight`, `view3d-logic.js`: the same padding, at
  most two pixels a metre), keeping the heading and pitch, and sets the destination (`<x>,<y>,128,128,128`) that the links to the other viewers carry. The
  camera pose still comes back on a reload; the destination, which the pose does not hold, does not.
- **Bounds** (`view3d-bounds.js`). The four vertical faces of each box of the 64 regions nearest the pivot, a shared face once, from the lower of the
  skirt floor and the region's `floor` to the top of the region leaf's bounding box (at least 30 m above its water), hatched at 45 degrees, 4 m apart and
  0.5 m wide, light at alpha 0.2 with a flat 0.06 once a stripe is under 3 px, amber for the destination. **Compositing:** they are drawn as the engine's
  fourth step, after the haze and the water pass, onto the canvas. The shader samples the nearer of the opaque depth and the water's and discards what lies
  behind it; the faces write no depth. So terrain, structures and water hide them, and they are not hazed, water-fogged or refracted (a face standing in a pond
  is cut at the water's surface, not bent by it), which keeps them legible at any distance. This is a departure from drawing them in the opaque pass: there,
  the water pass (which reads the opaque colour but not the faces, which write no depth) would paint over the part of a face that stands in front of the
  water.
- **Labels** (`view3d-labels.js`). One DOM tag per region, 12 m above the region's highest point at its centre, projected each frame at a constant size:
  rounded translucent dark box, light text (the name with "(offline)", then `x, y` and `(users - rating)`), a short pointer. Placement is pure arithmetic
  (`layoutLabels`): nearest first; hidden when it would overlap one placed, is behind the camera, off the canvas or beyond 3 km (reasons are reported); opaque
  to 1.5 km and faded to nothing at 3 km; at most 64. The tags are screen-space, above the canvas and below the controls, so the passes cannot affect them, and
  terrain does not hide them (as name tags show through; **changed by the amendment of 2026-12-17 below: terrain now hides a tag, structures and water still do not**).
  They follow the 15 s metadata poll. They are `aria-hidden`; the directory has the same text.
- **Switches and the URL.** The two switches are Leaflet's keys, so a change in either viewer shows in the other (and in other tabs by the `storage` event).
  `/3d?bounds=off` and `?labels=off` pin an overlay off, `?regions=SECONDS` sets the poll interval, and `anax3d` gains `bounds`/`setBounds`, `labels`/`setLabels`
  and `directory`. The fidelity capture pins both off, since the overlays are not part of the render it measures.
- **Cost.** One draw of at most 256 triangles and at most 64 DOM tags written only when they move; frames with the bounds and labels on and off are within noise of each other (software WebGL).
- **Tests.** `region-directory.test.js`, `layer-settings.test.js`, `view3d-bounds.test.js`, `view3d-labels.test.js` and additions to `view3d-logic.test.js`
  and `view3d-controls.test.js` (Node), the conventions check of `eng/test-demo.py`, and the directory section of `eng/test-demo-browser.mjs` (the full suite for 2D
  and `--only-3d`).

## Amendment 2026-12-17: terrain hides a region's tag

The owner asked (2026-12-17): "Distant labels are not being masked by foreground terrain." The directory amendment above let tags show through terrain (as a
viewer's name tags do); the owner has now decided otherwise for terrain, and only terrain. This amendment replaces that one statement. Everything else about
the labels stands.

- **Rule.** A tag is hidden, with `data-hidden="occluded"` and the reason `occluded` in `anax3d.labels.hidden`, while terrain stands between the camera and
  its anchor (12 m above the region's top at its centre). **Structures and water are not occluders**: a tag behind a building, or behind a raised water
  box whose own terrain is lower, shows. An occluded tag is not placed, so it blocks no other tag in the overlap layout (the reason comes after `behind`,
  `far` and `off-screen`, and before `overlap` and `limit`).
- **Method: a CPU line of sight over height grids, not the depth buffer.** The depth buffer holds structures and water as well as terrain, and a GPU read
  would hide a tag behind any building (the owner asked for terrain), would need a read-back (a pipeline stall, or a frame of latency made worse by the
  water pass's own depth). Instead each terrain mesh (the first mesh of a tile's first content, now
  marked `userData.anaxTerrain` by `prepareModel`; never a structure, water, pane, ocean or wall) is rasterised once, the first time a tag needs it, into a
  coarse height grid in grid metres (4 m cells, at most 128 a side, the highest terrain in each cell; `view3d-occlusion.js`), cached with the mesh. A tag's
  sight line is marched across the grids it touches, a sample every distance / 300 m within 2 to 6 m, ignoring the first 12 m from the eye, and its lowest
  clearance above the ground decides: below 0 the terrain hides it. That is a few hundred table lookups per tag, where a ray cast through the meshes would test
  tens of thousands of triangles (a terrain tile holds up to 60,000). A line with no terrain under it (tiles not yet loaded) hides nothing.
- **When.** Only tags that could otherwise show (in front of the camera, within 3 km, on the canvas) are tested. Each verdict is cached with a stamp of the
  view and the drawn terrain and re-tested at most every 100 ms while either changes; a tag new to the screen is tested at once, a still camera costs
  nothing, and with the labels off no sight line, grid or stamp is made. A verdict waiting out its interval makes the page draw once more.
- **No flicker.** A dead band of 3 m of clearance: a tag with no earlier verdict hides when terrain stands above its sight line; a hidden tag shows again only
  once the line clears the ground by 3 m, a shown tag hides only once the ground stands 3 m above it. And every tag fades in and out over 150 ms (a CSS
  transition on its opacity, the hide keeping it visible while it fades), so a tag that crosses a ridge's edge eases rather than blinks. The fade also
  smooths the distance fade by the same 150 ms.
- **Accuracy.** Grid cells are 4 m on a region tile and up to 8 m on a coarse parent; with the dead band, a tag may show or hide a few metres of clearance
  early or late. Terrain that is not drawn (a tile not yet loaded, or beyond the loaded view) does not occlude.
- **Tests.** `view3d-occlusion.test.js` (grids, line of sight, dead band, throttle), additions to `view3d-labels.test.js` (the layout ignoring an occluded tag,
  verdicts, nothing asked with the labels off) and the occlusion checks of `eng/test-demo-browser.mjs --only-3d` (a tag behind a ridge fixture is `occluded`, the same tag
  from above is shown, a structure in the way does not hide it). Cost: 7 ms once to build the grids, then 0.53 ms for a pass over 64 tags.

## Amendment 2026-12-21: a view's tiles are held to a budget

Many views of the showcase drew no region at all: sea, with the sky showing where the regions belong, and the page said everything was loaded. The page had
never set the renderer's cache, so 3DTilesRendererJS's default held: about 0.4 GiB (429 MB). Such a view needs from half a GiB to over 1 GiB. Once the cache is full of tiles in use the
library refuses the rest (`stats.refused`), and a tile gives way to its children only when all of them are in. The child of the root that holds the grid's
far corner is out of view, so the library asked for it last and refused it; the root, which has no picture, could then never give way, and it was the tile drawn.

- **The page asks only for what fits.** Each frame it works out the tiles the view wants, as the library's own pass will, and what they weigh: exactly for
  a tile loaded before (its name carries its content's hash, so the weight outlives a rebuilt index), from the others for one not yet seen. While that is over
  the budget it goes down a ladder: the error target from 8 px by steps of the square root of 2 to 512 px, then a depth limit from 10 levels to 2, which is the
  root's children alone. The error target is one number for the view, so detail goes evenly with distance, as it does at 8 px.
- **The cover is never refused.** The root's children cover the grid. The queues load tiles by the error of the tile they replace, so these come first, a
  tile's children come together, and a sibling out of view no longer holds the others up. Until they are in, and on the last rung, the cache has no limit.
- **No flicker and no thrash.** It coarsens at once, but only when the wanted tiles are certain not to fit (an unseen one counts as the lightest seen). It
  refines when the camera has been still for half a second and all it wants is in, or while it moves if the finer view takes at most 70 % of the budget. A
  finer rung that proves too heavy has taught the page the weights that say so and is not tried again.
- **The budget.** Phones and tablets, known by a finger as the main input, get 0.4 GiB: the library's own limit, so no view that fitted looks different, and
  their browsers end a page that takes too much. A desktop that reports its memory gets 3/16 of it, between 0.4 and 1.5 GiB; one that does not (Firefox,
  Safari) gets 1.25 GiB, which holds the showcase's tilted views whole. `?tileBudget=MIB` pins it. The library's own limit is set an eighth above, for tiles arriving while
  others leave, and unused tiles are kept up to three quarters of it.
- **Honest state.** The page calls a view loaded only when nothing is refused and no finer detail is still to be tried, never before the first tileset, and says when the
  detail is reduced: `anax3d.stats` (`detail`, `errorTarget`, `maxDepth`, `tileBytes`, `tileBudget`, `tileBudgetSource`, `refused`), `data-tiles-detail` and the status line.
- **Two tilesets, two caches.** While a changed index loads, each has the budget. With the library's one cache for all, the tiles on screen left the new
  ones no room and the page changed over to a tileset with holes. The page may hold twice the budget for that time; a published snapshot never rebuilds.
- **The empty root always opens.** Its error is taken as infinite. From about 200 km up (the first view of a grid with far-flung regions) it fell under 8 px and
  nothing was drawn, whatever the cache held.
- **One saving.** A structure's sun page (ADR 0087) is a grey picture of which the shader reads red. It is uploaded with one channel instead of four, a quarter of
  the memory, with the picture unchanged to the pixel.

Correction: **Loading** above says siblings are not loaded. Version 0.5.5 loads a needed tile's siblings, in or out of view, whenever `loadAncestors` is on;
`loadSiblings`, and so `?load=full`, changes nothing.

Not done: smaller pictures or fewer levels in the tiles, which would save most (Evidence), since the tiles do not change here; dropping ancestors once
their children are in, since the library asks for them again; and limiting siblings outside the view, since a turn of the camera would then coarsen
whole tiles until they came.

## Consequences

- No CesiumJS code or notice remains in the repository's tracked files. The owner removes the git-ignored `eng/map-demo/vendor/cesium/` from the main checkout.
- The page needs a first fetch of two npm packages, as before with one.
- The Content-Security-Policy no longer allows `unsafe-eval` or workers anywhere.
- The Cesium-specific browser checks of the haze, sky and fog regions were ported with the haze pass; those of the water shader are pending until the water pass (ADR 0076).
- The loader is pre-1.0 and its internals move; the plugin's contract test and exact pins are the guard.
- 2D output, the C# renderer and tile output are unchanged by this record.

## Evidence

- `view3d-multicontent.test.js` 7 tests, `view3d-logic.test.js`, `view3d-presets.test.js`, `view3d-aerial.test.js` and `view3d-water.test.js` (Node), and
  `eng/test-demo.py`, `eng/test-demo-browser.mjs --only-3d`.
- Budget (2026-12-21; the showcase's render of that day, software WebGL, 1600 x 900 but for the phone's 390 x 844). MiB as the renderer counts them:

  | View | Before: tiles held, refused, MiB | After: tiles held, refused, MiB, detail |
  | --- | --- | --- |
  | The reported view, region 1000,986 | 21, 34, 450; nothing drawn | 55, 0, 942; full |
  | Region 1000,1000 | 18, 58, 423; nothing drawn | 76, 0, 1,049; full |
  | Over the whole showcase | 24, 10, 449; nothing drawn | 34, 0, 544; full |
  | The reported view on a phone | 22, 29, 459; nothing drawn | 23, 0, 355; error target 45 px |
  | The first view of the page (290 km up) | 0, 0, 0; nothing drawn | 2, 0, 16; full |
  | The reported view, `?tileBudget=200` and `=20` | not applicable | 11, 0, 172 and 2, 0, 16; reduced, no holes |

  Before, with no limit at all, the reported view held 55 tiles of 1,063 MiB, of which 412 were drawn, 609 were ancestors and 43 siblings out of view
  (`?load=lean`: the 412 alone). By content: structure pictures 342, terrain drapes 293 (every tile's is 1024 x 1024, 5.3 with mip levels), water property
  textures 216 (4 each), sun pages 182 (now 61), geometry 30. These are the sizes on the GPU of textures that have been drawn; one never drawn is not uploaded.
  The reported view with the library's limit lifted, and two close views with `?caustics=layers`, are the same to the pixel before and after.
- `view3d-budget.test.js` runs the budget against the library's own traversal, cache and queues, with the defect itself reproduced in the library alone.
- Gate against the CesiumJS page (2026-12-17; software WebGL, 1600 x 900, haze on; the views land-down, pit, pond, coast and horizon): frames of 455, 414,
  628, 580 and 596 ms against 500, 583, 723, 726 and 735; settled in 4.9 to 7.0 s against 6.7 to 11.8; resident memory 1.53 to 1.69 GB against 1.96 to 2.45.
  On an RTX 4070 Ti the same views draw in 4.1 to 6.8 ms without mirrors and 5.8 to 8.4 ms with the `full` mirror tier.
