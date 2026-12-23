# 0096. KTX2 pictures and quantized structure meshes in the 3D tiles

- Status: Accepted
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner, 2026-12-22 (the look accepted from the trial's close-ups). Server: `Tiles3D/BasisTextures.cs` (new: `BasisTextures`, `Ktx2`),
  `Tiles3D/Structures/StructureLattice.cs` (new), `Tiles3D/Glb.cs`, `FileIO/RegionTilesetOutput.cs` (`Textures`, `EncodeDrape`), `Tiles3D/DrapeDensity.cs` (`EncodingId`),
  `Tiles3D/Structures/StructureBake.cs` (`BakeVersion` 12), `StructureMesh.cs` (`Step`), `RegionStructureBaker.cs`, `Renderers/RenderParallelism.cs` (`All`), `Program.cs`, the package
  Wasmtime 51.0.2. Page: `view3d-ktx2.js` and `view3d-basis-worker.js` (new), `view3d-pictures.js`, `view3d-tiles.js`, `view3d-page.js`. Tooling: `eng/vendor-basis.py` and
  `third-party/BasisUniversal/` (new), `eng/demo.py` (`WORKER_POLICY`), `eng/demo_export.py`, `eng/release.py` (`check_textures`), `eng/fidelity/fidglb.py`, `mise.toml`, both workflows.
  Tests: `Ktx2TileTests`, `view3d-ktx2.test.js`, `view3d-pictures.test.js`, `eng/test-demo.py` and the ADR 0096 block of `eng/test-demo-browser.mjs --only-3d`. Not run on a phone, in
  Firefox or in Safari, nor by the hosted workflows. Amended 2026-12-22 (the review): `StructureLattice.Split`, `RegionTilesetOutput.EncodeParentDrape`, `view3d-ktx2.js`, `eng/vendor-basis.py`
- Extends: [0071](0071-best-effort-3d-tiles-compatibility.md) (what another client sees), [0095](0095-the-3d-page-keeps-drawing-while-it-loads.md) (the loading machinery the new pictures go
  through) and [0089](0089-a-published-static-snapshot-of-the-demo.md) (the snapshot carries the worker and its transcoder)
- Supersedes: in part, [0067](0067-constant-quarter-metre-region-drape-stored-as-jpeg.md): the JPEG drapes, "structure atlas pages stay PNG" and its rejection of KTX2; in part,
  [0060](0060-structure-mesh-in-3d-tiles.md) and [0063](0063-textured-lit-structures-and-traced-shadows.md): float32 positions in one vertex list that a content's primitives share, "no mesh compression yet"
  and PNG pages; and in part,
  [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md): "no WebAssembly", now allowed to one worker file
- Superseded by: None

## Context

The 3D page's memory is texture. A picture that is a megabyte in a file takes 16 to 22 MiB on the card, four bytes a texel with its mip levels. The owner's showcase at 0.25 m cells
([0093](0093-a-cell-size-instead-of-unlimited-detail.md)) would take 8.6 GiB if it were all loaded, 7 GiB of it colour pictures. Its heaviest region alone takes 1.3 GiB, so the page's tile budget never shows it sharp.

0067 measured KTX2 in 2026 and kept JPEG, because another client could not read it, it needed a native encoder, the page's policy refused its transcoder, and its bytes changed with the number
of threads. 0071 has since lifted the first. The trial of 2026-12-22 settled the settings with the owner: UASTC, not ETC1S, which visibly changes colours.

UASTC files are larger than PNG and JPEG ones. The published snapshot must stay under GitHub Pages' 1 GB, and at 0.25 m the meshes were already 450 of the render's 594 MB. So the meshes had to shrink with it.

## Decision

**Pictures.** The drapes and the structures' atlas pages are KTX2: UASTC blocks, Zstandard level 19, sRGB, named by `KHR_texture_basisu` with no other picture beside them.

| | Settings |
| --- | --- |
| Structure pages | UASTC level 1, no rate-distortion optimization |
| Drapes | UASTC level 0, optimization 1, in strips of 256 rows of each level |
| Mip levels | All in the file, each the rounded mean of 2 x 2 stored values of the one above, as the page's card made them |

They are encoded from the lossless bake. The water properties, the sun pages and the plants' pictures hold numbers or a cut-out and stay PNG. A picture whose sides are not multiples of 4 (a parent's drape at an odd
`PixelScale`) stays a JPEG, since WebGL takes no such block-compressed texture.

**The encoder is basis_universal 2.50's own WebAssembly build, run inside the service by Wasmtime**, a NuGet package. The alternative was a small native library built from the source:

| | WebAssembly | Native library |
| --- | --- | --- |
| To build Anaximander | Nothing new: a package and two downloaded files, all pinned | A C++ compiler for every contributor and for CI, and 197 MB of source to fetch |
| Same bytes everywhere | By definition: WebAssembly fixes every result, its mathematics library included | The same on three builds here; the C library chooses its mathematics by processor |
| A fault in it, or a hostile file | An exception in one region's bake | Ends the renderer, or needs a process of its own |
| Loads in the container | Yes (tried) | Depends on the C library it was built against |
| Speed | About half | 1 |
| Package | 40 MB more unpacked (30 of them Wasmtime), about 13 in the archive | About 2 MB |

The two gave the same bytes for the same settings. The modules are not committed (9.5 MB, over what the project commits). `eng/vendor-basis.py` fetches them from the repository's commit against recorded hashes; `mise run build`,
the release script and CI call it. The service checks the hashes again when it loads them. A build without them succeeds with a message, and that service says so once and writes JPEG and PNG as before.
A release cannot be packaged without them.

**Encoding is bounded.** At most `[Startup] MaxParallelism` strips are encoded at once in the process, each by an instance of about 55 MB. Cancellation is seen before each strip. With a cell size asked for, a region's encoding asks the
memory gate ([0091](0091-unlimited-detail.md)) first; a parent's falls under its composition's lease.

**Parents read their children's published pictures.** The loss this adds was measured (below) and is small. Lossless copies would be a second set of pictures for the server to keep, name and clean up.

**Structure vertices are 16-bit** (`KHR_mesh_quantization`), on a lattice whose step is 1/128 m in a region tile and doubles per zoom, a 32nd of the finest cell. The step divides a region's side and points are rounded by a rule
that does not depend on the tile, so two tiles that shared a point on their edge still share it, bit for bit. The bake itself moves the vertices, so extents, records and files agree. Each atlas page gets vertices of its own and
16-bit indices, in several primitives where it has more than 65,535 vertices. A node holds 512 m (doubled per zoom) on each axis; a skybox gets another node. Terrain, water and panes keep float32: they are 4 % of the meshes,
and the page's walls, height field and picking read them.

`EXT_meshopt_compression` was left out: it would save another 160 MB but needs an encoder in .NET, another decoder and more of the page's time. It is the next step if a render outgrows the limit.

**The page** hands KTX2 files to at most two workers and uploads what comes back in 0095's strips, before the tile is shown. BC7 is taken before ASTC, which desktop drivers unpack themselves, then ETC2 and BC1 without alpha, else plain RGBA,
which is counted at its full weight. The tile budget counts the bytes on the card. If WebAssembly or the worker is missing, a notice says so and the shapes are drawn without pictures.

**See-through surfaces stay possible.** Every picture written today is opaque, but nothing chosen here rules out a later set with alpha. UASTC, BC7 and ASTC 4 x 4 cost the same with alpha. The encoder takes four channels; the file
states whether there is alpha; the page then asks for BC3 or ETC2 with alpha where a card offers only the older formats, which takes a byte a texel instead of half of one. Values are stored straight, not multiplied by
the alpha, and WebGL cannot multiply a compressed picture as it uploads it, so the drawing has to blend straight values, or that set has to be stored multiplied. The mip levels average straight values too, so
the colour under clear texels needs to be filled in first. What such a stage has to add is a fourth channel in the atlas pages (`AtlasPage` holds three, and the reader drops the fourth) and its own materials.

**No page's policy changes.** The transcoder is basis_universal's plain C module, which needs no `eval`. A worker takes its policy from its own file's answer: the launcher answers that one file with
`default-src 'none'; script-src 'self' 'wasm-unsafe-eval'; connect-src 'self'`. On a static host the worker has no policy, and the page's `<meta>` tag does not reach it.

**Every region is drawn once more.** `BakeVersion` 12 and the pictures' encoding are in every region's key, the encoding also in the index's version for the parents. Tiles from before are still read, by the page and by parents.

**What another client sees.** Both extensions are listed as required. A client without them refuses these tiles: it showed baked pictures until now. 0071 allows this; three.js and CesiumJS implement both.

## Consequences

Measured on the showcase render of 2026-12-22 (`DetailCellSize = 0.25`, 121 regions), its tiles rewritten by this code; the drapes were encoded from the published JPEGs, since the lossless ones are not kept.

| Files, MB | Before | After |
| --- | --- | --- |
| Structure meshes | 433 | 296 |
| Structure pictures | 113 | 292 |
| Drapes | 9 | 42 |
| Terrain meshes, data pictures and the rest | 39 | 40 |
| All 3D files | 594 | 671 |
| With the 2D tiles | 689 | 766 |

| Graphics memory | Before | After |
| --- | --- | --- |
| All tiles loaded | 8,604 MiB | 3,214 MiB |
| Owner's reported view, desktop budget (1,280 to 1,536 MiB) | 1,276 MiB, detail reduced to an error of 32 px | 1,030 MiB, full detail (8 px) |
| Lantern Deep | 1,154 MiB, reduced to 512 px | 1,252 MiB, full detail |
| Reported view, phone budget (410 MiB) | 403 MiB, 181 px | 346 MiB, 45 px |

- **Loading takes about as long** for much more detail: the reported view 16.4 to 18.8 s on a first visit (16.6 to 16.9 before), Lantern Deep 16.9 to 17.1 s (15.9 to 16.0). The page's longest task stayed under half a second on a first visit.
  A second visit in the same tab had one task of 2 to 3.6 s in most runs with either tiles, while the first page's memory was still being freed. More bytes are sent: 140 instead of 120 MB for the reported view.
- **A render costs more.** Lantern Deep's 28 pages take 34 s more on 32 threads of a busy machine (530 s of processor time) and 2 GB more at the peak; on 8 threads 56 s and 0.9 GB. The whole showcase took 7,600 s of processor time to
  convert, about four to five minutes of the 23-minute render if all processors were free. A region update encodes one drape and one for each parent, a few seconds.
- A few dim or softly graded walls shift hue slightly, as the owner saw in the trial.
- At mip levels 3 and beyond a block holds texels of several charts, and structure pages lose more there. Aligning charts to larger blocks would avoid it, but the pages hold about one chart per two triangles, so it would cost much more memory than it is worth.
- 322 pages are drawn as 502 primitives.
- The exported snapshot of this render would be 773 MB, of the 1,000 allowed. A larger grid at 0.25 m needs meshopt, or a coarser cell.

### Amended 2026-12-22: the review's findings

- **A triangle longer than a frame.** An island region under a mega prim could keep a triangle longer than the 512 m that 16 bits hold. It could not be stored, and the region lost its whole 3D tile. Every side longer
  than that is now halved, at a point that depends on its two ends alone, so the triangles on both sides of it, and the tile next door, still meet.
- **A picture that cannot be encoded.** In a parent it put off the whole 3D commit, and on a first render nothing was published. That one ground picture is now a JPEG, with a warning, until the node is next composed. A
  region's failed picture, and a parent's failed structure page, cost that tile alone and are tried again, so they stay as they were.
- **The page.** A picture that stops the transcoder costs only itself: each worker is given one picture at a time, and the next picture gets a new worker. A KTX2 picture with a side over 4,096 texels, the largest a tile can have
  (`PixelScale`'s limit; a structure page has 2,048), is refused by its header, before storage is made for it.
- **The download.** One that is cut short counts as a failed download, so `mise run build` goes on without the modules, as it does without a network.

## Evidence

- **Quality**, CIEDE2000 mean / 95th percentile against the lossless picture, as the card's BC7 shows it, by the trial's script:

  | | Trial (showcase) | This renderer, nine synthetic regions |
  | --- | --- | --- |
  | Structure pages, level 0 | 0.49 / 1.61 | 0.13 / 0.52 |
  | Region drapes, level 0 | 1.01 / 2.12 (JPEG 1.42 / 3.01) | 0.14 / 0.89 (JPEG 0.52 / 1.63) |

  Synthetic regions are plainer than the showcase, so the columns are not to be compared with each other. Ten showcase views drawn with the old and the new tiles at full detail differ by 0.07 to 0.68 on average (95th percentile 0.6 to 2.2).
- **Parents**, structures of a 4 x 4 region block of the showcase, against parents made from lossless children all the way:

  | Zoom | Children's KTX2 pictures | Lossless children, encoded once |
  | --- | --- | --- |
  | 1 | 0.16 / 0.78 | 0.16 / 0.78 |
  | 2 | 0.37 / 1.29 | 0.10 / 0.63 |
  | 3 | 0.50 / 1.59 | 0.06 / 0.47 |
  | 4 | 0.59 / 1.78 | 0.05 / 0.37 |
  | 5 | 0.70 / 2.07 | 0.06 / 0.49 |

  Drapes in `ParentsStayCloseOverSeveralLevelsAndTilesOfBothKindsComposeTogether`: 1.81 levels off at zoom 2 and 2.48 at zoom 3, against 1.77 and 2.33 from lossless children.
- **Determinism**: the blocks of two pictures are pinned by hash and equal with 1, 2 and 7 workers; four showcase tiles encoded in the .NET runtime container equal the host's byte for byte; the WebAssembly module and a native build of
  the same source gave the same files.
- **Edges**: the existing tests that neighbours and their parents meet bit for bit pass on the lattice, and `WhatStandsAcrossARegionEdgeMeetsItselfInTheFilesAndInTheParentsFiles` repeats it through the files up to zoom 3.
- Meshopt estimate: meshoptimizer 0.25.0 on the converted meshes, 296 to 136 MB.
- Amendment of 2026-12-22: `Ktx2TileTests` (a mega prim of 700 m baked, written and read back closed; a halved side in two tiles; a parent's encoder that fails), `view3d-ktx2.test.js`, `eng/test-demo.py`, and the
  KTX2 block of the 3D browser check on a graphics card.
