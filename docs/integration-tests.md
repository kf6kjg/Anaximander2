# Integration tests

The Halcyon libraries are the locked NuGet packages described in
[the library notes](halcyon-libraries.md). Tests do not build or edit Halcyon.
Run from the repository root with the SDK pinned in mise.toml:

```sh
mise run test -- -c Release                  # no Docker, unit/native/HTTP checks
mise run test:integration                    # Docker required, fresh publish
mise run test:all                            # both suites, integration explicit
```

Integration requires Linux x64, a Docker daemon accessible to the caller, Python 3,
and image/source/NuGet downloads or populated caches. Missing Docker fails with a
startup diagnostic; tests are never silently skipped. `eng/test-integration.py`
publishes Release linux-x64 framework-dependent output and runs the NUnit
Integration category with that publish selected. Extra `test:integration`
arguments are passed to `dotnet test`, for example:

```sh
ANAX_RENDER_REVIEW_DIR=/tmp/anax-review mise run test:integration -- \
  --logger 'trx;LogFileName=integration.trx' --results-directory /tmp/anax-results
```

If the Docker daemon runs in a VM and cannot bind-mount the host's `/tmp`
(for example Docker Desktop), select an owned temporary directory on a shared
filesystem before running the command. Python and .NET honor `TMPDIR`:

```sh
mkdir -p artifacts/integration-tmp
TMPDIR="$PWD/artifacts/integration-tmp" mise run test:integration
```

The daemon must also support the documented host-networking connections.
Only operation-owned subdirectories are removed; do not select operator data or
legacy `bin/` as temporary storage.

The runner deletes only its own temporary publish/build workspace. Test fixtures
own two MySQL containers, disposable core/region schemas and temporary map/config
folders. The WHIP tests own additional ephemeral server/process containers. Reuse
is off; no named volumes or owner databases, asset caches, maps or configs are
used. Build images/layers remain in Docker's cache for subsequent runs. With the
explicit snapshot selected, a narrow DAL-only check is:

```sh
mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj \
  --filter 'FullyQualifiedName~DatabaseTests.Discovery'
```

`mise run test-database` aliases the full integration runner.
The live map relay's process tests (`Source/LiveMap.Relay.Tests`, category
RelayProcess) need no Docker and run in `mise run test`: they start the relay's
own build output on an ephemeral loopback port from a TOML file in a disposable
directory under the temporary directory, and set `LIVEMAP_RELAY_DLL` to test
another build, as release verification does for the extracted archive.
The process tests require the integration runner rather than a build-output
fallback; the older executable smoke can still select ANAX_PROCESS_APP_DLL.

## Service and artifact provenance

[Machine-readable pins](../tests/fixtures/whip/provenance.json) and the
[build recipe](../tests/fixtures/whip/Dockerfile) record:

- MySQL 8.4 image index `sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902`,
  used by the schema-backed fixtures.
- HalcyonGrid/whip-server revision `2b80d01b0029d93a4bfcc2fc2c0900002bedbfb3`;
  upstream archive SHA-256 `8a54f6b901b78dc7f2e71cd1dd83d9e64bbcb7299978426da4a735e88e525e5b`.
- Ubuntu 20.04 base `sha256:8feb4d8ca5354def3d8fce243717141ce31e2c428701f6682bd2fafe15388214`.
  The recipe follows Halcyon's standalone Chattel integration support, replaces
  the retired Conan include with distro Boost/SQLite, and builds Release with
  CMake/g++ and two compile jobs. No server source changes are needed. Each run
  logs the Dockerfile/config hash, image ID, compiler/dependency versions and
  server executable hash. Distro package versions are observed build inputs;
  byte-reproducible compiler output is not claimed.
- ASP.NET 11.0 Linux amd64 runtime
  `sha256:4b8a4aa9ede33b3a99dfe48c6155ccdad29fe3e840adc15b8b8ad7866a5d7153`,
  resolved from Microsoft's registry. This image has no SDK, Halcyon or application
  source. Bind only the fresh publish read-only at /app and an owned workspace,
  with a read-only container root, temporary /tmp and temporary writable home
  for runtime/logging mutex files. Host networking permits
  direct access to the mapped MySQL/WHIP ports; HTTP binds an ephemeral port.

The existing schema/writer and legacy texture-entry provenance stays in
[database fixtures](../tests/fixtures/database/provenance.json). Assets and
terrain are CC0 synthetic baseline fixtures. Published processes use TOML, empty
local asset storage and a single real WHIP upstream. No HTTP asset mock can
satisfy reads. The accepted test architecture is [ADR 0021](adr/0021-isolated-service-integration.md).

## Assertions and review

The batch case checks PNG signatures/dimensions, ocean, UUID lookup, online and
offline regions, routed schemas, asymmetric north-up terrain, rotated linked-prim
bounds and tint, and both zoom ancestors. Known uniform JP2 texels produce exact gray
(84,84,84) and red-tinted (84,0,0) pixels. A second process with identical DB state
and WHIP disabled produces different terrain and omits the unknown prim texture,
proving the configured transport affects actual pixels.

The real HTTP matrix edits terrain elevation/textures and prim rows, starts new
regions, moves and stops regions, removes authoritative members and finally
empties membership. It checks old/new ancestors, neighbor bytes and unrelated
operator/other-format files. Authentication rejection preserves every image.
Twelve concurrent notifications converge to the known final terrain; a reader
repeatedly decodes public and raw images while replacements occur.

An estate member with no `regions` row and no `by_uuid` file (offline and never drawn) is
an ordinary case ([ADR 0061](adr/0061-skip-members-with-unknown-positions.md)): the
fixture's offline member loses its lookup file. The batch executable then exits 0, draws
the other regions, logs one warning naming the member and removes nothing; with the file
restored it converges and cleans up, and with every member unknown it draws and removes
nothing. In-process coordinator cases check each removal path (dead tiles, lookups,
processed data, 3D tileset, ocean ring) is held back and that a region coming online is
drawn, gets its `by_uuid` file and re-enables cleanup. These need no extra fixture.

Real WHIP tests cover misses followed by insertion under the same ID, malformed
asset fallback, server stop/reconnect, paused-server reply deadlines/retry and
SIGTERM during a pending read. Main/RDB service outages and recovery preserve
all last-good image bytes. Existing malformed DB/failure/cancellation tests remain
enabled. Per-image atomic replacement is asserted; no multi-file transaction is
promised. The fixture unpauses/stops only its own containers even after failures.

Set ANAX_RENDER_REVIEW_DIR to retain representative batch maps before disposable
outputs are removed. The compact checked-in comparisons are
[the zoom-2 map](images/integration-map.png) and
[the online region](images/integration-region.png). Automated pixels establish
geometry/orientation/contracts; a human operator should compare styling on representative grid content before a
production deployment. No live grid or external notification sender is required.

## Reproducibility limits

WHIP restart and main/RDB outages use explicitly bound ephemeral host ports that
remain stable across stop/start. Unspecified Docker HostPort bindings can change
on restart and would test an invalid configured endpoint instead of reconnection.
The isolated runtime uses a temporary writable home for .NET/log4net mutex files
while its installation remains read-only.

The fixture logs compiler, distro package, recipe/config and executable identities.
Pinned source and image inputs do not promise byte-identical distro compilation.
See [delivery](delivery.md) for archive verification and CI provisioning requirements.
