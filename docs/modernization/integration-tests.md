# Full-process integration (brief 08)

Select the independently trusted library snapshot described in
[the bridge notes](halcyon-libraries.md). Tests do not build or edit Halcyon.
Run from the repository root with mise's SDK 11.0.100:

```sh
export HalcyonLibraryRoot=/absolute/path/to/imported-snapshot
export HalcyonSnapshotId=EXPECTED_MANIFEST_ID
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

The runner deletes only its own temporary publish/build workspace. Test fixtures
own two MySQL containers, disposable core/region schemas and temporary map/config
folders. The WHIP tests own additional ephemeral server/process containers. Reuse
is off; no named volumes or owner databases, asset caches, maps or configs are
used. Build images/layers remain in Docker's cache for subsequent runs. For a
narrow DAL-only check, use `mise exec -- dotnet test
Source/UnitTests/IntegrationTests.csproj --filter
'FullyQualifiedName~DatabaseTests.Discovery'` with the explicit snapshot selected.
`mise run test-database` aliases the full integration runner.
The process tests require the integration runner rather than a build-output
fallback; the older executable smoke can still select ANAX_PROCESS_APP_DLL.

## Service and artifact provenance

[Machine-readable pins](../../tests/fixtures/whip/provenance.json) and the
[build recipe](../../tests/fixtures/whip/Dockerfile) record:

- MySQL 8.4 image index `sha256:a81d043930e51745522bd5c430961cf8286f0a23f0a9a2a6e0108f7ea71b0902`,
  retained from brief 05's schema-backed fixtures.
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
[database fixtures](../../tests/fixtures/database/provenance.json). Assets and
terrain are CC0 synthetic baseline fixtures. Published processes use TOML, empty
local asset storage and a single real WHIP upstream. No HTTP asset mock can
satisfy reads. The accepted test architecture is [ADR 0021](../adr/0021-isolated-service-integration.md).

## Assertions and review

The batch case checks PNG signatures/dimensions, ocean, UUID lookup, online and
offline regions, routed schemas, asymmetric north-up terrain, rotated linked-prim
bounds and tint, and both zoom ancestors. Known JP2 averages produce exact gray
(84,84,84) and red-tinted (84,0,0) pixels. A second process with identical DB state
and WHIP disabled produces different terrain and a white-texture red prim,
proving the configured transport affects actual pixels.

The real HTTP matrix edits terrain elevation/textures and prim rows, starts new
regions, moves and stops regions, removes authoritative members and finally
empties membership. It checks old/new ancestors, neighbor bytes and unrelated
operator/other-format files. Authentication rejection preserves every image.
Twelve concurrent notifications converge to the known final terrain; a reader
repeatedly decodes public and raw images while replacements occur.

Real WHIP tests cover misses followed by insertion under the same ID, malformed
asset fallback, server stop/reconnect, paused-server reply deadlines/retry and
SIGTERM during a pending read. Main/RDB service outages and recovery preserve
all last-good image bytes. Existing malformed DB/failure/cancellation tests remain
enabled. Per-image atomic replacement is asserted; no multi-file transaction is
promised. The fixture unpauses/stops only its own containers even after failures.

Set ANAX_RENDER_REVIEW_DIR to retain representative batch maps before disposable
outputs are removed. The compact checked-in comparisons are
[the zoom-2 map](evidence/brief08-map.png) and
[the online region](evidence/brief08-region.png). Automated pixels establish geometry/orientation/contracts; a human
operator should still compare styling on representative grid content before a
production deployment. No live grid or external notification sender is required.

## Executed checkpoint (2026-11-14)

With snapshot `14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9`,
the Release unit suite passes **79 tests** in 55 seconds. The final
`mise run test:all` passes **79 Debug unit tests** (92 seconds) and **17 Release
integration tests** (62 seconds), zero failures/skips. Its integration command,
including fresh publish/build and manifest/DLL hash verification, takes 85.1 seconds.
The standalone integration command also passes all 17 tests with TRX output.
No new NuGet package versions or production transport changes were needed.
Missing-Docker preflight was executed against an intentionally absent socket:
exit 1 with the actionable startup diagnostic, without running/skipping tests.

[Compact evidence](evidence/brief08.json) records counts, timings and hashes.
The representative images were manually inspected for orientation, quadrant
placement and rotated geometry. Fixtures configure a uniform blue beach/water
color for exact assertions; this is test data, not an application styling change.
WHIP restart and main/RDB outages use explicitly bound ephemeral host ports that
remain stable across stop/start. Unspecified Docker HostPort bindings can change
on restart and would test an invalid configured endpoint instead of reconnection.
The isolated runtime uses temporary HOME=/tmp for .NET/log4net mutex files while
its installation remains read-only.

The WHIP image built here uses CMake 3.16.3-1ubuntu1.20.04.1, g++ metapackage
4:9.3.0-1ubuntu2 (actual compiler g++ 9.4.0-1ubuntu1~20.04.2), Boost 1.71.0.0ubuntu2, SQLite 3.31.1-4ubuntu0.7, libc
2.31-0ubuntu9.18 and make 4.2.1-1.2. Its executable SHA-256 is
`07c6f887041d92e6f49b2dba50068b21f992e3d29985a624c88614909a44490a`;
the recipe/config SHA-256 is
`b39420cea36665764a4965ae2ee0261049ae74367b444dfa4cb784d864c45942`.
Build cache/image identities and full logs are recorded by the fixture; no claim
of byte-reproducible distro compilation or hosted CI execution is made.
