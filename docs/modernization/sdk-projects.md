# .NET 11 projects and final checkpoint (brief 03)

The six original projects are SDK-style net11.0 projects in root
Anaximander.slnx, with central public package versions and isolated artifact
output. Briefs 04–06 complete the rendering, database and HTTP leaf ports. The
old Source/Anaximander.sln is historical; use the root solution.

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
```

Outputs default to ignored artifacts/, separated by project/configuration.
For disposable verification append -p:ArtifactsPath=/tmp/your-workspace to a task.
Never clean or build into legacy bin/: it contains operator data. SDK globs
exclude bin/obj/packages/artifacts and nested project sources. All six projects,
including tests and both Rollbar projects, participate in Debug and Release.
No source or test was excluded to conceal a port failure.

The complete test task includes real ephemeral Kestrel and disposable MySQL
Testcontainers checks. Docker must already be available; tests never install it
or operate on existing containers. Linux process checks use the kill utility
only against children they start. Focused tasks are test-foundation (geometry),
test-rendering, test-database and test-http. The legacy IntegrationTests assembly
name is retained; it contains both unit and integration checks.

## Dependencies and metadata

Directory.Packages.props owns public package versions. Three staged
Chattel/AssetTools/WHIP DLLs use the verified bridge and its exact managed/native
package closure, including CoreJ2K, SkiaSharp, protobuf and System.IO.Hashing.
There are no simulator references or sibling ProjectReferences.

| Consumer | Dependencies / final state |
| --- | --- |
| Anaximander | LibreMetaverse 3.3.0, log4net 3.6.0, nini-core 0.9.2.16, verified copied-library bridge |
| DataReader | MySqlConnector 2.6.2, LibreMetaverse.Types 3.3.0, log4net and nini-core |
| RestApi | Microsoft.AspNetCore.App framework reference, log4net; Nancy removed |
| log4net.RollbarNET | log4net, Newtonsoft.Json 13.0.4, ConfigurationManager 11.0.0; behavior retained provisionally |
| RollbarCrashReporter | log4net and appender ProjectReference; separate executable retained |
| IntegrationTests | NUnit 5.0.0, adapter 6.3.1, Test SDK 18.12.0, Testcontainers.MySql 4.16.0; HttpClient replaces RestSharp |

Trove.Nini was the last Framework-only compatibility package. The final
checkpoint replaces it with the API-compatible nini-core 0.9.2.16 portable
package (also Halcyon's inspected pin), selecting lib/net7.0/nini-core.dll.
[Official metadata](https://api.nuget.org/v3-flatcontainer/nini-core/0.9.2.16/nini-core.nuspec)
declares net6.0/net7.0/netstandard2.1 targets. Real CLI/INI startup is exercised
by the process smoke. This preserves the temporary INI configuration interface;
typed TOML, conversion and precedence remain brief 07.

All six packages.config files, old HintPaths and framework compatibility
references are removed. Old Chattel, AssetTools, InWorldz.Whip.Client,
openstack.net, CSJ2K, Nancy, MySql.Data, Trove.Nini, RestSharp, Flurl,
Marvin.JsonPatch, XmlRpcCs and zlib packages are absent. Public dependencies used
by staged DLLs remain centrally pinned and validated against their manifest.

Generated SDK metadata preserves assembly identities/titles, company/copyright
and informational versions without source patching. Default Version is 1.0.0,
AssemblyVersion 1.0.0.0; build automation may pass Version and InformationalVersion.
Nullable/implicit-usings changes remain narrow. No blanket warning suppression
was introduced. Sample configuration and app.config content retain useful output
behavior; local configuration is never overwritten.

## Final verification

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
  mise run test -- -c Release -p:ArtifactsPath=/tmp/anax-test-build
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

## Remaining runtime and integration work

| Concern | Owner / limit |
| --- | --- |
| Typed TOML, non-overwriting INI conversion, environment/CLI precedence, path/validation policy | 07 / ADR 0013 |
| Moved regions' old/new ancestors, estate removal, stopped/offline notification orchestration and batch/server coordination | 07–08; one ordinary DB-backed terrain notification is not the complete transition matrix |
| Actual WHIP server, persisted asset transport/failure interactions and full-grid notification integration | 08; synthetic/local Chattel and MySQL checks do not replace it |
| Optional telemetry transport, portable reporter invocation, delivery bounds and redaction | 07 / proposed ADR 0016 |
| Hosted CI execution, source release packaging, all dependency notices and installation layout | 09 / ADR 0014 |

Both Rollbar projects still compile in both configurations, with generated build
metadata. SHA1 fingerprint formatting is preserved via SHA1.Create; the reporter
uses ReadExactly for stdin. Foundation reporter publication exercised UTF-8 and
explicit truncated-input failure with console-only logging. The application
publish retains log4net.RollbarNET.dll; the separate reporter executable is not
included automatically, and its legacy .exe invocation is not a verified Linux
crash path. No retirement or successful production reporting is claimed.

The initial 03 foundation had 18 rendering signature errors, two texture API
errors and five Nancy startup failures. They were recorded rather than hidden;
04 and 06 resolved them. The AppVeyor file now invokes modern build/test tasks
with an explicitly provisioned snapshot and no source/config rewriting, old-bin
cleanup, deployment or publication. Hosted provisioning remains unexecuted.
