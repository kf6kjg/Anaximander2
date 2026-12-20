# 0065. Viewer terrain composition and detail textures

- Status: Accepted
- Date: 2026-12-15
- Recorded: 2026-12-15
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner "Proceed" 2026-12-15, decisions of 2026-12-14:
  `Renderers/ViewerTerrain/` (`GlibcRandom`, `ViewerNoise`, `TerrainRamp`, `TerrainComposition`, `TerrainDetail`), the enabled branch of
  `OBBRenderer.TerrainToBitmapAsync`, `TextureCache.Terrain.cs` (processed kind 5, `TextureCache.ProcessorVersion` 5), the 64 cap in
  `TextureMipBuilder`, the drape key in `RegionStructureBaker`.
  Not compared with Firestorm: no owner reference shots exist yet.
- Supersedes: [0027](0027-area-averaged-texture-mips.md), only "the 1x1 mean retained as the terrain level" and the 32 cap for the four
  terrain slots with environments enabled (they keep mips to 64 per axis and are sampled at the level closest to the pixel's footprint;
  prim textures and the classic terrain path are unchanged);
  [0003](0003-render-terrain-and-oriented-prim-bounds.md), only its terrain colouring ("blend terrain colors from terrain texture averages,
  elevation settings and water") with environments enabled; the classic path keeps it. Refines
  [0033](0033-region-environment-frame-and-water.md) E1, only the bed colour: "submerged terrain uses its own terrain-palette colour as
  the bed" becomes the bed's colour from this pass, still fogged by E1. Everything else in these records stands
- Superseded by: [0086](0086-pbr-terrain.md), only the known limit that PBR terrain shows its legacy textures: a region with a
  complete terrain material set draws it (2026-12-19)

## Context

The owner asked for land that matches the viewer more closely in 2D and 3D (2026-12-14). A comparison
found that the terrain pass differs from
the viewer's legacy terrain in five ways: Elevation 2 read as a high height instead of a range, an upward-biased noise, HSV interpolation,
flat means instead of detail textures, and hard three-segment bands. Halcyon regions use the legacy path by default; Halcyon's own map
tile also keeps the legacy textures. The owner decided (2026-12-14): the environments-enabled path only, with the classic path
byte-identical; the noise of Firestorm on Linux, written fresh; an analytic fit of the alpha ramp; a mip cap of 64 per axis
for the four terrain slots only, as a processor-version change; PBR terrain deferred. Drawing the detail textures at the
viewer's 12 m repeat on a 0.25 m drape is accepted exposure, of the order of prim textures in 2D and the structure atlas.

## Decision

With environments enabled, each terrain pixel of the 2D tile and of the 3D drape (the same pass) is the viewer's legacy terrain at map
scale. Its unfogged colour is the `terrainColors` input E2, the traced lighting (ADR 0063), E1 and E7 already consume; none of them
changes.

- **Composition** (Firestorm `LLVLComposition::generateHeights`): on the region's 1 m lattice, in single precision,
  `comp = clamp((h + twiddle - start) 4 / range, 0, 3)`, where `start` and `range` are the bilinear (fraction `i / 256`) of the four
  corners' `elevation_1_*` and `elevation_2_*`, Elevation 2 being a **range**. Halcyon's handshake order (SW, NW, SE, NE) and the
  viewer's slot naming and bilinear cancel, so the corners are geographic. `twiddle = 2 (6.5 n(g / 22.15 m) + 2.25 (n(2g / 4.92 m) / 2 +
  n(g / 4.92 m)))` of the global grid position `g`; it does not depend on height (the viewer's third noise component is ignored).
  The ramp row is `r = clamp(0.75 n(g / 155 m) + 0.5, 0, 1)`. A pixel takes both bilinearly from the lattice at the terrain position its
  height is read at (`255 x / (W - 1)`, the 0058 drape position); the viewer interpolates them linearly over the two triangles of each
  1 m cell instead (a known limit below). A zero-range NaN is 0.
- **Noise** `n`: Perlin's reference two-dimensional gradient noise with the viewer's float set-up, its tables drawn in the reference order
  from glibc `rand()` after `srand(42)` (glibc's TYPE_3 additive feedback generator, implemented from its description and checked against
  glibc 2.43). The Windows viewer's pattern differs.
- **Ramp**: an analytic fit of the viewer's 256 x 256 ramp image, `LO + (HI - LO)(1 - w^a)^b` with `HI = 254/255`, `LO = 2/255` and a
  per-row warp `w` of three sine terms whose amplitudes are degree-8 Chebyshev series in the row (29 numbers). Error against the image:
  RMS 6.9/255, 95th percentile 13.7/255, largest 34/255. It is sampled like the image (bilinear, clamped, from a table of its values at
  the texel centres built at first use) at `comp`, `comp - 2` and `comp - 1`, and the four textures are mixed as the viewer's
  `mix(mix(t3, t2, a2), mix(t1, t0, a1), aFinal)` in stored sRGB, rounded half up. No texture is ever alone: at `comp` 0 the first has
  0.992, at 3 the fourth 0.94.
- **Detail textures**: planar, top-down, 12 m per repeat, wrapped, at the global grid position (seamless across regions), the image's
  bottom row south. Each slot is sampled bilinearly from the single area-averaged level whose texel is closest to the pixel's footprint
  (`255 / (W - 1)` m) in log scale, ties to the coarser; a footprint of a whole repeat reads the 1 x 1 mean, so zoomed-out pixels and
  parents converge to the mean colours blended by the viewer's composition.
- **Mips**: the terrain slots are processed with mips to 64 per axis (7 levels), plain area averages of the stored values with alpha
  ignored, as the viewer ignores terrain alpha (a transparent texel shows its stored colour; 0027's alpha weighting, which every other
  chain keeps, would draw it black), through their own cache path (`TextureCache.GetTerrainDetailAsync`, one shared flight per id, the same persistence authority as every
  other decode) and their own processed kind (5, payload `TXD1`, at most 21,871 bytes, never dropped for store limits). Prim textures keep
  32. `TextureCache.ProcessorVersion` becomes 5, so every region file is recomputed once.
- **Fallbacks** stay: a missing slot is its flat default colour, an undecodable one the same with a warning.
- **Reuse**: the 3D reuse key carries the processor version (every region re-bakes once; classic drapes re-bake to the same bytes), and an
  enabled drape's key carries the pass's own version (`TerrainComposition.Version`), so a later change to this pass re-bakes enabled drapes
  only. 2D tiles are drawn every run.
- **Classic path** (environments disabled): unchanged and byte-identical, with its HSV bands over texture means, OpenSim noise and palette
  water.

## Consequences

- Land in 2D and 3D shows the viewer's texture detail, noisy band edges of varying hardness and the viewer's band heights; with the
  default elevations (start 10, range 60) the four textures sit about 15 m apart, their transitions spread over the twiddle's few metres
  (standard deviation 2.95 m, extremes about 12 m), and the shallows show bed detail through E1's fog.
- Cost: the enabled terrain pass alone is no slower than before (Release, one synthetic region with four 512 px JPEG slots, median of 5:
  438 ms at 512 px against 497 before, 26.8 s at 4096 px against 31.1 s; the classic pass unchanged at 0.45 s and 28.9 s); the processed
  store holds up to 4 x 21,871 bytes more per region; the upgrade recomputes every region file and re-bakes every region's 3D content once.
  The development grid's whole enabled publish took 1:24 before and after.
- The detail is the textures' own texels at up to 64 per 12 m: at the default 256 px the 16 level is used, at 512 px the 32, at 1024 px
  the 64. Alpha in a terrain slot is ignored, as in the viewer.
- Known limits: the viewer's agent-region phase of the detail repeat (ours is global); its last vertex taking the neighbour's composition
  (ours ends at the region's own 255 m, as the heights do); its decompressed heights; its distant patch LOD; trilinear and anisotropic
  filtering; the composition and ramp row are bilinear in each 1 m cell where the viewer's mesh interpolates them over the cell's two
  triangles (they differ by at most a quarter of the cell's twist, at its centre; negligible beside the twiddle's finest scale of about
  4.9 m); the "closest level" can keep a beat of content at that level's own Nyquist (a 2-texel period after averaging), which
  source detail never reaches: about 8/255 RMS in components longer than 16 px for black and white stripes at that period, pinned by a
  test; PBR terrain shows its legacy textures.
  Note 2026-12-19: superseded in part by [0086](0086-pbr-terrain.md); a region with a complete terrain material set now draws
  it on this composition (the viewer's thresholded weights), and falls back to the legacy textures when a material or texture fails.
- Mip level (owner, 2026-12-15): "closest" is kept. If the beat ever needs softening, the remedy is to blend the two nearest levels by their log
  distance to the footprint, as the viewer's trilinear filtering does (twice the samples), not 0027's rule.
- Alternatives not taken: the ramp image as data; MSVC tables; 0027's "no level finer than the footprint", which removes that last
  beat but halves the detail at every scale (owner, 2026-12-15: not taken); a new decoder pass shared with prims (it would
  raise every prim texture's memory fourfold).

## Evidence

- Firestorm `master` `f73fec741f` (read only, nothing copied): `llvlcomposition.cpp` 461 to 563 and its `bilinear`, `noise.h`/`noise.cpp`,
  `llsurfacepatch.cpp` 228 to 268, `class1/deferred/terrainV.glsl`/`terrainF.glsl`, `lldrawpoolterrain.cpp` 245 to 330,
  `llviewerregion.cpp` 3370 to 3401, `llimagej2coj.cpp` (row order), `skins/default/textures/alpha_gradient_2d.j2c` (fitted, not copied).
- Halcyon `de1d0b113` (read only): `EstateManagementModule.cs` 1221 to 1228 and 373 to 393, `RegionSettings.cs`.
- Tests: `ViewerTerrainTests`, `TerrainDetailCacheTests`, the processor-version tripwire; the enabled-path review goldens re-recorded
  after inspection, the classic goldens untouched.
- Development grid: classic 2D and 3D byte-identical (51 and 95 files); enabled prim-free land detail energy 1 to 12 m 0.51
  to 1.81 (region 1040,1010), the page against the tile still within 0.18 region-mean Delta E.
