# Integration tests

For developers. These tests run the published program against real MySQL and WHIP servers in Docker containers, and look at the tiles it writes. Run them before
you release, and after a change to the database reads, the asset reads, the HTTP API, or how the program starts, updates and stops.

```sh
mise run test:integration     # these tests
mise run test:all             # these, after the tests that need no Docker
```

They need Linux x64, a Docker engine that you may use, and Python 3. The first run downloads packages and images, and compiles a WHIP server.
Without Docker they stop with a message; they are never skipped silently.

**They cannot touch your data.** Each run makes its own containers, databases and folders, and removes them at the end. They use no named volumes, and no database,
asset cache, map or configuration of yours. Only Docker's cache of built images stays.

## Options

What follows `--` goes to `dotnet test`. For example, to keep a report, and pictures to look at:

```sh
ANAX_RENDER_REVIEW_DIR=/tmp/anax-review mise run test:integration -- \
  --logger 'trx;LogFileName=integration.trx' --results-directory /tmp/anax-results
```

To run only the tests of the database reads, without publishing the program:

```sh
mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj \
  --filter 'FullyQualifiedName~DatabaseTests.Discovery'
```

To test the program [inside an image](containers.md#build-and-test-the-image), set `ANAX_PROCESS_CONTAINER_IMAGE` to the image's tag.

If Docker runs in a virtual machine that cannot see `/tmp`, as Docker Desktop may, use a temporary folder that it can see. Docker must also support host networking.

```sh
mkdir -p artifacts/integration-tmp
TMPDIR="$PWD/artifacts/integration-tmp" mise run test:integration
```

Never point `TMPDIR` at a folder with data of yours, or at an old `bin/` folder.

## What they check

**A batch run** draws a small grid. The tests check the format and size of the pictures; the ocean; the `by_uuid` files; online and offline regions; regions in
different databases; that the ground is the right way up and not mirrored; a rotated and tinted object; and two levels of zoomed-out tiles. A known texture must give
exactly the gray (84, 84, 84), and with a red tint (84, 0, 0). With the WHIP server switched off the picture has to differ, which proves that the texture came
from there.

**A region without a known position** is skipped with one warning. The others are drawn and nothing is deleted. When its `by_uuid` file is back, the map completes and cleans up
([ADR 0061](adr/0061-skip-members-with-unknown-positions.md)).

**Notifications** are sent over real HTTP after changes to the ground, its textures and objects, and after regions start, move, stop and leave the grid, until none is left. The tests
check the zoomed-out tiles at old and new places, that neighbors do not change, and that files of other origin stay. A request with a wrong key changes no
picture. After twelve notifications at once the map shows the last state, and a reader never sees half a picture meanwhile.

**Failures.** WHIP: an asset that is missing at first and added later, a damaged asset, a server that stops, restarts or does not answer, and a stop of the program during a
read. MySQL: an outage of the core database and of a region database. In each case the last good tiles stay, and the program recovers.

**Stopping and starting.** SIGTERM and SIGINT, also during a database read that is blocked (it exits in under 20 seconds), and a second program on the same folder.

The tests prove positions, formats and rules. They do not judge beauty: before you release, look at a map of a real grid. For comparison, these are checked in:
[a zoomed-out tile](images/integration-map.png) and [a region](images/integration-region.png).

The [live map relay](live-map-relay.md) has its own tests with the real program. They need no Docker and are part of `mise run test`. Set `LIVEMAP_RELAY_DLL` to test another
build of it.

## What they are built from

Every outside part is pinned. [provenance.json](../tests/fixtures/whip/provenance.json) holds the pins, and the
[Dockerfile](../tests/fixtures/whip/Dockerfile) builds the WHIP server.

| Part | Pin |
| --- | --- |
| MySQL 8.4 image | `sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902` |
| [whip-server](https://github.com/HalcyonGrid/whip-server) source | commit `2b80d01b0029d93a4bfcc2fc2c0900002bedbfb3`, archive SHA-256 `8a54f6b901b78dc7f2e71cd1dd83d9e64bbcb7299978426da4a735e88e525e5b` |
| Ubuntu 20.04 image, to build it | `sha256:8feb4d8ca5354def3d8fce243717141ce31e2c428701f6682bd2fafe15388214` |
| ASP.NET 11.0 image, to run Anaximander | `sha256:4b8a4aa9ede33b3a99dfe48c6155ccdad29fe3e840adc15b8b8ad7866a5d7153` |

- The WHIP server is built from unchanged source, with the Boost and SQLite packages of Ubuntu in place of the retired Conan recipe. Those packages are not pinned, so two builds may differ
  by some bytes. Each run logs the versions and hashes it got.
- Anaximander runs as published, in a container that has the runtime but no SDK and no source. The program folder and the file system are read-only, apart from
  its work folder and `/tmp`. It uses the host's network.
- The database servers use fixed host ports for the time of a test, because Docker may give a restarted container another one.
- The database layouts come from Halcyon ([record](../tests/fixtures/database/provenance.json)). The assets and the terrain were made for these tests and are CC0.

The reasons for this setup are in [ADR 0021](adr/0021-isolated-service-integration.md).
