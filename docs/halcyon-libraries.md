# Halcyon library packages

For developers: which of Halcyon's libraries Anaximander uses, how their versions are pinned, and how to update them. To build the program you need to
do nothing about them: `mise run restore` fetches them.

The program reads and decodes the grid's assets with three libraries that Halcyon publishes on nuget.org
([ADR 0062](adr/0062-halcyon-library-packages.md)). They are ordinary packages. **Never add a reference to a simulator assembly or to a Halcyon project.**

| Package | Version | License | Used by |
| --- | --- | --- | --- |
| `Chattel` | 3.0.0 | MIT | Source/Anaximander, Source/UnitTests |
| `Chattel-AssetTools` | 3.0.0 | MIT | Source/Anaximander, Source/UnitTests |
| `Halcyon.Whip.Client` | 2.1.0 | Apache-2.0 | Chattel. No project names it; [Directory.Packages.props](../Directory.Packages.props) pins its version |

They were built for .NET 10 and 11 from Halcyon commit `0689eb6146702f3dfbe4c128abe2ca29f1242ecf`, which each package names in its nuspec. They bring these along:

- Chattel: Halcyon.Whip.Client 2.1.0 and protobuf-net 3.4.40
- Chattel-AssetTools: Chattel, CoreJ2K and CoreJ2K.Skia 2.4.1.108, SkiaSharp and SkiaSharp.NativeAssets.Linux.NoDependencies 3.119.4, and
  protobuf-net 3.4.40

## Update a package

A change in Halcyon that is not published yet cannot be used. Publish the package first.

1. Change the version in `Directory.Packages.props`, and those of the packages listed above if the new one needs newer ones. Chattel's `CHANGELOG.md` in the
   Halcyon repository says what changed.
2. Run `mise run restore:update` and check the difference in the `packages.lock.json` files. Only the packages you meant, and what they need, should have moved.
3. If a Halcyon package moved, read its license notices again at its source commit, and update
   [third-party/Halcyon](../third-party/Halcyon/NOTICE.md).
4. Run `mise run build`, `mise run build-release`, `mise run test` and `mise run test:integration`, and the [release check](delivery.md#package-a-release).
5. Record a deliberate change as an architecture decision, and commit it with the lock files.

## Lock files

Every project has a committed `packages.lock.json` with each package, its version and the hash of its content. A locked restore fails if a project's
packages differ from that file or a download differs from its hash. That is what pins the packages. nuget.org signs them, but they have no author signature, and
the restore does not check signatures.

[Building](building.md#packages-and-lock-files) says which commands restore locked. The release archive records the hash of every lock file in
`release-provenance.json`.

**A new project** needs its lock file, and a line in both `restore` and `restore:update` in [mise.toml](../mise.toml).

**One platform.** `RuntimeIdentifiers` is `linux-x64` in every project, so that one lock file serves both a plain build and the Linux publish. This has two effects:

- every restore also downloads the Linux runtime packs `Microsoft.NETCore.App.Runtime.linux-x64` and `Microsoft.AspNetCore.App.Runtime.linux-x64` (11.0.0). They are not in
  the lock files, so a package cache for use without a network needs them too;
- a locked publish for another platform fails (NU1004) until you add it to `RuntimeIdentifiers` and update the lock files.

## Licenses and notices

The packages hold no license files, so the notices are kept in [third-party/Halcyon](../third-party/Halcyon/NOTICE.md), as they were at the packages' source commit. `Chattel.dll` contains
two pieces of other origin: BSD-3-Clause code from InWorldz (`StratusAsset.cs`), whose notice has to go with the program, and the MIT-licensed LibLog.

The notices are in every publish (`third-party-notices/Halcyon/`) and in the release archive (`dependency-notices/Halcyon/`). The release script fails
without them, and adds the nuspec and license text of every other package.

## Test the libraries alone

`tests/HalcyonLibraries.Smoke` is a small program that stores and reads an asset with Chattel and decodes a JPEG 2000 picture. Use it to see whether a problem lies in the
packages:

```sh
mise exec -- dotnet publish tests/HalcyonLibraries.Smoke -c Release \
  -r linux-x64 --self-contained false -p:RestoreLockedMode=true -o artifacts/smoke-publish
mise exec -- dotnet artifacts/smoke-publish/HalcyonLibraries.Smoke.dll tests/fixtures/baseline/texture.jp2
```

JPEG 2000 is decoded by managed code. SkiaSharp needs its native library, `libSkiaSharp.so`, which its Linux package puts next to the DLLs. This has
been run on Linux x64 only.
