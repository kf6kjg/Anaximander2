# Review 03d findings: follow-up on 03c fixes F1-F4

Independent fresh-context review of packet `brief-01-review-03d.md`: HEAD `4b08a7b` plus
the frozen working tree. Read `AGENTS.md`, ADR 0027, `brief-01.md` (last sections), review
03c findings, `third-party/OpenJPEG/{README.md,anax-strict-packet-bounds.patch}`,
`eng/build-openjpeg.py`, `eng/OpenJpeg.targets`, `OpenJpegDecoder.cs`,
`BoundedTextureDecoder.cs`, `Jpeg2000Preflight.cs`, `Texture.cs`, `TextureCache.cs`,
`OBBRenderer.cs`, `ParametricMesher.cs`, the vendored `Primitives.cs` (Profile/Path),
`NativeCodecAvailabilityTests`, `TextureTruncationSweepTests`, `ShapeMeshTests` (cap
oracle), `TextureSamplingTests` (cap renders), the pinned Firestorm
`f0d759899192a4e33269a879aae299b4f1a7c76b` (`llvolume.cpp` `createCap`,
`createUnCutCubeCap`, `genNGon`, line path) and the OpenJPEG 2.5.4 sources (extracted to
scratch from the pinned tarball).

Only this file was written in the repository. No build, no test run, no commit, no
delegation. Scratch work lives in
`/tmp/claude-1000/-home-kf6kjg-develop-dev-halcyon-Anaximander2/61b1df50-b444-41f7-9348-77676497ac4e/scratchpad/r03d/`
(Python run with `-I`; a 60-line C encoder compiled there against the Debian system
`libopenjp2.so.7` 2.5.4 purely to generate test codestreams with options Pillow lacks:
SOP/EPH, precincts, all five progression orders, 1/3/4 components, odd origins).
Evidence libraries: the **built** `artifacts/native/openjpeg-2.5.4-linux-x64/libanax_openjp2.so`
(patched, SHA-256 `0ad7dca4...b122`, equal to the provenance and to the copies the focused
run used under `artifacts/bin/*/release/`) and, as a stock oracle, the system
`libopenjp2.so.7` (also 2.5.4). The harness mirrors the application call sequence (raw
J2K, strict mode, error and warning handler = failure, same stream callbacks).

Coordinator claim verified: `artifacts/brief-01/verify/verify1.trx` records 193 total,
193 executed, 193 passed, 0 failed (Release, focused, 1 m 25 s), and includes the 7
`DeploymentFaultsRaise...` cases, the three-stream sweep (6 cases), the cap fixtures
(`CapUvsEqualViewerProfileCoordinates...` x 11, `CutCircularPrimCaps...` x 2,
`InvertedLowerCap...` x 2) and `RealBundledLibraryPassesTheProbe`.

## Summary

Verdict: **F1, F2, F3 and F4 are closed for the stated scope.** I found no High or Medium
defect. Residuals are Low/Info.

| ID | Severity | Location | One line |
| --- | --- | --- | --- |
| R1 | Low | `TextureTruncationSweepTests.cs:83,112` | Regression sweep exercises only cuts inside the LAST tile-part and only three LRCP/no-precinct streams; mid-stream tile-part cuts (stock accepts them) and other structures are covered only by my scratch run. |
| R2 | Low | `README.md:48`, ADR 0027 `:83-86` | Zero-filled or padded tails decode as success (all 16,204 tested); documented only generically, and the ADR sentence "packet data present for every required packet" overstates what is checked. |
| R3 | Low | `OpenJpegDecoder.cs:91-106`, `BoundedTextureDecoder.cs:38-43` | Deployment probe checks version/ABI via 4 symbols only: a later missing export or vanished library is still folded into per-asset `InvalidDataException`; a stock (unpatched) 2.5.4 passes the probe, the integration suite and release verification. |
| R4 | Low | `third-party/OpenJPEG/README.md:74-76`, `eng/OpenJpeg.targets:11-12` | Claim "explicit non-x64 RID is a build error so a package without the codec is never produced silently" is false for `-r linux-x64` from a Linux arm64 host and for any Windows/macOS host. Runtime is now loud, so impact is deployment-time only. |
| R5 | Low | `docs/adr/0027-...md:50-57` | The F3 decision (deployment fault fails the render, distinct from ADR 0024 omission) is only in `docs/building.md`; AGENTS.md asks for the deliberate change to be recorded in the ADR. |
| R6 | Info | `Source/Anaximander/Anaximander.csproj` | Modified at 22:18:54, after the verified run finished (22:18:23); the notice-copy items were not exercised by `verify1.trx`. Whole suite, Release publish and integration remain pending (already stated by the coordinator). |
| R7 | Info | built library vs system library | Lossy (9/7) streams can differ by 1 LSB between this build and another build of the same version (2 of ~1,200 random valid streams, about half of them lossy). Not patch related. |

## F1 closure (strict-mode patch): closed

### Correctness of the patch

Read against the extracted 2.5.4 `t2.c`/`bio.c`:

- `opj_bio_getbit` now records `overrun` when `opj_bio_bytein` fails (`bp >= end`); the flag is
  initialised in `opj_bio_init_dec` (the only decoder entry), so the `malloc`ed struct never
  exposes an uninitialised read. The encoder init does not set it but nothing reads it there.
- Hunk 1 (after the "packet present" bit): zero bytes left in the tile-part is an error. Hunk 2
  (before `opj_bio_inalign`): a header that ran past the end is an error. Between the two,
  every reader (`tgt_decode`, `getnumpasses`, `getcommacode`, length fields) goes through
  `opj_bio_read` -> `opj_bio_getbit`, so any over-read sets the flag. Zero bits past the end
  only make the tag-tree loop run to a bounded sentinel (the `imsbtree` loop ends when
  `threshold > 999`), not hang, and the flag is checked afterwards.
- The empty-packet branch (`!l_present`) ignores `opj_bio_inalign`'s result in stock code, but the
  present bit came from a real byte < 0x80 so no stuffing byte is pending; the new hunk 1 check
  precedes it. EPH (required, error in stock), SOP (shortfall is only a warning in stock and the
  application treats any warning as failure) are unchanged.
- The bio's `end` is the end of the tile's data (all tile-parts of that tile concatenated);
  preflight forces exactly one tile-part per tile, so "end of tile-part" and "end of tile data"
  coincide. PPM/PPT (which would change the bio source) are rejected by preflight.
- Patch application: `eng/build-openjpeg.py::apply_patch` on a fresh extraction of the pinned
  tarball succeeded for `bio.c`, `bio.h`, `t2.c`; `patch -p1 --fuzz=0` on a second extraction
  applied with no offset messages and `diff -r` of the two trees is empty. All hunks use
  original-file numbering and the script rejects any hunk not matching exactly at the stated
  line (no fuzz/offset), is all-or-nothing (writes only after every file applied), and refuses
  non-regular/symlink targets and unsafe paths.
- Build pin: `PATCH_SHA` equals the file's SHA-256 (`342543a8...077a`); the same value is in
  ADR 0027 and README; `strict_patch_sha256`, shim hash, **build script hash**
  (`11ee0deb...37d7`, equal to the current script) and compiler/cmake/flags/link options are in
  the provenance `inputs`; reuse requires `inputs ==` current inputs and
  `library_sha256 == digest(library)`, so a changed patch, script (which carries the CMake
  edit text and flags), shim, compiler or CMake invalidates the artifact. The built library
  contains both new messages.

### Experiments (read-only, built library as oracle)

1. **Tail-truncation sweeps** on ten structures I generated, truncating at every tail offset
   with `Psot` rewritten (and, for multi-tile streams, *later tile-parts kept*, which the
   committed test does not do; see R1). "Degraded accepts" = native success with no
   diagnostics and pixels different from the full decode.

   | Structure | Cuts | Stock 2.5.4 accepts | Patched build accepts |
   | --- | --- | --- | --- |
   | RPCL, gray, 1 layer, 32x32 precincts, 16x16 blocks | 3,705 | 17 | 0 |
   | CPRL, RGBA, 2 layers, 5 res, 64x32 precincts | 6,662 | 124 | 0 |
   | LRCP, 5 layers, SOP only | 3,951 | 2 | 0 |
   | 5x3 gray 2 res (zero/empty precincts) | 29 | 5 | 0 |
   | 9/7 irreversible RGB, RPCL | 2,889 | 67 | 0 |
   | 8 layers, 5 res, near-constant data (mostly empty packets) | 3,964 | 170 | 0 |
   | PCRL, 1 layer, gray, SOP, 16x16 precincts, 8x8 blocks | 5,324 | 3 | 0 |
   | 6 tiles RPCL, no SOP/EPH | 6,843 | 356 | 0 |
   | 6 tiles PCRL, 16x16 precincts, 40x40 tiles | 5,996 | 710 | 0 |
   | 6 tiles CPRL RGBA, odd origin | 7,019 | 268 | 0 |
   | 9 tiles LRCP gray 4 layers | 1,730 | 242 | 0 |
   | EPH variants (`PCRL`+SOP+EPH 6 tiles, `RLCP`+EPH offset, `RPCL`+EPH) | 7,278 / 3,363 / 9,087 | 0 / 0 / 0 (EPH already forces an error in stock) | 0 |

   The committed three streams reproduce the README numbers within one: last-tile-part cuts
   stock accepts 49 / 62 / 60, patched 0. In addition, mid-stream cuts (later tile-parts kept):
   stock accepts 144 + 192, patched 0.
2. **False rejection**: about 1,200 valid streams (three random batches of 304, 459 and 447 that encoded successfully, plus the ten fixed structures above) with random width/height (1 to 200), 1/3/4
   components, 1-6 layers, 1-6 resolutions, all five progression orders, SOP/EPH
   on/off, precinct partitions, tiles, origin offsets, 4x4 to 64x64 blocks,
   reversible/irreversible, low/high entropy (including streams whose last packet is an
   empty 1-byte header). Patched and stock agree on success for every one (0 rejected by the
   patch). Two lossy streams differ from the stock build by 1 LSB (R7).
3. **Zero-fill** (see R2): replacing the last k bytes with zeros at unchanged `Psot` is
   accepted for every k from 1 to the whole tile data (16,204 of 16,204).

### Other success-with-concealment paths

Inspected `grep strict`/`corrupted` over 2.5.4: `l_cblk->corrupted` and the "partial buffer"
concealment are reached only when not strict (`t2.c:1453/1600` gate them); `j2k.c:5022`
(tile-part length vs stream) and `j2k.c:10188` ("Stream too short") are errors in strict mode;
strict is also 2.5.4's default and the application sets it. Zero-length tile data (cut equal to
all packet bytes) is rejected in every structure above. I found no other path where missing
or zeroed *structure* returns success. The residuals are the documented ones: bytes whose
lengths are consistent (R2) and trailing bytes after the last packet.

### R1 (Low): committed sweep covers a subset of what the patch protects

- Location: `Source/UnitTests/Rendering/TextureTruncationSweepTests.cs:83` (`CutTail` drops every
  later tile-part) and `:112` (loop), streams at `:30-71`, `:76-79`.
- Requirement: review 03c F1 asked for a sweep on the valid multilayer/multitile control and Raw().
- Evidence: because `CutTail` removes later tile-parts, any cut inside tile-part k < last is
  rejected by the managed preflight ("incomplete tile coverage") before the native code runs,
  so for the two multi-tile streams only the final tile-part (749 of 2,939 and 118 of 558 cuts)
  tests the patch. Stock accepts 144 and 192 cuts that keep later tile-parts intact; the patch
  rejects them (my run) but no committed test would notice a patch regression specific to
  that shape. All three streams are LRCP, no precincts, no SOP/EPH, 3-4 components.
- Suggested check: add a `CutKeepingLaterTileParts` variant (rewrite Psot of tile-part k and
  splice the remainder) to the same sweep, and one small RPCL/PCRL stream with precincts
  (and one with SOP only) generated with the CC0 fixture generator. Expected: every cut ->
  `InvalidDataException`. No behavior change needed.

### R2 (Low): zero-filled tails are accepted; wording overstates the integrity check

- Location: `third-party/OpenJPEG/README.md:48-50`; ADR 0027 `:83-86`.
- Requirement: ADR 0027/0024/0026 "no success for a damaged asset" as far as detectable.
- Evidence: a 128x128 RGB, 4-layer stream with the last k bytes replaced by zeros, `Psot` and EOC
  intact: native success, no diagnostics, different pixels for all 16,204 values of k.
  When k begins at a packet boundary the missing packets read as 1-byte empty packets and the
  leftover zeros are ignored; for other k it is damage inside code-block bytes. The ADR says
  structural completeness includes "packet data present for every required packet" and that
  "damage inside code-block bytes ... cannot be detected"; a zero-padded tail (sparse or
  preallocated storage, a torn write) is neither named nor excluded, and decodes as a blurred
  but valid texture that TextureCache memoizes and persists.
- Suggested check: add one sentence to the README/ADR naming zero-filled or padded tails as an
  undetectable class (lengths stay consistent). Optional hardening: in strict mode require the
  consumed packet bytes to equal the tile data length. It would reject aligned zero-fill but not
  mid-packet fill, and may reject real encoders that pad inside a tile-part; I could not test
  Kakadu output, so do not adopt without a corpus.

## F2 closure (cap UVs): closed; oracle is independent

### Re-derivation from the pinned viewer

`LLVolumeFace::createCap` (`llvolume.cpp:5877-6010`): every cap vertex copies the viewer
*profile* point `(px,py)` (the unscaled, untransformed profile, `mProfile`), not the transformed
mesh position. Top: `(px+.5, py+.5)`; bottom: `(px+.5, .5-py)`. `createUnCutCubeCap`
(`:5651-5730`) yields the same function (the bottom writes `(x+.5, .5-y)`; the top swaps the
corner texcoords 0<->3 and 1<->2, which turns each corner into `(x+.5, y+.5)`). Image rows
V_img = 1 - T, so the required image-row UV is top `(.5+px, .5-py)`, bottom `(.5+px, .5+py)`,
independent of path transform (twist, taper, shear, skew, scale, revolutions), hollow or cut,
because the profile is never touched by the node transform.

Mesher side: vendored `MakeFaceUVs` = `(.5-cx, .5+cy)` and `Flip()` = `(.5+cx, .5-cy)` for
profile coordinates `(cx,cy)` (`Primitives.cs:924-933`, `:243-248`). `Profile` calls it after
hollow points are appended (`:879`), and `ParametricMesher.Generate` calls it again after the
start rotation.

- Linear: viewer line node is `z=t-.5`, identity rotation at zero twist, scale from taper
  (`llvolume.cpp:1590-1611`), so mesh XY = scaled `(px,py)`; the mesher's profile rotation
  (0 circle/triangle, 1.25 pi square) reproduces viewer `genNGon` start angles, so `(cx,cy) =
  (px,py)`. Top = flipped `(.5+px,.5-py)` OK; bottom = `(1-U, V)` = `(.5+px, .5+py)` OK.
- Circular: node rotation is `twist*qang` with base twist `2*pi*lerp(...) - pi`
  (`:1412`, `:1446`, `:1472`), i.e. a pi turn of the profile that the mesher puts in the profile
  instead (circle/triangle pi, square pi/4 = 1.25 pi + pi; `ParametricMesher.cs:81`), so
  `(cx,cy) = (-px,-py)`. Top (not flipped) = `(.5-cx, .5+cy)` = `(.5+px, .5-py)` OK. Bottom
  `(U, 1-V)` = `(.5-cx, .5-cy)` = `(.5+px, .5+py)` OK. Twist/taper/skew/shear/radius offset enter
  only the node, never `faceUVs`, so by construction they cannot alter cap UVs in either
  engine, matching the viewer.
- Cap identity: viewer "top" is the last path node (`offset=(max_t-1)*max_s`), "bottom" the
  first (`mBeginS`); the mesher's layer 0 is `bottomFace`, last layer face 0. OK.

### The new fixtures

- `ShapeMeshTests.CapUvsEqualViewerProfileCoordinatesForUpperAndLowerCaps` (11 cases): for
  each cap vertex it recovers `(px,py)` **from the mesh position** using the viewer node
  transform written out in the test (line: identity, `z=t-.5`; circular: node
  `(0, r cos a, r sin a)`, `Rx(a)*Rz(-pi)*scale`, `r=.5*(1-holeY)`), asserts the recovered point
  is a legitimate viewer profile point (triangle corners, square boundary, circle radius and
  cut window; these guard the sign of the inverse), then compares the vertex UV with the viewer
  table. It never calls vendor UV code, `Flip`, or the mesher's cap helper. The expectation is a
  function of *position* only, so a wrong UV is detected whatever route produced it. It covers
  circular lower and upper caps of solid, cut, hollow-cut, hollow tube, partial sphere, square
  and triangle profile tori, an unequal hole X, and the linear cut hollow cylinder and path-cut
  hollow box. It requires non-symmetric coverage (`wide && tall`) so U and V mirrors are each
  visible.
- `TextureSamplingTests.CutCircularPrimCapsSampleViewerProfileUvsOffTheCenterlineInBothOrientations`
  and `InvertedLowerCapPreservesViewerTransparentLeftAndOpaqueRight` (second half): render
  oracles that invert viewer formulas from pixel to UV (half torus begin cap at `(-px, r-py*holeY)`,
  end cap at `(-px, -r+py*holeY)`; line lower cap `(.5+(col-128)/64, .5-(...))`), centered-texel
  pixel picking away from boundaries, six off-centerline points for the box/cylinder, and
  assertions that the expected colors have at least four distinct values. I rechecked the
  arithmetic for both caps and both rotations; it matches my derivation above. They run through
  production `OBBRenderer`/rasterizer, so they also pin V in the sampler/rasterizer path that
  03c F6 noted was previously blind.

### Residual coverage note (Info, not a defect)

All cap fixtures use zero twist, zero taper, zero skew/shear, one revolution. The mesher has
no code path coupling cap UV to those parameters and the viewer has none, so I expect no
failure; a one-line `with { PathTwist = ..., PathTaperX = ..., PathSkew = ... }` case that
asserts the *same* viewer table would need the inverse transform extended (twist about Z;
taper scales `holeX/holeY`; skew adds to X) and I did not judge it necessary. Hollow square
holes in circular outers and mixed hollow shapes have mesh-level opening tests but no UV
oracle; UV is per profile point regardless.

## F3 closure (native-library probe): closed, with R3/R5

Examined `OpenJpegDecoder.EnsureAvailable`, `BoundedTextureDecoder.Decode`,
`Texture.FromAsset`, `TextureCache.LoadAsync`/`GetAsync`, `OBBRenderer` (two catch blocks,
`:118`, `:456`) and every `catch` in the production tree (full grep).

- **Not swallowed.** `NativeJpeg2000UnavailableException` (derived from
  `InvalidOperationException`, not `IOException`/`InvalidDataException`) is excluded from the
  filter in `BoundedTextureDecoder.cs:42-43` and `Texture.cs:85-86`. It passes through
  `LoadAsync` (no matching catch; `finally` removes `_pending`/`_waiters`), through
  `GetAsync` to the waiters, and is not caught by `OBBRenderer` (`TextureDecodeException`
  only), `TileGenerator` (rethrows), `Program` (logs "Application failed" and exits 1) or
  `RestAPI` (logs the type name and returns the failure result). The only other swallowers are
  `FinishDisposalAsync` (shutdown) and the `ContinueWith(OnlyOnFaulted)` observers, which only
  observe the exception.
- **No cache or persistence on a deployment fault.** Failure occurs before
  `_persist`/`Remember`; the test asserts `CachedCount == 0`, `PendingCount == 0`, no raw
  write, two consecutive failures, then recovery with `writes == 1`. A failed shared operation
  is removed from `_pending`, so a transient or repaired fault is retried. Only success of the
  probe is remembered.
- **Concurrent first use.** Several threads can probe at once; the probe is idempotent
  (read-only version/size calls, `NativeLibrary` loading is thread-safe) and `_verified` is a
  volatile bool set after success, so the worst case is duplicate probes. `_info` is not
  volatile but is written only by the test seam; the fixture is `[NonParallelizable]` and the
  assembly has no parallel-by-default setting. The seam is `internal` (visible only to
  `IntegrationTests` and `Rendering.Smoke`).
- **ADR 0024-0026 behavior.** Asset-level faults are unchanged (retryable
  `TextureDecodeException`, face omitted, no memoization). The only change is that a
  deployment fault now aborts the render instead of omitting faces, deliberately (the point of
  03c F3). Terrain textures follow the same path (a broken codec fails the region render
  rather than falling back to terrain colors). Non-Linux-x64 hosts still throw
  `InvalidDataException` from `EnsureAvailable`, i.e. the documented per-asset omission.
  Processed-store hits bypass decoding, so a broken library still serves textures present in a
  valid private store; this is not wrong but means failure onset depends on cache warmth.
- Marshalling constants reread: struct sizes and offsets still match the 2.5.4 header layout
  (checked earlier in 03c), and every `DllImport` name below is exported by the built library
  (54 exported symbols: 51 `opj_*` including all 19 imported `opj_*` names, and 3 `anax_*`).

### R3 (Low): probe covers 4 symbols; non-probed failures are still silent, and a stock library passes

- Location: `OpenJpegDecoder.cs:91-106` (probe calls only `opj_version` and the three
  `anax_*` size functions); `BoundedTextureDecoder.cs:42-45` and `Texture.cs:85-88`.
- Requirement: 03c F3 (a broken native deployment must not become silent per-asset omission).
- Evidence: the other 18 imports (`opj_decoder_set_strict_mode`, `opj_stream_set_user_data_length`,
  ...) are first bound inside `Decode`. If any is missing (for example a later rebuild with
  stricter visibility or a library from another source) the resulting
  `EntryPointNotFoundException` is wrapped by the catch in `BoundedTextureDecoder` (it is not
  `InvalidDataException`/`NativeJpeg2000UnavailableException`) into `InvalidDataException`
  and then `TextureDecodeException`: per-asset omission, the F3 failure mode. Likewise a
  `DllNotFoundException` after the probe succeeded (library deleted at runtime). Also, a stock
  OpenJPEG 2.5.4 `libanax_openjp2.so` (no strict patch) returns version "2.5.4" and the same ABI
  sizes, passes the probe and the integration tests, and only `TextureTruncationSweepTests`
  (CI unit stage) would notice; the shipped artifact/release `--verify` do not check the
  patch SHA recorded in `native-openjpeg-provenance.json` against the shipped library.
- Suggested check: (a) in the catch filter, map `DllNotFoundException`,
  `EntryPointNotFoundException`, `BadImageFormatException` to the unavailable exception (or call
  `NativeLibrary.TryGetExport` for all 22 imported names in the probe); (b) optionally have the shim
  export `anax_openjpeg_strict_patch_level()` implemented through the patch itself
  (`opj_bio_init_dec` on a 0-byte buffer, `opj_bio_getbit`, `opj_bio_has_overrun`; the symbol
  does not exist in stock, so the probe fails with a missing entry point) and include it in
  `Expected`.

### R5 (Low): the F3 decision is not in the ADR

- Location: ADR 0027 `:50`, `:57` ("transport failures remain render failures"; "other
  platforms fail decode as retryable"), versus `docs/building.md:19-20` (the only statement
  that a missing or incompatible library fails the render).
- Requirement: AGENTS.md: record a deliberate change in the ADR in the same commit.
- Suggested check: add one sentence to ADR 0027: a missing, unloadable or version/ABI-incompatible
  bundled codec on Linux x64 is a deployment fault (`NativeJpeg2000UnavailableException`), not
  an asset failure; it fails the render, is never cached or persisted, and is distinct from
  ADR 0024 omission. Note that readiness/health checks do not exercise the probe (first
  JPEG2000 asset fails the render); a startup probe would be optional.

## F4 closure (build, SONAME, visibility): closed, with R4

Examined `eng/build-openjpeg.py`, `eng/OpenJpeg.targets`, the csproj notice items, the built
library and provenance, the README.

- **SONAME**: `readelf -d` shows `SONAME libanax_openjp2.so`; the script verifies DT_SONAME by
  parsing ELF and rejects any other. No RPATH/RUNPATH; NEEDED only `libm`, `libc`. CMake's
  `VERSION`/`SOVERSION` are cleared so the upstream `libopenjp2.so.7` name is never present.
- **Visibility**: `-fvisibility=hidden` + `-Wl,-Bsymbolic-functions`; exports are exactly 54
  (README's figure): all `OPJ_API` functions and the 3 `ANAX_EXPORT` guards. Every P/Invoke in
  `OpenJpegDecoder.cs` (opj_version, three `anax_*`, `opj_create_decompress`,
  `opj_set_default_decoder_parameters`, `opj_setup_decoder`, `opj_decoder_set_strict_mode`,
  error/warning handlers, six `opj_stream_*`, `opj_read_header`, `opj_decode`,
  `opj_end_decompress`, three destroy functions) is in the export list. `readelf -r` has no
  relocation against any `opj_`/`anax_` symbol, so internal calls cannot be interposed by
  another OpenJPEG in the process. `-z relro -z now -z noexecstack` are present (RELRO segment,
  BIND_NOW, non-exec GNU_STACK). Highest glibc symbol version required: 2.29 (`exp`, `exp2`).
- **Commit/CMake/archive checks**: SHA-256 of the committed tarball equals the pin; its pax
  header `comment` equals `REVISION`; the script refuses any other (both before extraction);
  members with links are refused; extraction uses `filter='data'` under a
  `TemporaryDirectory` inside the output; CMake output must be exactly
  `cmake version <mise.toml pin>`, and the pin is read from `mise.toml` (3.31.8); a different
  CMake is a hard error with a message. The compiler path and `--version` are recorded.
- **Non-x64**: the script prints a skip message and returns 0 before touching the output; the
  MSBuild item group requires Linux and host X64, the target is Linux-only, so Windows/macOS
  and Linux arm64 builds succeed without the library and JPEG2000 decode is the documented
  per-asset omission (R4 for the packaging corner). I could not run this on a non-x64 host.
- **Concurrency/rebuild**: `flock` on a retained lock inode, re-check under the lock, atomic
  `os.replace` of library then provenance, partial failure leaves a mismatch and so a rebuild;
  script, shim, patch, cmake, compiler, flags and link options are all in the invalidation key
  (checked against the current provenance).
- **Provenance record**: README now records upstream URL, tag, commit, checksum, how it was
  obtained (the worker's evidence, a re-download that reproduces the pin; I did not repeat the
  network download), the patch SHA and the regeneration recipe. It states the library flags
  `-O2 -fPIC -fvisibility=hidden`; CMake's Release configuration appends `-O3 -DNDEBUG` after
  `CMAKE_C_FLAGS`, so the effective optimization/assert state differs from the README line
  (trivial).

### R4 (Low): "never produced silently" is not true for every packaging path

- Location: `third-party/OpenJPEG/README.md:74-76`, `eng/OpenJpeg.targets:11-12`.
- Requirement: README statement; delivery requirement that a package always contains the codec.
- Evidence: the `Error` is inside a target conditioned on a Linux host and only fires when
  `RuntimeIdentifier` is something other than `linux-x64`. `dotnet publish -r linux-x64` on a
  Windows or macOS host never runs the target (no error, no library); the same on Linux arm64
  runs the script, which skips, and the `None` items are gated on a host X64, so the package is
  produced without `libanax_openjp2.so` and without a diagnostic. The F3 change makes the
  runtime outcome loud (`NativeJpeg2000UnavailableException` on the first JPEG2000 asset), and
  the supported path (`eng/release.py` on Linux x64 with `--verify`) does contain it.
- Suggested check: reword the README line ("on a Linux x64 host") or make the target fail when
  `RuntimeIdentifier == linux-x64` and the library is absent after the script ran; add the
  library and its SHA to a post-publish assertion in `eng/release.py`.

## R6, R7 (Info)

- R6: `Source/Anaximander/Anaximander.csproj` mtime 22:18:54 is later than the end of the
  verified run (22:18:23, assemblies built 22:14:27). Its diff only adds the OpenJPEG notice
  copy items (`*.txt`, `*.md`, `*.patch` linked under `third-party-notices/OpenJPEG/`), which
  the focused test run does not exercise. Check them in the fresh publish
  (`ls publish/third-party-notices/OpenJPEG/` and the provenance JSON) together with the
  pending whole suite, Release, publish and integration runs.
  `README.md` says the whole directory is copied; the tarball and shim are not, which is fine
  but the sentence is inexact (the shim's MIT notice is therefore not shipped).
- R7: the Debian build and this build of the same 2.5.4 source gave identical pixels for all
  reversible streams and for all but two of the lossy ones, where one of 51,200 samples
  differed by 1 (float rounding). Not caused by the patch (it touches no arithmetic). It means
  processed-region payloads built on different hosts/compilers can differ by 1 LSB for lossy
  JPEG2000; area-averaged mips make this negligible and the store is per host, but do not rely
  on cross-host byte-identity of processed files for such assets.

## Examined and found sound (not repeated above)

- Patch semantics and application (above); exports/SONAME/relocations; provenance key
  completeness; archive and CMake pins; non-x64 skip in the script.
- Probe/exception flow across the cache, renderer, tile generator, application and REST
  handlers; no transient failure is cached; concurrent first use benign; test seam confined to
  `internal` + non-parallel fixture.
- Cap UV table for linear and circular paths, solid/cut/hollow profiles, open-profile center,
  top/bottom identity; the ShapeMeshTests oracle is derived only from position and the viewer
  transform and is independent of vendored UV code; the render oracles recompute UVs from
  pixels with viewer formulas and avoid texel boundaries.
- Fixture claim: `verify1.trx` 193/193 against a library byte-identical to the build output
  with the patched provenance.
