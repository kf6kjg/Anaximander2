# 0008. Use mise, SDK projects and .NET 11

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Partial (2026-11-13); mise SDK verified, legacy projects still target .NET Framework
- Supersedes: None; implementation has not replaced the legacy build
- Superseded by: None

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

- [Solution](../../Source/Anaximander.sln),
  [application project](../../Source/Anaximander/Anaximander.csproj) and
  [packages](../../Source/Anaximander/packages.config), at `cb1b245`.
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
[Baseline](../modernization/baseline.md) distinguishes executed tooling/fixture
checks from source-derived behavior; [fixtures](../../tests/fixtures/baseline/README.md)
provide synthetic reference inputs without new application interfaces or package
pins. SDK projects/central package management and production test execution
remain unimplemented. This implements part of the accepted direction without
changing or superseding its reasoning.
