# 0021. Prove published maps with isolated MySQL and real WHIP services

- Status: Accepted
- Date: 2026-11-14
- Recorded: 2026-11-14
- Kind: Modernization
- Implementation: Brief 08; service and published-process fixtures, execution evidence in integration notes
- Supersedes: None; supplies integration evidence for 0009–0013 and 0017–0019
- Superseded by: None

## Context

Reader, pixel and HTTP tests prove useful components, but local asset storage
cannot prove WHIP framing, reconnection, deadlines or the runtime dependency
closure of a published cartographer. Operator folders and the separate Halcyon
working tree must remain untouched. Container-free checks need a usable default.

## Decision

Keep NUnit's Integration category for disposable Testcontainers service tests.
Use the existing versioned core/region schemas and digest-pinned MySQL image.
Build the standalone C++ WHIP server from the same upstream revision as Halcyon's
Chattel integration recipe, with a checked source archive SHA-256 and pinned
Ubuntu base. Replace the retired Conan include with distribution Boost/SQLite;
record compiler/dependency versions, image identity and executable hash at runtime.
No simulator dependency, mock WHIP protocol or sibling source mount is introduced.

`mise run test` selects container-free tests. `test:integration` checks Docker,
publishes a new Linux x64 application into an owned temporary workspace, and
runs Integration tests. `test:all` runs both; CI invokes integration explicitly.
Docker absence is an actionable command failure. Fixtures do not enable container
reuse. Only the content-addressed build image/layer cache persists between runs;
container filesystems, ports, source schemas and process outputs are disposable.

Published process tests use a digest-pinned ASP.NET 11 runtime container on Linux
host networking. Mount only the publish directory read-only and one owned test
workspace, run as the caller's numeric UID/GID, with a read-only root filesystem
and temporary /tmp. This makes source/legacy-bin independence observable. Bound
startup, HTTP, exit and fixture setup; capture logs and kill only owned resources
when a check fails. Real container stop/start and pause/unpause inject service
outage/delayed replies without replacing WHIP. SIGTERM cancels accepted work.

## Consequences

Full integration requires Linux x64, Docker host networking and access to pinned
images/source plus public NuGet or caches. The legacy WHIP recipe downloads distro
build dependencies; the selected source/base and observed build versions are
recorded, but byte-reproducible compiler builds are not promised. Shared Docker
image cache is safe; shared data containers are not part of the default workflow.
Atomic readability is a per-file promise; concurrent requests converge through
the existing serialized owner, without promising multi-file transactions.

## Evidence

- [WHIP build recipe](../../tests/fixtures/whip/Dockerfile), adapted from Halcyon's
  tests/Chattel.IntegrationTests/Whip at read time; source revision and archive
  hash are owned here, independent of later sibling edits.
- [Real-process pixel/failure/concurrency tests](../../Source/UnitTests/Database/WhipProcessTests.cs),
  [notification matrix](../../Source/UnitTests/Database/NotificationProcessTests.cs),
  [WHIP lifecycle](../../Source/UnitTests/Database/WhipService.cs),
  [publish runner](../../eng/test-integration.py).
- [Commands, exact pins and verification results](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/integration-tests.md).
