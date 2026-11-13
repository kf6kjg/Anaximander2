# .NET 11 SDK foundation (brief 03)

**Brief 04 update:** all six projects now build in Debug/Release. The historical
18 rendering errors and two texture API errors listed below are resolved.
See [Linux rendering evidence](linux-rendering.md). The final 03 checkpoint still
awaits 05–06 and startup/publish review.


The root `Anaximander.slnx` replaces `Source/Anaximander.sln`. All six original
projects remain, with their assembly names and namespaces. Both Debug and Release
include the NUnit project. This is a **foundation checkpoint, not a working
application**. Complete briefs 04–06, then return for the final checks below.

## Commands and prerequisites

Install mise and run `mise install`. Restore needs public NuGet access or a
populated cache. Import the explicit verified library snapshot using
[the bridge instructions](halcyon-libraries.md), then select its absolute path
and independently trusted ID. Ordinary builds never build the sibling repository.

```sh
export HalcyonLibraryRoot=/absolute/path/to/imported-snapshot
export HalcyonSnapshotId=EXPECTED_MANIFEST_ID
mise run build
mise run build-release
mise run test
```

MSBuild `-p:HalcyonLibraryRoot=... -p:HalcyonSnapshotId=...` arguments are also
accepted after `mise run build --`. No snapshot is implicitly selected. An absent
selection fails with the bridge's actionable diagnostic before app compilation.
The local snapshot captured in brief 02 is documented in the bridge instructions.

Outputs and intermediates default to ignored `artifacts/`, with per-project,
configuration and framework directories. For disposable verification, append
`-- -p:ArtifactsPath=/tmp/your-unique-workspace` to any mise task. Never clean or
build into legacy `bin/`; it contains operator data. SDK source globs are scoped
to each project and exclude all bin/obj/packages/artifacts subtrees. No production
source is excluded to get past the unfinished ports.

`mise run test` restores the solution, builds the test dependency graph and runs
every test; `mise run build` separately checks all production projects. During the leaf
ports, `mise run test-foundation` runs only the four available production Prim
transform/offset tests. Run the whole currently buildable NUnit project with:

```sh
mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj
```

This discovers nine tests: four geometry tests pass, and five original HTTP tests
fail in Nancy startup (removed `AppDomainSetup.PrivateBinPathProbe`). They remain
enabled. The test project references the two libraries it exercises, without an
unused dependency on the unfinished executable. It keeps the original
`IntegrationTests` assembly name; the name does not classify the pure tests.
HTTP tests still use the historical fixed loopback port; brief 06 replaces their
host with ephemeral Kestrel instances.

## Package and metadata decisions

Public dependencies use central versions in root `Directory.Packages.props`.
The copied Chattel/AssetTools/WHIP binaries use `eng/HalcyonLibraries.props` and
its validation targets, including their exact managed/native runtime closure.
No simulator assembly or sibling ProjectReference is introduced.

| Direct consumer | Dependencies retained or introduced | Reason / removal owner |
| --- | --- | --- |
| Anaximander | LibreMetaverse 3.3.0, log4net 3.6.0, Trove.Nini 1.1.0, copied-library bridge | TextureEntry decoding, logs, existing CLI/INI and modern assets |
| DataReader | LibreMetaverse.Types 3.3.0, log4net 3.6.0, Trove.Nini 1.1.0, MySql.Data 6.10.6 | Vector math, logs, existing DB configuration and driver; MySqlConnector port in 05, TOML in 07 |
| RestApi | log4net 3.6.0, Nancy 1.4.4, Nancy.Hosting.Self 1.4.1 | Existing host source; both Nancy packages removed in 06 |
| log4net.RollbarNET | log4net 3.6.0, Newtonsoft.Json 13.0.4, System.Configuration.ConfigurationManager 11.0.0 | Existing appender, JSON payloads and appSettings; retention evaluation remains ADR 0016 |
| RollbarCrashReporter | log4net 3.6.0, appender ProjectReference | Preserve reporting behavior and executable identity |
| IntegrationTests | NUnit 5.0.0, adapter 6.3.1, Test SDK 18.12.0, RestSharp 106.12.0 | Current test discovery; legacy HTTP client is replaced with the contract suite in 06 |

The test tools and LibreMetaverse/log4net match the inspected Halcyon central
pins. Newtonsoft.Json is the current verified 13.x release; ConfigurationManager
matches the .NET 11 toolchain and preserves appSettings for the retained appender.
Legacy leaf dependencies keep their existing versions rather than attempting
unrelated API upgrades before the replacement ports. Trove.Nini's NuGet-normalized
version is 1.1.0 (formerly written 1.1.0.0). Nancy and Nini restore with visible
NU1701 framework compatibility warnings; neither is evidence of runtime support.

On 2026-11-13 every central ID/version was verified against official NuGet
flat-container indexes and its nuspec dependency frameworks, e.g.
[LibreMetaverse index](https://api.nuget.org/v3-flatcontainer/libremetaverse/index.json),
[log4net index](https://api.nuget.org/v3-flatcontainer/log4net/index.json),
[Test SDK metadata](https://api.nuget.org/v3-flatcontainer/microsoft.net.test.sdk/18.12.0/microsoft.net.test.sdk.nuspec),
[NUnit metadata](https://api.nuget.org/v3-flatcontainer/nunit/5.0.0/nunit.nuspec) and
[adapter metadata](https://api.nuget.org/v3-flatcontainer/nunit3testadapter/6.3.1/nunit3testadapter.nuspec).
Resolved assets select modern/.NET Standard library targets except the explicitly
tracked Nancy/Nini leftovers. Bridge validation also checks resolved versions
against the immutable snapshot. The bridge graph was not independently upgraded.

Removed all six packages.config files and hardcoded package HintPaths. Old
Chattel, AssetTools and InWorldz.Whip.Client packages, openstack.net, CSJ2K,
Flurl, Marvin.JsonPatch, XmlRpcCs, zlib, redundant protobuf references and legacy
framework compatibility references have no retained direct consumer. Protobuf
packages remain explicitly required by the copied-library closure. Transitive
public dependencies are resolved by NuGet, not copied from old bin/.

SDK-generated assembly metadata preserves titles/identities, company and copyright.
Licensed AssemblyInfo headers remain; wildcard versions and duplicate attributes
are removed. Default Version is 1.0.0, AssemblyVersion 1.0.0.0; release automation
can pass `-p:Version=2.0.123-alpha` and optionally `-p:InformationalVersion=...`.
The SDK includes the source revision in informational versions. Startup and Rollbar
payloads report informational build versions and actual runtime metadata, without
source rewriting. The sample INI is copied to output/publish; existing app.config
files remain for the retained log4net/appSettings behavior. Nullable and implicit
usings are disabled while legacy code is ported; no warning suppressions were added.

The old AppVeyor source/config patching, bin rename and deployment recipe was
replaced with build/test tasks requiring provisioned mise and an explicit portable
snapshot archive/ID. It has no deploy/artifact-publication step. **Hosted execution
has not been tested**; runner provisioning and release packaging are brief 09.

## Remaining failures and owners

Debug and Release solution builds currently fail with these **18 CS1069 errors**.
All are missing System.Drawing.Common types; brief 04 must replace the rendering
backend, rather than introduce a Linux GDI+ compatibility dependency.

| File under Source/Anaximander | Lines / type | Owner |
| --- | --- | --- |
| Texture/DirectBitmap.cs | 36: Bitmap | 04 |
| Texture/Texture.cs | 130: Image; 151, 159, 177: Bitmap | 04 |
| Renderers/FlatRenderer/FlatTileRenderer.cs | 39: Bitmap | 04 |
| Renderers/TileGenerator.cs | 41: Bitmap | 04 |
| Renderers/OBBRenderer/OBBRenderer.cs | 45, 601, 602: SolidBrush | 04 |
| FileIO/TileImageWriter.cs | 116, 163, 178, 187, 396, 410: Bitmap | 04 |
| TileZooming/TileTreeNode.cs | 38, 87: Bitmap | 04 |

A separate compile-only diagnostic used an already cached Drawing assembly via
a `/tmp`-only targets file to expose body errors hidden by these signature errors.
It found `Texture/Texture.cs:74` CS0103 (removed CSJ2K registration) and `:144`
CS1061 (obsolete `ToImage<Bitmap>()`). Both belong to 04. This diagnostic still
failed and was never executed or published. No such reference/target is present
in the committed projects or normal build commands. No immutable-struct errors
remained in that diagnostic. OBB vertex order, signs and multiplication order
were preserved by inspection; pixel/OBB execution proof still belongs to 04.

| Concern | Owner / evidence |
| --- | --- |
| Task-based asset deadlines, texture ownership/cache bounds, Skia/CoreJ2K, TIFF decision, rendered pixels and zoom output | 04 / ADRs 0010, 0015; production rendering has not run |
| MySqlConnector, authoritative reads/cleanup, schema and persisted data | 05 / ADR 0011; DataReader compiles, but no database was contacted |
| Nancy startup failure and delegate BeginInvoke/EndInvoke; binding/authentication/scheduler behavior | 06 / ADR 0012; all five existing HTTP tests fail at setup |
| Nini/TOML, named EventWaitHandle and cooperative process/refresh lifecycle | 07 / ADR 0013; still present, not claimed portable |
| Reporter invocation currently assumes .exe; optional telemetry transport uses legacy WebRequest/TLS callback | 03 final / 07 / ADR 0016; both projects compile, full telemetry retention/lifecycle decision still pending |
| Real WHIP/MySQL and end-to-end map notification behavior | 08; no real-service checks run |

Visible normal-build warnings are NU1701 for Nancy/Nini and two SYSLIB0014
warnings in RollbarClient.cs (ServicePointManager and WebRequest). These are real
remaining work, not suppressed. SHA1 fingerprint format is preserved using
SHA1.Create(); obsolete SHA1Managed is gone. The reporter reads exactly the
requested stdin byte count instead of accepting a partial read. Its Linux publish
and UTF-8/truncated-input checks used a disposable **console-only** config;
production telemetry was never contacted. This does not resolve ADR 0016.

## Final checkpoint after 04–06

Re-run `mise run build`, `mise run build-release` and `mise run test` with the
explicit snapshot. Remove replaced leaf packages and classify all remaining
warnings/runtime work, including the configuration transition assigned to 07.
Publish Anaximander into a fresh disposable directory and execute startup with
synthetic configuration. Inspect deps/runtimeconfig, native Skia assets, notices,
reporter inclusion/invocation and assembly origins. No old-bin assembly may enter
that result. Verify missing snapshots still fail clearly. Only then can brief 03
be marked complete. The successful independent library smoke and reporter publish
at this checkpoint do not establish application startup or a release artifact.
