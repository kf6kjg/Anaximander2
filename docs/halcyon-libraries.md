# Verified Halcyon library bridge

The application remains independent of the simulator. The bridge builds only
Halcyon.Whip.Client, Chattel and Chattel-AssetTools in a disposable capture, using
mise from the explicitly supplied source checkout. It never builds/cleans/stashes
that checkout or reuses its outputs. Requires Python 3.12+ (archive data filter),
Git, mise and the source's pinned .NET SDK. Public NuGet packages restore normally.

```sh
eng/import-halcyon-libs build --source ../halcyon \
  --configuration Release --tfm net11.0 \
  --destination artifacts/vendor/halcyon/my-snapshot
```

Optional `--rid linux-x64` produces a RID-specific snapshot; omission produces
portable managed assemblies with platform assets supplied through packages.
Destinations are immutable: choose a new directory each time. Staging occurs in
its parent and is renamed only after build/validation success. Existing snapshots
are never overwritten, including on failed imports/builds. There is no implicit
current/latest selector. Record the printed snapshot ID alongside its path.

The script captures the three source directories and explicit root build inputs
(mise, Directory.Build/Packages props/targets, NuGet/global config, Package.props),
including nonignored untracked files in those directories. Ignored files and
operator data are excluded. Symlinks are rejected. Before/after capture hashes
and Git state must agree. The captured bytes are immutable during compilation;
subsequent source changes are recorded separately and cannot affect the build.
New imports/project dependencies outside this known capture fail rather than
silently use sibling source. Review the capture list when Halcyon changes its
build conventions. The resolved graph rejects unexpected project dependencies.

Manifest schema 1 records HEAD, branch, status, full diff SHA-256, individual
captured file hashes and aggregate identity, source-change observation, SDK,
normalized build commands, configuration/TFM/RID, declared TFMs, package and
assembly versions, runtime package closure and SHA-256 of every staged file.
The ID is SHA-256 of canonical manifest content excluding the ID itself.
Resolved assets inventories retain build-time absolute paths for evidence;
consumers never use those paths. Manifest validation requires an independently
selected expected ID and checks all payload hashes and unexpected files.

Only the three assemblies, available PDB/XML/deps files, resolved inventories,
package inventory and notices are staged. Runtime package binaries/framework
DLLs are not copied from Halcyon. SourceLink warns that the disposable capture
has no Git directory; its PDB links are empty. Source hashes in the manifest
supply provenance. Existing library compiler warnings remain visible.

## Consumer and runtime closure

Import `eng/HalcyonLibraries.props` and `.targets` from a net11.0 project. Pass
absolute `HalcyonLibraryRoot` and `HalcyonSnapshotId` explicitly. `HalcyonPython`
defaults to python3. The targets validate before reference resolution, compilation
and publish, including central declarations and the consumer's resolved package
versions. No ordinary consumer build fetches DLLs or invokes the source build.
The application imports this bridge directly. See [building](building.md) for
consumer commands and [rendering](rendering.md) for native asset verification.

[Directory.Packages.props](../Directory.Packages.props) declares the managed and
native package closure, including protobuf-net, CoreJ2K, SkiaSharp and
System.IO.Hashing. The selected snapshot manifest must match those versions;
update the snapshot and central package graph together. SourceLink and its
build-only dependencies stay out of the consumer.

The Skia platform packages preserve the portable package graph; only Linux x64
has execution evidence. Notices include the library licences, embedded third-party
source copyright headers (including BSD StratusAsset) and package nuspec/license
files. The props copy notices and manifest/package provenance to consumer output and
publish directories. Keep them with any distributed snapshot/application.

For the checked-in smoke consumer:

```sh
mise exec -- dotnet publish tests/HalcyonLibraries.Smoke -c Release \
  -r linux-x64 --self-contained false -o artifacts/smoke-publish \
  -p:HalcyonLibraryRoot=/absolute/path/to/snapshot \
  -p:HalcyonSnapshotId=EXPECTED_MANIFEST_ID
mise exec -- dotnet artifacts/smoke-publish/HalcyonLibraries.Smoke.dll \
  tests/fixtures/baseline/texture.jp2
python3 eng/test-halcyon-import.py /absolute/path/to/snapshot
```

The smoke performs a real local Chattel protobuf persistence/read, byte equality,
all 64 exact lossless JP2 pixel comparisons via AssetTools/CoreJ2K/Skia, disposal,
and assembly identity checks. It uses disposable storage and no WHIP/DB service.
See [rendering verification](rendering.md) and [service integration](integration-tests.md)
for the application and network checks.

## Portable archive and CI input

```sh
eng/import-halcyon-libs export --snapshot /absolute/path/to/snapshot \
  --expected-id EXPECTED_MANIFEST_ID --archive /tmp/halcyon-snapshot.tar.gz
eng/import-halcyon-libs import --archive /tmp/halcyon-snapshot.tar.gz \
  --expected-id EXPECTED_MANIFEST_ID --destination /tmp/consumer/vendor
```

Export refuses an existing archive; import safely extracts into staging and runs
the same manifest validation. The independently supplied expected ID authenticates
the selected manifest identity; payload hashes detect corruption. Transfer it
through a trusted channel, not solely inside an untrusted archive.

CI requires an owner-provided snapshot archive and expected manifest ID,
plus public NuGet access/cache and the SDK. The [GitHub workflow](delivery.md)
also requires the independently trusted archive checksum. It has no default hosted
snapshot source; provision these inputs before dispatching it. Archives, captured
DLLs and outputs stay ignored under artifacts/.

## Replacing the bridge

A future separately tested change can replace private DLL references with
published Chattel, Chattel-AssetTools and Halcyon.Whip.Client package identities.
Remove bridge imports/validation and snapshot provisioning, resolve the new
central graph and rerun decode/publish, map and real integration tests. Package
availability does not by itself prove equivalent runtime closure.
