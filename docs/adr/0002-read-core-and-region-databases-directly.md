# 0002. Read core and region databases directly

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: `b19449b`, author date 2016-08-18, committed 2016-08-21; DB reader foundation
- Responsible brief: 00; compatibility verification in 05/08
- Implementation: Observed at `cb1b245`; no database queries executed
- Supersedes: None
- Superseded by: None

## Context

Maps need membership, coordinates, terrain and prim data even when a region
process is offline. Source directly queries MySQL through DataReader. The
original reason for choosing direct SQL over a simulator export/API is not
recorded in the evidence inspected here.

## Decision

Record the implemented boundary: discover estate membership in the core database
through `estate_map`, optional RDB routing through `RdbHosts`/`RegionRdbMapping`,
and online registration/coordinates through a left join to `regions`. A missing
online registration is distinct from absent estate membership. Local-host routing
does not require explicit RDB mapping rows; `b268743` documents that requirement.

Read `regionsettings`/`terrain` and `prims`/`primshapes` directly from the selected
region database. Terrain is a 256×256 x-outer/y-inner sequence of BinaryReader
doubles, not a Thoosa protobuf payload. Prim data includes binary texture entries,
filtering and root/child transforms. The application reads source databases;
its writes are map files and local caches. Known locations can be recovered from
`by_uuid` output when offline rendering is configured.

## Consequences

The reader is coupled to actual Halcyon schema and serialized bytes. Left joins,
offline state and local-host fallback are load-bearing semantics. The removal
query currently selects `regionID` but orders/reads `region_id`; this is a
source-level inconsistency, not a reproduced database failure. Source read errors
and an authoritative empty membership must be distinguished before safe cleanup
can be claimed. New protections and MySqlConnector belong to brief 05.

## Evidence

- [RDBMap](../../Source/DataReader/RDBMap.cs),
  [Terrain](../../Source/DataReader/Entities/Terrain.cs),
  [Prim](../../Source/DataReader/Entities/Prim.cs),
  [Region](../../Source/DataReader/Entities/Region.cs),
  [offline coordinate recovery](../../Source/Anaximander/Program.cs), at `cb1b245`.
- `git show b19449b` includes the early reader and a message about per-RDB batching;
  it does not establish a motive for direct SQL itself.
- `git show b268743` (2019-01-27), message and diff: same-host mappings are optional.

### Additional author evidence recorded 2026-11-13

The author explained during brief 00 that Anax could render better tiles than
the region servers, support theming, run quickly and avoid requiring the region
to be online. This supplies the previously missing motivation for taking over
base-tile rendering and reading persisted data. It is retrospective first-person
testimony from this session, not a contemporaneous commit or a measured benchmark.
It does not establish the reason for each SQL/schema detail or prove offline
coverage for every state in the current implementation.
