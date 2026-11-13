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
The SDK application now imports this bridge directly; old Chattel/WHIP package
references and packages.config have been removed. The application still awaits
the rendering port; see [SDK checkpoint](sdk-projects.md).

The initial captured graph requires these direct, centrally versioned references:

| Packages | Matched resolved version |
| --- | --- |
| protobuf-net, protobuf-net.Core | 3.4.40 |
| CoreJ2K, CoreJ2K.Skia | 2.4.1.108 |
| SkiaSharp, SkiaSharp.NativeAssets.Linux.NoDependencies, SkiaSharp.NativeAssets.Win32, SkiaSharp.NativeAssets.macOS | 3.119.4 |
| System.IO.Hashing | 11.0.0 |

These are the actual build's runtime closure, not independent upgrades. Versions
were checked against each package's official NuGet flat-container version index
on 2026-11-13. SourceLink and its build-only dependencies stay out of the consumer.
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
This is not a renderer or network integration test. Those need the later real
application and disposable services.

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

**Explicit CI input:** an owner-provided snapshot archive and expected manifest ID,
plus public NuGet access/cache and the SDK. There is no hosted archive source
configured yet. CI must provision this input or fail with the missing snapshot
error; no skip, phantom download URL or old-package fallback. The tested independent
consumer lives under /tmp with its own archive-imported vendor folder, bridge,
central package file, smoke source and fixture; no sibling checkout is needed.
Archives, captured DLLs and outputs stay ignored under artifacts/.

## Verified snapshot, 2026-11-13

- Directory: `artifacts/vendor/halcyon/captured-02` (ignored local input).
- Manifest ID: `14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9`.
- Halcyon HEAD: `5b7312946b3f6de7e7295c02ef6f20101773a032`, branch
  modernize/dotnet11; clean at capture, no change during build.
- Captured input identity: `7b3c4102c3def46209b61db4394007493fc5b99163e64f4c9b501a3f035c860d`;
  49 input files, 35 staged payloads, SDK 11.0.100, Release/net11.0, portable RID.
- Chattel/AssetTools package versions 3.0.0 (assembly 3.0.0.0), WHIP 2.1.0
  (assembly 2.1.0.0); source declares net10.0;net11.0, build overrides
  TargetFrameworks=net11.0 and uses -f net11.0.
- Export `captured-02.tar.gz` SHA-256:
  `95bf5060169c2880d5222679cfeea0837cfb76b8b5a34b8461a244671b6554d9`.
- Independent Linux publish/execute passed, with `libSkiaSharp.so` present.
  Transport/tamper/stale/missing/package/failing-build tests passed. Early
  `captured-01` was exploratory; select captured-02 for subsequent work.

## Replacing the bridge

A future separately tested change can replace private DLL references with
published Chattel, Chattel-AssetTools and Halcyon.Whip.Client package identities.
Remove bridge imports/validation and snapshot provisioning, resolve the new
central graph and rerun decode/publish, map and real integration tests. Package
availability does not by itself prove equivalent runtime closure. This work does
not authorize publication, tags or changes to the library repositories.
