# .NET 11 projects and final checkpoint (brief 03)

The active five-project solution is SDK-style net11.0 in root Anaximander.slnx,
with central public package versions and isolated artifact output. Briefs 04–06
complete rendering, database and HTTP; brief 07 adds the typed Configuration
project and retires both Rollbar projects. Use the root solution and
[configuration/lifecycle notes](configuration-and-lifecycle.md).

## Commands and prerequisites

Install mise and run mise install. Restore needs public NuGet access or a
populated cache. Import a verified library snapshot with the
[bridge instructions](halcyon-libraries.md), then explicitly select its absolute
path and independently trusted ID. Ordinary builds never build or modify Halcyon.

```sh
export HalcyonLibraryRoot=/absolute/path/to/imported-snapshot
export HalcyonSnapshotId=EXPECTED_MANIFEST_ID
mise run build
mise run build-release
mise run test -- -c Release
mise run test:integration
```

Outputs default to ignored artifacts/, separated by project/configuration.
For disposable verification append -p:ArtifactsPath=/tmp/your-workspace to a task.
Never clean or build into legacy bin/: it contains operator data. SDK globs
exclude bin/obj/packages/artifacts and nested project sources. All five projects,
including tests and typed configuration, participate in Debug and Release.
No source or test was excluded to conceal a port failure.

The default test task runs container-free unit/native-rendering and real ephemeral
Kestrel checks. `mise run test:integration` requires Docker and freshly publishes
an isolated Linux process against real MySQL/WHIP; `mise run test:all` runs both.
Docker absence fails integration with an actionable diagnostic. Tests never
install Docker or operate on existing containers. See
[integration instructions and pins](integration-tests.md). Focused tasks include
test-foundation, test-rendering, test-database, test-http and test-configuration;
test-database is an alias for the complete integration runner, including a fresh
publish and caller UID/GID for isolation. The legacy IntegrationTests
assembly name is retained; NUnit categories separate unit and integration checks.

## Dependencies and metadata

Directory.Packages.props owns public package versions. Three staged
Chattel/AssetTools/WHIP DLLs use the verified bridge and its exact managed/native
package closure, including CoreJ2K, SkiaSharp, protobuf and System.IO.Hashing.
There are no simulator references or sibling ProjectReferences.

| Consumer | Dependencies / final state |
| --- | --- |
| Anaximander | LibreMetaverse 3.3.0, log4net 3.6.0, retained ConfigurationManager 11.0.0 pin for log4net, verified copied-library bridge |
| DataReader | MySqlConnector 2.6.2, LibreMetaverse.Types 3.3.0, log4net and typed Configuration |
| RestApi | Microsoft.AspNetCore.App framework reference, log4net; Nancy removed |
| Configuration | Tomlyn 2.11.1; application-owned typed options and isolated INI transition reader |
| IntegrationTests | NUnit 5.0.0, adapter 6.3.1, Test SDK 18.12.0, Testcontainers.MySql 4.16.0; HttpClient replaces RestSharp |

Brief 03 replaced the last Framework-only configuration dependency with portable
nini-core 0.9.2.16 to prove the initial runtime checkpoint. Brief 07 then removed
Nini entirely: consumers use typed options, TOML is parsed with Tomlyn 2.11.1 and
an isolated INI reader supplies one transition release. The explicit conversion
command, aliases, defaults/file/environment/CLI precedence, path semantics and
validation are documented in [configuration notes](configuration-and-lifecycle.md).
Official package metadata/provenance is linked in ADR 0019. Legacy telemetry,
its token-bearing configuration, custom crash process and unused direct package
pins are removed by ADR 0020; console/file logging remains explicit and tested.

All six packages.config files, old HintPaths and framework compatibility
references are removed. Old Chattel, AssetTools, InWorldz.Whip.Client,
openstack.net, CSJ2K, Nancy, MySql.Data, Trove.Nini, RestSharp, Flurl,
Marvin.JsonPatch, XmlRpcCs and zlib packages are absent. Public dependencies used
by staged DLLs remain centrally pinned and validated against their manifest.

Generated SDK metadata preserves assembly identities/titles, company/copyright
and informational versions without source patching. Default Version is 1.0.0,
AssemblyVersion 1.0.0.0; build automation may pass Version and InformationalVersion.
Nullable/implicit-usings changes remain narrow. No blanket warning suppression
was introduced. The INI/TOML samples and explicit log4net.config are copied to build/publish
output; local configuration is never overwritten.

## Brief 03 final verification (historical checkpoint)

The final checkpoint uses SDK 11.0.100 on Linux x64 and explicit snapshot
14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9.
Debug and Release mise builds pass. All **73 Release tests pass**, none skipped,
with the fresh published application selected for the process smoke. The only normal-build warnings are two
SYSLIB0014 reports in RollbarClient.cs (ServicePointManager and WebRequest);
there are no NU1701 Framework compatibility warnings.

For a fresh, framework-dependent Linux publish:

```sh
mise exec -- dotnet publish Source/Anaximander/Anaximander.csproj \
  -c Release -r linux-x64 --self-contained false \
  -p:ArtifactsPath=/tmp/anax-publish-build -o /tmp/anax-published
ANAX_PROCESS_APP_DLL=/tmp/anax-published/Anaximander.dll \
  mise exec -- dotnet test Anaximander.slnx -c Release -p:ArtifactsPath=/tmp/anax-test-build \
  --filter FullyQualifiedName~ExecutableRunsBatchAndServerWithDisposableConfiguration
```

The executable smoke in Database/ProcessSmokeTests.cs starts the real application
from a disposable working directory against the owned MySQL fixtures, using
explicit --inifile and --logconfig paths and console-only logging. It checks
batch exit/output, actual native PNG and raw cache writes, server health/rules,
raw-key rejection, a terrain DB change followed by a completed HTTP notification
and changed tile bytes, competing-process exit 2, SIGTERM/SIGINT shutdown and
restart. The selected published DLL is used instead of the build output when
ANAX_PROCESS_APP_DLL is set. No production DB, WHIP or telemetry is contacted.

The published runtimeconfig requires Microsoft.NETCore.App and
Microsoft.AspNetCore.App 11.0.0. deps/assets contain modern or .NET Standard
targets, with no Framework-only library from old bin/. All three copied DLL
hashes equal the selected immutable snapshot; provenance and notices are copied.
libSkiaSharp.so is a Linux x64 ELF asset. The separately published Rendering.Smoke
also runs from /tmp and proves real Chattel task reads, 64 JP2 pixels, rotated
linked prim pixels and all 256 raw quadrant pixels without a VSTest host.
See [rendering details](linux-rendering.md).

Omitting the explicit snapshot still fails with the actionable
“Set HalcyonLibraryRoot and HalcyonSnapshotId” bridge diagnostic.
Local commands/logs and publish inventory are summarized in the out-of-tree
STATUS.md and ignored artifacts/brief03-final/publish-review.json. Published
verification output is disposable, not a release bundle.

## Brief 07 runtime checkpoint and remaining integration work

Brief 07 implements typed TOML/conversion, precedence and validation; changes
production constructors and tests to typed options; implements old/new ancestor
refresh, safe cleanup and retry after failed moves; disposes WHIP connectors;
and removes legacy telemetry. Debug/Release build with zero warnings. The full
Release suite (93 tests) and fresh Linux publish are exercised against disposable MySQL and
output state; see the out-of-tree brief 07 STATUS entry for exact executed counts,
commands and artifact paths. [Configuration/lifecycle documentation](configuration-and-lifecycle.md)
records shutdown deadlines and the synchronous native/transport ownership limit.

| Concern | Owner / limit |
| --- | --- |
| Real WHIP/MySQL transport, failure and full-process integration | 08 complete; [isolated process evidence and pins](integration-tests.md) |
| Hosted CI, source release archives, full dependency notices and service installation layout | 09 / ADR 0014 |
| Removal of INI reader and transition CLI aliases | After the transition release with operator migration evidence; no invented date |

The original SDK foundation had 18 rendering signature errors, two texture API
errors and five Nancy startup failures. They were recorded rather than hidden;
04 and 06 resolved them. Brief 03 retained and compiled the two custom telemetry
projects provisionally; brief 07 deliberately retired them together with their
configuration, rather than excluding an unresolved port from the build. The
At that historical checkpoint the AppVeyor file invoked modern tasks with an explicitly provisioned snapshot and
no old-bin cleanup, source/config rewriting, deployment or publication. Hosted
provisioning remains unexecuted.

## Brief 08 service integration

[ADR 0021](../adr/0021-isolated-service-integration.md) adds explicitly selected
Integration tests against a source-pinned standalone WHIP server and disposable
MySQL. The runner freshly publishes Linux x64, verifies copied DLL hashes and
manifest identity, and launches real batch/server processes inside a pinned
ASP.NET runtime with only publish/workspace mounts. Source, Halcyon and legacy
bin are absent. Default unit tests remain container-free; CI explicitly invokes
`test:integration`. See [exact pins, commands and coverage](integration-tests.md)
and the checked-in comparison maps. Brief 09 supplies clean-source Linux archives and the GitHub Actions workflow; hosted snapshot provisioning and execution remain owner close-out prerequisites.

Current delivery uses [GitHub Actions and verified archives](../delivery.md); AppVeyor was retired by owner direction during brief 09.
