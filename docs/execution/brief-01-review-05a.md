# Review packet 05a: step 5a mesh assets (high-LOD parser, simplifier, cache, renderer branch)

Fresh adversarial reviewer, no worker history. You review only. Write only the new file
`/home/kf6kjg/develop/dev_halcyon/Anaximander2/docs/execution/brief-01-review-05a-findings.md`.
Do not edit implementation or tests, build the repository, run its tests, commit, push, or spawn
agents. Scratch experiments live outside the repository (the session scratchpad directory; Python
with -I; a scratch C# harness is fine if it does not touch the repository) and may only read
repository files.

## Candidate (frozen snapshot, read THIS copy, not the live checkout)

`/home/kf6kjg/develop/dev_halcyon/Anaximander2/artifacts/brief-01/step5a-source` is an export of git
tree recorded in `artifacts/brief-01/step5a-source.tree` (HEAD `4b08a7b` plus all of steps 1-5a). Another
worker is editing the live checkout concurrently for step 5b (materials); ignore its changes. Claimed
results for the snapshot: container-free suite recorded in `artifacts/brief-01/verify/after-5a.trx`
(verify against the trx; it should show 0 failed).

## Read first

AGENTS.md; docs/execution/brief-01.md (all, especially ADR 0028/0029 sections, review dispositions);
docs/execution/brief-01-step5a-assignment.md (the contract the worker was given and the
coordinator decisions that settle it, including the deliberate deviations: strict zlib completeness
kept because the viewer fails truncated blocks, but trailing bytes after the zlib stream and after the
LLSD array ignored as the viewer does; absent normals published as zero normals with planar faces
omitted; budget-exhausted exact partial accepted if within caps);
docs/execution/brief-01-mesh-material-contract.md (proposed contract; the material sections are step 5b);
ADR 0024, 0026, 0029; docs/execution/brief-01-source-evidence.md "Mesh assets and material masks";
tests/fixtures/brief01/{README.md,expected.json,meshes/**}. Candidate files: Geometry/{MeshLimits,
MeshLlsdReader,MeshAssetParser,MeshSimplifier,MeshGeometryBuilder,AssetGeometryCache,GeometryCodec}.cs,
Texture/TextureCache.Mesh.cs, TextureCache.cs (drain hook), Renderers/OBBRenderer/OBBRenderer.cs (type-5
branch), UnitTests/Geometry/Mesh*Tests.cs, UnitTests/Rendering/MeshRenderTests.cs. Pinned viewer
(read-only): /home/kf6kjg/develop/dev_halcyon/viewers/phoenix-firestorm at
f0d759899192a4e33269a879aae299b4f1a7c76b (indra/llprimitive/llmodel.cpp, indra/llmath/llvolume.cpp
unpackVolumeFaces, indra/llcommon/llsdserialize.cpp unzip_llsd, indra/newview/llmeshrepository.cpp).
Halcyon (read-only): ../halcyon OpenSim/Region/CoreModules/Capabilities/InventoryCapsModule.cs and
OpenSim/Region/Framework/Scenes/SceneObjectPartMeshCost.cs.

## Questions

1. Hostile input (the parser of untrusted assets is this stage's main risk). Try to find any input
   that makes the LLSD scanner, header/descriptor logic, inflate, face-slot decoding, builder or
   simplifier allocate far more than the limits imply, loop or recurse excessively, overflow (int/uint/
   checked arithmetic, offset+size, counts x element size), throw something not converted to an omission,
   hang cancellation, or paint the map with huge-bounds garbage. Check every limit is enforced before
   allocation and inside the work loops. The `LoadMeshAsync` exception filter maps unexpected exceptions
   to an omission: is that hiding real bugs or unsafe (cancellation vs OOM vs IO)? Consider zlib bombs
   with high ratios, fragmented streams, nested/duplicate LLSD keys, huge map/array counts, UTF-8 keys,
   NaN/Inf/denormal domain values, degenerate/duplicate/out-of-range indices, vertex counts at the caps,
   many faces (slot count), empty faces, and descriptor overlap/out-of-file offsets.
2. Viewer faithfulness: re-derive from the pinned viewer (a) high_lod selection and offset origin,
   (b) strict zlib completeness vs trailing bytes, (c) face ordinals and NoGeometry semantics,
   (d) position/normal/UV decoding and domains, (e) mirror/invert handling, (f) rigged/skinned detection,
   (g) the maximum version check, (h) what the viewer does for faces with empty TriangleList and for
   bad mesh data generally (omit whole prim vs draw rest?). Report any place the implementation draws
   something the viewer would not, or omits something the viewer draws.
3. Simplifier: is the exact planar-patch collapse truly coverage-preserving (silhouette, holes, UV
   field, material/face boundaries, orientation, winding), deterministic, and bounded? Look for
   counterexamples (non-manifold fans, T-junctions, duplicate vertices at seams, near-degenerate
   triangles, integer-exactness assumptions on float inputs, quantized normal equality). Does cleanup
   (dedup/merge identical vertices) alter shading or UV seams? Is the result for large curved meshes
   acceptable (omission vs aborting the tile)?
4. Cache/concurrency/authority: TextureCache.Mesh.cs and AssetGeometryCache for in-flight sharing keyed by
   (asset, detail), last-waiter cancel race (the step 4 reviewer found one in the sculpt path; confirm
   the same class of bug is absent here), raw persistence authority (only a live waiter; none after
   stop), shared decoder semaphore usage and starvation/deadlock with texture and sculpt loads,
   disposal drain ordering, memoization of failures (must not), immutability and aliasing of cached
   meshes under per-instance mirror/invert, LRU bounds.
5. Renderer integration: the type-5 branch (transform/scale/rotation/root rotation identical to other
   prims, off-region skip correctness, detail tier from footprint, face ordinals to TE and visibility
   rules of ADR 0024, planar-mapped faces omitted when normals are absent, the Materials blob left
   unread, raster budget with thousands of meshes, large heavy curved meshes aborting a tile).
6. Test quality: are oracles independent of the code under test? Which of the worker's 31/38 killed
   mutations matter and which survivors (ring winding, old-fan positivity, seed orientation, 64-fan cap,
   boundary lock, decode-loop cancellation at one site) hide real risk? Name gaps.

For each finding: severity, path:line (in the snapshot), violated requirement, evidence, concrete
suggested check. State what you examined and found sound. Return promptly after writing the file;
reply with a short summary (severity, location, one line each).
