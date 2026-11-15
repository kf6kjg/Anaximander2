# Build and delivery

Only Linux x64 framework-dependent distribution is certified. Operators need
Microsoft.NETCore.App and Microsoft.AspNetCore.App 11.0; self-contained and other
RIDs require separate evidence. Source builds use mise's SDK 11.0.100, Python
3.12+ and the explicitly imported trusted Halcyon snapshot.

From committed source, with HalcyonLibraryRoot and HalcyonSnapshotId set:

```sh
mise exec -- python3 eng/release.py --version 1.0.0-candidate --verify
```

The script exports tracked HEAD into a disposable clean workspace, publishes
with version/informational-version metadata, collects all resolved package
notices/nuspecs and applicable SPDX license texts, adds application license,
docs, sanitized samples and source/snapshot provenance, hashes all archive files
and emits artifacts/releases/Anaximander-VERSION-linux-x64.tar.gz and its checksum.
It refuses tracked dirty inputs. It never copies legacy bin, test outputs, local
configuration, maps, logs or caches. Archive extraction is verified with the
complete disposable MySQL/WHIP Integration suite using the extracted DLL inside
the source-isolated runtime container. No download URL for snapshots is invented.
SPDX text inputs are pinned at 31846481de7ea17d92f2f46fad76abe58b2e9bb0.
Archive timestamps are not normalized; bit-identical tarballs are not promised.
Distro/native compiler reproducibility limits remain documented in integration notes.

GitHub Actions replaces AppVeyor by owner direction. The dispatch-only workflow
requires a real owner-provisioned HTTPS archive URL, independently trusted archive
SHA-256 and manifest ID. Host provisioning is a close-out prerequisite, not a
claim that hosting already exists. Input values pass through environment
variables rather than executable YAML interpolation. Actions are pinned to
inspected upstream tag commits. Read-only repository permissions suffice;
workflow artifacts are candidates, not published releases. Hosted execution has
not been performed here. Automatic PR CI awaits a provisioned stable snapshot
input; do not add a fallback to adjacent source or obsolete packages.

Release notes: .NET 11/Skia/CoreJ2K, MySqlConnector and Kestrel replace Framework,
GDI+, MySql.Data and Nancy. TOML has a one-release INI transition, explicit key/TLS
policy and cooperative shutdown. Incremental refresh rereads DB data and updates
old/new ancestors; raw caches are PNG. Remote Rollbar telemetry is retired.
See [upgrade and rollback](upgrade.md) and [known rendering limits](architecture.md).

Owner publication checklist (brief 99):

1. Provision the immutable snapshot input and trusted checksums, review license
   inventory, and run the GitHub workflow on the intended commit.
2. Review extracted-archive tests, checksum inventory, source/snapshot identities
   and representative live-grid styling; approve remaining platform limits.
3. Choose release version and tag only after review. Push/tag/create release and
   upload the exact verified archives only with explicit owner authorization.
4. Update external wiki/service instructions and issue/PR dispositions from the
   out-of-tree issue-triage report after the branch is integrated. Keep rollback
   binaries/config/maps until operator acceptance. Do not archive this repository.

The [standard OCI image](containers.md) is built from the verified archive.
The GitHub workflow defaults to build/test only; its explicit publish_image flag
controls a separate GHCR job with packages:write permissions. Version and source
SHA tags are published only through that owner-selected path. Build/test jobs
retain read-only repository permissions.
