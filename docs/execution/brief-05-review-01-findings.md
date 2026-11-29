# Brief 05 review 01: T1 generator, species table, tree template builder

- Reviewer: fresh session, no author history. Read only, except this file.
- Candidate: `brief/05-linden-plants` at HEAD `08c5851` plus untracked `eng/plant-templates/**`,
  `Source/Anaximander/Plants/**`, `Source/UnitTests/Plants/**` and `docs/adr/0039-…`. No tracked file changed.
- Spec: `../anaximander2-design-briefs/05-linden-plants.md` (Geometry, Texture and alpha, Pipeline fit, T1 row).
- Viewer evidence: `../viewers/phoenix-firestorm` at `e5a7184ae263644d4d65d0c6d0a9ab227f9696b8` (HEAD verified;
  its only dirty entry, a staged `indra/mac_crash_logger/.DS_Store` deletion, was already there and lies outside the
  generator's checked paths).

Counts: blocker 0, high 0, medium 4, low 7, nit 5.

## Checks run

| Check | Result |
| --- | --- |
| `python3 eng/plant-templates/generate.py --viewer ../viewers/phoenix-firestorm --check --build-dir <scratchpad>` | identical, sha256 `f31f144f…cdd22`, 36 s; viewer tree unchanged afterwards; harness wrote nothing to stderr |
| Independent oracle (scratchpad `oracle.py`, about 100 lines of numpy written from reading `llvotree.cpp`; shares no code with the generator): recomputes `genBranchPipeline` at rest (LL row-vector matrices, `a*b` = apply a then b, `droop+25`, `constant_twist = 360/branches`, `(S32)branches` loop, `trunk_depth \|\| scale==1` length/aspect rule, 70.5° trunk turn, `Rz(90)` root, istream integer truncation) directly from `trees.xml`, plus the noise-free 5-slice ring profile | all 21 species: segment and leaf counts equal; every matrix row, origin, length, width, centre, heading and side within 4.4e-6 absolute; ring Z/radius/V equal |
| All 18 numeric tree parameters, names and UUIDs, all 21 species, against `trees.xml` (`depth`/`trunk_depth` truncated) | 0 mismatches |
| Grass: 6 species' names, UUIDs, `blade_size_x/y`; `GRASS_*` constants (`llvograss.cpp` 51–54) | all match |
| Hand trace, Palm 1 (depth 1, trunk_depth 0, 3 branches, droop 0+25, trunk 9 × 0.035, leaf 10, step 0.5) | 1 segment, width 0.315, length 9; 3 clusters at (0,0,9), side 5, centre z = 9 + 2.5 cos 25° = 11.2658, horizontal 2.5 sin 25° = 1.0565, heading of leaf 0 = atan2(4.258, −1.710) = 1.9527. Table agrees exactly |
| Oak 21/64, Cypress 1 40/81 (brief's rough sizes); Cypress 2 160/324; Pine 1 7/35 | agree |
| Frame claims: `updateMesh` 886–922 (rotation = bend·Rz(90)·prim, apply-left-first; translation pos − 0.1 z unscaled; radius = \|scale\|·0.05f); `20·0.05f` rounds to 1.0f (error 1.5e-8 < ½ ulp) and the harness asserts it at run time; prim at z = 0.1 cancels the offset exactly | all correct |
| `dotnet test … --filter FullyQualifiedName~UnitTests.Plants` (HalcyonLibraryRoot captured-02, snapshot `14ace1aa…`, ArtifactsPath `artifacts/brief-05/review-build`) | 17/17 passed |
| Packaging: `Anaximander.slnx` (5 Source projects only), csproj globs, `Directory.*.props`, `eng/release.py` (git archive → publish `Source/Anaximander` → adds `LICENSE`, `docs/`, dependency notices), `deploy/container/Dockerfile` (copies the published archive only), `.github/workflows/build.yml` | `eng/plant-templates` reaches no build, archive or image |
| Renderer conventions: `FaceTextureSampler.WrappedIndex` wraps any V (bark V outside 0..1 is fine); draw loop culls `ZOfCrossDiff <= 0` (CCW from +Z is front); `GeometryMesh` V is image-row; sculpt thresholds 32/64 px | builder consistent with all of them |

Fidelity, containment and the builder core are sound. The table is right. The findings below are about test strength,
reproducibility scope, one contract gap for T2, and wording.

## Medium

### M1. Tests do not pin tip positions per species independently (T1 acceptance row)

- Where: `Source/UnitTests/Plants/LindenPlantTableTests.cs:110-138`, `:141-166`.
- Requirement: T1 row, "fixtures for segment count, tip positions and card sizes per species".
- Evidence: `BranchesStartAtTipsAndTiltByTheRestDroop` only checks that each segment or leaf starts at *some* parent tip
  and that the branch-to-parent angle is 0 or `droop+25`. Both use the table's own `Droop`. No test checks azimuth: the
  20° pre-spin, `constant_twist = 360/branches`, the alternating `±twist`, or the 70.5° trunk turn. If any of those
  were wrong (sign, order or `(S32)` truncation for Eucalyptus' 3.6), every test would still pass. Only Palm 1
  (twist 0) has absolute tip and centre values. Counts and card sides are covered.
- Suggested check: port the scratchpad oracle's recursion to C# (about 30 lines with `Matrix4x4`) and assert every
  segment origin and row and every leaf centre, heading and side for all 21 species within 1e-4. Alternatively, commit
  hand-computed absolute centres for one twisted species (Pine 2: twist 7.5, trunk continuation) and one fractional
  species (Eucalyptus).

### M2. Cards are horizontal only in tree space; the T2 placement contract tilts them with the prim

- Where: `TreeTemplateBuilder.cs:102-116`; contract in `LindenPlantSpecies.cs:30-32` and `docs/execution/brief-05.md`
  ("`world = pos + rot*(radius*p) + …`"); ADR 0039 lines 68-78.
- Requirement: brief Geometry 3, "one horizontal quad … The normal points up", and "keeps the cluster's heading about Z".
- Evidence: the card normal is fixed at tree-space +Z, and the contract then applies the full prim rotation. Halcyon
  only forces scale (`VegetationModule.AdaptTree`); rotation is free. A tilted tree therefore gets tilted cards. On
  its side they are edge-on, which is the very invisibility the brief exists to fix. Upside down, the culling at
  `OBBRenderer.cs:549` drops them as back-facing. Neither the ADR nor the contract mentions this.
- Suggested check: decide and record it before T2 integrates. Either (a) state that cards are horizontal in prim space
  and tilt with the prim (accepted limitation), or (b) have T2 rotate only the card centres and keep each card
  world-horizontal with a world heading. Option (b) means cards cannot sit in the rotation-independent template as they
  do now. Add a fixture with a 90° X-rotated tree either way.

### M3. "Byte-reproducible" holds only on this machine's toolchain, and the provenance is incomplete

- Where: `generate.py:39-45, 203-218, 290, 340-342`; NOTICE "Use"; ADR 0039 lines 57-61, 98-99.
- Requirement: T1 row, "regeneration reproduces the table byte for byte"; brief Provenance.
- Evidence: the `g++ --version` banner is written into the table, so `--check` fails under any other g++ even when
  every number is identical. That is documented only in `docs/execution/brief-05.md`, not in the NOTICE or the ADR.
  Several things that can change the numbers are not recorded or checked:
  - the libm (glibc) version. The viewer code calls `cos`/`sin` (reference cylinder), `cosf`/`sinf` (quaternions),
    `sqrt` and `atan2`, and the harness calls `atan2`.
  - the contents of the autobuild packages. Only the version strings in `installed-packages.xml` are recorded, and
    `libexpat.a` is linked unverified.
  - the architecture. The flags `-msse2 -m64` limit the generator to x86-64.

  Also, the run needs the viewer's local, git-ignored `build-linux-x86_64/packages`, so a fresh clone of the viewer
  cannot regenerate the table without an autobuild run.
- Suggested check: say in the NOTICE and ADR that `--check` requires the identical compiler banner and x86-64 Linux,
  and list the other dependencies. Either record `ldd --version`/libm in the table or split `--check` into a numeric
  comparison and a provenance comparison, so that a compiler change is reported as provenance drift rather than as
  different numbers.

### M4. Species-table tests transcribe only a fraction of `trees.xml`

- Where: `LindenPlantTableTests.cs:12-17, 40-69`.
- Requirement: brief Pipeline fit "Species table … texture UUID …"; the class comment claims "the pinned
  trees.xml/grass.xml attribute text (transcribed here)".
- Evidence: 3 of 21 tree UUIDs, 1 name and 4 integer/branch values are transcribed. Grass is fully transcribed.
  `Droop`, `Twist`, `LeafScale`, `TrunkLength`, `TrunkAspect`, `ScaleStep`, `Taper` and `RepeatTrunkZ` are only ever
  used *from the table* as their own oracle (`:99-105, 112, 133-135, 178`). The UUID is the datum with the most
  runtime consequence (T2 fetches it). My comparison found no mismatch, but the suite would not catch a column swap,
  for example `NoiseScale`/`NoiseMag`, which are adjacent and the same type.
- Suggested check: a 21-row transcription (id, name, UUID, the 18 parameters as written in XML, with `depth` and
  `trunk_depth` truncated), compared field by field. Either correct the class comment or make it true.

## Low

- **L1. Viewer warnings are not fatal; the ADR's "every species loads complete" is not enforced.** `generate.py:218`
  passes stderr through unchecked, and `harness_stubs.cpp:34-36` only prints. In `initClass` (`llvotree.cpp`
  134-258) an attribute that fails to parse leaves the loop-local `F32_val`/`S32_val` holding the previous field's
  value and only logs "Incomplete definition". A future `trees.xml` could then commit wrong numbers silently. Check:
  make the harness fail on any WARN-level log during `initClass`, or capture stderr in `generate.py` and fail when it
  is non-empty.
- **L2. `--build-dir` may point inside the MIT repository.** `generate.py:344-346` rejects only build directories
  inside the viewer. A build directory under the repository root would place extracted LGPL viewer code (`*.inc`)
  next to MIT sources, where `git add -A` could commit it. Check: also reject `build.is_relative_to(ROOT)`, or allow
  only `artifacts/`, which is ignored.
- **L3. Root README says the whole project is MIT.** `README.md:89` says "Anaximander2 is licensed under the MIT
  License" (`third-party/PrimMesher` is already an unmentioned exception). With an LGPL-2.1-only subtree, a reader of
  the README or the GitHub source archive gets the wrong picture. Check: add one sentence naming `eng/plant-templates/`
  (LGPL-2.1-only, see its NOTICE) and `third-party/`.
- **L4. `sides` semantics versus the brief.** The builder's `sides` counts distinct faces: 5 → pentagon
  (`TreeTemplateBuilder.cs:36-37, 69-74`). The brief says "between 3 and the viewer's 5". The viewer's 5-slice level
  has 4 faces (`llvotree.cpp` 745, angle step 90°). The ADR (lines 72-75) discloses this. So the maximum is one face
  richer than the level whose ring profile it uses, and the minimum (3) is richer than the viewer's flat 3-slice
  ribbon. That is defensible, but the owner should know it is an interpretation.
- **L5. `GetBounds` is fixed, not conservative, and leaves out the base offset.** `TreeTemplateBuilder.cs:49-53`.
  Bounds come from the 5-sided template. A 4-sided trunk reaches the full ring radius in −X, where a pentagon reaches
  only cos 36° of it, so for trunk-dominated extents the 3- or 4-sided render can exceed the filter's box. Cards
  dominate for every species, so the effect is negligible. The bounds exclude `BaseOffsetZ`, are at unit radius, and
  include the peaked caps (−0.1 × trunk length below the base). Each call also rebuilds the whole template. Check:
  state "unit radius, before base offset, from the 5-sided template" in the XML doc, and have T2 cache it per species.
- **L6. Bark outward-facing is tested only on Palm 1's upright trunk.** `TreeTemplateTests.cs:79-87`. Branches
  through drooped, twisted frames (Winter Pine 2 at 165°) are not checked. The determinant guard (`:84`) prevents
  mirroring, but a regression in ring order would show only on the Palm. Check: for every bark triangle of every
  species, the normal points away from its segment axis: `dot(n, centroid − (Origin + Row2·zc)) > 0`, with zc the
  centroid's local z.
- **L7. Card UV orientation is not tested.** `TreeTemplateTests.cs:67-72` checks only the UV ranges, not which corner
  gets which UV. A U/V swap or flip would pass. Check: assert the corner at −across−along has (0.52, 0.48) and the one
  at +across+along has (0.98, 0).

## Nit

- **N1.** NOTICE "What it does" says the viewer functions run "unmodified". `appendMesh` is renamed
  `appendMeshViewer` and wrapped (`generate.py:150, 164`), and `processUpdateMessage` contributes an excerpt. The
  temporary `.inc` headers say "Generated … from llvotree.cpp" but not that the code is modified. Say "verbatim except
  for the renamed appendMesh".
- **N2.** `LindenPlantTable.LeafReference` (the 16 reference leaf vertices) is unused in `Source/`. Either drop it or
  add a test that uses it, for example to derive the card centre (0,0,0.5) and the UV corners from it.
- **N3.** The grass fallback is `min(id)` computed in Python (`generate.py:321`), not by running `updateSpecies`. The
  `ResolveGrass` comment is accurate. The ADR's "the generator ran that fallback" applies to trees only, so word it
  that way.
- **N4.** Card V runs along heading + 90°, roughly the cluster's local Y, not along the branch's outward direction. The
  leaf art is therefore turned a quarter relative to growth. The card is square, so this only affects appearance. One
  sentence of rationale in the builder or the ADR would settle it.
- **N5.** ADR 0039 conforms to the template and its sibling records (0034–0038 also omit "Historical evidence").
  "Accepted" fits README semantics. The Implementation field lacks a final full stop. It says regeneration ran
  "twice"; the execution log says ×3, and this review adds one more. The line citations I checked (61-65, 320-327,
  572-728, 737-869, 886-917, 922, 1020-1117; `lldrawpooltree.cpp` 62 and 125) are correct. The departure from
  faithful geometry, the height-field smear, the lighting difference and the unverified items are stated plainly.

## License and containment (question 2)

- The generator really runs viewer code. `generate.py` extracts `initClass`, the species-load fragment, `updateGeometry`,
  `updateMesh`, `appendMesh`, `genBranchPipeline` and `calcNumVerts` verbatim into a temporary directory. It compiles
  them with the unmodified llmath, llxml and llcommon sources and records every `appendMesh` matrix. Before building,
  it checks the blobs at the pinned revision and that the header directories are clean, including ignored files.
- `Source/` and the tests contain no viewer code or copied prose. The table holds numbers, UUIDs, species names and
  provenance strings. The builder's cylinder, UV and card code is independent. Short factual references ("the
  viewer's slop factor", a ring-radius formula in a test oracle) are not copied expression.
- ADR 0039 ships in `docs/` and cites line numbers and behaviour only, with no code, so it raises no license issue.
  The LGPL `LICENSE` is the FSF LGPL-2.1 text; it differs from Debian's copy only in the FSF postal address.
