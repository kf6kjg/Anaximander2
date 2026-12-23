# Building and testing

The solution is [Anaximander.slnx](../Anaximander.slnx), targeting .NET 11.
Linux x64 is the tested build and runtime platform.
[mise.toml](../mise.toml) pins the SDK and defines the build/test tasks;
[Directory.Packages.props](../Directory.Packages.props) owns package versions, including the
Halcyon libraries, and each project's committed `packages.lock.json` pins what they resolve to.

## Prerequisites

- mise and the pinned SDK (`mise install`).
- Python 3.12+ and Git for the release and development tooling.
- Public NuGet access (nuget.org) or a populated package cache.
- Access to raw.githubusercontent.com once, for the two texture modules (below). No compiler is needed.
- Docker accessible to the caller for integration tests and container builds.

The Halcyon libraries are the published [packages](halcyon-libraries.md) Chattel,
Chattel-AssetTools and Halcyon.Whip.Client. Builds never build or modify Halcyon, and
no simulator assemblies or sibling project references are required.

## Build

From the repository root:

```sh
mise install
mise run restore          # locked mode: fails when a package differs from the lock files
mise run build
mise run build-release
```

`mise run restore` restores all 15 projects that have a lock file (the solution's 11 and the four
outside it: the two demo helpers and the two smoke consumers) in locked mode.
An ordinary `dotnet restore` (and so `mise run build`) is not locked: it still uses the
committed lock files and rewrites one only when a project's dependencies changed; any lock-file
diff that is not a deliberate `mise run restore:update` is a bug to investigate.
CI, `mise run test:integration`, `eng/release.py`, `eng/test-demo-database.py`, the demo launchers
(`eng/demo.py`, `eng/demo_live.py`), `eng/dev.py` and `mise run load:live-map` restore with
`RestoreLockedMode`, so a stale lock file or a package whose content hash differs fails the
restore (the demo launchers then report that their helper could not be built); after a package change run
`mise run restore:update` first. To change a
version, edit [Directory.Packages.props](../Directory.Packages.props), run
`mise run restore:update` and commit the lock files; see [library notes](halcyon-libraries.md).

`mise run build`, `build-release` and `test` first run `mise run vendor:textures` (`python3 eng/vendor-basis.py`), which fetches the 3D tiles' texture encoder and
transcoder: two WebAssembly modules (9.5 MB) of basis_universal 2.50, from one commit, checked against the SHA-256 list in
[third-party/BasisUniversal](../third-party/BasisUniversal/NOTICE.md) and kept in its git-ignored `modules/` folder
([ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md)). When they are in place it does nothing and needs no network; `--from FOLDER` takes them from a folder. Without
them the build succeeds with a message, the service writes the 3D tiles' pictures as JPEG and PNG and says so at startup, and the tests of `Ktx2TileTests` fail and name the command.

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

### Writing tests: parallel by default

Each test assembly (IntegrationTests, LiveMap.Tests, LiveMap.Relay.Tests) runs its fixtures in parallel
(`Parallelism.cs`: `ParallelScope.Fixtures`, with a `LevelOfParallelism`); the tests inside one fixture run one after
another, so instance fields and `[SetUp]` need no care. A fixture is safe only when it shares nothing with the others
in the process. Use these rules, and mark a fixture `[NonParallelizable]` (it then runs alone, after the parallel fixtures
finish, so a long one adds its whole duration to the run) when it:

- captures or reconfigures log4net (the repository is process-wide; a `MemoryAppender` on the root logger sees every test);
- measures process-wide memory (`GC.GetTotalMemory`, working set) or asserts on a static cache's contents
  (the `ParametricMesher` shape cache, the J2K deployment probe);
- asserts a wall-clock bound that other CPU-bound tests could break (latency limits, per-frame cost with busy builder threads);
- redirects the console, changes the current directory, culture or an environment variable, or uses a fixed port or path;
- launches a process (the relay executable, the application).

`[NonParallelizable]` on a single test method does not make it exclusive: it takes effect on the fixture, so put such a test
in a fixture of its own. Use `Directory.CreateTempSubdirectory` for files and port 0 for listeners. Prefer test seams on the object under
test over statics. Rendering tests are memory-bandwidth
bound: more workers than the configured level do not finish the suite sooner, they only make each test slower.
`ANAX_RENDER_REVIEW_DIR` writes review images by fixed names; run with `-- NUnit.NumberOfTestWorkers=1` when collecting them.

## Load test the live map relay

`mise run load:live-map` publishes the relay (Release, linux-x64) into `artifacts/live-map-load/relay`, builds the
load harness `Source/LiveMap.Load` and runs the offline cost matrix and the default scenario set against the published
relay as a separate process on loopback (about two hours; results, series and relay logs in `artifacts/live-map-load/results`).
It needs Linux, `taskset`, and a machine with nothing else busy: the harness records the load average and the busiest
processes before and after every run and repeats a run during which other processes used more than 3 cores.
The relay is pinned to CPUs 8-11 (`relay.cpus` in the scenario file or `--relay-cpus`) and the load generator to
`--self-cpus 0-7,16-23`; both lists are for the 16-core, 32-thread host of [the results](live-map-load.md) and must
be changed on a different machine. Single scenarios, other scenario files, scaled durations and the report command:

```sh
dotnet artifacts/live-map-load/build/bin/LiveMap.Load/release/LiveMap.Load.dll list
dotnet .../LiveMap.Load.dll run --relay-dll artifacts/live-map-load/relay/LiveMap.Relay.dll --only state-rate,pause-resume --reps 1 --scale 0.5
dotnet .../LiveMap.Load.dll run --relay-dll ... --scenarios my-scenarios.json     # JSON schema: Scenario.cs, defaults: Source/LiveMap.Load/scenarios/default.json
dotnet .../LiveMap.Load.dll offline --entities 100,1000 --seconds 60 --reps 3
dotnet .../LiveMap.Load.dll report --in artifacts/live-map-load/results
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

Open the printed URL (loopback unless `--host ADDRESS` or `ANAX_DEMO_HOST` names another IPv4 address, see the
[map demo guide](map-demo.md)) to start in Leaflet and use **Demo viewers** to
switch to Classic World Map. The demos have bundled browser assets and work
without an application build. The launcher selects
existing local/dev output or falls back to a labeled sample. See the
[map demo guide](map-demo.md) for filename overrides, controls and isolation.
The sample and `--no-database` need only Python. For real region names, user
counts, ratings and registration status, the launcher uses `--config`,
`ANAX_CONFIG` or the default dev configuration and automatically builds an
isolated .NET MySQL reader. The synthetic live mode also builds an isolated
.NET helper. Both helpers build without the Halcyon libraries. Run
`mise run test:demo` for Python/Node checks, `mise run test:demo:database`
for the owned Docker-backed MySQL fixture, or `mise run test:demo:browser` for
the two viewers and live relay in an owned headless Chrome profile.

### Browser check: retries and temp folder

The 3D part of `mise run test:demo:browser` (also `-- --only-3d`) drives Chrome on software WebGL, which on a busy
machine can lose its GPU process or WebGL context, crash, stop answering or miss a load deadline. These are the
machine's failures, not the code's, so the 3D check repeats itself on a fresh Chrome, server and folder, at most
twice (`ANAX_DEMO_BROWSER_RETRIES=0` turns this off), and logs `[3d] INFRASTRUCTURE RETRY n of m` with the cause. The
last line of a run says how many retries it took.

What counts as infrastructure (`eng/browser-check-infra.mjs`, tested in `eng/browser-check-infra.test.mjs`):
Chrome's lost-GPU lines ("GPU state invalid after WaitForGetOffsetInRange"), a lost WebGL context, a crashed or
closed Chrome, a Chrome call unanswered for 30 s (stretched up to 3x when the speed probe below shows the machine is
slow), a Chrome that did not start, a page or tile load of 30 s or more that ran out while the page raised no error,
and any other failure that follows one of those signs in the same attempt. An assertion failure is never
infrastructure and is never retried, whatever Chrome reported, and neither is a short wait that ran out or an
exception without such a sign: they fail the run at once, as before. A retry repeats the whole 3D check, because its
blocks share the page's state and the tileset on disk; a block cannot be re-run alone.

To make these less likely, that Chrome runs with its GPU watchdog and background throttling off, and the check starts by
timing a fixed loop in the page, then stretches its waits and Chrome's answer time by how much slower than idle the
machine is (at most 3x). Assertion failures that remain under heavy load are the check's own and are not retried; a
`[3d] note:` line says when Chrome had reported a lost GPU during the failed attempt. Retrying an assertion failure that
comes with such a lost-GPU sign was considered and declined (owner, 2026-12-18): a real GPU loss under load is rare, and
the note makes it plain; revisit if it starts costing runs.

The run's files live in one folder, `$TMPDIR/anax-demo-browser-<pid>-<random>`, removed on success, failure and
SIGINT, SIGTERM or SIGHUP. `--keep-temp` or `ANAX_DEMO_KEEP_TEMP=1` keeps it for debugging and prints its path.
(Node's `mkdtemp` here left a literal `XXXXXX` in the name; the folder is now named by the check itself.) A run that
was killed with SIGKILL cannot clean up; delete its `anax-demo-browser-*` folder by hand.

## Publish locally

```sh
mise exec -- dotnet publish Source/Anaximander/Anaximander.csproj \
  -c Release -r linux-x64 --self-contained false -p:RestoreLockedMode=true \
  -p:ArtifactsPath=/tmp/anax-publish-build -o /tmp/anax-published
```

The target directory must be disposable. This framework-dependent publish needs
both Microsoft.NETCore.App and Microsoft.AspNetCore.App 11.0 at runtime. Samples
and log4net configuration accompany the application; the Halcyon libraries and the
native SkiaSharp asset (`libSkiaSharp.so`) arrive as the packages' own files.
Use a private operator configuration and separate output when running it.

SDK-generated assembly metadata takes `Version` and `InformationalVersion` build
properties; a build that is not a release is Version 0.0.0-dev, so it cannot be taken
for one (the release version comes only from the tag, [ADR 0084](adr/0084-release-from-a-version-tag.md)),
and AssemblyVersion is 1.0.0.0.
For distribution, use [release packaging](delivery.md), which exports committed
source, collects notices and verifies the extracted archive. A local publish alone
does not perform those release checks.
