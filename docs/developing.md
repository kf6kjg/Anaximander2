# Running while you edit

Development uses the pinned SDK and explicitly selected library snapshot from
[building](building.md). Linux x64 is the verified platform. Start your local
grid's MySQL and WHIP services separately; Anaximander does not provision a grid.

```sh
mise install
export HalcyonLibraryRoot=/absolute/path/to/imported-snapshot
export HalcyonSnapshotId=INDEPENDENTLY_TRUSTED_MANIFEST_ID
mise run dev:init
```

Edit `artifacts/dev/config/Anaximander.toml`: set the core database connection,
region database credentials/schema, and the WHIP upstream host, port and password.
The generated file has a random notification API key and loopback database host;
database/WHIP credentials remain placeholders until you supply them. Initialization
creates a private file (0600 on Unix) and refuses to overwrite any existing file.
Use a database account with SELECT access to the core and region schemas.

`ANAX_CONFIG=/absolute/private/Anaximander.toml` or `--config PATH` selects a different
file for either launcher. Existing `ANAX__Section__Key` overrides are supported in
both modes. The container launcher snapshots those overrides into a private ignored
Compose file; rerun it after changing environment values. Do not commit that file.

## Host: automatic hot reload

```sh
mise run dev
# Application arguments are forwarded, for example:
mise run dev -- --parallelism 2
```

`dotnet watch` builds Debug and watches the executable and referenced projects.
Supported edits, usually method bodies, apply live; unsupported edits rebuild and
restart automatically without an input prompt. A restart performs the full initial
render again. Hot reload does not itself schedule a render: send an authenticated
region notification to exercise a changed renderer, or restart for a full render.
See [the .NET watch contract](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-watch).

The launcher always runs in server mode, listening on `127.0.0.1:6473`. Set
`ANAX_DEV_PORT` to change that port. These dev tasks force maps to `maps/`, local
asset storage to `assets/`, and stdout logging, relative to their private working
directory. Other relative settings (overlays, certificates, placeholder images)
also resolve there; copy those files into that directory or use accessible paths.
The config's API keys and advertised URI still apply. Local readiness is
`http://127.0.0.1:6473/health/ready` and becomes 200 after initial rendering.
Press Ctrl-C and allow resource draining to finish before starting another writer.

## Container: watched Debug output

Requires Docker and **Compose 2.32.0+**, the minimum for
[`develop.watch` with `action: restart`](https://docs.docker.com/reference/compose-file/develop/).
The launcher checks the version before publishing.

```sh
mise run dev:container
# In another terminal, after editing code:
mise run dev:build
# Follow logs separately, or stop/remove the development container:
mise run dev:logs
mise run dev:down
```

The first command publishes current working source in Debug, then starts Compose
in the foreground with watch enabled. Each successful `dev:build` publishes again
and updates a completion marker; Compose restarts the process only after that
publish succeeds. Failed compilation leaves the running container alone. This loop
uses no application image build or release archive. Ctrl-C stops the attached
container; `dev:down` removes it. Configuration, caches and maps survive both.
Config edits need a process restart; rerun `dev:container` after changing config.

The container uses the same pinned ASP.NET runtime as the release image, a read-only
root and app/config mounts, temporary `/tmp`, stdout logging and the real readiness
probe. It runs with your UID/GID so private config and generated files need no chown.
This differs from the release image's UID 1654. No image is published. See
[containers](containers.md) for the release workflow.

Host and container modes use separate state under `artifacts/dev/host/` and
`artifacts/dev/container/`; builds, maps and assets never use legacy `bin/`.
`ANAX_DEV_ROOT=/absolute/path` relocates the entire workspace. Stop the existing
mode before switching: both intentionally use the same port, but independent maps
avoid accidental output sharing. The Compose project is `anaximander-dev` and owns
only the Anaximander service. Set `ANAX_DEV_PROJECT` with a separate workspace and
port to run an independent instance. No task stops or resets the grid's services
or volumes.

## Connecting to Halcyon's developer grid

Halcyon's brief 26 (2026-11-14), decision 11, specifies a developer Compose overlay
using host networking, loopback MySQL/WHIP at fixed ports, watched build-output
containers, and optional host processes. That is a planned integration contract;
the inspected Halcyon checkout does not yet provide those launch tasks/configs.

When available, start the grid with its `mise run grid:dev`, then point the private
Anaximander config at its documented loopback MySQL and WHIP endpoints. Copy the
actual schema names, ports and credentials from that grid's configuration; this
repository supplies no guessed grid defaults. `RdbHosts.host_name` must be reachable
from the host namespace too (optional `host:port` routing is supported). The dev
container's host networking lets those endpoints and simulator probes work the same
as host mode, without Docker service-name translation or joining another Compose
project. No Halcyon source, simulator assembly or grid volume is mounted here.

For simulator notifications, configure its Anaximander endpoint/key using the
grid's supported settings and this dev config's `Server.APIKeys`; see the
[HTTP contract](http-api.md). This launcher does not change simulator configuration
or auto-register a sender. Choose `Server.AdvertisedBaseUri` if notifications must
use an address other than the local listener. Health checks require no API key.

Native Linux host networking is verified. Docker Desktop host networking is an
opt-in feature on supported Desktop versions; this launcher currently requires
Linux, and Desktop/macOS/Windows execution and an actual brief-26 grid hookup remain
unverified. The isolated integration suite verifies real MySQL/WHIP behavior
independently of that future grid.
