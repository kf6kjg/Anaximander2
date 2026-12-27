# Upgrade and rollback

1. Stop the old scheduler/service and confirm it has exited. Back up its complete
   configuration, binaries, assets and maps, including UUID lookups. Legacy bin/
   mixes data with binaries: preserve it intact. Retain the old runtime for rollback.
2. Obtain the new Linux x64 archive and verify its SHA-256. Maintainers rebuild
   from the committed NuGet lock files; operators receive the library DLLs, the
   package notices and the lock-file hashes inside the archive. Install .NET and ASP.NET
   Core 11 runtimes for this framework-dependent distribution.
3. Extract into a new versioned installation directory. Keep operator configuration
   and output outside that installation. Convert using
   `dotnet Anaximander.dll --convert-ini OLD.ini --output NEW.toml`.
   Conversion refuses overwrite. Review the result privately before use; all
   relative paths resolve against the process working directory.
4. Review MySqlConnector connection strings and routing credentials with read-only
   DB permissions. Same-host RDB mappings remain optional. No source database
   schema migration is required. Terrain/texture-entry wire formats are preserved.
5. Replace retired Cloud Files upstreams with WHIP. Blank DatabaseFolderPath disables
   local storage; a nonblank folder must already exist. Keep caches separate from
   the preserved legacy deployment. Misses can recover without restarting.
6. Set explicit nonblank comma-separated raw API keys for server mutations. Remove
   permissive-key assumptions. For TLS configure a PFX and password, or terminate
   TLS at a proxy with AdvertisedBaseUri. Do not expose keys in command lines/logs.
7. Choose fresh map output for the first render. Raw TIFF is no longer read; PNG
   caches regenerate. Confirm coordinate/UUID URLs, region orientation, ocean,
   offline policy and zoom ancestry before switching the public server root.
8. Replace Mono/.exe launchers with dotnet/apphost and an explicit --config path.
   Set a writable working directory, private configuration permissions and a service
   account with output/cache permissions. SIGTERM/SIGINT trigger cooperative drain;
   allow active native/transport calls to finish before restarting. Exit codes:
   0 success, 1 operational failure, 2 config/lease conflict, 130 cancellation.
9. Test batch first, then server health `/test`, `/maprules`, key rejection and an
   actual changed-row notification. Serve static map files separately. Compare
   representative grid styling manually; synthetic integration is not a live-grid
   acceptance review. Remote telemetry was retired; forward local logs if desired.

Partial updates, from the version that has them ([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)):

- The first run draws everything once, and later ones only
  [what changed](configuration-and-lifecycle.md#partial-updates). `[Startup] Update = "full"` keeps the old behaviour.
- A batch run now needs the output directory to itself. Started on the directory of a running server or another batch run, it draws nothing and
  exits with code 2. Schedules that refreshed a live server's directory by batch should send that server a notification or restart it.
- Batch runs now keep the lossless zoom caches (`raw/png-v1`) that servers keep, which take additional disk space.
- With `ProcessedDataPath` set, a new version now bakes every 3D tile again along with the 2D tiles; before, a bake was kept unless its own version had changed.
- `MapTilePath` gets a hidden folder, `.anaximander.regions`. Do not serve it.
- A notification no longer draws a region that did not change. Use `?force=true` where one was sent to draw a region anew.

Rollback: stop/drain the new service, switch the web server and launcher back to
preserved old binaries/runtime/config/maps and restart. Do not feed regenerated
PNG cache state or converted TOML to the old executable. Keep the old installation
and data until owner acceptance. No automatic publication or destructive upgrade
script is supplied.
