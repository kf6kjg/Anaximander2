# 0008. Use mise, SDK projects and .NET 11

- Status: Accepted; partly superseded by 0062
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Complete SDK checkpoint (2026-11-13); Debug/Release, 73 tests and fresh Linux publish/startup verified
- Supersedes: None; implements the selected modernization direction
- Superseded by: None
- Partly superseded by: [0062](0062-halcyon-library-packages.md), only "must match the staged library graph in 0009" (Context) and the snapshot-hash and bridge-diagnostic statements of its implementation note: package versions are now pinned by `Directory.Packages.props` and the lock files, and there is no snapshot selection

## Context

The six projects use old MSBuild files, packages.config and a shared `bin/`
directory. That directory also holds local configuration and generated maps, so
it cannot establish a reproducible build baseline. Modern asset libraries in
Halcyon already expose net11.0 outputs. Keeping an independent runtime/toolchain
strategy would add integration work to a small application.

## Decision

Target net11.0 with SDK-style projects, a modern solution and centrally managed
public PackageReference versions. Convert the six projects one-to-one initially;
consolidation is a separate choice. Use mise to pin the SDK and suppress SDK
telemetry, with shared build properties and outputs under `artifacts/`.

Halcyon's inspected SDK pin, 11.0.100, is the starting candidate, not a claim about
the latest available release. Verify official metadata and actual SDK execution
before introducing the pin. Package versions likewise need execution-time
verification and must match the staged library graph in
[0009](0009-verified-halcyon-library-snapshots.md). No new version is installed
or pinned by this record.

Preserve meaningful assembly identities/content and migrate versioning to build
metadata. Adapt LibreMetaverse immutable values without changing geometry.
Do not hide incomplete ports with excluded production files, stubs or disabled
tests, or import Halcyon's blanket warning suppressions. Legacy bin/config/maps
remain untouched; use isolated workspaces for characterization.

## Consequences

This retires Framework/Mono as the final runtime and brings Linux onto the modern
library stack. Source/runtime API changes require more than project conversion;
a foundation checkpoint can be incomplete without implying a working application.
Keeping the old runtime avoids immediate porting costs but cannot consume the
selected libraries as intended. Exact SDK availability, restored dependency
versions, full Debug/Release builds and published startup remain unverified.

## Evidence

- Historical `Source/Anaximander.sln`, application csproj and
  `Source/Anaximander/packages.config`, at `cb1b245`. The current
  [solution](../../Anaximander.slnx) and
  [application project](../../Source/Anaximander/Anaximander.csproj) implement the SDK foundation.
- Halcyon [mise pin](../../../halcyon/mise.toml),
  [build properties](../../../halcyon/Directory.Build.props),
  [SDK decision](../../../halcyon/docs/adr/0008-target-dotnet-11-sdk-projects.md) and
  [immutable structs](../../../halcyon/docs/adr/0011-libremetaverse-3-immutable-structs.md),
  inspected 2026-11-13 at HEAD `3d7cc5e7` plus working changes. These are local
  reference choices, not an independently verified upstream release inventory.

### Implementation evidence recorded 2026-11-13

Root `mise.toml` now pins SDK 11.0.100 with telemetry opt-out and no-logo,
matching Halcyon's inspected pin and Microsoft's official release metadata.
`mise exec -- dotnet --info` ran successfully on Linux x64. No speculative
solution build/test tasks were added. The six legacy projects remain unchanged;
an isolated build failed MSB3644 (missing Framework v4.7 reference assemblies).
[Baseline](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/baseline.md) distinguishes executed tooling/fixture
checks from source-derived behavior; [fixtures](../../tests/fixtures/baseline/README.md)
provide synthetic reference inputs without new application interfaces or package
pins. SDK projects/central package management and production test execution
remain unimplemented. This implements part of the accepted direction without
changing or superseding its reasoning.

### SDK foundation evidence recorded 2026-11-13 (brief 03)

All six projects are now SDK-style net11.0 projects in root Anaximander.slnx,
with shared artifact output and central PackageReference versions. Meaningful
assembly metadata/content is preserved; SDK build properties replace source
version patching. No production files/tests were removed to conceal port failures.
[SDK checkpoint](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/sdk-projects.md) records commands, package
choices, exact remaining errors and their owners. LibreMetaverse 3.3.0 namespace
and immutable component writes are adapted without changing geometry order.
Four tests execute production Prim offset/linked transforms on .NET 11; all pass.
OBB pixels remain unverified until 04.

DataReader, RestApi, both Rollbar projects and the test assembly compile in Debug
and Release. Full solution builds fail with 18 GDI+ signature errors owned by 04;
a separate compile-only diagnostic exposes two further texture API errors. The
five existing HTTP tests remain enabled and fail in Nancy startup, owned by 06.
Nancy/Nini compatibility and Rollbar WebRequest obsolescence warnings are visible.
MySqlConnector (05), TOML/lifecycle (07) and real integration (08) remain pending.
Both build configurations include the test project; no solution build or
application startup/publish success is claimed. The final checkpoint follows
04–06. These implementation facts do not supersede the accepted decision.


### Final SDK checkpoint recorded 2026-11-13 (after briefs 04–06)

All six projects build through mise in Debug and Release. The full Release suite
passes **73 tests**, none skipped, including real disposable MySQL and Kestrel,
native rendering and the actual published process. A fresh framework-dependent
Linux x64 application publish ran from a disposable directory with explicit
INI/log paths. Batch writes, DB-backed terrain notification and changed tile
bytes before 204, exclusive server output lease, SIGTERM/SIGINT and restart pass.
The independent published native rendering smoke also passes from /tmp.

Trove.Nini is replaced by the API-compatible portable nini-core 0.9.2.16 package
to remove the final Framework-only restored target; INI remains the transition
interface pending 07. Nancy/RestSharp and MySql.Data are removed by 06 and 05.
Published deps/assets have no Framework-only or legacy-bin dependencies; the
three staged assembly hashes match the explicit snapshot, notices/provenance
are present, and Linux x64 libSkiaSharp loads. Missing snapshot selection still
fails with the actionable bridge diagnostic.

The two visible SYSLIB0014 warnings belong to retained Rollbar transport APIs;
no warnings are suppressed. Both reporting projects compile; the separate
reporter and its legacy invocation are explicitly not a verified Linux crash
path. TOML/CLI policy, complete refresh transitions and telemetry evaluation
remain 07; real WHIP/full-grid integration is 08 and release packaging is 09.
[SDK verification notes](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/sdk-projects.md) record commands,
published runtime requirements and limits. This completes the project/package
checkpoint without claiming the remaining runtime modernization is complete.
