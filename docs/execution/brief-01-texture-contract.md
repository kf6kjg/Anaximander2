# Brief 01 texture processing contract

Prepared by coordinator for the step 3/4 streak. This records interfaces and
acceptance intent; tests/review in the execution record establish completion.

- Retain immutable managed texture data only; dispose decoded SKBitmap immediately.
  AverageColor is alpha-weighted straight RGB plus area-mean alpha; OpaqueShare
  is fraction of original source pixels alpha>=250. Every original source pixel
  contributes, including non-power-of-two image sizes and partially covered cells.
- Build levels from 1x1 to a maximum32 on either axis, retaining source aspect
  where practical. Never use reduced JPEG2000 reconstruction because source
  inspection did not establish exact low-pass/area-mean equivalence. Decode once
  at full resolution per successful processing operation. Bound compressed bytes,
  dimensions/pixels and decode concurrency; never allocate from unchecked headers.
- Prefer a single area-weighted accumulation into the finest grid followed by
  sums of unrounded weights to smaller levels, to avoid repeated full-image scans
  and rounding drift. Color weights use premultiplied channels; invisible RGB
  never contributes. Quantize only when publishing immutable levels. Validate
  every persisted level dimension/length/channel/coverage before accepting a file.
- Shared UV contract: geometry is normalized local, triangles outward CCW and
  Face is the TE ordinal. Document whether V is image-row or bottom-origin.
  Apply effective TE repeats (including negative), offsets, centered rotation,
  tint and alpha; planar mapping must use local positions/normals and prim scale
  according to pinned viewer/source semantics. Choose a mip no finer than target
  pixel density after transformation; highly repeated/anisotropic faces may
  deliberately use a coarser level. Never sparse-sample source pixels in place
  of area reduction. Fully transparent sampled texels contribute no fragment.
- SurfaceRasterizer may accept per-triangle UV/sample state, but keep fixed
  color path for invariant fixtures. Both opaque and alpha passes must agree
  on sampled alpha. Interpolate depth and UV at the same covered pixel center;
  keep top-left edge ownership and deterministic equal-depth ordering. Sampling
  and mip selection must be bounded/cancellable without per-pixel asset reads.
- Bump TextureCache.ProcessorVersion when summary bytes grow. Store exactly
  used successful summaries through the existing render scope; do not store
  fallback/miss/decode failure. Restart reuse and corrupt/wrong-version degradation
  must cover mip payloads. Preserve png-v1 (its format/meaning did not change).
- Future alpha masks cannot be reconstructed from averaged alpha. Step 5 must
  preserve source-texel cutoff coverage, e.g. separately process and cache an
  area-averaged masked variant keyed by immutable asset+cutoff parameters. A mask
  variant can be decoded/processed once per variant; never treat average alpha as
  threshold coverage. Keep a bounded variant cache and distinguish its persistent
  key/version from ordinary color summaries. Conservative combined face-alpha
  semantics and unknown/malformed material omission remain required.
- Sculpt geometry must consume decoded coordinate RGB with sculpt-specific
  integer sampling/wrapping/poles, not color mips or alpha premultiplication.
  Preserve raw RGB even under alpha0 and prove orientation with asymmetric probes.

Fixtures are reproducible CC0 inputs under tests/fixtures/brief01 with pinned
source/manifest/expected values: fence7/16 coverage, hidden-picture every4x4 block
RGB128, repeated asymmetric colors, alpha0 RGB, mask128 coverage1/2 distinct from
mean alpha111.75/255; sculpt topology/mirror/invert probes; high-LOD mesh and
material protobuf inputs. Native production decode and parser tests are still
required. Root owns project fixture-copy wiring, ADRs, shared lifecycle and the
execution record; assign each implementation path one writer at a time.

## Decode investigation follow-up

> Superseded in part: review03a showed CoreJ2K conceals truncation and does not bound coding metadata,
> so the production decoder is native OpenJPEG 2.5.4 (ADR 0027). The CoreJ2K notes below are history.

Before implementation, read `brief-01-decode-evidence.md` when available. The
pinned CoreJ2K source exposes DecoderLimits/cancellation/per-decode thread bounds.
Its Skia facade's pooled-buffer lifetime is suspect: InterleavedImage.As<SKBitmap>
returns an array to the shared pool while SKBitmapImage still pins it. The
planned safe route is direct bounded full-resolution J2kImage decoding into
caller-owned component/RGBA data, with deterministic InterleavedImage disposal;
JPEG can use bounded Skia decode. The researcher is probing actual pinned DLLs,
including alpha-zero RGB preservation and concurrent pooled-buffer aliasing.
Do not modify Halcyon or trust facade Copy to eliminate an underlying race.
