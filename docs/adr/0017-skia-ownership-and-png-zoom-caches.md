# 0017. Bound decoded colors and version lossless PNG zoom caches

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: see execution evidence in the rendering documentation
- Supersedes: [0005](0005-coordinate-tiles-and-zoom-hierarchy.md), **only its internal TIFF cache choice**; [0015](0015-lossless-raw-cache-migration.md), evaluation concluded
- Superseded by: [0027](0027-area-averaged-texture-mips.md), only the single-color decoded summary; PNG zoom caches and ownership rules remain in force. Extended by [0100](0100-draw-only-the-regions-that-changed.md): batch runs keep the zoom caches too

## Context

The OBB and terrain code only consumes Texture.AverageColor. No production caller
uses the retained decoded Image. Keeping native images would need bitmap leases
and eviction coordination for information this renderer never uses. Average color
calculation must still decode real JPEG 2000/JPEG pixels.

The selected SkiaSharp 3.119.4 API has no TIFF encoder format. Adding a separate
TIFF codec solely for rebuildable zoom intermediates expands the native/dependency
boundary. Public JPEG/PNG files and by_uuid lookup text are separate contracts.
Raw-cache misses must not erase unmodified quadrants during partial updates.

## Decision

Retain the OBB renderer and cache the immutable decoded average color with an
application-owned LRU, default 4096 entries. Decode each in-flight ID once and
immediately dispose the AssetTools caller-owned SKBitmap. There are no retained
native texture images to lease or evict. At most four decodes run concurrently by
default. Misses, fallback colors and decode failures are not cached. A miss can
be found later, and a corrupt texture uses the existing terrain/prim fallback
without poisoning that ID. Unsupported/corrupt signatures fail before codec entry.
Transport failures and timeouts abort the tile; they are not asset misses.

Use Chattel's task overload with SkipWrite. The tracked cache operation persists
only accepted successfully decoded results to the same local folder-tree storage,
checking cancellation first. Each shared operation has a default 60-second
read/decode deadline; each render has a default 120-second cancellation budget.
Caller cancellation cancels that wait, independently of other waiters. Cache
shutdown cancels and drains its tracked operations before releasing ownership.
Codec/local disk calls already running are synchronous and cannot be interrupted;
check their cancellation before and after, then drain before shutdown completes.
Chattel may continue transport reads after cancellation; SkipWrite prevents their
late results from writing local cache files. Keep WHIP connectors alive until
process exit because the legacy transport cannot abort every accepted request.
The process update/write scopes drain before renderer/cache disposal. Completing
portable hosting, DB cancellation and scheduling still belongs to 05–07.

Use Skia-owned BGRA8888 premultiplied tile buffers, disposed by each render/tree
scope. Paints, paths, encoded data and loaded/resized images also have explicit
scopes. Preserve world/image conversion, OBB face order/winding/filtering, HSV
terrain logic, opaque prim tint multiplication and source-copy polygon drawing.
Use linear image sampling, source-over overlays and north-up zoom quadrants.

Store new full-resolution raw zoom images as lossless PNG at
`raw/png-v1/<PixelScale>/<zoom>-<x>-<y>.png`. Verify PNG signature and expected
2×PixelScale dimensions. Never probe, reinterpret, rename or delete old TIFFs.
PixelScale changes select a different cache namespace. No TIFF reader is added.
If any required versioned raw cache is missing/corrupt when preloading a partial
update, rebuild all known zoom trees from their existing public base tiles. That
preserves distant siblings. A missing/corrupt base tile aborts affected composition
and retains the last public parent. A cache disappearing after preload likewise
aborts the partial update; retry rechecks and reconstructs it. Missing raw files
never authorize public-tile deletion. Authoritative grid-membership cleanup is a
separate database decision in 0011, not inferred from cache presence.

Write images, placeholder copies and UUID lookup files through operation-owned,
same-directory temporary files, flush and atomically rename over the destination.
Failure/cancellation before rename leaves the prior file. Clean only the exact
temporary path created by that operation. Each file is atomic; image and lookup
are not a multi-file transaction. Commit the public image before its lookup.
Keep public names, dimensions and JPEG/PNG selection; JPEG quality is explicitly
75, matching the legacy default intent, with documented encoder tolerances.

## Consequences

This bounds retained texture memory without changing what the renderer computes.
A later renderer that actually samples texture images needs a separately tested
ownership/cache decision. Native memory still exists during decode/render and
must be measured after warm-up. PNG reconstruction needs one full zoom pass on
first use or cache loss; public base tile names and grid persistence are unchanged.
Rollback may reuse retained TIFFs with an older binary, but those TIFFs can be
stale after newer renders; a full legacy rebuild is required for current output.

There is no claim of byte-identical JPEG or identical polygon edge coverage to
GDI+. Compare geometry exactly within float precision, interior/flat pixels exactly,
alpha at documented rounding and JPEG/resampling at documented tolerances.

## Evidence

- [Texture summary](../../Source/Anaximander/Texture/Texture.cs),
  [cache](../../Source/Anaximander/Texture/TextureCache.cs),
  [renderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
  [atomic output](../../Source/Anaximander/FileIO/AtomicFile.cs) and
  [zoom generator](../../Source/Anaximander/TileZooming/SuperTileGenerator.cs).
- [Rendering tests](../../Source/UnitTests/Rendering/TextureTests.cs),
  [pixel tests](../../Source/UnitTests/Rendering/PixelTests.cs),
  [output/cache tests](../../Source/UnitTests/Rendering/OutputTests.cs).
- [Operator and verification notes](https://github.com/kf6kjg/Anaximander2/blob/9e8f2363127a409538ed9a7bce4eeb95db6afd2e/docs/modernization/linux-rendering.md) record
  commands, actual results, resource measurements and review artifacts.
