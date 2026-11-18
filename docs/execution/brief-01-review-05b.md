# Review packet 05b: step 5b materials (legacy material lookup, alpha-mask cutoff from source texels)

Fresh adversarial reviewer, no worker history. You review only. Write only the new file
`/home/kf6kjg/develop/dev_halcyon/Anaximander2/docs/execution/brief-01-review-05b-findings.md`.
Do not edit implementation or tests, build the repository, run its tests, commit, push, or spawn
agents. Scratch experiments live outside the repository (the session scratchpad; Python with -I; a
scratch C# harness is fine if it does not touch the repository) and may only read repository files.

## Candidate (frozen snapshot, read THIS copy, not the live checkout)

`/home/kf6kjg/develop/dev_halcyon/Anaximander2/artifacts/brief-01/step5b-source`, an export of the git
tree in `artifacts/brief-01/step5b-source.tree` (HEAD `1a478fa` plus steps 5a and 5b). Another worker
edits the live checkout concurrently to fix review 05a findings in the mesh files, OBBRenderer's mesh
branch and the simplifier; ignore those changes and the 5a fix areas. Claimed result for the snapshot:
container-free suite `artifacts/brief-01/verify/after-5b.trx` (verify against the trx; expect 646 tests,
0 failed).

## Read first

AGENTS.md; docs/execution/brief-01.md (all, especially ADR 0028/0029 sections, owner decisions and
review dispositions); docs/execution/brief-01-step5b-assignment.md (the contract the worker was given
and the coordinator decisions); docs/execution/brief-01-mesh-material-contract.md sections "Material
lookup and bounded protobuf plan", "Exact source-texel mask reduction and interfaces" and "Cache,
durable format and authority"; docs/execution/brief-01-texture-contract.md; ADR 0024, 0027, 0028;
tests/fixtures/brief01/{README.md,expected.json,materials/**,textures/alpha-mask.jp2,fence-cutout.jp2}.
Candidate files (snapshot): Texture/{MaterialBlob,MaterialLookup,MaskVariant,MaskVariantCodec,
TextureCache.Mask}.cs, TextureCache.cs (drain hook), Renderers/OBBRenderer/OBBRenderer.cs (per-prim
PrimMaterials, GetFaceTextureAsync, AllMeshFacesInvisible), UnitTests/Rendering/{MaterialBlobTests,
MaterialLookupTests,MaskVariantTests,MaskVariantCodecTests,MaskCacheTests,MaterialRenderTests}.cs.
Pinned viewer (read-only): /home/kf6kjg/develop/dev_halcyon/viewers/phoenix-firestorm at
f0d759899192a4e33269a879aae299b4f1a7c76b (llvovolume.cpp alpha-mode/cutoff handling, llmaterial*.h/cpp,
lltextureentry, deferred/materialF.glsl, lightAlphaMaskF.glsl). Halcyon (read-only):
/home/kf6kjg/develop/dev_halcyon/halcyon OpenSim/Framework/RenderMaterials.cs and where Materials and
MaterialID are written.

## Deliberate decisions to judge (not to merely accept)

- Partial face alpha: a mask-mode face with TE alpha below 0.999 is OMITTED (the viewer paths disagree:
  deferred draws it alpha-blended, forward masks after multiplying vertex alpha). Is omission the right
  call under ADR 0024, or is there a viewer-accurate rule the worker should have followed? What does
  the owner lose?
- An unknown legacy material id omits the face (the viewer would fetch and fall back to no material);
  default mode (4) and modes above 4 omit; PBR identity omits; mode none/emissive/blend keep ordinary
  combined alpha (viewer "none" ignores diffuse alpha: confirm the consequences).
- Alpha 0 never passes; the effective threshold is max(1, cutoff); mask alpha is round(255*pass area/area);
  RGB of passing texels is averaged by area (not alpha-weighted).
- A mask load re-reads and re-decodes the asset per distinct cutoff (bounded LRU of 1024).

## Questions

1. Hostile input: the hand-written protobuf reader (MaterialBlob). Try to break limits (nesting, varint,
   lengths, counts, 64 KiB cap, 256 entries, 8192 fields), checked arithmetic, duplicate/unknown fields,
   wire types, field numbers, huge lengths, recursion, cancellation; and whether lazy parsing (once per
   prim, only if a face references a material) can hide or misattribute errors across faces. Does it match
   Halcyon's actual serialization (RenderMaterials/protobuf-net DTOs: field numbers 19 DiffuseAlphaMode and
   20 AlphaMaskCutoff, bcl.Guid layout as two fixed64)? Check the existing fixtures against Halcyon source.
2. Mask correctness: is the source-texel reduction exactly the fraction of ORIGINAL texels passing,
   including NPOT sizes and fractional edge cells, with the same level dimensions as the color chain,
   no use of averaged alpha, no RGB leakage from rejected texels, equality passing, and correct alpha
   encoding? Look for off-by-one in threshold byte units versus the viewer's float cutoff normalization
   (cutoff/255, `a < minimum_alpha`), TE alpha interaction, and the TryEffectiveThreshold math.
3. Renderer integration: all three prim kinds go through one function; check texture-entry face index
   mapping for meshes/sculpts/parametric, default-face inheritance, how the blank texture id is treated,
   tint/alpha application, the mask face's sampler (mips, selection by footprint), the omission paths
   being decided before asset reads (and correctly after), AllMeshFacesInvisible's interaction with 5a
   code, and any change in behavior for prims WITHOUT materials (must be none).
4. Cache/concurrency/authority: TextureCache.Mask.cs in-flight sharing, last-waiter cancel race (earlier
   reviews found one in the sculpt cache), raw persistence authority (live waiter only; none after stop),
   shared decoder slot use and deadlock/starvation risk with texture, sculpt and mesh loads, disposal drain,
   failure memoization (must not), LRU bound and memory, the two marked COORDINATOR HOOK points (are they
   at the right places for registering used variants with the region scope; anything the coordinator
   might get wrong), MaskVariantCodec readiness for a processed-store kind (validate-before-allocate,
   trailing bytes, forged coverage, version, grouping, size bound).
5. Test quality: oracles independent of the code under test; the worker's 16 mutation checks (all killed);
   identify gaps (service-level, real-asset corpus, TE edge cases, malformed Materials with valid faces).

For each finding: severity, path:line (in the snapshot), violated requirement, evidence, concrete
suggested check. State what you examined and found sound. Return promptly after writing the file;
reply with a short summary (severity, location, one line each).
