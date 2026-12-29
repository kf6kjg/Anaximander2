# Containers

For operators who run Anaximander with Docker, Docker Compose or Kubernetes. The image contains the program and its runtime. It does not
contain a database, an asset server, or a web server for the map files.

To run the source in a container while you change it, see [developing](developing.md).

## The image

```text
ghcr.io/kf6kjg/anaximander2:VERSION
```

- It is for Linux on amd64 (x64). Pulling needs no login.
- Versions are on the [package page](https://github.com/kf6kjg/Anaximander2/pkgs/container/anaximander2). There is no `latest` tag, so name a version.
  Each image also has a tag `sha-COMMIT`. To be sure that you always run the same image, use its digest.

What the image sets up:

| | |
| --- | --- |
| User | UID and GID 1654, not root |
| Configuration | `/config/Anaximander.toml`, which you mount |
| Working directory | `/data`, a volume that you mount. User 1654 must be able to write to it |
| Map files | `/data/maps` |
| Mode | Server mode, listening on `0.0.0.0:8080` |
| Log | Standard output, from level INFO up |

The mode, the address, the port and the map folder are set as environment variables, and **those win over your TOML file**. To change one, set
the variable (`ANAX__Server__Port`, say) or use the command line.

## Docker Compose

[Run the application](../README.md#run-the-application) sets this up step by step: the folders, the configuration and the
[Compose file](../deploy/compose.yaml). More about that file:

- It takes the image and the two folders from the variables `ANAX_IMAGE`, `ANAX_CONFIG_DIR` and `ANAX_DATA_DIR`, which the README puts in a `.env` file beside it.
  The data folder has to belong to user 1654, who also needs to be able to read the configuration.
- The container has a read-only file system and gets 120 seconds to stop.
- Docker starts it again after a crash and after the machine restarts, until you stop it yourself. With a wrong configuration it therefore keeps
  *restarting*: read `docker compose logs`, correct the file, and run `docker compose up -d --force-recreate`.
- It is *starting* until the map has been drawn once, and then *healthy*. Compose shows when a container is unhealthy, but does not restart it for that.
- It publishes port 8080 on every address of the machine. If only programs on the same machine send notifications, change the port
  line to `"127.0.0.1:8080:8080"`.

Credentials belong in the configuration file, or in your platform's secrets. Never build them into an image.

Another service in the same file can wait for the first map:

```yaml
depends_on:
  anax: { condition: service_healthy }
```

## Draw once and exit

For batch mode, turn server mode off. With the Compose file of the README:

```sh
docker compose run --rm -T anax --config /config/Anaximander.toml \
  --log-config /app/container-log4net.config --server-mode false
```

With Docker alone, turn the health check off too. A batch run has no listener, so the check would fail.

```sh
docker run --rm --no-healthcheck \
  --mount type=bind,src=/srv/anaximander/config,dst=/config,readonly \
  --mount type=bind,src=/srv/anaximander/data,dst=/data \
  ghcr.io/kf6kjg/anaximander2:VERSION \
  --config /config/Anaximander.toml --server-mode false \
  --log-config /app/container-log4net.config
```

Do not run either while a server uses the same data
folder: it would draw nothing and exit with [code 2](configuration-and-lifecycle.md#stopping-and-exit-codes).

## Kubernetes

[kubernetes.yaml](../deploy/kubernetes.yaml) is an example to adapt. It has not been tried on a real cluster. Before you apply it:

1. create a Secret `anax-config` that holds `Anaximander.toml`, and a PersistentVolumeClaim `anax-maps`;
2. replace the image tag with a published version or a digest;
3. adjust the time limits to your grid.

It runs **one** replica, and stops the old one before it starts a new one, because two programs must not write to the same folder. It allows 30
minutes for the first map. Allow for a start that draws everything, as the first one and every new version do. It gives 120
seconds to stop, which is an example too: a slow disk may need more.

Serving the map files is up to you, as with the other ways.

## Health checks

In server mode, these addresses need no key. They answer 200 with `{"status":"Healthy"}`, or 503 with `{"status":"Unhealthy"}`.

| Address | 200 means |
| --- | --- |
| `/health/live` | The listener answers, and the worker that draws updates has not ended |
| `/health/startup` | The map has been brought up to date once. Stays so from then on |
| `/health/ready` | The same, and the program is not stopping. Change notifications are accepted |

The listener starts after the configuration was checked, before anything is drawn. Until the first map is done, `live` answers 200 and the other two answer
503, and so do the map rules and change notifications. While the program stops, `ready` answers 503 and `live` can still answer 200.

The checks say whether the program runs, not whether the map is fresh. It stays ready while it is busy, and also when an update fails because
a database is down: the map then keeps its last good tiles. Look at the log for that.

### The check in the image

The image checks itself every 30 seconds with

```sh
dotnet /app/Anaximander.dll --health-check
```

This asks `http://127.0.0.1:8080/health/ready`, waits at most three seconds, and exits with 0 only for an answer of 200. It reads no
configuration and connects to nothing else. It allows 30 minutes for the start, and calls the container unhealthy after three
failures.

If you change the port or turn on TLS, set `ANAX_HEALTHCHECK_URL` to the new address, or give the address after `--health-check`. Use an address that can be connected
to, not `0.0.0.0`. With HTTPS the certificate has to be valid for that address. Proxy settings and redirects are ignored.

See also the references for [HEALTHCHECK](https://docs.docker.com/reference/dockerfile/#healthcheck),
[Compose services](https://docs.docker.com/reference/compose-file/services/) and
[Kubernetes probes](https://kubernetes.io/docs/concepts/workloads/pods/probes/).

## Build and test the image

For maintainers. The image is made from a [release archive](delivery.md#package-a-release), not from the source folder, so
make and check that first:

```sh
mise exec -- python3 eng/release.py --version 1.0.0-candidate --verify
python3 eng/container-image.py \
  --archive artifacts/releases/Anaximander-1.0.0-candidate-linux-x64.tar.gz \
  --sha256 INDEPENDENTLY_VERIFIED_ARCHIVE_SHA256 \
  --tag anaximander:local
```

Docker receives only the archive, the Dockerfile and the log configuration: no source, no configuration, no credentials. The license notices and the
build record stay in the image. The base image is pinned by digest.

Then test it. The first command runs the [integration tests](integration-tests.md) against the program inside the image. The second checks
the health check and a `service_healthy` dependency with a small stand-in server, and removes only what it created.

```sh
ANAX_PROCESS_CONTAINER_IMAGE=anaximander:local mise run test:integration
python3 eng/test-compose-health.py --image anaximander:local
```

The integration tests check the start, the drawing and the stop, the health answers before and after the first map, the user ID, the writable data
folder, the read-only program folder and the build record.

The build workflow does the same on GitHub for pull requests and for `master`, and never publishes. Only the
[release workflow](../.github/workflows/release.yml) pushes an image, the one it has tested, when the owner pushes a version tag
([publish a release](delivery.md#publish-a-release)). It tries each push three times. If all three fail, the package probably does not give this
repository's workflows write access: the owner sets that once, in the package's settings under "Manage Actions access".
