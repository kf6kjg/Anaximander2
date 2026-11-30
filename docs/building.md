# Building and testing

The solution is [Anaximander.slnx](../Anaximander.slnx), targeting .NET 11.
Linux x64 is the tested build and runtime platform.
[mise.toml](../mise.toml) pins the SDK and defines the build/test tasks;
[Directory.Packages.props](../Directory.Packages.props) owns public package versions.

## Prerequisites

- mise and the pinned SDK (`mise install`).
- Python 3.12+ and Git for library snapshot and release tooling.
- Public NuGet access or a populated package cache.
- An explicitly selected [verified Halcyon snapshot](halcyon-libraries.md), with
  its independently trusted manifest ID.
- Docker accessible to the caller for integration tests and container builds.

Ordinary application builds consume the snapshot without building or modifying
Halcyon. No simulator assemblies or sibling project references are required.

## Build

From the repository root:

```sh
mise install
export HalcyonLibraryRoot=/absolute/path/to/imported-snapshot
export HalcyonSnapshotId=INDEPENDENTLY_TRUSTED_MANIFEST_ID
mise run build
mise run build-release
```

Output defaults to ignored `artifacts/`, separated by project and configuration.
For disposable verification, append `-p:ArtifactsPath=/tmp/your-workspace` to a
build or `dotnet test` command. Never build into or clean an older `bin/` directory:
it can contain operator configuration, assets, maps and caches.

All projects participate in Debug and Release:

| Project | Responsibility |
| --- | --- |
| Source/Anaximander | Executable, rendering, assets, tile output and orchestration |
| Source/Configuration | Typed options, TOML, INI conversion and validation |
| Source/DataReader | Read-only MySQL access, discovery and region snapshots |
| Source/RestApi | Kestrel HTTP API and serialized update scheduling |
| Source/UnitTests | Unit, rendering, HTTP and service integration tests |
| Source/LiveMap | Live map wire protocol codec and its normative rules ([specification](live-map/README.md)) |
| Source/LiveMap.StandIn | Simulator-free live map producer, the relay's test producer |
| Source/LiveMap.Tests | Live map conformance vectors and stand-in tests |
| Source/LiveMap.Relay | The live map relay, a separate executable ([operator guide](live-map-relay.md)) |
| Source/LiveMap.Relay.Tests | Relay tests in process and against the built relay executable |

The test assembly retains the name `IntegrationTests`; NUnit categories select
the container-free and service-backed suites.

For a running development session, use `mise run dev:init` then `mise run dev`.
`mise run dev:container` runs a watched runtime container. Both require configuring
local grid endpoints first; see [developing](developing.md) for the full workflow.

## Test

```sh
mise run test -- -c Release       # container-free unit, native rendering and HTTP
mise run test:integration         # Docker; fresh Linux publish and real services
mise run test:all                 # both suites
```

Integration fails with a diagnostic when Docker is unavailable. It uses owned
temporary services and workspaces; see [integration tests](integration-tests.md)
for prerequisites, pins and output review.

Focused tasks are `test-foundation` (geometry), `test-rendering`, `test-http`,
`test-configuration` and `test-relay` (live map codec and relay, including the relay
executable started from its build output; no Docker). `test-database` aliases the complete integration runner,
including its fresh publish. The [rendering guide](rendering.md) also describes
the standalone native-rendering smoke and visual review commands.

## Preview 2D map output

```sh
mise run demo
# Explicit output, or a built-in synthetic sample:
mise run demo -- --maps /absolute/path/to/public/maptiles
mise run demo -- --sample
```

Open the printed loopback URL. This independent, read-only Leaflet demo has
bundled browser assets and needs no application build. It selects
existing local/dev output or falls back to a labeled sample. See the
[map demo guide](map-demo.md) for filename overrides, controls and isolation.
The sample and `--no-database` need only Python. For real region names, user
counts, ratings and registration status, the launcher uses `--config`,
`ANAX_CONFIG` or the default dev configuration and automatically builds an
isolated .NET MySQL reader; no Halcyon snapshot is needed. Run
`mise run test:demo` for Python/Node checks, or `mise run test:demo:database`
for its owned Docker-backed MySQL fixture.

## Publish locally

With the snapshot environment variables still set:

```sh
mise exec -- dotnet publish Source/Anaximander/Anaximander.csproj \
  -c Release -r linux-x64 --self-contained false \
  -p:ArtifactsPath=/tmp/anax-publish-build -o /tmp/anax-published
```

The target directory must be disposable. This framework-dependent publish needs
both Microsoft.NETCore.App and Microsoft.AspNetCore.App 11.0 at runtime. Samples,
log4net configuration and snapshot notices/provenance accompany the application.
Use a private operator configuration and separate output when running it.

SDK-generated assembly metadata takes `Version` and `InformationalVersion` build
properties; default Version is 1.0.0 and AssemblyVersion is 1.0.0.0.
For distribution, use [release packaging](delivery.md), which exports committed
source, collects notices and verifies the extracted archive. A local publish alone
does not perform those release checks.
