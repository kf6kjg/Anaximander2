# 0025. Keep processed asset data in private atomic region files

- Status: Accepted
- Date: 2026-11-17
- Recorded: 2026-11-17
- Kind: Change
- Implementation: Brief 01 durable store; checks and review tracked separately
- Supersedes: None; adds a derived-data boundary alongside 0017
- Superseded by: None

## Context

Every startup re-renders the grid. An in-memory LRU avoids repeat work only
within that process. Immutable texture summaries and later mesh/sculpt processing
can survive restarts without giving cache files authority over output or estate
membership. The owner selected one file per region and a managed flat sorted
table, rather than a shared LMDB store. Region data must never become publicly
served tile content.

## Decision

Add optional Folders.ProcessedDataPath, blank by default. Resolve full paths and
existing symlink components and reject overlap in either direction with
MapTilePath or raw asset storage. Failure to open its lifetime exclusive lock
logs a warning and disables durable reuse. Retain the empty lock file after
release to prevent unlink/recreate ownership races. Release after render/cache
operations and native resources drain, alongside the output lease.

Store one GUID-named region file containing a sorted (kind, asset UUID) index and
value blobs. Verify magic, format version, processor version, region identity,
lengths, offsets, uniqueness and whole-content SHA-256 before trusting any entry.
Enforce file/entry/count bounds before allocating. Any invalid file is ignored
as a whole. Cache failures warn and recompute; they never invalidate a tile.

A calling render owns a scope of loaded and used processed values. Only
successfully awaited asset results enter its used set. Misses, corrupt assets,
fallbacks and late completions cannot register successful values. After the
public region image and lookup have finished, write exactly the used set to a
unique same-directory temporary file, flush and atomically replace. Disposing a
failed or cancelled scope never commits. This is per-file atomicity, with no
transaction promised between tiles, zoom trees and processed data.

Remove GUID-named region files only under the database authoritative cleanup
lease after successful render/zoom work. Retain offline membership. Never infer
membership from cache files. Keep unrelated files and other cache namespaces.

## Consequences

Shared assets duplicate on disk across regions but remain shared by asset ID in
the process LRU. Whole-file reads/writes fit region-sized derived data and avoid
native dependencies, transactions and lock files per region. Stale entries vanish
on the next successful region render. Deleting the directory costs processing
only. Algorithm/summary changes bump the processor version and recompute.
Containers should mount a separate private volume, never serve it via a webserver.

## Evidence

- [Store implementation](../../Source/Anaximander/ProcessedData),
  [render scope](../../Source/Anaximander/Texture/TextureCache.Region.cs),
  [configuration validation](../../Source/Anaximander/ConfigurationValidation.cs).
- [Format and lifetime tests](../../Source/UnitTests/Rendering/ProcessedStoreTests.cs),
  [private path tests](../../Source/UnitTests/Configuration/ProcessedPathTests.cs),
  and [execution evidence](../execution/brief-01.md).
