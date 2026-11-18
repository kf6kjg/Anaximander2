# Review 03c findings: native decoder replacement and sampler/cap fixes

Independent fresh-context review of packet `brief-01-review-03c.md`: HEAD
`4b08a7b` plus the frozen working tree. Read `AGENTS.md`, ADR 0027 (and 0024/0026
by reference), `brief-01.md`, `brief-01-decode-evidence.md`, review 03a/03b
findings, the actual source of `OpenJpegDecoder.cs`, `Jpeg2000Preflight.cs`,
`BoundedTextureDecoder.cs`, `FaceTextureSampler.cs`, `SurfaceRasterizer.cs`,
`OBBRenderer.cs`, `ParametricMesher.cs`, the vendored PrimMesher profile code,
`eng/build-openjpeg.py`, `eng/OpenJpeg.targets`, the csproj/release plumbing, the
bundled OpenJPEG 2.5.4 source (extracted to scratch from
`third-party/OpenJPEG/openjpeg-2.5.4.tar.gz`, checksum re-verified) and the pinned
Firestorm `f0d759899192a4e33269a879aae299b4f1a7c76b` (`indra/llmath/llvolume.cpp`).

No repository file other than this one was written. No build, test run, commit or
delegation. One read-only runtime experiment was run for F1: a scratch Python
(`-I`, ctypes) harness in the session scratchpad loaded the **already built**
`artifacts/native/openjpeg-2.5.4-linux-x64/libanax_openjp2.so`, mirrored the
decoder's calls (strict mode, warning+error handlers as failure, same stream
callbacks) and decoded synthetic Pillow-generated codestreams. Coordinator claim
verified: `artifacts/brief-01/resume/resume3.trx` records 162 executed, 162 passed,
0 failed (includes all 14 `TextureDecoderAbuseTests`, 35 `TextureSamplingTests`,
15 `ShapeMeshTests`). That run is `Release`, filtered; whole suite, integration and
fresh-publish are still pending, as the handoff says.

## Summary

| ID | Severity | Location | One line |
| --- | --- | --- | --- |
| F1 | High | `OpenJpegDecoder.cs:89-91`, `Jpeg2000Preflight.cs:35-63` | A codestream truncated at a packet boundary (PSOT and EOC fixed up) decodes "successfully" with zero errors or warnings; 03a F2 is not closed. |
| F2 | Medium | `ParametricMesher.cs:130`, `:163-172` | The lower-cap U mirror is applied to circular paths too; circular-path lower caps are now rotated 180 degrees against the viewer (they were right before this fix). |
| F3 | Low | `BoundedTextureDecoder.cs:38-43`, `OpenJpegDecoder.cs:56-62` | A missing/incompatible native library is reported as a per-asset retryable decode failure, silently omitting every JPEG2000 face. |
| F4 | Low | `eng/build-openjpeg.py`, `third-party/OpenJPEG/` | Supply-chain/ABI hygiene gaps (SONAME collision, unverified revision/CMake pin, no source URL record, Linux arm64 hosts fail the build). |
| F5 | Low | `Jpeg2000Preflight.cs:79-118`, `OpenJpegDecoder.cs:89` | Availability and latency notes: valid-feature rejections not measured against a corpus; native decode is uncancellable for about 1 s at maximum size. |
| F6 | Info | `OBBRenderer.cs:447`, `TextureSamplingTests.cs:211-226` | Behavior change for spherical/cylindrical TE mapping; lower-cap render oracle samples only the centerline. |

Areas examined and found sound are listed at the end.

## F1 - High: packet-boundary truncation is accepted as a complete decode

- **Location:** `Source/Anaximander/Texture/OpenJpegDecoder.cs:89-91` (success is
  `opj_decode` true + `opj_end_decompress` true + no diagnostic), together with
  `Jpeg2000Preflight.cs:35-63` (structure check only).
- **Requirement:** ADR 0027 "require complete tile coverage and error-free native
  decode"; review 03a F2 (truncated or concealed stream must not return success);
  ADR 0024/0026 (no success cache or persistence for a failed/uncertain decode).
- **Evidence:**
  - OpenJPEG 2.5.4 `t2.c` `opj_t2_read_packet_header` (about lines 1050-1150) builds a
    bit reader over the *remaining* tile-part bytes and reads the "packet present"
    bit. `bio.c` `opj_bio_getbit` ignores the end-of-data result
    ("MSD: why not check the return value"), so past the end it yields zeros: a zero
    "present" bit is a valid *empty packet*. Strict mode only checks
    segment-length overruns (`t2.c:1453`, `:1600`) and a missing EPH marker. The
    `SOP` shortfall is only a warning. Nothing compares consumed bytes with the
    packets the progression order requires (`opj_t2_decode_packets` loop,
    `t2.c:462-545`, discards the count; `tcd.c:1713` ignores `l_data_read`).
    A tile-part whose data ends exactly at a packet boundary therefore decodes as
    if the remaining packets were empty.
  - Reproduced against the built library: a 128x128 RGB codestream (Pillow 12.1.1 /
    OpenJPEG, 4 layers, 5 resolutions, 32x32 blocks, raw J2C, 29,701 bytes), tail
    truncated by *k* bytes with the SOT `Psot` rewritten and `FFD9` re-appended
    (exactly the mutation `packet-eof` performs), for every *k* from 1 to the end of
    the tile data. 98 values of *k* returned success from `opj_read_header`,
    `opj_decode` and `opj_end_decompress` with **no error or warning message**
    (first successes at k = 10021, 10022, 12311, 12312, 12935 ... through the
    final-layer packets). Pixel difference versus the full decode for k = 10021,
    19942, 24605: L1 sum 253,733 / 623,431 / 1,227,546 (visibly blurred/zeroed data).
    All other k fail with `segment too long ... for codeblock` (the case the existing
    fixture covers). The unchanged preflight accepts these streams: Psot, tile
    coverage, SOD and EOC are all consistent.
  - The fixture `InvalidPacketsNeverGainRawOrProcessedSuccessAndAreRetried
    ("packet-eof")` cuts a fixed 18 bytes, which lands inside a code-block segment, so
    it exercises the strict overrun path and not this one. `missing-tile`, `psot`
    and `packet-header` are likewise outside it.
  - Consequence: `TextureCache.LoadAsync` treats the result as a successful decode,
    memoizes it, persists the raw asset when a waiter is live, and the processed region
    file can store the degraded mips. The "retryable failure, no success cache"
    invariant therefore does not hold for this class of damaged/truncated asset.
- **Suggested remedy/check:** make an exhausted tile-part a failure rather than an
  empty packet. Options, any one sufficient: (a) apply a small, checksummed patch in
  `build-openjpeg.py` (recorded in the provenance JSON) so that in strict mode a
  packet header read with zero bytes remaining in the tile-part (non-PPM/PPT) is an
  error, and in strict mode `opj_t2_decode_packets` returns an error when packets
  were not consumed exactly; (b) walk packet headers in managed preflight (heavier);
  (c) require `Psot` coverage plus a decoder-reported consumed-length check through
  the shim. Add the regression as an exhaustive sweep: for the valid
  multilayer/multitile control and `Raw()`, truncate at every tail offset with Psot
  fixed and EOC re-appended and assert `TextureDecodeException` for all offsets
  (the scratch harness took under 2 s for 29,577 offsets at 128x128). Keep the valid
  control passing. Also state in ADR 0027 that structural completeness cannot detect
  corruption inside code-block bytes when lengths stay consistent (OpenJPEG has no
  integrity check); "error-free native decode" overstates that case.

## F2 - Medium: circular-path lower caps are now rotated 180 degrees against the viewer

- **Location:** `Source/Anaximander/Geometry/ParametricMesher.cs:130` (bottom cap is
  always `AddCap(..., flip:false, lowerCap:true)`) and `:163-172` (`lowerCap` mirrors
  U unconditionally); the golden update in `ShapeMeshTests.cs:55-56` and the render
  oracle cover only linear box/cylinder.
- **Requirement:** TE/UV sampling must agree with the pinned viewer (03b F1); the
  packet asked specifically about circular, cut and hollow caps.
- **Evidence (viewer, `llvolume.cpp` `LLVolumeFace::createCap`, lines 5878-6000 and
  `createUnCutCubeCap` 5651-5730):** with viewer profile point (px,py), top cap native
  UV = (px+.5, py+.5); bottom cap native UV = (px+.5, .5-py); the uncut-cube special
  case produces the same values (its U swap on the top cap reproduces px+.5). In this
  repo's image-row convention V_img = 1 - T, so required image-row UV is top
  (.5+px, .5-py), bottom (.5+px, .5+py), independent of hollow/cut because all
  profile points, including hollow inner points and the open-profile center (0,0),
  use the same formula.
  Vendored `Profile.MakeFaceUVs` gives (U,V) = (.5-cx, .5+cy) in ParametricMesher
  profile coordinates (cx,cy), and `Flip()` gives (.5+cx, .5-cy).
  - Linear path: the viewer's line-path rotation is identity at zero twist
    (`llvolume.cpp:1603-1606`), and the profile rotation constants in
    `ParametricMesher.cs:81-82` make (cx,cy) = (px,py). Top (flip) gives
    (.5+px, .5-py) and bottom (new U mirror) gives (.5+px, .5+py): both correct.
    Fix verified for box and cylinder, hollow and cut profiles use the same formula.
  - Circular path: the viewer's `LLPath::genNGon` node rotation is `twist*qang` with
    base twist `-pi` (`llvolume.cpp:1412`, `:1446`, `:1472`): at begin the profile is
    scaled then rotated pi about Z, so a vertex sits at (-px*xs, -py*ys). The mesher
    reproduces those positions by building the profile with a pi-different start
    rotation for circular paths (`ParametricMesher.cs:81`, circle/triangle pi, square
    pi/4 versus linear 0/0/1.25pi), hence (cx,cy) = (-px,-py). The top cap
    (flip false, (.5-cx, .5+cy)) then equals the required (.5+px, .5-py): correct.
    The lower cap with the new unconditional U mirror gives (.5+cx, .5+cy) =
    (.5-px, .5-py) against the required (.5+px, .5+py): a 180 degree rotation.
    The pre-fix code `(U, 1-V)` produced (.5-cx, .5-cy) = (.5+px, .5+py), which was
    correct for circular lower caps; the change fixed linear lower caps but broke
    circular ones. Applies to open circular paths with caps (cut/tapered/skewed
    tori, rings, tubes, partial spheres) when the bottom cap faces the sky or is
    otherwise visible.
- **Suggested check:** derive cap UV from the viewer's profile coordinates (px,py)
  and cap identity rather than a path-independent mirror of the vendor UV. Add a
  golden for circular lower and upper caps with an asymmetric (U and V) texture:
  for a path-begin cap at zero twist the node rotation about X is identity when the
  cut begins at zero, so the lower-cap UV of a vertex must equal
  (.5 - Position.X/xScale, .5 - (Position.Y-pathY)/yScale) and the top cap
  (.5 + ..., .5 - ...) per the table above; also a render of a cut torus with
  an asymmetric alpha texture in both orientations, sampling off the centerline
  (the existing oracle samples only the row through the prim center, so it can
  not see V errors).

## F3 - Low: native-library absence is a silent per-asset decode failure

- **Location:** `BoundedTextureDecoder.cs:38-43` (everything except
  OOM/cancellation/InvalidData becomes `InvalidDataException`), `OpenJpegDecoder.cs:56-62`
  (platform mismatch throws `InvalidDataException`), `Texture.cs` `FromAsset` catch.
- **Requirement:** ADR 0027: unknown/malformed inputs are retryable decode failures,
  but transport/deployment failures are not asset uncertainty; ADR 0024 omits
  uncertain *faces*, not the whole feature.
- **Evidence:** `DllNotFoundException`, `EntryPointNotFoundException`,
  `BadImageFormatException` (missing `libanax_openjp2.so`, wrong glibc, copy-to-output
  failure) and the version/ABI-guard failure are all folded into per-asset
  `TextureDecodeException`, logged at warn per face and never negatively cached, so a
  broken deployment re-reads every texture on every render and silently publishes maps
  with all JPEG2000 faces omitted. The built library needs at most GLIBC_2.29
  (`objdump -T`), so the risk is mostly packaging, not glibc.
- **Suggested check:** a one-time startup/first-use probe of version and ABI that
  fails fast (service start or first render error) instead of per-asset omission, and
  a test that simulates a missing library without per-asset swallowing. Non-Linux-x64
  can stay an explicit documented omission.

## F4 - Low: build, supply-chain and ABI hygiene

- **Location:** `eng/build-openjpeg.py`, `eng/OpenJpeg.targets`,
  `third-party/OpenJPEG/`.
- **Evidence and checks:**
  - Pinned checksum verified: `c2bb373d...fce` matches the committed tarball; the
    tarball's pax header commit id equals `REVISION`, but the script never checks
    that, and `third-party/OpenJPEG/` has no record of the upstream URL/tag and how
    the checksum was obtained. Suggested: a short provenance note and a script check
    of the archive's recorded commit.
  - The CMake pin in `mise.toml` (3.31.8) is not enforced: the script records
    `cmake --version` but accepts any CMake on `PATH`.
  - The built library's SONAME is `libopenjp2.so.7` while the file is named
    `libanax_openjp2.so`, and it exports 250 `opj_*` symbols with default binding.
    If a system `libopenjp2.so.7` is ever also present in the process, a later
    dependency named `libopenjp2.so.7` can bind to this build, and internal PLT calls can
    be interposed. Suggested: set a unique SONAME and `-Wl,-Bsymbolic-functions`
    (or hidden visibility for everything but the `anax_` guards plus used `opj_*`).
  - Compiler hardening is whatever the host `cc` defaults to (`-O2 -fPIC` replaces
    flags; relro present, stack non-exec in the built artifact). Acceptable, but record
    it since untrusted data is parsed in-process.
  - The script's own re-use check compares inputs and the library hash, but its
    inputs do not include the script or the appended CMake edit, so a change to
    either does not invalidate an existing `artifacts/native` output.
  - Examined and sound: archive extraction (`filter='data'`, no symlink/hardlink
    members, extraction only under a `TemporaryDirectory` inside the output), lock
    handling (`flock` on a retained inode, re-check under the lock, atomic
    `os.replace` of library then provenance, failure leaves a rebuild), output
    containment (refuses legacy `bin/` and its children, writes only under
    `--output`), notices (`LICENSE.txt` copied to
    `third-party-notices/OpenJPEG/` for build and publish; provenance JSON copied),
    and the release path (`git archive` of committed source, `dotnet publish -r
    linux-x64` runs the target, `--verify` runs the integration tests against the
    extracted app).
  - Non-Linux-x64: on non-Linux hosts the target and items are skipped and decode
    fails closed at runtime. On Linux **arm64** the target runs and the script calls
    `parser.error`, so the *build* fails, contradicting `docs/building.md`
    ("other platforms build"). Align the document or skip with a message.
  - CI plumbing (`.github/workflows/build.yml`, `deploy/container/Dockerfile`):
    `mise-action` installs CMake and ubuntu runners have `cc`; the runtime image
    copies the publish folder so the library ships. Not yet proven on a runner or
    in the pinned image (handoff already says pending); `docs/delivery.md` and
    `docs/integration-tests.md` do not mention the native prerequisite.

## F5 - Low: availability and latency notes

- **Location:** `Jpeg2000Preflight.cs:79-118` (accepted markers/styles),
  `:120-140` (estimate), `OpenJpegDecoder.cs:89`.
- **Evidence:**
  - Fail-closed policy rejects, by design: `Rsiz != 0`, PLT/TLM/PLM/PPM/PPT/POC/RGN
    markers, split tile-parts (`TNsot != 1`), BYPASS/TERMALL/HT block styles,
    64 MiB estimated coding metadata, more than 32 layers. A Kakadu encoder invoked
    with `ORGgen_plt=yes ORGtparts=R` (the viewer's `llimagej2ckdu.cpp:757-769`,
    reached only when block/precinct sizes are given, which the pinned viewer does
    not set by default) would be omitted. The estimate is conservative: a valid
    4096x1024 RGBA stream with 32x32 blocks and 5 layers exceeds 64 MiB. No corpus
    sample or rejection rate is recorded. Suggested: run the preflight over a sample
    of real Halcyon assets and record counts per rejection reason.
  - Measured with the built library: a random-content 4096x1024 RGBA, 5-layer,
    64x64-block stream of 8,388,376 bytes decoded in 1.22 s with peak RSS +74 MiB over
    the process baseline, well under the 192 MiB budget; the budget model looks
    sound as an upper bound for allocation-bearing metadata (see below).
  - Cancellation is observed only in stream callbacks and the copy loops. After
    `opj_read_header`, a single-tile decode runs T1/DWT with no callback, so a
    cancelled/stopping process waits about this long per active decode (bounded by
    `maxDecoders`). Acceptable but worth noting for `DisposeAsync` latency.
  - All warnings are treated as failure and no info handler is installed (the
    default handler is a no-op). Examined: this is fail-closed, I found no valid
    corpus-like stream that emits a warning, and I found no path where an error is
    reported only as info.

## F6 - Info

- **Location:** `OBBRenderer.cs:447-448`; `TextureSamplingTests.cs:211-226`.
- Faces with TE mapping other than Default/Planar (spherical, cylindrical) are now
  omitted; before step 3 they rendered an average color. Consistent with ADR 0024
  omit-if-uncertain, but it is a visible behavior change that is not mentioned in
  ADR 0027 or `docs/rendering.md`.
- `InvertedLowerCapPreservesViewerTransparentLeftAndOpaqueRight` samples only the
  centerline pixels (100,128) and (155,128), so it checks lower-cap U but not V.
  My derivation says linear V is now correct (see F2), but the oracle cannot show it.

## Examined and found sound

- **Marshalling (linux-x64, 2.5.4 headers):** `opj_dparameters_t` is 8252 bytes
  (two 4096-byte path arrays after the two leading `uint32`, then 15 four-byte fields)
  with `cp_reduce` at 0 and `cp_layer` at 4; `opj_image_t`
  is 48 bytes (five `uint32`, an `int` enum, a pointer, the ICC pointer and `uint32` length, with trailing padding);
  `opj_image_comp_t` is 11 `uint32` + padded pointer + `uint16` = 64 bytes with
  `prec`, `sgnd`, `factor`, `data` at the offsets the struct uses. The C# structs
  match field order and size; the shim guards compare sizes (not offsets), which is
  weak but sufficient together with the exact-version check. Callback signatures
  match `opj_stream_*_fn` and `opj_msg_callback`; `opj_create_decompress(0)` is raw
  J2K; `opj_decoder_set_strict_mode` exists and strict is already the 2.5.4 default.
- **Lifetime:** delegates are static readonly (thunks stay alive); the context
  GCHandle is freed after image, stream and codec are destroyed; no callback can run
  after `Free`; callbacks cannot throw; per-call state means concurrent decodes
  share nothing but the static delegates. `opj_read_header` leaves `*image` untouched
  on failure (checked in `j2k.c:8490-8540`), so the initialized `IntPtr.Zero` local
  prevents double destroy; every native object is released in `finally` on every
  throw path including cancellation after allocation. Managed `OutOfMemory` still
  reaches `finally`.
- **Preflight vs OpenJPEG:** COD/COC/tile-override precedence matches (tile COD
  resets all components; tile COC overrides; COD after COC and duplicate COD rejected);
  Psot=0, split tile-parts, missing/duplicate tiles and trailing data are rejected;
  required main COD/QCD absence is rejected by OpenJPEG itself; block-style mask 58
  admits only RESET/VSC/PTERM/SEGSYM. The precinct/block/layer estimate matches
  the allocation structure (precinct count x tag trees/arrays, block count x
  segment/chunk records per layer, packet-iterator include array bounded by the
  largest precinct count); I found no input that reaches `opj_decode` with an
  unbounded allocation. CPU for precinct-position progression is bounded by the same
  precinct budget.
- **Sampler/raster fixes:** 03b F2 is closed. `IsInvisible` scans every retained mip
  with the same alpha formula as `Sample`, so skipping a face cannot change output;
  misses produce a 1x1 alpha-0 texture and return null before any triangle is
  charged; the production regression and the genuine-work-limit tests exist. 03b F3
  is closed. `WrappedIndex` clamps, tiny-negative coordinates land on the last
  texel, exact integers wrap to texel 0, nonfinite inputs sample nothing, and a
  rasterizer-level tiny-negative fixture exists. The 84 to 76 pixel expectation is
  consistent with the 03b derivation.
- **Linear caps and top circular cap** (see F2): verified against the pinned viewer,
  including `createUnCutCubeCap`, hollow and open-profile centers.
- **ADR 0024/0025/0026 invariants:** `TextureCache` persistence authority is
  unchanged (live waiter test, cancellation token now passed into decode);
  misses are not memoized; decode failures are not cached; the processed-region
  version bump and 0017 reciprocal supersession are in place; one renderer remains
  (no fallback path). The only regression found is F1, through which a damaged
  stream can become a cached/persisted success.
