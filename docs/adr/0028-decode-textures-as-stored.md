# 0028. Decode textures as stored with managed CoreJ2K

- Status: Accepted
- Date: 2026-11-17
- Recorded: 2026-11-17
- Kind: Change
- Implementation: Brief 01 step 3 rework; container-free checks recorded in the execution record, service verification pending
- Supersedes: [0027](0027-area-averaged-texture-mips.md), only its decoder choice
  and decode-completeness requirements. That covers the native OpenJPEG library,
  its build, patch, shim and Linux x64 limit, and the CoreJ2K rejection. It also
  covers strict mode, required tile coverage and trailers, and treating a
  concealed or partial decode as a failure.
- Superseded by: None

## Context

ADR 0027 treats a JPEG2000 or JPEG stream that is truncated, missing tiles or
packets, or that decodes with warnings as a retryable decode failure. The prim
face is then omitted under [0024](0024-top-down-visibility.md). This follows
review 03a F2, which required that a partial or concealed reconstruction never
gain raw or processed success authority.

To meet that requirement, 0027 replaced managed CoreJ2K with an
application-private native OpenJPEG 2.5.4. Native OpenJPEG brings:

- a pinned CMake and a C99 compiler as build prerequisites;
- a source build script, ABI shim, unique SONAME, hidden visibility and a
  provenance file;
- a checksum-pinned patch that makes strict mode fail on packet headers past the
  tile-part data;
- JPEG2000 decoding on Linux x64 only.

0027 also added preflight checks for complete tile coverage and a final EOC, a
JPEG trailer check, a requirement for `SKCodecResult.Success`, and an exhaustive
truncation sweep.

Review 03a showed that the decoder could not tell a complete image from a
concealed one. It did not identify how incomplete bytes would reach the decoder.
Inspection of the read path on 2026-11-17 found no such route:

- WHIP reads are length-framed. `AppendFromSocket` loops until the declared size
  arrives and throws `AssetServerError` if the server disconnects first. A short
  read is a transport failure, never short data.
- Chattel's local store holds protobuf records and deserializes them inside a
  `ProtoException` handler that deletes the file as corrupt. Writes are not
  atomic, but a short file fails as a short length-delimited field.
- 0027 already keeps transport failures as render failures.

So the decoder receives exactly the asset bytes the grid stores, which are the
bytes the viewer receives. Assets are immutable by UUID. Retrying a decode that
failed on completeness reads the same bytes again and fails the same way. In
practice the "retryable" failure is a permanent omission that pays the read and
decode cost on every render.

Owner direction (2026-11-17): the map shows the world as it is. A texture that
is legitimately broken is one the artist accepted, or they would have replaced
it before the tile was drawn. How an asset came to be stored that way is out of
scope. The map is concerned only with the read and the render.

With completeness no longer required, none of the recorded reasons for leaving
CoreJ2K still holds:

- **Facade problems.** The pooled-buffer alias and `SKBitmap.Copy()` clearing RGB
  beneath alpha 0 belong to the AssetTools/CoreJ2K.Skia facade, not to CoreJ2K's
  decoder. The raw component API (`InterleavedImage.ToComponentBytes`,
  `GetSample`) returns every channel independently. The decode probe found zero
  mismatches there, including RGB beneath alpha 0 in the sculpt plane fixture.
- **F2, concealment.** This is now the wanted behavior.
- **F1, metadata allocations.** The review's own remedy was a managed preflight
  before entering CoreJ2K, with bounded decomposition, precinct count,
  code-block count and layers times blocks. `Jpeg2000Preflight` already performs
  that kind of check, independent of the codec.
- **N1, failure-path buffer.** On a failed or cancelled construction, a pooled
  managed output buffer waits for finalization. This is bounded managed memory,
  not a native image, and the review allowed it to be "resolved or explicitly
  retained".
- **Reduced-reconstruction mismatch.** The 130.5-versus-128 result concerns a
  reduced wavelet reconstruction, not the choice of library. Both libraries do a
  full decode.

CoreJ2K 2.4.1.108 already ships in the central package graph as part of the
Halcyon library closure. The native library was a second JPEG2000 decoder, not
a replacement for one.

## Decision

Decode JPEG2000 with the managed CoreJ2K package pinned in
`Directory.Packages.props`, and decode whatever the stored bytes yield, as a
viewer would. Do not require or verify completeness.

- Call CoreJ2K's decoder directly and read pixels only through its raw component
  API. Never use CoreJ2K.Skia, `As<SKBitmap>()` or AssetTools `ToImage`. Copy the
  components into caller-owned RGBA, then dispose the returned `InterleavedImage`
  deterministically. Explicitly accept N1: on a failed or cancelled
  construction, CoreJ2K's internal pooled buffer may return only through
  finalization.
- Use a cancellable CoreJ2K entry point if one returns raw components.
  Otherwise, check cancellation before and after the call and in copy loops.
  The library call is then uninterruptible, but the preflight bounds how long
  it can take. Caller cancellation still gives late reads no persistence
  authority.
- Remove the native decoder entirely. That means `OpenJpegDecoder`, the
  deployment-fault exception and its tests, `eng/build-openjpeg.py`,
  `eng/OpenJpeg.targets`, `third-party/OpenJPEG/`, its notices and the CMake pin.
  Remove the C compiler prerequisite from the build documentation. JPEG2000 then
  decodes on every platform .NET runs on. Fixture generators may still use
  their own encoders.
- Accept CoreJ2K's concealment of truncated or missing data. Do not attempt
  strictness through its logging or options. Any exception the decoder throws,
  other than cancellation or out-of-memory, is a decode failure, because no
  pixels exist to show.
- Keep the preflight, and recalibrate its allocation estimate against CoreJ2K's
  allocation pattern rather than OpenJPEG's. That includes the per-precinct
  arrays in `PktDecoder` and the per-block `CBlkInfo` arrays allocated before
  the inclusion test. CoreJ2K's own `DecoderLimits` may be applied as well, but
  the bound must not depend on it.
- The preflight no longer requires every tile to be present, a final EOC, or a
  tile-part to lie wholly inside the stream. It still parses and bounds every
  header that is present. For allocation estimates it counts every tile in the
  SIZ grid, using main-header coding for tiles that are absent, so a missing
  tile cannot lower the bound.
- JPEG no longer requires the EOI trailer, and it accepts an incomplete-input
  result that delivered rows, as Skia's viewer-style partial decode does.
- A successful decode of incomplete or damaged bytes is an ordinary success.
  Its mips and summary are persisted under the existing raw and processed
  ownership rules. This is deterministic for immutable assets and a fixed
  processor version. Changing decoders changes processed output, so increment
  the private region processor version.

Unchanged from 0027:

- The resource bounds: compressed length, dimensions, JP2 box structure,
  coding-metadata budgets, layer, decomposition and marker limits, and the
  supported color layouts. Exceeding them, or an unsupported layout, is still
  a decode failure.
- The omission of the face under 0024 when decode fails.
- Owned RGBA with RGB beneath alpha 0 kept intact.
- Area-averaged mips and the 1x1 summary.

These bounds exist to keep the render process alive against hostile metadata,
not to judge whether an image is correct. Remembering deterministic decode
failures is a separate question. This record leaves their current handling
unchanged.

## Consequences

The map shows a damaged texture as damaged, close to what the viewer shows,
instead of leaving a gap. Missing data typically appears as dark or blurred
regions, and it pulls the area means and the 1x1 summary toward it, as it does
in the viewer.

The build loses its native toolchain, patch, shim, provenance and platform
limit. Hostile input is parsed by memory-safe managed code: a malformed stream
throws an exception rather than corrupting memory. The truncation sweep is
removed. Truncation tests turn into checks that a partial stream decodes and
stays within its bounds, rather than checks that it fails.

Costs:

- CoreJ2K's speed on our texture sizes is unmeasured. A slow full decode would
  cost time on processing, not on reuse, because immutable mips are cached in
  memory and in private region files.
- CoreJ2K's allocation loops cannot be cancelled, so a render that is
  cancelled mid-decode finishes that one bounded decode first.
- N1 leaves failure-path pooled memory to the finalizer.
- The preflight must track CoreJ2K's allocation pattern. A CoreJ2K upgrade means
  re-checking the estimate along with the Halcyon snapshot.

Pixels need not match the viewer exactly. Viewers use different decoders and
partial-stream policies, and this record requires only that we decode what is
present. Damage that leaves every length consistent still decodes as a
plausible image, as 0027 already acknowledged, and no check now attempts to
detect anything beyond that.

If a future read path could deliver short data as success, these assumptions
fail. That would be a transport defect to fix at the read, not in the decoder.

## Evidence

- WHIP framing: [AppendableByteArray.cs:93-105](../../../halcyon/src/Halcyon.Whip.Client/AppendableByteArray.cs),
  Halcyon HEAD `0b343db2`, clean in that path.
- Chattel local store: [AssetStorageSimpleFolderTree.cs](../../../chattel/Source/Chattel/AssetStorageSimpleFolderTree.cs).
  The read and `ProtoException` removal are around lines 71-100, and the
  non-atomic `CreateNew` write is near line 139. Chattel HEAD `fa1b7d5`, clean.
- CoreJ2K facade versus raw components, and the alpha-0 probe results:
  [decode evidence](../execution/brief-01-decode-evidence.md), CoreJ2K revision
  `f5895ac7f8371d6cf1c23828516c66675e07a87a`.
- Superseded reasoning and mechanisms:
  - [review 03a findings](../execution/brief-01-review-03a-findings.md) F1, F2
    and N1, and review 03c F1 as cited in 0027;
  - `third-party/OpenJPEG/`, `eng/build-openjpeg.py`, `eng/OpenJpeg.targets`;
  - `Source/Anaximander/Texture/OpenJpegDecoder.cs`, `Jpeg2000Preflight.cs` and
    `BoundedTextureDecoder.cs`;
  - `Source/UnitTests/Rendering/TextureTruncationSweepTests.cs` and
    `NativeCodecAvailabilityTests.cs`.
- Owner direction recorded 2026-11-17 in this record's Context.
- Pending:
  - implementation;
  - a preflight estimate recalibrated against CoreJ2K's allocations, shown to
    reject the 03a F1 precinct and layer-by-block bombs before allocation;
  - partial-decode fixtures;
  - alpha-0 RGB preserved through the raw component path;
  - a full-decode timing measurement at the 4096 by 1024 bound.
