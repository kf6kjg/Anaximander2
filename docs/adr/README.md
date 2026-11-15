# Architecture decision records

This is Anaximander2's own numbered series. Read relevant records before changing
architecture, and update the record and this index alongside implementation.
[0000](0000-record-architecture-decisions.md) defines the process;
[template.md](template.md) is the starting point for a new record.

Accepted means the direction is selected, not that it builds, runs or has passed
tests. The Implementation field reports that separately. Proposed means an option
still needs evaluation. Retrospective records document
observed historical choices; they do not claim that an ADR was approved then.

Records 0000–0018 were recorded on 2026-11-13; 0019–0022 on 2026-11-14.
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
| 0003 | [Render terrain and oriented prim bounds](0003-render-terrain-and-oriented-prim-bounds.md) | Accepted | Retrospective; 2017-01-01 onward |
| 0004 | [Use Chattel for texture access](0004-chattel-texture-access.md) | Accepted | Retrospective; 2017-03-11 |
| 0005 | [Coordinate tiles and zoom hierarchy](0005-coordinate-tiles-and-zoom-hierarchy.md) | Accepted | Retrospective; 2017-01-07 onward |
| 0006 | [HTTP rules and change notifications](0006-http-rules-and-change-notifications.md) | Accepted | Retrospective; 2016-08-22 onward |
| 0007 | [Predecessor cartographer lineage](0007-predecessor-cartographer-lineage.md) | Accepted | Retrospective; predecessor evidence from 2014 |
| 0008 | [Modern .NET toolchain and projects](0008-modern-dotnet-toolchain-and-projects.md) | Accepted | SDK checkpoint complete — Debug/Release, 73 tests, fresh Linux publish/process smoke |
| 0009 | [Verified Halcyon library snapshots](0009-verified-halcyon-library-snapshots.md) | Accepted | Modernization; bridge, production publish/assembly hashes and independent Linux rendering verified |
| 0010 | [Task-based assets and Skia rendering](0010-task-based-assets-and-skia-rendering.md) | Accepted | Modernization; Linux rendering, asset deadlines, atomic output and native workload tested |
| 0011 | [Database compatibility and authoritative snapshots](0011-database-compatibility-and-authoritative-snapshots.md) | Accepted | MySqlConnector, staged snapshots/cleanup leases and two-server MySQL checks implemented |
| 0012 | [Kestrel contract and bounded updates](0012-kestrel-http-contract-and-bounded-updates.md) | Accepted | Kestrel protocol/auth/TLS and bounded single-worker HTTP tests implemented |
| 0013 | [TOML transition and cooperative lifecycle](0013-toml-transition-and-cooperative-lifecycle.md) | Accepted | Brief 07 complete — typed TOML, conversion, lifecycle and changed-row notification matrix |
| 0014 | [Reproducible source builds and distribution](0014-reproducible-source-builds-and-distribution.md) | Accepted | Brief 09; clean source packaging, extracted runtime verification and GitHub Actions; hosting pending |
| 0015 | [Evaluate lossless raw-cache migration](0015-lossless-raw-cache-migration.md) | Superseded by 0017 | Evaluation concluded; versioned PNG selected |
| 0016 | [Evaluate telemetry retention or retirement](0016-telemetry-retention-or-retirement.md) | Superseded by 0020 | Custom client/reporter retired; explicit local logging tested |
| 0017 | [Bound decoded colors and version PNG zoom caches](0017-skia-ownership-and-png-zoom-caches.md) | Accepted | Brief 04; scoped TIFF supersession, ownership and lossless partial-update checks |
| 0018 | [Serialize completed updates and hold output leases](0018-update-queue-and-output-lease.md) | Accepted | Brief 06; FIFO capacity/overload, cancellation/draining and portable lease mechanisms |
| 0019 | [Typed configuration and incremental refresh](0019-typed-configuration-and-incremental-refresh.md) | Accepted | Brief 07; parser/precedence, old/new ancestors, safe cleanup and failure recovery tested |
| 0020 | [Retire legacy telemetry](0020-retire-legacy-telemetry.md) | Accepted | Brief 07; retired client/reporter/config, published local logging verified |
| 0021 | [Isolated service integration](0021-isolated-service-integration.md) | Accepted | Brief 08; real WHIP, MySQL and source-isolated published processes |
| 0022 | [Container image and health probes](0022-container-image-and-health-probes.md) | Accepted | Standard GHCR image, lifecycle probes and inherited Compose HEALTHCHECK |

Links to `../halcyon` and `../Anaximander` are local evidence links and require
those sibling checkouts. The decisions themselves are recorded here so reading
them does not depend on those folders surviving. Execution plans and progress
reports are separate from this architectural record.

The 2026-11-14 brief 10 audit adds [history](../history.md) and external issue/PR
triage, including actual wiki and experimental branch inspection. These findings
confirm existing records 0001–0007; they do not invent another historical decision.
