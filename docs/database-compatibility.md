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
The application skips such members, logs one warning naming them per run or refresh
and still renders and publishes every known region ([ADR 0061](adr/0061-skip-members-with-unknown-positions.md)).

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

The prim query retains prims whose largest axis exceeds 1 m (`GREATEST(ScaleX, ScaleY, ScaleZ) > 1.0`; until ADR 0044 all three axes had to, which dropped flat plates and thin poles) and a nonempty texture for every PCode but the Linden plants, exclusion of moving prims (Physics, TemporaryOnRez and Temporary, 0x60000001, on the prim or its root; ADR 0038, replacing the earlier 0x40000/0x20000 test),
a non-NULL PCode and GroupPositionZ <766. Linden plants (PCode 255 Tree, 111 NewTree and 95 Grass, ADR 0039) are selected
whatever their scale and texture entry: the viewer ignores a plant's texture entry and sizes it from its species, so the renderer (not the SQL) tests
a tree's rendered size, and an empty or NULL `Texture` of a plant reads as an empty entry instead of failing the region read. The moving-prim flags, GroupPositionZ and
the region apply to plants unchanged. A plant's species is `primshapes.State` (read as `Prim.State`, NULL when the column is NULL), and `Prim.PCode` is read on its own
so that a row whose packed shape does not parse (`Shape` null) is still recognised as a plant. Grass rows are drawn by the renderer since ADR 0039 (their `State` is the grass species), and
rows of PCode 9 and every other PCode still pass or fail exactly the earlier tests (a NULL PCode stays excluded). Unverified: all of this was exercised on synthetic rows in
the pinned MySQL image, not on a live Halcyon database, and how many plant rows a real region returns (and so the extra transfer) is unmeasured. Ordering is
GroupPositionZ, PositionZ, then UUID for deterministic ties. Root transforms are
joined independently of render filters: a child of a tiny filtered root still
rotates correctly. This deliberately fixes the old filtered-root lookup loss.
A missing root or malformed transform aborts the region read instead of silently
rendering at an incorrect origin. Adjacent regions keep their original offset
semantics. Texture-entry bytes remain unchanged and LibreMetaverse 3 decodes a
fixture generated by the actual legacy 1.2.5.188 library, including face overrides.

With `[Environment] Enabled` (every region's environment, the default's included since ADR 0043), a separate read-only light query (ADR 0034) selects prims whose ExtraParams
hold a light, ignoring the geometry filters above (scale, texture, phantom) but not moving prims (0x60000001, ADR 0038): PCode 9, State 0, GroupPositionZ <766, ExtraParams
of 23-1024 bytes, at most 4096 rows per region database in UUID order. A child whose root row is missing is skipped. The geometry query is
unchanged by it. Plants are not light sources: the light query selects PCode 9 only. The query also reads the prim's own `prims.Rotation*`
and `primshapes.Scale*` for a projector's frustum (ADR 0047): a NULL or out-of-range value (the rotation columns are nullable) leaves them
unknown, so that projector gives no light while a point light on the same row still shines and the read never fails for it. A projector's blob
holds the light parameter beside the light-image parameter (`0x40`), so the byte pattern finds it unchanged; a `0x40` parameter alone is not
returned and is no light. Halcyon's `PrimitiveBaseShape.ReadProjectionData` stores a `0x40` entry only as exactly 28 bytes, once per prim, with the
FOV clamped to 0-3 and the ambiance to at least 0; the map reads any length the way the viewer does.

## Animated objects

The geometry query ([ADR 0092](adr/0092-animated-objects-as-a-still-frame.md)) also joins each prim's root row in `primshapes` (by its primary key) for the animated mark, extra
parameter `0x70` of four bytes, bit 0, which counts on the root only. When the root's `ExtraParams` hold the bytes `70 00 04 00 00 00` they come with each prim of the linkset
(`RootExtraParams`, NULL for every other linkset, and for a blob over 64 KiB), and mesh prims of that linkset (PCode 9, with a sculpt parameter) are returned even when
they are 1 m or less on every axis, because a skeleton can draw them larger. The renderer drops them unless it poses them. The bytes can match by chance and never miss; the parse in C# decides.
A region without a marked linkset gets the rows it got before.

If a marked linkset was read, and only then, one more SELECT asks that region database for the linksets' animations, on a connection of its own after the prims are read:

```sql
SELECT pr.SceneGroupID AS linkset, MIN(item.assetID) AS first_asset, MAX(item.assetID) AS last_asset
FROM prims pr INNER JOIN primitems item ON item.primID=pr.UUID
WHERE pr.RegionUUID=@region_id AND pr.SceneGroupID IN (@linkset_0, ...) AND item.assetType=20
AND item.assetID IS NOT NULL AND item.assetID NOT IN ('','00000000-0000-0000-0000-000000000000')
GROUP BY pr.SceneGroupID
```

It returns at most one row a linkset, however full the inventories are, and no name, owner or item id; 200 linksets go into one statement. Equal ids mean one distinct animation. It needs SELECT
on `primitems`, which no other read of this application does. **An account without that grant still renders**: a missing table (1146), a refused grant (1142, 1143), any other
database error and the read's deadline (`Database.CommandTimeoutSeconds`) mean rest poses and one warning with the sanitized cause, never a failed render or revoked cleanup
authority. Only the caller's cancellation throws.

The container-free tests cover the texts, the rows and refusals through the real driver against a stand-in server; `DatabaseTests.AnAnimatedLinksetIsReadWithItsRootsMarkItsSmallMeshesAndItsAnimations`
runs both statements against MySQL with the fixture `primitems.sql` (the base dump's table). It passed with the container suite (`mise run test:integration`, 62 tests) on 2026-12-22.

## Parcel environments

With `[Environment] Enabled`, and only when the region allows parcel overrides (no `region_environment` row, or `allow_parcel_override` = 1, Halcyon's
default; a missing table or `script_overrides` column also shows none), a read-only, parameterised read (ADR 0036) takes the region's `parcel_environment`
rows that have a non-NULL `day_cycle` (`parcel_id` = `land.UUID`; a NULL cycle means no environment of its own) and their `land` rows
(`RegionUUID` = the region, `Bitmap` longblob). Phase one reads sizes only (`OCTET_LENGTH`), at most 128 rows in `parcel_id` order; phase two reads the text of the
chosen parcels, each column bounded in SQL by the length phase one measured for that parcel and column (an oversized one, over 512 KiB, by 0: measured, not
transferred), so the transfer cannot exceed the 4 MiB phase one budgeted over all parcels (in phase one the first parcel past it, in id order, and the rest are
skipped; a column that grew in between comes back NULL and only its parcel is left out; the received text is totalled again and the first parcel past the budget
ends the list); phase three reads each parcel's `Bitmap` only when it is exactly 512 bytes (NULL is the whole region; other lengths are reported and
the parcel is ignored). A missing `parcel_environment` table or `script_overrides` column is no parcel environments with one warning per region, as for the
region row; a missing `land` table, any other error, cancellation or the deadline fails the read and revokes cleanup authority. Parcels, bitmaps and
text are untrusted: nothing fails a tile or is echoed in a warning. The fixtures are `region-environment.sql` and `land.sql` (the base dump's statement),
with the Halcyon sources and hashes in `provenance.json`.

## Environment schema probe

`[Environment] Enabled = "auto"` (the default, [ADR 0048](adr/0048-environment-auto-detects-eep.md)) needs to know whether the grid is set
up for EEP. `DataReader.EnvironmentSchema` answers it read-only: for each **distinct region database endpoint** (server, port and schema)
that the current members' routes use, the same routes the renderer reads through (`RDBConnectionStringPartial` and `RdbHosts`, or the core
connection when the partial is empty; the table is created by the region database upgrades 0002 and 0003, never in the core database), it
runs `SELECT 1 FROM region_environment LIMIT 0` on a connection owned for that call. That reads no row and writes nothing, and takes the
account's existing SELECT privilege on the table, the one the environment read of that region needs anyway, so no extra grant is
required. Error 1146 (no such table) means absent. Every other error, a missing grant (1142) included, is a failure and never "absent". It
deliberately does not read `information_schema`, which lists only the objects the account holds a privilege on, so a table the account cannot read
would look absent there. A sanitized cause is logged, such as `MySQL operation failed (code 1142)`, never a connection string. The check obeys
`Database.CommandTimeoutSeconds` as a deadline per endpoint and the caller's cancellation.

Endpoints are asked in a fixed order and the probe stops at the first that has the table, so a grid is EEP when **any** region database has it
(a mixed grid, where only some databases ran upgrade 2, is on; a region of an older database keeps the existing per-region default-environment
warning). A table found is remembered per endpoint for the life of the process while a current member uses that endpoint; a table not found, or
an endpoint that failed, is asked again at the next membership refresh in server mode. If no endpoint answered, the setting resolves to false for that run with
one warning. The tests are `EnvironmentSwitchTests` (container-free, a fake per-endpoint answer) and `DatabaseTests.EnvironmentSchema*` against the
disposable MySQL fixtures, which also show the 1142 versus `information_schema` difference, the unreachable-database message and that the probe writes nothing.

## Checks

```sh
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
