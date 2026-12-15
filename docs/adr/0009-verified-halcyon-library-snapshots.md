# 0009. Bridge asset libraries with verified Halcyon build snapshots

- Status: Superseded by 0062
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Bridge and production task/Skia API wiring tested 2026-11-13
- Supersedes: None; implements the selected library integration
- Superseded by: [0062](0062-halcyon-library-packages.md), which replaces the whole bridge with the published packages

## Context

The selected Chattel, AssetTools and renamed WHIP client sources now live in
Halcyon. The application still references old packages. The modernization must
consume the modern APIs without waiting for new NuGet publications. Halcyon's
actively edited checkout makes HEAD alone insufficient artifact provenance.

## Decision

Build the three public library projects in Halcyon and consume matching copied
`Chattel.dll`, `Chattel-AssetTools.dll` and `Halcyon.Whip.Client.dll` here through
explicit private-copy references. Stage verified inputs in an ignored directory
separate from consumer outputs. Commit the importer, validation and reference
logic, not binaries. Do not add sibling ProjectReferences, copy library source,
or depend on Halcyon.Framework/Halcyon.Region.

Capture source HEAD, branch, dirty/source-snapshot identity, build inputs,
SDK/TFM/configuration/RID, resolved versions, licenses and SHA-256 output hashes.
Detect concurrent source changes or build a disposable captured snapshot. Accept
only a successful matching build; publish a completed stage atomically so failure
leaves the previous stage intact. Consumer builds validate manifest and hashes
and fail clearly for missing/mismatched inputs; they never silently build a sibling
checkout or fall back to obsolete packages.

Resolve runtime closure explicitly: file references do not supply transitive
NuGet/native assets. Add required public packages through central management,
matching the library build's resolved graph. Verify JPEG 2000 decoding and Linux
native loading in a disposable consumer and in publish output. Support a portable
checksummed snapshot archive for machines without the source checkout.

Replace the bridge with published packages in a later separately tested decision,
including the new identities and equivalent dependency/runtime checks. No release
availability or package publication is assumed by this record.

## Consequences

This unblocks consumer work while retaining the separate repository boundary.
It adds importer/manifest maintenance and an explicit CI artifact prerequisite.
Waiting for releases delays the port; uncontrolled DLL copying loses provenance;
sibling references make ordinary builds depend on a moving source tree.

The inspected Halcyon HEAD is `3d7cc5e7188de777cbd1f1cd9263733441589026`, with
changes in Chattel's WHIP adapter, the WHIP project/RemoteServer, AssetStore and
Chattel tests, plus an untracked AssetNotFoundError file. This is context only,
not a captured build input. Project versions observed are Chattel/AssetTools
3.0.0 and WHIP 2.1.0, all net10.0/net11.0; the older import ADR's WHIP 2.0.0 is
not the working-tree version. No existing output is certified by this inspection.

## Evidence

- Halcyon [library import decision](../../../halcyon/docs/adr/0026-chattel-and-whip-client-move-here.md),
  [Chattel project](../../../halcyon/InWorldz/Chattel/Chattel.csproj),
  [AssetTools project](../../../halcyon/InWorldz/Chattel-AssetTools/Chattel-AssetTools.csproj),
  [WHIP project](../../../halcyon/InWorldz/Halcyon.Whip.Client/Halcyon.Whip.Client.csproj),
  inspected with `git status` and source reads on 2026-11-13.
- Historical `Source/Anaximander/packages.config`, at `cb1b245`; current
  [central packages](../../Directory.Packages.props) and
  [SDK project](../../Source/Anaximander/Anaximander.csproj).
- Pending evidence: actual captured snapshot/manifest, tamper/failure validation,
  resolved runtime inventory and successful independent Linux decode/publish runs.

### Implementation evidence recorded 2026-11-13

[Importer/validator](../../eng/import-halcyon-libs), private reference props/targets,
central runtime package closure and [operator documentation](../halcyon-libraries.md)
implement the accepted bridge. Builds operate on a hashed disposable capture;
consumer builds select an immutable snapshot path/ID and verify hashes and package
versions. Portable archives use the same validator. CI requires an explicit
owner-provided archive/expected ID; no hosting source is configured.

Halcyon capture at `5b7312946b3f6de7e7295c02ef6f20101773a032` built net11.0
Release using SDK 11.0.100. Snapshot
`14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9`
was imported into an independent disposable consumer. Published Linux x64 output
included libSkiaSharp.so; Chattel persistence/read and all 64 lossless JPEG 2000
fixture pixels passed through AssetTools/CoreJ2K/Skia. Failure/transport checks
cover tampering, missing files, stale identity, mismatched TFM/RID/config/packages,
failed builds and preservation of existing snapshots. SourceLink warnings for the
Git-free captured source remain explicit; provenance comes from the manifest.

The historical inspected source state above remains historical context. Production
application adaptation, renderer and real-service integration are still pending.
No library source/binaries or simulator dependency were committed here.

### Production wiring evidence recorded 2026-11-13 (brief 03)

The application SDK project now imports the bridge props/targets and has no old
Chattel/AssetTools/InWorldz.Whip.Client package references or package HintPaths.
The selected captured-02 snapshot above validates against the application's
resolved central graph before compilation; missing selection fails with the
intended diagnostic. No Halcyon source or working-tree outputs were changed.
The independent Linux smoke was published/executed again after central package
expansion: persistence/read, 64 exact JP2 pixels, identities and native loading
pass, with notices/provenance retained. Five bridge transport/failure checks pass.
The application still needs the 04 image/task API port and full publish/startup
verification; see the [SDK checkpoint](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/sdk-projects.md).

Brief 04 subsequently implemented the application task/image API port and verified
[published Linux rendering](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/linux-rendering.md) against captured-02.


### Final application verification recorded 2026-11-13

The 03 final checkpoint publishes the real application against captured-02.
All three staged DLL hashes are unchanged in the fresh Linux output; managed
closure, Linux Skia asset and notices/provenance are present. The application
starts in an unrelated disposable working directory, reads synthetic MySQL,
writes native tiles and serves a completed terrain notification. The separately
published native smoke passes again. No production DB/WHIP or sibling working
tree is involved; full WHIP integration remains brief 08.
