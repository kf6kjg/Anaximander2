# 0054. Synthetic demo scale, region updates and sprites

- Status: Accepted
- Date: 2026-12-01
- Kind: Change
- Extends: [0052](0052-linked-2d-map-demos.md)
- Superseded in part by: [0055](0055-limit-classic-to-firestorm-world-map.md)

## Decision

Let `--sample-regions` set the number of regions in the launcher-owned
sample. The sample builds an aligned tile catalog and reuses deterministic
island imagery. One eighth of regions advance to their next registration
and presence state every two seconds. Open pages request changed fields
since the last sample revision. The next response can catch up after missed
polls. Both viewers keep the full search index and render only the visible
list rows and a small buffer. Status changes preserve the scroll position.

The synthetic crate and truck use top-down bitmaps drawn once at the base
tile's density. The scene's authored heading follows its velocity. The
browser uses the interpolated motion already in the live feed to rotate
each bitmap and composites at the object's size in meters. Ordinary
markers cover smaller map scales, unavailable headings and external feeds.
The two objects continue to pass through the existing live relay.
Synthetic offline regions suppress their activity overlay until registered
again. A launcher owns moving activity for up to four regions. The
scalable sample exercises registration and user count updates across the
whole catalog.

## Evidence

Headless Chrome 156 tested rotating 10 × 10 and 8 × 16 pixel sprites at the
sample's 256 px tile density and observed a live region-list update. At
10,000 regions, both pages found and scrolled to the final region while
mounting six desktop rows in Leaflet and five mobile rows in Classic.
Search and selection in that run took 31.4 and 2.7 ms respectively.
The uncompressed initial catalog was 2.35 MB. Scrolling retained its
position through status refreshes. These timings include selection and
map recentering on different viewports.
