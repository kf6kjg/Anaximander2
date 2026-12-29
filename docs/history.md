# History

For anyone who wonders where Anaximander comes from, or looks for a document that is gone.

This program is called Anaximander. Its repository and container image are named Anaximander2, to tell them from the first one:

- **The first Anaximander**, an [archived repository](https://github.com/kf6kjg/Anaximander), came first.
- **2016.** Anaximander2 began as a program that reads a Halcyon grid's databases directly, draws tiles named by coordinates and accepts notifications of
  changes.
- **2017.** Batch mode and server mode were separated, so that a listener is optional. Zoomed-out tiles were made from uncompressed copies, so that updating one part
  left the rest untouched. Those copies are lossless PNG today ([ADR 0017](adr/0017-skia-ownership-and-png-zoom-caches.md)).
- **2019.** Region databases on the same host as the core database were routed correctly. They keep an account and a schema of their own.
- **3.0, 2026.** The program moved to .NET 11: from Mono, GDI+, MySql.Data and Nancy to SkiaSharp and CoreJ2K, MySqlConnector and Kestrel. It got TOML
  settings, a clean stop, safe cleanup, tests against real servers, and releases from GitHub Actions in place of AppVeyor.
- **3.1** adds the 3D map and draws only the regions that changed.

The renderer grew out of an earlier one that drew each object as a box. It now draws the objects' real shapes with their textures, light and shadows; see
[rendering](rendering.md). The branches `realrender` and `dotnet5` were experiments that were not continued.

Halcyon is a separate project, with its own repository.

## Old documents

The project's old wiki describes versions on Mono, with INI and `exe.config` files. Use the [current documentation](README.md) instead.

Reports from the move to .NET 11 are kept in Git, not here. For example:

```sh
git show 9e8f236:docs/modernization/baseline.md
git show 9e8f236:docs/modernization/sdk-projects.md
```

That commit also has the first reports on drawing, databases, integration tests and library packages. Older architecture decisions refer to them.
