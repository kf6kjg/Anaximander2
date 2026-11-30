# Architecture decision records

This is Anaximander2's own numbered series. Read relevant records before changing
architecture, and update the record and this index alongside implementation.
[0000](0000-record-architecture-decisions.md) defines the process;
[template.md](template.md) is the starting point for a new record.

Accepted means the direction is selected, not that it builds, runs or has passed
tests. The Implementation field reports that separately. Proposed means an option
still needs evaluation. Retrospective records document
observed historical choices; they do not claim that an ADR was approved then.

The context and dated evidence describe the state at the time of each decision.
Historical terms such as “modern” and numbered briefs belong to those records.
Use the [documentation index](../README.md) for current operating and development
instructions. Retired checkpoint reports are linked at a fixed Git revision.

Records 0000–0018 were recorded on 2026-11-13; 0019–0023 on 2026-11-14.
Historical dates below are evidence dates,
not backdated recording dates. Source inspection uses `cb1b24541fe9557a32b47adc12b7855b0b630e11`,
fast-forwarded from the initial `13d6dd0` inspection baseline. Only six package manifests
changed between them (including RestSharp 106.12.0); application source did not.
No legacy build, listener, renderer or database was executed for these records.

| # | Decision | Status | Kind / evidence or implementation |
| --- | --- | --- | --- |
| 0000 | [Record architecture decisions](0000-record-architecture-decisions.md) | Accepted | Process |
| 0001 | [Separate batch and server cartographer](0001-separate-batch-and-server-cartographer.md) | Accepted | Retrospective; observed by 2017-01-01 |
| 0002 | [Read core and region databases directly](0002-read-core-and-region-databases-directly.md) | Accepted | Retrospective; 2016-08-18 onward |
| 0003 | [Render terrain and oriented prim bounds](0003-render-terrain-and-oriented-prim-bounds.md) | Superseded in scope by 0026 | Retrospective; 2017-01-01 onward; geometry/selection replaced |
| 0004 | [Use Chattel for texture access](0004-chattel-texture-access.md) | Accepted | Retrospective; 2017-03-11 |
| 0005 | [Coordinate tiles and zoom hierarchy](0005-coordinate-tiles-and-zoom-hierarchy.md) | Accepted | Retrospective; 2017-01-07 onward |
| 0006 | [HTTP rules and change notifications](0006-http-rules-and-change-notifications.md) | Accepted | Retrospective; 2016-08-22 onward |
| 0007 | [Predecessor cartographer lineage](0007-predecessor-cartographer-lineage.md) | Accepted | Retrospective; predecessor evidence from 2014 |
| 0008 | [Modern .NET toolchain and projects](0008-modern-dotnet-toolchain-and-projects.md) | Accepted | SDK projects; Debug/Release and Linux publish/process smoke verified |
| 0009 | [Verified Halcyon library snapshots](0009-verified-halcyon-library-snapshots.md) | Accepted | Bridge, publish/assembly hashes and independent Linux rendering verified |
| 0010 | [Task-based assets and Skia rendering](0010-task-based-assets-and-skia-rendering.md) | Accepted | Linux rendering, asset deadlines, atomic output and native workload tested |
| 0011 | [Database compatibility and authoritative snapshots](0011-database-compatibility-and-authoritative-snapshots.md) | Accepted | MySqlConnector, staged snapshots/cleanup leases and two-server MySQL checks implemented |
| 0012 | [Kestrel contract and bounded updates](0012-kestrel-http-contract-and-bounded-updates.md) | Accepted | Kestrel protocol/auth/TLS and bounded single-worker HTTP tests implemented |
| 0013 | [TOML transition and cooperative lifecycle](0013-toml-transition-and-cooperative-lifecycle.md) | Accepted | Typed TOML, conversion, lifecycle and changed-row notification matrix tested |
| 0014 | [Reproducible source builds and distribution](0014-reproducible-source-builds-and-distribution.md) | Accepted | Clean source packaging, extracted runtime verification and GitHub Actions; hosted execution requires owner provisioning |
| 0015 | [Evaluate lossless raw-cache migration](0015-lossless-raw-cache-migration.md) | Superseded by 0017 | Evaluation concluded; versioned PNG selected |
| 0016 | [Evaluate telemetry retention or retirement](0016-telemetry-retention-or-retirement.md) | Superseded by 0020 | Custom client/reporter retired; explicit local logging tested |
| 0017 | [Bound decoded colors and version PNG zoom caches](0017-skia-ownership-and-png-zoom-caches.md) | Accepted | Scoped TIFF supersession, ownership and lossless partial-update checks |
| 0018 | [Serialize completed updates and hold output leases](0018-update-queue-and-output-lease.md) | Accepted | FIFO capacity/overload, cancellation/draining and portable lease mechanisms |
| 0019 | [Typed configuration and incremental refresh](0019-typed-configuration-and-incremental-refresh.md) | Accepted | Parser/precedence, old/new ancestors, safe cleanup and failure recovery tested |
| 0020 | [Retire legacy telemetry](0020-retire-legacy-telemetry.md) | Accepted | Retired client/reporter/config, published local logging verified |
| 0021 | [Isolated service integration](0021-isolated-service-integration.md) | Accepted | Real WHIP, MySQL and source-isolated published processes tested |
| 0022 | [Container image and health probes](0022-container-image-and-health-probes.md) | Accepted | Standard GHCR image, lifecycle probes and inherited Compose HEALTHCHECK |
| 0023 | [Local development and watched containers](0023-local-development-and-watched-containers.md) | Accepted | Host hot reload/restart and watched runtime container/health verified against disposable MySQL |
| 0024 | [Top-down visibility](0024-top-down-visibility.md) | Accepted | Brief 01; alpha, terrain depth, water and omit-if-uncertain contract; see execution record for verification |
| 0025 | [Private processed region files](0025-private-processed-region-store.md) | Accepted | Brief 01; bounded sorted files, checksum, private configuration and lifetime lease; see execution record |
| 0026 | [Coarse parametric surfaces and depth](0026-coarse-prim-meshes-and-depth.md) | Accepted | Brief 01; shape reads, managed profile/path adapter and single renderer; see execution record |
| 0027 | [Area-averaged texture mips](0027-area-averaged-texture-mips.md) | Accepted | Brief 01 step 3 in progress; scoped supersession of single-color retention in 0017; see execution record |
| 0028 | [Decode textures as stored](0028-decode-textures-as-stored.md) | Accepted | Owner decision; managed CoreJ2K, partial decodes are ordinary successes; supersedes the decoder part of 0027; see execution record |
| 0029 | [Viewer-faithful sculpt geometry](0029-viewer-faithful-sculpt-geometry.md) | Accepted | Brief 01 step 4; viewer sampling rules, footprint-based detail, omit instead of fallback; refines 0026 for sculpts; see execution record |
| 0030 | [Meshes, materials and processed geometry](0030-meshes-materials-and-processed-geometry.md) | Accepted | Brief 01 step 5; high-LOD meshes with exact simplification, source-texel alpha masks, durable sculpt/mesh/mask groups (processor version 4); refines 0025 and 0027; see execution record |
| 0031 | [Removed settings fail loading, convert with a note](0031-removed-settings-fail-loading-but-convert.md) | Accepted | Refines 0013 and 0026; removed keys name their replacement, and the INI converter drops them with a note; see configuration docs |
| 0032 | [Environment change notification](0032-environment-change-notification.md) | Accepted | Brief 04 stage N; adds the Environment category and EnvironmentUpdate rule; scoped amendment of 0006 |
| 0033 | [Region environment frame and water](0033-region-environment-frame-and-water.md) | Accepted | Brief 04 stages R and E1; opt-in midday frame, bounded LLSD parser, script overrides, default calibration, Firestorm water fog; refines 0024 water when enabled; not verified against a live Halcyon |
| 0034 | [Environment light and haze](0034-environment-light-and-haze.md) | Accepted | Brief 04 stages E2 and E3; pure light grade (hillshade, night, emissive exemption, prim lights from ExtraParams 0x20) and overhead haze, calibrated to the default frame, with prim lights from a dedicated light-only query (amended 2026-11-28); extends 0033; not compared with a viewer |
| 0035 | [Environment shadows from a height field](0035-environment-shadows-from-a-height-field.md) | Accepted | Brief 04 stage E4; the rasterizer's visible-opaque top surface captured as a height field, an O(pixels) shadow-plane sweep along the light, the direct term only removed from the E2 grade; extends 0034; not compared with a viewer |
| 0036 | [Parcel environments as a per-pixel frame field](0036-parcel-environments-as-a-per-pixel-frame-field.md) | Accepted | Brief 04 stage E5; bounded read of parcel environments and land bitmaps behind the region's allow_parcel_override, a 4 m cell table of at most 32 distinct frames, hard seams, per-pixel E1 to E4 with one shadow sweep per light direction (at most 4); extends 0033 to 0035; not verified against a live Halcyon or a viewer |
| 0037 | [Delayed Environment renders](0037-delayed-environment-renders.md) | Accepted | Brief 04; an Environment-only notification renders after a fixed coalescing window (default 600 s, `[Server] EnvironmentRenderDelaySeconds`, 0 = immediate) and is acknowledged as scheduled; other categories render immediately and cancel the window; extends 0032 with a scoped exception to the completion rule in 0012 and 0018; unit and HTTP contract tests only, not run in a live server |
| 0038 | [Exclude moving prims by their real flags](0038-exclude-moving-prims-by-real-flags.md) | Accepted | Corrects the 2017 flag rule: Physics, Temporary and TemporaryOnRez (0x60000001) on the prim or its root keep a prim off the map and out of night lighting; group-owned and transferable no longer exclude; owner-confirmed; not checked against a live database |
| 0039 | [Linden plants as top-down templates](0039-linden-plants-as-top-down-templates.md) | Accepted | Brief 05 stages T1 to T3 (trees and grass); viewer-run generator in `eng/plant-templates/` (LGPL, outside packages) writes a committed species and skeleton table; fresh tree templates with leaf cards that turn about their branch axis toward the map camera; refines 0026 and 0030 for plants; geometry query, renderer trees and grass (renderer-side scale filter, fixed seeded 32-blade grass layout in `eng/plant-templates/grass-layout/`, plant alpha-mask faces cut at the sampled alpha, refining 0030 and 0035 for plants, own triangle shares); synthetic fixtures only; not compared with a viewer, a live database or a grid asset store |
| 0040 | [Live map wire protocol: protobuf over WebSocket](0040-live-map-wire-protocol.md) | Accepted | Brief 03 stage A; proto3 schema with fixed-width motion records, WebSocket without compression, /updateregion key model for producers, public subscribers; specification and vectors in docs/live-map; codec and stand-in producer (stage B) and the relay (stage C, [0045](0045-live-map-relay.md)) built from it and exercised end to end; no Halcyon producer or browser subscriber yet |
| 0041 | [Independent Leaflet demo](0041-independent-leaflet-demo.md) | Accepted; extended by 0042 | Standalone read-only 2D viewer, local mise launcher and bundled Leaflet; no-database restriction superseded in scope |
| 0042 | [Demo region labels and MySQL reader](0042-demo-region-labels-and-mysql-reader.md) | Accepted | Bold southwest labels; isolated read-only MySQL metadata helper; no simulator dependencies; verification recorded in the ADR |
| 0043 | [Light and shadow every region, the default environment included](0043-light-and-shadow-every-region.md) | Accepted | Change; owner 2026-11-29; `[Environment] Enabled` lights and shadows every frame incl. the default (default water keeps the palette; flat default ground unchanged; `Enabled=false` stays the old path); replaces only the default-frame "as before / skipped" parts of 0033-0036; 4096 px cost measured; not viewer-compared |
| 0044 | [Keep a prim when any axis is larger than a metre](0044-keep-prims-with-any-large-axis.md) | Accepted | Change; owner 2026-11-29; geometry query keeps `GREATEST(ScaleX,ScaleY,ScaleZ) > 1.0` (was every axis); replaces the non-plant size test stated in 0034 and carried by 0039; dev-grid counts and renders; Halcyon's own taint rule unchanged |
| 0045 | [Live map relay: a separate executable that drops stale data](0045-live-map-relay.md) | Accepted | Change; Brief 03 stage C; `LiveMap.Relay` executable apart from the renderer, per-subscriber coalescing from region state instead of queues, public identity-free feed, /updateregion keys, fixed control (ladder policy is stage D); in-process and process tests with the stand-in producer; open readings in docs/live-map/stage-c-gaps.md; amended after reviews 02 and 03 (ends before stale at every zoom, lock-free fan-out, token-bucket bounds with drift and pause tolerance, budgets for anonymous work that never delay hides, relay batch cadence on its own clock, one configured forwarding header; decisions R2-1 to R2-4); no load numbers, release verification or Halcyon producer |
| 0046 | [Live map quality policy: needs at once, load down fast and up slowly](0046-live-map-quality-policy.md) | Accepted | Change; Brief 03 stage D; pure deterministic ladder policy in the relay (steps 0-8 with kinds dropped emitters, physical, vehicles), region step = poorer of subscribers' richest need (zoom ceiling) and a load step (fewest subscribers first, down every 2 s, up one step per 30 s after 30 s clear), one control in flight with deadline grace, slow subscribers made coarser before the budget close; amended after reviews 02 and 03 (need dwell and control interval, per-region up pacing, producers stepped only on inbound evidence with the heaviest subscriber addresses squeezed for outbound or CPU load, R2-5); provisional constants; policy, in-process and process tests; no load numbers |
| 0047 | [Light projectors as textured frustum lights](0047-projectors-as-textured-frustum-lights.md) | Accepted | Change; Brief 04 P1+P2, owner 2026-11-29; viewer-faithful 0x40 read; frustum, legacy diffuse and ambiance from Firestorm e5a7184a; texture via the existing cache summary, missing/undecodable = constant 0x7f grey; ranking unchanged (unaimable projectors dropped before the cap); light query adds own rotation and scale; P2: every projector shadowed by its own 256² perspective depth map (receiver-plane depth) over the picture's opaque triangles it sees, plus terrain casting onto terrain and prims by an exact march over the picture's surface (no sampling-mismatch acne); diffuse only; per-tile budget on seen triangles fails the tile; amended after review 03; dev-grid 512 px before/after; not viewer-compared |
| 0048 | [`[Environment] Enabled` follows the grid's EEP schema](0048-environment-auto-detects-eep.md) | Accepted | Change; owner 2026-11-29; `Enabled` is `true`, `false` or `"auto"` (default auto): auto is on when at least one distinct region database has `region_environment` (read-only `SELECT 1 ... LIMIT 0` probe, not information_schema), false for the run with a sanitized warning if none can be asked, re-asked at each membership refresh in server mode; one resolved value read by renderer and scheduler; amends only the defaults stated in 0033, 0037 and 0043; dev-grid and disposable-MySQL runs; not run on an operator grid or across a live refresh |

Links to `../halcyon` and `../Anaximander` are local evidence links and require
those sibling checkouts. The decisions themselves are recorded here so reading
them does not depend on those folders surviving. Execution plans and progress
reports are separate from this architectural record.

The [project history](../history.md) summarizes lineage and explains how to retrieve
earlier inventories and verification reports from Git.
