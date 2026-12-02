# 0055. Limit Classic to Firestorm world-map capabilities

- Status: Accepted
- Date: 2026-12-01
- Kind: Change
- Supersedes parts of [0052](0052-linked-2d-map-demos.md),
  [0053](0053-classify-live-avatars.md), and [0054](0054-synthetic-demo-scale-and-sprites.md)
  that expose Leaflet-specific features in Classic.

## Decision

Use the Firestorm world map as Classic's feature ceiling. The Classic panel
uses name-based results, maturity, zoom, and selection and location controls.
Region labels follow Firestorm's default display, with offline regions tinted.
The Classic People layer subscribes to avatars and shows uniform green,
whole-meter position snapshots on Firestorm's 60-second refresh cadence.
Removals, opt-outs, and lost streams clear displayed state immediately. Show
People at Firestorm's region-detail scale. The two pages share the People
and Activity preference and retain the browser navigation links.

Keep the richer tile and live-layer controls in Leaflet. Leaflet shows
distinct people and bots, moving objects and vehicles, sprite rendering,
aggregation, and feed quality status. Both pages remain local browser demos
using the public tile catalog and connected live feed.

## Evidence

The local Firestorm source at `e5a7184ae2` supplies world-map search and slider
behavior in `llfloaterworldmap.cpp`, label and People rendering in
`llworldmapview.cpp`, and the People request interval in `llworldmap.cpp`.
Halcyon's world-map response supplies whole-meter avatar coordinates.

The demo's subscriber test checks the 60-second position refresh and immediate
removal. The Chrome browser suite checks both viewer routes, the shared People
preference, the restricted Classic controls, and Leaflet's overview density.
