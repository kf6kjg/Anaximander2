# Review 05b findings (step 5b materials: legacy lookup, source-texel alpha mask)

Fresh reviewer, no worker history. Candidate: frozen snapshot `artifacts/brief-01/step5b-source` (paths below are relative to
that snapshot unless noted). Evidence base: source reading of every candidate file and test listed in the packet, the pinned
Firestorm (`f0d75989`) and current Halcyon sources, and two scratch computations outside the repository
(`/tmp/claude-1000/-home-kf6kjg-develop-dev-halcyon-Anaximander2/61b1df50-b444-41f7-9348-77676497ac4e/scratchpad/r05b`).
I did not build the repository or run its tests. The trx claim was verified: `artifacts/brief-01/verify/after-5b.trx` has
646 total, 646 passed, 0 failed. I did not re-run the worker's 16 mutation checks and did not build a private harness for
the parser (rate limit interruption); parser conclusions are from reading plus the existing seeded tests.

No High findings. One Medium (a deliberate decision that rests on a misreading of the viewer), the rest Low/Info.

## Findings

### F1 Medium: partial-alpha mask faces are omitted, but the viewer has one clear rule (alpha blend with combined alpha)
- Where: `Texture/MaterialLookup.cs:331-335` (`PartialMask`), comment at `:332-333`; test
  `UnitTests/Rendering/MaterialLookupTests.cs:115-127`, `MaterialRenderTests.cs:177-188`; assignment decision list.
- Requirement: ADR 0024 omit-if-uncertain is only justified when the viewer rule is genuinely uncertain.
- Evidence (pinned Firestorm). The two paths do not disagree:
  - Deferred (`llvovolume.cpp` genDrawInfo, the `mat && sRenderDeferred` block, about 6795-6830): a non-fullbright material face with
    `te color alpha < 0.999` is registered `PASS_ALPHA`; a fullbright MASK face that is not opaque is also `PASS_ALPHA`.
  - Forward (`else if (mat)` block, about 6866-6885): `if (te->getColor().mV[3] < 0.999f) mode = DIFFUSE_ALPHA_MODE_BLEND;` happens
    before `if (mode == MASK) registerFace(PASS_ALPHA_MASK)`, so a partially transparent face never reaches the mask pass. The
    only code that applies a mask to `vertex alpha * texture alpha` (the lightAlphaMask shader) is reached at alpha >= 0.999,
    where the product is the texture alpha. The later `mat && MASK` branches (about 6963, 6985) are unreachable because every
    `mat != null` face is consumed by the earlier `if (mat && deferred...)`/`else if (mat)` branches.
  - `PASS_ALPHA` batches use `mat->getShaderMask(DIFFUSE_ALPHA_MODE_BLEND)` (`llvovolume.cpp:5319`), i.e. the blend variant; in
    `materialF.glsl` the cutoff discard (`:540-543`) is compiled only for MASK and the output alpha is
    `diffcol.a * vertex_color.a` (`:768`). The rigged path (`llvovolume.cpp:5836-5863`) states the same rule: MASK is kept only
    when `te alpha >= 0.999`, otherwise alpha pass.
  - Conclusion: for TE alpha in (0, 0.999) the viewer draws a mask-material face as an ordinary alpha-blended face with
    `texture alpha * TE alpha` and NO cutoff. That is exactly `FaceMaterial.Plain` (step 3 combined alpha). The worker's statement
    "forward masks after multiplying vertex alpha" is not supported for faces below 0.999.
- Owner loses: every tinted/faded mask-material face (including TE alpha 254/255, i.e. 0.996, which `OpaqueFaceAlpha = 0.999f`
  catches) is omitted although the viewer shows it. This is the common "glass-like fence at 50%" case.
- Suggested check: change `Resolve` so a Mask material with `face.RGBA.A < 0.999` returns `Plain`; keep `Mask` only at
  `>= 0.999` (which in practice means byte 255 = 1.0). Test: mask material, TE alpha .5, alpha-mask.jp2 renders identically to the
  blend material render (compare `MaterialRenderTests` blend oracle). Then `TryEffectiveThreshold` only ever sees 1.0 (see F9).
  If the owner prefers to stay conservative, record the decision as "viewer rule known, deliberately not implemented", not as
  "viewer paths disagree".

### F2 Low (owner-visible): modes none and emissive keep ordinary alpha; the viewer draws them opaque
- Where: `Texture/MaterialLookup.cs:325-330`.
- Evidence: `pipeline.cpp getPoolTypeFromTE`: for a material with mode 0 (none) or 3 (emissive) `alpha = color_alpha`, i.e. an RGBA
  texture is NOT sent to the alpha pool; the material pool draws it opaque (`materialF.glsl` uses diffuse alpha only for BLEND
  transparency, MASK discard, and as the emissive mask for EMISSIVE). `llvovolume.cpp:4806` (picking) treats none/emissive as
  `ignore_alpha`. So at TE alpha >= 0.999 the viewer shows the texture opaque, including the RGB under alpha 0 (hidden
  picture RGB). The code draws the texture-alpha-weighted result (holes, partial transparency).
- Consequence: under-draw in exactly the direction ADR 0024 prefers (never promote alpha 0 RGB), but not "confirmed harmless":
  a normal/specular-mapped prim whose RGBA texture was set to mode none renders with holes/transparent regions here and solid in
  the viewer. At TE alpha < 0.999 the viewer blends with texture alpha for all modes, so `Plain` is exact there.
- Suggested: record this in ADR 0030 as a deliberate under-draw, with the none/emissive-on-RGBA case named; optionally an
  explicit render fixture (alpha-mask.jp2, mode none) pinning the current behavior so a later change is deliberate.

### F3 Low: unknown/missing material id omits the face; the Halcyon-served viewer sees "no entry"
- Where: `MaterialLookup.cs:323`. Halcyon logs `ORPHANED Material` (`RenderMaterialsModule.OnObjectAdded`) and the viewer
  gets no entry for such an id, so it renders the face as a no-material face (alpha-blended or auto-masked at 0.33 by
  `LLFace::canRenderAsMask`). Omission is conservative and matches the packet; note only that the viewer shows something.
  `RenderMaterials.GetMaterial` (which returns blend default for unknown ids) is not on the served path.
- Halcyon also prunes unreferenced materials (`RemoveMaterial` in `RenderMaterialsModule`), so the 256-entry/64 KiB limits
  should not trip on legitimate data (worst legitimate entry is about 29 tags, so 256 entries is about 7,400 of 8,192 fields;
  tight but consistent).

### F4 Low: the cutoff comparison is not exactly the viewer's float comparison for about half the cutoffs; and the viewer filters first
- Where: `MaterialLookup.cs:349-356` (byte compare), `MaskVariant.cs:49`.
- Evidence: the viewer computes `minimum_alpha = cutoff * (1.f/255.f)` (`llvovolume.cpp:5433`) and discards when
  `diffcol.a < minimum_alpha` (`materialF.glsl:541`). In float32, `c*(1/255f)` exceeds the correctly rounded `c/255` for 126 of
  the 256 byte values (computed in scratch: e.g. 3, 6, 7, 12-15, 24-31, 48-63, 96-...), so on hardware whose unorm conversion
  is correctly rounded a texel with alpha exactly equal to the cutoff FAILS in the viewer for those cutoffs. The code (and the
  contract, fixtures and tests) say "equality passes". Whether the real GPU path agrees is hardware dependent; the fixture
  cutoff 128 should be checked explicitly if the owner cares (not computed here).
- Separately, the viewer applies the cutoff to the GPU-filtered (bilinear/mip) alpha, so under minification the viewer shows
  coverage of the filtered-alpha-above-cutoff region, whereas this model gives the source-texel pass fraction (alpha-mask.jp2:
  mean 111.75 < 128, a fully minified viewer would draw nothing, this draws 50%). That is the owner-chosen model (assignment
  decision 5), correct for magnified/medium views; worth one sentence in ADR 0030.
- Suggested: document as "byte compare, equality passes; viewer float rounding may differ at boundary cutoffs".

### F5 Low: omission log lines are misattributed and noisy
- Where: `Renderers/OBBRenderer/OBBRenderer.cs:542-546`. `if (materials.Malformed) LOG.Warn(...)` fires for any omitted face of a
  prim whose blob was ever found malformed, including faces omitted for PBR (checked before the parse) or by default mode, and
  once per omitted face per prim per render at Warn level. Parse failure is attributable only through `material.Reason == MalformedBlob`.
- Suggested check: log by `material.Reason`; warn once per prim (a flag on `PrimMaterials`), debug per face. Test with PBR face
  plus malformed blob.

### F6 Low: no cancel-on-last-waiter; one decode per (asset, cutoff) is unshared
- Where: `Texture/TextureCache.Mask.cs:283-359`. A mask flight whose waiters all left still runs read + full decode + reduction to completion in a shared
  decoder slot (bounded by the 60 s deadline); the 5a review F10 asked for the opposite for meshes. Same as the color path, so
  consistent, but masks multiply it: k distinct cutoffs on one texture means k full-resolution decodes (up to about 1 s and
  140-250 MB transient each at 4096x1024) while the shared decoder limit is 4 by default. The LRU is bounded (1024 variants of
  at most 5.5 KB each, about 5.6 MB) and failures are not memoized (sound).
- Not a correctness issue. Suggested: if tile time on cut-out-heavy regions matters, a per-asset in-flight decode shared
  across thresholds is the contract's allowed optimisation (contract "Exact source-texel mask reduction", last paragraph).

### F7 Info: what the coordinator must get right at the two hooks
- `TextureCache.Mask.cs:294` (memory hit) and `:311` (shared load done for a live caller) are the correct points, equivalent to
  `GetAsync`'s `scope?.Use` sites (`TextureCache.cs:67, 87`). Not marked and easy to miss:
  1. `GetMaskAsync` has no processed-store lookup before the lock/flight (color path does `scope.TryGet` first, `TextureCache.cs:53-59`).
     A store hit must (a) seed the memory LRU, (b) register use, (c) never start a flight. Because several thresholds share ONE
     store value per texture, a hit must decode the grouped payload (`MaskVariantCodec.Decode`) and seed or select only the
     requested threshold; any threshold absent from the group is a miss, not an omission.
  2. Hook 1 runs inside `lock (_gate)`; `scope.Use` must not call back into the cache or block.
  3. The scope must retain the variant object (immutable), so LRU eviction cannot lose a used variant; at commit it merges
     variants per texture into one sorted group <= 16 (`MaximumVariants`) and decides what to do on overflow (omit the extra
     request, never substitute an unmasked variant).
  4. `RememberMask` (`:362`) is called under the gate before the waiter is released; a late sole waiter that cancels still seeds
     memory (tested), so the scope must register only at hook 2 after `ThrowIfCancellationRequested()`, as placed.
  5. ProcessorVersion bump and a distinct kind number; `MaskVariantCodec.Decode` must be wrapped so any `InvalidDataException`
     degrades to a miss like the color path.

### F8 Low: MaskVariantCodec is nearly store-ready; minor hardening
- Sound: magic and version, count 1..16, sorted strictly ascending thresholds >= 1, level count <= 6, extents checked against the
  remaining bytes and the 32-per-axis bound before every slice/allocation, trailing bytes rejected, chain structure through
  `TextureMipBuilder.ValidateLevels`, total size bound (`MaximumBytes` 87,6xx bytes).
- Weak points (none exploitable beyond a wrong picture, and the store already checksums): (a) `Validate` checks only the alpha
  reduction, within `children` units, so a forged parent may disagree with zero children by up to 1; RGB under alpha 0 is not
  required to be zero, so a forged payload can carry non-mask RGB in transparent cells (invisible, but the codec's own
  doc says mask variants carry no rejected RGB); (b) variants of one texture are not required to share one chain shape; (c) the
  threshold is not tied to the content. Suggested: require RGB == 0 where alpha == 0, require all variants in a group to share
  level dimensions, add a test for each. Encode/decode round trip, truncation at every length and forged coverage are tested.

### F9 Low: tests are good but a few gaps remain
- `TryEffectiveThreshold` is only ever reached with face alpha exactly 1.0 (partial alpha is omitted earlier; byte alpha 254 is
  already < 0.999), so its non-1.0 branches (and the brute-force test over 7 face alphas) are dead in production. If F1 is
  taken, it becomes entirely trivial; remove or keep deliberately.
- Missing: (1) a service-level case (no published-service test renders a mask face; same status as sculpts, state it in the
  record); (2) no real-asset corpus (existing known limitation F5 of 03c); (3) mask + TE rotation/negative repeat/planar
  mapping (sampler is shared, but the mask chain with non-square NPOT sources through the sampler is untested; the NPOT oracle
  only checks the builder); (4) a malformed Materials blob with valid unreferencing faces is tested for mesh only, not for
  parametric or sculpt; (5) an explicit test that a prim with no Materials and no PBR id is pixel-identical to the 5a snapshot
  (the plain-vs-blend render comparison at `MaterialRenderTests.cs:84` is the closest, and is good); (6) a TimeoutException
  from `GetMaskAsync` propagating through the renderer (as for colors) is not asserted.
- Oracles: independent (hand-built protobuf writer, brute-force area oracle, fixture expected.json values, arithmetic pixel
  expectations) and not derived from the code under test. Mutation sweeps by the worker not re-run by me.

### F10 Info: behavior change for prims without a Materials blob
- `PrimMaterials.Resolve` (`MaterialLookup.cs:313`) now omits any face with a nonzero PBR `RenderMaterialID` even when the prim has
  no Materials blob; this is a change from 5a for such prims, intended by the contract ("PBR identity omits"), and it
  applies to all three prim kinds. For prims whose faces carry no material or PBR id the result is `Plain`, the texture path is
  unchanged (`OBBRenderer.cs:561`), and the parse never runs (`ParseCount == 0`). Confirmed by the snapshot diff against 5a (only
  `PrimMaterials` plumbing, the Resolve call, the Mask branch and the drain line differ).

## Question-by-question

1. Hostile input, MaterialBlob (`MaterialBlob.cs`): sound.
   - Length is checked `length > rest.Length` in `ulong` before the cast (`:205`), so no checked-arithmetic hole; slices never
     exceed the remaining span; varints are bounded to 10 bytes with the 10th byte limited to bit 64 (`:233-241`); tag
     > uint.MaxValue rejected; field 0 and wire 3/4/6/7 rejected; truncated fixed32/64 rejected; blob > 64 KiB rejected before
     any parse; entries and total fields counted before use, cancellation observed on every tag, so work is O(8192 fields).
     Recursion does not exist (fixed depth 3; skipped length-delimited bodies are never entered), so `MaxNesting` (4) is a
     vacuous limit, harmless. Duplicate keys, duplicate known fields per message, missing key/value and `Guid.Empty` keys are
     rejected; unknown fields of wire 0/1/2/5 are skipped. A rejected blob yields an empty dictionary (no partial result).
   - Matches Halcyon: `RenderMaterial` fields `[ProtoMember(19)] byte DiffuseAlphaMode`, `[ProtoMember(20)] byte AlphaMaskCutoff`
     (varints), `RenderMaterials.[ProtoMember(1)] Dictionary<Guid, RenderMaterial>`; Guid halves as two fixed64 in
     `Guid.ToByteArray()` order (asymmetric fixture agrees with the contract and the generator; the README's quoted Halcyon
     commit/path is older than the current `src/Halcyon.Framework/RenderMaterials.cs` at `f32e463`, but the field numbers are unchanged).
     Fields 1 and 7 of the material are nested bcl.Guid messages and fields 2-12 floats; all are skipped correctly. All three
     fixtures and `truncated.pb` are read by the production reader and cross-checked with expected.json; every proper prefix of
     mask128.pb is rejected.
   - Lazy parsing: parse happens at the first face that has a nonzero legacy id and no PBR id (`MaterialLookup.cs:316-321`); the
     result (including failure) is memoized for the prim, so no later face can see a different outcome; zero-id faces never
     depend on it. The only misattribution is the log text (F5). Cancellation during a lazy parse throws out of `Resolve` (and
     therefore out of the render), never an omission.
2. Mask correctness (`MaskVariant.cs`): sound. Integer weights (`wx*wy` on the common grid; each cell's total area is
   `width*height`), passes decided on straight source alpha `>= threshold` with threshold = `max(1, cutoff)`, rejected texels add
   area only (no RGB), passing RGB averaged by area, alpha = round-half-up of `255*passed/area` computed in `long` (max about
   2.1e9, no overflow), levels built from the unrounded sums, level dimensions identical to `TextureMipBuilder` (same
   formula; asserted by the NPOT oracle test), equality passes, alpha 0 never passes (threshold 0 throws). Verified by reading
   against the brute-force oracle and the fixture arithmetic (1/2 and 1/4). Averaged alpha is never used. The only open item is
   the viewer's own float rounding and filtering (F4). `TryEffectiveThreshold` itself is correct for its domain.
3. Renderer integration: one function (`GetFaceTextureAsync`, `OBBRenderer.cs:529`) serves parametric, sculpt (face 0 before the
   map read) and mesh; TE face index is `entry.GetFace((uint)face)` with default-face inheritance by LibreMetaverse (tests cover
   inherited, explicit zero and PBR identity through the real wire format). Omissions (PBR, malformed, unknown, mode 4, mode > 4)
   are decided before any asset read (assets.Reads asserted zero). `AllMeshFacesInvisible` evaluates `Resolve` for the eight
   possible faces, mirrors the static conditions of `GetFaceTextureAsync`, and cannot change 5a behavior except to skip the read when
   every face is omitted; Resolve there may trigger the (memoized) parse earlier, harmless. BLANK texture under a mask is
   `Texture.DEFAULT` (opaque), matching the viewer's non-alpha-texture-becomes-none rule (`llvovolume.cpp:2491-2505`). Tint and
   TE alpha are applied by the unchanged sampler (alpha 1.0 only for masks). Sampler: nearest sample from the level selected by
   footprint, partial level alpha is blended; that is the ADR 0027 area model and is what makes a mask face show gray-ish partial
   alpha at minification.
4. Cache/concurrency/authority (`TextureCache.Mask.cs`): sound. In-flight sharing under `_gate`; the creator's token is added
   before the gate is released, so the persistence check in the flight (under the gate) cannot miss it; persistence only if some
   waiter token is still uncancelled at the boundary, and not after `ct` (stop/deadline) is cancelled; the earlier sculpt-cache
   "late joiner gets a spurious cancel" race cannot occur because no flight is cancelled on waiter departure (cost: F6);
   decoder semaphore is acquired outside the try and released in `finally`, taken after the read completes so no slot is held
   across I/O (no deadlock with color/sculpt/mesh loads, which take a slot only for decode); failures never memoized (tested for
   missing, corrupt, transport); LRU bounded with trim on capacity change; `DrainMasksAsync` added to `FinishDisposalAsync`
   after the other drains and before the semaphore/stop source are disposed; `GetMaskAsync` throws `ObjectDisposedException` once
   disposal begins, so no flight can start after the drain snapshot. Hook points: see F7. Codec: see F8.
5. Test quality: see F9; 646/0 confirmed. The new fixtures (MaterialBlobTests, MaterialLookupTests, MaskVariantTests,
   MaskVariantCodecTests, MaskCacheTests, MaterialRenderTests) read as independent-oracle tests with boundary coverage of every
   documented limit. I did not run the mutation checks or per-class counts (the trx test names did not carry class names).

## Examined and found sound (summary)
Protobuf limits/overflow/duplicate handling; GUID byte layout; mode/cutoff byte bounds; Resolve ordering and memoization;
omit-before-read ordering; BLANK handling; mask reduction exactness and chain shape; hidden-RGB rejection; cache sharing,
cancellation, authority, drain, no-memoize; codec framing and size bounds; no change for faces without material ids.

## Suggested dispositions
F1 take the viewer rule (or record the decision correctly); F2/F4 documentation in ADR 0030; F5 fix logging; F7 hand to
coordinator as written; F8 cheap hardening; F6/F9 optional.
