# 0084. Release from a version tag through a draft GitHub release

- Status: Accepted
- Date: 2026-12-19
- Recorded: 2026-12-19
- Kind: Process
- Historical evidence: Not applicable
- Implementation: `.github/workflows/release.yml`, `.github/workflows/build.yml` (push to `master`, `workflow_call`, dry-run dispatch, publish job removed), `eng/release.py --tag`/`--print-version`, `eng/test-release.py`, `Directory.Build.props` (`0.0.0-dev`), [delivery](../delivery.md), [containers](../containers.md); the tag rules are unit-tested; neither workflow has run on GitHub Actions yet
- Supersedes: None
- Superseded by: None
- Partly supersedes: [0022](0022-container-image-and-health-probes.md), only "publishing requires the explicit dispatch flag": the image is published by the release workflow that a pushed version tag starts. Its separate `packages:write` job, version and source-SHA tags and owner-provisioned registry stand

## Context

The owner asked (2026-12-19) to cut the first release of the modernized application and to bring
over what the Halcyon repository learned building its own release tooling (`docs/releasing.md`
and `.github/workflows/cd.yaml` there). Before this record, [0014](0014-reproducible-source-builds-and-distribution.md)
and [0062](0062-halcyon-library-packages.md) gave Anaximander a verified packaging script and a
workflow on pull requests and dispatch, but the last step was hand work: choose a version, run
the workflow, download its artifact, make a tag and a GitHub release, upload the files, and
dispatch again with `publish_image` to push the image, which would be a second build of the same
commit rather than the verified one. No build ran on `master` itself, so the commit to be tagged
had no result of its own. Every local build called itself `1.0.0`.

Halcyon's practice, as observed in that repository: a pushed `v*.*.*` tag starts the release
workflow; the version comes from the tag, and a suffix makes a candidate and a prerelease; the
workflow writes a **draft** release that the owner reviews and publishes; a `SHA256SUMS` sits
beside the archives; images carry the version and `sha-<commit>`, never `latest`, and a push is
tried three times because GHCR answered a burst with a `403` that a retry cleared; a release run
is never cancelled; CI runs on pushes to `master` without cancelling, so the tagged commit keeps
its result; a non-release build carries a `dev` prerelease. Halcyon also keeps the version in
`Directory.Build.props` and runs patch/minor branch lines, which serve its rolling-upgrade
promise between grid processes; Anaximander has no such promise.

## Decision

- A pushed tag `vMAJOR.MINOR.PATCH[-PRERELEASE]` starts `release.yml`. `release.py --tag` derives
  the version and refuses any other shape (the workflow's glob also matches `v1.2.3.4`), before
  anything is built. A suffix marks the draft a prerelease.
- The release workflow calls `build.yml` once (`workflow_call`) with that version, the same
  verification a pull request gets, and then **promotes exactly that run's artifact**: the archive,
  its `.sha256` and a `SHA256SUMS` go to a draft release, and the saved image is loaded and pushed as
  `VERSION` and `sha-COMMIT`, three attempts per tag. Nothing is rebuilt after verification. The
  draft starts from GitHub's generated notes. Only the draft job has `contents: write`; only the image job has
  `packages: write`. A release run is never cancelled.
- `build.yml` also runs on pushes to `master` (never cancelled) and keeps dispatch as a dry run
  with no publishing job. The `publish_image` input and its job are removed.
- The version comes only from the tag. It is not kept in a source file, in line with 0014's
  "build metadata for versions rather than source edits"; a build that is not a release reports
  `0.0.0-dev`.
- `release.py --tag` locally refuses a tag that exists and names another commit than HEAD.
- Release notes are not kept in the tree (owner, 2026-12-19). The owner writes them in the draft
  before publishing it; what an operator must do to upgrade goes into [upgrade and rollback](../upgrade.md)
  through a pull request, so it is reviewed and ships in the archive, and the notes point at it.

Publication stays an owner action ([0014](0014-reproducible-source-builds-and-distribution.md)):
the owner pushes the tag and publishes the draft. Pushing the tag is the explicit act that
publishes the image; the draft is the review step for the archive.

## Consequences

One tag push does what took several manual steps, and the published archive and image are the
bytes the integration and image tests ran against. The image is public (if the package is) as soon
as the run finishes, before the owner publishes the draft: an abandoned release means deleting its
image tags by hand. A candidate tag is the way to review an image before the release tag. A release
run repeats the full verification even when the `master` push already passed, about an hour of
runner time, in exchange for verifying exactly what is tagged. Without a version file a local build
cannot show which release it is heading towards; nothing in the application needs that. Notes
written only on GitHub are not reviewed in a pull request, are not in the archive and would not
follow the repository to another host; the operator-facing substance is in `docs/upgrade.md`,
which has all three, and the notes need not be written before the tag. Halcyon keeps its notes
in the tree because they carry its rolling-upgrade promises and its docs link each release's
notes; Anaximander has neither. Halcyon's
branch lines (`release/X.Y`, collecting branches) are not adopted: patches are tagged on `master`,
and a maintenance branch is cut from a line's last tag only when an older line needs a patch.

## Evidence

- Halcyon, in the sibling checkout `../halcyon` at `0c8ad1391`: `docs/releasing.md`,
  `.github/workflows/cd.yaml` (tag trigger, draft release, `SHA256SUMS`, image retry from
  `a20fd6495`, concurrency from `d9aa3864f`), `.github/workflows/ci.yaml`, `Directory.Build.props`.
- `eng/test-release.py` (`mise run test:release`): tag shapes accepted and refused, `--print-version`,
  and the existing-tag check in a throwaway repository.
- Pending: the first hosted runs of `build.yml` on a pull request and on `master`, and of
  `release.yml` on a candidate tag, which are owner actions.
