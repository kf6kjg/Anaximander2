# Review packet 03c: step 3 follow-up (decoder replacement and sampler/cap fixes)

Fresh adversarial review with no worker history. You are a reviewer: write only
the new file `docs/execution/brief-01-review-03c-findings.md`. Do not edit
implementation or tests, build, run tests, commit, or spawn agents. Read actual
source, not just this packet.

## Read first

`AGENTS.md`; external `../anaximander2-design-briefs/{01-shape-approximation-beyond-obb,EXECUTION}.md`;
ADR 0024, 0026, 0027; `docs/execution/brief-01.md`, `brief-01-texture-contract.md`,
`brief-01-decode-evidence.md`; the prior findings
`brief-01-review-03a-findings.md` and `brief-01-review-03b-findings.md`.

## Candidate

HEAD `4b08a7b` plus the uncommitted working tree (`git status`, `git diff HEAD`).
Frozen for this review: coordinator makes no edits until findings are delivered.
Focused run: `artifacts/brief-01/resume/resume3.trx` (log `resume3.log`) - the
coordinator reports the result in the handoff message; treat it as a claim and
verify against the trx.

## What changed since the earlier reviews

1. **03a F1/F2/N1 (decoder).** CoreJ2K was replaced by a pinned, application-private
   native OpenJPEG 2.5.4 (`third-party/OpenJPEG/`, `eng/build-openjpeg.py`,
   `eng/OpenJpeg.targets`) called from `Texture/OpenJpegDecoder.cs`, with
   `Texture/Jpeg2000Preflight.cs` bounding effective coding metadata before the
   codec runs, and `BoundedTextureDecoder.cs` orchestrating. New fixtures:
   `UnitTests/Rendering/TextureDecoderAbuseTests.cs` (precinct/layer/decomposition
   bounds, truncation and PSOT/missing-tile/packet corruption, cancellation after
   native allocation, valid multitile/multilayer control).
2. **03b F1** lower-cap U mirrored: `Geometry/ParametricMesher.cs` `AddCap`,
   golden in `UnitTests/Geometry/ShapeMeshTests.cs`, render oracle
   `InvertedLowerCapPreservesViewerTransparentLeftAndOpaqueRight` in
   `TextureSamplingTests.cs`.
3. **03b F2** missing/clear faces consuming raster budget, **F3** finite negative
   seam index: `OBBRenderer.cs`, `SurfaceRasterizer.cs`, `FaceTextureSampler.cs`
   with tests in `TextureSamplingTests.cs`.
4. The linked-prim pixel expectation changed 84 -> 76 (`PixelTests.cs`); 03b
   independently derived 76 as the correct area-mean.

## Questions to answer

- Does each prior finding's remedy actually close it? Try to break each with an
  input the fixtures do not cover. Specifically: any JPEG2000 input that reaches
  `opj_decode` with an unbounded allocation; any truncated/concealed stream that
  returns success; any path where native image/stream/codec leaks on throw or
  cancellation; callback/GCHandle lifetime and re-entrancy; marshalling
  correctness of the hand-declared structs against OpenJPEG 2.5.4 headers
  (field order/size/padding on linux-x64) and the shim guards; whether
  `opj_set_warning_handler` treating every warning as failure is too strict for
  valid corpus-like inputs or fails open anywhere.
- Build/supply chain: `eng/build-openjpeg.py` pinned checksum/provenance,
  lock handling, tarball extraction safety, no writes outside its output, no use
  of legacy `bin/`, notices copied into publish output (`Anaximander.csproj`),
  behavior on non-Linux-x64.
- Lower-cap fix: verify against pinned Firestorm `f0d759899192a4e33269a879aae299b4f1a7c76b`
  (`indra/llmath/llvolume.cpp` cap code). Also check the **circular-path** caps
  (`flip: !circular` on the top cap), cut caps and hollow caps - 03b F1 asked for
  these to be checked and the current fixtures cover only linear box/cylinder.
  Report whether circular/top-cap U/V also disagree with the viewer.
- Regression risk to ADR 0024/0025/0026 invariants (omit-if-uncertain, no
  success cache for failures, late reads without persistence authority,
  one renderer) from the diff.

## Output

For each finding: severity, `path:line`, violated requirement, evidence, a
concrete suggested check. Say explicitly when an area was examined and found
sound. Return promptly after writing the file.
