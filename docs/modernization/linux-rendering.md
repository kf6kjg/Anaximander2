# Linux assets and rendering (brief 04)

The production OBB/terrain/zoom pipeline now uses SkiaSharp/CoreJ2K and the
verified Chattel 3 snapshot. No GDI+, libgdiplus, pinned pixel buffer, CSJ2K
registration or callback/AutoResetEvent texture read remains. System.Drawing
Color/Point value types remain; System.Drawing.Common is absent from the graph.
This port retains the terrain and OBB algorithm. Full database/HTTP/process ports
remain separate work; a rendering smoke is not a successful server startup.

## Ownership, failures and deadlines

The renderer consumes only average texture colors. TextureCache shares one
in-flight task per ID and retains at most 4096 decoded color summaries in LRU
order. Decoded SKBitmaps are immediately disposed; no cached native bitmap lease
can outlive an eviction. Up to four decodes run concurrently by default. Misses,
corrupt assets and per-caller fallback colors are never memoized under a real ID.
A missing asset can be found later. Zero IDs return the caller's fallback.

Chattel's Task-returning overload preserves local folder-tree reads and serial
parallel upstream groups. Reads use SkipWrite: late shared transport results
cannot write after application cancellation. Only tracked, successfully decoded
results may be persisted to the unchanged .pbasset folder-tree layout. Existing
immutable files are not rewritten. Cache shutdown cancels and drains tracked work.

A true miss uses the existing terrain fallback or white prim texture. Corrupt or
unsupported image data logs a decode warning and uses the same fallback without
caching it. Upstream errors/timeouts abort the tile and retain its prior complete
output. Cancellation propagates through asset waits, terrain columns, prims,
zoom traversal and pre-publication checks. Caller cancellation does not poison a
shared read needed by another caller. JPEG 2000 codestream/JP2 and JPEG signatures
are checked before AssetTools decoding; unsupported TGA stays a retryable decode
failure, rather than a silently cached color.

Optional current INI settings (their TOML transition belongs to brief 07):

| Section / setting | Default | Meaning |
| --- | --- | --- |
| AssetsRead / ReadTimeoutSeconds | 60 | Shared texture read/decode budget |
| AssetsRead / ReadGroupTimeoutSeconds | 30 | Chattel deadline for each parallel upstream group |
| AssetsRead / DecodedColorCacheEntries | 4096 | Maximum retained decoded colors |
| AssetsRead / MaxConcurrentTextureDecodes | 4 | Maximum concurrent native decode operations |
| MapTileInfo / RenderTimeoutSeconds | 120 | Cancellation budget propagated through a render |

Values must be positive. Existing synchronous codec/local disk calls cannot be
interrupted midway; cancellation is checked before/after and shutdown drains
accepted work. Database I/O still needs the cancellation port in 05. WHIP cannot
abort every accepted transport request, so connectors remain alive until process
exit; their late reads have no write authority. Main's native-resource disposal
and update/write drain wiring is manually reviewed; complete hosted shutdown
needs 06–08. The named IPC handle is still a 07 portability concern.

## PNG raw-cache migration and atomic output

[ADR 0017](../adr/0017-skia-ownership-and-png-zoom-caches.md) supersedes only the
old TIFF intermediate choice. The selected Skia API has no TIFF encoder.
New server caches live in `raw/png-v1/<PixelScale>/<zoom>-<x>-<y>.png`, with PNG
signature and twice-PixelScale dimensions checked on load. Old `raw/*.tiff`
files are never read, renamed, converted or deleted by this migration. Public
JPEG/PNG filenames and by_uuid X,Y text remain unchanged.

A missing/corrupt required raw cache triggers rebuilding all known zoom trees
from existing public base tiles. This preserves unmodified distant children even
on the first partial update after migration. A base tile that cannot be loaded
aborts its composition instead of replacing good public output with ocean. A
cache lost after preload aborts that update; retry preloads and reconstructs it.
Raw-cache presence never authorizes public cleanup. Membership-driven cleanup
still requires the authoritative DB work in 05.

Safe regeneration: run a full batch to regenerate base tiles and zoom trees, or
let the next server preload reconstruct zoom trees from existing base tiles.
Changing PixelScale selects a new cache directory and likewise reconstructs it.
No owner-data sweep is required. Retained TIFFs permit historical inspection;
rollback to an older binary requires a full rebuild because those TIFFs may be
stale. Failed image encodes/copies/renames propagate instead of being logged as
successful writes.

Images, raw caches, placeholder copies and UUID files use unique, same-directory
operation-owned temporary files followed by flush/atomic replacement. Failure or
cancellation before replacement retains the previous file. Cleanup removes only
the exact temporary path created by that operation. Each file is atomic; image
and UUID lookup are not a multi-file transaction. The public image commits first.
An already-open reader can finish reading its old complete inode.

## Verification and visual review

Select the snapshot as in [the bridge documentation](halcyon-libraries.md):

```sh
export HalcyonLibraryRoot=/absolute/path/to/verified-snapshot
export HalcyonSnapshotId=EXPECTED_MANIFEST_ID
export ANAX_RENDER_REVIEW_DIR="$PWD/artifacts/brief04-review"
mise run build
mise run build-release
mise run test-rendering -- -c Release
python3 scripts/render-review.py "$ANAX_RENDER_REVIEW_DIR"
```

Brief 04 executed with captured-02 ID
`14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9`
and SDK 11.0.100. Debug/Release solution builds pass. All **23 rendering tests
pass**, with none skipped. Four original Prim tests also pass; five original
Nancy tests still fail at startup, owned by 06. They remain enabled.

Tests cover actual AssetTools JPEG/JP2 decoding and average channels, shared reads,
cancelled waiters, misses/corruption/retry, deadlines/late responses, cache bounds,
real Chattel local storage and serial/parallel first-success behavior. Pixel/output
checks exercise the production terrain/OBB path, independently calculated linked
prim corners, north-up water/zoom orientation, source-over alpha, HSV interpolation,
linear sampling, complete old/new concurrent reads, failure/cancellation retention,
PNG round trips and cache reconstruction/untouched siblings.

The generated review directory contains index.html, comparisons.json, memory.json,
native images, independent references, enlarged prim crops and a difference image.
Current comparisons: JP2 and JPEG fixture decode max channel delta **0** versus
Pillow references; water overlay and all raw quadrant pixels match exactly.
The Pillow polygon reference differs at **10 boundary pixels** from Skia. This is
a rasterizer-coverage difference; world vertices agree within 0.00002 and sampled
interior colors agree exactly. Fixture corner order is --,-+,++,+-; tests map it
to the retained renderer winding --,+-,++,-+. No legacy render was captured in 01,
so these comparisons do not claim a measured GDI+ visual equivalence.

Tolerances: exact opaque/flat colors, water source-over and lossless raw pixels;
2 channel levels allowed for JPEG fixture decoder differences; 3 for newly encoded
flat JPEG at explicit quality 75; 1 for independent bilinear-weight samples.
Polygon boundaries and resampling seams can differ from other rasterizers. PNG
public dimensions/names and JPEG/PNG format selection are tested.

The Release resource workload runs 100 warm-up renders then three 100-render
batches at 256×256, rotating 64 JP2 IDs through a 16-color cache. Every iteration
renders terrain/prim, writes PNG, composes a 512×512 parent, writes/reads its raw
PNG and resizes it, with explicit disposal. At post-batch collections, measured
process-private bytes were **216371200, 219189248, 219160576, 219238400**. The final
three samples span 77824 bytes after the initial warm-up/JIT growth; memory settled
rather than growing with each batch. All 400 decodes complete with no pending cache
entries and at most 16 retained colors. Total workload ~50.1 seconds; raw PNG
write/read averaged ~9.88 ms, and the final mostly-flat raw PNG was 2268 bytes.
These are Linux x64 measurements for this synthetic workload, not universal memory
or throughput limits and not an assertion of an arbitrary zero RSS delta.

For independent published execution:

```sh
mise exec -- dotnet publish tests/Rendering.Smoke -c Release -r linux-x64 \
  --self-contained false -o /tmp/anax-render-smoke
mise exec -- dotnet /tmp/anax-render-smoke/Rendering.Smoke.dll
```

The smoke references the actual application and shares only fixture construction
code with tests. It needs no NUnit test host or external DB/WHIP service. Published
execution passed real Chattel persistence/task reads, all 64 JP2 pixels, terrain
plus rotated linked prim, PNG output and all 256 raw quadrant pixels. Linux native
Skia and staged notices/provenance are retained. A plain NUnit `dotnet publish`
omits its test host; an attempted published VSTest run was explicitly aborted,
not reported successful. The standalone smoke supplies the publish execution proof.
