# Local map demo

A small web server and three map pages for looking at a rendered map: two 2D maps and a 3D page. Use it to check your own render in a browser, to try
the live map with made-up activity, or as a starting point for a map page of your own.

**The map viewers here are demo grade.** Their code has not had a production review, so review and harden it before you serve it to a grid's users
([ADR 0071](adr/0071-best-effort-3d-tiles-compatibility.md)).

**To use it:** [start it](#start-it) · [choose the map to show](#choose-the-map-to-show) · [use the 2D maps](#use-the-2d-maps) ·
[region names and details](#region-names-and-details) · [Classic World Map](#classic-world-map) · [3D page](#3d-page) ·
[destinations and Firestorm](#destinations-and-firestorm) · [live activity](#live-activity)

**To publish or change it:** [public snapshot](#public-snapshot) · [how the 3D page draws](#how-the-3d-page-draws) ·
[3D output conventions](#3d-output-conventions) · [coordinates and what the server exposes](#coordinates-and-server-boundaries) ·
[tests](#verification)

## Start it

From the repository root:

```sh
mise run demo
```

Open the address it prints, normally `http://127.0.0.1:8765`. Stop it with Ctrl+C.

It starts in **Leaflet**, the main 2D map. **Demo viewers** switches to **Classic World Map**, a 2D map that keeps to what Firestorm's own world map
can do, and **3D** opens the [3D page](#3d-page). The links between them keep your place, your zoom and the destination you selected.

What it needs:

- Python 3.12 or later. That is all for the built-in sample map and for showing tiles without region names.
- The .NET SDK, to read [region names and details](#region-names-and-details) from the grid's database. At the first use the launcher builds a small
  program for this in `artifacts/demo-metadata`, which needs NuGet access or a filled package cache.
- A network connection the first time, to [fetch three.js and 3DTilesRendererJS](#threejs-and-3dtilesrendererjs) for the 3D page. Leaflet 1.9.4 is
  in the repository.

The launcher only reads the map folder. It never creates, changes or deletes application output.

## Choose the map to show

Without options, the launcher takes the first of these folders that exists, even if it is empty:

1. `./maptiles`
2. `$ANAX_DEV_ROOT/host/data/maps`, then `$ANAX_DEV_ROOT/container/data/maps`, where [`mise run dev`](developing.md) writes
3. `$ANAX_DEV_ROOT/host/maps`, then `$ANAX_DEV_ROOT/host/maptiles`, from older versions

`ANAX_DEV_ROOT` is `artifacts/dev` unless you set it. If none of the folders exists, you get a made-up sample map, clearly labeled as one.

To choose for yourself, put options after `--`:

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

| Option | Meaning |
|---|---|
| `--maps FOLDER` | The map folder: the renderer's `MapTilePath`. `ANAX_DEMO_MAP_ROOT` does the same |
| `--config FILE` | The Anaximander configuration, to read [region details](#region-names-and-details) from its database. `ANAX_CONFIG` does the same |
| `--no-database` | Do not read a database |
| `--sample` | Show the made-up sample map |
| `--sample-regions N` | The sample with 1 to 16,384 regions; 16 without this option |
| `--tile-name PATTERN` | Your `MapTileInfo.TileNameFormat`, without the extension. Default `map-{Z}-{X}-{Y}-objects` |
| `--ocean-name NAME` | Your `OceanTileName`, without the extension. Default `ocean` |
| `--port N` | Default 8765, or the next free port up to 8784 if that is taken; `0` takes any free port. The address is printed |
| `--host ADDRESS` | Serve on another address than `127.0.0.1`; see [what the server exposes](#coordinates-and-server-boundaries) first |
| `--grid-url URL`, `--title TEXT` | See [Destinations and Firestorm](#destinations-and-firestorm) |
| `--live`, `--relay-url URL`, `--sprites` | See [Live activity](#live-activity) |
| `--save-regions` | See [Saved region details](#saved-region-details) |
| `--credits FILE`, `--export FOLDER` and its options | See [Public snapshot](#public-snapshot) |

PNG and JPEG tiles are supported. Their names must have whole, unsigned grid coordinates that fit their zoom, and zoom 1 to 8. The pixel size may
differ from 256; a base tile always covers one region, 256 meters.

The sample repeats the same island. Every two seconds some of its regions change their status and user count, also in the search results, labels and
selected destination. An offline sample region hides its moving activity until it comes back. A large `--sample-regions` tries search, scrolling and
status updates at that size.

## Use the 2D maps

- **Move:** drag, or use the arrow keys when the map has the keyboard focus.
- **Zoom:** scroll, pinch, or press `+` and `-`. The point under the cursor stays where it is.
- **Find a region:** type its name, or `X, Y`, or pick it from the sidebar or the map. An exact name wins; otherwise the first match of the list is taken.
- **See everything:** **Fit all regions**.
- **Look again:** **Refresh** reads the map folder again and reloads the tiles, keeping the view. It does not tell the renderer to draw anything.

The switches for region boundaries, labels and live activity are saved in the browser and shared by the viewers on the same address. The footer shows
the cursor's grid and local coordinates and a scale in meters. On a small screen the sidebar becomes a horizontal list. In the list, Home, End and the
arrow keys move from row to row. A known image that cannot be loaded gives a message and is tried again; a place with no region shows ocean.

Region labels sit in the lower-left corner of their region:

```text
Harbor (offline)
(0 - PG)
1000, 1000
```

- The first line is the name. `(offline)` follows only when the region is known to be offline.
- The second line is the number of users and the rating: PG, Mature or Adult.
- A value that is not available shows as `—`, and a missing name as `Unknown region`. An unknown status never means offline, and an unknown count never
  means zero.

Labels appear at Leaflet zoom -1 and closer. Long names are cut at the region's width; the selection card shows the whole name. Leaflet also hatches
regions that are known to be offline, whatever the boundary and label switches say.

**How the zoom works.** Zoom is fractional (`zoomSnap: 0`). The demo handles the scroll wheel itself, because Leaflet's default jumped two levels per
notch. The zoom change is proportional to the scroll distance: `WHEEL_ZOOM_PER_PIXEL`, 0.004 level per pixel, so a 100 px notch is 0.4 of a level.
Line and page deltas (Firefox) are converted (3 lines are a notch), ctrl+wheel (a trackpad pinch) uses the larger `PINCH_ZOOM_PER_PIXEL`, and one
event never moves more than one level. A lone notch glides; a stream of small deltas is applied directly. The `+` and `-` buttons and keys step to the
next whole level, and touch pinch is Leaflet's. To change the feel, edit the constants in `eng/map-demo/coordinates.js`; a Node test checks the
conversion.

**How the list works.** It keeps only the visible rows and a few more in the page, so it stays fast with thousands of regions.

## Region names and details

Tiles carry no names. The launcher reads names, ratings, online status and user counts from the grid's MySQL database, if it has a configuration to
find it with:

1. `--config`, then `ANAX_CONFIG`.
2. `$ANAX_DEV_ROOT/config/Anaximander.toml`, but only when the launcher chose the map folder itself. With `--maps`, name the configuration too, so
   that the map and the grid belong together.

The usual `ANAX__Database__...` [overrides](configuration-and-lifecycle.md#override-a-setting) apply. Credentials stay on the server side; use the
MySqlConnector connection options, including TLS. The sample and `--no-database` read no database.

Without a database the map still works, and shows [details saved with the render](#saved-region-details) if there are any.

### When the details are missing

The read needs `dotnet`. `mise run demo` has it. If you start `python3 eng/demo.py` from a shell where `dotnet` is on the PATH only through mise, run
`mise exec -- python3 eng/demo.py ...` instead.

| The page says | Cause |
|---|---|
| "Region details unavailable: dotnet was not found, or the .NET metadata helper could not be built." | No `dotnet`, or the build failed. The console says how to run it |
| "Region details unavailable: the database could not be read. Check database configuration and refresh." | The database did not answer or refused. The console says so once |

Neither message names a path, a host or a driver error. The map images keep working.

### What is read

The queries run in read-only transactions and work with SELECT-only grants:

- **Names and places** come from membership in `estate_map` and registration in `regions`. On newer versions of Halcyon `region_definitions` keeps the
  names and places of offline regions.
- **Users** are counted from `agents` where `agentOnline <> 0`, grouped by `currentRegion`. Who they are, their sessions and their positions are never
  read. Offline regions report zero users.
- **Ratings** come from `regionsettings.maturity` in the region's own database (0 PG, 1 Mature, 2 Adult), found through `RegionRdbMapping` and `RdbHosts`
  and the configured partial connection. A missing setting gives an unknown rating. The registration's `access` value is not used instead.

This is what the database says, not a test whether a region can be reached: a stale registration or agent row misleads the demo as it misleads the
grid.

On older versions of Halcyon without `region_definitions`, an `estate_map` member with no `regions` row is an offline region whose place the database
does not know. Like the renderer, the demo then takes its `X,Y` from the previous render's `<maps>/by_uuid/<region id>` text file. The region is
listed, selectable and labeled `Unknown region (offline)`, with `(0 - rating)`, over its placeholder tile. If there is a definition after all, its
name is used. A member with no such file cannot be placed and is not shown. The file is opened read-only, must be a regular file of at most 64 bytes,
not a link, and must hold exactly `X,Y`. The id never leaves the launcher, and the folder is not served. Other offline details that such a database
lacks stay unknown.

The labels are refreshed every 15 seconds while the page is visible (`/api/regions`, with a five-second cache in the server). The pictures are loaded
again on **Refresh**. For moving people and objects see [Live activity](#live-activity).

The small program that reads the database uses only the Configuration project and the MySqlConnector package. It is not part of the solution and needs
no Halcyon library.

### Saved region details

Names and ratings are only in the database. To show a render when its grid is not running, or later, when names may have changed, save them beside the
render while the grid is up:

```sh
mise exec -- python3 eng/demo.py --save-regions --maps /path/to/render --config /path/to/Anaximander.toml \
  --grid-url http://127.0.0.1:8002/
```

This reads the database once and writes `regions.json` into the map folder, atomically (a failed read exits non-zero and leaves an existing file as it
was). With `--grid-url` it also asks the grid for its name, which the maps then show as their title (`--title TEXT` gives one by hand; a grid that
does not answer is a message, not a failure).

The file is a versioned document that holds only that name and each drawn region's position, name and rating, nothing about presence, identifiers or
the grid's addresses:

```json
{"format":1,"grid":"Pelican Grid","regions":[{"x":1000,"y":1000,"name":"Harbor","rating":"PG"}]}
```

Offline members with no location in the database are placed by the renderer's `by_uuid` lookup, as on the page, and only regions the render drew are
saved. The renderer never reads or writes this file, and the launcher serves and exports it nowhere (it is not a tile).

Where names come from, in order:

| | A live read works | `--config` given, read fails | no `--config`, or `--no-database` |
| --- | --- | --- | --- |
| Launcher | the database, with online state and users | the saved file, online state and users unknown (`null`), and a notice that the details are saved ones | the saved file, the same, or no details when there is no file |
| `--export` | the database (`--config` given) | **refused**: an export never falls back silently | the saved file, or positions only when there is none |

The file is checked strictly each time it is read: a regular file in the map folder (not a link), at most 16 MiB, exactly the keys above, whole-number
positions with no repeat, and names and ratings with no control, format, separator, surrogate, private-use or unassigned character (the rule the
publishing step uses).

The launcher ignores an invalid file with a warning; an export that would use it is refused. An export says which source it used.

## Ocean ring, ocean and tile size

With [environment rendering](configuration-and-lifecycle.md#region-environments) on, the renderer writes an **ocean ring**, real water tiles around
every region ([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)). They are ordinary tiles with ordinary names
(`map-1-1009-1000-objects.png`), listed by position in the hidden manifest `.anaximander.ocean-ring` in the tile folder.

The demo reads that manifest, only for its catalog, and treats the listed base tiles as ocean imagery: they are served and drawn like any tile but are
not regions, so they never appear in the sidebar, search, labels, region count, click selection or the overview extent.

A region the database knows at a listed position wins over a stale manifest line. A manifest the demo does not recognize (another version) hides
nothing and shows a notice; a missing one is normal (environments off).

The manifest itself is never served: any `.`-prefixed name, in the tile folder or anywhere else, is a 404.

**The far ocean.** The `ocean` image is a seamless tile that repeats every 256 m. Wherever no rendered tile covers a position (outside the ring and
the pyramid, or between pieces) the browser paints that image, one repeat per region, or its mean color when the repeats would be tiny; without an
ocean image a flat color is used. The map can be panned a bit beyond the regions' extent, and the layer has no tile bounds, so the far ocean
continues the ring without a visible step.

**Tile size.** The tile pixel size is measured from the first base tile. Native zoom follows it: 256 px stops at Leaflet zoom 0, 512 px at 1, 1024 px
at 2, so a 1024 px tile is shown at full resolution when magnified (up to two zoom levels past native, then scaled). Tile canvases use the screen's
pixel ratio up to 2. Decoded images are shared between map tiles through a small cache. Registered regions with no tile yet are listed (hatched
swatch), labeled, selectable and drawn as ocean.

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

**3D** (`/3d`) shows the ground, water, buildings and plants of the rendered grid in three dimensions, from the renderer's
[3D tiles](rendering.md#3d-tiles-terrain-and-water). It needs:

- `3d/tileset.json` in the map folder. The renderer writes it unless `[Tiles3D] Enabled` is off. The built-in sample has none, and the page says so.
- A browser with WebGL 2.

It has the 2D map's region list, bounds and labels. It shows no live activity yet.

### Controls

The mouse and touch controls follow Google Maps:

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

The tilt stops at straight down and just short of the horizon, the camera stays above the terrain, and zooming stops at 8 m and at about three times
the view that frames the whole tileset (at least 30 km). The camera's vertical field of view is 60 degrees.

The page opens on the same view as the 2D maps: the largest group of regions, straight down with north up. A few regions in a far corner of the grid
therefore do not leave it showing only ocean; zooming out still reaches everything. (The group is the regions within 16 of one another, `mainGroup` of
`destination.js`.)

Unlike Google Maps, the view does not glide on after a drag, `+` and `-` are half a level, no key moves sideways, and there is no two-finger tap to
zoom out. Google's help pages do not document right-drag, touch or trackpad gestures or tilt limits; see
[ADR 0059](adr/0059-3d-demo-page-with-cesiumjs.md), which chose the controls.

### Links, the address and reloads

**Between the maps.** Links to **Leaflet** and **Classic World Map** carry the pivot, a zoom that matches the 2D scale at the pivot (2^zoom CSS pixels
per meter) and any destination, and the 2D viewers' **3D** link carries theirs; heading and pitch are not part of a location.

A 2D location always opens in 3D **straight down with north up**, centered on the same point, with the ground at the 2D zoom's scale (2^zoom CSS
pixels per meter) for the 3D canvas's height and the camera's vertical field of view.

The pivot (the point the camera looks at and turns around) starts at a nominal 25 m (a 2D position has no height) and moves to the tileset's ground
there once its tiles are drawn.

Going back to 2D uses the 3D center and the zoom for the eye height (the distance to the ground at the screen's middle if tilted), so 2D, 3D, 2D with
no movement returns the same view.

`Home` returns to the first view, and `?preset=` and `?camera=` still win over the default view.

**The address follows the camera** ([ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md), amended). 400 ms after a move settles (a gesture, a
flight to a region or `anax3d.setView`), and after a reload restores the pose the tab kept, the page replaces its own history entry with the view's
fragment: the 2D viewers' `x`, `y` and `zoom`, the camera's pose (`z` the pivot's height in meters to 2 decimals, `heading` and `pitch` in degrees to
3) and the `destination`, so a reload or the address shared as a link opens the same view.

A fragment with all three pose keys in range is taken as it is (the pitch kept within its limits, the camera lifted over the ground once the tiles are
drawn); one with none (every 2D viewer's, and the 3D page's links to them, which carry no pose) starts as before.

The arrival view and the ground adjustment as tiles arrive leave the address as it was entered.

**A reload keeps the camera** ([ADR 0073](adr/0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md), amended). A 2D fragment carries only a
position, so the page also keeps the camera's full pose (pivot with its height, range, heading and pitch) in this tab's `sessionStorage` (never
shared, never sent), saved when the view settles and when the page is hidden.

A **reload**, or a **back or forward step** that loads the page again, restores it when the fragment the page was entered with is the one it was saved
under; so does a link from a 2D viewer whose fragment is exactly the one the 3D page's own links carry for that pose (3D, 2D without moving, 3D).

Everything else without the pose in its fragment starts fresh, straight down as above: a new tab, a 2D link pasted into the tab (a plain navigation),
a 2D viewer moved to another place, a preset or `?camera=`.

A stored pose is never trusted: a malformed or old entry is ignored, and the pitch, range and ground clearance are limited as for any view.

A page restored whole from the browser's back-forward cache is already live and keeps what it had.

### Directory, bounds and labels

The page has Leaflet's sidebar with the list of regions, and can draw each region's bounds and a name tag above it.

**Directory.** The count, the list, **Refresh** and one search box: a name (case and spaces ignored, a part of the name matches) or `X, Y` (a part of
the coordinates matches too), as in Leaflet.

Enter picks the region at `X, Y`, else the region with exactly that name, else the first match, and says "No region at these coordinates." or "No
region matches." There is no separate Region X, Y box. The list takes Home, End and the arrow keys.

Choosing a region (a click, Enter on a row, or Enter in the search box) **flies** to it in half a second and makes it the destination the links to the
other viewers carry (`destination=<x>,<y>,128,128,128`, as in Leaflet): the region's 256 m square is fitted into the canvas with the viewers' padding
at most at zoom 1 (two pixels a meter), **keeping the current heading and pitch**, with the pivot at the ground height under the region's center (the
page re-anchors on the ground once it settles).

The destination is not kept across a reload; the camera pose is.

Refresh rescans the catalog and checks the tileset index at once. `?regions=SECONDS` (1 to 600, default 15) sets how often the page asks
`/api/regions`.

**Bounds.** Each region in the 64 nearest the pivot is drawn as the four vertical faces of its box, **sides only, no top**, as mostly transparent
diagonal hatching: 45 degree lines 4 m apart and 0.5 m wide in the face's own meters, light (`#f2f3d4`, Leaflet's boundary color) at alpha 0.2,
antialiased, and a flat alpha of 0.06 once a stripe period is under 3 px, so they neither shimmer nor vanish at a distance.

A face two regions share is drawn once. A face runs from the lower of the walls' floor (the ocean's height less the fade depth) and the region's
`floor` to the top of the region tile's bounding box, at least 30 m above its water.

The destination's faces are amber (`#f1bd78`, Leaflet's destination rectangle).

They are scene geometry drawn **after** the haze and the water pass, straight onto the canvas: the shader reads the nearer of the opaque depth and the
water's and hides what lies behind it, so terrain, structures and water hide them; they are not fogged, tinted or refracted (they stay legible at a
distance) and they write no depth, so picking and the haze do not see them.

Seen from straight above a face is edge-on, so tilt the view to see the bounds.

**Labels.** One tag per region of the 64 nearest the pivot: a rounded, translucent dark box with light text, the name (with "(offline)" for a region
known to be offline) over its `x, y · (users - rating)` (the unavailable-value rules of the 2D labels apply), with a short pointer, floating 12 m
above the region's highest point at its center, in the manner of a viewer's avatar name tags (designed here; no viewer code or art was used).

The tags are DOM elements over the canvas and below the page's controls, projected every frame at a constant CSS size, so the haze, the water and the
refraction cannot touch them.

Structures and water do not hide a tag (as name tags show through), but **terrain does**: a tag whose anchor lies behind a hill or ridge nearer the
camera is hidden, tested by a line of sight over height grids of the drawn terrain tiles (no depth read), re-tested at most every 100 ms while the
view or the tiles change, with a 3 m dead band so a ridge's edge does not make it flicker.

A tag is also hidden when it would overlap one already shown (nearest first, 4 px apart; a tag hidden by terrain blocks none), is behind the camera or
off the canvas, or is beyond 3 km; it is opaque to 1.5 km and fades linearly to nothing at 3 km. Every tag fades in and out over 150 ms.

They follow the metadata poll (a region going offline, its users and rating, a new name). The labels are decorative (`aria-hidden`); the directory
carries the same text.

**Layer switches.** *Region boundaries* and *Region labels* in the sidebar are the keys `anaximander.demo.layer.grid` and
`anaximander.demo.layer.labels` of Leaflet's switches, in `localStorage`: a switch changed on one page shows on the others served from the same
address, and in the page's other tabs (the `storage` event; a page restored from the back-forward cache re-reads them).

`/3d?bounds=off` and `/3d?labels=off` pin an overlay off whatever its switch says (the fidelity capture uses them), and `anax3d.setBounds(on)` and
`anax3d.setLabels(on)` do so at run time; an overlay draws only when its switch, the URL and the API all allow it.

`anax3d.bounds` reports `on`, `requested`, `faces` (`{edge, horizontal, x0, y0, x1, y1, bottom, top, selected}`) and `inspect()` (the GPU triangles:
how many, how many are not vertical, the box they span);

`anax3d.labels` reports `requested`, `candidates`, `shown` (`{key, left, top, opacity}`) and `hidden` (`{key, reason}`, the reason one of `behind`,
`far`, `off-screen`, `occluded`, `overlap`, `limit`; `clearances` gives each tested tag's lowest sight-line height above the terrain in meters,
negative where terrain hides it); `anax3d.directory` reports the region count and the destination.

Each tag is a `.region-tag[data-key="x,y"]` that is `.shown` or carries `data-hidden=<reason>` (it stays visible for the 150 ms of its fade-out).

**Where the data comes from.** Both overlays come from `/api/map` and `/api/regions` and the tileset index (the tops of the region leaves' bounding
boxes) and the look file's `floor` and `water`; nothing new is read from the tileset (see **3D output conventions**: a generic client has no such
overlays).

**In the code.** The sidebar (320 px, the same markup and style as Leaflet's) and the three features come from shared modules: `region-directory.js`
(the `/api/map` catalog, the search index and the Enter rule, the 15 s `/api/regions` poll), `region-list.js` (the virtual list) and
`layer-settings.js` (the switches). Leaflet and Classic use the same ones.

### Address options

These go after `/3d?`, joined with `&`. The sections named have the details.

| Option | Effect |
|---|---|
| `preset=NAME`, `camera=...` | Start at a recorded or given camera position; see [camera presets](#camera-presets) |
| `bounds=off`, `labels=off` | Hide the bounds or the name tags; see [Directory, bounds and labels](#directory-bounds-and-labels) |
| `regions=SECONDS` | How often to ask for region status, 1 to 600; default 15 |
| `reload=SECONDS` | How often to check for new tiles, 1 to 600; default 60; see [new tiles](#new-tiles-while-the-page-is-open) |
| `tileBudget=MIB` | Memory for tiles; see [memory budget](#memory-budget) |
| `load=lean` | Load only the finest tiles in view; see [loading](#loading) |
| `reflections=best`, `full`, `reduced` or `off` | Fix the quality of [reflections](#reflections), which otherwise follows the speed of your computer |
| `caustics=layers`, `fine`, `procedural` or `off` | Fix the quality of the [light patterns](#caustics-on-the-bed) under water |
| `refraction=off`, `refractionPlanes=1` | How the view bends in [water](#water) |
| `water=off`, `nosun` or `hidden` | Flat water, water without the sun's sparkle, or no region water; see [Water](#water) |
| `ocean=off` | No [ocean](#ocean) |
| `aerial=off` | No [haze and sky](#aerial-perspective-and-sky) |
| `strata=off` | Plain [walls under the region edges](#skirts), without rock layers |
| `plantLight=off` | Plants without their baked light ([ADR 0082](adr/0082-linden-plants-lit-by-per-instance-light-grids.md)) |
| `depth=standard` | The ordinary [depth buffer](#depth) |
| `stats`, `stats=N` | A small [frame time readout](#frame-statistics-and-measuring-the-3d-page) |

### Loading

The first view is placed from the index alone, before any tile is fetched, so the coarse parent tiles draw as soon as they arrive and finer tiles
replace them as they load (the parent is loaded with its leaves and their siblings, in or out of view, since a tile gives way only to all its
children; `?load=lean` loads the finest tiles in view alone).

A **progress bar** at the bottom of the map shows what is outstanding ("Loading 3D tiles: 4 done, 3 requested, 1 decoding"; the fill is done over
everything asked for so far, so a closer view lowers it again) and hides about half a second after the last tile arrives.

Before the first tile it says what the page is waiting for: the engine, then the tileset index, then the tiles.

It is a `role="progressbar"` with the same text as its accessible value; a visually hidden status announces only that loading began and ended.

`<body>` carries `data-tiles-pending`, `data-tiles-processing`, `data-tiles-busy`, `data-initial-tiles-loaded`, `data-all-tiles-loaded`,
`data-programs-busy`, `data-tileset-revision` and `data-tileset-reloads` for tests and measurements.

**The page keeps drawing while it loads** ([ADR 0095](adr/0095-the-3d-page-keeps-drawing-while-it-loads.md)). A first visit compiles some three dozen
shader programs, the largest for seconds each. The page makes them in the background (`view3d-programs.js`) and draws what it drew until they are
ready:

- a tile takes its parent's place only when its materials' programs are made and its pictures are on the card (`view3d-pictures.js`: decoded as
  bitmaps away from the page's thread, copied in strips of 2 MiB for at most 6 ms a frame, and let go; KTX2 pictures by two workers into the card's
  own blocks, copied the same way, see [KTX2 pictures](#ktx2-pictures));
- until the water's programs are ready, the tiles' own flat water and a flat ocean show, as with `/3d?water=off`;
- a change of reflection tier waits for its programs, which are made one at a time while the page rests.

`data-all-tiles-loaded` is `true` only when none of this is under way that would still change the picture, so a test or a screenshot can wait for it
alone; `data-programs-busy` and `anax3d.stats.compiling` tell compiling from loading.

`anax3d.stats` also has `programsMaking`, `programsHeld`, `programsMissed` (programs a draw had to compile itself: 0 unless something was not
foreseen), `picturesPending` and `picturesUploaded`.

The switches of `anax3d` (`setWater`, `setCaustics`, `setReflections`, ...) are drawn by the next frame, whatever it has to compile.

After a lost WebGL context the page makes its programs and loads its tileset again.

### Memory budget

**A view's tiles are held to a memory budget** (`view3d-budget.js`, [ADR 0073](adr/0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md), amended
2026-12-21).

A view that needs more is drawn with less detail everywhere, never with holes: the page asks for a larger screen-space error, then for a shallower
tree, until what the view wants fits, and for more again once the camera rests or there is plenty of room. The root's children, which cover the whole
grid, load first and are never refused.

The budget counts textures (as uploaded, with their mip levels) and geometry:

| Device | Budget | Why |
| --- | --- | --- |
| Phone or tablet (the main input is a finger) | 410 MiB (0.4 GiB) | A phone's browser ends a page that takes too much; this is the library's own limit, so whatever fitted before still does |
| Desktop that reports its memory (`navigator.deviceMemory`: Chrome, Edge) | 3/16 of it, from 410 to 1,536 MiB | 4 GB gives 768 MiB, 8 GB or more 1,536 MiB |
| Other desktops (Firefox, Safari) | 1,280 MiB | Holds a tilted view of the showcase at full detail |

`/3d?tileBudget=MIB` pins it (fractions allowed).

`anax3d.stats` reports `detail` (`full`, or `reduced` while the budget holds the view below its usual detail), `errorTarget` (8 pixels at full detail)
and `maxDepth` (null but at the last resort), `tileBytes` (what the tiles held weigh), `tileBudget` (bytes), `tileBudgetSource` (`url`, `touch`,
`memory` or `desktop`) and `refused` (tiles the view wants and the cache has no room for; none once the view has settled).

`data-all-tiles-loaded` is `true` only when nothing is refused and no finer detail is still to be tried, so with `data-tiles-detail` `reduced` it
means every tile of the reduced view; the status line under the map and the hidden status say so too.

While a changed index loads, the old tileset and the new one each have the budget, so the page may hold twice as much until it changes over (a static
snapshot never does).

### New tiles while the page is open

The page rebuilds its tileset from `tileset.json` every 60 seconds (`/3d?reload=SECONDS`, 1 to 600, to try it faster), so a long-lived page never asks
for a tile that [`[Tiles3D] RetainHours`](configuration-reference.md) has removed. Unchanged indexes cost one conditional request.

A rebuild keeps the old tileset on screen until the new one has its root loaded and its queue has been quiet for 300 ms (at most 30 seconds); the
first load never waits like that.

The footer counts loaded and failed tiles.

### Camera presets

`/3d?preset=NAME` or `/3d?camera=regionX,regionY,localX,localY,z,heading,pitchDown[,fov]` puts the camera at a recorded eye (region-local meters,
heading clockwise from north, pitch below the horizon, vertical field of view 60 degrees by default) once the first view is placed, so the same views
can be shot before and after each change to terrain and water and matched in Firestorm.

The table is [view3d-presets.js](../eng/map-demo/view3d-presets.js), hooked in by `view3d-presets-page.js` through
[`window.anax3d`](#extend-the-page); [fidelity-capture.md](fidelity-capture.md) lists the presets and how to take the Firestorm shots, and
`eng/fidelity/` measures them.

### How the 3D page draws

From here to [3D output conventions](#3d-output-conventions) is for people who change the page or write another viewer. The page uses three.js and
3DTilesRendererJS ([ADR 0073](adr/0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md), which replaced the CesiumJS page of
[ADR 0059](adr/0059-3d-demo-page-with-cesiumjs.md) in part). The tiles are unlit, with the map's lighting baked in
([ADR 0058](adr/0058-terrain-and-water-3d-tiles.md)). The page draws what the tiles carry, except the ocean, which it draws itself.

Paths, floors and other surfaces within 0.25 m of the ground are part of the terrain's picture, not structures
([ADR 0097](adr/0097-ground-hugging-surfaces-painted-into-the-ground.md)), so walls under a region's edge take their color there and the water shows
them in its bed.

The modules, in `eng/map-demo/`. The ones marked "engine-free" do not use three.js, so that Node tests can check them:

| Module | Does |
|---|---|
| `view3d-app.js` | The shell; loads `view3d-page.js` |
| `view3d-page.js` | The page |
| `view3d-logic.js`, `view3d-presets.js` | Arithmetic of the views, and the presets (engine-free) |
| `view3d-engine.js` | Renderer, depth, picking |
| `view3d-tiles.js` | Tileset and model preparation |
| `view3d-multicontent.js` | The multi-contents plugin; see [3D output conventions](#3d-output-conventions) |
| `view3d-input.js` | Gestures |
| `view3d-aerial.js`, `view3d-haze.js`, `view3d-aerial-glsl.js` | Haze and sky: the arithmetic (engine-free), the pass, and its GLSL (engine-free) |
| `view3d-water.js`, `view3d-water-pass.js`, `view3d-water-glsl.js` | Water: the arithmetic (engine-free), the pass, and its GLSL (engine-free) |
| `view3d-water-ray.js` | The path of a view ray in and out of water (engine-free) |
| `view3d-ocean-sides.js` | The ocean's open sides around regions that lie below it (engine-free) |
| `view3d-caustics.js` | The bed caustics' photon patterns and tiers (engine-free; tested against a photon count) |
| `view3d-structure-caustics.js` | Caustics on structures and plants: patches their materials with the same GLSL |
| `view3d-ocean.js`, `view3d-ocean-looks.js` | The ocean's arithmetic, node rule and controller (golden vectors), and its water look near land (engine-free) |
| `view3d-skirt.js`, `view3d-skirt-glsl.js` | The skirt material: the arithmetic (engine-free, golden vectors) and its GLSL |
| `view3d-wall.js` | The walls under every terrain tile: border detection, wall building, the fade-depth rule (engine-free, golden vectors) |

### Aerial perspective and sky

Decided in [ADR 0064](adr/0064-aerial-perspective-sky-and-display-step-in-3d.md), on three.js by
[ADR 0073](adr/0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md).

The look file is read, and the page's last pass draws the haze and the sky from it: the display step is undone, the view ray's exact length inside
each region's and parcel cell's fog box (and the void's, with its water plane, when the index names an ocean) gives the transmittance and in-scatter,
the sky comes from the look file's grid-wide sky table where nothing was drawn, and the result is displayed again.

The depth it reads is the opaque target's, decoded with this frame's near and far (reversed or standard buffer alike).

The pass is `view3d-haze.js` over the GLSL of `view3d-aerial-glsl.js`, which is `view3d-aerial.js` line for line; the browser checks compare drawn
pixels with that reference.

`/3d?aerial=off` leaves the pass out (the flat page background shows where nothing is drawn), and `anax3d.setAerial(true | false | mode)` does the
same at run time; `anax3d.aerial` reports `file`, `looks`, `regions`, `dropped`, `ocean`, `on` (the pass is drawing), `requested` and `mode`.

The diagnostic modes, for tests: `'sky'` (no haze: the drawn color, or the sky where nothing was drawn), `'mask'` (red 255 where something was drawn
with log2 of its distance in green and blue, 128 for sky seen through a fog box, 0 for clear sky) and `'haze'` (the haze terms: transmittance in red,
in-scatter in green and blue).

With the water pass on, the haze reads the water pass's color and ends at the nearer of the opaque depth and the water's; the ocean the page draws is
part of that water (see [Ocean](#ocean)).

### Skirts

Decided in [ADR 0077](adr/0077-skirts-built-by-the-page.md): built by the page; [ADR 0075](adr/0075-skirts-drawn-by-the-page.md): their material.

A skirt is the wall under the edge of a terrain tile. As each tile's terrain is parsed the page finds the **border of the terrain mesh**
(`view3d-wall.js` `borderLoops`: every edge that one triangle uses, so the tile's own edge, region or parent, plus the edge of any hole a parent has
where a child region is missing) and drops a wall from every border vertex, in order along each loop, with one top and one bottom vertex per border
vertex (shared by the two walls that meet there, so walls close at corners), wound outward and drawn single-sided.

The walls hide the cracks between levels of detail and the paper edge beside the void.

**One depth for every wall:** the bottom is the ocean's `height` less the **fade depth**, the vertical depth at which the water's transmittance
straight down, `0.98 ** (l * kd)`, falls below 1/255, rounded up to the next 10 m (and capped at 1000 m for a look with almost no absorption); `kd` is
`2 ** (thick / 128 - 24)` from the `thick` of the grid default look's water in the look file (the void's look).

On the development grid `thick` is 3200, `kd` 2, `l` 137.1 m, the fade depth 140 m and every wall hangs to -120 m. With no water look or no ocean
height the bottom is 0 m.

Where a border vertex is already at or below the bottom it has no wall, and an edge that climbs through the bottom gets a triangle that ends where it
crosses it.

The vertices carry the border vertex's own terrain UV and, per vertex, `_anaxskirt`, the depth in meters below the column's top (0 at the top;
computed on the page).

The **terrain** is the first mesh (the glb's first primitive) of a tile's first content, when nothing marks it as water, a pane or the ocean;
structures and the ocean's nodes get no walls.

**The server no longer ships skirts** ([ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md)): the page's walls are the only ones. Output
made before ADR 0078 still carries a skirt primitive, which the page recognizes by the vertex attribute `_ANAXSKIRT` (lower-cased by the loader) and
removes from the tile's scene before the renderer records the tile's resources (it is never uploaded or drawn), counting it in `anax3d.skirts.dropped`
(0 on current output).

The walls' geometry and material belong to the tile (they are made in the renderer's model hook, so the renderer disposes them with the tile).

The material is [ADR 0075](adr/0075-skirts-drawn-by-the-page.md)'s, unchanged, with the page's own unlit, single-sided shader, in the opaque pass, so
the haze pass hazes it like any surface, the water pass sees it, the per-plane passes clip it (`u_clip`) and the depth readback behind picking sees
it.

Per pixel it reads the tile's drape at the edge coordinate from a mip `MIP_BIAS` (4.5) levels coarser than the screen would pick (never coarser than
level 6), so a texel is a few meters of the edge, with no per-texel stripes; multiplies it by `1 - 0.65 * min(depth, 20 m) / 20 m` (the rule of ADR
0074, in display values); and multiplies that by the **strata**, a lightness factor of the grid position alone (wavy layers from a few tenths of a
meter to a few meters thick, plus fine grain, at most plus or minus 12 %; periodic over 1024 m, so continuous across tile and region seams).

`/3d?strata=off` or `anax3d.setStrata(false)` draws the plain edge color and gradient (`anax3d.strata` reports it).

`anax3d.skirts` reports `bottom` (the wall bottom, meters), `built` (walls made), `triangles`, `dropped` (server skirts left out), `sides` (tiles with an open side of the [ocean](#ocean)) and `boxesLowered`.

Every node's bounding box, and a content's own box, is lowered to the wall bottom as the renderer reads the node (`wallBoxPlugin`), so a coastal tile
is not culled while its walls are in view: the server's boxes start at the surface once it ships no skirts.

A terrain whose material has no picture (a test fixture) gets a single-sided copy of its own material for its walls.

`view3d-skirt.test.js` and `view3d-wall.test.js` pin the arithmetic and the geometry with golden vectors; `--only-3d` compares drawn pixels with the
reference, checks the walls' geometry on a fixture (on the border, at the bottom and nowhere deeper, outward, one parent and its leaves), draws a
cliff between two levels with no crack, and that the GL memory returns to its baseline after the tileset is rebuilt.

### Water

Decided in [ADR 0068](adr/0068-view-dependent-demo-water-over-a-baked-fallback.md), drawn by the page as
[ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md) says.

Region water surfaces (`_ANAXWATER` 1) and side panes (`_ANAXPANE`) leave the opaque pass for a pass of their own (`view3d-water-pass.js`, GLSL in
`view3d-water-glsl.js`): it draws over a copy of the opaque color, with the opaque depth (pushed back by 2 cm or 2e-4 of the distance, and on the
24-bit buffer at least two of its depth steps) as its depth, and reads what was drawn behind.

The fog runs along the view ray through the region columns to what was drawn or, for a climbing ray (a pane seen from below the surface), to the
water's top plane, where it leaves into the air and what is beyond (or the sky along the ray) shows (with refraction off; with it on, see the second
bend below); a ray that reaches nothing (the void through the water) is infinitely deep and shows the water's own color.

**Refraction is on by default** (`?refraction=off` or `anax3d.setRefraction(false)` draws the unbent ray): the view ray is **bent by Snell's law**
(`IOR` 1.333) at the surface's leaned wave normal (half the glint's slope) or at a pane's face and **traced against the tile's bed** (the water's top
less the property texture's depth, in the range the tile states, 64 m where it states none; 16 quadratically spaced steps, more over a deeper range,
and 5 bisections), whose color is read from the tile's drape at the hit, so the bed shows even where the camera cannot see it.

**Submerged structures** are traced with the bed, the nearer hit winning: per water plane in view (at most 3, nearest first) the page draws the tiles'
structure meshes (every mesh that is not terrain, water, a pane or a skirt; camera layer 2) straight down from the plane and straight up from 80 m
under it (from 16 m under the deepest range its tiles state, where that is deeper) into a **structure field** (`view3d-field.js`): per texel the
color seen from above and the top and bottom heights under the plane, a post standing out of the water cut at the plane.

What the plane cuts is asked at each texel: a solid must be open at the plane from below and from above, which a third pass, looking up from the
plane, tells (drawn only where a build crosses the plane); an open or inside-out piece under the water keeps its own height
([ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md), amended 2026-12-22).

A texel holds **up to two solids**, with the tallest stretch of open water of its column between them, each with its top, bottom and color, so a ray
passes between a fish and the coral under it: a draw that counts, at 15 heights of each column, how many solids hold it finds the water, and the
structures are drawn once more down and up from there. A third solid is one with its nearer neighbor; where the opaque depth shows that the eye sees
through such a solid, the ray goes on, and where it cannot say (hidden, or off the screen) only the solid's outer end is kept.

While the camera moves in frames over 100 ms at the reflection ladder's lowest tier the field holds one solid a texel (`anax3d.refraction.solids`; a
pinned tier keeps 2).

Two squares of 1024 texels: a fine one around the eye (its texel about two pixels' footprint at the eye's height over the plane) and a coarse one over
the plane's water in view; texels are powers of two of meters on whole texels, so nothing shimmers as the camera moves.

A hit through a column's top takes its color, through a side the color shaded by the side's facing.

Structures are not found from the screen's depth, so they keep their shape behind occluders and off the screen (`anax3d.refraction.fields`,
`structures`, `stats.structureFields`; `anax3d.readStructureField(height)` reads a field back for checks).

Where a ray goes on is the same for a region's surface, raised water, its panes and the ocean
([ADR 0101](adr/0101-a-ray-in-water-ends-at-what-is-there.md); `waterRay`, in the shader `followRay`): it **ends only at something that exists**, the
ground, the cliff under a region's edge, a structure or a plant, or at nothing, which shows the water's deep color.

Past the tile's edge it is marched through what the opaque pass drew, through every column whose water it enters (a neighbor's, the ocean's; a step
of up to 0.25 m between them is none), as far as the water lets anything through.

At an open side it is bent into the air, or reflected whole beyond the critical angle and traced on in the water (up to three legs there). In the air
it meets what the opaque pass drew, else the next water below (drawn as flat water, over what is drawn under it), else the sky.

The march knows only what the camera sees: a first leg that goes behind something or off the screen on its way into a region shows the unbent ray's
pixel, any other the deep color, or in the air the water or sky ahead.

A tile that states no range but has a saturated depth code (a bed deeper than 64 m, written before ranges were stated) has a bed of unknown depth: the
unbent ray is drawn there, as with refraction off, until the region is drawn again.

Where the ray reaches the top plane from below it is bent again into the air or totally reflected back into the water. Where it leaves the water into
the air (through the top or a pane), the leg beyond is hazed from there as the haze pass would haze it.

The ocean has nothing under it but what stands at a region's edge, and **bends** as a region's water does, marching only where the bent ray gets as
far as a region before the depth at which nothing stands. `?refractionPlanes=1` draws its clipped refraction source instead (`view3d-planes.js`, the
opaque scene drawn again with a clip plane at its height) and marches that (`anax3d.refraction`, `stats.refractionPlanes`).

The surface keeps the waves, sky reflection and glint of ADR 0068. A pane is a flat interface with no waves: the bent path's fog over what is behind
(nearly clear for a sliver, the deep color for a long path or nothing behind; never black), the air-water Fresnel reflection of the sky (2 % straight
on, rising at grazing), a faint sun specular and a thin meniscus line along its top edge.

`view3d-water.js` holds the arithmetic (`traceBed`, `traceField`, `shadeOverScene`) with golden vectors from `WaterView`, and `view3d-water-ray.js`
the path; `--only-3d` compares drawn pixels with them.

`/3d?water=off` or `anax3d.setWater(false)` draws the tiles' own flat water color and flat panes (ADR 0078).

`anax3d.setWater('terms')` draws the diagnostic (red the path / 64 m, 1 for nothing behind; green the property depth / 64 m; blue the lit share);
`anax3d.setWater('glint')` the glitter (red its brightest channel, 1 at 1 and over; green the lit share; blue how far the lobe was widened, 1 -
shipped alpha / widened alpha).

The glitter reads every water's waves with the open sea's share of their slope (`GLINT_SLOPE`, the coast fade's floor), so the sun's bloom is the open
ocean's compact disc near land and on region water too, and its widened lobe carries the light of the sharp, clamped one (`glitter`).

`/3d?water=nosun` or `anax3d.setWater('nosun')` draws the water with the sun's specular off (glitter and pane glint), for measurement only:
`measure-3d.mjs --seam` uses it (the 2D tile still bakes its own straight-down glitter).

`/3d?water=hidden` or `anax3d.setWater('hidden')` draws no region water and no panes at all, so what is under them is in plain sight, without fog,
bending or tint but lit as it was baked (black where neither sun nor lamp reaches); the ocean stays. It is for looking into a deep region.

`anax3d.water` reports `normalMap`, `on` (the pass is drawing: it needs the look file's water values and the normal map), `requested`, `mode`,
`values`, `meshes` and `glintVariance` (the slope variance each mip level of the loaded normal map averages away).

### Caustics on the bed

Decided in [ADR 0087](adr/0087-underwater-sunlight.md).

Caustics are the light patterns that waves focus on the bed. Where the bent view ray hits a tile's bed (a surface's or a pane's), the bed's light is
scaled in linear light by `1 + (k' - 1) f`: `f` is the bed's sun share the bake wrote as the property `sun` (the share of the bed's luminance the sun
adds; 0 in shadow, so a shadow carries no caustic), `k` the waves' focusing of the sun at the bed (mean 1), and `k' = 1 + (k - 1) 0.98^(kd L_s)` faded
by the share of the sunlight that reaches the bed unscattered.

`k` is read from per-layer photon patterns (`view3d-caustics.js`): when the normal map loads, the page traces the sun of the camera's region's look
through each of the three wave layers alone (exact Snell, the look's lean) down to five depth slices about that layer's focal depth, splats the
photons into a tileable image per layer and slice, blurred by the refracted sun disc and mip-mapped, and puts them (two slices a texel, 16 bits each)
as extra layers of one texture array with the normal map, so the shaders keep their sampler count; nothing is shipped.

The trace runs in a worker after the map loads (`view3d-caustics-trace.js`; on the page in slices of 6 ms where no worker starts;
`anax3d.caustics.worker` says which), and no caustics are drawn until it is done.

At a bed hit the shader reads each layer where the sun's ray crossed the surface (through the surface's own warp), blends the two slices about the
depth (scaled to the bed's own look's refraction and lean), reads coarser layers no finer than the finer layers' deflection spreads them, washes finer
layers past a coarser layer's focus, and multiplies the layers; the mip level follows the footprint, so lines stay while they span a pixel or two and
then average to 1.

The tier follows the reflection ladder: `best` and `full` draw every layer (`layers`), `reduced` the finest layer alone (`fine`), `off` procedural
ridge lines (one octave per layer in its own coordinates, no read: `procedural`).

`/3d?caustics=layers|fine|procedural` or `anax3d.setCaustics(<tier>)` pins a tier (`auto`, `true` or `on` follows the ladder again);
`/3d?caustics=off` or `anax3d.setCaustics(false)` draws the water exactly as before the bed caustics (the 2D normal map and the shader without
`CAUSTICS`).

`anax3d.setWater('caustic')` draws the diagnostic (red `k' / 4`, green `f`, blue the fade; (0.25, 0, 0) where no bed is hit).

`anax3d.caustics` reports `on`, `tier`, `requested`, `ladder` (the reflection tier followed), `layer` (the patterns are traced), `buildMs`, `trace`
(the look's sun and lean they were traced for) and, read back from the water target's alpha (253 a bed hit, 254 other region water: nothing else reads
it), `water`, `bed` and `bedShare`, the share of the drawn region water with a bed hit (slow; for checks).

### Caustics on structures and plants

Decided in [ADR 0087](adr/0087-underwater-sunlight.md).

A structure texel or plant sample under its region's water takes the bed's gain on its own sun share: `1 + (k' - 1) f`, on its tops and its sun-facing
sides alike (a side turned from the sun has `f` 0 and takes none; there is no extra facing weight).

`f` is the structure's baked sun page, a gray PNG beside each submerged page of its glb named by an `EXT_structural_metadata` property texture (class
`structure`, property `sun`, channel 0; a content with no submerged texel has no such page and no extension), or, for a submerged plant (the `_WATER`
tint), the share `1 - Y(sky) / Y(sun and sky)` of its light split.

`k` is read where the fragment's refracted sun ray meets the surface, `x_s = p + l_r (h - p_z) / l_{r,z}` at depth `h - p_z`, by the water shader's
own function (shared GLSL, `CAUSTIC_GAIN_GLSL`), faded by `0.98^(kd L_s)` and applied in linear light through the look's display step, at the water
pass's tier (`layers`, `fine`, `procedural`, off: `?caustics=`, `anax3d.setCaustics`).

`view3d-structure-caustics.js` patches only the structure materials that carry a sun page and the plant materials with the tint, and only while a tier
is drawn; with `?caustics=off` every program is what it was.

A submerged top seen through the water is drawn by the structure field's top pass, which applies the gain with the same GLSL at the field's texel (no
channel is added to the field and the water shader is untouched); a side takes the color the opaque pass drew, which has the gain from the patch.

`anax3d.caustics.structures` reports `structures` and `plants` (materials patched so far) and `live`.

### Reflections

Decided in [ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md), amended.

What stands above the water (terrain, structures) appears in it and hides the sky behind it: the page draws the opaque scene again from the eye
mirrored about each water plane in view, keeping only what lies above the plane (`view3d-planes.js` with `keep: 'above'`), and the water shader reads
that mirror along the reflected ray about the wave normal (one reprojection step through the mirror's depth), weighted by the same Fresnel term as the
sky, in place of the sky where the mirror has content.

The reflected stretch is hazed by the water's look; a pane reads the mirror for the direction alone where its reflected ray climbs, else the sky.

Planes: the ocean first, then the most prominent other water height (by its share of the view); regions at further heights reflect the sky.

**Quality ladder** (`view3d-reflect.js`): `best` (full-resolution mirrors, ocean and one other height), `full` (half resolution), `reduced` (quarter
resolution, the ocean alone) and `off` (the sky alone).

Unpinned, the page starts at `off` and chooses from the measured interval between drawn frames: down a tier after 3 frames in a row slower than 33.3
ms (also while the camera moves), up a tier only once the camera has been still for 500 ms and 4 fresh frames average under 20 ms; a tier that failed
is tried again after 2 s, doubling to 64 s, so it never flickers. Frames in which the page loaded something are not measured, and a new tier is drawn
once its shader programs are ready (`anax3d.reflections.preparing` names it until then).

`/3d?reflections=best|full|reduced|off` or `anax3d.setReflections(tier)` pins a tier (`'auto'` or `null` unpins); `anax3d.reflections` reports `tier`,
`pinned`, `planes` (the planes ranked last frame), `drawn`, `shares`, `scale`, `frameMs` and `costs`; `stats.mirrorPlanes` counts the mirrors drawn.

`anax3d.setWater('mirror')` draws the diagnostic (red the mirror's share in the reflection, green the reflected stretch / 256 m, blue the plane's
share of the mirror). The mirror's render targets are released whenever the tier is `off`.

**Reflected haze.** The reflection and the reflected sky are hazed over the reflected leg, from the water to what it reflects, by the same walk
through the region columns and fog boxes as the haze pass (which hazes the eye's leg to the water), so a far shore fades and a fog box between the
water and what it reflects fogs it; with the haze off (`?aerial=off` or a haze diagnostic) the leg is not hazed.

On `best` and `full` the panes (the open sides of raised water, not the ocean's own sides) get mirrors of their own: the vertical plane of each pane side the eye is
outside of, at most two (the sides of a box seen from outside), drawn side by side into one target at the tier's resolution, each keeping only what
lies on the side the pane faces and, with the ocean drawn, above the ocean; on `reduced` and `off` a pane reflects the hazed sky (or, where its
water's mirror is drawn, reads that for the direction).

The mirrors' cameras are also given to the tile renderer, so the tiles a mirror sees (what stands behind the eye) are loaded and drawn.

`anax3d.reflections` also reports `panes` (the pane planes mirrored: `axis` 0 for x, 1 for y, `coord`, `outward`) and `panesDrawn`;
`stats.paneMirrors` counts them.

`anax3d.setWater('legs')` draws the leg diagnostic (red the reflected leg's transmittance to what the mirror shows, the whole leg's where it shows
nothing; green the whole leg's, to the sky; blue the whole leg's in-scatter, green channel).

### Ocean

Decided in [ADR 0070](adr/0070-the-3d-ocean-and-a-common-skirt-floor.md), drawn by the page as
[ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md).

Outside every region the page draws bottomless water at the ocean's `height` itself (`view3d-ocean.js`, GLSL in `view3d-water-glsl.js`): a full-screen
quad whose fragment shader intersects each pixel's ray with the plane at that height and writes the depth, out to the far plane.

With the water pass on, it is drawn in the water pass with the water shader's ocean kind, so it has the same waves, Snell's law, Fresnel reflection,
fog and glint as a region's water and the same haze, and near a region at its level that region's water look (see *One water* below), so the water
itself has no seam where a region's meets it; the path in the water is walked through the region columns to what the opaque pass drew (a coast's
terrain and walls show through near the shore) or to the water's deep color.

It is not drawn inside a region's cell, behind what the opaque pass drew, or with the camera at or below the ocean's height.

The look is the void's (the grid default's) more than 128 m from a region at its level.

**Occupancy:** an R8 texture of 512 by 512 region cells built from the look file's `regions`, centered on the region under the view and rebuilt when
the view drifts 128 regions from its middle (past its rim the ocean is drawn everywhere).

**Coast fade:** the waves fade from a region's coast to the open sea: ripple strength `1 - smoothstep(0, 256, d)`, d the distance in meters to the
nearest region square among the nine cells around the fragment, and each wave layer keeps `0.35 + 0.65 × ripple` of its slope (`OceanRing.Weight` and
`Distance`, the C# reference, with golden vectors in `eng/map-demo/testdata/ocean-golden.json`, which `OceanRingTests` writes with
`ANAX_WRITE_GOLDEN=1`).

**The server's plain ocean node is skipped:** the page's `ANAX_SKIP_OCEAN` plugin (`oceanSkipPlugin`) drops the content of every node whose
`extras.anaximander.ocean.kind` is a string (`plain` now; `ring` and `far` in output made before
[ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md)) or whose content name is `ocean-<hash>.glb` (or the old
`ocean-ring-<x>-<y>-<hash>.glb` or `ocean-far-<hash>.glb`), so they are never requested; it is on only when the index names an ocean `height` and the
look file has water values (otherwise the flat ocean tile loads, for a client without them).

A plain ocean node that does load (skipping off) is one flat color, converted to display values like the water's own color.

`/3d?water=off` or `anax3d.setWater(false)` draws the ocean flat into the opaque pass: the water's own deep color, no waves, reflection or glint.

`/3d?ocean=off` or `anax3d.setOcean(false)` draws no ocean (debugging and measurement; the skipped tiles stay skipped), `setOcean(true)` restores it
and `setOcean('coast')` draws the fade (red the ripple strength, green the distance / 256 m, blue 1 where a region is near).

`anax3d.ocean` reports `on`, `requested`, `drawn` (`'water'`, `'flat'` or `'none'`), `height`, `origin` (the occupancy texture's first region), `mode`
and `skipped`.

**One water** ([ADR 0101](adr/0101-a-ray-in-water-ends-at-what-is-there.md)): where a region's water stands at the ocean's height (within 0.25 m) the
two are one water, over a region that stands in it as a pillar: its ground, the cliff at its edge and nothing beyond, so its outline shows under clear
shallow water, as it should.

*The look:* within 128 m the ocean is shaded with the water looks of the regions beside it too (`oceanLooks`, at most two and the void's), mixed by
`1 - smoothstep(0, 128, d)`, so fog, reflectance and sun do not change in a line.

*Caustics* fall by the same code on any ground seen under water; off the surface's own tile the bed's sun share is not known and taken as whole.

`eng/coast-seam.mjs` holds what may be seen there (the ground and the cliff in their places, nothing else, no clear color, no line in the water's own
look), and the browser check holds fixtures to it (`ANAX_DEMO_SHOTS=DIR` keeps their pictures).

The ocean is also the camera's floor over the void.

**The ocean's sides** ([ADR 0101](adr/0101-a-ray-in-water-ends-at-what-is-there.md)). A region can lie below the ocean, like a pit in it. Along each edge
that faces the void the page then draws the ocean's own open side, from the region's water or ground (whichever is higher) up to the ocean's `height`.
It follows the ground and ends where the land rises through that height. There is none where the levels are within 0.25 m, and none between two
regions, where the higher region's tile has the pane.

A side is drawn as a pane is, with the ocean's look, but it has no mirror of its own: it reflects the sky or the deep color, never land. The mirrors of
other water show it as flat deep color. `?ocean=off` draws no sides. A grid without such pits makes nothing for them.

### KTX2 pictures

Decided in [ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md); the code is `view3d-ktx2.js` and `view3d-basis-worker.js`.

The drapes and structure pictures stay compressed on the card. Up to two workers turn a file's blocks into the first of these the card offers: BC7,
ASTC, ETC2, BC1, else plain RGBA, which takes four times the memory and is counted at that. The mip levels are the file's.

`anax3d.stats.pictureFormat` names the format and `picturesCompressed` counts them. Where the worker or WebAssembly is missing a notice says so, and
the ground and buildings are drawn without pictures.

The worker's file is the only one the launcher answers with `'wasm-unsafe-eval'` in its policy; the pages' own policy does not change. On a static
host the worker has no policy of its own, and a page's `<meta>` policy does not reach it. Tried in Chrome only.

### Depth

The page uses a reversed floating-point depth buffer (`EXT_clip_control` and a float depth texture) when the browser has it, and a 24-bit standard
buffer otherwise (`/3d?depth=standard` forces it).

Either way the near and far planes follow the camera each frame (near is 0.2 % of the distance to the ground, between 0.3 m and 100 m; far is at least
150 km), so a view from 8 m and one of the whole grid both draw without flicker.

`anax3d.stats.reversedDepth` says which is in use.

### Extend the page

Scripts of your own, and the tests, use the object `window.anax3d`. It has `THREE`, `renderer`, `scene`, `camera`, `gridToWorld(x, y, z)`,
`getView()`/`setView()`, `setFov(deg)`, `fovy`, `pick(x, y)` (the nearest surface under a screen point, water included, from a one-pixel depth
readback), `groundHeight(x, y)`, `requestRender()`, `resize()`, `bench(n)`, `stats`, the current `tiles` renderer, `aerial` and
`setAerial(on | mode)`, `water` and `setWater(on | 'terms' | 'glint' | 'mirror' | 'legs' | 'nosun')`, `ocean` and `setOcean(on | 'coast')`,
`reflections` and `setReflections(tier | 'auto')`, `bounds` and `setBounds(on)`, `labels` and `setLabels(on)`, `directory`.

The page also has an empty hidden `#extension-panel`, and a `anax3d:ready` event on `window` once the first view is placed and the first tileset is on
the scene (its tiles may still be loading; `data-tiles-busy` says).

### What the server sends

`/3d/` serves only `tileset.json` (`Cache-Control: no-cache`, always revalidated), content-addressed `<zoom>-<x>-<y>-<hash>.glb` tiles and the
content-addressed look file `environment-<hash>.json`, water normal map `water-normal-<hash>.png` and the plain ocean tile `ocean-<hash>.glb` (and,
while a retained one lingers, the earlier `ocean-ring-<x>-<y>-<hash>.glb` and `ocean-far-<hash>.glb`) (all `public, max-age=31536000, immutable`),
read-only, opened without following links; anything else in `3d/`, other directories and methods are refused.

**Content-Security-Policy.** Every page has `script-src 'self'`; the 3D page (`/3d` and `/view3d.html`) adds the SHA-256 of its one inline
`<script type="importmap">` (computed from the served page, so a change to the map needs no policy edit) and `img-src 'self' data: blob:` (for a
browser whose `createImageBitmap` lacks an option the page needs, where an image element decodes the tiles' pictures from blob URLs).

There is no `unsafe-eval` or WebAssembly allowance and no `worker-src`: `script-src 'self'` then lets the page start a worker only from a file of its
own origin, which the caustics use.

**Compression.** The server gzips the pages, scripts, the tileset index and the `.glb` tiles for a client that sends `Accept-Encoding: gzip`
(`Vary: Accept-Encoding`, a validator of its own per representation; images are left alone). The index shrinks about twenty-fold and tiles to about
half, the structure meshes most.

The compressed body is kept in memory (up to 128 MB, least recently used out), because a file is replaced, never edited. On a loopback connection the
saving is small; it pays when the map folder is served across a slow link or a tunnel.

### Frame statistics and measuring the 3D page

**`/3d?stats`** shows a small readout at the top left of the map: the median frame time over the last 60 drawn frames (`?stats=N` changes the count, 2
to 600) with the frame rate it implies, the reflection tier in force, the tiles loaded (and failed), the GL texture and geometry counts and, in
Chrome, the JS heap.

It also sets `data-stats-median` and `data-stats-frames` on the body.

A frame time is the interval between two drawn frames that follow one another in consecutive animation frames, so it is what the eye sees while you
pan, turn or zoom; an idle page draws nothing, and the readout keeps its last numbers until you move again.

Without the parameter the readout's module is never fetched, nothing is created and the page's frame loop has no hook for it (it reads
`anax3d.stats.frames` from its own animation-frame callback).

**`eng/measure-3d.mjs`** is the measurement gate.

It starts a read-only `eng/demo.py` on the map folder and, for each of five views (land-down, pit, pond, coast, horizon), a cold Chrome that it drives
over the DevTools protocol, and records: settle time (navigation to the last tile arriving, declared once nothing has arrived for 1.5 s), first draw,
the median, minimum and maximum of 12 frames (`anax3d.bench(12)`) with and without the haze pass, bytes fetched by kind, the Chrome process tree's
resident memory once settled (Linux), GL texture and geometry counts and an estimate of the bytes the scene holds, tiles loaded, failed requests,
console errors and warnings, and ocean `.glb` fetches.

One JSON line per view and pass goes to `--out`, followed by a summary line per view and tier (the median over `--passes`).

```sh
node eng/measure-3d.mjs --maps /path/to/maptiles --out artifacts/measure.jsonl            # SwiftShader, as the gate runs
node eng/measure-3d.mjs --gpu --maps /path/to/maptiles --reflections off,full --out artifacts/measure-gpu.jsonl   # headed Chrome on the real GPU
```

`--gpu` opens a window and leaves Chrome on the machine's GPU (the row names the WebGL renderer); the default is headless SwiftShader.

`--reflections` takes tiers to pin (default `off`, which keeps SwiftShader numbers comparable; add `full` for the reflection cost), `--passes 3`
repeats everything,

`--views` picks some views, `--seam --shots DIR` also takes the straight-down shots (with `?water=nosun`, the sun's specular off) and scores them
against the 2D tile with `eng/fidelity/measure.py` (needs Pillow and numpy; the water shots leave the tile's baked sparkles out of the score with
`compare --sparkles`, because glint is not compared between 2D and 3D; `--query aerial=off` also applies to these shots), and `--help` lists the rest.

It stops only what it started and never writes into the map folder.

### 3D output conventions

[ADR 0071](adr/0071-best-effort-3d-tiles-compatibility.md) shapes the output for this page and records best-effort compatibility with other
viewers. The page relies on these conventions; a change to any of them changes this table and the tests that read it
(`eng/test-demo.py`, `eng/test-demo-browser.mjs`).

| Convention | Where | What the page does with it |
|---|---|---|
| `tileset.json` | the map's `3d/` folder, `no-cache` | The index. A changed text rebuilds the tileset every minute; `asset` and `root.extras.anaximander` carry the rest below |
| Grid-metre frame | the index's root and every tile | Tiles are in grid metres (x east, y north, z up, region (0,0)'s south-west corner at the origin) with an identity root transform; the loader's y-up glTF turn gives z up. The root `boundingVolume.box` gives the engine origin and the first view's fallback extent |
| `1-<x>-<y>-<hash>.glb` | region leaf names in `tileset.json` (`content.uri`, or the first of `contents`) | Zoom-1 region terrain: `occupiedRegions` (`view3d-logic.js`) frames the first view on these regions |
| Region leaf `boundingVolume.box` | a region leaf of `tileset.json` | The top of the box (`transform` height plus centre plus half height) is the highest thing the region's tile holds, structures included: `regionTops` (`view3d-logic.js`) takes it for the height of the region's bounds faces and of its label; a region with no leaf gets the water height plus 30 m |
| Region bounds and labels | the page, from `/api/map`, `/api/regions`, the leaf boxes and the look file's `floor` and `water` | Not part of the tileset: the hatched faces and the name tags are the viewer's own (see **Directory, bounds and labels**); a client without them sees no region outline or name |
| `extras.anaximander.environment` | index root | The look file `environment-<hash>.json` (schema 2 to 4): one environment per region and parcel area, the grid default |
| Look file fields | `environment-<hash>.json` | Read by `parseLookFile` (`view3d-aerial.js`), integer codes only: `format`, `version`, `void`, `sky`, `looks` (`ext`, `scatter`, `reach`, `light`, `tone`, `hdr`, and from schema 3 `water`: `fog`, `thick`, `reflect`, `lean`, `sun`, `glint`) and `regions` (`x`, `y`, `floor`, `water`, `cells`); anything else is refused |
| Page-drawn haze and sky | the page, from the look file | Fog boxes per region and parcel cell (the region's `floor` to its `water` plus the look's `reach`), the void's box and water plane at the ocean `height`, the grid-wide `sky` table; a client without them shows the tiles unhazed on a flat background |
| `extras.anaximander.waterNormal` | index root | The water normal map `water-normal-<hash>.png`: 256 px square, tangent-space normals (`rgb * 2 - 1`), row 0 north, repeating; read raw and sampled with repeat wrapping |
| Unlit display values | every tile material | Materials are unlit and their textures hold display values: the page turns `ColorManagement` off, reads every texture with `NoColorSpace` and draws them raw (ADR 0073). The flat colours of ADR 0078 (water, panes, the plain ocean) are `baseColorFactor`s, linear as glTF says; the page converts each once to a display value (`prepareModel`) |
| `extras.anaximander.ocean` | index root, and on each ocean node | On the root: the ocean `height` (m), which the page draws its own ocean at and the void's water plane at. On the ocean child of the root: `kind` (`plain`; `ring` or `far`, with `x` and `y` for a ring, in output made before ADR 0078) and a `source` hash: the page skips this node (its content `ocean-<hash>.glb`, or the old names, is never requested) |
| `_ANAXWATER` | glTF vertex attribute (lower-cased by the loader) | 1 on a region's water surface: drawn by the water pass ([ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md)) with the page's shader, the tile's flat-colour material kept for `?water=off`. (Ocean tiles made before ADR 0078 carried 2 plus a ripple strength; the plain ocean tile has no marker.) |
| `_ANAXPANE` | glTF vertex attribute | A water side pane (water standing above a lower neighbour or the void), a vertical quad on a region edge: drawn by the water pass as an open face of the water with a flat surface (the bent view path's fog over what is behind, the Fresnel reflection of the sky, the meniscus); its material is the water's flat colour and shows only with `?water=off` (no texture, no texture coordinates since ADR 0078) |
| `_ANAXSKIRT` | glTF vertex attribute (lower-cased by the loader) | Marks the **server's skirt primitive** ([ADR 0075](adr/0075-skirts-drawn-by-the-page.md)): one float per vertex, its depth in metres below its column's edge top. **Not written any more** ([ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md)); the page ignores it ([ADR 0077](adr/0077-skirts-built-by-the-page.md)): a mesh that has the attribute (output made before ADR 0078) is removed from the tile's scene as it is parsed and never drawn. The page gives the walls it builds the same attribute name for their own per-vertex depth |
| Terrain mesh and its border | the first primitive of a tile's first content | The page builds its skirt walls from the border of this mesh (every edge one triangle uses) and its terrain UVs, to one bottom height: the index's ocean `height` less the fade depth of the grid default look's water `thick`, or 0 m without a water look or an ocean height ([ADR 0077](adr/0077-skirts-built-by-the-page.md)). The ocean gets none: a node whose `extras.anaximander.ocean.kind` is set, or whose content name is an ocean name (`ocean-<hash16>.glb`, or `ocean-ring-…` and `ocean-far-…` in older output), is recognised by its node (`isOceanNode`), since the plain ocean tile carries neither marker; a tile whose first primitive carries `_ANAXWATER` or `_ANAXPANE` also gets none (the old ocean tiles'). A viewer that loads the plain ocean must build no walls under it. Triangles must wind counter-clockwise seen from above, as the server writes them |
| `EXT_structural_metadata` | glTF extension | Property texture of a water surface: the water pass reads the textures and channels its properties name (`propertyPictures`, `view3d-water-pass.js`): `depth`, always red (`64 × r²` m, or `depthRange × r²` where the tile states one), the sun's lit share `lit`, and the bed's sun share `sun` ([ADR 0087](adr/0087-underwater-sunlight.md), the caustics' `f`). Since [ADR 0094](adr/0094-smaller-textures-in-the-3d-tiles.md) the depth is a grey PNG and the shares have a second one between them; a share the property texture leaves out is the class property's `default` all over the tile. Both shares must be in one texture. Older tiles have the three in the red, green and blue of one RGBA PNG. `preparePropertyPictures` uploads each with only the channels that are read; a structure content's page has its own `sun` property texture (class `structure`, a grey PNG per submerged page, of its page's size); there is no `bed` property any more ([ADR 0078](adr/0078-3d-output-trimmed-for-the-reference-page.md)); the page reads the bed from the terrain's drape; the water's unlit colour is the material's linear `baseColorFactor` (no water texture since ADR 0078; a tile from before it has a baked picture instead) |
| `extras.anaximander.depthRange` | the water primitive of a tile with water deeper than 64 m | The range of its depth codes, metres (at most 4096). `statedRange` (`view3d-water-pass.js`) gives it to the bed trace and the structure field. Without it a red of 255 is a bed of unknown depth, drawn with the unbent ray ([ADR 0076](adr/0076-water-and-ocean-drawn-by-the-page.md), amended 2026-12-21) |
| `contents` | tile property in `tileset.json` | A tile may list several contents; the first is the tile's own `content`, the rest (terrain with structures, say) are drawn with it. See the plugin below |
| `<z>-<x>-<y>-plants-<hash>.glb` | the last of a node's `contents` | The node's Linden plants ([ADR 0080](adr/0080-linden-plants-as-instanced-species-models.md)): one node per species with `EXT_mesh_gpu_instancing` (required; the loader makes `InstancedMesh`es) and `extras.anaximander.plant` (`kind`, `species`, `lod`, `light`). `prepareModel` marks every such mesh `anaxPlant` (an instanced mesh, or under a node with that extra) besides `anaxStructure`, and cuts its masked (`alphaTest`) materials boolean at the cutoff, as the viewers do (alpha to coverage off, so a kept leaf writes alpha 1 in every pass; each picture gets a coverage-keeping mip chain, `preserveCoverage` in `view3d-plants.js`, so crowns do not thin with distance, [ADR 0082](adr/0082-linden-plants-lit-by-per-instance-light-grids.md) amended); they are drawn, hazed, fogged and reflected as structures are, the structure fields draw them by their instance matrices and cut them by their masks (`view3d-field.js`), and the labels' line of sight ignores them. Unlit, display values, with vertex colours (normalised bytes) that multiply the lit texture. A client without the instancing extension cannot draw them |
| `KHR_texture_basisu` | the drape's and the structures' textures (required) | KTX2 pictures, UASTC with all their mip levels, sRGB by their header and read raw like every texture. A tile from before [ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md) has a JPEG drape and PNG pages, which the page still reads |
| `KHR_mesh_quantization` | a structure's meshes (required) | 16-bit positions; each node's scale and translation place them. A structure may have several nodes and several meshes with one material |
| `ANAX_MULTIPLE_CONTENTS` | `view3d-multicontent.js` | The page's own plugin (priority 100) that makes the renderer fetch and draw every entry of `contents` as one tile |
| `Content-Security-Policy` | `eng/demo.py` response header | `script-src 'self'` plus the import map's hash on `/3d` and `/view3d.html`; see above |

The **multi-contents plugin** (`ANAX_MULTIPLE_CONTENTS`, [view3d-multicontent.js](../eng/map-demo/view3d-multicontent.js)) is needed because
3DTilesRendererJS draws one content per tile. Four hooks: `preprocessNode` notes a tile's `contents`; `preprocessURL` appends `?x=` with the other URIs
(absolute, encoded) so the renderer's cache key covers all of them; `fetchData` fetches every URI and returns `{multi: [...]}` (or nothing for a
single-content tile); `parseTile` parses each buffer with the renderer's own `parseTile` and returns one group. The plugin deletes the node's
`contents` so the base class does not warn. `missingHooks(tiles)` names a renderer that lacks `registerPlugin` or `parseTile`, and the page refuses to
start (with that name in the message) rather than draw half a tile; 3DTilesRendererJS is pinned for that reason. Contract tests are in
`eng/map-demo/view3d-multicontent.test.js`.

The **look file** is read by `view3d-aerial.js` and `view3d-water.js` (Node tests alongside). Its schema, fields and the 2D map's haze terms are in
[ADR 0064](adr/0064-aerial-perspective-sky-and-display-step-in-3d.md) and [ADR 0068](adr/0068-view-dependent-demo-water-over-a-baked-fallback.md).
Artist data never appears raw: the file holds derived render values only.

### three.js and 3DTilesRendererJS

three.js 0.187.0 (MIT) and 3DTilesRendererJS 0.5.5 (Apache-2.0) are **fetched, not committed**: the npm packages ship unminified ES modules only, and
the files the page needs are 2.8 MB, over the 2 MB the project commits.

`mise run demo`, `test:demo` and `test:demo:browser` run `mise run demo:vendor` (`python3 eng/vendor-three.py`) first. It does nothing, offline, when
[eng/map-demo/vendor/three](../eng/map-demo/vendor/three/) and [eng/map-demo/vendor/3d-tiles-renderer](../eng/map-demo/vendor/3d-tiles-renderer/)
(git-ignored) already hold the recorded files. Otherwise it runs `npm pack` for each package in a temporary folder, checks the tarball against the
pinned npm integrity and the files against the SHA-256 lists tracked in [third-party/ThreeJS](../third-party/ThreeJS/vendored-files.json) and
[third-party/3DTilesRendererJS](../third-party/3DTilesRendererJS/vendored-files.json), and replaces the folders; `--tarball NAME=PATH` uses a
downloaded tarball instead of the network.

With neither network nor folders it stops with one message.

Only the files the import map points to (and what they import) are kept; each `NOTICE.md` says what was left out. The licenses are tracked in
`third-party/` and copied beside the fetched files; keep them with any copy of the demo.

`mise run demo:vendor` also puts basis_universal's transcoder (2.3 MB of WebAssembly, Apache-2.0) and its licenses in
[eng/map-demo/vendor/basis](../eng/map-demo/vendor/basis/) (`python3 eng/vendor-basis.py`, checked against
[third-party/BasisUniversal](../third-party/BasisUniversal/vendored-files.json)); a snapshot carries them too.

The release archive does not include the demo or either JavaScript library. Starting `python3 eng/demo.py` directly skips the fetch: the 2D viewers
work without them, and `/3d` then says to run the script.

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

The maps' title is the grid's name. It is saved with the render (see
[Saved region details](#saved-region-details)), so it needs no grid; only when none was saved does the
launcher ask the grid at `--grid-url`, once, at start. `--title TEXT` sets
another title. With none of them it is "Local grid", or "Grid snapshot" in an
export.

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

`--live` shows made-up people and vehicles moving over up to four regions. In Leaflet, **Show live scene** goes to the first of them. For this the
launcher builds a .NET helper in a temporary folder. The helper runs the [relay](live-map-relay.md) on a free loopback port, with stand-ins for the
regions' simulators.

In Leaflet at detail zoom, a green circle represents a person and a pink triangle represents a bot. The synthetic crate and truck use cached top-down
sprites at the tile's pixels per meter. Their scripted heading follows their motion. Amber squares and blue diamonds remain available at smaller
scales and on external feeds. Older feeds can supply unclassified avatars, shown in gray.

In the synthetic scene the person alternates between visible and opted out every eight seconds.

Zoom out for combined density cells. The feed identifies its source and marks reduced, stale and paused regions. Closing or hiding a tab drops its
stream so reopening starts from fresh state.

### Anax-rendered sprites

Sprites are small top-down pictures of the objects themselves, drawn by Anaximander instead of a symbol. The sprite demonstration builds the
application with its [locked Halcyon packages](halcyon-libraries.md), as for an ordinary build. Start it:

```sh
mise run demo -- --sample --live --sprites
```

Open Leaflet and select **Show live scene**. It uses the existing markers while sprites are pending. At detail zoom, Anax draws the physical linkset
and vehicle from the stand-in's current appearance. Leaflet moves and rotates the bitmap using live position and heading, including when a vehicle
turns while parked or reverses. Zoom and display density scale the same source pixels.

The launcher owns two loopback processes in a temporary workspace. The live web server serves motion and short-lived sprite URLs. It obtains each PNG
from Anax over a private authenticated connection. Anax requests the current linkset from the stand-in over a second authenticated connection. The
Python tile service serves the map imagery separately.

These processes demonstrate the service boundary for a private Anax and database, a live web server with private and public interfaces, and a simple
tile file service. A grid deployment requires its own hardening and simulator-side implementation.

Anax draws each linkset through the tile renderer's own per-prim path from its prim rows. The demonstration lights sprites with the default
environment, the same for every heading, and Leaflet draws a ground shadow from the heights the PNG carries
([ADR 0057](adr/0057-light-live-sprites-for-every-heading.md)).

Sprites use the base tile's pixels per meter, capped at four, and fit uniformly inside 64 × 64 px. Anax starts at most one render every ten seconds
globally, one per minute per region, and one per 15 minutes per linkset, or one minute after a failed source read or missed deadline.

Viewers share the resulting PNG while its appearance is cached. Objects too small on screen, missing appearances, and work that exceeds the demo
limits use the map marker.

### Relay URL mode

The relay URL mode connects directly to the supplied `ws://` or `wss://` subscriber endpoint. It accepts a path prefix and uses an anonymous
subscriber. Use `--live` or `--relay-url` as separate modes. The browser enforces the relay limits up to 4,096 tracked regions.

## Coordinates and server boundaries

### Coordinates

The 2D viewers use grid meters. East is +X, north is +Y, and Leaflet zoom 0 corresponds to Anax zoom 1. For a Leaflet tile `(x, y, z)`, Anax zoom is
`1-z`, the region span is `2^-z`, grid X is `x * span`, and grid Y is `(-y-1) * span`. Zoom beyond native resolution magnifies the rendered tile.

Missing pyramid levels use an available ancestor or compose available descendants, preserving north-up placement. Beyond the coarsest rendered level,
Leaflet composes a screen-sized set of overview tiles. Overview framing uses base-region extents rather than the ocean padding of ancestors.

### Caching

Tiles and static files carry `ETag`, `Last-Modified` and `Cache-Control: no-cache` and answer conditional requests with 304, so a reload revalidates
cheaply and a tile the renderer replaced is picked up at once; images are never compressed again (PNG already is) and the connection is kept alive. A
1024 px tile is about 2 MB, so the development grid's overview loads about 20 MB over loopback.

### Who can reach it, and what it serves

The server binds only to loopback unless told otherwise: `--host ADDRESS` (or `ANAX_DEMO_HOST`) names one IPv4 address to serve on instead, for
example `mise run demo -- --host 10.42.0.43` for local and LAN viewing.

The demo has no authentication, so any address other than loopback is open to everyone who can route to it.

The synthetic live mode's relay and sprite renderer stay on loopback, so `--live` is only usable from the machine itself.

It serves the demo pages from a fixed asset list, `/api/demo` (public demo options), `/api/map` (a public tile catalog), `/api/regions` (label
fields), recognized public tile filenames, the configured ocean image and, under `/3d/`, the 3D tileset index and its content-addressed tiles.

No directory listings, arbitrary output files, UUID lookups, raw caches or configuration files are exposed. Requests open regular files read-only with
descriptor-relative traversal and no symlink following; an atomic tile replacement does not change an already opened reader.

There is no renderer connection, output lease or write endpoint. Database credentials, raw errors, region routes and private configuration are never
sent to browsers.

This is a local development tool. It is not part of the solution or of a release.

## Public snapshot

To put a copy of the demo on the web, do not expose the launcher. Export a snapshot instead: a folder of files made from one rendered map, which any
static host can serve, at its root or under a subpath. The project's own is meant for `https://anaxdemo.halcyongrid.xyz/`. See
[ADR 0089](adr/0089-a-published-static-snapshot-of-the-demo.md) for the export and [ADR 0103](adr/0103-the-public-demo-on-cloudflare-r2.md) for where
it is published.

```sh
python3 eng/demo.py --export /path/to/site --maps /path/to/maps --render-commit SHA \
  [--config /path/to/Anaximander.toml] [--credits /path/to/credits.json] [--pages /path/to/pages] [--rendered YYYY-MM-DD] [--title 'Grid snapshot']
```

With `--config` the command reads the database through dotnet, so run it as `mise exec -- python3 eng/demo.py ...` where dotnet is on the PATH only
through mise.

The output directory must be absent or empty and outside the map folder.

The export writes the three viewers (`map.html`, `classic.html`, `3d.html`; the 2D map is `index.html` too, unless `--pages` gives the site a front
page), the scripts, styles and vendored libraries with their licenses, `api/demo.json`, `api/map.json`, `api/regions.json`, the catalog's tiles and
ocean image under `tiles/`, `3d/tileset.json` and exactly the files it names, and `build.json` (the render's date and commit, and the export's
commit).

It refuses, writing nothing, on anything a public page must not carry: a link in the map folder, a tileset or look-file field or value the renderer
does not write, a UUID (or a bare 32-digit hex identifier in a JSON or HTML file), a superseded or missing 3D file, region details the database could
not read, or uncommitted changes to the export's own source (`eng/demo.py`, `eng/demo_export.py`, `eng/demo_credits.py`, `eng/demo_pages.py`,
`eng/demo_publish.py`, `eng/map-demo`, `third-party`), because `build.json` names the commit that wrote it.

`--allow-modified` allows those changes for a local test; the snapshot then says so, and the publishing step refuses it.

Region names come from the database when `--config` is given (a failed read refuses the export, with the helper and the database told apart),
otherwise from the `regions.json` saved with the render ([Saved region details](#saved-region-details); an invalid file refuses the export), otherwise
the snapshot has positions and tiles only.

The export prints which of the three it used. The saved file itself is never copied into a snapshot, and presence (users, online state) is never
exported.

The export's commit is recorded only from a checkout that is itself the top of a git work tree: a `git archive` snapshot with no `.git`, even inside
another repository (the showcase keeps its renders' source that way), is refused rather than given that repository's commit.

Run the export from a clean checkout of Anaximander.

In a snapshot, static mode turns off everything that needs the launcher or would freeze a grid's presence: no polls, no Refresh, no live activity or
sprites, no Open in viewer, Copy location or viewer hand-off, no user counts or online state (a label is the name, the rating and the coordinates),
and only rendered regions are listed.

The badge reads SNAPSHOT, and the footer names the render's date and commit.

`--credits FILE` takes a JSON list of the works the render shows, each with `title`, `author`, `sourceUrl`, `licence` and `licenceUrl` (https), and
optional `authorUrl` and `changes`; anything else, including control, bidirectional-override and zero-width characters, is refused.

The export publishes it as `credits.json` and `credits.html`, linked from every viewer's footer. The local launcher takes the same option and serves
the same page at `/credits.html` (and the list at `/credits.json`).

### The front page and update pages

`--pages FOLDER` gives the site a front page, and a page for each update worth
one ([ADR 0104](adr/0104-a-front-page-and-update-pages-for-the-public-demo.md)).
The folder is the publisher's own and stays out of this repository:

```text
front.toml            the front page
update-3.1.0.toml     an update's page, named by its release
pictures/*.jpg        the pictures they show
```

```toml
title = "The 3D update"
lead = "One or two sentences under the title."
date = 2026-12-28                      # updates only

[hero]                                 # the picture on the first screen
file = "palace.jpg"
alt = "What it shows, for someone who cannot see it"
caption = "Aurora Palace"
at = "x=256381&y=258941&zoom=2.9&z=45&heading=0&pitch=-32"

[[section]]
title = "Seen from above"
text = "Paragraphs, with an empty line between them."
pictures = [{file = "lagoon.jpg", alt = "A lagoon", at2d = "x=252288&y=253056&zoom=1.5"}]

[[section]]
title = "Before and after"
[section.compare]                      # instead of pictures: a slider between two of the same size
before = "lagoon-3-0-0.jpg"
after = "lagoon.jpg"
before_label = "3.0.0"
after_label = "3.1.0"
alt = "The lagoon from above."
# With four pictures the slider also moves up and down: before and after show above it, these two below.
# before_below = "lagoon-old-2.jpg"
# after_below = "lagoon-2.jpg"
# above_label = "Wireframe"
# below_label = "Finished"

[[notes]]                              # updates only: the list of changes
title = "Fixed"
items = ["One change", "Another"]

[[faq]]                                # questions people ask; each opens to its answer
question = "Is it live?"
answer = "Paragraphs, as in a section."
```

`caption`, `at` and `at2d` are optional. `at` is the part of a 3D page's address
after the `#`, `at2d` that of the 2D map's; the caption links there. Go to the
place on the 3D page and copy it from the address bar; `at2d` needs only its
`x`, `y` and `zoom`. Text is plain
text, except that a section's text, an answer and an item of the notes can hold
links, written `[words](https://example.org/)`. The address is an `https:` URL or
one of the site's own pages: `3d.html`, `map.html`, `credits.html`, `./#faq` or an
update's, such as `update-3.1.0.html`. Pictures are JPEG, 400 to 4096 pixels a side, at most 4 MB, with no
metadata. A section has up to four pictures or one comparison. The front page
lists the updates, newest first. When it has questions, every page's menu links
to them.

For two pictures of one view, give the viewer and the 3D page the same eye,
target and vertical angle (`anax3d.setView` and `anax3d.setFov` in the 3D
page's console). The 2D tiles have no perspective: compare them with an older
render's, not with a viewer.

### Publishing and refreshing it

The site is a Cloudflare R2 bucket behind a custom domain. Publishing is an
owner action, run by hand; no workflow does it, and a release does not. Tile
data is never committed.

1. Render, and commit any change to the export or the viewers.
2. Export the whole site from a clean checkout, outside it. Pass the showcase's
   own configuration with `--config` to read region names and ratings from its
   database, or, with the grid down, leave `--config` out to use the
   `regions.json` saved with the render
   ([Saved region details](#saved-region-details)):

   ```sh
   mise exec -- python3 eng/demo.py --export /path/to/site --maps /path/to/maps --render-commit SHA \
     --config /path/to/showcase/Anaximander.toml [--credits /path/to/credits.json] [--pages /path/to/pages]
   ```

3. Look at it:

   ```sh
   python3 -m http.server 8790 --bind 127.0.0.1 --directory /path/to/site   # http://127.0.0.1:8790/
   ```

4. From the same checkout, with `R2_ACCOUNT_ID`, `R2_ACCESS_KEY_ID` and
   `R2_SECRET_ACCESS_KEY` in the environment, see what would change, then
   publish:

   ```sh
   python3 eng/demo_publish.py /path/to/site --dry-run
   python3 eng/demo_publish.py /path/to/site
   ```

The publisher first checks the whole site and sends nothing if anything is
wrong: a link, a special file or an unexpected name; a catalog, tileset, build
record, credits list or page that disagree with each other or with what the export
writes; an identifier; an export from uncommitted code; or viewer files that are
not this checkout's. It then uploads only the files that differ from the
bucket's, the indexes and pages last, and asks for every file at the public
address. Run it again after a failure: what has arrived is not sent twice.

Superseded files stay in the bucket, so a visitor with the old page open can go
on. `--prune` deletes them after the live check; it leaves any file that is not
a site's data, and names it. R2's free storage is 10 GB and the showcase at
0.25 m is 4.5 GB, so prune at least at every second refresh. `--force` uploads every file again,
which is needed only when the headers they are stored with change. `--bucket`
and `--url` name another bucket and address.

One-time setup, in the Cloudflare account that has the domain:

- **Bucket:** create an R2 bucket named `anaxdemo`, used for nothing else.
- **Address:** in the bucket's settings, connect the custom domain
  `anaxdemo.halcyongrid.xyz`. Leave the `r2.dev` address off; it is rate-limited.
- **Front page:** R2 does not serve `index.html` at `/`. In the domain's rules,
  add a URL rewrite: when the hostname is `anaxdemo.halcyongrid.xyz` and the URI
  path is `/`, rewrite the path to the static value `/index.html`.
- **HTTPS:** add a redirect rule for that hostname that sends `http://` addresses
  to `https://`, or the front page may be missing for those who type the former.
- **Cache:** add a cache rule for that hostname: eligible for cache, with the
  edge and browser times taken from the origin's `cache-control`. By default
  Cloudflare does not cache the 3D files. To check, ask twice for one of them
  with `curl -sI`: the second answer has `cf-cache-status: HIT`.
- **Headers (optional):** add a response header rule for that hostname that sets
  `X-Content-Type-Options: nosniff` and
  `Content-Security-Policy: frame-ancestors 'none'`. The pages' own policy, in a
  meta tag, still applies.
- **No rewriting:** keep Email Address Obfuscation and Rocket Loader off for that
  hostname. They change the pages, whose script policy then refuses them.
- **Token:** create an R2 API token with *Object Read & Write* on that one
  bucket. Keep it out of this repository and out of the shell's history.

## Verification

```sh
mise run test:demo
mise run test:demo:database  # Docker: its own, disposable MySQL container
mise run test:demo:browser   # installed Google Chrome and the pinned .NET SDK
mise run test:demo:browser -- --sprites  # also build the application with the locked Halcyon packages
mise run test:demo:browser -- --only-3d  # just the 3D page checks, a few minutes on software WebGL
```

The tests need Node 20.12 or later besides Python. Leaving out Node is possible only for running the launcher.

### `test:demo`

It uses Python's standard library and Node, and checks:

- the server: read-only access over HTTP; refusal of path traversal, links and FIFOs; the read-only `3d/` routes and their headers; conditional requests;
- the tiles: discovery, refresh, reads while a file is replaced, other file names, the ocean ring and its hidden manifest, ocean repeats;
- the arithmetic: edges of the coordinates, zoom inversion, tiles composed with north up when a level is missing, magnified cropping;
- the 3D page's gestures: grab-pan, zoom about a point, limits, keys, touch;
- location URLs and the live protocol's test vectors;
- the vendored files' hashes, the pinned three.js and 3DTilesRendererJS fetch with its recorded hashes and licenses, the import-map policy hash, and the 2D
  pages without those libraries;
- the [public snapshot](#public-snapshot): the export's refusals and the published tree (`eng/test-demo.py`), and the publisher
  (`eng/test-demo-publish.py`, against a loopback stand-in for the bucket and the public address: the request signature, the refusals, the upload's order,
  retries, pruning and the live check).

### `test:demo:browser`

It uses a Chrome profile and a relay of its own to exercise both 2D viewers and their shared navigation, live activity and location links.

A second Chrome with software WebGL (SwiftShader) then opens a generated two-region tileset on the 3D page and checks:

- the way from Leaflet to 3D and back to Leaflet, both regions drawn in their colors, no failed request, and the cache headers;
- the gestures, with real mouse, key and touch events: grab-pan with the point held under the cursor, right- and Ctrl-drag turn and tilt, Ctrl pressed and
  released mid-drag, held arrow keys turning, sliding and pitching, the tilt limits, wheel, pinch and double-click zoom toward the cursor, the compass and tilt
  buttons, the distance and terrain-clearance limits;
- a one-second reload after the index is replaced and a superseded tile deleted;
- the directory and labels: search by name and `X, Y`, the list's keys, a flight that keeps the heading and pitch and sets the destination the links carry,
  the bounds' faces and the absence of a top, the labels' overlap, distance fade and following a status change, and the layer switches shared with Leaflet both
  ways;
- loading, with a two-level tileset whose leaf requests the test holds back: the coarse parent draws first, the progress bar shows and its text and
  `aria-valuenow` are right, and the leaves replace the parent and the bar clears and announces it;
- the memory budget, with two such parents under a pinned `tileBudget`: coarser tiles with no hole, reported as such, full detail again up close, and the
  coarsest tiles even with no budget at all.

It ends by exporting a fixture and opening it under `/Anaximander2/` from a plain static server (`eng/test-demo-static.mjs`; `--site URL [--credits]` checks
any served snapshot instead).

Set `ANAX_DEMO_CHROME` to select a different Chrome executable. The 3D check retries only the machine's own failures (a lost GPU process or WebGL context, a
Chrome crash or silence, a load that ran out) on a fresh Chrome. It removes its temp folder however it ends unless `--keep-temp` or
`ANAX_DEMO_KEEP_TEMP=1` asks otherwise: see [building](building.md#browser-check-retries-and-temp-folder).

### `test:demo:database`

The database test builds its helper in a disposable folder and uses only a MySQL container of its own; it does not touch the grid's services. It checks
SELECT-only grants, offline names, user counts, ratings from routed databases, changed counts and ratings, older schemas, and that a failure reveals nothing.
See [ADR 0042](adr/0042-demo-region-labels-and-mysql-reader.md) for the database reader and [ADR 0052](adr/0052-linked-2d-map-demos.md) for the 2D viewers.

## Licenses

Leaflet is BSD-2-Clause. Its unmodified distribution, license, upstream URLs and SHA-256 inventory live in
[eng/map-demo/vendor/leaflet](../eng/map-demo/vendor/leaflet/). Keep the license with any copy of the demo. The wrapper and synthetic sample use the
repository license.

API references: [Leaflet 1.9.4](https://leafletjs.com/reference-1.9.4.html) and [CRS.Simple](https://leafletjs.com/examples/crs-simple/).
