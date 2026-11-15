# Project history

Anaximander2 is an independent Halcyon grid cartographer. Its predecessor is
[Anaximander](https://github.com/kf6kjg/Anaximander), an archived repository.
Halcyon remains a separate simulator and library repository.

The 2016 implementation established direct database reads, coordinate tiles and
change notifications. The 2017 batch/server split made a persistent listener
optional. Raw intermediate zoom images preserved unchanged child pixels during
partial updates; [ADR 0017](adr/0017-skia-ownership-and-png-zoom-caches.md)
records why that requirement now uses versioned lossless PNG caches.

The 2019 same-host RDB routing fix retained separate region credentials and schema
while deriving an omitted host from the core connection. The current routing
preserves that boundary without a database schema migration. Terrain remains
little-endian doubles, and legacy texture-entry bytes remain readable.

The .NET 11 work replaced Framework/Mono, GDI+, MySql.Data and Nancy with SDK
projects, Skia/CoreJ2K, MySqlConnector and Kestrel. It added typed TOML configuration,
cooperative shutdown, authoritative refresh/cleanup and isolated real-service
tests. GitHub Actions and verified source archives replaced AppVeyor delivery.
The [ADRs](adr/README.md) retain the reasoning and implementation evidence.

Historical `realrender` and `dotnet5` branches were experiments. OBB terrain and
prim-bound rendering remains the supported path. Full geometry, depth intersection,
alpha and shadows require separate feature work.

## Previous documentation

The old wiki's INI/exe.config, Mono and AppVeyor/Travis instructions describe earlier
deployments. Use the [documentation index](README.md) for maintained instructions.

The baseline inventory, numbered implementation briefs and one-off checkpoint
counts/timings are preserved in Git rather than maintained alongside current guides:

```sh
git log --all -- docs/modernization/
git show 9e8f236:docs/modernization/baseline.md
git show 9e8f236:docs/modernization/sdk-projects.md
```

That revision also contains the original rendering, database, integration and
snapshot verification reports. Dated ADR evidence links point to those historical
files when their original checkpoint context matters.
