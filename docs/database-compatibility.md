# Halcyon database compatibility

DataReader uses MySqlConnector. It issues SELECTs only; schemas are neither
migrated nor written by the application. Schema/table/column names and terrain/
texture bytes come from the recorded Halcyon writers and dumps, not a simulator
assembly. The [fixture provenance](../tests/fixtures/database/provenance.json)
records source file hashes, observed HEAD, legacy texture package and MySQL digest.
Use the recorded file hashes when comparing schema/writer revisions.

## Connections and operations

MasterDatabaseConnectionString selects the core schema.
RDBConnectionStringPartial selects region credentials/schema/options. An unmapped
region uses the core server, including its nondefault port unless the partial
explicitly configures a port. Mapped RdbHosts.host_name selects the host; an optional
host:port endpoint is supported (including bracketed IPv6). The partial's Server
or legacy {0} placeholder is replaced through MySqlConnectionStringBuilder, not
string splitting/concatenation. Empty partial selects the core connection for
collocated tables. Server/Host/Data Source aliases work through the driver builder.

GUID parameters are explicit D-format strings for Halcyon's varchar/char UUID
columns. GuidFormat defaults to Char36 unless explicitly configured or OldGuids
is supplied; no binary-GUID storage migration is performed. PersistSecurityInfo is
false. Each operation owns and asynchronously disposes its connection/reader;
pooling follows the configured driver options, without sharing active readers.
Errors expose a sanitized operation/code, with no raw connection string or nested
driver exception. Optional fields only accept DBNull; missing columns/conversion
failures no longer silently become zero or an empty successful result.

Review old MySql.Data options against the official
[connection options](https://mysqlconnector.net/connection-options/) and
[migration guide](https://mysqlconnector.net/tutorials/migrating-from-connector-net/).
Do not transplant provider-specific options blindly. Review OldGuids versus
GuidFormat, SSL mode/certificates, zero-date handling, connection reset and pooling
against the actual database. No SSL bypass or authentication change is introduced.
The cartographer's read-only schema requires no zero-date conversion for selected
fields. Unsupported connection options fail with migration guidance.

Database.CommandTimeoutSeconds defaults to 30, validated 1..3600. Each refresh,
terrain or prim read has a linked cancellation deadline spanning the operation;
commands also use that timeout and cancellation tokens. Caller shutdown/render
tokens propagate through real DB reads. Scalar results and fully parsed rows are
checked before acceptance, including cancellation racing a successful driver
return. [Driver cancellation](https://mysqlconnector.net/overview/command-cancellation/)
can involve a separate cancellation connection; network failure still needs the
driver's connection/cancellation timeouts. There is no blind retry on a partially
consumed/shared reader. A later refresh can reconnect.

## Authoritative discovery and safe cleanup

Discovery starts from estate_map.RegionID and LEFT JOINs RegionRdbMapping,
RdbHosts and online regions. Absence of a registration row means offline, not
removed estate membership. An unresolved mapped host, malformed ID, incomplete
coordinates, duplicate coordinates or lost RDB route fails the refresh. Before
publication, every discovered distinct RDB route must answer a read-only probe.
The removal path uses the same authoritative query and RegionID spelling; the
old SELECT regionID / ORDER BY region_id / reader region_id mismatch is gone.

Refreshes stage dictionaries and adjacency off to the side, then atomically swap
one snapshot. Failure/cancellation retains the previous region objects/indexes.
Online changes replace old coordinates correctly. Offline coordinates reuse the
last snapshot or valid by_uuid/<id> X,Y text. Unknown offline coordinates retain
membership and withhold cleanup authority, rather than proving a public tile dead.
The application logs withheld cleanup and can still render known regions.

Cleanup requires a lease over a successful, complete snapshot. Starting/failing a
refresh or failing a terrain/prim read revokes authority. Publication cannot race
an active cleanup lease. Genuine successful empty membership permits removal;
a failed read does not. No local raw-cache miss creates this authority. Source DB
outage tests retain existing public files and assert cleanup refusal. A later
successful complete refresh restores authority. Notification refresh uses the same authoritative snapshot and cleanup lease.

## Persisted terrain and prims

Halcyon's MySQLRegionData.SerializeTerrain writes 256x256 BinaryWriter doubles,
x outer/y inner, replacing exact zero with double.Epsilon. Terrain.Heightfield
is read explicitly as 524288 little-endian bytes alongside regionsettings through
an explicit join. Truncated/oversized/non-finite heightfields fail without replacing
existing data. Bilinear interpolation accepts finite coordinates in [0,255] and
handles the last row/column correctly. No Thoosa/protobuf terrain decoder is used.

The prim query retains scale >1 on all axes, flags 0x40000/0x20000 exclusion,
PCode 255/111/95 exclusion, nonempty texture and GroupPositionZ <766. Ordering is
GroupPositionZ, PositionZ, then UUID for deterministic ties. Root transforms are
joined independently of render filters: a child of a tiny filtered root still
rotates correctly. This deliberately fixes the old filtered-root lookup loss.
A missing root or malformed transform aborts the region read instead of silently
rendering at an incorrect origin. Adjacent regions keep their original offset
semantics. Texture-entry bytes remain unchanged and LibreMetaverse 3 decodes a
fixture generated by the actual legacy 1.2.5.188 library, including face overrides.

With `[Environment] Enabled` and a non-default environment, a separate read-only light query (ADR 0034) selects prims whose ExtraParams
hold a light, ignoring the geometry filters above (scale, texture, flags, phantom): PCode 9, State 0, GroupPositionZ <766, ExtraParams
of 23-1024 bytes, at most 4096 rows per region database in UUID order. A child whose root row is missing is skipped. The geometry query is
unchanged.

## Checks

```sh
# Explicit HalcyonLibraryRoot/HalcyonSnapshotId selection is required as usual.
mise run test-database -- -c Release
```

Docker must already be available; no unit test installs it. Integration cases use
two disposable Testcontainers MySQL servers pinned to
mysql@sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902,
with exact core/region CREATE TABLE fixtures. Existing containers and grid databases
are not used. Schemas use the legacy dumps' non-strict SQL mode for implicit
nonselected defaults, matching Halcyon's own compatibility fixtures.

Cases cover actual local/remote routing, offline membership/coordinates, estate
removal/empty success, failed core queries, remote outage/reconnect, moved/duplicate
locations, malformed routing/null coordinates, missing settings/root, real terrain
bytes and interpolation, all prim filters, legacy texture overrides, query
cancellation and sanitized authentication failure. A database-backed terrain and
rotated child are rendered through the actual Skia path; malformed later terrain
retains the written tile and revokes cleanup authority. Real WHIP services, notifications and repeated process lifecycles are covered by
[integration tests](integration-tests.md). Representative live-grid styling remains
an operator acceptance check.
