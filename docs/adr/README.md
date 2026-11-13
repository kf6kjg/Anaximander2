# Architecture decision records

This is Anaximander2's own numbered series. Read relevant records before changing
architecture, and update the record and this index alongside implementation.
[0000](0000-record-architecture-decisions.md) defines the process;
[template.md](template.md) is the starting point for a new record.

Accepted means the direction is selected, not that it builds, runs or has passed
tests. The Implementation field reports that separately. Proposed means an option
still needs evaluation by its responsible brief. Retrospective records document
observed historical choices; they do not claim that an ADR was approved then.

All records were recorded on 2026-11-13. Historical dates below are evidence dates,
not backdated recording dates. Source inspection uses `cb1b24541fe9557a32b47adc12b7855b0b630e11`,
fast-forwarded from the briefs' `13d6dd0` baseline. Only six package manifests
changed between them (including RestSharp 106.12.0); application source did not.
No legacy build, listener, renderer or database was executed for these records.

| # | Decision | Status | Kind / responsible work |
| --- | --- | --- | --- |
| 0000 | [Record architecture decisions](0000-record-architecture-decisions.md) | Accepted | Process; brief 00 |
| 0001 | [Separate batch and server cartographer](0001-separate-batch-and-server-cartographer.md) | Accepted | Retrospective; observed by 2017-01-01 |
| 0002 | [Read core and region databases directly](0002-read-core-and-region-databases-directly.md) | Accepted | Retrospective; 2016-08-18 onward |
| 0003 | [Render terrain and oriented prim bounds](0003-render-terrain-and-oriented-prim-bounds.md) | Accepted | Retrospective; 2017-01-01 onward |
| 0004 | [Use Chattel for texture access](0004-chattel-texture-access.md) | Accepted | Retrospective; 2017-03-11 |
| 0005 | [Coordinate tiles and zoom hierarchy](0005-coordinate-tiles-and-zoom-hierarchy.md) | Accepted | Retrospective; 2017-01-07 onward |
| 0006 | [HTTP rules and change notifications](0006-http-rules-and-change-notifications.md) | Accepted | Retrospective; 2016-08-22 onward |
| 0007 | [Predecessor cartographer lineage](0007-predecessor-cartographer-lineage.md) | Accepted | Retrospective; predecessor evidence from 2014 |

The implementation briefs live outside this repository in
`../anaximander2-modernization/`. Their numbers identify responsibility, not this
series' numbering. Links to that folder and `../halcyon` are local evidence links;
they require those sibling checkouts (also `../Anaximander` for predecessor evidence).
The decisions themselves are recorded here
so reading them does not depend on those folders surviving.
