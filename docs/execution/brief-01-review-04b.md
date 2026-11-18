# Review packet 04b: step 4 sculpts

Fresh adversarial reviewer, no worker history. Write only the new file
`docs/execution/brief-01-review-04b-findings.md`. Do not edit implementation or tests, build, run
tests, commit, or spawn agents. The tree is frozen for you. Scratch experiments live outside the
repository (session scratchpad, Python with -I).

Read first: AGENTS.md; ADR 0024, 0026, 0027, 0028; docs/execution/brief-01.md (last sections incl.
"Step 4 implementation report"); brief-01-step4-assignment.md (the contract the worker was given);
brief-01-source-evidence.md "Color and sculpt decoding"; tests/fixtures/brief01/{README.md,expected.json}
(sculpt contracts; the fixtures were corrected by the coordinator to the viewer's bottom-row-first
convention). Candidate: HEAD 4b08a7b plus the index (step 3) plus the working tree; the step 4 files are
untracked or modified: Geometry/{SculptMesher,AssetGeometryCache,GeometryCodec}.cs,
Texture/TextureCache.Sculpt.cs, TextureCache.cs (DrainSculptsAsync in FinishDisposalAsync),
Renderers/OBBRenderer/OBBRenderer.cs (sculpt branch), UnitTests/Geometry/{SculptMeshTests,GeometryCodecTests}.cs,
UnitTests/Rendering/SculptRenderTests.cs, and the fixture changes. Claimed: sculpt/codec filter 110/110,
container-free suite 383/383 (`artifacts/brief-01/verify/after-0028.trx`; verify against the trx). The pinned
viewer (read-only): ../viewers/phoenix-firestorm at f0d759899192a4e33269a879aae299b4f1a7c76b,
indra/llmath/llvolume.cpp and indra/llimage/llimagej2c*.cpp.

Questions:
1. Semantics vs the viewer: re-derive sculpt vertex generation yourself (sculptGenerateMapVertices,
   sculpt_calc_mesh_resolution, sculpt_sides, createSide quad pattern, normals/pole/seam handling,
   mirror/invert/reverse sampling, type 1-4 wrapping and pole pinch, the bottom-row-first decoded rows
   (llimagej2coj.cpp / ckdu), RGB byte*(1/255)-0.5, and the area gate / placeholder behavior). Are the
   mesher's grid size cap of 16 sides, omit-instead-of-placeholder, and viewer-quirk-faithful seam
   normals defensible under "coarse geometry, omit if uncertain"? Is winding (inside-out for invert and
   default plane/cylinder/torus) really what the viewer draws, and does the top-down rasterizer's
   up-facing cull match the viewer's backface rule so that culling here equals invisibility there?
   If any sculpt type, flag or axis is mirrored/rotated against the viewer, say so with the viewer lines.
2. Fault/omission: type 5 and non-prim shapes, wrong asset type, 1/2-component maps, tiny/huge maps, bad
   ExtraParams, missing assets, decode failures (now partial decodes succeed per ADR 0028), transport errors;
   no box fallback; nothing cached as success for failures; retried each render. Cancellation: shared in-flight
   flights keyed per asset/type/flags, last waiter cancels, late callers; persistence authority of raw
   reads; DrainSculptsAsync in disposal (races, double dispose, deadlock); the second semaphore of 2 vs
   decoder limits; LRU key and thread safety; memory ownership (are meshes immutable, any shared mutable
   arrays, large allocations per map).
3. Renderer integration: OBBRenderer sculpt branch bounding-sphere skip, face-0 TE sampling, planar/default
   mapping, interaction with visibility (ADR 0024), the raster work budget (a region with many sculpts),
   transform handling (scale, rotation, root rotation) identical to parametric prims, off-region skipping
   correctness (could it skip a visible prim?). GeometryCodec: validate-before-allocate, index/NaN/trailing
   bounds, endianness, versioning (it is NOT yet wired into the store; judge readiness for wiring with
   a processor-version bump).
4. Test quality: are oracles independent of the code under test (the 112 fixture probes, closed-form plane
   oracle, face-up renders)? Any test that cannot fail, or that depends on timing? Name gaps.
For each finding: severity, path:line, violated requirement, evidence, concrete suggested check. State what
you examined and found sound. Return promptly after writing the file.
