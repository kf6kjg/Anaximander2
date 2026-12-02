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
| Source/LiveMap.Load | Load harness: launches the published relay as a process and drives it with stand-in producers and subscribers ([results](live-map-load.md)) |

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

## Load test the live map relay

`mise run load:live-map` publishes the relay (Release, linux-x64) into `artifacts/brief-03-e/relay`, builds the
load harness `Source/LiveMap.Load` and runs the offline cost matrix and the default scenario set against the published
relay as a separate process on loopback (about two hours; results, series and relay logs in `artifacts/brief-03-e/results`).
It needs Linux, `taskset`, and a machine with nothing else busy: the harness records the load average and the busiest
processes before and after every run and repeats a run during which other processes used more than 3 cores.
The relay is pinned to CPUs 8-11 (`relay.cpus` in the scenario file or `--relay-cpus`) and the load generator to
`--self-cpus 0-7,16-23`; both lists are for the 16-core, 32-thread host of [the results](live-map-load.md) and must
be changed on a different machine. Single scenarios, other scenario files, scaled durations and the report command:

```sh
dotnet artifacts/brief-03-e/build/bin/LiveMap.Load/release/LiveMap.Load.dll list
dotnet .../LiveMap.Load.dll run --relay-dll artifacts/brief-03-e/relay/LiveMap.Relay.dll --only state-rate,pause-resume --reps 1 --scale 0.5
dotnet .../LiveMap.Load.dll run --relay-dll ... --scenarios my-scenarios.json     # JSON schema: Scenario.cs, defaults: Source/LiveMap.Load/scenarios/default.json
dotnet .../LiveMap.Load.dll offline --entities 100,1000 --seconds 60 --reps 3
dotnet .../LiveMap.Load.dll report --in artifacts/brief-03-e/results
```

`mise run test-relay` includes a seconds-long smoke scenario of the harness against the built relay, and the checks
that every default scenario is valid configuration. The harness has no simulator dependency; what it measures and
cannot measure is in [live-map-load.md](live-map-load.md).

## Preview 2D map output

```sh
mise run demo
# Explicit output, or a built-in synthetic sample:
mise run demo -- --maps /absolute/path/to/public/maptiles
mise run demo -- --sample
mise run demo -- --sample --live
mise run demo -- --sample-regions 10000 --live
mise run demo -- --relay-url ws://127.0.0.1:6480/live/v1/subscriber
mise run demo -- --grid-url http://127.0.0.1:8002/
```

Open the printed loopback URL to start in Leaflet and use **Demo viewers** to
switch to Classic World Map. The demos have bundled browser assets and work
without an application build. The launcher selects
existing local/dev output or falls back to a labeled sample. See the
[map demo guide](map-demo.md) for filename overrides, controls and isolation.
The sample and `--no-database` need only Python. For real region names, user
counts, ratings and registration status, the launcher uses `--config`,
`ANAX_CONFIG` or the default dev configuration and automatically builds an
isolated .NET MySQL reader. The synthetic live mode also builds an isolated
.NET helper. Both helpers build without a Halcyon snapshot. Run
`mise run test:demo` for Python/Node checks, `mise run test:demo:database`
for the owned Docker-backed MySQL fixture, or `mise run test:demo:browser` for
the two viewers and live relay in an owned headless Chrome profile.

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
