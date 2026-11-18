# Review packet03a: bounded decoder and area mip core

Fresh Deep/adversarial review, without worker history. Read AGENTS.md and
external Brief01/EXECUTION; ADR0024/25/26/27, docs/execution/{brief-01,
brief-01-texture-contract,brief-01-decode-evidence}.md. Candidate HEAD4b08a7b
plus current listed files. Freeze excludes disjoint active sampler work.

Frozen review scope:
- Texture/BoundedTextureDecoder.cs, TextureMip.cs, TextureMipBuilder.cs,
  Texture.cs, TextureSummaryCodec.cs; cache ct-forwarding and ProcessorVersion2.
- UnitTests/Rendering/TextureDecodeTests.cs; TextureDetailTests.cs core methods
  (FenceHoles test waits for sampler), existing TextureTests/RegionReuse boundary.
- Fixtures tests/fixtures/brief01 with native decoder expected.json.

25focused tests passed with zero warnings/errors: `step3-results/step3-decoder.trx`.
Filter TextureDecodeTests|TextureTests|TextureDetailTests except FenceHoles.
Source geometry native94 and service28 passed at checkpoint before these edits.
Independent evidence proved pooled Skia decoder alias, alpha0 Copy RGB loss and
reduced JP2 mean mismatch; production now uses owned direct full component bytes.

Contract: compressed8MiB, axis4096,pixels4Mi, tilecomponents4096, per-call estimated
memory192MiB+owned component/RGBA arrays; no claim of whole-process cap. Strict
bounded JP2 box/color/channel/codestream layout preflight; gray1/2+RGB3/4 verified
unsigned8 unsubsampled, no unsupported ICC/palette metadata. Full native decode
with deterministic Dispose, cancellation, thread1. JPEG headers and SKCodec
complete Success. Unsupported/malformed/oversized decode fails retryably; OCE and
OOM not swallowed; transport layer errors retain prior output. No Halcyon edits.

Mips immutable straightRGBA, image rows from top, aspect-aware power2 dims1..32.
Each sourcepixel contributes exact integer-overlap weights to finest grid;
unrounded premultiplied RGB/alpha/source-area sums reduce to parents, quantized
only per publishedlevel. Original alpha>=250 fraction retained. 1x1 summary
matches previous opaque means. Validate complete chain and bounded serialized
payloadTXM2 on load; ProcessorVersion2 invalidates old summaries, png-v1 unchanged.
No retained native bitmap/data facade or sourceRGBA in LRU.

Adversarial priorities: before-allocation metadata/integer bounds (including nested
JP2/ICC/SIZ/component/tile cases), truncation success, ownership/returnedpool alias,
sourceRGBA immutability, alpha0 and NPOT area preservation, hidden-picture leakage,
serial payload forgedlevels/counts/NaN/trailingbytes, CT/resource drains. Existing
raw/processed persistence authority must remain intact. Sampler/UV/raster code is
being changed by another owner and is OUTOFSCOPE until next review.

No implementation edits, builds/tests, commits or spawns. Own NEW
brief-01-review-03a-findings.md only. Report severity,path:line,requirement,evidence,
suggested meaningful check. Read actual source and retainedresults, not just this
packet. Return findings promptly so worker can resolve while sampler proceeds.
