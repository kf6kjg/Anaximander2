# Review packet 04a: ADR 0028 decoder rework (managed CoreJ2K, partial decodes are successes)

Fresh adversarial reviewer, no worker history. Write only the new file
`docs/execution/brief-01-review-04a-findings.md`. Do not edit implementation or tests, build, run
tests, commit, or spawn agents. The tree is frozen for you. Scratch experiments must live outside
the repository (use the session scratchpad directory, Python with -I) and write nothing in it.

Read first: AGENTS.md; ADR 0028 (the OWNER's decision: do not argue with it; review whether it is
implemented correctly and safely); ADR 0024, 0026, 0027 (0027's decoder part is superseded);
docs/execution/brief-01.md (last sections); brief-01-decode-evidence.md; brief-01-review-03a-findings.md
(F1 allocation bombs remain a LIVE requirement; F2 concealment and 03c F1 truncation are now
deliberately dropped). Candidate: HEAD 4b08a7b plus the index (step 3, still containing superseded
native files that the working tree deletes) plus the working tree: use `git diff HEAD` and
`git status`; the effective files are Texture/{CoreJ2kDecoder,Jpeg2000Preflight,BoundedTextureDecoder,
Texture,TextureCache*}.cs and UnitTests/Rendering/{Jpeg2000Streams,CoreJ2kAllocationTests,
TexturePartialDecodeTests,TextureDecodeTests,TextureDecoderAbuseTests}.cs. Claimed results:
container-free suite 383/383 (`artifacts/brief-01/verify/after-0028.trx`; verify against the trx).
Pinned CoreJ2K source: artifacts/brief-01/decode-probe/CoreJ2K (rev f5895ac7f8371d6cf1c23828516c66675e07a87a).

Questions:
1. Hostile input (the 03a F1 requirement). Can ANY input accepted by Jpeg2000Preflight make CoreJ2K
   allocate far more than the preflight's budget, loop for a very long time, recurse deeply, or throw
   something other than an Exception the decoder wrapper converts (OutOfMemory, StackOverflow,
   non-InvalidData surprises)? Check the allocation sites the worker cited (PktDecoder restart,
   fillPrecInfo, CBlkInfo per-layer arrays created before the inclusion test, QCD/QCC arrays, pooled
   InterleavedImage rounding, input stream copies) and the cost model constants. Try to build an
   under-estimated stream (tile grids, odd origins, many layers, many components, COC/QCC overrides per
   component, POC/PPM/PPT/RGN/CRG markers, packed headers, multiple tile-parts per tile, sub-sampled components,
   16-bit depth, signed data, ROI, precinct sizes at the extremes). Use real measurement where you can
   (a scratch C# or Python harness outside the repo; do not build the repo).
2. Concurrency: default maxDecoders of 4 times the per-decode 192 MB budget; is there a path where decode
   memory per process can exceed a sane bound given TextureCache and the sculpt cache's own semaphore of 2?
3. Partial-decode semantics vs ADR 0028: any case where a decode "succeeds" but produces wrong dimensions,
   layout, alpha handling or stale pooled-buffer content (N1/ pooled int[] reuse across decodes; component
   plane reuse; RGB under alpha 0 must stay intact; gray/gray+alpha mapping; image.Width mismatch); any case
   where a failure is wrongly turned into success or a success wrongly into failure (cancellation vs
   InvalidData vs OOM). Is raw/processed persistence authority unchanged (late/cancelled reads gain none)?
   Is ProcessorVersion 3 sufficient and do old v2 files degrade correctly?
4. JPEG path: Skia scanline decode accepting partial rows; undelivered rows black, alpha forced 255; bounds,
   disposal of SKCodec/SKBitmap, hostile headers (dimensions, progressive, animated, EXIF orientation,
   ICC, CMYK), behavior with zero rows.
5. Removal: confirm no native decoder remains in source/build/publish plumbing (csproj, mise, .github,
   deploy, eng, release tooling) and that nothing else in the repo still assumes the native library
   (docs excepted: the coordinator updates docs). Report stale references.
6. CoreJ2K's process-global logger prints warnings per damaged texture: judge severity and whether anything
   in the service output or tests is affected.
For each finding: severity, path:line, violated requirement, evidence, concrete suggested check. State what
you examined and found sound. Return promptly after writing the file.
