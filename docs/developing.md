# Developing against a local grid

For developers who want to see a change to Anaximander in a map while they work on it. The program runs from source, against the MySQL and WHIP servers of
a grid on your machine, and restarts when you change the code. You need the tools from [building](building.md), Linux x64, and a grid.

## Start a grid

Any Halcyon grid will do whose databases and WHIP server you can reach. Halcyon has one for developers. In a checkout of
[Halcyon](https://github.com/HalcyonGrid/halcyon):

```sh
mise run grid:dev
```

Its test regions come with things to draw. Halcyon's `docs/developing.md` describes it. This grid, and its passwords below, are for your own machine only.

## Set up

In the Anaximander checkout:

```sh
mise install
mise run dev:init
```

This writes `artifacts/dev/config/Anaximander.toml` for you alone to read, with a random API key. It never overwrites a file. Now fill in the
databases and the WHIP server. For Halcyon's developer grid:

```toml
[Database]
MasterDatabaseConnectionString = "Data Source=127.0.0.1;Port=3306;Database=halcyon;User ID=halcyon;Password=halcyon-test-db;"
RDBConnectionStringPartial = "Database=halcyon_rdb;User ID=halcyon;Password=halcyon-test-db;"

[AssetsRead]
Servers = "WHIPExample"

[Upstreams.WHIPExample]
Host = "127.0.0.1"
Port = 32700
Password = "halcyon-test-whip"
```

With a grid of your own, make sure that the database hosts it names for its regions (`RdbHosts.host_name`) can be reached from your machine.

Change these values where they are in the file. TOML allows each table only once, so do not paste them at the end.

To use another file, set `ANAX_CONFIG=/absolute/path/Anaximander.toml` or add `--config PATH`. [Overrides](configuration-and-lifecycle.md#override-a-setting) in the
environment work too.

## Run it with hot reload

```sh
mise run dev
mise run dev -- --parallelism 2     # what follows -- goes to the program
```

This is `dotnet watch`. Small edits, mostly inside methods, are applied while the program runs. After others it builds and starts again by itself.

- **After a restart with new code, every region is drawn again**, because the program itself changed.
- **After an edit that was applied while running, nothing is drawn.** Send a notification with
  [`?force=true`](http-api.md#forcing-an-update) to see its effect.

The program runs in server mode at `http://127.0.0.1:6473`. `/health/ready` answers 200 when the map has been drawn. `ANAX_DEV_PORT` changes the port. Stop it with
Ctrl+C, and wait until it has exited before you start another.

These settings are fixed by the task, whatever the file says: server mode, the address and port, the map folder (`maps/`), the asset folder
(`assets/`) and logging to the screen. Relative paths in the file, for example to an overlay, start from `artifacts/dev/host/data/`.

To look at the result, run `mise run demo` in another terminal. See the [map demo](map-demo.md).

## Run it in a container

Use this to try your code with the runtime image, the read-only file system and the health check of the release image. It needs Docker with **Compose 2.32.0 or later**
and works on Linux only.

```sh
mise run dev:container     # build, start, and watch
```

In another terminal:

```sh
mise run dev:build         # after an edit: build again, then restart the container
mise run dev:logs          # follow the log
mise run dev:down          # remove the container
```

If the build fails, the running container is left alone. Ctrl+C stops the container. Configuration, assets and maps survive both. After a change to
the configuration, run `dev:container` again.

It differs from the [release image](containers.md) in two ways: your build is mounted rather than built in, and it runs as your user
rather than user 1654. It uses the host's network, so the addresses in your configuration stay the same.

Your `ANAX__…` variables are copied to a private file in `artifacts/dev/` when the container starts. Do not commit or share it.

## Where things are

| | |
| --- | --- |
| `artifacts/dev/config/` | The configuration |
| `artifacts/dev/host/data/` | Maps and assets of `mise run dev` |
| `artifacts/dev/container/data/` | Maps and assets of `mise run dev:container` |

`ANAX_DEV_ROOT=/absolute/path` moves all of this. The two ways of running keep separate maps, but use the same port, so stop one before you start the other. For a second,
independent container, set `ANAX_DEV_ROOT`, `ANAX_DEV_PORT` and `ANAX_DEV_PROJECT` (default `anaximander-dev`).

These tasks never stop the grid or touch its data.

## Let the grid report changes

Halcyon simulators tell Anaximander about changes when their `[MapNotices]` section has its address and the API key from your configuration. Halcyon's
`docs/map-change-notices.md` describes that side, and the [HTTP API](http-api.md) this one. Without it, send notifications yourself.
