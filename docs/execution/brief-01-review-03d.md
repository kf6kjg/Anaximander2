# Review packet 03d: follow-up on review 03c fixes (F1-F4)

Fresh adversarial reviewer, no worker history. Write only the new file
`docs/execution/brief-01-review-03d-findings.md`. Do not edit implementation or tests,
build, run tests, commit, or spawn agents. The tree is frozen for you. You may run a
read-only scratch experiment (outside the repo, e.g. a Python `-I` ctypes harness against
the built `artifacts/native/openjpeg-2.5.4-linux-x64/libanax_openjp2.so`) as the 03c reviewer did.

Read first: AGENTS.md; ADR 0027; docs/execution/brief-01.md (last two sections);
brief-01-review-03c-findings.md; third-party/OpenJPEG/{README.md,anax-strict-packet-bounds.patch}.
Candidate: HEAD 4b08a7b plus the working tree (`git diff HEAD`, `git status`).
Focused run claimed 193/193: `artifacts/brief-01/verify/verify1.trx` (verify against the trx).

Scope and questions:
1. F1 closure. Is the strict-mode patch (bio.c/bio.h/t2.c) correct and sufficient? Think about:
   valid streams that legitimately end a header exactly at the tile-part end (false rejection,
   including EPH/SOP, empty packets, byte stuffing 0xFF, last packet of a tile-part, tiles with
   zero-length precincts, multiple layers/resolutions, progression orders other than the default);
   truncation that still succeeds (try to find one with your own sweep on a stream with different
   structure than the worker's three, e.g. RPCL/PCRL/CPRL progression, precinct partitions, 1 layer,
   gray, 4 components); any other path where concealed or zeroed data returns success. Does the
   build script apply and pin the patch correctly (exact context, checksum recorded in provenance,
   rebuild invalidation)?
2. F2 closure. Re-derive circular and linear cap UVs yourself from the pinned Firestorm
   (`../viewers/phoenix-firestorm`, f0d759899192a4e33269a879aae299b4f1a7c76b,
   indra/llmath/llvolume.cpp) and judge whether ParametricMesher.AddCap and the new goldens
   (ShapeMeshTests) and render tests (TextureSamplingTests) are right and whether the oracle is
   genuinely independent. Cover twisted/tapered/skewed and hollow circular caps if you can.
3. F3 closure: the native-library probe/exception (OpenJpegDecoder, BoundedTextureDecoder,
   Texture.FromAsset, OBBRenderer): can the new exception be swallowed anywhere, does a transient
   failure get cached, can concurrent first use race, does it change ADR 0024-0026 behavior?
4. F4: SONAME, hidden visibility (are all needed opj_*/anax_* symbols still exported and used by
   the P/Invoke declarations?), commit/CMake checks, non-x64 skip.
For each finding: severity, path:line, violated requirement, evidence, suggested check. State what
you examined and found sound. Return promptly after writing the file.
