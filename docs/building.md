# Building and testing

For developers who build Anaximander from source or change it. To run a release you need none of this, only a container: see
[Run the application](../README.md#run-the-application). To run your build against a local grid while you edit, see [developing](developing.md).

## What you need

- **Linux x64**, the only platform on which it is built and tested.
- **[mise](https://mise.jdx.dev/)**, which installs the right .NET SDK and runs the tasks in [mise.toml](../mise.toml).
- **Python 3.12 or later, and Git.**
- **Access to nuget.org**, or a filled package cache, and once to raw.githubusercontent.com for two [texture modules](#the-texture-modules).
- **Docker**, only for the integration tests and for images. Your user must be allowed to use it.

You need no compiler and no copy of Halcyon.

## Build

From the root of the repository:

```sh
mise install
mise run restore          # fetch the packages; fails if one differs from the lock files
mise run build            # Debug
mise run build-release    # Release
mise run test             # no Docker, no database
```

The output goes to `artifacts/`, which Git ignores. To build somewhere else, add `-p:ArtifactsPath=/tmp/your-workspace` to a `dotnet build` or
`dotnet test` command.

**Never build into or clean an old `bin/` folder.** Installations of version 2.x keep configuration, assets and maps there.

## The projects

The solution is [Anaximander.slnx](../Anaximander.slnx), for .NET 11. It has 11 projects:

| Project | What it is |
| --- | --- |
| Source/Anaximander | The program: drawing, assets, tile output, and what ties them together |
| Source/Configuration | Settings: TOML, INI conversion and typed options |
| Source/DataReader | Read-only access to MySQL, and the discovery of regions |
| Source/RestApi | The HTTP API and the queue of updates |
| Source/UnitTests | Unit, drawing, HTTP and integration tests. Its assembly is named `IntegrationTests` |
| Source/LiveMap | The messages of the live map and their rules ([specification](live-map/README.md)) |
| Source/LiveMap.StandIn | A producer of live map data that needs no simulator, for tests |
| Source/LiveMap.Tests | Tests of the two above |
| Source/LiveMap.Relay | The [live map relay](live-map-relay.md), a separate program |
| Source/LiveMap.Relay.Tests | Tests of the relay, in process and as a program |
| Source/LiveMap.Load | A load test for the relay ([results](live-map-load.md)) |

## Packages and lock files

[Directory.Packages.props](../Directory.Packages.props) holds the version of every package, and each project has a committed
`packages.lock.json` with what those resolve to. The [Halcyon libraries](halcyon-libraries.md) are ordinary packages among them.

To change a package:

1. edit the version in `Directory.Packages.props`;
2. run `mise run restore:update`, which writes the lock files again;
3. check the difference, and commit the lock files with the change.

`mise run restore` covers the 15 projects that have a lock file: the 11 above, two helpers of the map demo and two small test programs.

Where a build has to be reproducible, the restore is **locked**: it fails if a lock file is out of date or a package differs from its recorded hash.
That holds for `mise run restore`, CI, the integration tests, the release script, the demo's helpers, `eng/dev.py` and the relay's load test. `mise run build` is not
locked. It changes a lock file only when a project's packages changed. If you see such a change and did not mean it, find out why before you commit it.

### The texture modules

The pictures of the 3D map are compressed by two WebAssembly modules (9.5 MB) from basis_universal
([ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md)). `build`, `build-release` and `test` fetch them the first time, check them
against [recorded hashes](../third-party/BasisUniversal/NOTICE.md), and keep them in `third-party/BasisUniversal/modules/`, which Git ignores.

Without a network, run `python3 eng/vendor-basis.py --from FOLDER` to take them from a folder. Without the modules the build still succeeds, with a message.
The program then writes these pictures as JPEG and PNG, and says so when it starts, and the tests in `Ktx2TileTests` fail.

## Test

```sh
mise run test -- -c Release       # units, drawing and HTTP; no Docker
mise run test:integration         # the published program with real MySQL and WHIP servers in Docker
mise run test:all                 # both
```

[Integration tests](integration-tests.md) describes the second. These run a part only:

| Task | Tests |
| --- | --- |
| `test-foundation` | Prim positions and transforms |
| `test-rendering` | Assets, drawing and file output |
| `test-http` | The HTTP API |
| `test-configuration` | Settings, conversion and checks |
| `test-relay` | The live map messages and the relay; no Docker |
| `test-database` | The same as `test:integration` |
| `test:release` | The version rules of the release script; Python only |
| `test:demo`, `test:demo:database`, `test:demo:browser` | The [map demo](map-demo.md) |
| `test:fidelity` | The scripts that compare tiles with [viewer pictures](fidelity-capture.md) |

[Rendering](rendering.md) describes how to check pictures by eye.

### Writing tests: parallel by default

In IntegrationTests, LiveMap.Tests and LiveMap.Relay.Tests, fixtures run at the same time as each other (`Parallelism.cs`), and the tests inside a
fixture one after another. So fields and `[SetUp]` need no care, but fixtures must not share anything.

Mark a fixture `[NonParallelizable]` if it does one of the following. It then runs alone after all others, so keep it short.

- It captures or changes log4net, which is one for the whole process: a `MemoryAppender` on the root logger sees every test.
- It measures the memory of the process (`GC.GetTotalMemory`, working set), or checks what is in a static cache, such as the
  `ParametricMesher` shape cache.
- It checks a time that other busy tests could stretch.
- It redirects the console; changes the current folder, the culture or an environment variable; or uses a fixed port or path.
- It starts a program, such as the relay or the application.

`[NonParallelizable]` on a single test takes effect on its whole fixture, so give such a test a fixture of its own.

For files use `Directory.CreateTempSubdirectory`, and for listeners port 0. Prefer something to hook into on the object under test over a static.
More workers than the configured number do not finish the drawing tests sooner, because memory speed is their limit.

`ANAX_RENDER_REVIEW_DIR=FOLDER` makes the drawing tests write pictures to look at. Their names are fixed, so add
`-- NUnit.NumberOfTestWorkers=1` when you collect them.

### Browser check: retries and temp folder

`mise run test:demo:browser` drives the demo pages in a headless Chrome. Add `-- --only-3d` for the 3D page alone. Without a graphics card, a busy machine
can lose Chrome's GPU process, crash it or make it miss a deadline. That says nothing about the code, so the 3D check then starts over with a
fresh Chrome, server and folder.

- It starts over at most twice. `ANAX_DEMO_BROWSER_RETRIES=0` turns that off.
- Each time it logs `[3d] INFRASTRUCTURE RETRY n of m` with the cause, and the last line of the run gives the number.
- **A failed assertion is never retried.** If Chrome had lost its GPU in the same attempt, a `[3d] note:` line says so.
- The whole 3D check is repeated, since its parts build on each other.

These count as the machine's fault (`eng/browser-check-infra.mjs`): a lost GPU or WebGL context; a Chrome that crashed, closed or did not start; a
call to Chrome without an answer for 30 s; a load of 30 s or more that ran out without an error in the page; and any failure, other than an assertion, that
follows one of these in the same attempt. A short wait that ran out does not count.

The check measures the machine's speed first and stretches its waits by up to three times.

Its files are in `$TMPDIR/anax-demo-browser-<pid>-<random>`, and are removed at the end, also after a failure or Ctrl+C.
`--keep-temp` or `ANAX_DEMO_KEEP_TEMP=1` keeps them and prints the path. After a `kill -9`, delete the folder yourself.

## Look at a map

```sh
mise run demo                                         # your development output, or a sample
mise run demo -- --maps /absolute/path/to/maptiles    # a map folder of your choice
mise run demo -- --sample                             # an invented map; needs only Python
```

Open the address it prints. The [map demo guide](map-demo.md) has the other options, such as region names from the database and live
avatars.

## Publish locally

```sh
mise exec -- dotnet publish Source/Anaximander/Anaximander.csproj \
  -c Release -r linux-x64 --self-contained false -p:RestoreLockedMode=true \
  -p:ArtifactsPath=/tmp/anax-publish-build -o /tmp/anax-published
```

Use an output folder that you can throw away. The result needs the .NET 11 and ASP.NET Core 11 runtimes, and contains everything else, the native
SkiaSharp library included. Run it with a configuration and a map folder of its own.

Such a build calls itself version 0.0.0-dev, so that nobody takes it for a release: a release gets its version only from its tag
([ADR 0084](adr/0084-release-from-a-version-tag.md)). To make something to hand out, use [release packaging](delivery.md). It builds from committed
source, collects the licenses and tests the archive, which a local publish does not.

## Load test the live map relay

```sh
mise run load:live-map
```

This publishes the relay and loads it with invented producers and subscribers, as separate programs on this machine. It takes about two hours. The results go to
`artifacts/live-map-load/results`.

It needs Linux, `taskset` and **a machine that does nothing else**. It records the load before and after each run, and repeats a run during which
other programs used more than three cores.

The CPU numbers are for the 16-core machine of [the published results](live-map-load.md): the relay runs on CPUs 8–11 (`relay.cpus` in the scenario file, or
`--relay-cpus`), and the load generator on 0–7 and 16–23 (`--self-cpus`). Change both for another machine.

After the task has built it, you can run parts of it:

```sh
LOAD=artifacts/bin/LiveMap.Load/release/LiveMap.Load.dll
RELAY=artifacts/live-map-load/relay/LiveMap.Relay.dll
dotnet $LOAD list
dotnet $LOAD run --relay-dll $RELAY --only state-rate,pause-resume --reps 1 --scale 0.5
dotnet $LOAD run --relay-dll $RELAY --scenarios my-scenarios.json
dotnet $LOAD offline --entities 100,1000 --seconds 60 --reps 3
dotnet $LOAD report --in artifacts/live-map-load/results
```

Scenario files follow `Source/LiveMap.Load/Scenario.cs`; the defaults are in `Source/LiveMap.Load/scenarios/default.json`. `mise run test-relay` includes a
version that takes seconds. [The results page](live-map-load.md) says what the test can and cannot measure.
