# 0059. A 3D demo page with CesiumJS beside the 2D viewers

- Status: Accepted; partly superseded by 0073
- Date: 2026-12-07
- Recorded: 2026-12-07
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `eng/map-demo/view3d.html`, `view3d-app.js`, `view3d-logic.js`, `view3d.css`, the `/3d` page and `/3d/` routes of
  `eng/demo.py`, CesiumJS fetched into the git-ignored `eng/map-demo/vendor/cesium/` by `eng/vendor-cesium.py` (pin and hashes tracked, notices in
  `third-party/CesiumJS/`), and the 3D location link in `destination.js`. Python and Node unit tests and a real-browser check in headless Chrome
  with software WebGL (Evidence); the orbit check on the development grid's real tileset was done by hand in headless Chrome and is
  recorded below; not tried on an operator grid, a large grid or a hardware GPU
- Extends: [0052](0052-linked-2d-map-demos.md) and [0041](0041-independent-leaflet-demo.md) (a third viewer in the same read-only demo),
  [0058](0058-terrain-and-water-3d-tiles.md) (the consumer of its viewer contract)
- Supersedes: None
- Superseded by: [0064](0064-aerial-perspective-sky-and-display-step-in-3d.md), in part: the flat background "(`#25484e`, the demo's ocean)" and
  "no sky" while a look file is published (the page then draws the grid-wide sky, its background the sky's horizon colour, and hazes the
  view); without one the page stays as written here. Everything else stands. In part, [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md): the engine (CesiumJS), its fetched vendoring and its wide Content-Security-Policy, and the extension point's Cesium names; its controls, hand-off, limits and progressive loading stand
- Extended by: [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): a custom shader on the water primitives only, `?water=off`, `anax3d.water` and `setWater`

## Context

ADR 0058 writes a 3D Tiles tileset under `MapTilePath/3d/`, and its record promises a viewer contract: reload `tileset.json`
at least once per retention period, serve `tileset.json` with revalidation or a short max-age and the content-addressed `.glb` files as
immutable. Nothing yet displays the tileset except a throwaway smoke page. The task is a 3D demo page on the existing demo server
(ADR 0041, 0052): an off-the-shelf viewer for 3D Tiles (CesiumJS), `3d/` served read-only with no path escape, reciprocal location links with the 2D
viewers, and only a minimal hook for the two later pieces, the page that pushes current-viewer limits and the 3D live layer. The owner's
direction on moving objects (2026-12-06, not a decision yet) is that whatever builds the region's 3D
representation is applied to a live object to give a same-resolution model that live updates move, with no separate object renderer. That
shapes the hook and is not built here. The owner's standing decisions apply to what the page shows: one renderer, lighting baked into the
picture (the tiles are unlit), and the default environment as it is (the page's background is the demo's flat ocean colour, with no sky, sun,
globe or imagery).

## Decision

**CesiumJS 1.148.1 (Apache-2.0) is used unmodified, and fetched rather than committed** (owner decision, 2026-12-07, after the first
version committed it). The built files the page needs are 98 files and 10.1 MB (the minified `Cesium.js` alone is 5.9 MB), against Leaflet's
0.4 MB, which the owner did not want in the repository. `eng/vendor-cesium.py` is the only way to populate `eng/map-demo/vendor/cesium/`, which
is in `.gitignore`. What is tracked: the script, with the pinned version and the npm sha512 integrity value; `third-party/CesiumJS/vendored-files.json`,
the SHA-256 of every kept file; and the notices in `third-party/CesiumJS/` (`LICENSE.md` and `ThirdParty.json`, byte for byte from the package, and
`NOTICE.md` saying where it is used and what was left out). CesiumJS's `LICENSE.md` carries the Apache License 2.0 and the notices of the
third-party code built into the library; a copy sits beside the fetched files. The script is idempotent: if the folder holds exactly the recorded
files with the recorded hashes and licence it does nothing and does not use the network. Otherwise it runs `npm pack cesium@1.148.1` in a temporary
folder (falling back to the registry URL, or `--tarball PATH` for an offline copy), checks the tarball against the pinned integrity value and the
extracted files against the tracked hashes, and only then replaces the folder through a staging directory. With no network and no folder it exits
with one message saying what to run. `mise run demo`, `test:demo` and `test:demo:browser` run it first (`mise run demo:vendor`); starting
`python3 eng/demo.py` directly does not, and then the 2D pages work and the 3D page shows "run python3 eng/vendor-cesium.py". Kept: the minified
single-file `Cesium.js`, `Widgets/widgets.css`, every worker, the three wasm decoders later payloads may need (Draco, Basis/KTX2 and splats), and the
three assets the widget requests at start-up (its credit logo, `approximateTerrainHeights.json` and the `IAU2006_XYS` Earth orientation tables,
1.8 MB, which it requests for sun and moon positions this page does not draw but cannot turn off). Dropped: the ES module builds, the unminified
build, TypeScript types, sources, documentation and tooling, the other assets (globe, sky and lens-flare textures, other credit logos), the widget
images and other stylesheets, the zip worker and wasm and the Google Earth parser. Nothing is built or bundled: there is no Node toolchain in the
demo, and CesiumJS has no smaller build without one.

**Not in the release.** The demo is development tooling outside the solution (ADR 0041), and `eng/` is not in the release archive; the archive
carries the application's `third-party-notices`, which today are PrimMesher's, because PrimMesher is compiled into the application. CesiumJS is
not compiled into anything shipped and not committed, so no packaging item was added; its licence is tracked in `third-party/` and copied beside the
fetched files. If the demo is ever shipped, its licence files must go with it.

**The page** is `/3d` (the file `view3d.html`), served from the same fixed asset list as the other pages; the engine files served are exactly those in
the tracked list plus the licence, and nothing else under `vendor/cesium/` is served; when the folder has not been fetched they are plain 404s, and the
2D pages are unaffected. A third **3D** link joins
the viewer links of the 2D pages. It has a CesiumJS `CesiumWidget` with no globe, imagery, sky or Cesium ion, a flat background (`#25484e`, the demo's
ocean) and request-driven rendering. CesiumJS's own camera input is switched off: the page owns an orbit camera because the tileset has no globe
under it. (Controls, below, replaced the original drag-to-orbit scheme on 2026-12-14 with Google Maps': drag pans, right-drag or Ctrl-drag turns and tilts,
the wheel and a pinch zoom toward the cursor, keys, touch and compass and tilt buttons; `Home` returns to the first view.) Pitch stays above the ground. A region box
(X, Y) moves the pivot to a region's centre. A first visit with no location shows what the 2D viewers show first (see Controls, Hand-off with the 2D viewers: the region tiles named in the index, not the root's box, whose ancestors
cover whole mostly empty quadtree squares).

**Frame.** The tileset's grid-metre frame (ADR 0058) is placed by this page alone: the ENU frame at one point of the ellipsoid, shifted by the first
index's centre (rounded to a region) so numbers stay small, as the throwaway smoke page did. The camera looks at the pivot in the grid's own axes
(x east, y north, z up), so heading is clockwise from north and a view over the grid stays level. Nothing here is geographic or a contract, and
the application's coordinate and UUID contracts are untouched.

**Location links.** The 2D viewers' fragment `#x=…&y=…&zoom=…&destination=…` (grid metres, Leaflet zoom, ADR 0052) is the location. The 3D page reads
it on arrival and writes the same fragment into its links to Leaflet and Classic as the view changes. Zoom z means 2^z CSS pixels per metre at the
pivot, so the pivot's distance is derived from the viewport height and the vertical field of view, and back. The pivot's height starts at a nominal 25 m
because a 2D position has none, and moves to the tileset's ground there once its tiles are drawn (Controls); a destination, if any, passes through unchanged.
Heading and pitch are not part of the location: a 2D viewer's location always opens straight down with north up (amended 2026-12-14; it opened at a 45 degree
tilt), so a trip 2D, 3D, 2D with no movement returns the same position and zoom.

**Serving `3d/`.** `/3d/<name>` opens `<MapTilePath>/3d/<name>` read-only through the same descriptor-relative, no-symlink opener as the tiles, and only for
`tileset.json` and names that match ADR 0058's content pattern (`<zoom>-<x>-<y>-<16 hex>.glb`). Everything else under `3d/` is 404: other files,
hidden names, temporary files, directories, links, FIFOs, a `3d` that is a link or not a directory, any traversal, any other method (501). The sample has
no output. Headers follow ADR 0058's viewer contract: `tileset.json` is `application/json` with `Cache-Control: no-cache` (always revalidated, with
`ETag` and `Last-Modified`, so an unchanged index is a 304) and a tile is `model/gltf-binary` with `Cache-Control: public, max-age=31536000, immutable`,
because its name changes whenever its content does. Both keep `X-Content-Type-Options: nosniff`.

**Reload.** The page fetches `tileset.json` (`cache: 'no-cache'`) every 60 seconds (`?reload=SECONDS` from 1 to 600 for tests and unusual hosts, always
far under the smallest `[Tiles3D] RetainHours` of 1 hour) and when a hidden tab becomes visible after that long. If the text differs, it builds a
new `Cesium3DTileset` from the new index, adds it, waits until it has the tiles the current view needs (or 30 s), then removes and destroys the old
one (a rebuild only: the first load does not wait, see First load). A long-lived page therefore never asks for a file retention has removed, and an unchanged index costs one conditional request. A missing tileset
shows a notice and is retried; a failed load keeps the old tileset on screen.

**Policy.** The 3D page and the engine's files get a wider Content-Security-Policy than the 2D pages: `script-src 'self' 'unsafe-eval'`, `img-src 'self'
data: blob:` and `worker-src 'self' blob:`. CesiumJS's bundled Knockout runs `(0, eval)("this")` when the script loads and fails without it (its
WebAssembly decoders need the same), embedded tile textures and workers use blobs. Inline scripts stay refused, only same-origin scripts load,
`connect-src` is unchanged, and no 2D page or other file's policy changes (tested). The wider policy is the cost of an unmodified vendored build;
patching the vendored file to avoid it was rejected because the point of vendoring is an auditable, unmodified copy.

**Extension point, empty.** The page exposes `window.anax3d`, a frozen object (the `Cesium` namespace, the widget and scene, `gridToWorld(x, y, z)`,
`getView()`/`setView()`, the current `tileset` and counters), an empty hidden `#extension-panel`, and fires `anax3d:ready` on `window` once the first
tileset is on the scene and the first view is placed (see First load: its tiles may still be loading). The limits-pushing page and the 3D live layer build on this and on nothing else in the page. This stage adds no objects, sprites,
avatars, baking, subscriber or relay connection. Following the owner's direction, a live object will be a model made by the same pipeline as the region
tiles and moved in this scene by `gridToWorld`, not a second renderer; how it stays lit when rotated, how it is cached and shed, and what the wire
protocol must carry are left open and decided later.

**First load** (amended 2026-12-14, after the owner reported that the page "takes forever to show the map"; a refinement of the page, no change to
ADR 0058's tileset or ADR 0060's contents). Measured on the development grid's 14-region tileset (95 `.glb` files, structures up to 1.5 MB), in
headless Chrome with software WebGL, a cold profile and a loopback server: **the first terrain appeared after 32 s, of which 30 s was the page's own
wait.** The first version created the tileset, then waited for its `initialTilesLoaded` event (30 s at most) *before* placing the camera. Until the
camera is placed a tileset sees nothing of the grid and asks for no tile, so the event never came and the timeout ran out every time; the view was
placed, and the first `.glb` requested, only after it. The fixes:
- The first view is placed from `tileset.json` alone, before the tileset object is built, and the first build does not wait for anything. The
  30 s wait stays for a rebuild (the old tileset is on screen while it waits; there is a view then). The page already fetches the index, so it
  starts that fetch before it creates the WebGL widget, which takes hundreds of milliseconds on its own.
- Coarse tiles draw first without any setting changed. CesiumJS's defaults (`skipLevelOfDetail` false, `preferLeaves` false, `maximumScreenSpaceError`
  8) already request the shallow tiles before the deep ones (the tree's `geometricError` is 0 for a region and 8 x 2^(z-1) m above it, so the framing
  view of the whole grid needs only zoom 4 to 8 tiles, 27 files and 0.6 MB), and the REPLACE refinement keeps a parent on screen until all of
  its children are ready. The renderer's tileset needs no change, so neither does ADR 0058 or 0060. One limit remains and is left: a node's terrain and
  structure are two contents of one tile (ADR 0060), and CesiumJS shows a tile only when both have arrived, so a leaf's terrain waits for its structure
  (up to 1.5 MB); splitting them into separate nodes would change 0060's decision, and was not tried.
- A **load indicator** is a `role="progressbar"` at the bottom of the map. Before any count exists it names what the page is waiting for (the engine,
  the index, the tiles); then it shows the tileset's `loadProgress` counts (requested, decoding) with the tiles finished since it last went idle, and
  hides 400 ms after the last tile arrived, the delay absorbing a view change that asks for more a moment later. The text is also its `aria-valuetext`;
  a separate visually hidden `role="status"` says only "Loading 3D tiles" and "3D tiles loaded", not every count. `data-tiles-pending`,
  `-processing`, `-busy`, `data-initial-tiles-loaded` and `data-all-tiles-loaded` on `<body>` expose the same state. `anax3d:ready` and
  `data-ready` now mean the view is placed and the first tileset is on the scene, not that tiles are drawn.
- `Cesium.js` is loaded `defer` (still before the page's module, in order), so the page's layout and the indicator paint while the 6 MB script
  loads instead of after it. Nothing is inlined, so the policy above is unchanged.
- **Compression.** `eng/demo.py` gzips pages, scripts, `tileset.json` and `.glb` for a client that accepts it, with `Vary: Accept-Encoding` and a
  validator per representation (the `.glb` keeps its immutable policy, the index its `no-cache`). The compressed body is kept in memory, bounded to
  128 MB, least recently used out, keyed by the file's device, inode, modification time and size, which is its version because files are replaced, never
  edited. Images are left alone. `tileset.json` is 85 KB and 4.4 KB gzipped, `Cesium.js` 6.1 MB and 1.8 MB, the `.glb` set 14.1 MB and 7.9 MB. On
  loopback this saves little time; it matters when the map folder is reached across a slow link. `.glb` caching was already immutable and is unchanged.

Result, same tileset and method, medians of three interleaved runs on a machine that other work had loaded to a load average of about 85 on 32 cores
(software WebGL was therefore slow, and the "after" runs ranged from 5.5 to 6.9 s; two quiet runs are given below): the framing view's first terrain at **34.7 s before
and 6.3 s after**, all the tiles it needs at 34.7 s and 6.4 s; a close view of four structure-rich regions 34.9 s and 5.7 s for first terrain, 36.0 s
and 6.7 s for all tiles; bytes fetched before first terrain 7.3 MB and 2.3 MB (close view 16.4 MB and 6.7 MB). Two runs on a quiet machine, before
this compression: 32.3 s and 2.4 s cold, 31.4 s and 1.7 s with the engine cached. With a 2 MB/s link the framing view is 39.0 s and 5.9 s.

**Controls** (amended 2026-12-14, after the owner said the camera "just feels wrong" and asked for "the same control scheme as Google Maps"; this replaces
the orbit-on-left-drag scheme described under The page, which is kept above only as history). Google's help pages document few of these gestures (see
the differences below), so the scheme is the owner's, checked against what Google publishes. The camera is still the page's own orbit state (pivot,
heading, pitch, distance, no roll) driven by `camera.lookAtTransform`; the gesture arithmetic is pure and lives in `view3d-controls.js` with Node tests,
and `view3d-app.js` only reads pointer, wheel, key and touch events, the depth buffer and `scene.sampleHeight`.

| Input | Does |
|---|---|
| Left-drag (mouse, pen, one finger) | Pans by grabbing the ground: the point under the cursor at the start stays under the cursor |
| Right-drag, middle-drag, Ctrl- or Cmd-left-drag | Horizontal moves turn the heading (a drag to the right raises it, swinging the view right; reversed 2026-12-15, the owner found it backwards), vertical moves tilt (up toward the horizon), about the point at the middle of the screen. Pressing or releasing Ctrl or Cmd during a left-drag switches between this and panning at the next move (amended 2026-12-15: the owner found a mid-drag Ctrl ignored) |
| Wheel, and trackpad two-finger scroll | Zooms toward the cursor (the ground under it stays under it) |
| Trackpad pinch (Chrome sends ctrl+wheel) | The same, with a larger step per unit of delta |
| Double-click, double-tap | Zooms in one level toward the point, 250 ms, the point stays under the cursor |
| Two fingers | Pinch zooms about the fingers' midpoint, which also holds the ground under it (so two fingers pan); a twist turns; both fingers up or down tilt. An 8 degree twist and a 12 px vertical move must happen before turning or tilting starts, so a pinch does not wobble |
| Keys (map focused, `role="application"`, one tab stop) | Held arrows move smoothly, easing in and out over 0.35 s (amended 2026-12-15 to match Google Maps, per the owner): Left and Right turn the camera, Shift or not (Left anticlockwise seen from above, 60 degrees a second); Up and Down slide forward and back over the ground along the heading (0.8 view distances a second); Shift+Up pitches the camera down and Shift+Down up (45 degrees a second); Ctrl, Alt or Cmd with an arrow does nothing; `+` and `-` zoom half a level; `Home` returns to the first view |
| Buttons | Compass (turns to north, its needle shows the heading), tilt (toggles exactly straight down and the default tilt, `aria-pressed`), zoom in and out (one level) |

**Hand-off with the 2D viewers** (amended 2026-12-14, the owner: "Start Cesium facing straight down, akin to the 2D. Should make transitions between the modes look
very similar"). The location fragment carries x, y and a Leaflet zoom z (2^z CSS pixels per metre, ADR 0052); that already fixed the distance, and what changed is
the pose and the ground:
- **Opening 3D from a 2D view** (and the first view with no location) is straight down (pitch exactly -90 degrees, as `setView` holds it) with north up, centred
  on the 2D centre. The eye height over the pivot is `rangeForZoom`: the ground at the pivot has the 2D scale, 2^z CSS pixels per metre, computed from the 3D canvas's
  CSS height and the camera's vertical field of view, which are the quantities that fix a metre's size on the screen. The 2D map has no height, so the pivot starts at
  25 m and, once the tileset's tiles under the centre are drawn (`initialTilesLoaded` and `allTilesLoaded`), moves to the sampled ground height while the eye keeps
  its distance, so the ground (not a nominal plane) has the 2D scale. That adjustment happens only while the view is still the one the page placed: any gesture, `setView`
  or preset ends it, and a preset (`?preset=`, `?camera=`) is applied at `anax3d:ready` and so always wins.
- **The first view with no location** is the 2D viewers' first view: the bounding box of the grid's regions (the region tiles named in the index; the root's box if there
  are none), fitted with the padding Leaflet's `fitBounds` and the Classic viewer's `fittedView` use and at most zoom 0 (`defaultFit`, tested against `fittedView`).
- **Back to 2D** writes the pivot's x and y and `zoomForRange(range)`: for a straight-down view the eye height over the ground at the centre, and for a tilted one the
  distance to the ground at the screen's middle. The pivot is moved to the ground under the middle of the screen after every gesture (the settle step below), so
  the scale is that of what is at the centre. A trip 2D, 3D, 2D with no movement returns the same zoom (to 1e-4) and centre.
- **Home** and the tilt button agree: Home returns to the first view (straight down, north up, regions fitted, the pivot set on the ground there); the tilt button toggles
  between exactly straight down and the default 45 degree tilt. Pitch is clamped (a little short of straight down) only by the gestures that change it; zooming, panning and
  settling leave a straight-down view straight down.
- Not matched: the 2D viewers show a flat picture and the 3D page a perspective one, so away from the centre the scales differ by the height of the ground
  (a 40 m hill under a 800 m eye is 5 per cent bigger); 3D sizes the canvas under its own header and footer, so a fitted view differs in zoom by a few hundredths; the zoom
  is not re-fitted when the window is resized (neither is it in 2D).

**Limits.** Dragging, the keys and the touch tilt hold the pitch between 89.4 degrees down (a little short of straight down, so the heading stays defined) and 4 degrees below the horizon (`PITCH_MAX`
-0.07 rad, as before). `anax3d.setView` (and so the camera presets) keeps the pitch it is given, so a preset can look exactly straight down; the distance and ground limits still apply to it. The distance to the pivot is held between 8 m and the larger of three times the first framing view and 30 km (at most 2000 km); a
deep link outside it is brought inside. The camera is kept at least 3 m above the tileset surface under it: the page asks the scene for the height of the
tileset below the camera (`sampleHeight`, reused for 100 ms while it moves and re-taken 250 ms after a gesture) and moves the pivot up with a camera that
is too low, so the view follows a hill instead of stopping. Pan is not bounded: past the tileset is the flat ocean colour. Animations (double click,
buttons) jump when `prefers-reduced-motion` is set. A gesture picks the ground from the depth buffer only while the last drawn frame is the current view
(otherwise it uses the plane through the pivot), re-anchors the pivot to the ground at the middle of the screen when a turn starts and 250 ms after any gesture.
There is no inertia after a drag.

**Why custom handlers, not `ScreenSpaceCameraController`.** The aim was to use the controller's event mappings and write handlers only where it cannot
express the behaviour. It was tried first, in headless Chrome on this page's fixture tileset: input enabled with the camera in the world frame (identity
transform), `rotateEventTypes` left-drag, `tiltEventTypes` right-drag and Ctrl+left-drag and pinch, `zoomEventTypes` wheel and pinch, collision detection on,
`enableCollision` on the tileset (set after it was built), with and without an invisible `Globe` (the controller picks the ground and zooms to the cursor only when it has one). Measured,
for a 100 px by 50 px drag at 1.2 km: the controller's pan left the grabbed point 15 m (12 per cent of the move) from the cursor; its tilt turned 59 degrees per
100 px, ignored the pitch limit and went through the terrain to a camera 1.2 km underground looking up, though collision detection was on. Its pan and
tilt are spherical rotations about the Earth's centre built for a globe, and the grid frame is a flat patch at one point of the ellipsoid, so the behaviour is
approximate by construction. Grab-and-hold, a pitch clamp, a distance clamp relative to this grid and ground clearance from the tileset are not things its event
mappings can express, so the page keeps its own camera and the controller's inputs stay disabled (`enableInputs = false`), as before; only the
input scheme changed. This changes the recorded sentence "default camera controller ... cannot move a pivot" only in detail (the controller was
re-tried and still does not fit, now with numbers), so no new record is made.

**Differences from Google Maps.** Google's help pages (checked 2026-12-14) document, for desktop, the arrow keys to move, Shift+arrows to move one square (not to
rotate or tilt), `+` and `-` to zoom and Ctrl+/ for its shortcut list; they do not document right-drag, Ctrl+drag, double-click, touch gestures or trackpad
gestures, nor the limits (one Google community answer mentions Ctrl+drag to rotate in satellite globe view and a compass that resets north; mobile twist and
two-finger tilt are documented for Google Earth). So Shift+arrow turn and tilt, right-drag and the touch scheme are the owner's scheme, not something checked
against Google's pages. Known differences: `+` and `-` zoom half a level here, there is no keyboard sideways move (the owner's description of Google's held arrows, 2026-12-15, replaced Google's documented "arrows move, Shift+arrows move a square"), there is no inertia
(Google flings after a pan), no two-finger-tap zoom-out, no double-tap-and-drag zoom, no Shift+double-click zoom-out, the zoom range is bounded by this
grid (Google goes to the whole planet), one fixed tilt limit (Google's is not documented), and the turn and tilt happen about the screen's middle rather
than the point pressed. The vertical direction of a drag tilts the way a drag up toward the horizon (this repeats the old page); Google's direction was not verified.
Trackpad two-finger scroll is taken as zoom, which is how Google Maps in a browser is believed to treat it; neither that nor the pinch was tried on a real trackpad.

## Consequences

The repository gains a script, a hash list and the notices, not 10.1 MB of minified JavaScript, at the price of a first fetch: the 3D page and the
demo's tests need npm (or a registry download, or `--tarball`) and network access once per checkout, and an offline machine without the folder
cannot run `mise run demo`, `test:demo` or `test:demo:browser` (they stop with the message, rather than serve a broken page). Tests that need the
fetched files fail with that message when the folder is missing, never pass silently; everything else in them does not need it. The page needs WebGL; a
browser without it shows a notice. Software WebGL (as in headless Chrome here) draws the tileset slowly but correctly. The 3D page loads no 2D tiles and
shows no labels, hatching or live activity; its position readout is in regions and local metres. CesiumJS 1.148 has no smaller prebuilt form than
10.1 MB, and a bundler would add a toolchain this demo avoids. Updating CesiumJS means changing the pinned
version and integrity value in `eng/vendor-cesium.py`, running it with `--update-list`, and reading the changelog; the recorded hashes against
the fetched folder are checked by `mise run test:demo`. The widened Content-Security-Policy applies to a loopback-only, read-only tool that serves only vendored scripts. CesiumJS's
default credit logo ("Cesium ion") is shown as the engine's attribution although no ion service is used.

Not done: any live layer, any limits page, any bake, 2D-to-3D destination markers, heading and pitch in the location, picking a ground height for the
pivot, and an operator-grid or large-grid trial. The tileset is read from the same map folder as the 2D tiles, so a viewer of a remote output needs the
same folder mounted.

Alternatives not taken: the full CesiumJS `Viewer` widget (its UI is for globes and time, and it adds Knockout bindings and unused assets); CesiumJS's
default camera controller (without a globe it orbits and zooms about the ellipsoid, not the grid, and cannot move a pivot); an ESM build or
tree-shaking (needs a bundler); loading CesiumJS from a CDN (the demo works offline and serves only itself); a second viewer library (three.js or deck.gl
need their own 3D Tiles support); writing a viewer (a larger program than the demo, and glTF and 3D Tiles are what an off-the-shelf viewer reads);
patching the vendored script to remove `eval` (an unauditable copy); committing the 10.1 MB build (the first version; the owner declined it).

## Evidence

- Code: [page](../../eng/map-demo/view3d.html), [app](../../eng/map-demo/view3d-app.js), [camera and fragment arithmetic](../../eng/map-demo/view3d-logic.js),
  [server](../../eng/demo.py), [fetch script](../../eng/vendor-cesium.py), [notices](../../third-party/CesiumJS/NOTICE.md),
  [recorded hashes](../../third-party/CesiumJS/vendored-files.json).
- `mise run test:demo`: [Python checks](../../eng/test-demo.py) for the `3d/` routes (only owned names; links, FIFOs, directories, temporary files,
  hidden names, traversal in several encodings, a linked or non-directory `3d`, other methods; headers and 304 policy; the sample), the page and engine
  policy on the 3D page only, the pin, recorded hashes and notices, the fetched folder against them, no 500 and unaffected 2D pages without the folder; [Node checks](../../eng/map-demo/view3d-logic.test.js) for zoom and
  range, fragment round trip, orbit, pan, wheel, framing and the reload interval.
- `mise run test:demo:browser` ([script](../../eng/test-demo-browser.mjs), `--only-3d` for just this part): a Leaflet position opens the same position
  in 3D with its destination and back; the tileset loads and both fixture regions' colours are on screen with no failed request and the documented headers;
  orbit, pan and zoom move the view; the empty extension panel; and a one-second reload that swaps the index, deletes the superseded tile, draws the new one
  and shows no failure or console error.
- First-load amendment (2026-12-14): the gzip routes (accepting and refusing clients, HEAD, a validator per representation, replacement, tiny files and
  images left alone, the bounded cache) in `test-demo.py`; `loadSummary` in `view3d-logic.test.js`; and in `--only-3d` a two-level tileset whose leaf
  requests the test holds back (CDP `Fetch`): the coarse parent is drawn, no leaf is, `initialTilesLoaded` is still unset, the progress bar is
  visible with the right role, label, text and a value under 100, then the leaves replace the parent, the bar hides and the status announces it. The
  before and after numbers above came from a throwaway Chrome harness (a recorder injected before the page's scripts, resource timing, a 2 MB/s
  throttle for the slow link), not committed. Not measured on a hardware GPU, over a real network or on an operator grid.
- Controls amendment (2026-12-14): [gesture arithmetic](../../eng/map-demo/view3d-controls.js) and its [Node tests](../../eng/map-demo/view3d-controls.test.js)
  (camera basis and rays, grab-pan holding the point under the cursor for many headings and pitches, zoom about a point, limits, ground lift, keys, wheel,
  two-finger deltas, compass and tilt helpers); in `--only-3d` real input through CDP: a left-drag with the grabbed point back under the cursor (read from the depth
  buffer, within 2 m, a metre is about a pixel), right-drag and Ctrl-drag changing heading and pitch, the pitch held at both limits, wheel and ctrl+wheel and
  double-click zooms with the point still under the cursor, held arrows turning anticlockwise and clockwise, sliding forward along the heading and pitching with Shift, Ctrl+arrows ignored (amended 2026-12-15), plus and minus, the compass and tilt buttons, touch pan, pinch, twist and
  two-finger tilt, the distance floor and ceiling and camera clearance above the terrain. Software WebGL only; not tried with a real touch screen, trackpad,
  hardware GPU, the development grid's tileset or a large grid, and the feel (speeds, step sizes) has not been judged by the owner.
