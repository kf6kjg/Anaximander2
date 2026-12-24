# 0086. PBR terrain

- Status: Accepted
- Date: 2026-12-19
- Recorded: 2026-12-19
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the terrain (owner 2026-12-18) and its amendment (2026-12-19;
  three owner decisions).
  `Source/Anaximander/Renderers/ViewerTerrain/PbrTerrain.cs` (`TerrainMaterialSet`, `PbrTerrainMaterial`, `PbrTerrain`, `PbrTerrainField`),
  `Renderers/OBBRenderer/OBBRenderer.PbrTerrain.cs` (reading and loading the set, the fallback), the terrain passes and `GradeTerrain` in
  `OBBRenderer.cs`, the drape in `OBBRenderer.Drape.cs`, `LightGrade.ShadePbrTerrain`/`ShadePbrTerrainLinear`, the drape key in
  `Tiles3D/Structures/RegionStructureBaker.cs`. Tests: `Source/UnitTests/Rendering/PbrTerrainTests.cs`, every existing golden unchanged (the 2026-12-19 amendment re-recorded three).
- Supersedes: [0065](0065-viewer-terrain-composition-and-detail-textures.md), only its known limit ("PBR terrain shows its legacy
  textures"): a region with a terrain material set draws the set. 0065's composition, ramp, lattice and legacy path stand.
- Superseded by: None

## Context

[0083](0083-pbr-materials.md) reads a region's terrain material set (`region_terrain_materials`: four material ids and an overrides blob) but
nothing drew it; [0065](0065-viewer-terrain-composition-and-detail-textures.md) recorded PBR terrain as a known limit and drew the legacy
textures. The viewer (Firestorm `f73fec741f`, read from source) draws a region with its PBR terrain shaders as soon as **one** of its four
materials loads (non-strict `makeMaterialsReady`, `llvlcomposition.cpp` 209-215 and 299-310), a slot whose material did not load as
`LLGLTFMaterial::sDefault`, and the legacy textures only while none loads. (The first version read this as strict, all four; the 2026-12-19 amendment below
corrects it.) The owner's straight-down Firestorm shots of the development
grid's Map Lab Terrain (1010,1000, four flat colours) and Map Lab PBR Terrain (1010,1030, four textured materials with an override) are the
reference, taken with planar mapping (`RenderTerrainPBRPlanarSampleCount` 1).

## Decision

With environments enabled, a region with a complete, readable terrain material set draws it; every other region is untouched.

- **Weights.** 0065's composition and ramp alphas build the viewer's weight vector (`get_terrain_mix_weights`): each weight less 0.1,
  non-positive weights dropped, the rest renormalized. A material alone where the ramp keeps a trace of the others.
- **Samples.** Planar, top down, 8 m a repeat (`RenderTerrainPBRScale`), times each material's base-colour KHR transform, which the viewer
  applies to all four of its textures (`terrain_texture_transform`: origin at the region's south-west corner, V running south). Each texture
  is its kind 5 chain (alpha ignored, to 64 per axis), read bilinearly at the level closest to the pixel's footprint at that material's
  repeat (0065's rule). Base colour and emissive are linearized after the bilinear filter, as the viewer's shader does; ORM is read linear; the normal map is
  `2t - 1`. A missing texture is white, a missing normal map flat `(0, 0, 1)` (the viewer's `flatnormal.tga` is about 0.3 degrees off).
- **Factors.** Base colour, metallic, roughness and emissive factors as the viewer's uniforms (not quantized); occlusion unscaled.
- **Mix.** Base, ORM and emissive mixed linearly by the weights. Each material's normal is normalized, turned into the terrain frame by that
  material's transform as `terrain_tangent_space_transform` does (the terrain tangent is east, sign +1), mixed by the weights and
  normalized again.
- **Light.** `PbrShade` (0083) lights the mix at 0034's hillshade normal perturbed by the mixed normal (tangent: east projected into the
  surface), seen straight down, with the sun's lit share and the deferred local lights, as a PBR face is lit. Submerged ground goes to E1's
  fog in linear light as before. The 3D drape is the same top-down picture.
- **Terrain alpha** is ignored. Mapping is planar, not triplanar.
- **Classic path** (environments disabled): the four materials' mean base colours (factor times the texture's linear mean,
  displayed) replace the legacy textures' means in the classic bands; no legacy texture is read.
- **Fallback** (amended 2026-12-19; the first version of this clause drew the legacy textures for any fault, a misreading of the viewer):
  as the viewer draws, per slot. A missing or malformed material is the glTF default material (base white, metallic 1, roughness 1, no textures, no
  override); a missing or undecodable texture is white (base colour, metallic-roughness, emissive) or flat (normal); an overrides blob that cannot be
  read is no overrides at all; and only a region none of whose four materials loads draws the legacy textures. One warning per region and reason
  (the fallback to the legacy textures, or the set drawn with defaults). Misses are noted for the 3D reuse check (material and texture kinds), so an
  asset that appears later bakes the region again.
- **Keys.** The drape key gains a term written only for a region with a set: the four ids in slot order, the overrides bytes,
  `PbrTerrain.Version` (1; 2 since the amendment) and, since the amendment, `StructureBake.PbrLightingVersion`. `TerrainComposition.Version`,
  `ProcessorVersion` and `ProcessedValuesVersion` are unchanged, so a region without a set keeps every byte and its reuse. The chains are stored as
  terrain chains, never dropped under the store's limits (at most 16 a region; amended 2026-12-19: they were first stored as droppable PBR chains).
- Per-pixel samples are not stored: the light stage samples the field at each pixel (the terrain pass once drew the mixed base colour first, for the
  bed and the classic palette's inputs; since the amendment it draws nothing the light stage replaces). Rows run in parallel (0085): the field and materials are read-only.

## Consequences

- Regions with a set look like the viewer's PBR terrain; regions without one are byte-identical.
- The light stage costs more per terrain pixel in a region with a set: `PbrShade` is about eight times the legacy grade per pixel. The
  terrain pass itself is unchanged in cost; a terrain-only render is about 1.7 to 2 times slower, and on the development grid the two set
  regions' grading took about 1.6 s against 0.25 s (see Evidence). Regions without a set are not affected. (The 2026-12-19 amendment takes about
  40% off the light stage and the terrain-only render of a set.)
- With environments disabled, a set's means go through the legacy HSV interpolation, whose hue path can pass through purple between
  near-grey and warm colours, with the serial hue state's column seam; the legacy algorithm, kept unchanged (0065).
- Not modelled: the viewer's per-vertex tangents and remeshing by distance, triplanar mapping, `RenderTerrainPBRDetail` below 0, the
  terrain's alpha and the flat normal texture's small tilt.

## Evidence

- Firestorm `f73fec741f` (read only): `pbrterrainUtilF.glsl` (`get_terrain_mix_weights`, `sample_pbr`, `multiply_factors_pbr`, the normal
  mix), `pbrterrainV.glsl` (`terrain_texture_transform`, `terrain_tangent_space_transform`), `lldrawpoolterrain.cpp` (the base-colour
  transform for all textures, `RenderTerrainPBRScale`), `llvlcomposition.cpp` (`makeMaterialsReady`, `applyOverride`), `llsurfacepatch.cpp`
  (`gen_terrain_tangents`).
- Tests (`PbrTerrainTests`): weights against a single-precision write-out of the GLSL over the whole ramp, with dropped weights; the mapping
  against the viewer's transform chain, mirrors included; the normal frame against the face path's `PbrTriangleFrame.ApplyNormalTransform`;
  a lone flat material equal to `LightGrade.ShadePbrTerrain` with haze; the classic means; the fallback (legacy bytes, one warning) for five
  faults; the drape key; render goldens for a flat and a textured set (three frames and a drape) recorded after a side-by-side review.
- Map Lab Terrain (1010,1000) against the owner's `2026-12-18-1010-1000-terrain-down-samples1.png`: CIEDE2000 of the
  mean Lab over the above-water terrain, the ramp ridge's and the plateau's tops, **0.97** (pixel median 1.14), 2 m inside the walls;
  1.09 without the erosion; the legacy tile 27.5 over the same mask. Registration: a pinhole camera (eye, heading, pitch, roll, focal length,
  principal point) fitted to eleven hand-picked correspondences (the region's corners at 36 m, the ridge's and the plateau's top corners from
  our height field), residual 3.7 px RMS (about 1.8 m), each ground point projected into the shot; points the height field hides from the
  fitted eye are left out (the 500 m dome's walls), as is the open water and the Debug Settings window.
- Time (Release, 1024 px, terrain only, medians of ten): the terrain pass 17 ms legacy, 16 ms flat set, 20 ms textured; the whole render
  45, 86 and 98 ms. At 512 px 19, 32 and 34 ms. Development grid batch (14 regions at once, 512 px): 1010,1000 and 1010,1030 render in
  about 2.3 s against 1.0 to 2.0 s before; their grading stage 1.6 s against 0.25 s.
- Development grid, 2D and 3D, publishes of 44a59644 and of this change back to back from fresh folders: 336 files each; the 2D tiles of
  1010,1000 and 1010,1030 and their 14 ancestors and the same 16 3D nodes change, with `tileset.json`; all else byte-identical. This
  change run over 44a59644's output re-baked only those two regions' structures (12 of 14 reused) and matched its fresh run byte for byte.
- Map Lab PBR Terrain (1010,1030) against `2026-12-18-1010-1030-terrain-down-samples1.png`, by eye: the green low ground, the sand and the
  dark brown high ground agree in colour and in where each lies; edges differ, as the viewer remeshes by distance.

## Amendment 2026-12-19: the viewer's fallback, terrain textures kept, three speedups

A targeted review of the first version and three owner decisions. Nothing of the composition, the weights, the mapping or the light changes
except the sky term of the terrain (below).

### The fallback follows the viewer

The first version read `makeMaterialsReady` as strict (all four materials ready). It is called non-strict for the drawing choice (`getMaterialType`:
`makeTexturesReady(false, false) || !makeMaterialsReady(false, false)`), so PBR terrain is drawn once **one** material is loaded
(`llvlcomposition.cpp` 209-215 and 299-310; the same ids are fetched as textures too, but a material asset is not an image). Per slot the viewer
holds a render material only for a loaded material and applies the override to that (`llvlcomposition.cpp` 255-272); a slot without one is
`&LLGLTFMaterial::sDefault` (`lldrawpoolterrain.cpp` 370-374), a material's texture that is not there binds white (base colour, metallic-roughness,
emissive) and the flat normal image (`llfetchedgltfmaterial.cpp` 97-136). The rule, per slot:

- A missing material, a malformed one (not Halcyon's canonical document) or one whose texture transform is not finite is the default material
  (`PbrMaterialValues` defaults: base white, metallic 1, roughness 1, no emissive, no textures), **with no override**.
- A texture that is missing or cannot be decoded is white (base colour, metallic-roughness, emissive) or flat (normal); the material's other
  textures and factors stay.
- **Overrides.** The viewer reads a region's overrides from the `ModifyRegion` capability and applies them only when the query succeeds and holds
  an array of four (`llpbrterrainfeatures.cpp` 118-140, `llviewerregion.cpp` 3425-3434: on failure no override is applied to any slot); field
  by field `applyOverrideLLSD` skips a value of the wrong type. Halcyon's own limits already drop what does not normalise (`GltfOverride.Normalise`,
  as 0083 reads it). So an overrides blob that cannot be read, or one over the size limit, is **no overrides at all** (the materials stay, a warning
  names it); an override on a slot whose material did not load applies to nothing; and the override-to-none texture id is a valid override that
  removes the texture (`llgltfmaterial.cpp` 597-609), not a fault as the first version treated it.
- The legacy textures are drawn only when none of the four materials loads, with one warning per region and reason (the other faults warn once too,
  naming the slot or texture).
- Misses (materials, textures) are still recorded for the 3D bake's reuse check, so an asset that appears later bakes the region again.

### Terrain set textures are never dropped

`LoadPbrTerrainAsync` asked for PBR chains (`forPbr: true`), which the processed store may drop under its file limits. A terrain material's textures
are terrain chains like a legacy slot's (never dropped; at most 4 per material, 16 a region).

### Three speedups, and the lighting version in the key (review)

- **(i) Exact.** `PbrShade.ConePunctualTerms` worked out the single view's whole GGX specular and the widened lobe's whole `pbrPunctual` for every
  light. The geometry (`n.l`, `n.v`, `n.h`, Fresnel) is now worked out once, the diffuse from it alone, and the single view's specular only below
  roughness 8/255 (its one use); the widened lobe only where the tilt weight is above 0. Bit-identical (`PbrConeTests`, 2,000 cases against the
  old function written out).
- **(ii) Exact.** `GradeTerrain` replaces every pixel with a look and reads only the alpha of the first pass's colour, and every frame has a look by
  then, so the first pass's `BaseAt` of every pixel (with its fog) was drawn and overwritten unread. The first pass now only binds the field; the
  mixed base colour is worked out in `GradeTerrain` for a pixel whose look is null (`PbrGroundPixel`, the old code; none in practice).
- **(iii) Approximate, terrain only.** The sky term (`radiance` of the image-based light) of terrain is read from `SkyRadiance.Reflected`'s 65 x 65
  table (the view is straight down, so the reflection about the normal is the table's own variable) instead of evaluating the sky (`ShadeLinear(...,
  skyTable: true)`, asked for by `LightGrade.ShadePbrTerrainLinear` only; PBR faces in 2D and 3D, sprites and any view not straight up keep the
  exact sky). At roughness 1 the term is the hemisphere mean either way. `PbrTerrain.Version` is 2.
- **The key.** `TerrainMaterialSet.WriteKey` also writes `StructureBake.PbrLightingVersion`, so a change to the PBR lighting bakes a region with a
  set but no PBR face again.

### Evidence of the amendment

- Tests (`PbrTerrainTests`, `PbrConeTests`): the legacy textures only when no material loads (four missing, four malformed, mixed, with oversized
  overrides), a missing or malformed material in each slot as an explicit default material with no override (flat and textured set, enabled and
  classic), missing and undecodable textures as the same material without them (white, flat), unreadable and oversized overrides as no overrides,
  the none id as a removed texture, the miss records, a terrain set's chains surviving `FitToStoreLimits` among enough PBR-only chains to overflow
  it (`IsPbrOnlyDetail` false), the key's term written out with the lighting version, `ConePunctualTerms` bit-identical, the table sky within 4.71/255
  of the exact sky in the worst of 1,728 samples (a mirror metal at the sun disk's edge; mean 0.055/255) and exact at roughness 1, the first pass's
  pixel kept for a pixel with no look.
- Goldens against the build before: flat default, classic and disabled, textured disabled and the legacy renders are byte-identical; textured default,
  classic and the drape are recorded again after a side-by-side review: 226, 172 and 249 of 65,536 pixels differ (0.3 to
  0.4%), by 1/255 in one channel (mean 0.000 to 0.003). With (iii) switched off the old goldens come back exactly, so (i) and (ii) change no bit.
- Development grid, 2D (PNG) and 3D, publishes of the build before and of this change back to back from fresh folders, 336 files each: a build with (iii)
  off is byte-identical to it in all 336 (the fallback, the terrain chains, the key and (i) and (ii) change no dev-grid byte); with (iii) only
  Map Lab PBR Terrain (1010,1030) changes, its 2D tile and its parent's (3 and 2 pixels of 262,144 differ, by 1/255), its two 3D nodes (drape
  textures: JPEG, at most 3/255 after decoding) and `tileset.json`. Map Lab Terrain (1010,1000), the flat set, is identical. (The grid is live: an
  earlier pair of PNG runs also differed at 1001,1000 and its ancestors, which the later back-to-back pair did not repeat.)
- Time (Release, terrain only, one render at a time, medians of 12 after warm-up; 32 hardware threads shared with other work, so the one-thread rows
  are the steady ones):

  | | all cores 1024 px | all cores 512 px | one thread 1024 px | one thread 512 px |
  | --- | --- | --- | --- | --- |
  | legacy | 70 ms (min 44), now 58 (min 47) | 20, now 19 | 494, now 481 | 129, now 126 |
  | flat set | 88, now 63 | 32, now 26 | 947, now 577 | 245, now 151 |
  | textured set | 102, now 73 | 36, now 31 | 1,181, now 746 | 304, now 194 |

  At one thread and 1024 px a flat set costs 1.9 times a legacy render before and 1.2 times now, a textured set 2.4 times before and 1.5 times now.
  The terrain pass of a set fell from 190 (flat) and 244 ms (textured) to 5 ms (one thread, 1024 px; only the composition lattice is built). Per
  pixel, one thread: `ShadePbrTerrainLinear` 460 ns (flat) and 469 ns (textured) before, 287 and 292 ns now; the field's sample (with the hillshade
  normal) is 130 and 275 ns, unchanged. Development grid batch (14 regions at once, 512 px, `Completed render` of the log; three runs before, two
  after): 1010,1000 took 2,594, 2,643 and 2,226 ms and 1010,1030 took 2,232, 2,362 and 1,884 ms before; 1,652 and 1,564 ms and 1,349 and 1,317 ms
  now (1,818 and 1,544 ms with (iii) off, in the one run made).
