# Upgrade and roll back

For operators who already run Anaximander. Find your version below. The general steps are the same for every upgrade; then read what is new for you.

- [Every upgrade](#every-upgrade)
- [From 3.0 to 3.1](#from-30-to-31)
- [From 2.x](#from-2x)
- [Check the result](#check-the-result)
- [Roll back](#roll-back)

## Every upgrade

1. **Read** what changed for your version, below, and adjust a *copy* of your configuration.
2. **Stop** the old program and any schedule that starts it. Wait until it has exited.
3. **Back up** the configuration and the whole map folder, `by_uuid` included. It holds the positions of regions that are offline now. Note
   which version you ran.
4. **Install and start** the new version, in the way that you installed the old one:

### With the container

In `/srv/anaximander`, or wherever your Compose file is, put the new version number in the `ANAX_IMAGE` line of `.env`. Then:

```sh
docker compose pull
docker compose up -d
docker compose logs -f
```

Compare your `compose.yaml` with the [new version's](../deploy/compose.yaml) as well. It seldom changes.

### With the archive

Download, check and unpack the release as in [steps 1 and 2 there](install-from-archive.md#1-install-the-runtime), into a folder of its own such as
`/opt/anaximander-VERSION`, never over the old one. Point the link `/opt/anaximander` at it and start the service. Keep the old folder, and the old runtime if that
changes.

### The first run

**The first run of a new version draws everything once**, 3D tiles included, and later ones only what
[changed](configuration-and-lifecycle.md#partial-updates). Plan for the time, and in a container for a start limit that is long enough. The old tiles
stay in place until each is replaced.

No upgrade changes your databases: the program only reads them.

## From 3.0 to 3.1

Your configuration works as it is. What you will notice:

- **A 3D map is written by default**, to `3d/` in the map folder. It takes more time, memory and disk space. To go on without it, set `Enabled = false`
  in a `[Tiles3D]` table.
- **Only changed regions are drawn**, at a start and on a notification
  ([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)). `[Startup] Update = "full"` draws every region at each start, as before.
- **A notification does not draw a region that did not change.** If you sent notifications to have a region drawn anew, add
  [`?force=true`](http-api.md#forcing-an-update).
- **A batch run needs the map folder to itself.** Started on the folder of a running server or of another batch run, it draws nothing and exits with
  code 2. If a schedule refreshed a live server's folder that way, send the server a notification instead, or restart it.
- **There is a new hidden folder** in the map folder, `.anaximander.regions`. Your web server must not publish names that start with a dot.
  See [serve the files](../README.md#5-serve-the-files).
- **Batch runs use more disk space**, because they now keep the uncompressed zoom pictures in `raw/` that servers already kept.
- **A region whose position is unknown no longer stops the run.** It is [skipped with a warning](configuration-and-lifecycle.md#offline-and-crashed-regions).
- **More tables are read.** If you granted `SELECT` on single tables rather than on whole databases, add these two in the region databases:

  | Table | Without the permission |
  | --- | --- |
  | `region_terrain_materials` | Regions **fail to draw**. (If the table does not exist, because your Halcyon is older, nothing is wrong) |
  | `primitems` | There is a warning. Every object counts as unscripted, and animated objects are drawn at rest |

New settings, all optional: [`Startup.Update` and `Startup.ScriptedRedrawThreshold`](configuration-reference.md#startup),
[`MapTileInfo.DetailCellSize`](configuration-reference.md#detailcellsize) and
[`Tiles3D.Enabled` and `Tiles3D.RetainHours`](configuration-reference.md#tiles3d).

## From 2.x

Version 2.x ran on Mono or the .NET Framework. Do all of the following, and then read [From 3.0 to 3.1](#from-30-to-31) as well.

1. **Keep the old installation whole.** Its `bin/` folder can hold your configuration, assets and maps next to the program. Copy it; never clean it or unpack a new version
   into it. Keep Mono too, until you are sure that you will not go back.
2. **Install the new version**, with the [container](../README.md#1-get-the-container-ready), which is the easier way, or from the
   [archive](install-from-archive.md), which needs the .NET 11 and ASP.NET Core 11 runtimes.
3. **Convert the configuration.** This writes a new file and never overwrites one. [Read the result](configuration-and-lifecycle.md#convert-an-old-ini-file)
   before you use it.

   ```sh
   # With the container, in the folder of OLD.ini:
   docker run --rm --user "$(id -u):$(id -g)" -v "$PWD:/work" -w /work \
     ghcr.io/kf6kjg/anaximander2:VERSION --convert-ini OLD.ini --output Anaximander.toml
   # With the archive:
   dotnet /opt/anaximander/Anaximander.dll --convert-ini OLD.ini --output Anaximander.toml
   ```

4. **Check the paths.** Relative paths start from the folder that the program is started in. Absolute paths are safer. The container sees only
   `/config` and `/data`, and always writes the map to `/data/maps`.
5. **Check the database account.** Reading is all it needs. The connection strings are now those of
   [MySqlConnector](https://mysqlconnector.net/connection-options/), which does not know every option of the older library.
6. **Replace Cloud Files by WHIP.** WHIP is the only [asset server](configuration-and-lifecycle.md#asset-servers) type left.
   If `DatabaseFolderPath` is set, the folder has to exist. Give the new version its own, apart from the old one's.
7. **Set an API key for server mode.** The server does not start without one, and refuses callers that do not present it.
   Tell your notifiers. For HTTPS see [set up the listener](http-api.md#set-up-the-listener).
8. **Use a new, empty map folder** for the first run. Copy `by_uuid` from the old one into it if regions are offline, so that they can be placed. The old uncompressed TIFF files
   are not read any more.
9. **Change what starts the program.** With the container, Docker does. With the archive it is now `dotnet Anaximander.dll --config PATH`. Give the service a working directory that it can write to.
   See [run it as a service](configuration-and-lifecycle.md#run-it-as-a-service), also for how it stops and its exit codes.
10. **If you used Rollbar** crash reports: they are gone. Remove its appender from your log configuration, and forward the
    [log](configuration-and-lifecycle.md#logging) yourself if you want that.

The look changes as well. If your grid stores environments (EEP), regions are now lit and shadowed by them. `[Environment] Enabled = false` keeps
the flat, classic look. See [region environments](configuration-and-lifecycle.md#region-environments).

## Check the result

Run in batch mode first and look at the exit code and the log. Then, before you point your web server at the new files:

- a few regions that you know: in the right place, the right way up, looking right;
- the ocean, the zoomed-out tiles, and a region that is offline;
- a tile and a `by_uuid` file through the web server, and that `/.anaximander.regions/` is refused.

In server mode also check:

- `/health/ready` answers 200, and `/test` answers `OK`;
- a notification without the key gets 403;
- a notification after a real change gets 204, and the tile changes.

## Roll back

1. Stop the new version and wait until it has exited.
2. Go back to the old program (the old version number in `.env`, or the old folder), the old configuration and, for 2.x, the old map folder and runtime.
3. Start it.

**To 3.0:** use the configuration from before the upgrade. Version 3.0 refuses a file with the new settings. It can go on in the same map folder. It does not
keep `3d/` up to date, so delete that folder or stop publishing it.

**To 2.x:** go back to the map folder and the INI file that you kept. Version 2.x cannot read the TOML file, and should not be given the new version's
map folder.

Keep the old program, configuration and maps until you are satisfied with the new version.
