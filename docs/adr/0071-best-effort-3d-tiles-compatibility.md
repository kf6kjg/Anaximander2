# 0071. Best-effort 3D Tiles compatibility; the output is shaped for our own page

- Status: Accepted
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Process
- Historical evidence: Not applicable
- Implementation: Not started. A policy for future 3D output choices. No published file changes with this record.
- Supersedes: in part, the "generic clients keep the baked tiles" constraint wherever it binds a choice:
  - [0067](0067-constant-quarter-metre-region-drape-stored-as-jpeg.md): the drape format chosen partly so that no fallback image is needed;
  - [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md): the baked water fallback as a requirement;
  - [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): the baked ring and far-ocean fallback as a requirement.

  Those records' implementations stand until a later change replaces them. Only the constraint behind them is relaxed.
- Superseded by: None
- Applied by: [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md): the tiles require `KHR_texture_basisu` and `KHR_mesh_quantization`, with no fallback for a client without them

## Context

Since ADR 0058, each 3D output choice has kept a generic 3D Tiles client's view intact. A client without our page was to see a complete, baked
picture. That rule has cost us:

- a baked water picture under the page's water (0068), and water values carried in `_` vertex attributes that other clients ignore;
- image formats limited to core glTF, because WebP and KTX2 would need fallback images (0067). KTX2 would halve texture memory on the page;
- the ocean published as server-side ring tiles, so a generic client sees it (0070). Their bytes grow with the grid;
- no required extensions.

The owner observed on 2026-12-16 that a realistic generic client for this output probably doesn't exist, and that no one would want to view it with
one. Anaximander produces the tiles and also ships the demo page that reads them.

## Decision

The owner's decision (2026-12-16): "we do best effort at staying 3D Tiles compatible, but … we don't limit ourselves. We have both ends of the pipe
here, and while our demo map viewer isn't intended for production it is a starting point others can use to make such."

- **Best effort, not a constraint.** The 3D output stays valid 3D Tiles 1.1 and glTF 2.0. Where staying compatible with other clients is cheap, we
  keep it. Where it would limit fidelity, bytes, memory or simplicity, we choose what serves our page and accept that other clients may show less or
  differ.
- **The demo page is the reference client.** It is not a production viewer. It is the working example a production viewer would start from. Every
  convention the page relies on goes in [docs/map-demo.md](../map-demo.md), so someone building their own viewer can implement it. That includes:
  - files outside the tileset, such as the look file;
  - attributes and property textures;
  - required extensions;
  - anything the page draws itself, such as a page-drawn ocean.
- **The other rules stand.** The artist-data rule (ADRs 0064 and 0069), owned names, retention, the torn-index rule, and the baked-lighting
  decision with its scoped page exceptions all still apply. This record changes only how much weight other clients carry.
- **Per decision.** Each later change that drops a fallback or requires an extension says so in its own ADR, and names what a generic client then sees.

## Consequences

- Choices previously ruled out can be reconsidered on their merits:
  - a page-drawn ocean, with one plain constant ocean tile for other clients (owner, 2026-12-16);
  - KTX2 or WebP textures without fallbacks;
  - water values in the look file instead of vertex attributes;
  - dropping the baked water picture.

  None is decided here.
- Another client may see less than our page, or something wrong, where a later ADR drops a fallback. That is accepted.
- docs/map-demo.md becomes part of the output contract for anyone building a viewer. Changes to page conventions must update it.
- The three.js spike (2026-12-16) can weigh page conventions without the fallback constraint.

## Evidence

- Owner decisions in conversation, 2026-12-16, recorded above.
- [ADR 0058](0058-terrain-and-water-3d-tiles.md), [0067](0067-constant-quarter-metre-region-drape-stored-as-jpeg.md),
  [0068](0068-view-dependent-demo-water-over-a-baked-fallback.md) and [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md) for the constraint as
  applied.
