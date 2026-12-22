# 0052. Linked 2D map demos with live activity and location links

- Status: Accepted
- Date: 2026-12-01
- Kind: Change
- Supersedes: [0041](0041-independent-leaflet-demo.md) for single-viewer and
  static-only scope
- Extends: [0042](0042-demo-region-labels-and-mysql-reader.md) and
  [0040](0040-live-map-wire-protocol.md)
- Extended by: [0053](0053-classify-live-avatars.md), activity shown in both demos
- Extended by: [0054](0054-synthetic-demo-scale-and-sprites.md), sample size,
  region updates and sprites
- Superseded in part by: [0055](0055-limit-classic-to-firestorm-world-map.md)
- Extended by: [0059](0059-3d-demo-page-with-cesiumjs.md), a third viewer, the 3D page
- Extended by: [0089](0089-a-published-static-snapshot-of-the-demo.md), a published static snapshot of the viewers (the launcher stays on loopback)

## Decision

Keep Leaflet as the default demo and add a Firestorm-inspired Classic World Map
using Canvas 2D. The two viewers use one public catalog, metadata polling, camera
coordinates and destination controls. Shared viewer links carry the center,
zoom and destination in their URL fragments. Destinations use a configured
public grid login authority, a region name from the catalog, and local X/Y/Z.
The handoff is a Firestorm OpenSim location link opened by the user.

Keep the launcher on loopback and the tile allowlist read-only. Both pages use
one browser subscriber for the public live-map protocol. The launcher allows
the configured subscriber origin in the pages' connection policy. In synthetic
mode, the launcher owns a temporary .NET helper that hosts the existing relay
and stand-in producers. It binds an ephemeral loopback port and generates the
producer key in memory. The raster and database data paths stay separate from
the live feed. The executable and its dependencies belong to local demo tooling.

The browser drops old stream state on disconnect and while the tab is hidden.
It renders one batch behind and removes entities when their removal arrives.
It uses the relay's advertised subscription limits, with a local ceiling of
4,096 tracked regions. Browser WebSocket APIs control the extension offer and
which close codes JavaScript can send. The client rejects negotiated extensions
and reports reserved error codes through application close code 4000.

## Evidence

- Node tests replay the subscriber wire and session vectors, including stream
  rollover, coalescing, paused/stale/gone, visibility resets and aggregation.
- Headless Chrome 156 exercised both demo URLs, bidirectional navigation and
  destination transfer, an independently opened tab, movement and opt-out
  removal through the relay, density at overview, hidden-tab recovery, an
  external relay URL, and map browsing after relay loss.
- The browser generated the same location link on both pages for a Unicode
  region name, nondefault port and edited local coordinates. Desktop dispatch
  was unavailable on the verification host because it has no registered
  `hop://` handler.
- Both pages loaded the development grid's existing 1024 px output at device
  scale 2, with 13 regions and 64 ocean-ring tiles. The live and Unicode
  handoff checks used the owned browser fixtures.
- The disposable MySQL fixture passed the demo's read-only label checks.
