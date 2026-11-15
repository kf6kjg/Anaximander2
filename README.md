# Anaximander2

An independent Halcyon grid cartographer: reads core/region MySQL data and WHIP
textures, renders terrain and oriented prim bounds, and writes coordinate tiles
and zoom ancestors. It runs once in batch mode or accepts authenticated change
notifications after an initial render. Serve public tile files with your web server.

The supported, tested platform is **Linux x64 with .NET 11** (both the .NET and
ASP.NET Core 11 runtimes). Install the pinned SDK with `mise install` for builds.
Windows/macOS and older Ubuntu/Mono configurations are not certified by this port.

Import a verified library snapshot first; ordinary builds do not build Halcyon:

```sh
export HalcyonLibraryRoot=/absolute/path/to/imported-snapshot
export HalcyonSnapshotId=INDEPENDENTLY_TRUSTED_MANIFEST_ID
mise run build
mise run build-release
mise run test -- -c Release
mise run test:integration
```

See [snapshot import](docs/modernization/halcyon-libraries.md),
[build requirements](docs/modernization/sdk-projects.md) and
[integration tests](docs/modernization/integration-tests.md). Docker is required
for integration; default unit tests are container-free.

Copy Anaximander.sample.toml to a private operator directory, edit database and
asset endpoints, and use a separate output directory. Never overwrite old bin/:

```sh
dotnet /opt/anaximander/Anaximander.dll --config /etc/anaximander/Anaximander.toml
dotnet /opt/anaximander/Anaximander.dll --config /etc/anaximander/Anaximander.toml --server-mode true
```

Server mode requires configured API keys. See [configuration and lifecycle](docs/modernization/configuration-and-lifecycle.md),
[configuration defaults](docs/configuration-reference.md), [architecture](docs/architecture.md),
[upgrade/rollback](docs/upgrade.md), [delivery](docs/delivery.md),
[container image and Kubernetes probes](docs/containers.md), [history](docs/history.md) and [architecture decisions](docs/adr/README.md).
