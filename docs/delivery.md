# Build and delivery

The verified distribution is Linux x64 and framework-dependent. Operators need
Microsoft.NETCore.App and Microsoft.AspNetCore.App 11.0; self-contained output
and other runtime identifiers require separate verification. Source builds use
the SDK pinned in [mise.toml](../mise.toml), Python 3.12+ and an explicitly
selected [trusted Halcyon snapshot](halcyon-libraries.md). JPEG2000 textures are decoded by managed CoreJ2K ([ADR 0028](adr/0028-decode-textures-as-stored.md)); the archive has no native decoder and needs no compiler.

## Package an archive

From committed source, with HalcyonLibraryRoot and HalcyonSnapshotId set:

```sh
mise exec -- python3 eng/release.py --version 1.0.0-candidate --verify
```

The script exports tracked HEAD into a disposable clean workspace, publishes
with version/informational-version metadata, collects resolved package notices,
nuspecs and applicable SPDX license texts, and adds the application license,
docs, sanitized samples and source/snapshot provenance. It hashes archive files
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

The [dispatch-only workflow](../.github/workflows/build.yml) requires an
owner-provisioned HTTPS snapshot archive URL, independently trusted archive
SHA-256 and manifest ID. There is no default hosted snapshot source. Automatic
PR CI requires a stable provisioned snapshot input first; ordinary builds do
not fall back to adjacent Halcyon source or obsolete packages.

The workflow builds Debug/Release, runs unit and service integration tests,
packages and verifies the extracted archive, then builds and verifies the
[container image](containers.md), including its Compose healthcheck. Build/test
jobs have read-only repository permissions and upload candidate artifacts.
Actions are pinned to commit identities. Hosted workflow execution remains an
owner verification step.

The `publish_image` input defaults to false. Selecting it enables a separate
GHCR job with `packages:write` permission, which publishes the exact verified
image with version and full source-SHA tags.

## Publish a release

Publication is an explicit owner action:

1. Provision the immutable snapshot input and trusted checksums. Review the
   license inventory and run the GitHub workflow on the intended commit.
2. Review extracted-archive tests, checksum inventory, source/snapshot identities
   and representative live-grid styling; accept the documented platform limits.
3. Choose the release version and tag after review. Publish the exact verified
   archives and checksums; select image publication explicitly if required.
4. Update external wiki/service instructions and review relevant issue/PR
   dispositions. Keep rollback binaries, configuration and maps until operator
   acceptance.

Operators migrating from Framework/Mono should follow [upgrade and rollback](upgrade.md).
It covers TOML/INI conversion, database options, key/TLS policy, PNG caches and
service shutdown. The [architecture guide](architecture.md) describes rendering
and output guarantees.
