Brief/stage/task: Brief 01 / step 4 sculpts / bounded sculpt geometry (mesher, bounded asset cache, pure codec, renderer branch, fixtures).

Goal and completion condition: a prim whose ExtraParams carry a valid sculpt
reference (types 1-4: sphere, torus, plane, cylinder; mirror/invert flags) renders
through the single existing renderer as coarse triangle geometry built from its
decoded sculpt map, with the same face/UV/depth/alpha/visibility path as parametric
prims. Invalid, unsupported, missing, oversized or failed sculpts (and type 5 mesh,
which is step 5) are omitted: never a box fallback, never cached as success.
Done when the checks below pass and the findings you know of are listed for review.

Profile and effort: Coding worker, high effort (new fault surface; adversarial
review follows from a separate fresh context).

Inputs (read first): AGENTS.md; ADR 0024, 0026, 0027; docs/execution/brief-01.md;
brief-01-texture-contract.md ("Sculpt geometry must consume decoded coordinate RGB
with sculpt-specific integer sampling..."); brief-01-source-evidence.md section
"Color and sculpt decoding" (Firestorm llvolume.cpp semantics; pinned viewer
`../viewers/phoenix-firestorm` at f0d759899192a4e33269a879aae299b4f1a7c76b,
read-only); tests/fixtures/brief01/{README.md,expected.json,sculpts/**};
Source/Anaximander/Geometry/{ExtraParams,GeometryMesh,ParametricMesher}.cs;
Texture/BoundedTextureDecoder.cs (DecodedTexture = owned unassociated RGBA, RGB under
alpha 0 preserved, rows top to bottom); Texture/TextureCache*.cs (asset fetch,
in-flight sharing, raw-persistence authority and cancellation rules you must mirror).

Prerequisites already verified: steps 1, 2 and store (ADR 0024-0026); step 3 is complete
with fresh reviews 03a-03d dispositioned (see brief-01.md). Git state: all step 3 work is
STAGED in the index (not yet committed, the owner decides); your changes must remain
unstaged working-tree changes, so `git diff` (unstaged) shows only your work. Never run
git add, commit, stash, reset, checkout or clean. The container-free suite passed 248/248 and the
focused filter below 193/193 before you start. The native decoder library already exists under
artifacts/native; `mise run build` reuses it. A separate fresh-publish integration run is using an
exported copy elsewhere under artifacts/brief-01/; do not touch artifacts/brief-01/step3-*.

Writable paths (exclusive, all NEW unless noted):
- Source/Anaximander/Geometry/SculptMesher.cs
- Source/Anaximander/Geometry/AssetGeometryCache.cs (bounded LRU by asset id plus
  type/mirror/invert, in-flight sharing, failures never memoized as success)
- Source/Anaximander/Geometry/GeometryCodec.cs (pure versioned, checksummed-by-caller
  bounded encode/decode of GeometryMesh; validate counts, indices, finiteness, trailing
  bytes before allocation. NOT wired into the region store; coordinator integrates)
- Source/Anaximander/Texture/TextureCache.Sculpt.cs (a new partial; may add a method that
  reuses the existing fetch/raw-persistence/in-flight machinery to return the decoded
  sculpt map. Do not edit the existing TextureCache*.cs; request changes from root)
- Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs (only the sculpt branch at the
  `assetShape.HasValue` skip; you are the sole OBBRenderer editor during step 4)
- Source/UnitTests/Geometry/SculptMeshTests.cs, Source/UnitTests/Rendering/SculptRenderTests.cs,
  Source/UnitTests/Geometry/GeometryCodecTests.cs (new)

Read-only/shared: everything else, notably Texture/BoundedTextureDecoder.cs,
OpenJpegDecoder.cs, Jpeg2000Preflight.cs, TextureMip*.cs, FaceTextureSampler.cs,
SurfaceRasterizer.cs, TextureCache.cs/.Region.cs, ProcessedData/**, Anaximander.csproj,
docs/**, tests/fixtures/**, existing tests. Do not touch the .vscode folder, bin/,
configuration, maps, caches, Halcyon or viewer repositories.

Contracts to preserve: GeometryMesh convention (normalized local positions, outward CCW,
image-row UV, Face = TE ordinal; sculpts have TE face 0); one renderer, no option; omit
if uncertain; terrain doubles, TE bytes, coordinate/UUID contracts, png-v1 untouched;
decoded RGB is coordinate data: never premultiply, never area-average, never use color
mips; late/cancelled reads have no persistence authority; deterministic disposal.

Semantics to implement and prove with fixtures (from the pinned viewer, verify yourself):
RGB byte/255-0.5 = local XYZ; integer grid samples; sphere pinches both poles at the
central X; X wraps for sphere/cylinder/torus, Y wraps only for torus; clamp unwrapped
endpoints to the last sample; mirror negates local X; mirror XOR invert reverses
horizontal sampling and winding must stay outward-facing; grid size is bounded and
derived from map size/aspect (document your chosen bound, e.g. at most 32x32 samples);
orientation proved with the asymmetric plane fixtures and `plane-alpha-zero-16.jp2`
(RGB under alpha 0 must still drive geometry). Degenerate or non-finite geometry,
maps that are not 8-bit 3/4-component RGB(A), or sizes outside the existing decoder
limits are omitted.

Required checks and output paths: new tests green; then the focused run (use the
explicit snapshot env, never legacy bin; output under artifacts/brief-01/step4/):
`HalcyonLibraryRoot=$PWD/artifacts/vendor/halcyon/captured-02 HalcyonSnapshotId=14ace1aadbe68a937e4791a79bfe471e1ca9afa36def8d6f8af7893e4ad667a9 mise exec -- dotnet test Source/UnitTests/IntegrationTests.csproj -c Release --filter 'TestCategory=Rendering|FullyQualifiedName~ShapeMeshTests|FullyQualifiedName~Sculpt|FullyQualifiedName~GeometryCodec|FullyQualifiedName~Texture|FullyQualifiedName~NativeCodec' --logger 'trx;LogFileName=step4.trx' --results-directory artifacts/brief-01/step4`
(the baseline before your changes is 193/193 with the NativeCodec tests included). Include: renders (via Fixtures.Review
pngs) of an asymmetric plane, sphere, torus, and mirror/invert variants with pixel
assertions from independent oracles (not by calling the code under test); omission
tests for corrupt/truncated/missing/oversized maps, wrong type and mesh type 5; a test
that a failed or cancelled sculpt load is retried and never memoized as success; a
cancellation test with concurrent callers; GeometryCodec round trip plus forged
count/index/NaN/trailing-byte rejection.

Out of scope, return to coordinator: wiring GeometryCodec into the region store or bumping
the processor version, ADR 0028 text (coordinator writes it from your report), mesh/material
(step 5), any change to existing shared files, builds in parallel with other agents,
commits.

Return: changed files; decisions with source evidence (cite viewer file and lines); exact
commands and results; fixture and image paths; failures, unknowns and review risks.
Do not commit or broaden scope. Report an interface conflict before editing outside
your assigned paths. Do not spawn further agents.
