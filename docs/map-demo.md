# Local 2D map demo

Start the independent Leaflet viewer from the repository root:

```sh
mise run demo
```

Open the printed `http://127.0.0.1:8765` URL. Leaflet 1.9.4 is bundled locally.
The sample and image-only mode need Python 3.12+. MySQL labels also use the
pinned .NET SDK: the launcher builds its small metadata reader automatically
under ignored `artifacts/demo-metadata`. It references only Configuration and
the existing MySqlConnector package, outside the solution; no Halcyon snapshot
or simulator dependency is needed. The first build needs NuGet access or a
populated package cache. Stop with Ctrl+C.

The launcher selects `./maptiles`, then `$ANAX_DEV_ROOT/host/maps`, then
`$ANAX_DEV_ROOT/host/maptiles` (dev root defaults to `artifacts/dev`). It uses the
first existing directory, even if empty. If none exists, it uses a clearly
labeled synthetic sample generated in memory. It never creates, modifies,
cleans or generates application output.

Select output explicitly, or force the sample:

```sh
mise run demo -- --maps /absolute/path/to/public/maptiles
mise run demo -- --maps /absolute/path/to/public/maptiles --config /path/to/Anaximander.toml
ANAX_DEMO_MAP_ROOT=/absolute/path/to/public/maptiles mise run demo
mise run demo -- --sample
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
`--port 0` chooses a free port and prints it.

Pan, scroll/pinch to zoom, select a region from the sidebar or the map, and use
**Fit all regions** to return to the overview. Enter a region name or `X, Y`
to find a base region. Region boundaries and labels can be toggled; the footer
shows the cursor's grid/local coordinates and a meter scale. Keyboard focus on
the map enables arrow-key panning and `+`/`-` zoom. The sidebar becomes a compact
horizontal list on small screens. **Refresh** rescans the output and reloads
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
Missing settings give an unknown rating. The registration's `access` value is
not used as a substitute. Older cores without `region_definitions` still supply
online details; offline details absent from those schemas remain unknown.

This is database registration/presence status, not a reachability probe: stale
registrations or agent rows have the same limitations as the grid's own DB
state. A database error shows a warning and unknown status/counts, while the map
images remain usable. `/api/regions` refreshes the labels every 15 seconds while
the page is visible, with a five-second in-memory backend cache. It does not
reload the map raster or implement Brief 03's live overlay.

The adapter uses Leaflet's `CRS.Simple` in grid meters: east is +X, north is +Y,
and Leaflet zoom 0 corresponds to Anax zoom 1. For a Leaflet tile `(x, y, z)`,
Anax zoom is `1-z`, the region span is `2^-z`, grid X is `x * span`, and grid Y
is `(-y-1) * span`. Native zoom stops at region detail, with higher zooms
magnifying the rendered tile. Missing pyramid levels use an available ancestor
or compose available descendants, preserving north-up placement. Overview
framing uses base-region extents rather than the ocean padding of ancestors.

The server binds only to loopback. It serves the page's fixed asset list,
`/api/map` (a public tile catalog), `/api/regions` (label fields), recognized public tile filenames and the
configured ocean image. No directory listings, arbitrary output files, UUID
lookups, raw caches or configuration files are exposed. Requests open regular
files read-only with descriptor-relative traversal and no symlink following;
an atomic tile replacement does not change an already opened reader. There is
no renderer connection, output lease or write endpoint. Database credentials,
raw errors, region routes and private configuration are never sent to browsers.
This is local development tooling, outside the solution and published service.

Only the Leaflet 2D viewer is implemented. The custom viewer, 3D output and
Brief 03 live subscription remain outside this change. No activity dots are
fabricated, and this demo makes no claim that those pipelines are verified.

Verification:

```sh
mise run test:demo
mise run test:demo:database  # Docker: owned, disposable pinned MySQL fixture
```

This uses Python's standard library and Node 20.12+ for the coordinate tests;
Node is only needed for tests, not the launcher. The checks exercise HTTP
read-only access, traversal/symlink/FIFO denial, tile discovery, refresh,
replacement-safe reads, filename overrides, vendor hashes, coordinate edges,
zoom inversion and north-up fallback composition. Browser verification uses a
disposable Playwright harness and installed Chrome; it is separate from the
container-backed application integration suite. See [ADR 0041](adr/0041-independent-leaflet-demo.md)
for execution evidence and scope.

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
