# 0059. A 3D demo page with CesiumJS beside the 2D viewers

- Status: Accepted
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
- Superseded by: None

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
under it. Drag orbits (heading and pitch) around a pivot, shift- or ctrl-drag and right or middle drag pan the pivot over the ground, the wheel and a
pinch zoom the distance, the arrow keys pan, `+` and `-` zoom, and `Home` returns to the first view. Pitch stays above the ground. A region box
(X, Y) moves the pivot to a region's centre. A first visit with no location frames the region tiles named in the index (not the root's box: ancestors
cover whole mostly empty quadtree squares).

**Frame.** The tileset's grid-metre frame (ADR 0058) is placed by this page alone: the ENU frame at one point of the ellipsoid, shifted by the first
index's centre (rounded to a region) so numbers stay small, as the throwaway smoke page did. The camera looks at the pivot in the grid's own axes
(x east, y north, z up), so heading is clockwise from north and a view over the grid stays level. Nothing here is geographic or a contract, and
the application's coordinate and UUID contracts are untouched.

**Location links.** The 2D viewers' fragment `#x=…&y=…&zoom=…&destination=…` (grid metres, Leaflet zoom, ADR 0052) is the location. The 3D page reads
it on arrival and writes the same fragment into its links to Leaflet and Classic as the view changes. Zoom z means 2^z CSS pixels per metre at the
pivot, so the pivot's distance is derived from the viewport height and the vertical field of view, and back. The pivot's height is a nominal 25 m
because a 2D position has none; a destination, if any, passes through unchanged. Heading and pitch are not part of the location, so a
trip through a 2D viewer returns to the default tilt.

**Serving `3d/`.** `/3d/<name>` opens `<MapTilePath>/3d/<name>` read-only through the same descriptor-relative, no-symlink opener as the tiles, and only for
`tileset.json` and names that match ADR 0058's content pattern (`<zoom>-<x>-<y>-<16 hex>.glb`). Everything else under `3d/` is 404: other files,
hidden names, temporary files, directories, links, FIFOs, a `3d` that is a link or not a directory, any traversal, any other method (501). The sample has
no output. Headers follow ADR 0058's viewer contract: `tileset.json` is `application/json` with `Cache-Control: no-cache` (always revalidated, with
`ETag` and `Last-Modified`, so an unchanged index is a 304) and a tile is `model/gltf-binary` with `Cache-Control: public, max-age=31536000, immutable`,
because its name changes whenever its content does. Both keep `X-Content-Type-Options: nosniff`.

**Reload.** The page fetches `tileset.json` (`cache: 'no-cache'`) every 60 seconds (`?reload=SECONDS` from 1 to 600 for tests and unusual hosts, always
far under the smallest `[Tiles3D] RetainHours` of 1 hour) and when a hidden tab becomes visible after that long. If the text differs, it builds a
new `Cesium3DTileset` from the new index, adds it, waits until it has the tiles the current view needs (or 30 s), then removes and destroys the old
one. A long-lived page therefore never asks for a file retention has removed, and an unchanged index costs one conditional request. A missing tileset
shows a notice and is retried; a failed load keeps the old tileset on screen.

**Policy.** The 3D page and the engine's files get a wider Content-Security-Policy than the 2D pages: `script-src 'self' 'unsafe-eval'`, `img-src 'self'
data: blob:` and `worker-src 'self' blob:`. CesiumJS's bundled Knockout runs `(0, eval)("this")` when the script loads and fails without it (its
WebAssembly decoders need the same), embedded tile textures and workers use blobs. Inline scripts stay refused, only same-origin scripts load,
`connect-src` is unchanged, and no 2D page or other file's policy changes (tested). The wider policy is the cost of an unmodified vendored build;
patching the vendored file to avoid it was rejected because the point of vendoring is an auditable, unmodified copy.

**Extension point, empty.** The page exposes `window.anax3d`, a frozen object (the `Cesium` namespace, the widget and scene, `gridToWorld(x, y, z)`,
`getView()`/`setView()`, the current `tileset` and counters), an empty hidden `#extension-panel`, and fires `anax3d:ready` on `window` once the first
tileset is shown. The limits-pushing page and the 3D live layer build on this and on nothing else in the page. This stage adds no objects, sprites,
avatars, baking, subscriber or relay connection. Following the owner's direction, a live object will be a model made by the same pipeline as the region
tiles and moved in this scene by `gridToWorld`, not a second renderer; how it stays lit when rotated, how it is cached and shed, and what the wire
protocol must carry are left open and decided later.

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
