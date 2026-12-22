# Build and delivery

The verified distribution is Linux x64 and framework-dependent. Operators need
Microsoft.NETCore.App and Microsoft.AspNetCore.App 11.0; self-contained output
and other runtime identifiers require separate verification. Source builds use
the SDK pinned in [mise.toml](../mise.toml), Python 3.12+ and the NuGet packages
pinned by the committed lock files ([Halcyon libraries](halcyon-libraries.md)). JPEG2000 textures are decoded by managed CoreJ2K ([ADR 0028](adr/0028-decode-textures-as-stored.md)); the archive has no native decoder and needs no compiler. The 3D tiles' textures are encoded by two WebAssembly modules, run by the native library of the Wasmtime package ([ADR 0096](adr/0096-ktx2-pictures-and-quantized-structure-meshes.md)); no toolchain is needed for them either.

## Package an archive

From committed source (a restore that does not match the lock files fails):

```sh
mise exec -- python3 eng/release.py --version 1.0.0-candidate --verify
```

The script exports tracked HEAD into a disposable clean workspace, publishes
with version/informational-version metadata, collects resolved package notices,
nuspecs and applicable SPDX license texts, and adds the application license,
docs, sanitized samples and source provenance, which records the
SHA-256 of every `packages.lock.json` (the locked package content hashes). The Halcyon libraries' licence notices (BSD-3-Clause, Apache-2.0 and MIT; the packages carry none) come from the tracked [third-party/Halcyon](../third-party/Halcyon/NOTICE.md) into `dependency-notices/Halcyon/`, and the script fails without them, or without the avatar skeleton the LibreMetaverse package adds to the publish (`linden/character/avatar_skeleton.xml`, [ADR 0092](adr/0092-animated-objects-as-a-still-frame.md)). basis_universal's two modules are taken from this checkout's `third-party/BasisUniversal/modules`, or fetched, by the archived
source's own `eng/vendor-basis.py`; the script fails unless `basis/` in the publish holds exactly the recorded files, with their notices (Apache-2.0, and BSD for Zstandard) in
`dependency-notices/BasisUniversal/`, and `libwasmtime.so` is there. It hashes archive files
and emits `artifacts/releases/Anaximander-VERSION-linux-x64.tar.gz` and its checksum.
Tracked dirty inputs are refused. Local configuration, maps, logs, caches and
older bin/ contents are excluded. The archive also carries the separate
[live map relay](live-map-relay.md) in `Anaximander/live-map-relay/`: its own
framework-dependent publish, sample configuration, dependency notices and
`release-provenance.json`. The application's own files are unchanged by it.

Verification extracts the archive and runs the disposable MySQL/WHIP integration
suite using its DLL inside the source-isolated runtime container, then the relay's
process tests against the extracted relay (`LIVEMAP_RELAY_DLL`). SPDX text inputs
are pinned at `31846481de7ea17d92f2f46fad76abe58b2e9bb0`.
Archive timestamps are not normalized, so bit-identical tarballs are not promised.
See [integration tests](integration-tests.md) for native compilation limits.

## GitHub Actions

The [build workflow](../.github/workflows/build.yml) runs on every pull request, on every push
to `master` and on manual dispatch (owner decisions 2026-12-14, [ADR 0062](adr/0062-halcyon-library-packages.md),
and 2026-12-19, [ADR 0084](adr/0084-release-from-a-version-tag.md)). It
needs no Halcyon input: the libraries are NuGet packages and every restore runs with
`RestoreLockedMode` against the committed lock files, from nuget.org. A pull request, from
a fork too, runs with the read-only `contents: read` token and no secrets, and the
workflow never uses `pull_request_target`. A newer commit on the same pull request cancels
the superseded run; a push to `master` never cancels the run in progress, so the commit about
to be tagged keeps its result; dispatched runs are never cancelled.
The Docker-based integration steps use the hosted runner's own Docker engine and pull the
pinned images from public registries, so nothing about them is gated; the job timeout is
90 minutes because the test suites take most of an hour on a modest runner. Outside a release
the archive version is `1.0.0-ci`, or the version typed into a dispatch, which is a dry run of
a release: the same verification, an uploaded candidate artifact and nothing published.

The workflow checks the release script's tag rules (`mise run test:release`), builds Debug/Release,
runs unit and service integration tests, packages and verifies the extracted archive, then builds
and verifies the [container image](containers.md), including its Compose healthcheck. It has
read-only repository permissions and uploads the candidate artifact. Actions are pinned to
commit identities.

The [release workflow](../.github/workflows/release.yml) runs when a tag `vMAJOR.MINOR.PATCH`
or `vMAJOR.MINOR.PATCH-PRERELEASE` is pushed. It reads the version from the tag
(`release.py --tag`, which refuses any other shape), runs the build workflow above once on the
tagged commit with that version, and then promotes exactly the artifact that run verified; nothing
is rebuilt after verification:

- **A draft GitHub release** named `Anaximander VERSION`, a prerelease when the tag has a suffix,
  with `Anaximander-VERSION-linux-x64.tar.gz`, its `.sha256` and `SHA256SUMS`. Its text starts as
  GitHub's generated notes; release notes are not kept in the tree. Only the job that writes the
  draft has `contents: write`.
- **The verified image** pushed to `ghcr.io/kf6kjg/anaximander2` as `VERSION` and `sha-COMMIT`,
  never `latest`, from the only job with `packages: write`. Each push is tried three times.

A release run is never cancelled part-way; a tag deleted and pushed again waits for the first
run and then publishes over its draft and image tags.

## Publish a release

Publication is an explicit owner action. Branches, commits, documentation and tests may be
prepared by anyone, a coding agent included; pushing, merging, tagging and publishing the draft
are the owner's.

1. **Prepare on a branch.** Review the license inventory and the lock files (a package version
   change is a reviewed diff). Anything an operator must do or know to upgrade goes into
   [upgrade and rollback](upgrade.md), which ships in the archive. Merge it to `master` through a
   pull request whose build passed.
2. **Optionally dry-run.** Dispatch the build workflow on `master` with the intended version
   (`3.0.0-rc.1`, say) and review its candidate artifact, or tag a candidate (`v3.0.0-rc.1`) to get a
   draft prerelease and an `rc` image.
3. **Tag the release.** On the `master` commit whose push run passed, make an annotated tag and push
   it: `git tag -a v3.0.0 -m "Anaximander 3.0.0" && git push origin v3.0.0`. The release workflow
   starts. To package the same tag locally, `mise exec -- python3 eng/release.py --tag v3.0.0 --verify`
   refuses a tag that names another commit than HEAD.
4. **Review the draft and the image.** Check the extracted-archive tests in the run, the checksum
   inventory, the source and lock-file identities in `release-provenance.json` and representative
   live-grid styling; accept the documented platform limits. Write the release notes in the draft:
   a summary of what changed for an operator, a pointer to [upgrade and rollback](upgrade.md) for
   anything to act on, and the known limits, above or in place of the generated list. Then publish
   the draft. The image tags are already pushed when the draft appears; if the draft is abandoned,
   delete the image's version and `sha-` tags in the package settings.
5. **Afterwards**, update external wiki/service instructions and review relevant issue/PR
   dispositions. Keep rollback binaries, configuration and maps until operator acceptance.

Version numbers are SemVer and come only from the tag: a local or CI build that is not a release
reports `0.0.0-dev`, so it cannot be taken for one. Patches are tagged on `master`; a maintenance
branch for an older line is cut from that line's last tag only when such a patch is needed.

Operators migrating from Framework/Mono should follow [upgrade and rollback](upgrade.md).
It covers TOML/INI conversion, database options, key/TLS policy, PNG caches and
service shutdown. The [architecture guide](architecture.md) describes rendering
and output guarantees.
