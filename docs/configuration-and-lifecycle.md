# Configuration and lifecycle

For operators: how Anaximander finds its settings, how to run it as a service, what it draws and when, what files it
writes, and how it stops. If you have no map yet, follow [Run the application](../README.md#run-the-application) first.
For single settings, see the [setting reference](configuration-reference.md).

- [Settings](#settings): [the file](#the-configuration-file), [overriding](#override-a-setting), [paths](#paths),
  [checks](#checks-at-startup), [asset servers](#asset-servers)
- [Run it as a service](#run-it-as-a-service)
- What it draws: [partial updates](#partial-updates), [offline and crashed regions](#offline-and-crashed-regions),
  [region environments](#region-environments)
- [Output files](#output-files), [private processed data](#private-processed-data)
- [Stopping, and exit codes](#stopping-and-exit-codes), [logging](#logging)
- [Convert an old INI file](#convert-an-old-ini-file)
- [How a run works](#how-a-run-works), for maintainers

## Settings

### The configuration file

The configuration is one [TOML](https://toml.io/) file. A
[sample with every setting](../Source/Anaximander/Anaximander.sample.toml) comes with the program; you need only the
settings that you want to differ from their defaults. Name the file when you start the program:

```sh
dotnet Anaximander.dll --config /etc/anaximander/Anaximander.toml
```

If you leave `--config` out, the program uses the first of these that exists:

1. the file that the environment variable `ANAX_CONFIG` names;
2. `Anaximander.toml`, then `Anaximander.ini`, in the working directory (the folder you start it in);
3. the same two names in the folder the program is installed in.

A file that you named must exist and be valid. The program never falls back to another one.

An `.ini` file from version 2.x is still read, with a notice. [Convert it](#convert-an-old-ini-file): the INI reader is
there only for the transition and will be removed.

### Override a setting

Later sources win: **defaults, then the file, then environment variables, then the command line.** Names are not
case-sensitive.

| Where | Form | Example |
| --- | --- | --- |
| Environment | `ANAX__Section__Key` | `ANAX__Startup__MaxParallelism=4` |
| Environment, asset server | `ANAX__Upstreams__NAME__Key` | `ANAX__Upstreams__main__Password=…` |
| Command line | `--Section.Key=value` or `--Section.Key value` | `--Startup.Update=full` |

Some settings have a short form on the command line:

| Short form | Setting |
| --- | --- |
| `--server-mode` (or `--ServerMode`), alone or with a value | `Startup.ServerMode`; alone it means true |
| `-p`, `--parallelism`, `--MaxParallelism` | `Startup.MaxParallelism` |
| `--log-config`, `--logconfig` | `Startup.LogConfig` |
| `--inifile` | the same as `--config` |

In the environment and on the command line, a yes-or-no setting takes `true`/`false`, `yes`/`no`, `on`/`off` or `1`/`0`.
In the TOML file only `true` and `false` will do.

Other users of the machine can see a command line. Put passwords and keys in the file or the environment instead.

### Paths

**Every relative path starts from the working directory**, also the paths inside the configuration file. The file's own
location does not matter. Use absolute paths, or choose the working directory of your service on purpose.

The program creates `Folders.MapTilePath` if needed, and checks that it can write there. `AssetsRead.DatabaseFolderPath`
is different: if you set it, the folder must already exist. Left blank, no assets are kept on disk.

### Checks at startup

The program checks all settings before it reads the database or draws anything. An unknown setting, a wrong value or a
missing picture stops it with a message and exit code 2; an output folder it may not write to, with exit code 1. Messages name the setting or the line in
the file, never the value, so they do not give passwords away.

A setting that was removed on purpose is refused with advice on what to do
([ADR 0031](adr/0031-removed-settings-fail-loading-but-convert.md)). `MapTileInfo.RenderTechnique` is one: delete it.

### Asset servers

Textures, sculpts and meshes come from the grid's WHIP servers. Describe each in an `[Upstreams.NAME]` table, with a name of your
choice, then list the names in `AssetsRead.Servers`:

```toml
[AssetsRead]
Servers = "primary, second & third"

[Upstreams.primary]
Host = "whip1.example.net"
Port = 32700
Password = "the-whip-password"
```

A comma means "if that one does not have it, ask the next". An `&` means "ask these at the same time and take the first
answer". The example asks `primary` first, then `second` and `third` together. A table that is not listed is not used.

WHIP is the only type supported. A Cloud Files server (`Type = "CF"`) from an old configuration may stay in the
file, but listing it is an error.

## Run it as a service

This is for an [installation from the archive](install-from-archive.md); a [container](containers.md#docker-compose) needs none of it. It is for server mode, in which the program stays running and draws a region when it is
[told of a change](http-api.md). It needs `ServerMode = true` and an API key, as in
[step 5 there](install-from-archive.md#5-keep-it-up-to-date).

Save this as `/etc/systemd/system/anaximander.service`. It uses the user and folders from that page; `command -v dotnet`
tells you the right path for the first word of `ExecStart`.

```ini
[Unit]
Description=Anaximander map renderer
Wants=network-online.target
After=network-online.target

[Service]
User=anaximander
Group=anaximander
WorkingDirectory=/var/lib/anaximander
ExecStart=/usr/bin/dotnet /opt/anaximander/Anaximander.dll --config /etc/anaximander/Anaximander.toml
Restart=on-failure
RestartSec=30
# 130 is a requested stop. 2 is a wrong configuration, which a restart does not mend.
SuccessExitStatus=130
RestartPreventExitStatus=2
TimeoutStopSec=120

[Install]
WantedBy=multi-user.target
```

```sh
sudo systemctl daemon-reload
sudo systemctl enable --now anaximander
journalctl -u anaximander -f
curl http://ADDRESS:6473/health/ready
```

The last command answers `{"status":"Healthy"}` with HTTP 200 once the map is up to date for the first time, which can
take a while on a first run. Until then it answers 503.

Allow time to stop. The program cancels its work at once, but it waits for a picture that is being compressed or
a file that is being written. If systemd kills it after `TimeoutStopSec`, no finished file is harmed, and the next start
draws what is missing.

**To draw on a schedule instead**, use batch mode: leave `ServerMode` out, put `Type=oneshot` in the `[Service]` section
in place of the two `Restart` lines, leave the `[Install]` section out, and start the service from a systemd timer.

## Partial updates

The program draws only the regions that changed since it last drew them, and then the zoomed-out tiles and 3D tiles that show them
([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)). This holds for a batch run, for the start of a server and
for a change notification.

| Setting | Default | Meaning |
| --- | --- | --- |
| `[Startup] Update` | `"partial"` | `"full"` draws every region and every 3D tile once at this start, whatever is there. Notifications stay partial |
| `[Startup] ScriptedRedrawThreshold` | `0.1` | How much of a region, in percent (0 to 100), scripted objects have to change before that alone draws it again. 0 draws it for any change |

For one full run without editing the file, add `--Startup.Update=full`, or set `ANAX__Startup__Update=full`.

| What changed since the region was drawn | Drawn again |
| --- | --- |
| Terrain, water, the environment, a setting that changes the picture, the application itself | Always |
| An object without scripts, however little | Always |
| A scripted object was added or removed, or an object got its first script or lost its last | Always |
| An asset that could not be used then can be used now, or could not be checked in time | Always |
| Its tile, or a file of its 3D tile, was deleted, replaced or damaged | Always |
| Where scripted objects are, or how they look | When the change reaches the threshold; 0.1 % is about 65 m² of the region |
| Only the lights of scripted objects | No (yes when the threshold is 0) |

**Scripted objects.** Scripts open doors and swing signs all day, and a map need not follow each of those. An object
counts as scripted when any of its prims holds a script. Its changes are compared with what the tile shows:
a door that opens and closes never adds up to a redraw, while an object that drifts away from where it was drawn does. Whatever was
left out is shown the next time the region is drawn for another reason.

The database does not say who moved an object, so a builder's small change to a scripted object waits too. A full run or
a [forced update](http-api.md#forcing-an-update) shows it. If the program may not read the region database's
`primitems` table, every object counts as unscripted.

**Neighbors.** An object near a border is also drawn on the regions next to it, or casts its shadow there, so those are
drawn again as well. The 2D tile and the 3D tile of a region always go together.

**The log** says how many regions were drawn, were unchanged, or had only small changes by scripts. It names each drawn or
skipped region with the reason. The largest changes are drawn first.

**The records.** What each region was drawn from is kept in the hidden folder `.anaximander.regions` in `MapTilePath`,
about 31 kB a region. Only the program's user can read it, and the records are encrypted with a key made from the two database
connection strings. Even so, do not let your web server publish it.

Everything is drawn once more when the records are missing or cannot be read. That happens on the first run after an
upgrade, when a connection string changes (a new database password, say), and when you delete the folder, which is safe.
A run that was stopped is completed by the next one.

## Offline and crashed regions

A region is **offline** when it belongs to the grid but its simulator has not registered it (it has no row in the core database's
`regions` table). It is **crashed** when it is registered but its simulator does not answer. `[DefaultTiles]` decides what the map shows:

| `OfflineRegion`, `CrashedRegion` | Offline | Crashed |
| --- | --- | --- |
| `"ignore"` (default) | The last tile stays. A region that never had one shows ocean | The program does not look: the region is drawn like any other |
| `"image"` | The picture that `OfflineRegionImage` names | The picture that `CrashedRegionImage` names |
| `"color"` | The color of `OfflineRegionRed`, `…Green`, `…Blue` | The color of `CrashedRegionRed`, `…Green`, `…Blue` |

Only when `CrashedRegion` is `"image"` or `"color"` does the program contact the simulators. It asks each online region's
`/simstatus/` page, four at a time, and waits five seconds at most.

An offline region is placed by the coordinates from its last run, which the `by_uuid` files keep. A region that is offline and was never
drawn has no known position. It is skipped, with a warning that names its ID, and everything else is drawn
([ADR 0061](adr/0061-skip-members-with-unknown-positions.md)). While there is such a region, the program deletes no old tiles,
because it cannot tell whether one is that region's. Bring the region online once, or put its `by_uuid` file back.

## Region environments

Viewers light each region by its environment: the sky, sun, water and day-cycle settings known as EEP. Halcyon stores them in the region
databases. With environments on, the map lights and shadows each region by its own, as at midday, and colors its water. A
region without settings of its own gets Halcyon's default environment, which the program reads from the asset server. If that fails, it uses a built-in
copy and warns ([ADR 0066](adr/0066-default-environment-from-the-grid.md)). [Rendering](rendering.md#region-environments) says exactly what is drawn.

`[Environment] Enabled` switches this:

| Value | Meaning |
| --- | --- |
| `"auto"` (default) | On if at least one region database that your regions use has Halcyon's `region_environment` table. Off otherwise |
| `true` | On. A region database without the table draws with the default environment, with one warning |
| `false` | Off. No environment is read, and tiles have the classic look |

**The classic water settings apply only while environments are off.** Those are the `Ocean…` and `Beach…` colors, `OceanOverlay` and
`WaterOverlay` in `[MapTileInfo]`. While environments are on, water follows the environment, and the log names the settings
that are ignored. The open ocean is then deep water under the default environment, with a ring of rippled ocean tiles around the regions
([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)).

If an environment that is stored cannot be understood, the region is drawn with the default one, with a warning. If the database
cannot be read, the region is not drawn, as with terrain and objects.

### What "auto" does

At startup the program asks each region database whether the table exists, and logs the answer, for example
`[Environment] Enabled resolved to true (auto: region database has region_environment).` If only some databases have it, environments
are on, and the regions of the others use the default environment.

If no database could be asked, because of an outage or a missing permission, environments are **off** for now and one warning gives the
cause. A server asks again at each update, so it also notices when you upgrade a database while it runs. A batch
run asks once. When the answer changes, tiles already written keep their picture until their region is drawn again.
The reasons are in [ADR 0048](adr/0048-environment-auto-detects-eep.md).

### Environment changes wait

A script or a slider can change an environment many times a minute. So a server does not draw at once when it is told
*only* that an environment changed. It waits `[Server] EnvironmentRenderDelaySeconds` (default 600; 0 draws at
once), then draws the region once for all changes in that time. Changes that arrive while it waits do not make it wait longer.
[The HTTP API](http-api.md#change-categories-and-published-rules) has the details.

## Output files

Everything goes into `Folders.MapTilePath`. Names are shown for the default settings.

| Name | What it is | Publish it |
| --- | --- | --- |
| `map-1-X-Y-objects.jpg` | The region at grid position X, Y | Yes |
| `map-Z-X-Y-objects.jpg` | A zoomed-out tile, Z from 2 to `HighestZoomLevel`. It covers 2^(Z-1) regions each way, starting at X, Y | Yes |
| `ocean.jpg` | The picture for every position without a file | Yes |
| `by_uuid/REGION-ID` | A text file with the region's position, `X,Y` | Yes, if your page looks regions up by ID |
| `3d/` | The 3D map: `tileset.json` and the files it names. Only with `[Tiles3D] Enabled` | Yes |
| `raw/` | Uncompressed zoom pictures that the program reuses | No |
| Names that start with a dot | A lock file, lists and records of the program | **No** |

Each file is replaced in one step, so a web server never sends half a picture. The map as a whole is not: during a run, some tiles are new and
others still old.

**Do not keep files of your own in this folder** under names like these. When a region leaves the grid or moves,
the program deletes the files at its old place. It recognizes them by name: tiles in the current name and picture format,
`by_uuid` files, and the zoom pictures for the current `PixelScale`. Anything else stays, also tiles in a format you used
before. The program deletes only after everything else in the run succeeded and the grid's list of regions was read without error.

**Caching.** Tiles keep their names when they change, so let browsers and proxies ask again after a short time. In
`3d/`, the `.glb` files get a new name with each change and can be cached for long;
[`Tiles3D.RetainHours`](configuration-reference.md#tiles3d) says how long the old ones stay.

**One program per folder.** A second Anaximander on the same `MapTilePath` draws nothing and exits with code 2. The empty
file `.anaximander.server.lock` stays behind after a stop. That is normal and does not mean that a program is running. The lock works on a local
disk; do not rely on it between machines that share a network folder.

## Private processed data

`Folders.ProcessedDataPath` is an optional folder in which the program keeps what it worked out about textures and shapes, so
that a restart need not read all assets again. Blank, the default, turns it off.

- Choose a folder of its own. It must not be inside `MapTilePath` or `DatabaseFolderPath`, nor contain them.
- **Never publish it.** In a container, mount it as a separate volume.
- It is a cache. If it is damaged, unreadable or in use by another process, the program logs a warning and works without it.
- Files of regions that left the grid are deleted. Those of offline regions stay.

See [ADR 0025](adr/0025-private-processed-region-store.md).

With 3D output on, the folder also holds `.anaximander.look-salt`, a secret. The program adds small random differences to
the light and water values that it publishes for the 3D page, so that nobody can read a region's exact settings from them; the secret decides
those differences ([ADR 0069](adr/0069-look-jitter-keyed-per-value-under-a-private-salt.md)). Keep the file private.

- It is made from your two database connection strings, so a lost or damaged file is restored to the same value, with a warning.
- While the file exists it wins, and a new database password changes nothing.
- Without the folder there is no file. Then a changed connection string gives new differences, and the 3D tiles that carry
  such values are made again once ([ADR 0072](adr/0072-skirt-bottoms-follow-the-edge-terrain-and-the-look-salt-comes-from-the-configuration.md)).

Neither the secret nor the connection strings are ever logged or published.

## Stopping, and exit codes

Send SIGTERM or SIGINT, or press Ctrl+C. The program stops taking work, cancels what it is doing, and exits when nothing writes to the
folder any more. That usually takes seconds. It cannot interrupt a codec, a disk or an asset connection that hangs, and it
waits for those as long as it takes ([ADR 0018](adr/0018-update-queue-and-output-lease.md)). Take that into account when you set a stop timeout.

| Exit code | Meaning |
| --- | --- |
| 0 | Batch run or conversion succeeded |
| 1 | Something failed while running: a database, a region, a file, the listener. Finished tiles are kept, and the next run completes the rest |
| 2 | The configuration is wrong, or another process is using the output folder |
| 130 | Stopped on request |

## Logging

By default the program logs to the screen and to `Anaximander.log` in the working directory. The file starts over at 50 MB, and no
older ones are kept.

To change that, copy `log4net.config` from the program's folder, edit the copy, and name it with `--log-config` or
`Startup.LogConfig`. It is a [log4net](https://logging.apache.org/log4net/) file. In it, give log files an absolute path, or start the path with
`%property{AnaximanderWorkingDirectory}` as the original does: a plain relative path starts from the program's folder.

Passwords, keys and the command line are not logged. Nothing is sent to any outside service
([ADR 0020](adr/0020-retire-legacy-telemetry.md)). If the runtime itself crashes, the message goes to standard error, so let
your service manager keep that.

## Convert an old INI file

```sh
dotnet Anaximander.dll --convert-ini old.ini --output Anaximander.toml
```

This writes a new TOML file with the same values and exits. It connects to nothing, and it never overwrites a file. Read the result
before you use it:

- It contains your passwords. On Linux only you can read it at first.
- Your comments are kept, but collected at the top.
- A setting that no longer exists is dropped, with a note on the screen and in the file. A setting that never existed stops the
  conversion.
- Relative paths are kept as they are, and still start from the working directory.

If the conversion misreads a value, look at the quotes in the INI file. **Put connection strings in double quotes**: outside them, a
semicolon starts a comment. Backslashes inside double quotes are ordinary characters, and single quotes have no special meaning.

## How a run works

This part is for maintainers. It states what the code guarantees; operators do not need it.

**Settings.** The Configuration project binds settings to typed options, and the application, the database reader and the renderers use
only those. Region grid coordinates have to be whole numbers from 0 to 16777215, since the map uses single-precision vectors.

**The output lease.** Batch and server mode both take an exclusive lock on `.anaximander.server.lock` before they discover
regions, and hold it until all work has drained. Holding the open file excludes others, not its existence, so it is never deleted.

**Discovery.** Every accepted notification reads the grid's members, registrations, coordinates and database routes again, and
reads terrain and prims against that snapshot. Registration decides whether a region is online, not the category of the
notification: `RegionStop` does not remove a member.

**Neighborhoods.** The coordinator remembers where each region was last drawn, apart from the newest snapshot. New, moved,
removed and notified regions affect the regions around their old and new positions. Each of those is compared with its record and drawn only
if it has to be. Positions that a failed update leaves open are kept and tried again.

**Zoom tiles.** The zoom tiles above all written tiles are composed bottom-up, once each, over the ocean. A child is read
from its lossless cache, or from its public tile when the cache is missing or damaged. A start composes only what lies above the tiles it wrote.
It composes all zoom tiles when the last run or update did not finish, when one is missing or empty, or when the ocean tile, the application or a
setting they depend on changed.

**Records and cleanup.** A region's record is written after its tiles, and the record for the whole grid after everything else. Cleanup runs
only after every render and zoom write succeeded, under a lease on a successfully read member list. A failed read, a failed render or an unknown
region never leads to a deletion.

**Time limits.** Database reads have 30 s, texture waits 60 s and a region's render 120 s by default. With a size in
`DetailCellSize`, a drawing or 3D bake has no limit and ends only on cancellation. The listener gets 30 s to stop after the update worker has drained.

**Resources.** Shutdown cancels rendering, closes the update queue and waits for the worker before it releases the images, the asset
connections and the lease, and then flushes the log. An asset read that finishes late may not write to the cache.

[Integration tests](integration-tests.md) lists the tests that hold these rules in place.
