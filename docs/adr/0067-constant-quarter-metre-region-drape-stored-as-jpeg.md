# 0067. A constant 0.25 m region drape, stored as JPEG quality 85

- Status: Accepted
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner decision of 2026-12-14; format and cost decisions of 2026-12-16:
  `Tiles3D/DrapeDensity.cs` (new), `RegionStructureBaker` (default drape size, the encoding in the reuse key), `Program`, `TileGenerator.RenderRegionDrapeAsync`,
  `OBBRenderer` (the classic water overlay at drape size) and `OBBRenderer.Drape.cs`, `RegionTilesetOutput.EncodeDrape` and the parent scaling, `Glb`
  (JPEG or PNG drape, mime by signature), `Imaging.AreaSampling`.
  Development grid and container-free tests only; no viewer comparison, no
  hardware GPU timing.
- Supersedes: [0058](0058-terrain-and-water-3d-tiles.md), in part: "the drape follows `PixelScale`" (Configuration), "The tile renderer's own passes ... at
  `PixelScale`" (The drape) for a region tile, "One unlit material ... carries the drape as its base colour texture, embedded as PNG" (Region tile), and the
  consequence "The drape is PNG at `PixelScale`" (Consequences). Everything else of 0058 stands, parents included.
- Superseded by: in part, [0071](0071-best-effort-3d-tiles-compatibility.md): the generic-client constraint behind this choice is relaxed to best effort (the implementation stands until a later change replaces it);
  in part, [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md): the drapes are KTX2, encoded from the lossless bake, and so are the atlas pages; KTX2's rejection is reversed. The density, the parents' scaling and
  the reuse key's rule stand, and JPEG remains what a build without the texture modules writes
- Extended by: [0097](0097-ground-hugging-surfaces-painted-into-the-ground.md): the drape also shows the prims' surfaces that lie within 0.25 m of the ground

## Context

ADR 0058 drew a region tile's drape at `PixelScale` and stored it as PNG. At the default 256 px that is 1 m per texel: a viewer terrain detail texture at
12 m per repeat (ADR 0065) has 12 texels, and the traced prim shadows (ADR 0063) land in 1 m blocks next to structure atlases of 0.25 m texels. At
512 px (the development grid) it is 0.5 m. The owner asked for a constant 0.25 m per texel for region leaves. PNG at 1024 px made the
development grid's biggest region tile 2.51 MB against a stop line of 2 MB per region leaf (drape plus terrain content), so the owner asked for a
format exploration and chose JPEG q85 on 2026-12-16. The owner also accepted the extra drape work on every region update at every `PixelScale`.

## Decision

**Density.** A region tile's drape (the zoom-1 node's texture) is 1024 px for the region's 256 m, 0.25 m per texel, whatever `MapTileInfo.PixelScale` is
(`DrapeDensity.RegionLeafPixels`). The sample-to-pixel mapping of ADR 0058 (`255 c / (W - 1)`) is unchanged. 2D tiles are unchanged byte for byte, with
environments enabled and classic.

**Traced shadows.** The traced sun and projector shadows already take their texel grid from the drape bitmap (`ShadowTracer.Sun`,
`DrapeSample`, the `mapbmp` size in `DrawObjectsAsync`) and nothing in the tracer, the grade or `StructureLighting` reads `PixelScale`, so the results are
unchanged at an unchanged size and nothing changed in the tracer to draw at 1024 (pinned by a test of the sample mapping at several sizes).

**Parents.** Unchanged in kind: a parent's drape is `PixelScale` pixels square and its quadrants are its children's published drapes, decoded and
scaled. A region drape is now more than twice a quadrant's size at every `PixelScale` below 1024, so a reduction of more than 2 : 1 uses linear sampling
with mip levels (`Imaging.AreaSampling`, the mean of the covered texels); up to 2 : 1 it is the linear sampling it always was, the exact 2 x 2 mean.
(Linear sampling alone would read two or four texels around each centre, which the stripe test shows as 255 against a mean of about 127.) This is a departure
from "parents unchanged" that the owner accepted.

**Storage: JPEG quality 85.** Every drape, region tile and parent, is encoded by Skia (already a dependency) as baseline JPEG at quality 85 with its
default 4:2:0 chroma subsampling, embedded with `image/jpeg` in the same single texture and source of core glTF 2.0: no extension, no fallback image, no new
dependency. A drape is opaque, so JPEG loses no alpha. `Glb.Read` accepts a JPEG or PNG drape by its signature and checks it against the mime type. A
parent reads its children's decoded drapes as before, so the JPEG loss is taken once more per level (a parent averages at least 4 texels, so the added
error is small next to the first encoding). Structure atlas pages stay PNG: they are not drapes.

**Reuse key.** The drape's size was already the first value of the region's reuse key; the encoding id and the quality now follow it
(`DrapeDensity.EncodingId`, `JpegQuality`), so a published PNG leaf, whatever its size, is never reused as the JPEG one, nor an old 512 px drape as the
1024 px one. A key change re-bakes every region once. Parents are recomposed from their children at startup, so published PNG parents are replaced then.

**Classic.** Environments disabled follow the same density and format rule. The classic water overlay is kept at the drape's size beside the `PixelScale`
one (the same array when `PixelScale` is 1024), because the classic drape indexes it per pixel; the key hashes it as the drape uses it. 2D classic is
byte-identical.

## Format comparison (development grid, 13 region leaves and 36 parents, `PixelScale` 512)

Bytes are of the glb (drape plus mesh). Quality is CIEDE2000 of the decoded 1024 px leaf against its lossless drape. "Page" is the straight-down
page-versus-2D-tile region-mean CIEDE2000 on land (1040,1010 and 1000,1000) and water (1010,1000); lossless formats equal PNG. Encode time is per leaf on
the build machine (16 cores). Cesium is the vendored 1.148.1, checked in its source.

| Format | Leaf max | Leaf mean | Leaf total | Parents (36) | Encode s | Mean / p95 | Page ΔE | Client support |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| PNG (today) | 2.51 MB | 1.56 MB | 20.2 MB | 3.35 MB | 0.3 | 0 | .182 / .163 / .989 | everywhere |
| PNG optimized | 2.30 MB | 1.41 MB | 18.3 MB | 3.05 MB | 0.95 | 0 | = PNG | everywhere |
| **JPEG q85** | **0.67 MB** | **0.22 MB** | **2.9 MB** | **1.9 MB** | **0.02** | **1.32 / 2.69** | **.257 / .270 / 1.052** | **core glTF, everywhere** |
| WebP lossy q85 | 0.64 MB | 0.17 MB | 2.2 MB | 1.4 MB | 0.1 | 1.42 / 2.87 | .227 / .157 / 1.084 | `EXT_texture_webp` |
| WebP lossless | 1.86 MB | 1.13 MB | 14.7 MB | 2.6 MB | 0.7 | 0 | = PNG | `EXT_texture_webp` |
| KTX2 ETC1S | 0.54 MB | 0.22 MB | 2.9 MB | 1.7 MB | 1.2 | 2.12 / 4.26 | .119 / .302 / 1.164 | `KHR_texture_basisu`, new native encoder |
| KTX2 UASTC + RDO | 1.46 MB | 0.86 MB | 11.2 MB | 2.5 MB | 3.1 | 1.03 / 2.25 | .180 / .171 / 1.012 | `KHR_texture_basisu`, new native encoder |
| AVIF q60 (image only) | 0.19 MB | 0.04 MB | 0.5 MB | 0.1 MB | 0.6 | 1.59 / 3.18 | not loadable | none in Cesium 1.148.1 |

- Only the core-glTF formats work in every client. WebP and KTX2 need their extension, and a fallback image (a JPEG q85) makes a WebP leaf total 3.9 MB, more
  than JPEG alone, and a lossless WebP leaf 2.16 MB, over the stop line; without a fallback a client that lacks the extension shows nothing. That would
  break the rule that a generic 3D Tiles client keeps the baked tiles.
- KTX2 needs basis_universal (Apache-2.0, C++; `basisu` 2.50 built from source here), a native library outside the dependencies in
  [building.md](../building.md), and the 3D page's content security policy blocks its transcoder (`script-src 'self' 'unsafe-eval'` refuses the blob
  worker; every tile stayed unloaded until the policy was bypassed in a throwaway script). Its advantage is page texture memory (34.8 MB against 71.6 MB for
  23 tiles in software WebGL) at the worst quality: blocky chroma at water and shadow edges.
- Skia, already a dependency, encodes JPEG and WebP; it has no AVIF or KTX2 encoder. UASTC with RDO differed between single- and multi-threaded runs; every
  other encoder repeated identically on this machine (cross-machine determinism not tested).
- The CesiumJS page loaded every loadable format in 2.3 to 3.1 s (software WebGL), so load time does not separate them; bytes transferred for the
  1000,1000 view: PNG 6.24 MB, JPEG 3.23 MB.

## Measured with this change (development grid, the commit before against this tree, `PixelScale` 512)

- **Bytes of the terrain content glb**, 13 leaves: before (PNG, 512 px) max 870,588, mean 459,236, total 5,970,068; this change (JPEG, 1024 px) max 670,648
  (1010,1000), mean 216,421, total 2,813,476; parents (36) 3,341,864 before and 1,770,592 after (max 202,780). Classic leaves: max 394,128 before, 398,400 after;
  total 3.31 MB before, 1.54 MB after. No leaf is near the 2 MB stop line. (PNG at 1024 px would have been max 2,512,560, mean 1,557,684, total 20,249,888.)
- **2D byte-identical**: 170 of 170 files with environments on, 51 of 51 classic. **Determinism**: two runs, 170 of 170 2D and 96 of 96 3D files identical.
- **Page against 2D tile, straight down**, region-mean ΔE on land 1040,1010 / 1000,1000 and water: 0.175 / 0.171 / 1.076 before; 0.257 / 0.270 / 1.052 after.
- **Seam between neighbouring region drapes** (1000,1000 | 1001,1000, last column against the first, CIEDE2000): 1.63 before, 2.27 after; the same 1 m step
  inside a drape is 1.79 and 1.92. The rise from 1.63 to 2.00 seen with PNG at 1024 px was finer detail (two pixels 1 m apart differ more), not a mismatch or the
  region's known data alternation; the remaining 0.3 above the interior value is the two drapes being compressed separately at their edge.
- **Update cost**: the drape is drawn at 1024 px at every `PixelScale`, about four times the drape work at 512 and 256 times at 64: a whole development-grid
  batch (environments on) took 1:15 before and 1:47 after; the owner accepted this cost. `WhipProcessTests.ConcurrentNotificationsPublishReadableImages...`
  (12 serialized notifications at `PixelScale` 64 over an all-water region, 30 s client timeout) no longer finished in time and now runs with
  `Tiles3D.Enabled = false`; it is about 2D concurrency and shutdown. 3D publishing stays covered by
  `DatabaseTests.ExecutableRunsBatchAndServerWithDisposableConfiguration` (a batch process writes the tileset and every file its index names; a server
  process terrain update gives the region a new content name and keeps the superseded one) and `UpdateFailureTests`.
- **Tests**: tolerance of `CommitWritesRegionsAndAncestorsAndTheIndexLast` widened from exact colours to 6 levels per channel (flat Green and Brown come back
  within 4 levels as JPEG).

## Consequences

- Region tiles of the development grid are 0.10 to 0.67 MB (before: 0.32 to 0.87 MB) at four times the density, the whole region-leaf set 2.8 MB (before
  6.0 MB). Drape pixels are lossy: a flat colour drifts by up to 4 levels, a shadow edge shows JPEG ringing at q85 (see the close-ups), and a parent's picture
  is two generations of loss. Nothing downstream reads drape pixels exactly except tests.
- Every region is re-baked once after this change (the key), and every parent recomposed at its startup.
- A grid with `PixelScale` above 1024 gets a region drape smaller than its parents' drapes; parents are still PixelScale-sized by decision.
- The per-update drape cost (about four times at 512, more below) is paid at every `PixelScale`, including small test values.
- Alternatives not taken: PNG at 1024 px (one leaf over the stop line, 20 MB of leaves); lossless WebP (1.86 MB leaf, needs the extension and no fallback
  fits the stop line); WebP lossy (25% smaller than JPEG but needs the extension and a fallback to keep generic clients); KTX2 (a native encoder, a policy
  change, the worst quality, half the page texture memory); AVIF (no CesiumJS support); a lower density for one leaf (not needed).

## Evidence

- Code: [DrapeDensity](../../Source/Anaximander/Tiles3D/DrapeDensity.cs), [Glb](../../Source/Anaximander/Tiles3D/Glb.cs),
  [RegionTilesetOutput](../../Source/Anaximander/FileIO/RegionTilesetOutput.cs), [baker](../../Source/Anaximander/Tiles3D/Structures/RegionStructureBaker.cs).
- Tests: `Tiles3DTests` (`AParentAveragesAChildDrapeLargerThanItsQuadrantByArea`, `TheTracersDrapeSamplesFollowTheBitmapSizeNotPixelScale`,
  `TheRegionLeafDrapeIsAQuarterMetreAWhateverPixelScaleIs`, `EveryDrapeIsAJpegAndEitherFormatReadsBack`), `StructureBakeTests.TheDrapeSizeIsInTheReuseKey`,
  `PixelTests.TheClassicDrapeAt1024PixelsOverlaysTheWaterAtItsOwnSize`.
- Stage file: contract, checks, handoff and the format exploration's tools.
