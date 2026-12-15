# Halcyon library packages

The application reads and decodes grid assets with three libraries that Halcyon
publishes on nuget.org. It consumes them as ordinary packages ([ADR 0062](adr/0062-halcyon-library-packages.md),
which replaced the snapshot bridge of [ADR 0009](adr/0009-verified-halcyon-library-snapshots.md)).
It has no simulator assembly or Halcyon project reference, and no build touches a
Halcyon checkout. Never add one.

| Package | Version | Licence | Declared directly in |
| --- | --- | --- | --- |
| `Chattel` | 3.0.0 | MIT | Source/Anaximander, Source/UnitTests |
| `Chattel-AssetTools` | 3.0.0 | MIT | Source/Anaximander, Source/UnitTests |
| `Halcyon.Whip.Client` | 2.1.0 | Apache-2.0 | no project: it arrives through Chattel and its version is pinned in `Directory.Packages.props` |

All three target net10.0 and net11.0 and were built from Halcyon commit
`0689eb6146702f3dfbe4c128abe2ca29f1242ecf` (the `repository commit` of each nuspec).
Chattel depends on Halcyon.Whip.Client 2.1.0 and protobuf-net 3.4.40; Chattel-AssetTools
on Chattel, CoreJ2K and CoreJ2K.Skia 2.4.1.108, SkiaSharp and
SkiaSharp.NativeAssets.Linux.NoDependencies 3.119.4, and protobuf-net 3.4.40.
Versions live in [Directory.Packages.props](../Directory.Packages.props); the
`PackageReference` items are in `Source/Anaximander/Anaximander.csproj` and
`Source/UnitTests/IntegrationTests.csproj`. Packages come from nuget.org (there is
no `nuget.config`). They are repository-signed by nuget.org and have no author signature;
no `trustedSigners` are configured, so signatures are not enforced on restore. The lock-file
hashes are what pin them.

## Licences and notices

The packages carry only a nuspec, a README and the DLLs, no licence file. Chattel and Chattel-AssetTools are MIT.
Halcyon.Whip.Client is Apache-2.0. Chattel.dll also contains BSD-3-Clause code (`StratusAsset.cs`, copyright 2015
InWorldz Halcyon Developers, whose notice must accompany binaries) and the MIT-licensed LibLog (copyright
2011-2017 Damian Hickey). Their exact notices are tracked in [third-party/Halcyon](../third-party/Halcyon/NOTICE.md),
read from the Halcyon repository at the packages' source commit, and shipped in every publish output
(`third-party-notices/Halcyon/`) and in the release archive (`dependency-notices/Halcyon/`, checked by `eng/release.py`).
A new package version needs them re-read from its `repository commit`.

## Lock files and provenance

Every project has a committed `packages.lock.json` (`RestorePackagesWithLockFile`
in [Directory.Build.props](../Directory.Build.props)). It records each resolved
package, its version and its content hash. A restore in locked mode fails when a
project's dependencies differ from the file or a downloaded package's hash differs
from it, so the lock files are the provenance of the libraries.

- `mise run restore` restores in locked mode all 15 projects that have a lock file: the solution's 11, the two demo
  helpers (`eng/map-demo/backend`, `eng/map-demo/live-host`) and the two smoke consumers (`tests/HalcyonLibraries.Smoke`,
  `tests/Rendering.Smoke`). `mise run restore:update` re-resolves the same 15. A new project needs a line in both tasks.
- CI (the whole job sets `RestoreLockedMode`, and its first step is `mise run restore`), `eng/test-integration.py`,
  `eng/release.py` (including `--verify`), `eng/test-demo-database.py`, the demo launchers, `eng/dev.py` and
  `mise run load:live-map` restore in locked mode.
- The release archive's `release-provenance.json` records the SHA-256 of every lock file.
- `RuntimeIdentifiers` is `linux-x64` for every project, so one lock file serves plain builds and the
  `-r linux-x64` publish; locked mode would otherwise reject the publish. Two consequences: every restore of every
  project also downloads the linux-x64 runtime packs (`Microsoft.NETCore.App.Runtime.linux-x64` and
  `Microsoft.AspNetCore.App.Runtime.linux-x64`, 11.0.0), which are not in the lock files, so an offline cache needs them;
  and publishing for another runtime identifier fails locked (NU1004) until that identifier is added to `RuntimeIdentifiers`
  and the lock files are refreshed.

## Updating a package

1. Change the version in `Directory.Packages.props` (and the matching ones for the
   dependencies listed above, which must not be lower than what the new packages
   require).
2. `mise run restore:update`, then review the `packages.lock.json` diff: only the
   intended packages and their dependencies should move.
3. Re-read the notices in `third-party/Halcyon` from the new packages' source commit if a Halcyon package moved.
4. `mise run build`, `mise run build-release`, `mise run test`,
   `mise run test:integration`, and the release check in [delivery](delivery.md).
5. Record a deliberate change in an ADR and commit the lock files with it.

A library change that is not yet published cannot be built against; publish the
package first. If a package API moves (the move of `StratusAsset` from
`InWorldz.Data.Assets.Stratus` to `Chattel.Stratus` was one), the compiler shows it.
Chattel's `CHANGELOG.md` in the Halcyon repository lists what each version changed.

## Runtime closure

The Skia native library for Linux x64 arrives with
`SkiaSharp.NativeAssets.Linux.NoDependencies` as `libSkiaSharp.so`
beside the DLLs in a `-r linux-x64` publish output; JPEG 2000 is
decoded by managed CoreJ2K. Only Linux x64 has execution evidence. The release script
also copies each resolved package's nuspec and licence text into `dependency-notices/`.

`tests/HalcyonLibraries.Smoke` is a small console consumer of the packages that
persists and reads an asset through Chattel and decodes a JPEG 2000 fixture through
AssetTools, CoreJ2K and Skia:

```sh
mise exec -- dotnet publish tests/HalcyonLibraries.Smoke -c Release \
  -r linux-x64 --self-contained false -p:RestoreLockedMode=true -o artifacts/smoke-publish
mise exec -- dotnet artifacts/smoke-publish/HalcyonLibraries.Smoke.dll tests/fixtures/baseline/texture.jp2
```

See [rendering](rendering.md) for the application's native rendering checks and
[integration tests](integration-tests.md) for the service checks.
