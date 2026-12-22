# 0041. Independent read-only Leaflet map demo

- Status: Accepted
- Date: 2026-11-29
- Kind: Change
- Implementation: `eng/demo.py`, `eng/map-demo/`, mise tasks and [operator notes](../map-demo.md);
  verification evidence below
- Supersedes: None; extends the public tile consumer boundary of 0001/0005
- Superseded by: [0042](0042-demo-region-labels-and-mysql-reader.md) for the
  no-database limitation, and [0052](0052-linked-2d-map-demos.md) for the
  single-viewer and static-only demo scope. File serving and image-only/sample operation remain.
- Superseded in part by: [0089](0089-a-published-static-snapshot-of-the-demo.md), "not a production static host": the launcher stays local, and a
  separate static export of it is published

## Context

The demo map viewers are independent of the production
service. The owner requested that work, then explicitly reduced it first to
2D and finally to only the Leaflet viewer. This request does not authorize the
3D exporter, a custom viewer or the remaining work. The live protocol
is specification-only ([0040](0040-live-map-wire-protocol.md)); no relay exists.
Public 2D tiles already exist and have a local grid coordinate contract
([0005](0005-coordinate-tiles-and-zoom-hierarchy.md)).

## Decision

Use bundled Leaflet 1.9.4 with a small grid/zoom adapter and a Python standard
library, loopback-only HTTP server launched by `mise run demo`. Keep this
tooling outside `Anaximander.slnx`, the application's dependency graph, runtime
configuration and release publication. Serve recognized public PNG/JPEG tiles
from a selected output directory read-only, plus an explicit list of demo
assets. Deny traversal, symlinks, nonregular files and private/cache directories.
Do not participate in the writer's output lease; open file descriptors keep
per-file atomic replacement safe for readers. Refresh is an explicit public
directory rescan, without invoking Anaximander or any notification routes.

Leaflet uses `CRS.Simple` in grid meters, with north-up Y and inverted zoom
numbering. Missing pyramid levels fall back to a containing ancestor or
available descendants. Use existing ocean images and frame base-region extents.
Provide coordinate lookup, region selection, grid/label switches, an actual
meter scale and responsive keyboard-accessible controls. If no map directory
exists, offer a clearly labeled, deterministic in-memory sample. Bundle the
library with its BSD-2-Clause license and source/hash inventory so launch is
offline and needs neither a package install nor a .NET build.

## Consequences

No simulator references, service changes, asset reads or operator file writes
are needed. Python/Linux file-opening semantics match this repository's tested
platform. Node is needed only for the demo's coordinate test task. This is a
local demo, not a production static host. No 3D rendering or live subscriber is
implemented, and this change supplies no acceptance evidence for those stages.
The two-viewer demo remains incomplete by deliberate owner scope reduction.

## Evidence

- User request and explicit scope reductions, 2026-11-29.
- [ADR 0001](0001-separate-batch-and-server-cartographer.md) keeps static public
  serving separate from the cartographer's notification API.
- [Leaflet stable API](https://leafletjs.com/reference-1.9.4.html) and
  [CRS.Simple tutorial](https://leafletjs.com/examples/crs-simple/) describe the
  map/grid primitives used by the adapter.

### Execution, 2026-11-29

- `mise run test:demo`: all 7 HTTP/filesystem/vendor tests and 4 coordinate
  tests passed. Checks use owned temporary data; existing output is never cleaned.
- The actual `mise run demo` launcher printed its URL and served both the
  built-in 16-region sample and the existing local 13-region, 45-tile output.
- Installed Chrome, driven by a disposable Playwright harness, loaded both
  maps without JavaScript/console errors or any external asset requests.
  Checked painted native terrain pixels, north/east label placement, map click,
  coordinate lookup and missing-coordinate feedback, grid/label toggles,
  zoom/scale changes, fit, refresh preserving selection and dismissal.
- Desktop 1440×1000 and mobile 390×844 loads and selections passed; the mobile
  document had no horizontal overflow. Screenshots were inspected from the
  disposable workspace, outside operator output.
- An owned empty map directory showed its empty state; adding a synthetic
  tile and refreshing discovered/framed it. An injected catalog HTTP 503
  showed an error; removing the failure and refreshing recovered the map.
- `git diff --check`, Python compilation and JavaScript syntax checks passed.
  The .NET builds and Docker integration suite were not run: no solution or
  service code/dependencies changed. This is browser-demo evidence only.

## Amendment 2026-11-30

"Use existing ocean images" is refined: the ocean image is now painted repeating
once per region under and around tiles instead of being a fixed-size background,
and ring tiles are ocean imagery rather than regions. The tile server adds
ETag/Last-Modified conditional responses and a port fallback; the file boundary
(fixed assets, recognized tile names, hidden names refused) is unchanged. Details
and evidence: [0042 amendment](0042-demo-region-labels-and-mysql-reader.md#amendment-2026-11-30-ocean-ring-ocean-tile-and-1024-px-output).
