# Configuration and lifecycle

Use the tracked [TOML sample](../Source/Anaximander/Anaximander.sample.toml).
The application, database reader and renderers consume typed options from the
small Configuration project. No Nini dependency, runtime provider discovery,
simulator reference or implicit exe.config loading remains.

## Loading, precedence and conversion

```sh
dotnet Anaximander.dll --config /etc/anaximander/Anaximander.toml \
  --log-config /etc/anaximander/log4net.config --parallelism 4 --server-mode

dotnet Anaximander.dll --convert-ini old.ini --output migrated.toml
```

Conversion does not connect to services, validate operational paths, or render.
It creates a new file exclusively (0600 on Unix), never overwrites even the input,
and retains effective defaults, values and comments. Comments are collected at
the top; their original placement and inactive-setting formatting are not kept.
Inactive legacy Cloud Files sections survive conversion but cannot be activated.
Compare/review the generated file before use. Credentials remain in the converted
file; configuration values and the command line are not logged.

For one transition release, `.ini` inputs use an isolated reader and print one
migration notice. Double-quoted INI strings preserve literal backslashes and
commas/ampersands. Semicolons outside double quotes start comments, matching the
previous reader: **quote connection strings**. Single quotes are literal INI
characters, unlike TOML literal-string syntax. Broken quoted values, duplicate
keys and unknown settings fail clearly instead of silently truncating or
ignoring them. TOML syntax/type errors and INI syntax/value errors identify file
locations without printing the offending value or parser exception. INI boolean
aliases are on/off, yes/no, true/false and 1/0, case-insensitive. TOML booleans are
native `true`/`false` values.

Effective precedence is **defaults → file → environment → CLI**:

- `ANAX__Startup__MaxParallelism=4`, `ANAX__Server__APIKeys=...`, and
  `ANAX__Upstreams__primary__Password=...` override typed settings. Names are
  case-insensitive. `--Section.Key=value` and `--Upstreams.Name.Key=value`
  override the same settings. CLI/environment boolean values accept the INI aliases.
- `--config` (`--inifile`) selects the file; otherwise `ANAX_CONFIG` selects it.
  With neither, search CWD for Anaximander.toml then Anaximander.ini, then the
  installation directory for the same names. An explicit missing/broken file
  fails; it never silently falls back to another file.
- `--parallelism`, `--MaxParallelism` and `-p` are equivalent. `--server-mode`
  and `--ServerMode` accept an explicit value or imply true. `--log-config`
  and `--logconfig` override Startup.LogConfig. Both `--name=value` and
  `--name value` are accepted.
- **All relative paths resolve from the working directory**, including paths
  inside the configuration file, image overlays, PFX files, storage and output.
  Moving/converting a config does not change its path base. Explicit config/log
  paths themselves also resolve from CWD. The default logging file is the
  installation's `AppContext.BaseDirectory/log4net.config`. Its file appender uses
  `%property{AnaximanderWorkingDirectory}/Anaximander.log` so the destination is
  CWD. Custom log4net XML follows log4net's own path rules (bare relative file
  appender paths resolve from the installation); use that explicit property or an
  absolute path. Choose the service working directory deliberately.

Blank AssetsRead.DatabaseFolderPath disables persistent asset storage. A nonblank
path must already exist; create it explicitly. MapTilePath is created intentionally
and tested with an exclusive disposable write probe before rendering. Missing
images, invalid DB options, dimensions, zoom, enums, parallelism, ports, key/TLS
policy, provider names and timeouts fail before database reads/rendering. PixelScale
is even, 2..4096; zoom is 1..24; parallelism is -1 or positive; RGB is 0..255;
cache/decode capacities are positive. Region grid coordinates must be exact
nonnegative integers 0..16777215 (the map uses single-precision Vector2).

`AssetsRead.Servers = "primary, secondary & third"` preserves serial fallback and
parallel first-success groups. Definitions live in `[Upstreams.primary]`, etc.
Only WHIP is supported. Activating Type=CF reports the Cloud Files-to-WHIP migration
diagnostic. Samples use placeholder credentials and are not deployable server configs.

## Partial updates

A batch run and a server's start draw only the regions that changed since their tiles were
drawn, and compose only the zoom tiles and 3D ancestors above them
([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)). An update notification follows the same rule.

| Setting | Default | Meaning |
| --- | --- | --- |
| `[Startup] Update` | `"partial"` | `"full"` draws every region and bakes every 3D tile once at this start, whatever is there. Notifications stay partial |
| `[Startup] ScriptedRedrawThreshold` | `0.1` | Percent, 0 to 100: how much of a region scripted objects have to change before that alone draws it; 0 draws it for any change |

For one full run without editing the file: `--Startup.Update=full`, or `ANAX__Startup__Update=full`.

| What changed since the region was drawn | Drawn again |
| --- | --- |
| Terrain, water, the environment, a setting that changes the picture, the application itself | Always |
| An object without scripts, however little | Always |
| A scripted object was added or removed, or an object got its first script or lost its last | Always |
| An asset that could not be used then can be used now, or could not be checked in time | Always |
| Its tile, or a file of its 3D tile, was deleted, replaced or damaged | Always |
| Where scripted objects are, or how they look | When the change reaches the threshold; 0.1 % is about 65 m² of the region |
| Only the lights of scripted objects | No (yes when the threshold is 0) |

An object is scripted when any prim of its linkset holds a script. Small changes by scripts are compared with
what the tile shows, so a door that opens and closes never adds up to a redraw, while objects that drift away from where they
were drawn do. Whatever was left out is shown the next time the region is drawn for another reason. The database does
not say who moved an object, so a builder's small change to a scripted object waits too; a full run or a
[forced update](http-api.md#forcing-an-update) shows it. Where the region database's `primitems` cannot be read, every object counts as unscripted.
The 2D tile and the 3D tile of a region always go together: whatever changes one draws both.
A prim near a border is also drawn on, or casts shadows into, the regions next to it, so those are drawn again as well.

The log says how many regions were drawn, were unchanged, and had only small changes by scripts, and names each drawn or
skipped region with its reason and score. The largest changes are drawn first.

**Records.** What each region was drawn from is kept in `MapTilePath/.anaximander.regions`, about 31 kB a region. Only the
owner can read the folder, and the records are encrypted with a key derived from the two
database connection strings, but a web server has no reason to serve it: leave names that start with a dot out. Changing a
connection string makes the records unreadable, so everything is drawn once. The same goes for a new version of the application and for the first run
after an upgrade. Deleting the folder is safe and has the same effect. A record is written after its tiles, and
one for the whole grid after everything else, so a run that was stopped is completed by the next one.

## Lifetime, diagnostics and exit codes

Batch renders then returns 0. Batch and server mode both acquire an exclusive local filesystem
lease on MapTilePath/.anaximander.server.lock before discovery/rendering and keep
it until they end. A second process on the same output directory draws nothing and exits with code 2.
Independent output directories can run concurrently. The
empty lock file remains deliberately; its existence does not mean a process is
running. File ownership, rather than file deletion, provides exclusion;
this is not a distributed network-filesystem lock.

SIGINT/SIGTERM and console cancellation are installed before startup/database work.
Shutdown immediately cancels rendering and closes update admission, cancels queued
and active work, and awaits the owning worker before releasing resources and the
lease. The listener has an explicit **30-second stop deadline after worker drain**.
DB reads, texture waits and render scopes receive cancellation immediately; their
ordinary defaults are respectively 30, 60 and 120 seconds (with a size in `DetailCellSize` a
drawing or 3D bake has no deadline and ends on cancellation alone). Region probes share
four slots and a five-second timeout, and include queue-wait cancellation.
The process tests prove active locked-DB cancellation and exit in under 20 seconds.
Synchronous native codecs, filesystem calls and WHIP transport disposal cannot be
forcibly interrupted safely: if they stall, ownership is retained until they return,
as required by ADR 0018. There is no hard-kill deadline that permits late writes.
This distinction matters when setting an external service manager's stop timeout.

Exit 0 means successful batch/conversion; 1 means operational/render/service failure;
2 means configuration validation or an output directory in use by another process; 130 means cancellation.
No Environment.Exit, named EventWaitHandle or thread-priority manipulation remains.
Decoded images/cache, host and WHIP connectors are disposed, then local logging is
flushed. Late shared asset reads use SkipWrite and cannot publish cache writes.

The custom Rollbar client/appender/reporter is retired with its projects, token,
configuration and crash subprocess path. No automatic remote crash reporting is
provided. Console/stderr and an explicit rolling log4net file remain; capture stderr
with the service manager for runtime-fatal failures. Operators can configure their
own external log forwarding independently. Do not reuse the legacy Rollbar appender
configuration. [ADR 0020](adr/0020-retire-legacy-telemetry.md) records the decision.

## Notification refresh and safe cleanup

Each accepted notification refreshes authoritative estate membership, registration,
coordinates and RDB routing. Terrain and prim reads occur against that new snapshot
before image publication. RegionStart, RegionStop, TerrainElevation, TerrainTexture,
Prim and Environment all use this path. Registration, not the category name alone, determines
online status; RegionStop does not delete estate membership.

The coordinator retains last successfully rendered locations separately from the
latest DB snapshot. New/moved/removed members and notified regions affect both old
and new neighborhoods because adjacent prim bounds can cross region borders. Each region
of a neighborhood is compared with its record and drawn only if it [has to be](#partial-updates). The coordinator
regenerates the union of affected ancestors bottom-up exactly once per coordinate,
composing all live children onto the ocean (the repeating far tile while environments are enabled). Current child lossless caches avoid another
JPEG generation in unchanged sibling quadrants; missing/corrupt child caches fall
back to their public tiles. It never retains a vacated parent raw-cache quadrant.
Unrelated ancestors are not rewritten. Failed updates retain pending old/intermediate
coordinates for retry. A start composes only the zoom tiles above what it wrote. It composes all of them
when the last run or update did not finish, when one is missing or empty, and when the
ocean tile, the application or a setting they depend on changed.

Offline members use previous or persisted by_uuid coordinates. `ignore` preserves a
previous tile; a new known-coordinate offline member gets ocean if no tile exists.
`image` and `color` use the configured placeholder. A member whose position is
unknown (no `regions` row, no earlier position and no `by_uuid` file) is skipped
([ADR 0061](adr/0061-skip-members-with-unknown-positions.md)): every other region
draws and publishes, and each run or refresh logs one warning naming the region IDs.
Every removal is withheld while any position is unknown. The region is drawn, its
`by_uuid` file written and cleanup allowed again once it comes online or its lookup
file is restored. A genuinely empty authoritative grid is a successful batch.

Cleanup happens only after all intended renders/zoom writes succeed and while a
successful authoritative membership lease is held. DB/read/render failures and
unknown notifications cannot authorize deletion. Output writes are atomic per file,
not a transaction spanning the map; earlier successful replacements may remain when
a later render fails. Retry converges from retained coordinates. Cleanup recognizes
only the configured public filename/extension, UUID lookup files and the selected
raw/png-v1/PixelScale numeric PNG names. Filename literals are regex-escaped;
matching uses Path.GetFileName on all platforms. Other formats, legacy TIFF caches,
other scales and operator files remain untouched. These reserved filename patterns
must not be used for unrelated operator data.

## Verification and compatibility

ConfigurationTests prove sample equivalence, conversion/no overwrite, aliases,
precedence, path policy, validation and secret-safe diagnostics. MySQL-backed
NotificationProcessTests and UpdateFailureTests prove every category with changed
rows/images, old/new ancestor pixels, neighbor preservation, new/offline/removed
members, failed discovery and failed-move retry. ProcessSmokeTests cover batch,
server, exclusive/released lease, SIGTERM/SIGINT and active DB cancellation; ProbeTests
cover bounded requests and cancellation. All use disposable data and outputs.

The INI reader and transition CLI aliases remain available for the transition
release. Removing them requires operator migration evidence. Real WHIP/MySQL and
published-process coverage is described in [integration tests](integration-tests.md);
release packaging and CI are described in [delivery](delivery.md).

## Private processed data

`Folders.ProcessedDataPath` optionally retains derived asset summaries between
restarts; blank disables it. Select a private directory separate from both
`MapTilePath` and `AssetsRead.DatabaseFolderPath`, with neither containing the
other. Existing symlink parents are resolved during validation. In containers,
mount a separate writable volume and set the path to that mount; never mount it
into a tile webserver. Keep this mount separate from the public map volume.

The process holds an exclusive directory lease until rendering and asset work
drain. Contention or inaccessible/corrupt data logs a warning and rendering
continues through asset reads. Region files are disposable performance caches;
failed/cancelled renders retain the previous file. Membership cleanup removes
only application-owned region files after an authoritative database snapshot;
offline members retain their files. See [ADR 0025](adr/0025-private-processed-region-store.md).

With 3D output on, the same directory also holds `.anaximander.look-salt`, a private pinned copy of the secret that keys the jitter of the published
look values ([ADR 0069](adr/0069-look-jitter-keyed-per-value-under-a-private-salt.md), [ADR 0072](adr/0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md)). The secret is derived from `Database.MasterDatabaseConnectionString`
and `Database.RDBConnectionStringPartial`, so two renders of one configuration agree (a fresh or disposable store gets the same value). Keep the file private and
unpublished: it is created on first use with one warning, and a missing or damaged file is restored from the derivation with one warning. While the file exists
it wins, so changing either string (a new database password, say) does not move it; without the file (no store, `ProcessedDataPath` blank, the default) a changed
string renames the look files and rebakes the 3D tiles that carry look values once. The strings are never logged or published.

The renderer now uses one geometry path. Remove the obsolete
`MapTileInfo.RenderTechnique` setting from existing configuration; there is no
renderer selector. Unknown settings continue to fail validation rather than
silently selecting a different renderer. Loading fails with an error that names the removal ("`MapTileInfo.RenderTechnique` was removed; ... delete this
setting"); other unknown settings report only their location. `--convert-ini` instead drops a setting removed on
purpose, prints a note on standard error, records it in the TOML header and continues; any setting that never
existed still fails the conversion. See [ADR 0031](adr/0031-removed-settings-fail-loading-but-convert.md).
The generated TOML is laid out for reading: a header of notes and comments, then each table preceded by a blank
line, nested tables (such as each upstream under `[Upstreams]`) indented two spaces per level and keys indented
one level below their table. TOML ignores that whitespace, so the file loads exactly as the INI did;
text containing a multi-line string is left as serialized because whitespace is part of such a value.

## Region environments

`[Environment] Enabled` is `true`, `false` or `"auto"`, and the default (also an absent key) is `"auto"`
([ADR 0048](adr/0048-environment-auto-detects-eep.md); it replaces the earlier default of `false`). It switches
environment-driven rendering. Off, no environment row is read and tiles are exactly as configured. On,
each render reads the region's `region_environment` row from its region database and
resolves one midday frame and draws the region by it: hillshade, prim faces,
cast shadows, prim lights and projectors, haze, water fog and the viewer's water wavelets, on Halcyon's default environment too, by the default's own values with no
calibration to it ([ADR 0043](adr/0043-light-and-shadow-every-region.md), [ADR 0049](adr/0049-the-default-environment-follows-eep.md)).
EEP wins over the classic look with no exceptions: the `MapTileInfo` ocean and beach colours and the `OceanOverlay` and
`WaterOverlay` images apply only while environments are off, and the void ocean tile is bottomless water under the grid's default
environment (Halcyon's built-in default day; Halcyon stores no grid-level default to read). When environments resolve to on and any of
those keys is set to a non-default value, startup logs one info line saying they are ignored. The ocean tile (a repeating wavelet tile), the
ring of ocean tiles around the regions ([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md), written only while enabled) and the empty
space of zoom tiles follow the resolved value; when a membership refresh changes it, that update redraws them. A
region database without the table (Halcyon upgrade 2 not run) renders the default with
one warning; unusable stored text falls back to the default with a warning and never
fails a tile; a database read failure fails the tile like terrain and prim reads. Every
update compares the current row with what the tile was drawn with, so an `Environment` notification, or any other update of
that region, shows a changed environment; the region's parcels' rows are re-read the same way (and not at all when the
region's `allow_parcel_override` switch hides them). See [rendering](rendering.md#region-environments)
and [ADR 0033](adr/0033-region-environment-frame-and-water.md).

**Auto.** An explicit `true` or `false` is used as written and never probes. `"auto"` is on when the grid is set up for EEP:
after membership discovery the application asks each **distinct** region database the current regions use (the same
`RDBConnectionStringPartial`/`RdbHosts` routes the renderer reads through; the table lives in the region databases, never in the core
database) whether Halcyon's `region_environment` table exists (rdb upgrade 2), read-only (see
[database compatibility](database-compatibility.md#environment-schema-probe)). It is on if **at least one** of them has the table. On a
mixed grid, where only some region databases were upgraded, the setting is therefore on, and a region whose database lacks
the table is still drawn with the default environment and the existing one-per-region warning. The result is resolved once and
the renderer and the update scheduler both read that one value; neither probes. The log carries one line, for example
`[Environment] Enabled resolved to true (auto: region database has region_environment).`, or `... false (auto: no EEP schema found).`, or
`... (explicit).`. If no database could be asked (an outage, a refused connection, a missing grant on the table, the command timeout), auto
is **false for that run**, one warning names the sanitized cause (an error code, never a connection string), and the question is asked
again at the next membership refresh in server mode (every update notification, and an `Environment` notification that
finds auto still off asks first); a batch run resolves once. A table found stays found while a member uses that database; one not
found, or an unreachable one, is asked again at each refresh, so upgrading a database while the server runs is noticed. When
the value changes after startup, tiles already written keep their picture until their region renders again.

In server mode an `Environment`-only notification is not rendered at once. The first one for a
region opens a fixed window of `[Server] EnvironmentRenderDelaySeconds` (default 600, 0 to 86400;
0 renders immediately) and any more during it join the same render rather than extending it, so
a script or slider that changes the environment continuously still refreshes the map every window.
The request is answered 204 when it is scheduled. A notification with another category renders
immediately and cancels the pending window. With `[Environment] Enabled` false (explicit or resolved) the notification
is accepted and schedules nothing (that is also what `auto` does while it has resolved to false). Windows are held in memory, one per member region, and are
cancelled and awaited at shutdown before the renderer and output lease are released. A failed
window render is logged and the next notification starts a new window. See
[ADR 0037](adr/0037-delayed-environment-renders.md).
