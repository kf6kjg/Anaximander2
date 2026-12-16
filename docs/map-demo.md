# Local map demo

Start the local map demos (two 2D viewers and a 3D page) from the repository root:

```sh
mise run demo
```

Open the printed `http://127.0.0.1:8765` URL. It starts in **Leaflet**. Use
**Demo viewers** to switch to **Classic World Map**, a separate Canvas 2D
viewer limited to Firestorm world-map capabilities represented by the demo's
data. The links on both pages carry the map center, fractional zoom and
selected destination in the URL fragment. The **3D** link opens the
[3D page](#3d-page) at the same position.
Leaflet 1.9.4 is bundled locally; CesiumJS 1.148.1 for the 3D page is [fetched once](#cesiumjs).
The sample and image-only mode need Python 3.12+. MySQL labels also use the
pinned .NET SDK: the launcher builds its small metadata reader automatically
under ignored `artifacts/demo-metadata`. It references only Configuration and
the existing MySqlConnector package, outside the solution; no Halcyon library
or simulator dependency is needed. The first build needs NuGet access or a
populated package cache. Stop with Ctrl+C.

The launcher selects `./maptiles`, then the output of `mise run dev`
(`$ANAX_DEV_ROOT/host/data/maps`, then `$ANAX_DEV_ROOT/container/data/maps`), then the
older `$ANAX_DEV_ROOT/host/maps` and `$ANAX_DEV_ROOT/host/maptiles` (dev root defaults
to `artifacts/dev`). It uses the
first existing directory, even if empty. If none exists, it uses a clearly
labeled synthetic sample generated in memory. It never creates, modifies,
cleans or generates application output.

Select output explicitly, or force the sample:

```sh
mise run demo -- --maps /absolute/path/to/public/maptiles
mise run demo -- --maps /absolute/path/to/public/maptiles --config /path/to/Anaximander.toml
ANAX_DEMO_MAP_ROOT=/absolute/path/to/public/maptiles mise run demo
mise run demo -- --sample
mise run demo -- --sample-regions 10000 --live
mise run demo -- --no-database
mise run demo -- --maps /absolute/path/to/maptiles --port 8766
mise run demo -- --maps /absolute/path/to/maptiles \
  --tile-name 'region-{X}-{Y}-{Z}' --ocean-name ocean
```

`--tile-name` matches the configured `MapTileInfo.TileNameFormat`, without the
extension; `--ocean-name` matches `OceanTileName`. Defaults are
`map-{Z}-{X}-{Y}-objects` and `ocean`. Public PNG/JPEG images are supported;
names must have aligned, unsigned grid coordinates and zoom 1–8. Tile pixel
dimensions may differ from 256; each base tile still covers 256 meters.
`--port 0` chooses a free port and prints it. Without `--port` the demo uses 8765,
or the next free port up to 8784 when it is taken, and prints the URL.

### Ocean ring, ocean and tile size

With environment rendering on, the renderer writes an **ocean ring** of real
water tiles around every region (ADR 0051). They are ordinary tiles with ordinary
names (`map-1-1009-1000-objects.png`), listed by position in the hidden manifest
`.anaximander.ocean-ring` in the tile folder. The demo reads that manifest, only
for its catalog, and treats the listed base tiles as ocean imagery: they are
served and drawn like any tile but are not regions, so they never appear in the
sidebar, search, labels, region count, click selection or the overview extent.
A region the database knows at a listed position wins over a stale manifest line.
A manifest the demo does not recognise (another version) hides nothing and shows a
notice; a missing one is normal (environments off). The manifest itself is never
served: any `.`-prefixed name, in the tile folder or anywhere else, is a 404.

The `ocean` image is a seamless tile that repeats every 256 m. Wherever no rendered
tile covers a position (outside the ring and the pyramid, or between pieces) the
browser paints that image, one repeat per region, or its mean colour when the
repeats would be tiny; without an ocean image a flat colour is used. The map can be
panned a bit beyond the regions' extent, and the layer has no tile bounds, so the
far ocean continues the ring without a visible step.

The tile pixel size is measured from the first base tile. Native zoom follows it:
256 px stops at Leaflet zoom 0, 512 px at 1, 1024 px at 2, so a 1024 px tile is
shown at full resolution when magnified (up to two zoom levels past native, then
scaled). Tile canvases use the screen's pixel ratio up to 2. Decoded images are
shared between map tiles through a small cache. Registered regions with no tile
yet are listed (hatched swatch), labelled, selectable and drawn as ocean.

Pan, scroll/pinch to zoom, select a region from the sidebar or the map, and use
**Fit all regions** to return to the overview. Enter a region name (an exact name, otherwise the first match of the list) or `X, Y`
to find a region. Region boundaries, labels, and live activity switches are
saved in browser local storage and stay in sync across both viewers on the
same demo server address. The footer shows the cursor's grid/local coordinates
and a meter scale. Keyboard focus on the map enables arrow-key panning and
`+`/`-` zoom.

Zoom is fractional (`zoomSnap: 0`). The scroll wheel is handled by the demo, not by
Leaflet's default (which jumped two levels per notch): the zoom change is proportional
to the scroll distance, `WHEEL_ZOOM_PER_PIXEL` = 0.004 level per pixel in
`eng/map-demo/coordinates.js`, so a 100 px notch is 0.4 of a level and a trackpad
scrolls smoothly in proportion. Line and page deltas (Firefox) are normalised
(3 lines = a notch), ctrl+wheel (trackpad pinch) uses the larger `PINCH_ZOOM_PER_PIXEL`,
one event never moves more than one level, and the point under the cursor stays
fixed. A lone notch glides; a stream of small deltas is applied directly. The `+`/`-`
buttons step to the next whole level, as do the `+`/`-` keys; touch pinch is Leaflet's.
To change the feel, edit the constants; the Node test checks the conversion. The sidebar becomes a compact
horizontal list on small screens. The list keeps only the visible rows and a
small buffer in the DOM. Scroll through all results or use Home/End and the
arrow keys when a row has focus. **Refresh** rescans the output and reloads
tiles while preserving the view; it does not notify the renderer. Missing known
images produce a visible retry message. Unknown regions show ocean.

Region labels sit inside the lower-left corner, left-aligned and bold:

```text
Harbor (offline)
(0 - PG)
1000, 1000
```

The offline suffix appears only for known offline regions; the number is the
user count, and the rating is PG, Mature or Adult. Labels appear at region
detail (Leaflet zoom -1 and closer) and remain anchored as the view changes.
Long names are clipped to the region's width; the selection card shows the name.
Unavailable values display `—`, with `Unknown region` for an unavailable name.
Unknown status never implies offline, and an unavailable count never implies zero.
Leaflet overlays known-offline regions with diagonal hatching over the tile
imagery. The hatching is independent of the region boundary and label switches.

The backend uses `--config`, then `ANAX_CONFIG`. For automatically selected map
output it also detects `$ANAX_DEV_ROOT/config/Anaximander.toml`. Explicit `--maps`
needs `--config` or `ANAX_CONFIG` to associate the correct grid. The sample and
`--no-database` skip database access. Standard `ANAX__Database__...` overrides
are honored by the existing configuration loader. Credentials stay server-side;
use the existing MySqlConnector connection options, including TLS.

Queries run in read-only MySQL transactions and work with SELECT-only grants.
`estate_map` membership and `regions` registrations establish names, locations
and registration status; `region_definitions` preserves names and locations for
offline members on newer cores. Online users are counted from `agents` where
`agentOnline <> 0`, grouped by `currentRegion`; individual identities, sessions
and positions are never fetched. Offline regions report zero users. Ratings
come from `regionsettings.maturity` in the routed region database (0 PG, 1 Mature,
2 Adult), using `RegionRdbMapping`/`RdbHosts` and the configured partial connection.
Missing settings give an unknown rating.
An `estate_map` member with no `regions` row and no definition is the grid's
**offline member** of an older core: the database has no location for it. Like the
renderer (`RDBMap`), the demo takes its `X,Y` from the previous render's
`<maps>/by_uuid/<region id>` text file (opened read-only, no symlinks, regular file,
64-byte cap, strict `X,Y` parsing; the id never leaves the launcher process and the
folder is not served). Membership makes it a region: it is listed, selectable and
labelled `Unknown region (offline)` with `(0 - rating)` (or its definition name when
there is one), over its placeholder tile. A member with no lookup file cannot be
placed and is not shown. The registration's `access` value is
not used as a substitute. Older cores without `region_definitions` still supply
online details; offline details absent from those schemas remain unknown.

This is database registration/presence status, not a reachability probe: stale
registrations or agent rows have the same limitations as the grid's own DB
state. A database error shows a warning and unknown status/counts, while the map
images remain usable. `/api/regions` refreshes the labels every 15 seconds while
the page is visible, with a five-second in-memory backend cache. The map raster
reloads on **Refresh**. See [Live activity](#live-activity) for moving entities.

## Classic World Map

Classic has Firestorm-style pan and zoom, name-based region search, offline
shading, region information at detail zoom, a **People** layer, and location
selection and handoff. Search results show names and maturity. The zoom
slider uses Firestorm's world-map limits. A link from Leaflet keeps the
destination and clamps zoom to Classic's range.

The **People** switch shares its saved setting with Leaflet's live activity
switch. Classic draws one green symbol for every visible avatar, regardless
of classification. It refreshes the positions once per minute, as Firestorm
does, and acts on opt-outs immediately. People dots appear above 32 screen
pixels per region. Leaflet is where to find the all-regions browser, grid and
label switches, continuous live motion, bot symbols, object and vehicle
sprites, density cells, and feed quality indicators.

## 3D page

**3D** (`/3d`) shows the renderer's 3D Tiles tileset ([ADR 0058](adr/0058-terrain-and-water-3d-tiles.md): terrain and water, drape baked
with the map's lighting, unlit) with CesiumJS ([ADR 0059](adr/0059-3d-demo-page-with-cesiumjs.md)). It needs `3d/tileset.json` in the map folder
(`[Tiles3D] Enabled`, on by default) and a browser with WebGL; the built-in sample has no tileset and says so. It reads the same folder as the 2D
tiles, read-only, and draws only the terrain and water: no prims, labels, hatching or live activity.

- **Aerial perspective and sky** ([ADR 0064](adr/0064-aerial-perspective-sky-and-display-step-in-3d.md)). When the index names a look file
  (`3d/environment-<hash>.json`, written when environments are enabled), each region and parcel cell area is a fog box with its own
  environment, from its lowest ground to its water plus the haze reach (at most 256 m); with the 3D ocean the void has one too, the grid default's look
  from the ocean's height up. The page hazes every pixel by
  the boxes its sightline crosses, by the length inside each, with the 2D map's haze terms, and draws the sky of the grid's default
  environment where nothing is drawn (hazed by any box in front of it), using the sky's horizon colour as the background. A dense-fog
  region is a white box from afar and its shapes appear as the camera nears it; straight down it matches the 2D tile. `/3d?aerial=off` leaves the pass out for comparisons; without a look file
  the page has the flat ocean-coloured background and no haze. `window.anax3d.aerial` says which file is shown and whether the pass is on.
  The pass walks at most 64 region columns per pixel: on software WebGL it slows each frame noticeably (see the ADR); a hardware GPU has
  not been timed. `anax3d.setAerial('sky' | 'mask' | 'haze')` shows the pass's diagnostics (no haze; what was drawn and how far; the haze terms).
- **Water** ([ADR 0068](adr/0068-view-dependent-demo-water-over-a-baked-fallback.md)). When the index names a look file of schema 3 or 4 and a
  water normal map (`3d/water-normal-<hash>.png`), a custom shader on the water primitives only (marked `_ANAXWATER`) draws the 2D map's
  water for the actual view: fog by the water depth along the sightline, fresnel sky reflection, sun glint, three static wave layers, the
  bed showing through. The fog follows the view ray from the surface to what the opaque pass drew behind it (the scene depth, as the viewer
  does; the property texture's depth only where nothing was drawn behind), and the bed picture's colour under the surface point is used only
  where that is the bed the ray reaches ([ADR 0070](adr/0070-the-3d-ocean-and-a-common-skirt-floor.md)); the sun's lit share masks only the glint.
  Straight down it reproduces the 2D water; at a grazing angle the bed
  fades and the sky's reflection takes over. No refraction displacement or animation, and the camera is kept above the water. The water's
  side panes, where it stands above a lower neighbour or the void, show the tiles' baked depth fade on the page too.
  `/3d?water=off` shows the baked fallback; `window.anax3d.water` says which normal map is shown and whether the shader is on, and
  `anax3d.setWater(true | false | 'terms')` switches it (`'terms'`: alpha, depth and lit as red, green and blue). Classic tiles and
  regions without water have no page water. A schema 2 look file still drives the aerial pass, without water.
- **Ocean** ([ADR 0070](adr/0070-the-3d-ocean-and-a-common-skirt-floor.md)). When the index lists ocean tiles (`extras.anaximander.ocean`), the
  page shades them with the same shader: bottomless water under the grid default's look, opaque, its waves flattened by the tile's ripple
  strength so ripples are strongest at coasts and fade to a faint ripple (35 % of the slope) in open sea, the haze and sky of the default look
  out to the horizon. `/3d?water=off` shows the ocean tiles' baked pictures (the 2D ring and far tile). The far ocean reaches about 32 km.

- **Controls** follow Google Maps ([ADR 0059](adr/0059-3d-demo-page-with-cesiumjs.md), Controls):

  | Input | Does |
  |---|---|
  | Left-drag (one finger on touch) | Pans by grabbing the ground: the point under the cursor stays under it |
  | Right-drag, middle-drag, Ctrl- or Cmd-left-drag | Left and right turn the view (a drag to the right swings it right), up and down tilt it (up toward the horizon). Pressing or releasing Ctrl or Cmd mid-drag switches between turning and panning |
  | Wheel, trackpad scroll or pinch | Zooms toward the cursor |
  | Double-click or double-tap | Zooms in one level toward the point |
  | Two fingers | Pinch zooms, twist turns, both fingers up or down tilt |
  | Arrow keys, held (map focused; Tab to it) | Left and right turn (Shift or not); up and down slide forward and back. Each eases in and out |
  | Shift+Up, Shift+Down | Pitch the camera down and up |
  | `+` and `-` | Zoom; `Home` returns to the first view |
  | Buttons at the bottom right | Compass (turn to north), tilt (straight down or tilted), zoom in and out |

  The tilt stops at straight down and just short of the horizon, the camera stays above the terrain, and zooming stops at 8 m and at about three
  times the view that frames the whole tileset (at least 30 km). The **Region** box moves the pivot to a region's centre. The first view is the 2D viewers' first view: the
  grid's regions fitted into the map, straight down and north up. Not like Google Maps: no inertia after a drag, `+` and `-` are half a level, no keyboard sideways move,
  and there is no two-finger-tap zoom-out. Google's help pages do not document right-drag, touch or trackpad gestures or tilt limits; see the ADR.
- Links to **Leaflet** and **Classic World Map** carry the pivot, a zoom that matches the 2D scale at the pivot (2^zoom CSS pixels per meter) and any
  destination, and the 2D viewers' **3D** link carries theirs; heading and pitch are not part of a location.
  A 2D location always opens in 3D **straight down with north up**, centred on the same point, with the ground at the 2D zoom's scale (2^zoom CSS
  pixels per meter) for the 3D canvas's height and the camera's vertical field of view. The pivot starts at a nominal 25 m (a 2D position has no
  height) and moves to the tileset's ground there once its tiles are drawn. Going back to 2D uses the 3D centre and the zoom for the eye height (the
  distance to the ground at the screen's middle if tilted), so 2D, 3D, 2D with no movement returns the same view. `Home` returns to the first view, and
  `?preset=` and `?camera=` still win over the default view.
- **Loading is progressive.** The first view is placed from the index alone, before any tile is fetched, so the coarse parent tiles draw as soon as they
  arrive and finer tiles replace them as they load (a parent stays until all of its children are ready). A **progress bar** at the bottom of the
  map shows what is outstanding ("Loading 3D tiles: 4 done, 3 requested, 1 decoding"; the fill is done over everything asked for so far, so a closer
  view lowers it again) and hides about half a second after the last tile arrives. Before the first tile it says what the page is waiting for: the
  engine (CesiumJS is 6 MB uncompressed, 1.8 MB gzipped, and loads without blocking the page), then the tileset index, then the tiles. It is a
  `role="progressbar"` with the same text as its accessible value; a visually hidden status announces only that loading began and ended.
  `<body>` carries `data-tiles-pending`, `data-tiles-processing`, `data-tiles-busy`, `data-initial-tiles-loaded` and `data-all-tiles-loaded` for tests
  and measurements.
- The page rebuilds its tileset from `tileset.json` every 60 seconds (`/3d?reload=SECONDS`, 1 to 600, to try it faster), so a long-lived page never
  asks for a tile that [`[Tiles3D] RetainHours`](configuration-reference.md) has removed. Unchanged indexes cost one conditional request. A rebuild
  keeps the old tileset on screen until the new one has the tiles the current view needs (at most 30 seconds); the first load never waits like that.
  The footer counts loaded and failed tiles.
- `/3d/` serves only `tileset.json` (`Cache-Control: no-cache`, always revalidated), content-addressed `<zoom>-<x>-<y>-<hash>.glb` tiles and the
  content-addressed look file `environment-<hash>.json`, water normal map `water-normal-<hash>.png` and ocean tiles `ocean-ring-<x>-<y>-<hash>.glb` and `ocean-far-<hash>.glb` (all `public, max-age=31536000, immutable`), read-only, opened without following links; anything else in `3d/`, other directories and methods are
  refused. The 3D page's Content-Security-Policy additionally allows `unsafe-eval` and `blob:` for CesiumJS (the 2D pages do not get it).
- The server **gzips** the pages, scripts, the tileset index and the `.glb` tiles for a client that sends `Accept-Encoding: gzip` (`Vary:
  Accept-Encoding`, a validator of its own per representation; images are left alone). The index shrinks about twenty-fold, `Cesium.js` to 29%, and tiles to
  about half, the structure meshes most. The compressed body is kept in memory (up to 128 MB, least recently used out), because a file is replaced, never
  edited. On a loopback connection the saving is small; it pays when the map folder is served across a slow link or a tunnel.
- **Camera presets** (`/3d?preset=NAME`, or `/3d?camera=regionX,regionY,localX,localY,z,heading,pitchDown[,fov]`) put the camera at a recorded eye
  (region-local metres, heading clockwise from north, pitch below the horizon, vertical field of view 60 degrees by default) once the first view is
  placed, so the same views can be shot before and after each change to terrain and water and matched in Firestorm. The table is
  [view3d-presets.js](../eng/map-demo/view3d-presets.js), hooked in by `view3d-presets-page.js` through the extension point below;
  [fidelity-capture.md](fidelity-capture.md) lists the presets and how to take the Firestorm shots, and `eng/fidelity/` measures them.
- **Extension point:** `window.anax3d` (the `Cesium` namespace, widget and scene, `gridToWorld(x, y, z)`, `getView()`/`setView()`, the current
  `tileset`, counters, `aerial` and `setAerial(on)`, `water` and `setWater(on)`), an empty hidden `#extension-panel`, and a `anax3d:ready` event on `window` once the first view is placed and the first tileset is on the scene (its tiles may still be loading; `data-tiles-busy`
  says). The page that pushes
  the viewer's limits and the 3D live layer will build on this; nothing live is drawn yet.

### CesiumJS

CesiumJS 1.148.1 is Apache-2.0 and is **fetched, not committed** (10.1 MB; the owner declined to commit it). `mise run demo`, `test:demo` and
`test:demo:browser` run `mise run demo:vendor` (`python3 eng/vendor-cesium.py`) first. It does nothing, offline, when
[eng/map-demo/vendor/cesium](../eng/map-demo/vendor/cesium/) (git-ignored) already holds the recorded files. Otherwise it runs
`npm pack cesium@1.148.1` in a temporary folder, checks the tarball against the pinned npm integrity and the files against the SHA-256 list
tracked in [third-party/CesiumJS](../third-party/CesiumJS/vendored-files.json), and replaces the folder; `--tarball PATH` uses a downloaded
`cesium-1.148.1.tgz` instead of the network. With neither network nor folder it stops with one message. Only the built files the page needs are
kept (98 files: `Cesium.js`, the widget stylesheet, the workers, the Draco, Basis and splat wasm decoders and the three assets the widget
requests at start-up); [NOTICE.md](../third-party/CesiumJS/NOTICE.md) lists what was left out. The licence and notices are tracked in
`third-party/CesiumJS/` and copied beside the fetched files; keep them with any copy of the demo. The release archive does not include the demo or
CesiumJS. Starting `python3 eng/demo.py` directly skips the fetch: the 2D viewers work without CesiumJS, and `/3d` then says to run the script.

## Destinations and Firestorm

Click the map or find a region by name or grid coordinates. Edit local
**X**, **Y** and **Z**, then select **Show destination** to center on the marker.
A search starts at `128,128,128`. A map click picks local X/Y and keeps the
selected altitude. The ocean ring has no selectable destinations.

Supply the grid's login origin explicitly to enable **Open in viewer** and
**Copy location link** in either map. For the local Halcyon dev grid:

```sh
mise run demo -- --grid-url http://127.0.0.1:8002/
```

The launcher publishes the supplied host and port to the page. The page builds
a Firestorm OpenSim `hop://` location from that authority, the known region's
name, and the local coordinates. **Open in viewer** uses the browser and OS
protocol handler. If your system has no `hop://` handler, copy the location
and use Firestorm's address bar. Handoff is available for a named real region
with a configured grid URL and no known offline status.

## Live activity

```sh
# Start a local synthetic feed and show it over the sample
mise run demo -- --sample --live

# Connect either viewer to another running relay
mise run demo -- --relay-url ws://127.0.0.1:6480/live/v1/subscriber
```

In Leaflet, **Show live scene** centers an owned synthetic feed on its first region.
The launcher builds a .NET helper in a temporary workspace. It hosts the relay
on an ephemeral loopback port and runs stand-ins for up to four rendered
regions. In Leaflet at detail zoom, a green circle represents a person and a pink
triangle represents a bot. The synthetic crate and truck use cached top-down
sprites at the tile's pixels per meter. Their scripted heading follows their
motion. Amber squares and blue diamonds remain available at smaller scales and
on external feeds. Older feeds can supply unclassified avatars, shown in
gray. In the synthetic scene the person alternates between visible and opted
out every eight seconds. Zoom out for combined density cells. The feed
identifies its source and marks reduced, stale and paused regions. Closing or
hiding a tab drops its stream so reopening starts from fresh state.

### Anax-rendered sprites

The sprite demonstration builds the Anax application with its
[locked Halcyon packages](halcyon-libraries.md), as for an ordinary build. Start it:

```sh
mise run demo -- --sample --live --sprites
```

Open Leaflet and select **Show live scene**. It uses the existing markers while
sprites are pending. At detail zoom, Anax draws the physical linkset and vehicle
from the stand-in's current appearance. Leaflet moves and rotates the bitmap
using live position and heading, including when a vehicle turns while parked
or reverses. Zoom and display density scale the same source pixels.

The launcher owns two loopback processes in a temporary workspace. The live
web server serves motion and short-lived sprite URLs. It obtains each PNG from
Anax over a private authenticated connection. Anax requests the current linkset
from the stand-in over a second authenticated connection. The Python tile
service serves the map imagery separately. These processes demonstrate the
service boundary for a private Anax and database, a live web server with
private and public interfaces, and a simple tile file service. A grid deployment
requires its own hardening and simulator-side implementation.

Anax draws each linkset through the tile renderer's own per-prim path from its
prim rows. The demonstration lights sprites with the default environment, the
same for every heading, and Leaflet draws a ground shadow from the heights the
PNG carries ([ADR 0057](adr/0057-light-live-sprites-for-every-heading.md)).

Sprites use the base tile's pixels per meter, capped at four, and fit uniformly
inside 64 × 64 px. Anax starts at most one render every ten seconds globally,
one per minute per region, and one per 15 minutes per linkset, or one minute
after a failed source read or missed deadline. Viewers share
the resulting PNG while its appearance is cached. Objects too small on screen,
missing appearances, and work that exceeds the demo limits use the map marker.

### Relay URL mode

The relay URL mode connects directly to the supplied `ws://` or `wss://`
subscriber endpoint. It accepts a path prefix and uses an anonymous
subscriber. Use `--live` or `--relay-url` as separate modes. The browser
enforces the relay limits up to 4,096 tracked regions.

Use `--sample-regions N` to choose between 1 and 16,384 synthetic regions.
The default is 16. The sample repeats the island artwork and advances one
cohort of regions every two seconds. Registration status and user counts
change in place, including in search results, labels, and selected destinations.
An offline sample region hides its moving activity until it comes back.
`--live` supplies moving entities in up to four sample regions. The larger
catalog exercises search, scrolling, and status updates across the whole
sample.

## Coordinates and server boundaries

Both viewers use grid meters. East is +X, north is +Y,
and Leaflet zoom 0 corresponds to Anax zoom 1. For a Leaflet tile `(x, y, z)`,
Anax zoom is `1-z`, the region span is `2^-z`, grid X is `x * span`, and grid Y
is `(-y-1) * span`. Zoom beyond native resolution magnifies the rendered tile.
Missing pyramid levels use an available ancestor
or compose available descendants, preserving north-up placement. Beyond the
coarsest rendered level, Leaflet composes a screen-sized set of overview tiles.
Overview framing uses base-region extents rather than the ocean padding of ancestors.

Tiles and static files carry `ETag`, `Last-Modified` and `Cache-Control: no-cache`
and answer conditional requests with 304, so a reload revalidates cheaply and a
tile the renderer replaced is picked up at once; responses are never compressed
(PNG already is) and the connection is kept alive. A 1024 px tile is about 2 MB,
so the development grid's overview loads about 20 MB over loopback.

The server binds only to loopback. It serves the demo pages from a fixed asset list,
`/api/demo` (public demo options), `/api/map` (a public tile catalog), `/api/regions` (label fields), recognized public tile filenames, the
configured ocean image and, under `/3d/`, the 3D tileset index and its content-addressed tiles. No directory listings, arbitrary output files, UUID
lookups, raw caches or configuration files are exposed. Requests open regular
files read-only with descriptor-relative traversal and no symlink following;
an atomic tile replacement does not change an already opened reader. There is
no renderer connection, output lease or write endpoint. Database credentials,
raw errors, region routes and private configuration are never sent to browsers.
This is local development tooling, outside the solution and published service.

## Verification

```sh
mise run test:demo
mise run test:demo:database  # Docker: owned, disposable pinned MySQL fixture
mise run test:demo:browser   # installed Google Chrome and the pinned .NET SDK
mise run test:demo:browser -- --sprites  # also build the application with the locked Halcyon packages
mise run test:demo:browser -- --only-3d  # just the 3D page checks, a few minutes on software WebGL
```

This uses Python's standard library and Node 20.12+ for the coordinate tests;
Node is only needed for tests, not the launcher. The checks exercise HTTP
read-only access, traversal/symlink/FIFO denial, tile discovery, refresh,
replacement-safe reads, filename overrides, vendor hashes, coordinate edges,
zoom inversion, north-up fallback composition and magnified cropping, ring/hidden-manifest
rules, conditional requests, ocean repeats, location URLs, live protocol
vectors, the read-only `3d/` routes and their headers, the 3D page's gesture arithmetic (grab-pan, zoom about a point, limits, keys, touch), the pinned CesiumJS fetch with its recorded hashes and licences, and the 2D pages without it. The browser task uses an owned Chrome profile and relay to exercise
both 2D viewers and their shared navigation, live activity and location links. A second Chrome with
software WebGL (SwiftShader) then opens a generated two-region tileset on the 3D page: the Leaflet to 3D to Leaflet location round trip,
both regions drawn in their colours, no failed request, the cache headers, the Google Maps gestures (real mouse, key and touch events: grab-pan with the point held under the cursor, right- and Ctrl-drag turn and tilt, Ctrl pressed and released mid-drag, held arrow keys turning, sliding and pitching, the tilt limits, wheel, pinch and double-click zoom toward the cursor, the compass and tilt buttons, the distance and terrain-clearance limits), and a one-second reload after the index is replaced and a
superseded tile deleted; then a two-level tileset whose leaf requests the test holds back, to check that the coarse parent draws first, that the
progress bar shows and its text and `aria-valuenow` are right, and that the leaves replace the parent and the bar clears and announces it. Set
`ANAX_DEMO_CHROME` to select a different Chrome executable. See
[ADR 0052](adr/0052-linked-2d-map-demos.md) for execution evidence.

The database test builds its helper in a disposable workspace and runs only an
owned MySQL container. It exercises SELECT-only grants, offline names, aggregate
counts, routed maturity, changed counts/ratings, legacy schemas and sanitized
failure. It does not mutate or restart the operator's grid services.
See [ADR 0042](adr/0042-demo-region-labels-and-mysql-reader.md) for this extension.

Leaflet is BSD-2-Clause. Its unmodified distribution, license, upstream URLs and
SHA-256 inventory live in [eng/map-demo/vendor/leaflet](../eng/map-demo/vendor/leaflet/).
Keep the license with any copy of the demo. The wrapper and synthetic sample
use the repository license. API references:
[Leaflet 1.9.4](https://leafletjs.com/reference-1.9.4.html) and
[CRS.Simple](https://leafletjs.com/examples/crs-simple/).
