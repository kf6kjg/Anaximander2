# Review 03a: bounded full decoder and area mip core

Fresh independent source review of packet `brief-01-review-03a.md`, candidate
HEAD `4b08a7b` plus its frozen decoder/mip/cache changes. Read the application
instructions, external Brief01/EXECUTION, ADR0024–27, texture/decode contracts,
actual implementation and fixtures, the retained native probe, and pinned
CoreJ2K source under `artifacts/brief-01/decode-probe/CoreJ2K/` (revision
`f5895ac7f8371d6cf1c23828516c66675e07a87a`). Sampler and renderer changes are
excluded. No implementation changes, builds, tests, commits or delegation were
performed. This report is the only file written.

The retained `step3-results/step3-decoder.trx` records 25 executed/passed tests,
zero failed. These results do not exercise the two decoder boundaries below.
This review does not substitute source inference for a runtime reproduction.

## F1 — High: SIZ bounds leave a coding-metadata allocation bomb

**Location:** `Source/Anaximander/Texture/BoundedTextureDecoder.cs:165–190`,
especially the unconditional transition into `J2kImage.FromBytes` at line46.

**Requirement:** preflight untrusted allocation-bearing metadata; bounded full
decode/cancellation; omit unsupported or excessive inputs. The documented192MiB
figure is an estimate, not a process cap, but coding metadata must still have
a practical bound before the decoder allocates it.

**Evidence:** `PreflightCodestream` checks SIZ and the final two EOC bytes only.
It does not inspect main-header or tile/component COD/COC overrides. Pinned
`DecoderLimits.cs:204–212` estimates only output samples and a largest-tile
sample buffer. It never accounts for precinct, code-block or layer metadata.
`HeaderDecoder.cs:1634–1649` accepts65535 layers and up to32 decomposition
levels. `PktDecoder.cs:374–395` computes precinct counts from coding metadata,
allocates reference arrays and **two arrays per precinct**, then calls
`fillPrecInfo`. The permitted4096×1024 single-tile, four-component SIZ passes
the current image estimate at128MiB. A zero-decomposition COD with explicit1×1
precincts can instead request4,194,304 precincts per component. The two
per-precinct array families alone exceed hundreds of MiB for one component,
before `fillPrecInfo`, other components and pixel storage. These allocation
loops have no cancellation checks. Compressed-size and tile-component caps
do not prevent this.

A second multiplier is independent of precinct count:
`PktDecoder.cs:1011–1018` constructs `CBlkInfo` **before** testing whether that
block is included. `CBlkInfo.cs:110–114` allocates four `int[nl]` arrays plus
an `int[nl][]` array per encountered block. At65535 layers this is about1.5MiB
per block on x64; a modest tile with many4×4 blocks can exhaust memory from
a small packet header. `DecoderLimits.Strict` does not constrain this product.
OOM deliberately propagates in the application, so this can terminate a
render/process rather than produce the promised retryable decode failure.

**Suggested fix/check:** preflight effective coding parameters in both main
and tile headers, including component overrides, and bound decomposition,
precinct count, code-block count and layers×blocks/metadata bytes with checked
arithmetic before entering CoreJ2K. A conservative whitelist is acceptable.
Do not check only the default COD because COC/tile COD can reintroduce the
same values. Use small injectable budgets and an isolated process to verify
early rejection of excessive precincts and layer×block products, while valid
corpus images still decode. Avoid intentionally allocating the full bomb in
the shared test process. Include a cancellation/drain check around the bound.

## F2 — High: a returned image does not establish complete JPEG2000 decode

**Location:** `Source/Anaximander/Texture/BoundedTextureDecoder.cs:46–49` and
`:165–168`.

**Requirement:** malformed/truncated images fail retryably, uncertain prim
visibility is omitted, and decode failures never gain raw/processed success
authority. Full-resolution means every original source pixel is decoded, not
concealed from missing packets.

**Evidence:** the application checks only SIZ, a final EOC byte pair, and the
returned dimensions/component depths. CoreJ2K's `FromBytes` does not return a
completion result. Its pinned `FileBitstreamReaderAgent.cs:478–484` explicitly
accepts EOC while tiles remain missing; `:584–641` catches EOF during tile-part
reading, logs truncation and returns from construction. `:2254–2257` and
`:2710–2713` catch EOF during packet reading and return without propagating
failure. `:2870–2876` supplies an empty block for missing data;
`StdEntropyDecoder.cs:604–607` treats zero layers as zero-valued decoded
coefficients. Detected entropy errors also follow a concealment path at
`:758–778`. None of these conditions is exposed by the application's output
shape/depth checks. The final EOC test can be satisfied by appending `FF D9`
to a truncated stream. JP2 lengths can be adjusted to keep the outer box
preflight valid. The current incomplete-input test removes the JPEG trailer;
it does not challenge this JPEG2000 recovery behavior.

Consequently the selected API can treat a partial/recovered reconstruction
as a successful texture; `TextureCache.LoadAsync` can then persist the raw
asset and remember its mips, and a successful render can store them durably.
The source establishes that recovery is enabled and unobserved; the exact
smallest successful truncation mutation still needs the runtime check below.

**Suggested fix/check:** enforce codestream tile-part extents and required
tile/part coverage before decode, and obtain a reliable per-decode failure
signal for packet/entropy truncation or concealment. EOC/PSOT validation alone
does not cover malformed packet headers or concealed entropy errors. Do not
use mutable process-global logging as completion authority. Add native cases
that remove packet bytes and reappend EOC, declare PSOT beyond the payload,
remove a later tile, and corrupt a packet while preserving its outer lengths.
Require `TextureDecodeException`, retry on the next read, zero raw writes and
no processed entry; a valid multilayer/multitile control must still pass.

## N1 — Resource limitation to resolve or explicitly retain

The application deterministically disposes a **returned** `InterleavedImage`,
and its owned component/RGBA copies avoid the demonstrated Skia pool alias.
However pinned `J2kImage.cs:354` rents the output through an internal
`InterleavedImage`; cancellation/decoding exceptions after this allocation
escape before the application's `using` receives it. Its `finally` at
`:462–478` closes only `invWT`, and the internal image's buffer then waits for
`InterleavedImage` finalization (`Util/InterleavedImage.cs:121–126`). This is
managed pooled memory, not an undisposed application-native bitmap. It does
limit any claim that all decoder buffers drain deterministically on failure.
When selecting the F1/F2 remedy, also ensure the decoder returns its output
buffer on failed/cancelled construction; a controlled cancellation after
allocation should verify this without forcing GC as the normal cleanup path.

## Other reviewed boundaries

No separate defect found in exact area accumulation: the overlap denominator
is a power of two, all bounded sums stay exactly representable before final
division, parents reduce unrounded sums, alpha-zero RGB contributes no visible
color, and original-source alpha>=250 counts remain independent of mips.
NPOT fractional edges and one-axis chains are handled. The published arrays
are defensive immutable copies and no source RGBA/native facade enters the LRU.

TXM2 rejects oversized/truncated/trailing payloads, invalid counts, nonfinite
or out-of-range coverage, non-power-of-two extents, incomplete/duplicate
chains and wrong lengths. Allocation is bounded even before the final chain
validation. ProcessorVersion2 and existing region/raw authority paths remain
in place. Existing cancellation/reuse tests were read; their retained passes
do not establish cancellation within the decoder's unchecked allocation loops.

**Disposition:** decoder-boundary changes and focused native failure/resource
checks are needed before accepting this frozen scope. Release this review
freeze on delivery of the report; coordinator owns reassignment and fixes.
