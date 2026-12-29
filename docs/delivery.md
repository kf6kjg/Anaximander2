# Delivery

For maintainers: how a release is packaged, checked and published. Operators find what they need in
[Run the application](../README.md#run-the-application), which uses the image, [install from the archive](install-from-archive.md) and [upgrade and roll back](upgrade.md).

A release has two forms, made from the same build:

- an archive for Linux x64, which needs the .NET 11 and ASP.NET Core 11 runtimes;
- a [container image](containers.md), made from that archive.

Linux x64 is the only platform that is tested. A build for another one, or one that contains the runtime, needs tests of its own first.

## Package a release

This works from what is committed, and refuses to run if a tracked file it needs has uncommitted changes:

```sh
mise exec -- python3 eng/release.py --version 1.0.0-candidate --verify
```

It writes `artifacts/releases/Anaximander-VERSION-linux-x64.tar.gz` and its checksum. The script:

1. exports the current commit to an empty folder and publishes the program from there, with a locked restore;
2. adds the documentation, the sample configurations, the license, and the license texts and notices of every package and component;
3. adds the [live map relay](live-map-relay.md) in `live-map-relay/`, a program of its own with its sample, notices and records;
4. writes `release-provenance.json`, with the source commit and the hash of every lock file, and hashes of all files;
5. with `--verify`, unpacks the archive and runs the [integration tests](integration-tests.md) and the relay's tests against what was in it.

The archive holds no configuration, maps, logs or caches from your machine. Two archives of the same commit are not identical byte for byte, because file times differ.

The script fails if one of these is missing, since a release without them would break or infringe a license:

| Part | Where in the archive |
| --- | --- |
| Notices of the [Halcyon libraries](halcyon-libraries.md#licenses-and-notices), which their packages do not carry | `dependency-notices/Halcyon/` |
| The avatar skeleton from the LibreMetaverse package ([ADR 0092](adr/0092-animated-objects-as-a-still-frame.md)) | `linden/character/avatar_skeleton.xml` |
| The two [texture modules](building.md#the-texture-modules), exactly as recorded, and their notices | `basis/`, `dependency-notices/BasisUniversal/` |
| The native library that runs them | `libwasmtime.so` |

License texts by SPDX name come from a pinned commit (`31846481de7ea17d92f2f46fad76abe58b2e9bb0`) of SPDX's list.

## GitHub Actions

### The build workflow

[build.yml](../.github/workflows/build.yml) runs for every pull request, for every push to `master`, and by hand. It publishes nothing. In order, it

1. tests the version rules of the release script;
2. restores with the lock files, and builds Debug and Release;
3. runs the unit tests and the integration tests;
4. packages the archive and tests what is in it;
5. builds the container image from the archive, and tests its health check and the program in it;
6. keeps the archive and the image as an artifact of the run.

It takes most of an hour, and is stopped after 90 minutes. The version is `1.0.0-ci`, or the one you enter when you start it by hand. Doing that is a rehearsal of a release.

**Safety.** The run may only read the repository and gets no secrets, also for a pull request from a fork; never use `pull_request_target`. The actions are pinned to
commits. The reasons are in [ADR 0062](adr/0062-halcyon-library-packages.md) and [ADR 0084](adr/0084-release-from-a-version-tag.md).

**Several runs.** A new commit on a pull request stops the run of the one before. Runs for `master` are not stopped, so that a commit you want to tag keeps its result.

### The release workflow

[release.yml](../.github/workflows/release.yml) runs when a tag `vMAJOR.MINOR.PATCH` or `vMAJOR.MINOR.PATCH-PRERELEASE` is pushed. It takes the version from the tag, runs
the build workflow once on that commit, and then hands out exactly what was tested. Nothing is built again. The results are:

- **a draft release** on GitHub, named `Anaximander VERSION`, with the archive, its `.sha256` and `SHA256SUMS`. It is marked as a prerelease if the tag has a
  suffix. Its text starts as GitHub's list of changes. Release notes are not kept in the repository;
- **the image** at `ghcr.io/kf6kjg/anaximander2`, tagged `VERSION` and `sha-COMMIT`, never `latest`. Each push is tried three times.

A release run is never stopped halfway. If you delete a tag and push it again, the new run waits for the first, and then replaces its draft and its image tags.

## Publish a release

Anyone may prepare a branch, tests and text. **Only the owner pushes, merges, tags and publishes.**

1. **Prepare.** Check the licenses and the lock files. Write what an operator has to know or do into [upgrade and roll back](upgrade.md), which goes into the archive. Merge to `master` through a
   pull request whose build passed.
2. **Rehearse, if you like.** Start the build workflow on `master` with the version you have in mind and look at its artifact. Or push a tag such as `v3.1.0-rc.1`, which gives
   a draft prerelease and an image.
3. **Tag** the commit on `master` whose own run passed:

   ```sh
   git tag -a v3.1.0 -m "Anaximander 3.1.0"
   git push origin v3.1.0
   ```

4. **Check the draft.** Look at the tests in the run, the checksums, the commit and hashes in `release-provenance.json`, and a map of a real grid. The image is already public at this point. If you give the
   release up, delete the image's two tags in the package's settings.
5. **Write the release notes** in the draft: what changed for an operator, a pointer to [upgrade and roll back](upgrade.md), and the known limits. Then publish it.
6. **Afterwards**, update instructions elsewhere, such as the wiki, and the issues that the release settles. Keep what you need to
   [roll back](upgrade.md#roll-back) until you are satisfied with it.

To package a tagged version on your machine, run `mise exec -- python3 eng/release.py --tag v3.1.0 --verify`. It refuses a tag that is not on the current commit.

**Versions** follow [SemVer](https://semver.org/) and come only from the tag. Any other build calls itself `0.0.0-dev`. Fixes are tagged on `master`. A branch for an older version is made from its last tag only
when it needs a fix.
