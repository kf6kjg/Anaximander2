# 0014. Build and distribute from explicit, reproducible inputs

- Status: Accepted; partly superseded by 0062
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: source export, archive verification and GitHub workflow; hosted provisioning remains an owner action
- Supersedes: None; legacy packaging has not yet been replaced
- Superseded by: None
- Partly superseded by: [0062](0062-halcyon-library-packages.md), only the verified library snapshot, the checksummed snapshot archive/manifest input through the importer, the library snapshot identities in provenance and the dispatch workflow's snapshot requirement and its dispatch-only trigger (Decision, Implementation decision): the libraries are NuGet packages pinned by lock files, restored in locked mode, and provenance records the lock-file hashes. The explicit-input and no-publication reasoning stands

## Context

AppVeyor patches source/version/config files and packages the shared `bin/`
directory by renaming it. A local copy of that folder includes inputs and operator
output outside Git. The new copied-library bridge also requires an explicit source
identity or archive input in CI, not a silently available sibling checkout.

## Decision

Use checked-in build/release scripts with the pinned SDK, central package graph
and verified [library snapshot](0009-verified-halcyon-library-snapshots.md).
CI consumes a checksummed snapshot archive/manifest or a pinned captured source
build through the same importer. Keep missing artifact provisioning visible;
do not invent a download URL or fall back to old NuGet packages.

Build and test from source, publish into clean `artifacts/` destinations and
archive only the application, runtime metadata, required managed/native libraries,
licenses, sanitized templates and provenance. Record Anaximander and library
snapshot identities and use build metadata for versions rather than source edits.
Exclude tests, local config/secrets, caches, logs and maps. Verify extraction and
a representative render outside the source tree with disposable dependencies.

Linux x64 is the first distribution target. Other platform claims require actual
runtime evidence. CI host, artifact location and framework-dependent versus
self-contained delivery remain Proposed until the available infrastructure and
publish behavior are evaluated. Real MySQL/WHIP integration is required; fast unit
tests alone do not prove a usable archive. Publication is a separate owner action;
preparing scripts does not authorize pushes, tags or releases.

## Consequences

Clean inputs and provenance make reconstruction and rollback possible, at the
cost of snapshot distribution and real-service verification. Preserving mixed-bin
packaging would be simpler initially but cannot establish what was built or keep
operator data out of releases. No archive, CI run, supported Windows build or
artifact-hosting arrangement is certified by this decision.

## Evidence

- [Legacy AppVeyor workflow](https://github.com/kf6kjg/Anaximander2/blob/cb1b24541fe9557a32b47adc12b7855b0b630e11/.appveyor.yml),
  historical `Source/Anaximander.sln` (now [SDK solution](../../Anaximander.slnx)),
  [legacy project output settings](../../Source/Anaximander/Anaximander.csproj), at `cb1b245`.
- [Toolchain direction](0008-modern-dotnet-toolchain-and-projects.md),
  [image/native dependencies](0010-task-based-assets-and-skia-rendering.md).
- Pending evidence: actual CI/input selection, source/snapshot manifest, clean
  build/test logs, real WHIP/MySQL fixtures, extracted Linux render and license inventory.

### Implementation decision (2026-11-14)

Owner direction selects GitHub Actions and retires AppVeyor, superseding only
this record's previously open host choice. Linux x64 framework-dependent archives
are selected based on the runtime evidence in [0021](0021-isolated-service-integration.md). `eng/release.py` exports committed
source, includes resolved package notices and source/snapshot identities, then
runs the Integration suite against extraction. The dispatch workflow requires an
explicit checksummed owner-hosted snapshot; no hosting URL is presumed. See
[delivery](../delivery.md). The accepted explicit-input/no-publication reasoning
is retained. Hosted execution and owner publication remain unperformed.
