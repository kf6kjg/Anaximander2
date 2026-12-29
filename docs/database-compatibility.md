# Halcyon database compatibility

For operators who set up the database account, and for developers who change a query: what Anaximander reads from a Halcyon grid's databases, and how it understands
what it finds.

It only sends `SELECT`. It creates, changes and migrates nothing.

## Accounts and permissions

A Halcyon grid has one **core database** with the list of regions, and one or more **region databases** with their contents. They may be the same.
`SELECT` on the whole of each is the simplest:

```sql
GRANT SELECT ON halcyon.* TO 'anaximander'@'maps.example.net';
GRANT SELECT ON halcyon_rdb.* TO 'anaximander'@'maps.example.net';
```

If you would rather name the tables, these are all that are read:

| Database | Table | If the table or the permission is missing |
| --- | --- | --- |
| Core | `estate_map`, `RegionRdbMapping`, `RdbHosts`, `regions` | Nothing can be drawn |
| Region | `prims`, `primshapes`, `terrain`, `regionsettings` | The region is not drawn |
| Region | `region_terrain_materials` | No table: older terrain textures are used. No permission: **the region is not drawn** |
| Region | `primitems` | A warning. Every object counts as unscripted, and animated objects are drawn at rest |
| Region | `region_environment` | No table: the default environment, with a warning. No permission: `"auto"` counts it as not answered; with environments on, the region is not drawn |
| Region | `parcel_environment` | No table: no parcel environments, with a warning. No permission: the region is not drawn |
| Region | `land` | The region is not drawn, if it has parcel environments to place |

The last three are read only while [environments](configuration-and-lifecycle.md#region-environments) are on.

## Connection strings

- `Database.MasterDatabaseConnectionString` leads to the core database.
- `Database.RDBConnectionStringPartial` gives the schema, account and options for the region databases. Leave the server out.

For each region, the grid's own tables decide which server it is on:

- **The region is mapped to a host** (`RegionRdbMapping`, `RdbHosts`). That host is used. `host_name` may include a port, as in `db2.example.net:3307`, and an IPv6 address in brackets.
- **The region is not mapped.** The core database's server is used, with its port, unless the partial string gives a port.
- **The partial string is empty.** The core connection is used for everything.

A `Server` in the partial string, or the old placeholder `{0}` there, is replaced by the host found this way.

The driver is [MySqlConnector](https://mysqlconnector.net/). Its options differ from those of MySql.Data, which version 2.x used. An option it does not know stops the program with
advice. Go through old strings with its [list of options](https://mysqlconnector.net/connection-options/) and
[migration guide](https://mysqlconnector.net/tutorials/migrating-from-connector-net/), and look closely at TLS and certificates, connection reset, pooling, and `OldGuids` and
`GuidFormat`. UUIDs are read as text of 36 characters unless you set one of the last two. Zero dates do not matter, since no date is read.

Each query may take `Database.CommandTimeoutSeconds` (default 30). When the program is stopped, it cancels queries that are running, for which the driver may open
[another connection](https://mysqlconnector.net/overview/command-cancellation/). A failed query is not repeated at once; the next update connects again. Error messages give a
code, never the connection string.

---

The rest of this page is for developers.

## Regions, and when files may be deleted

The list of regions starts from `estate_map.RegionID` and joins the routing and the registrations to it. **A region without a row in `regions` is offline, not gone.**

A read of the list fails as a whole if a mapped host is not found, an ID is malformed, coordinates are incomplete or used twice, or a route is lost. Before the new list
counts, every region database has to answer a small query. The new list then replaces the old one in one step. If the read fails or is canceled, the old list stays.

An offline region's position comes from the last list, or from its `by_uuid` file. A region without either stays a member, and is skipped with a warning
([ADR 0061](adr/0061-skip-members-with-unknown-positions.md)).

Files may be deleted only under a lease on a complete, successful list. Starting or failing a refresh, a failed read of terrain or objects, and a region with an unknown position each
take that right away, until a later refresh succeeds. An empty list that was read without error is valid, and removes all regions.

## Terrain

`terrain.Heightfield` holds 256 × 256 heights as little-endian doubles, 524288 bytes, x in the outer loop and y in the inner. Halcyon writes `double.Epsilon` for zero. A field
of another length, or with a value that is not a finite number, fails the read. `regionsettings` is joined to it for the water height and the terrain textures.

`region_terrain_materials` (Halcyon's region upgrade 4) names four PBR materials and their overrides. They count only if all four IDs are there. No row, no table or an incomplete set mean the textures
of `regionsettings`. Overrides over 64 KiB are not transferred ([ADR 0086](adr/0086-pbr-terrain.md)).

## Objects

The main query returns a region's prims with their shapes (`Prim.Query` in `Source/DataReader/Entities/Prim.cs`). A prim is returned when all of these hold:

- its largest side is over 1 m, and it has a texture entry (plants are exempt, see below);
- neither it nor its root is physical or temporary (flags `0x60000001`, [ADR 0038](adr/0038-exclude-moving-prims-by-real-flags.md));
- its root is below 766 m (`GroupPositionZ`);
- it has a PCode, and that is not 111, a kind of tree that no viewer draws ([ADR 0081](adr/0081-pcode-111-is-not-drawn.md)).

They come in the order `GroupPositionZ`, `PositionZ`, UUID, so that ties are always broken alike. A root's position and rotation are joined without these conditions, so that a child of a
small root is still placed right. A missing root or a malformed position fails the region's read.

Texture entries are kept as Halcyon stores them. LibreMetaverse 3 decodes them, checked against an entry that the old library 1.2.5.188 wrote.

**Plants.** Linden trees (PCode 255) and grass (95) are returned whatever their size and texture, because viewers draw them by species
([ADR 0039](adr/0039-linden-plants-as-top-down-templates.md)). The species is `primshapes.State`. The PCode is read on its own, so that a plant whose other shape columns make no sense is still a plant. The renderer, not
the query, leaves out plants that are too small.

### Scripts

Partial updates need to know which objects hold a script. One query looks in `primitems` for items of asset type 10, and returns the prims of those objects
([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)). If it fails for any reason, a warning is logged and nothing counts as scripted. That costs extra drawing, but no change is missed.

### Lights

With environments on, a second query finds prims that are lights, whatever their size or texture ([ADR 0034](adr/0034-environment-light-and-haze.md)). It takes PCode 9 with State 0, below 766 m and not moving,
whose `ExtraParams` is 23 to 1024 bytes and holds a light parameter; at most 4096 for each region, by UUID. A child without a root is skipped.

A projector also has a light-image parameter (`0x40`), and needs the prim's own rotation and size ([ADR 0047](adr/0047-projectors-as-textured-frustum-lights.md)). If one of those is missing or out of range, that projector gives no
light, and nothing else fails.

### Animated objects

An animated object has the mark `0x70` in its root's `ExtraParams` ([ADR 0092](adr/0092-animated-objects-as-a-still-frame.md)). For such objects the main query also returns:

- the root's `ExtraParams`, up to 64 KiB (`RootExtraParams`);
- mesh prims of 1 m or less, since a skeleton can draw them larger. The renderer drops those that it does not pose.

The search for the mark's bytes can match by chance, but never misses one; the C# code decides. If there is such an object, one more query asks for its animations:

```sql
SELECT pr.SceneGroupID AS linkset, MIN(item.assetID) AS first_asset, MAX(item.assetID) AS last_asset
FROM prims pr INNER JOIN primitems item ON item.primID=pr.UUID
WHERE pr.RegionUUID=@region_id AND pr.SceneGroupID IN (@linkset_0, ...) AND item.assetType=20
AND item.assetID IS NOT NULL AND item.assetID NOT IN ('','00000000-0000-0000-0000-000000000000')
GROUP BY pr.SceneGroupID
```

It returns at most one row for each object, for up to 200 objects at a time, and no names, owners or item IDs. The first and last ID being equal means one animation. If it fails or takes
too long, the objects are drawn at rest with one warning. It never fails a region or takes away the right to delete files.

## Parcel environments

A parcel can have an environment of its own ([ADR 0036](adr/0036-parcel-environments-as-a-per-pixel-frame-field.md)). They are read only while environments are on and the region allows them: it has no `region_environment` row, or
`allow_parcel_override` is 1, Halcyon's default. A missing `script_overrides` column counts as a missing table: no parcel environments, with a warning.

What parcels hold is not trusted, so the read is bounded, in three steps:

1. **Sizes only.** Up to 128 rows with a day cycle, in the order of `parcel_id`. Texts over 512 KiB are left out. Together they may have 4 MiB; the first parcel that
   passes that and all after it are skipped.
2. **Texts** of the chosen parcels, each limited in SQL to the size from step 1. If a text grew in between, only its parcel is left out. The total is checked once more.
3. **Shapes.** `land.Bitmap`, only if it is exactly 512 bytes. NULL means the whole region. With any other length the parcel is ignored, with a report.

Nothing in a parcel can fail a tile, and no warning repeats its text. A database error or a timeout does fail the region's read.

## Environment schema probe

`[Environment] Enabled = "auto"` has to know whether the grid stores environments ([ADR 0048](adr/0048-environment-auto-detects-eep.md)). `DataReader.EnvironmentSchema` asks each different region database
that the current regions use, over the same connections as the renderer:

```sql
SELECT 1 FROM region_environment LIMIT 0
```

This returns no row. It needs only the permission that reading environments needs anyway.

- **No error:** the table is there. The program stops asking, since one database is enough.
- **Error 1146:** there is no such table (Halcyon's region upgrade 2 has not run).
- **Any other error**, a missing permission (1142) included, is a failure and does not mean "no table". It is logged with its code.

`information_schema` is not used, because it hides tables that the account may not read: they would look absent.

A table that was found is remembered while a region uses that database. One that was not found, or a database that failed, is asked again at the next refresh of a running server. If no
database answers, environments are off for now, with one warning.

## Tests

The database tests are part of the [integration tests](integration-tests.md):

```sh
mise run test-database
```

They create tables with Halcyon's own `CREATE TABLE` statements in MySQL 8.4, in the lenient SQL mode that Halcyon's old dumps need. The
[record](../tests/fixtures/database/provenance.json) lists the source files with their hashes: compare against those when Halcyon's schema changes. All rows in them are made up.
