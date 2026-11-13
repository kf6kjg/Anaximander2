# 0011. Preserve database formats and require authoritative snapshots for cleanup

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Brief 05 implemented; MySqlConnector and disposable MySQL compatibility/failure checks executed
- Supersedes: None; direct-read boundary in 0002 is retained
- Superseded by: None

## Context

Direct database reads support independently rendered maps, including offline
regions. Missing registration, removed membership and read failures have different
meanings. Tile cleanup can destroy good output if a failed/partial read is treated
as an empty membership. The existing removal query also has an identifier mismatch.

## Decision

Replace MySql.Data with MySqlConnector while preserving the read-only source-DB
boundary and persisted formats. Verify the actual Halcyon schema/writers, routing
joins, GUID/connection options, x-major terrain doubles, prim filters/transforms
and texture-entry bytes. Do not infer a Thoosa/protobuf terrain format from package
references or add a simulator dependency to obtain convenience types.

Build and validate refreshed state before publishing it. Failed, partial or
cancelled reads retain last known good state and cannot authorize deletion.
Only successful authoritative membership can drive removed-region cleanup;
offline/RegionStop is not estate deletion. Genuine empty success must be distinct
from failure. Give operations cancellation/deadlines and avoid shared-reader or
connection races.

Correct SQL identifiers against recorded schema evidence, preserving optional
same-host RDB mappings and offline coordinates. Exact fixture schema revision,
driver version/options and snapshot publication mechanics remain Proposed until
verified against writers and real MySQL execution. No source-database migration
is selected.

## Consequences

Safer refreshes require explicit failure state and schema-backed fixtures. Retaining
last good output may temporarily show stale maps during an outage; this is preferable
to authorizing deletion from incomplete evidence. Tests must distinguish missing
rows, removed estates, empty grids, offline registration and reconnect failures,
using separate core/region schemas rather than bypassing discovery with one table.

## Evidence

- [Historical boundary](0002-read-core-and-region-databases-directly.md),
  [RDBMap](../../Source/DataReader/RDBMap.cs),
  [terrain bytes](../../Source/DataReader/Entities/Terrain.cs),
  [prim bytes/transforms](../../Source/DataReader/Entities/Prim.cs), at `cb1b245`.
- `b268743` (2019-01-27) documents optional local-host mappings.
- Pending evidence: pinned Halcyon writer/schema revision, legacy binary fixtures,
  MySqlConnector option comparison, asymmetric terrain/rotated-child results and
  container-backed failure/cleanup tests. These checks have not run.

### Implementation evidence recorded 2026-11-13 (brief 05)

The [database port](../modernization/database-compatibility.md) uses cancellable
MySqlConnector reads, complete staged map publication and an authoritative cleanup
lease. All SQL remains read-only. Failed core/RDB/terrain/prim operations preserve
published state/output and revoke cleanup; successful empty membership is distinct.
Discovery/removal use estate_map.RegionID consistently and preserve offline estates.
The concrete snapshot/index/lease choice refines this decision without superseding
its accepted reasoning. Offline coordinate fallback and unknown-coordinate cleanup
withholding are explicit. Root joins independently preserve filtered-root transforms.

Exact [schema/writer provenance](../../tests/fixtures/database/provenance.json),
legacy-library texture bytes, asymmetric terrain and two independently routed
MySQL Testcontainers exercise the actual reader and a DB-backed Skia render.
[Tests](../../Source/UnitTests/Database/DatabaseTests.cs) cover routing, membership,
outages/reconnect, malformed/partial state, terrain/prim data and cancellation.
No Halcyon working-tree change or simulator assembly was introduced. Full
notification/process integration remains 07–08.
