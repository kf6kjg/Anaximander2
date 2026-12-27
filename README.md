# Anaximander2

Anaximander2 generates map tiles for Halcyon virtual-world grids. It reads core
and region MySQL databases and WHIP texture assets, renders each region from
above, and writes tiles for individual regions and the zoom levels above them.
It runs independently of the simulator.

Use **batch mode** to bring the map up to date once, or **server mode** to do that and
then accept authenticated change notifications. Only regions that
[changed](docs/configuration-and-lifecycle.md#partial-updates) are drawn again. Serve the generated map files
with a separate web server. The renderer draws prims as their shapes (parametric
prims, sculpts and meshes) through a top-down depth buffer, so terrain and prims
intersect and translucent faces blend. Linden trees and grass are drawn too. On grids
whose region databases have the EEP schema, each region is lit, shadowed and hazed
by its own environment; without it the picture is the classic unlit one. Geometry
it cannot draw with certainty is left out; see [rendering](docs/rendering.md).

<!--
Public demo (ADR 0089). Uncomment once the site is deployed (gate G2) and its 3D page has been tried on a phone (gate G3). Take the image
(under 2 MB) from the published snapshot, so it matches what the link shows, and fill in the render's date from its build.json.

[![A rendered grid in the 3D demo](docs/images/demo-snapshot.png)](https://kf6kjg.github.io/Anaximander2/)

The [live demo](https://kf6kjg.github.io/Anaximander2/) is a static snapshot of a development grid rendered on YYYY-MM-DD: two 2D map
viewers and a 3D page, with no server behind them.
-->

## Run the application

The tested platform is **Linux x64**. The framework-dependent distribution
requires both the **.NET 11 and ASP.NET Core 11 runtimes**. Other operating
systems and self-contained distributions have not been verified.

Each [release](https://github.com/kf6kjg/Anaximander2/releases) is also published as a
[container image](https://github.com/kf6kjg/Anaximander2/pkgs/container/anaximander2) (`ghcr.io/kf6kjg/anaximander2:VERSION`); see
[containers](docs/containers.md) for its mounts and probes.

Extract a verified release archive into its own installation directory. Keep
configuration, maps and asset storage outside it. Copy the included
`Anaximander.sample.toml` to a private configuration file. When working from source,
the sample is at [Source/Anaximander/Anaximander.sample.toml](Source/Anaximander/Anaximander.sample.toml).

Before starting, configure:

- Read-only access to the core and region databases in `[Database]`.
- WHIP endpoints in `[Upstreams.NAME]`, selected by `AssetsRead.Servers`.
- A writable `Folders.MapTilePath` for generated output.
- Nonblank `Server.APIKeys` and the listen address when using server mode.

All relative paths resolve from the **process working directory**, including
paths inside the configuration file. Choose that directory explicitly in your
launcher or service definition.

```sh
# Complete render, then exit.
dotnet /opt/anaximander/Anaximander.dll --config /etc/anaximander/Anaximander.toml

# Initial render, then listen for updates.
dotnet /opt/anaximander/Anaximander.dll --config /etc/anaximander/Anaximander.toml --server-mode true
```

Server mode uses port 6473 by default. `/health/ready` returns HTTP 200 after the
initial render completes. Change notifications send a raw API key in the
`Authorization` header; HTTP 204 means the update has finished, except for an
`Environment`-only change, which is accepted and rendered after a delay.
See the [HTTP API](docs/http-api.md) for requests, TLS and overload handling.

SIGINT/SIGTERM trigger cancellation and resource draining. Allow the process to
exit before restarting against the same output. Keep any previous installation
and its maps intact when [upgrading](docs/upgrade.md); older `bin/` directories
can contain operator data alongside binaries.

## Build and test

Install mise, Python 3.12+ and Git, then install the pinned SDK. Restore requires
NuGet access or a populated cache. The Halcyon asset libraries are the
[published NuGet packages](docs/halcyon-libraries.md) Chattel, Chattel-AssetTools and
Halcyon.Whip.Client, pinned by the committed `packages.lock.json` files; no Halcyon
checkout, snapshot or environment variable is involved.

```sh
mise install
mise run restore    # locked: fails if a package differs from the committed lock files
mise run build
mise run build-release
mise run test -- -c Release
```

Build output goes under `artifacts/`. Unit, native rendering and HTTP tests are
container-free. To test published processes with disposable MySQL and WHIP
services, run `mise run test:integration` on Linux x64 with Docker available.
The runner creates a fresh publish and its own service fixtures.

See [building](docs/building.md) for project layout and publish commands, and
[delivery](docs/delivery.md) for verified release packaging and GitHub Actions.
For live code edits, run `mise run dev:init`, configure the local grid connections,
then `mise run dev`. Use `mise run dev:container` for the container loop; the
[development guide](docs/developing.md) covers both and the Halcyon developer grid.

## Documentation

- [Documentation index](docs/README.md)
- [Configuration and lifecycle](docs/configuration-and-lifecycle.md) and [setting defaults](docs/configuration-reference.md)
- [Containers, Compose and Kubernetes](docs/containers.md)
- [Live map relay](docs/live-map-relay.md), the optional separate executable for live object positions
- [Architecture](docs/architecture.md), [rendering](docs/rendering.md) and [database compatibility](docs/database-compatibility.md)
- [Integration tests](docs/integration-tests.md)
- [Project history](docs/history.md) and [architecture decisions](docs/adr/README.md)

Anaximander2 is licensed under the [MIT License](LICENSE), except for third-party code: `third-party/PrimMesher`
(derived from LibreMetaverse's PrimMesher, under its own BSD-style license; see its `LICENSE.txt` and `NOTICE.md`) and
the separately licensed LGPL-2.1-only plant-table generator in `eng/plant-templates` (see its `NOTICE`), which is a
development tool and is not part of the application or its releases.
