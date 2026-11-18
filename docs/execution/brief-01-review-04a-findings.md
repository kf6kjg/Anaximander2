# Review 04a findings: ADR 0028 decoder rework

Reviewer: fresh-context, review only. Candidate: HEAD 4b08a7b + index + working tree as frozen
(effective files listed in the packet). Nothing in the repository was edited, built or run except
this file. All measurements used a scratch harness outside the repository that compiles verbatim
copies of `Jpeg2000Preflight.cs`, `CoreJ2kDecoder.cs` and `BoundedTextureDecoder.cs` against the
pinned `CoreJ2K` 2.4.1.108 package and SkiaSharp 3.119.4 (scratch root:
`/tmp/claude-1000/-home-kf6kjg-develop-dev-halcyon-Anaximander2/61b1df50-b444-41f7-9348-77676497ac4e/scratchpad/r04a`,
`h/` JPEG2000 harness, `j/` JPEG harness, `streams/` and `jpg/` inputs). Pillow 12.1.1 (OpenJPEG)
produced real encodes. The owner decision in ADR 0028 was not argued.

Verdict: no blocker. The 03a F1 requirement is met in the sense that matters (nothing I could build
exceeded the decode budget by more than a bounded constant factor, nothing looped, recursed or threw
outside the wrapper's conversions). One ADR-conformance gap (F1, JP2-wrapped truncation) and several
Low items (a cost model that is not a strict upper bound, memory under concurrency, logger noise).

## Findings

| # | Severity | Location | One line |
|---|----------|----------|----------|
| F1 | Medium | Texture/BoundedTextureDecoder.cs:124-138 (check at 135) | A truncated JP2-wrapped texture still fails ("JP2 box lies outside its parent"); only raw codestreams decode partially |
| F2 | Low | Texture/Jpeg2000Preflight.cs:59-67, 267-269 | Per-packet cost under-modelled (layers x one-block precincts): measured 1.16-1.25x the "work+sample" bound, 67 B per packet against 32 charged |
| F3 | Low | Texture/Jpeg2000Preflight.cs:148-151 | Unmodelled fixed 0.5-5 MB per decode when code-block shapes differ between components or tile headers |
| F4 | Low | Texture/TextureCache.cs:21,34; TextureCache.Sculpt.cs:15; ConfigurationValidation.cs:29 | Concurrent decode memory is ~1.0-1.45 GB for 6 slots of max-size RGBA, retained pooled arrays add ~64 MB per slot, and the slot count has no upper bound or guidance |
| F5 | Low | Texture/CoreJ2kDecoder.cs:28-37 (library logger) | CoreJ2K's process-global logger floods stderr: 12,000 lines / 660 KB from one 257 KB asset |
| F6 | Low (doc) | docs/adr/0028-decode-textures-as-stored.md:148 | Missing data decodes to mid-gray with alpha 128, not "dark"; semi-transparent RGBA damage feeds OpaqueShare |
| F7 | Info | docs/rendering.md:47, docs/delivery.md:29 | Stale wording only ("native decode operations"); no native decoder remains anywhere in source, build or publish plumbing |

### F1 (Medium): JP2-wrapped truncation is still a failure

- Requirement: ADR 0028 "decode whatever the stored bytes yield"; packet question 3 (partial decodes
  are successes). The ADR lists JP2 box structure under "unchanged bounds", but the Decision's
  intent (a cut stream is a success) is not met for wrapped files.
- Evidence (JPEG harness, asset type 0): Pillow lossless RGBA 300x200 JP2 (`rgba_plain.jp2`,
  225,562 bytes). Cut at 100%: OK. Cut at 50% and at 10%: `InvalidDataException: JP2 box lies outside
  its parent.` The same 50% cut with the `jp2c` Lbox patched to 0 (to end of file) decodes (300x200).
  `ReadBox` requires `size <= bytes.Length - origin` for every box including the final `jp2c`.
- Test gap: `TexturePartialDecodeTests` cuts only raw codestreams (`MultiLayerTile`,
  `SmallMultitile`, `HiddenPicture` after `IndexOf(SOC+SIZ)`); no JP2 file is cut.
- Practical weight: Second Life style grid textures are usually raw J2C, so this may be a rare path;
  but the repository's own fixtures are JP2 and the sculpt shape check
  (`TextureCache.Sculpt.cs` `HasSculptMapShape`) has the same rule.
- Suggested check: in `ReadBox` (or only for the `jp2c` box), when the declared size exceeds the
  remaining bytes, clamp to the end of the data (as `size == 0` already does); then add a test that
  cuts a JP2 at every length from the end of `jp2h` and asserts "decoded within bounds or
  `InvalidDataException`". If refusing is the owner's intent for wrapped files, say so in ADR 0028.

### F2 (Low): cost model is not a strict upper bound for many layers over one-block precincts

- Violated requirement: the comment at Jpeg2000Preflight.cs:57-58 and the test claim "every
  constant is at least the measured allocation on its stress streams"; question 1 (under-estimated
  stream).
- Evidence: Levels 0, precinct exponent 0 (1x1 precincts, one 1x1 block each), 32 layers, one
  component, packets visited (`Visiting`, the test's own generator). Allocation measured with
  `GC.GetTotalAllocatedBytes(true)` against `WorkBytes + SampleBytes`:
  - 120x120: 45.1 MB vs 37.6 MB (1.20); 140x140: 59.5 vs 51.2 (1.16); 150x150: 72.8 vs 58.7 (1.24).
    The 150x150 stream passes the default budget (metadata 56.9 MB < 64 MB). Peak RSS 108 MB.
  - Marginal cost per layer at 256x256 (65,536 precincts): 4.2-4.4 MB, i.e. about 67 bytes per
    (precinct x layer) packet. The model charges `BlockLayer = 32` per block per layer; with one block
    per precinct that is 32 B. Precincts that contain no blocks still produce packets and are charged
    nothing per layer.
  - Fuzz (about 18,000 generated streams: random valid headers with odd origins, COC/QCC, tile-header COD, absent
    tiles, random packet bytes, header mutations; `h/Program.cs fuzz`): 3-25% overshoot on cases above
    5 MB, excess up to about 3 MB; no case above 1.25x once allocation exceeded 10 MB.
- Impact: bounded. Allocation is cumulative (garbage), and the live peak stays inside the 192 MiB
  decode budget (largest accepted metadata stream measured at 108 MB RSS, the 4096x1024 RGBA stream
  at about 200 MB RSS including a 35 MB runtime baseline). It means `WorkBytes` is "approximately"
  not "at least" the allocation, and that a hostile stream can cost about 1.25x what Validate says.
- Suggested check: add a `CoreJ2kAllocationTests` shape `new Spec(120, 120, Components: 1, Levels: 0,
  Precincts: new byte[] {0}, Layers: 32)` and assert measured <= estimate; raise `BlockLayer` to about
  72 or add a per-packet term (precincts x layers x components x 48 B) and re-run the existing shapes
  to keep `EstimateIsNotLooseForSingleTileStreams` green.

### F3 (Low): fixed unmodelled allocation when code-block shapes differ

- Evidence: 2x13 image, 4 components, main COD 256x4 blocks, `COC` for component 3 with 4x1024:
  allocation 641 KB vs 133 KB bound (+0.5 MB). With COCs of 1024x4 and 4x1024: 2.23 MB vs 0.15 MB.
  Mutation fuzz reached +5.0 MB on a 103x3x2 image (estimate 348 KB). The extra does not grow with
  image size or tile count (224 tiles with the same COC: ratio 0.75, no excess; 1500x1500 4-component
  COC variants: ratio 0.64-0.65) and is the decoder's maximum-width x maximum-height scratch.
- Impact: at most a few MB per decode, tiny against 192 MiB. It makes small-image ratios look
  alarming in fuzz (ratio up to 15) without any budget consequence.
- Suggested check: add a constant (for example 8 MB) to `EstimateSamples`, or a test shape with
  mixed block sizes via COC so the claim in the comment is honest.

### F4 (Low): memory under concurrency, retention, and the unbounded slot count

- Evidence (harness, 4096x1024 RGBA stream accepted by the preflight; a 63 KB hostile stream with
  all blocks "included", 4 components, 32x32 blocks; estimate 180 MB):
  - one decode: 161 MB allocated, 1.4 s, about 200 MB RSS;
  - 6 parallel decodes (the 4 texture slots plus 2 sculpt slots): HWM 0.99 GB for one burst,
    1.44 GB when three rounds ran back to back before a GC (garbage lag);
  - after the burst and a full GC, 403 MB stayed live: `InterleavedImage` rents a 2^24-element
    `int[]` (64 MB) from `ArrayPool<int>.Shared` and the pool keeps one per slot until its trim
    runs; it dropped to 67 MB after about 25 s idle plus a GC. Real noise encodes at the 8 MiB limit
    (7.3 MB, rate 2.3, 4096x1024 RGBA) decode in about 2.1 s with the same footprint.
  - ADR/packet bound `MaxConcurrentTextureDecodes x 192 MiB` is a fair upper estimate for live
    memory, but nothing states it, and the slot count is only validated as positive
    (ConfigurationValidation.cs:29); `deploy/` has no memory limits; docs/rendering.md:47 describes
    the slot as a "native decode" limit.
- Sculpt slots (Texture/TextureCache.Sculpt.cs:15) are additive to the operator's slots (same
  concern raised in review 04b F3).
- Suggested check: document "about 250 MB per slot, six slots by default"; validate an upper bound
  on MaxConcurrentTextureDecodes or gate decodes on a shared byte budget keyed by `Estimate.Total`;
  consider `GC`-friendly disposal (already deterministic via `using`).

### F5 (Low): CoreJ2K's process-global logger

- Severity judgement: affects log hygiene only; it does not change decoder results, tests or HTTP
  output. `DotnetMsgLogger` is the default (CoreJ2K FacilityManager static constructor), minimum
  severity WARNING; WARNING and ERROR go to stderr, unstructured, no asset id, outside log4net,
  written synchronously (auto-flush) under a lock. The repository never touches `FacilityManager`
  or `DotnetMsgLogger.MinSeverity` (grep of `Source/`).
- Evidence: a 257 KB JPEG2000 with 4,000 `COM` markers of an unknown registration (allowed by
  `MaximumMarkers = 4096`, Jpeg2000Preflight.cs:48,164) decoded successfully and wrote 12,000 lines
  (660,000 bytes) to stderr. Damaged streams in fuzz print `[ERROR]: EndOfStreamException`,
  `Code-block length indicator is out of range`, `[WARNING]: EOC marker is missing`. Truncated real
  streams (rgba_tiles, layers, precincts, RGB at 90/50/20/5%) printed nothing. Only successes are
  memoized, so failing assets repeat the output on every request.
- Suggested check: set `CoreJ2K.Util.DotnetMsgLogger.MinSeverity` above ERROR, or assign a logger
  that forwards to log4net at Debug through `FacilityManager.DefaultMsgLogger`, once in
  `Program.cs`; add a test that decodes a COM-flooded stream and asserts nothing reaches
  `Console.Error`. This is output hygiene, not the strictness ADR 0028 rules out.

### F6 (Low, documentation): what "missing data" looks like

- ADR 0028 Consequences say missing data appears as dark or blurred regions. Measured (lossless RGBA
  and lossy noise, cut at 60/30/2%): undecoded samples reconstruct to mid-gray 128 in every channel,
  including alpha (1024x1024 lossless RGBA cut at 2%: mean alpha 128.2 and not one pixel at 255; the 4096x1024 lossy noise cut at 10%: mean alpha 128.1, 6 pixels opaque).
  A cut RGBA texture is therefore half transparent gray, which is below the 250 opaque threshold in
  `Texture` (OpaqueShare) and so can change visibility decisions under ADR 0024. This is consistent
  with "decode what is present" but the sentence should say gray at alpha 128, and the consequence
  for opaque shares should be known to the owner.
- Suggested check: one test that cuts a four-component lossless stream and records the alpha/OpaqueShare
  result so the behavior is a deliberate, visible contract.

### F7 (Info): stale wording

docs/rendering.md:47 ("Maximum concurrent native decode operations"), docs/delivery.md:29 ("native
compilation limits"; this refers to the WHIP server image in `docs/integration-tests.md`, unrelated to
the decoder). Coordinator-owned; listed for completeness. The index still holds the deleted native
files (status `AD`): the commit must stage their removal (`git add -A third-party/OpenJPEG eng
Source/Anaximander/Texture/OpenJpegDecoder.cs Source/UnitTests/Rendering/NativeCodecAvailabilityTests.cs
Source/UnitTests/Rendering/TextureTruncationSweepTests.cs`).

## Verification note on the claimed result

`artifacts/brief-01/verify/after-0028.trx`: 383 total, 383 executed, 383 passed, 0 failed, outcome
Completed, finish 2026-11-18 07:24:54. It includes the four `CoreJ2kAllocationTests` cases and the
partial-decode and abuse fixtures. Caveat: `Texture/TextureCache.Sculpt.cs` and
`UnitTests/Rendering/SculptRenderTests.cs` were modified after the trx finished (07:25:29), so the trx
does not cover their final text; the files in this review's scope (Texture/{CoreJ2kDecoder,
Jpeg2000Preflight,BoundedTextureDecoder,Texture,TextureCache*} other than Sculpt, and the listed test
files) are older than the trx.

## What I examined and found sound

1. Hostile input (question 1)
   - Fuzzed about 18,000 generated streams, roughly 10,000 of them accepted by the preflight (valid headers with random tile grids, odd image and tile origins,
     1-4 components, up to 32 layers, levels 0-8, block exponents 2-10, explicit precincts 1-15 per
     resolution, COC/QCC overrides per component, tile-header COD/QCD overrides, absent tiles, missing
     EOC; payloads either 0x80 packet-visiting bytes or random bytes; then 1-8 random byte mutations
     of the first 100-400 bytes or of the whole stream). Zero hangs (no case over 3 s), zero crashes,
     zero `OutOfMemoryException`, zero stack overflows. Exception types that escaped CoreJ2K were all
     ordinary `Exception` subclasses (`InvalidOperationException`, `CorruptedCodestreamException`,
     `ArgumentException`, `ArgumentOutOfRangeException`, `InvalidDataException`), which the wrapper
     converts; cancellation is `OperationCanceledException` and is never swallowed by CoreJ2K
     (`IsDamagedFileSymptom` lists only null/index/cast/div/overflow/key/type; `readTilePkts` wraps only
     `IOException`).
   - The recalibrated estimate rejects the 03a F1 bombs before CoreJ2K runs: one-sample-precinct,
     4x4-block x 32-layer, tile-header precinct override, absent-tile main-header coding. A tile COD
     in a tile header overrides a main `COC` in both the preflight (`Array.Fill`) and CoreJ2K
     (measured: allocation identical with and without the main COC).
   - Worst accepted stream found: 4096x1024 RGBA, 4 components, 32x32 blocks, 63 KB, 164-pass
     "included" blocks: 161 MB allocation, 1.4 s. Real 7.3 MB RGBA noise encodes: about 2.1 s, 164 MB.
     Lossless noise 4558 KB gray 4096x1024: 1.1 s. The 4x4/16x16-block variants are rejected by the
     metadata/decode budgets. A 63 KB stream costing 160-200 MB of RAM is inherent to a 4-megapixel
     RGBA decode, not a defect of the preflight.
   - QCD/QCC arrays are sized by the decomposition levels (HeaderDecoder.cs), COM storage is bounded by
     the stream length, `ISRandomAccessIO` copies the (at most 8 MiB) codestream once (the
     `MemoryStream(array, offset, count)` is not exposable) and is covered by `compressedBytes * 2`.
     Recursion depth is bounded by decomposition levels (at most 8). Multiple tile-parts per tile,
     PPM/PPT/POC/RGN/CRG/PLT/TLM, bypass, term-all, sub-sampling, non-8-bit and signed data are all
     rejected before CoreJ2K (`Validate` and `PreflightCodestream`).
   - Pooled `InterleavedImage` rounding is modelled (`RoundUpToPowerOf2 * 4`); the logical region is
     cleared on construction (`Array.Clear`), so no stale content from a previous decode.
2. Concurrency correctness: 8 threads x 150 decodes over 13 different real streams (tiles, odd tiles,
   precincts, RPCL/CPRL/PCRL, layers, gray, gray+alpha, RGB, RGBA, 1x1): every output byte-identical to
   the sequential decode; no exception.
3. Partial-decode semantics
   - RGB beneath alpha 0 is intact: lossless Pillow RGBA with alpha 0 blocks and arbitrary RGB
     decodes exactly for 12 of 13 real streams; gray (L) and gray+alpha (LA) mappings are exact
     (`h/Program.cs cmp`). The 13th (301x203 with 100x77 tiles, a 1-pixel-wide edge tile column) differs
     from the original in 440 samples and from OpenJPEG's own decode in 86 (OpenJPEG does not recover the
     original there either); irrelevant to the map but worth knowing (CoreJ2K and OpenJPEG disagree on 1-pixel tiles).
   - Dimensions and layout are verified (`image.Width/Height/NumberOfComponents`, bit depth 8) and
     matched in all fuzz decodes with odd origins.
   - Failure classification: cancellation propagates (`OperationCanceledException` is excluded from the
     wrapper and from `Texture.FromAsset`), CoreJ2K failures become `InvalidDataException`, OOM
     propagates, the cache turns deadline cancellation into `TimeoutException` and a decode failure
     into `TextureDecodeException`.
   - Persistence authority is unchanged: `_persist` runs only after a successful decode, only while a
     live waiter exists, and under `_gate` with `ct` checked (TextureCache.cs:105-122); the processed
     scope registers only through a completed caller wait (TextureCache.Region.cs). A damaged success
     is persisted once and memoized, as ADR 0028 intends.
   - ProcessorVersion 3: a region file with any other processor version throws `InvalidDataException`
     in `RegionTable.Read`, which `ProcessedRegionStore.Load` converts to a warning and an empty set;
     the scope then recomputes and commits a version 3 file. HEAD wrote version 1, the staged step 3
     wrote 2; both degrade correctly. The mip payload format magic (`TXM2`) is independent.
4. JPEG path (Skia scanline, real SkiaSharp 3.119.4): truncated baseline at 90/50/10% decodes the
   delivered rows (last non-black row 157/93/13 of 200), undelivered rows are black, alpha 255 for every
   pixel; 2% cut, header-only and no-SOS fail as `InvalidDataException` ("delivered no rows", "no scan").
   Truncated progressive files fail at `StartScanlineDecode` (documented). Mid-stream corruption
   decodes with libjpeg concealment. EXIF orientation 6 is ignored (dimensions unrotated, same as the
   viewer), ICC garbage ignored, CMYK refused by the component check, a 4096x4096 SOF refused by
   `ValidateDimensions`, a 4096x1024 SOF over a tiny file decodes (rows beyond the data are libjpeg gray fill). A progressive JPEG with a hostile number of scans is stopped by libjpeg (30 repeated scans
   decode, 100 are refused at start, 0.3 s). `SKMemoryStream`, `SKCodec` and the `GCHandle` are all
   released in `using`/`finally`; chunking is 64 rows with a cancellation check between chunks.
5. Removal (question 5): no reference to OpenJPEG, CMake, native decoder, shim, `libanax` or
   deployment-fault types remains in `Source/`, `Source/*.csproj`, `Directory.Packages.props`,
   `eng/` (props, targets, python), `mise.toml`, `.github/`, `deploy/`, `scripts/`, `.gitignore`. The
   only hits are fixture-generation tools (Pillow/OpenJPEG in `tests/fixtures/*/generate.py` and
   `scripts/generate-baseline-fixtures.py`, allowed by the ADR), comments naming fixtures, the WHIP
   server fixture's own CMake build (`tests/fixtures/whip/Dockerfile`, `Source/UnitTests/Database/
   WhipService.cs`) and docs. `Anaximander.csproj` and `mise.toml` equal HEAD. `CoreJ2K` and
   `CoreJ2K.Skia` stay in the Halcyon closure (`eng/HalcyonLibraries.props`), and Source never calls
   `CoreJ2K.Skia`, `As<SKBitmap>()` or `ToImage` outside the pre-existing `TextureTests.cs:21`.
6. Logger (question 6): see F5; nothing in the tests or HTTP output depends on stderr.

## Residual notes for the owner (not defects)

- The decode budget leaves little headroom at the 4-megapixel RGBA bound: 2048x2048 RGBA with 64x64
  blocks and 8 layers is estimated at 175 MB, with 32x32 blocks 184 MB, with 16x16 blocks it is
  refused (the 4x4/8x8-block cases are refused earlier). Typical encoders use 64x64 or 32x32.
- Decode failures remain un-memoized by design (ADR 0028 leaves it unchanged); a failing asset that
  costs seconds is retried on every request.
- N1 stays accepted: a failed or cancelled decode leaves its pooled 64 MB array to the finalizer.
- `CancellationDuringCoreJ2kDecodeStopsAndTheDecoderRecovers` relies on a 5 ms cancel landing inside
  a decode that takes tens of ms; it cannot fail on a slower machine, only on one more than 10x
  faster.
