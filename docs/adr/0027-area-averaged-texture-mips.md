# 0027. Sample bounded area-averaged texture mips

- Status: Accepted
- Date: 2026-11-17
- Recorded: 2026-11-17
- Kind: Change
- Implementation: area-averaged texture mips
- Supersedes: [0017](0017-skia-ownership-and-png-zoom-caches.md), only retention of one decoded color per texture
- Superseded by: [0028](0028-decode-textures-as-stored.md), only the decoder choice and decode-completeness requirements; the mip, sampling, texture-entry and store decisions here stand; [0065](0065-viewer-terrain-composition-and-detail-textures.md), only the 1x1 mean as the terrain level and the 32 cap for the four terrain slots with environments enabled (they keep mips to 64 per axis, sampled at the level closest to the pixel's footprint); prim textures and the classic terrain path are unchanged
- Extended by: [0093](0093-a-cell-size-instead-of-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize`, a prim's picture keeps the levels its face needs at that size, not 32 texels a side, and a cell takes the mean of the picture over it, not one texel. The default is this record as written

## Context

Triangle faces now have texture coordinates. One average color hides cut-outs
and repeated patterns. Sparse downscaling can reveal pictures absent from the
original full-resolution view. The owner selected shared RGBA mips capped around
32 pixels per axis, built by area averaging, with the 1x1 mean retained as the
terrain/summary level. A reduced JPEG2000 reconstruction is not necessarily an
area mean: the native hidden-picture probe produced 130.5 instead of exact128.

The pinned AssetTools/Skia facade also has unsuitable ownership behavior for this
pipeline. Native probes reproduced a live bitmap aliasing an array returned to
the pool, and Copy discarding coordinate RGB beneath alpha0. Sculpts need that
RGB independently of alpha. These are reasons to avoid the facade in rendering,
not authorization to modify Halcyon or its library snapshot.

## Decision

Decode full-resolution JPEG2000 through an application-private native OpenJPEG
2.5.4 library (BSD-2-Clause, pinned source archive and checksum in
`third-party/OpenJPEG/`), built from source for Linux x64 by `eng/build-openjpeg.py`
with the CMake pinned in `mise.toml`, and bundled with build/publish output.
A small checksum-pinned patch (`third-party/OpenJPEG/anax-strict-packet-bounds.patch`,
SHA-256 `342543a8d211c856e8c1fc474ce8e425375d44334256f351509a1c20adcb077a`, applied exactly by the build script and recorded in the
provenance JSON) makes strict mode fail when a packet header needs bits beyond
the end of the tile-part data: unpatched OpenJPEG 2.5.4 reads such bytes as zeros,
i.e. empty packets, so a stream truncated at a packet boundary decodes
"successfully" (the exhaustive truncation sweep fixtures fail
without the patch). The library gets a unique SONAME and hidden symbol visibility.
Strict mode, one codec/stream/image per call, no process-global logger state,
caller-owned RGBA output, deterministic native disposal and cancellation checked
at stream callbacks and copy loops. Each call verifies the library version and
struct ABI through a small guarded shim before use. Preflight compressed length,
JP2 box extents/structure/color metadata, codestream SIZ and effective main/tile/
component coding metadata (decomposition levels, precinct and code-block counts,
layers x blocks) with checked arithmetic and small injectable budgets before the
codec allocates, and require complete tile coverage and error-free native decode.
JPEG uses bounded header/codec checks and requires complete successful decode.
Unknown color layouts and malformed or oversized inputs are retryable decode
failures, omitted for prim faces under [0024](0024-top-down-visibility.md);
transport failures remain render failures.

CoreJ2K was evaluated first and rejected: it conceals truncated or corrupt
packets and returns a successful image, bounds only output samples (not coding
metadata allocations), and its Skia facade has the pooled-buffer alias noted
above. Those are findings of the earlier review. The cost of the replacement is a
native build prerequisite (CMake and a C99 compiler) and a Linux x64-only decoder;
other platforms fail decode as retryable rather than falling back.

Retain managed immutable RGBA mip levels, 1x1 through at most32 in either axis,
with source-aspect-aware dimensions. Every original source pixel contributes
through exact area weights, including non-power-of-two sizes and fractional cell
edges. Accumulate premultiplied color and alpha without intermediate byte
rounding; publish straight RGB plus mean alpha only after reduction. OpaqueShare
continues to mean original-source fraction alpha>=250/255. Never retain decoded
native images or substitute sparse sampling/reduced wavelet reconstruction.

Geometry UVs use an explicit image-row convention. Apply effective TE repeats,
including negative values, centered rotation, offsets, tint and alpha by a
transform equivalent to the viewer's native transform followed by V conversion.
Planar mapping uses local positions/normals and prim scale. Select a mip no finer
than projected pixel density after that transform; sample color/alpha and height
at the same covered pixel center. Fully transparent samples make no fragment;
opaque and translucent passes agree on sampled alpha. Existing terrain depth,
water, edge ownership, work limits and sorted transparency remain in force.

The 1x1 level preserves summary use and the bounded asset-ID LRU/in-flight model.
Growing the processed texture payload increments the private region processor
version, so older files recompute. Validate every level and all payload lengths
before reuse. The flat region format and png-v1 zoom format remain unchanged.
Raw and processed persistence keep existing successful-caller and render-commit
ownership; cancelled or late reads gain no authority.

Structural completeness (tile-part extents and coverage, packet data present for
every required packet, no native error or warning) is the integrity check. JPEG2000
carries no checksum, so damage inside code-block bytes that leaves all lengths
consistent cannot be detected and decodes as a plausible image; a tail replaced
by zero bytes of the same length is likewise undetectable.

A missing, unloadable or ABI/version-incompatible native library (or one lacking a
required export) is a deployment fault: it raises a distinct exception, fails the
render visibly, is never cached, and recovers once repaired. Only non-Linux-x64
hosts fall back to per-asset retryable omission.

## Consequences

Large faces and cut-outs gain detail without increasing public tile resolution.
The32-axis cap deliberately limits unrepeated large-face detail; increasing it
needs measured benefit and a processor-version change. A full decode is paid per
successful processing operation, then immutable mips are reused in memory and
private region files. Resource bounds omit unusually large/unsupported assets
instead of granting untrusted metadata unlimited allocations. Texture-mip alpha
cannot reconstruct material cutoff coverage; step5 must reduce cutoff-selected
original texels separately, rather than thresholding these averaged values.

## Evidence

- [Decode probes and pinned source](../evidence/texture-decoding.md).
- [Texture contract](../evidence/texture-averaging.md) and
  [fixtures/provenance](../../tests/fixtures/geometry/README.md).
- Implementation fixtures include NPOT area weights, hidden pictures, repeats,
  cut-outs, alpha0, transformed coordinates, corrupt headers and restart reuse.
  Completion and visual/native/integrated checks are recorded separately.
