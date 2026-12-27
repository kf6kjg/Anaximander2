# Standard OCI image and server probes

For source development with a local grid, use `mise run dev:container` and
`mise run dev:build`; see [developing](developing.md). That workflow uses the
pinned runtime with mounted Debug output and requires no release archive.

The image contract is `ghcr.io/kf6kjg/anaximander2:VERSION` and
`:sha-COMMIT`, Linux amd64, built from the verified framework-dependent release
archive and pinned ASP.NET 11 base. Version tags identify release candidates;
use a registry digest for immutable deployment. No `latest` tag is maintained.
Published versions are listed on the [package page](https://github.com/kf6kjg/Anaximander2/pkgs/container/anaximander2); the package is
public, so pulling needs no login.

Build locally after source packaging:

```sh
mise exec -- python3 eng/release.py --version 1.0.0-candidate --verify
python3 eng/container-image.py \
  --archive artifacts/releases/Anaximander-1.0.0-candidate-linux-x64.tar.gz \
  --sha256 INDEPENDENTLY_VERIFIED_ARCHIVE_SHA256 \
  --tag ghcr.io/kf6kjg/anaximander2:1.0.0-candidate
```

The context contains only the archive, Dockerfile and console log configuration;
no owner data or source folders are sent to Docker. Notices and provenance
are retained. Build/push credentials are never image arguments. The build
workflow (pull requests, pushes to master, dry-run dispatch) builds/saves the image and tests real MySQL/WHIP integration using its
installed application with no publish-directory mount; it never publishes. Only the
[release workflow](../.github/workflows/release.yml), started by the owner pushing a
version tag, pushes the image that verification saved ([ADR 0084](adr/0084-release-from-a-version-tag.md),
[delivery](delivery.md#publish-a-release)). No local script pushes images. The workflow grants packages:write only to that
publishing job. It publishes version and full source-SHA tags, without `latest`, and
retries a push up to three times. A push that fails all three times usually means the
GHCR package does not grant this repository's workflows write access (package settings,
"Manage Actions access"), which the owner sets once.

The image runs as app UID/GID 1654, working directory /data. Mount private TOML
at /config/Anaximander.toml read-only and a writable /data volume owned by that
account. Default server bind is 0.0.0.0:8080 and maps /data/maps, supplied through
ANAX__ overrides. Default server mode is true; explicit CLI options override it.
The configured API keys, databases and WHIP credentials belong in the mounted
Secret/config, not the image. Logging defaults to stdout. Batch mode can use:

```sh
docker run --rm --no-healthcheck --mount type=bind,src=/absolute/config,dst=/config,readonly \
  --mount type=bind,src=/absolute/data,dst=/data \
  ghcr.io/kf6kjg/anaximander2:VERSION \
  --config /config/Anaximander.toml --server-mode false \
  --log-config /app/container-log4net.config
```

Server mode exposes unauthenticated, sanitized JSON `{ "status": "Healthy" }`
(or Unhealthy) with HTTP 200 or 503:

| Endpoint | Meaning |
| --- | --- |
| /health/live | Listener responds and update worker has not terminated. |
| /health/startup | The map was brought up to date once: changed regions, zoom tiles, cleanup; latched success. |
| /health/ready | Initialized, update worker running, and not shutting down. |

Kestrel starts after configuration validation and output lease acquisition,
before initial DB/render work. Mutations and rules return 503 until ready.
Health calls bypass authentication and the update queue. Busy updates remain
ready; failed dependency reads retain last-good output and do not poison liveness
or readiness. These probes measure lifecycle, not data freshness, arbitrary worker
hangs or real-time external dependency availability. /test remains compatible.
During drain readiness is 503 while liveness can remain 200 until the worker exits;
then listener connections close. Batch mode has no probes/listener.

[Kubernetes example](../deploy/kubernetes.yaml) uses a single Recreate replica
and persistent data because independent map writers must not share output.
Its startup budget is 30 minutes; tune to grid size and render speed. Allow for a start that
draws everything, as the first one and every new version do. Its
120-second termination budget is an operator example, not a guarantee that
arbitrary native/disk work can always finish; increase it for your workload.
No actual Kubernetes cluster deployment is claimed. The PVC and Secret must
already exist; static tile serving remains separate.

References: [Kubernetes probe semantics](https://kubernetes.io/docs/concepts/workloads/pods/probes/)
and [GitHub GHCR publishing](https://docs.github.com/en/actions/tutorials/publish-packages/publish-docker-images).

## Verify the image

Run the real-service suite against the installed image application:

```sh
ANAX_PROCESS_CONTAINER_IMAGE=anaximander:container-verified mise run test:integration
```

Use the image tag you built, with the locked packages as described
in [building](building.md). The suite checks startup/render/drain behavior,
including live=200 with startup/ready=503 during blocked initial database work,
followed by all three returning 200 after rendering. Image filesystem checks cover
UID 1654, writable mounted data, read-only installation and retained provenance.

## Docker Compose health

The Dockerfile includes an exec-form HEALTHCHECK. It runs
`dotnet /app/Anaximander.dll --health-check`, which exits 0 only for HTTP 200
from http://127.0.0.1:8080/health/ready. The probe uses the existing .NET runtime;
curl/wget and a shell are unnecessary. It loads no operator configuration,
opens no DB connection and writes no files. Requests time out after three seconds,
ignore proxy environment settings, reject redirects and retain normal HTTPS
certificate validation. Only exit status is emitted, without credentials/errors.

Docker defaults are interval 30s, timeout 5s, retries 3 and startup grace 30m.
A successful check can mark the container healthy during that grace period.
Set ANAX_HEALTHCHECK_URL when changing the bind port or enabling TLS, or supply
an explicit URL to --health-check. Do not use 0.0.0.0 as the probe destination.
For batch runs disable the healthcheck (`docker run --no-healthcheck`, or Compose
`healthcheck: { disable: true }`) because batch mode has no listener.

[Compose example](../deploy/compose.yaml) inherits the image's check command:

```sh
ANAX_IMAGE=anaximander:compose-verified \
ANAX_CONFIG_DIR=/absolute/private/config ANAX_DATA_DIR=/absolute/data \
  docker compose -f deploy/compose.yaml up -d
```

The data directory must be writable by UID/GID 1654. Add other dependent services
with `depends_on: { anax: { condition: service_healthy } }` when they should wait
for the initial render. Compose health marks status; it does not automatically
restart an otherwise-running unhealthy process. Tune startup/shutdown budgets
for actual grid size. See the [Docker HEALTHCHECK reference](https://docs.docker.com/reference/dockerfile/#healthcheck)
and [Compose health/dependency semantics](https://docs.docker.com/reference/compose-file/services/).

To verify the inherited probe and Compose dependency gate locally after building:

```sh
python3 eng/test-compose-health.py --image anaximander:compose-verified
```

This disposable test uses a controlled HTTP endpoint to drive starting, healthy,
unhealthy and recovered states and checks a `service_healthy` dependent starts.
It tests the image's actual .NET probe command; application startup/render/drain
behavior is covered by the separate real HTTP and MySQL process suites.

The fixture cleans only its unique project and shortens healthcheck intervals for
testing. The GitHub image verification workflow runs this check before publishing.
