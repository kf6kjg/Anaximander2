# 0011. Preserve database formats and require authoritative snapshots for cleanup

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Not started; current queries/driver have not been ported or exercised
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
