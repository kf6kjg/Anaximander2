# 0062. Consume the Halcyon libraries as published NuGet packages, locked by lock files

- Status: Accepted
- Date: 2026-12-14
- Recorded: 2026-12-14
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner decision 2026-12-14; `Directory.Packages.props`, `Source/Anaximander/Anaximander.csproj`, `Source/UnitTests/IntegrationTests.csproj`, `tests/HalcyonLibraries.Smoke` (csproj, `Directory.Build.props` and `Program.cs`), `tests/Rendering.Smoke`, `RestorePackagesWithLockFile` and `RuntimeIdentifiers` in `Directory.Build.props`, the 15 committed `packages.lock.json` files (the solution's 11, `eng/map-demo/backend`, `eng/map-demo/live-host` and the two smoke projects), `third-party/Halcyon` (the licence notices), `.github/workflows/build.yml` (restore, `pull_request` trigger, concurrency), `eng/release.py`, `eng/test-integration.py`, `eng/test-demo-database.py`, `eng/demo.py`, `eng/demo_live.py`, `eng/dev.py` and `mise.toml` (`restore`, `restore:update`, `load:live-map`); checks recorded in Evidence. Workflow syntax parsed only: not run on GitHub Actions, not run against a live WHIP server or a grid
- Supersedes: [0009](0009-verified-halcyon-library-snapshots.md), all of it: the importer, the manifest and snapshot identity, the private-copy file references, the snapshot archive and the CI snapshot input. Its record of why the libraries stay outside the simulator, and its runtime checks, stand as history and are carried on here. Also replaces only these statements of other records, which carry the reciprocal link: [0014](0014-reproducible-source-builds-and-distribution.md)'s verified library snapshot, snapshot archive/manifest input through the importer, snapshot identities in provenance and the dispatch workflow's snapshot requirement and dispatch-only trigger; [0008](0008-modern-dotnet-toolchain-and-projects.md)'s "must match the staged library graph in 0009" and the snapshot-hash and bridge-diagnostic statements of its implementation note
- Superseded by: None

## Context

[0009](0009-verified-halcyon-library-snapshots.md) bridged the three Halcyon library projects (Chattel, Chattel-AssetTools and Halcyon.Whip.Client)
with a verified build snapshot, because no matching packages existed. It closed with: "Replace the bridge with published packages in a later
separately tested decision, including the new identities and equivalent dependency/runtime checks."

All three are now on nuget.org. Their nuspecs name Halcyon commit `0689eb6146702f3dfbe4c128abe2ca29f1242ecf` in `<repository commit>`, and each targets
net10.0 and net11.0. The snapshot the application used (`captured-02`, ID `14ace1aa...67a9`) was built from Halcyon `5b7312946b3f6de7e7295c02ef6f20101773a032`.
The WHIP client in that snapshot carries the same version number (2.1.0) as the package but predates Halcyon's reconnect fix (`453f8337d`): after
the server closes the connection it spins a thread and never reconnects (seen in a development-grid run).
More than that moved between the snapshot and `0689eb6`. Chattel's `CHANGELOG.md` for 3.0.0 lists, besides the namespace move below: the WHIP adapter
reports a missing asset only when the server says so (a lost connection, an unsendable request, a server error or a refused password now fail the read
instead of passing for a miss, and it requires Halcyon.Whip.Client 2.1.0); parallel replica reads return the first success; callback reads complete
before returning; write-cache restart replay was fixed; `ChattelMetrics` (a meter named `Chattel`, recorded on every read and write) and
`ChattelConfiguration.SetUploadExclusions` (opt-in) were added, the first inert unless something listens and the second unused here; nullable
annotations were added and obsolete APIs retired. The stored and wire bytes are unchanged (pinned by the library's legacy-format fixtures). The
read-failure change reaches this application only with a WHIP upstream, which no check here ran against beyond the reconnect reproduction; the
byte-identity check below used local storage.

## Decision

Consume the libraries as packages, pinned centrally and by lock files.

| Package | Version | Declared dependencies |
| --- | --- | --- |
| `Halcyon.Whip.Client` | 2.1.0 | none |
| `Chattel` | 3.0.0 | Halcyon.Whip.Client 2.1.0, protobuf-net 3.4.40 |
| `Chattel-AssetTools` | 3.0.0 | Chattel 3.0.0, CoreJ2K and CoreJ2K.Skia 2.4.1.108, SkiaSharp and SkiaSharp.NativeAssets.Linux.NoDependencies 3.119.4, protobuf-net 3.4.40 |

- The versions are `PackageVersion` items in `Directory.Packages.props`; `PackageReference` items for Chattel and Chattel-AssetTools sit in the projects that
  use their types (`Anaximander`, and `IntegrationTests` which builds assets directly). `Halcyon.Whip.Client` is referenced by no project: no source here
  uses a type of it, it arrives through Chattel at the pinned 2.1.0 (`CentralTransitive` in the lock files), and the build and tests pass without a direct reference. The private-copy `Reference` items and `eng/HalcyonLibraries.props/.targets` are gone.
  The versions of CoreJ2K, SkiaSharp, its Linux native asset and protobuf-net are unchanged and match the packages' own dependencies.
- **Provenance is the lock files.** Every project has a committed `packages.lock.json` (`RestorePackagesWithLockFile`), which records each resolved
  package, its version and its content hash. `mise run restore` and `mise run restore:update` cover all 15 projects that have one (the four outside the
  solution are the two demo helpers and the two smoke consumers). CI (`RestoreLockedMode` for the whole job and a `mise run restore` step), `eng/test-integration.py`,
  `eng/release.py` (publish, `--verify` tests, relay publish), `eng/test-demo-database.py`, the demo launchers, `eng/dev.py` and `mise run load:live-map`
  restore with `RestoreLockedMode`, so a stale lock file or a package whose bytes differ from the recorded hash fails the restore. A plain `mise run build`
  and the other local test tasks stay unlocked; a lock-file diff that is not a deliberate `restore:update` is a bug. The release archive's `release-provenance.json` records the SHA-256 of every lock file.
  This replaces the snapshot ID and manifest hashes. The package source rules are unchanged: nuget.org, no `nuget.config`.
- `RuntimeIdentifiers` is `linux-x64` in `Directory.Build.props` so that one lock file covers both plain builds and the `-r linux-x64` publish
  (without it a locked publish fails with NU1004, the runtime identifiers having changed). Side effects: every restore of every project also downloads the
  linux-x64 runtime packs (`Microsoft.NETCore.App.Runtime.linux-x64`, `Microsoft.AspNetCore.App.Runtime.linux-x64`, 11.0.0), which are not in the lock files
  and so lie outside "provenance is the lock files", and an offline package cache needs them; and publishing for any other runtime identifier fails locked
  (NU1004) until it is added to `RuntimeIdentifiers` and the lock files are refreshed (unlocked, it rewrites them). Plain builds stay portable: no
  `RuntimeIdentifier` is set, and the Skia Windows and macOS natives still arrive through SkiaSharp.
- The bridge is removed: `eng/import-halcyon-libs`, its test `eng/test-halcyon-import.py`, the manifest/hash validation, the `HalcyonLibraryRoot` and
  `HalcyonSnapshotId` requirements in the build, `eng/dev.py`, `eng/test-integration.py`, `eng/release.py`, `mise.toml`, the CI workflow and its snapshot
  archive/URL/checksum/ID inputs, and the notices/provenance copying into outputs.
- **CI runs on pull requests** (owner decision 2026-12-14), which the snapshot input had blocked: `.github/workflows/build.yml` gains a `pull_request` trigger
  beside `workflow_dispatch`. A pull request from a fork runs with the read-only `contents: read` token and no secrets (the `linux` job uses none; the only job with
  `packages: write` and `secrets.GITHUB_TOKEN`, the GHCR publish, is gated to `workflow_dispatch`), and `pull_request_target` is not used. A concurrency group
  keyed on the pull request number cancels a superseded run; dispatched runs are keyed on the run and never cancelled. The Docker-based integration steps use
  the hosted runner's Docker engine, so no job is gated for them; the job timeout rises from 30 to 90 minutes because the suites alone took about 20 minutes
  here. The release version on a pull request is `1.0.0-ci`. The syntax was parsed locally (no `actionlint` here); the workflow has not run on GitHub.
- Package API drift is absorbed in the application: `StratusAsset` moved from namespace `InWorldz.Data.Assets.Stratus` to `Chattel.Stratus`;
  the `using` directives changed and nothing else in the source did.
- Unchanged from 0009: there is no simulator assembly, no Halcyon project reference, no library source copied here, no dependency on
  Halcyon.Framework or Halcyon.Region, and no build touches a Halcyon checkout.
- Dropped direct references that only matched the old closure: `System.IO.Hashing` 11.0.0 and `protobuf-net.Core` (the packages bring protobuf-net and
  its core; `System.IO.Hashing` now resolves to 8.0.0 through LibreMetaverse's ZLogger, which this application does not call), and the Win32/macOS
  Skia native packages (SkiaSharp itself depends on them).

Runtime checks equivalent to 0009's, run for this record: JPEG 2000 decoding and Linux native loading through the smoke consumer and the application's
tests; the published linux-x64 output carries `libSkiaSharp.so`; byte-identical map output against the snapshot build; and the WHIP reconnect.

Licences. Chattel and Chattel-AssetTools are MIT (nuspec), Halcyon.Whip.Client is Apache-2.0, and Chattel.dll also compiles in BSD-3-Clause code
(`StratusAsset.cs`, copyright 2015 InWorldz Halcyon Developers; binary redistribution must reproduce its notice) and the MIT-licensed LibLog (copyright 2011-2017
Damian Hickey). The packages hold only a nuspec, a README and the DLLs, no licence file or notice, so the generic MIT and Apache texts that
`eng/release.py` takes from the SPDX list name no copyright holder and would leave the BSD-3 obligation unmet. The exact notices (Chattel's licence, the Apache
licence of the WHIP client, the StratusAsset and LibLog headers and the MIT headers of the other source files, as the snapshot's `source-headers.txt` carried)
are therefore tracked in `third-party/Halcyon/`, read-only with `git show 0689eb6146702f3dfbe4c128abe2ca29f1242ecf:<path>` from `src/Chattel/LICENSE`,
`src/Halcyon.Whip.Client/LICENSE`, `src/Chattel/CloudFilesProvider/StratusAsset.cs`, `src/Chattel/LibLog.cs` and the other `.cs` files of the three
projects (its `NOTICE.md` lists them). They ship in every publish (`third-party-notices/Halcyon/`, as PrimMesher's do) and in the release archive
(`dependency-notices/Halcyon/`, which `eng/release.py` fills and checks). The notices come from the source at that commit, not from the packages, which were not
compared with it; a new package version needs them re-read.

What is lost. Building against unreleased Halcyon library changes now needs a published package; the snapshot could be built from any Halcyon
working tree. 

## Consequences

Builds and CI need only the SDK and nuget.org (or a populated package cache). The three libraries are as reproducible as any other package: a version
change is a reviewed `Directory.Packages.props` and lock-file diff. The WHIP reconnect fix arrives with the package. The trust base moves from an
independently held snapshot ID to nuget.org's package hashes as first recorded in the lock files; a first lock-file commit trusts the packages as downloaded
then (they are repository-signed by nuget.org, with no author signature and no `trustedSigners` configured, so signatures are not enforced on restore, and
a repository signature shows that nuget.org received the package, not who built it; the nuspec names the source commit; the packages were not rebuilt or
compared with Halcyon source here).
Source builds on a Halcyon change wait for a publication.

## Evidence

Checks run on 2026-12-14 on Linux x64, SDK 11.0.100, from a clean worktree of the commit before with these changes, neither `HalcyonLibraryRoot` nor
`HalcyonSnapshotId` set, and a fresh NuGet package folder for the restore:

- A restore in locked mode of all 15 lock-file projects (`mise run restore`) with a fresh package folder, then `mise run build` and `mise run build-release`: 0 warnings, 0 errors.
- `mise run test`: 401 (LiveMap.Tests), 156 (LiveMap.Relay.Tests) and 1,497 (IntegrationTests, container-free) passed, none failed.
- `mise run test:integration` (Docker): 59 passed. The fresh linux-x64 publish carries `libSkiaSharp.so` beside the DLLs, and its `Chattel.dll`,
  `Chattel-AssetTools.dll` and `Halcyon.Whip.Client.dll` hash equal to the files in the restored packages.
- `mise run test:demo`: 25 Python and 53 Node tests passed.
- `python3 eng/release.py --version 0.0.0-check --verify` from a committed scratch copy: passed (archive built, extracted-archive integration 59 passed, extracted relay
  process tests 7 passed). The archive holds `dependency-notices/Halcyon/` and the publish's `third-party-notices/Halcyon/`, both byte-equal to the tracked
  `third-party/Halcyon` files (BSD-3-Clause StratusAsset header, Chattel and WHIP licences, LibLog header, source headers), the Halcyon nuspecs and the SPDX MIT and
  Apache-2.0 texts, and `release-provenance.json` records the 15 lock-file hashes. The relay process tests are flaky when they run straight after the
  integration suite: of six verify attempts of this change (across two rounds) four failed there, each time in a different timing-bound test that touches no Halcyon code, and the
  same tests also fail intermittently standalone at the commit before, with `captured-02`, where the verify run passed once. Only the passing attempts count here.
- JPEG 2000 and native loading: the existing CoreJ2K/texture tests pass in the runs above, and `tests/HalcyonLibraries.Smoke`, published for linux-x64 against
  the packages, persisted and read an asset through Chattel and decoded all 64 lossless JPEG 2000 pixels through AssetTools/CoreJ2K/Skia.
- Byte identity against a build of the commit before, with `captured-02`: one disposable MySQL fixture, the same settings and a local Chattel asset store holding a
  JPEG 2000 texture, five textured prims, and one texture left missing. The environment-off run wrote 17 files and the environment-on run 40
  (including the 3D tileset and structure meshes); every file was byte-identical between the two builds. With an empty asset store (the missing-asset
  path) 14 and 37 files were identical too.
- WHIP reconnect, a local fake server that completes the handshake and then closes: the `captured-02` client used 3.03 s CPU in 3 s after the close, 5.00 s
  CPU in the next 5 s, made no reconnect and kept one thread at 100%; `Halcyon.Whip.Client` 2.1.0 from NuGet used 0.01 s CPU in 3 s, 0.00 s in the next 5 s,
  reconnected 1 time in that window (3 after one read) and reported "Not connected to the server: Disconnect during authentication".

- Packages: [nuget Chattel 3.0.0](https://www.nuget.org/packages/Chattel/3.0.0),
  [Chattel-AssetTools 3.0.0](https://www.nuget.org/packages/Chattel-AssetTools/3.0.0),
  [Halcyon.Whip.Client 2.1.0](https://www.nuget.org/packages/Halcyon.Whip.Client/2.1.0); [library notes](../halcyon-libraries.md).
- Not verified: a run on GitHub Actions (the workflow was only parsed as YAML, including the pull-request trigger and its permissions); a live WHIP server or a grid (the reconnect was reproduced against a local fake server only); macOS and Windows
  native loading; the contents of the packages against Halcyon source.
