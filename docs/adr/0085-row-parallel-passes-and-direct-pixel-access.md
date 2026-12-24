# 0085. Row-parallel per-pixel passes, parallel ancestor composition and direct pixel access

- Status: Accepted
- Date: 2026-12-19
- Recorded: 2026-12-19
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner 2026-12-19, the three items as one upgrade. `Source/Anaximander/Texture/PixelAccess.cs` (the
  helper), `Source/Anaximander/Renderers/RenderParallelism.cs` (the bound, rows, bands), `Renderers/OBBRenderer/OBBRenderer.cs` (terrain passes,
  grading, drape bed), `Renderers/SurfaceRasterizer.cs` (row bands, height field), `Environment/WaterSurface.cs`, `PixelEnvironment.cs`,
  `Haze.cs`, `OceanRing.cs`, `FileIO/RegionTilesetOutput.cs` (`ComposeLevel`, the water picture copy, `MeanColour`), `Texture/Texture.cs`,
  `FileIO/OceanRingOutput.cs` and `Program.cs` (`RenderParallelism.Share`; `RenderParallelism.Configure`). Tests: `Source/UnitTests/Rendering/PixelAccessTests.cs` (exhaustive equivalence with Skia, the
  call-site guard), `RowParallelTests.cs` (byte identity at degrees 1, 2 and the processor count), `ParallelCompositionTests.cs` (serial and
  parallel commits identical, two identical parents at once, failure and cancellation drained), with every existing golden unchanged. Verified on
  the development grid against a disposable render of 92bdc36b (Evidence)
- Supersedes: None
- Superseded by: None

## Context

A render spent much of its time in work that does not need one thread or one pixel call at a time. Three costs stood out in profiles of the
development grid at 1024 px with 3D on:

- **Per-pixel Skia calls.** `SKBitmap.SetPixel` builds a canvas and a paint for every call and takes SkiaSharp's global handle-dictionary write
  lock, so every concurrent region render queued behind every other on one lock; `GetPixel` is cheaper but still a native call per pixel. The
  terrain passes, the water surface, display, haze, the ocean tiles, the drape bed and the 3D water picture all went pixel by pixel through them.
- **Serial per-pixel passes inside a render.** Region renders run in parallel (`Startup.MaxParallelism`), but a grid has few regions and one
  large region keeps one core busy while the others idle at the end of a run.
- **Serial 3D ancestor composition.** Every zoom level's parents were composed one after another, though each reads only the finished level
  below and writes only its own content-named files.

Every output byte must stay as it was: the 2D tiles, the ring and far ocean tiles, every 3D file name and byte. The ownership, cancellation and
atomic-output rules of [ADR 0017](0017-skia-ownership-and-png-zoom-caches.md), [0018](0018-update-queue-and-output-lease.md) and
[0058](0058-terrain-and-water-3d-tiles.md) stay as they are.

## Decision

**Direct pixel access.** Pixels are read and written through the bitmap's own memory (`PixelAccess`), one row span at a time, with the exact
arithmetic Skia uses, measured for every channel and alpha pair:

- reads: `Bgra8888` and `Rgba8888`, premultiplied, unpremultiplied and opaque. A premultiplied read un-premultiplies as Skia's
  `SkUnPreMultiply` does (`scale[a] = ((255 << 24) + a / 2) / a`, each channel `(scale * c + 2^23) >> 24`, 0 at alpha 0); the others are the bytes.
- writes: `Bgra8888` and `Rgba8888` premultiplied only, each channel `(c * a + 127) / 255` as `SetPixel` stores it. Skia's `SetPixel` on an
  unpremultiplied or opaque bitmap does not store the raw bytes, so those are refused rather than guessed.
- a span never outlives its bitmap or crosses an `await`; the writer calls `NotifyPixelsChanged` after its writes. Skia images are still disposed
  deterministically (ADR 0017).

No production code calls `SetPixel`. `GetPixel` is kept in one place, `Texture.FromBitmap`, for a colour type the helper does not read. A
source-scanning test holds both rules.

**Row-parallel per-pixel passes.** A pass whose every pixel is computed from inputs the pass does not change runs its rows (or contiguous bands
of rows, each with its own scratch) in parallel. The pass's output is then the same at any degree. Each pass was audited for shared state before
it was split (Evidence); one with order-dependent state is split only around that state:

- the classic terrain's HSV palette moves a palette entry's hue by 360 degrees as it interpolates, and that persists, so the land colours are
  replayed serially in the original column-major order after a parallel pass has computed each pixel's band and ratio (5 bytes a pixel of
  scratch); water pixels are written in the parallel pass;
- the rasterizer splits by bands of rows: a row's result does not depend on the order its triangles are visited (the opaque fragment is the
  greatest by depth then submission order, the translucent layers are sorted by the same unique order); the water-surface mask's dictionary is
  written under a lock;
- triangle submission, the shadow height-field sweep and the 3D water picture's nearest-texel search stay serial.

**Parallel ancestor composition.** A zoom level's parents that need recomposing are composed at once, each from the finished level below,
changing nothing shared, then merged serially in the existing `OrderBy` order: the tree, the names, the counts and the index are a serial run's.
Two parents never write the same file: every name carries its node key (`{zoom}-{x}-{y}-...`), and `AtomicFile` writes each through its own
unique temporary and an atomic rename. A parent that meets a child it cannot read (rebuild or drop, which change shared state) is left to the
serial merge; a later parent whose edge ring lost a region to such a drop is composed again serially. A composition that fails cancels the
level's other compositions; every started one finishes before the first failure in parent order (or the caller's cancellation) is rethrown, so the
output lease (ADR 0018) and the files are released only after the work drains. Parent structure bakes keep their own two-slot bound
(`RegionStructureBaker.Slots`) and deadline.

**Bounds.** Rows, bands and compositions run on the shared thread pool (no thread of their own), at most `Startup.MaxParallelism` at a time when
it is positive, else the processor count. The items of an outer parallel loop (region renders, ocean ring tiles) share that bound: while `k`
of them run, a split pass uses `bound / k` workers (at least 1), so a full grid keeps one level of parallelism and the last regions of a run
split over every core. Cancellation is checked per row, band or composition. A failure is rethrown as itself, not wrapped,
after every started row has finished. Splitting rows adds only per-worker scratch (a few row-sized lists in the rasterizer), never a second copy
of a tile; the memory guidance in `docs/rendering.md` gives the measured peak.

## Consequences

- Faster renders on many-core hosts with byte-identical output; the speedup on the development grid is in the Evidence.
- Nested parallelism: a host rendering many regions at once now also splits each region's passes. Both share the pool and the one bound (the
  passes divide it among the renders running), so the busy workers stay near the bound, and `Startup.MaxParallelism` now also bounds the work
  inside a render. With no outer items running (a single update in server mode) a render splits over the whole bound.
- In short runs the per-pixel kernels, now entered once per row or band rather than inside one long serial loop, can stay at the JIT's tier 0
  for the run's first seconds; the 256 px run's ocean ring is slower for it (Evidence), the run as a whole still faster.
- The classic terrain holds 5 bytes a pixel more while it is drawn (80 MiB at 4096 px).
- A composition ahead that is invalidated by a serial drop leaves its content-named files unreferenced; the normal retention cleanup removes them.
- Log lines from compositions at one level may interleave.
- Amendment 2026-12-19 (review of the change): structure-bake deadlines (`StructureDeadline`) are now likelier to be hit in a parallel run, because
  sibling compositions and row-split passes compete for the CPU; that timing dependence existed before. Also from the review: a drop found inside
  the serial rebuild of a damaged carried-over child is now reported to the level's later parents (it was not, so a later parent composed ahead could
  differ from a serial run); and `SKBitmap.Copy()` is replaced by `PixelAccess.Copy` (a pixel copy honouring `RowBytes`, byte-identical for the
  premultiplied and opaque bitmaps the renderer holds), since Skia's copy never disposes the `SKShader` it makes (ADR 0017), and the source-scanning
  test bans it.
- Alternatives not taken: a parallel classic palette (it changes bytes); a per-region thread (the pool already bounds the work); a copy of the
  tile per worker (it multiplies memory).

## Evidence

**Skia's arithmetic.** Probed on SkiaSharp 3.119.4 for all 65,536 channel and alpha pairs, `Bgra8888` and `Rgba8888`: the write and read
formulas above match `SetPixel` and `GetPixel` exactly, a channel above its alpha included; `PixelAccessTests` re-checks every pair on every
supported colour and alpha type and pins the call-site rule.

**Per-pass audit** (what each split pass shares):

| Pass | Shared state | Result |
| --- | --- | --- |
| Viewer terrain | read-only terrain, detail mips, environment | split by rows |
| Classic terrain | the palette's hue state (`HSV.InterpolateHSV` changes its receiver) | split around it: serial land replay in column order |
| `GradeTerrain` | looks, shadows and lights immutable; `LightGrade.Pbr` `LazyInitializer`; `PbrCone`, `PbrBrdfTable` `Lazy` (execution and publication); shadow tracers' `[ThreadStatic]` scratch; `SourceIndex.CastMip` an idempotent volatile publication | split by rows |
| Rasterizer `Draw`, `CompositeRow`, `BuildHeightField` | triangles and samplers read-only; per-band active list and rows; the water mask's `Above` dictionary | banded; `Above` under a lock |
| Water surface | the scratch copy, then reads of the scratch, mask and surfaces | two split phases |
| Display, haze | tables immutable; the display steps built before the loop | split by rows |
| Drape bed | `Submerged` and `LitBed` read-only | split by rows |
| Ocean far and ring tiles | pure per pixel; the far cache outside the loop | banded |
| Kept serial | triangle submission, the height-shadow sweep, the 3D water picture's search and copy, `MeanColour`, the overlay scaling, `Texture.FromBitmap`, the ocean copy | unchanged order |

The `Volatile` timing diagnostics are written once per pass, outside the pixel loops.

**Output.** The development grid (15 regions), each run on a fresh disposable folder, the parent commit 92bdc36b published from a clean export
and this change run back to back on the same 32-thread machine (the grid's Docker simulators and the owner's `dotnet watch` idle beside them):
256 px with 3D off, two pairs, 202 files each, every byte identical; 1024 px with 3D, 336 files (2D, ring, 3D contents and `tileset.json`).
The first 1024 px pair differed in one region (1001,1000: a 50 x 50 px block of its 2D tile, its 3D tile and structure, and their ancestors),
but two runs of 92bdc36b alone differed the same way and two runs of this change did not; the rerun pair was identical in every byte. Unit
tests: every existing golden unchanged; `RowParallelTests` (degrees 1, 2 and 32), `ParallelCompositionTests`.

**Timings** (`/usr/bin/time -v`; phases from the log):

| Run | Wall | User CPU | Peak RSS | Region tiles | Ocean ring | 3D ancestors | Zoom tiles and 3D phase |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 1024 px with 3D, 92bdc36b | 191.4 s | 634 s | 2,122 MiB | 135.2 s | 1.5 s | 47.8 s | 53.9 s |
| 1024 px with 3D, this change | 65.9 s | 265 s | 2,287 MiB | 52.3 s | 1.7 s | 4.8 s | 11.0 s |
| 256 px, 3D off, 92bdc36b | 8.6 s | 62 to 68 s | 489 to 508 MiB | 6.5 to 6.6 s | 0.8 to 0.9 s | n/a | 0.3 s |
| 256 px, 3D off, this change | 6.2 to 7.3 s | 78 to 102 s | 445 to 575 MiB | 3.2 to 3.6 s | 1.8 to 2.4 s | n/a | 0.3 s |

2.9 times faster at 1024 px (the first pair: 208.2 s to 66.9 s, peak RSS 2,100 to 1,977 MiB). At 256 px the run is short enough that the JIT's
tiering decides the ocean ring's time: its kernels stay at tier 0 for the run's first seconds while new methods keep being compiled (with
`DOTNET_TC_CallCountingDelayMs=0` the same build takes 5.1 s, the ring 0.9 s); the serial parent happened to give them a quiet moment.

**Profile** (EventPipe sample profiler, 1024 px with 3D, this change; shares of busy samples): region structure bakes 26 % (`ShadowTracer.VoxelsBlock`
8.5 % self), `GradeTerrain` 21 %, the finalizer thread 20 % (`Gen2GcCallback.Finalize` 7.3 % self, the array pools' trimming; `SKShader`
finalized, `SafeUnRef` 4.2 %), ocean ring tiles 14 %, plant shadows 5.2 %, drape 4.4 %, parent composition 2.8 %, `PbrCone`'s table 2.2 %,
`PbrBrdfTable.Build` 0.9 %. `SetPixel` and the handle-dictionary lock no longer appear; the height-shadow sweep is 0.1 %.

**Follow-ups:** `Gen2GcCallback.Finalize` above 5 %; `SKShader` objects reaching the finalizer instead of being disposed (ADR 0017; the `Copy()` source is fixed, see the amendment); the
`PbrCone` and `PbrBrdfTable` tables built at every process start; the structure bakes, now the largest cost; tier-0 time in short runs
(ReadyToRun or a runtime setting, an owner decision). The run-to-run difference in region 1001,1000 is not a follow-up: a few of its
prims move under script control on the live grid, so each render reads them where they are at that moment (owner, 2026-12-20).
