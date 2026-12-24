# 0083. PBR materials: sources, readers and honest omission

- Status: Accepted
- Date: 2026-12-18
- Recorded: 2026-12-18
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Source/Anaximander/Pbr/`
  (`PbrFaceSet.cs` the `0x80` reader, `PbrOverride.cs` the override reader, `PbrMaterialDocument.cs` the material document reader,
  `PbrMaterialValues.cs` the values and the merge), `Geometry/ExtraParams.cs` (kind `0x80`), `Texture/MaterialLookup.cs` (`PrimMaterials` omits by
  `0x80`; `PbrFaceAt`), `Texture/TextureCache.Material.cs` (`GetMaterialAsync`), `Renderers/OBBRenderer/OBBRenderer.cs` and `OBBRenderer.Prims.cs`
  (2D, sprites), `Tiles3D/Structures/StructureInputKey.cs` and `StructureBake.cs` (the conditional key terms), `DataReader/Entities/TerrainMaterialsRow.cs`
  and `Region.GetTerrainMaterialsAsync` (the optional table). Tests: `Source/UnitTests/Rendering/PbrReaderTests.cs`, `MaterialLookupTests.cs`,
  `MaterialRenderTests.cs`, `StructureBakeTests.cs`, `Source/UnitTests/Database/TerrainMaterialsReadTests.cs` (Docker MySQL),
  `Source/UnitTests/Rendering/PbrDevGridTests.cs` (explicit, read-only, against a real grid). Verified on unit fixtures, a Docker MySQL fixture and
  the development grid's 20 type-57 assets read through this application's asset path (the stop line); no PBR face is drawn yet, so no
  pixel of a PBR face is verified. The dev-grid re-bake set below is derived from the rules and the grid's rows, not confirmed by a bake.
  Amended 2026-12-18, the shading model: `Environment/PbrShade.cs` (`PbrSample`, `PbrLightPass`,
  `PbrShade`) and `Environment/PbrBrdfTable.cs`, with two read-only accessors (`SkyLight.ClassicAmblit`, `SceneLights.Near`); not wired into any
  render path. Tests: `Source/UnitTests/Environment/PbrShadeTests.cs` (golden vectors against an independent write-out of the viewer chain).
  Amended 2026-12-18, PBR faces drawn in 2D and sprites: `Pbr/PbrFaceMaterial.cs` (the face
  made drawable; `PbrFaceShading`, the side table), `Pbr/PbrMaterialCodec.cs` (processed kind 6), `Texture/FaceTextureSampler.cs` (the PBR
  sampler), `Texture/MaterialLookup.cs` (`FaceMaterialKind.Pbr`), `Texture/TextureCache.Material.cs` and `TextureCache.Region.cs` (the
  material memory and kind 6, `ProcessorVersion` 6), `Renderers/OBBRenderer/OBBRenderer.cs` (`MakePbrSamplerAsync`), `Renderers/SurfaceRasterizer.cs`
  and `Environment/LightGrade.cs` (the light stage's PBR branch), `Tiles3D/Structures/StructureBake.cs` and `StructureInputKey.cs`. Tests:
  `Source/UnitTests/Rendering/PbrFaceMaterialTests.cs`, `PbrRenderTests.cs` (render goldens) and `PbrScene.cs`, with the first change's tests updated
- Supersedes: in part, [0030](0030-meshes-materials-and-processed-geometry.md): the source of a PBR identity (the texture entry's render-material
  field, which Halcyon never writes) and "only a legacy material is interpreted" (a PBR material is now read, though not yet drawn)
- Superseded by: [0099](0099-surfaces-lit-with-their-own-smooth-normals.md), in part: "The tangent is flat per triangle" stays true of the tangent, but the normal a map tilts, and a 3D texel is lit with, is the smooth one where the viewer has one; a 3D texel is still seen along its baked face, within 45 degrees of that normal

## Context

Halcyon stores a face's PBR material in extra parameter `0x80` of the prim (a count and, per entry, a face and the material's asset id), the face's
overrides in member 2 of the prim's `Materials` blob, the material itself as a type 57 asset (a glTF material in an LLSD binary wrapper) and the
region's terrain materials in its own table, `region_terrain_materials`. The texture entry carries no render-material section. Until now this
application read none of these: its omission rule fired on the texture entry's render-material field, which Halcyon does not write, so a PBR face
was drawn as its legacy texture entry, which the viewers ignore. That broke ADR 0024's rule that an uncertain face is
omitted, not drawn from a stand-in.

Observed on the development grid after its 2026-12-18 reseed (read-only): 19 prims in two regions carry `0x80`, all well-formed; one has overrides;
20 distinct material assets are named, 12 by prims and 8 by the two terrain sets (one flat-colour, one textured with overrides). Many PBR faces
are tops, so the earlier expectation that no top-down pixel sees one no longer holds.

## Decision

### Sources (read, bounded, strict)

- **`0x80`.** Layout: kind `0x80`, a 4-byte size of `1 + 17n`, a count byte n (1 to 14), then n entries of a face byte and a 16-byte id in network
  order. Halcyon's rules: a wrong size or count ignores the parameter; an entry with a face of 45 or more, a null id or a repeated face is dropped
  (the first wins); a later valid parameter replaces an earlier one. `ExtraParams.TryRead` reads it into a `PbrFaceSet` and skips nothing else.
- **Overrides.** Member 2 of the `Materials` blob is a repeated `GltfOverride` record: face, four texture ids (the all-ones id means "override to
  none"), base colour, emissive, metallic, roughness, alpha mode, cutoff, double-sided and four texture transforms. The reader replicates Halcyon's
  `Normalise` (a record with a face of 45 or more or a non-finite number is dropped; factors and the cutoff clamp to 0 to 1, the alpha mode to 0 to 2,
  transform components to 1e6; a wrong-length list is absent; an empty record is dropped; the first record of a face wins). The terrain's overrides
  blob is the same record in field 1, the slot as the face (slots under 4).
- **The nine-face rule.** Halcyon's own size test (`GltfOverrideMessage.Fits`) is not re-implemented. A prim with overrides on more than nine faces
  (the largest set Halcyon measured to fit) is uncertain, so every PBR face it has is omitted.
- **Material document.** A type 57 asset of at most 16 KiB: an LLSD binary map `version`, `type` ("GLTF 2.0") and `data`, the glTF JSON (at most 8 KiB,
  depth 16, one material, at most 8 images and textures, each image exactly `{uri: uuid}`, finite single-precision numbers, no scene keys), with an
  optional `<? LLSD/Binary ?>` header and trailing NUL. Factors and the cutoff clamp as Halcyon's checker clamps them. Only this canonical form is
  read: Halcyon's checker also accepts notation and XML wrappers, which this reader refuses (the face is omitted).
- **The merge** of a face's override over its material follows the viewer's `applyOverride`: a present factor replaces the material's value; alpha
  mode and double-sided are always the override's own; a texture id replaces the material's and the all-ones id removes it; a transform component
  replaces only when it differs from the default (offset 0, scale 1, rotation 0).
- **Terrain.** `region_terrain_materials` (region id, four material ids, an overrides blob, a change time) is read with SELECT only, through
  `Region.GetTerrainMaterialsAsync`. A missing table or row is "no PBR terrain". A set is valid only with four non-null ids; an oversized overrides
  blob (over 64 KiB) is measured in the database and not transferred.
- **Faults.** A missing or malformed material, an unreadable overrides blob and a prim with too many override faces omit the PBR face,
  never its legacy entry. A malformed member 2 omits PBR faces only, never legacy faces. Transport failure, the read deadline and cancellation throw,
  as for every asset (ADR 0024). Nothing is persisted or memoized here.

### Omission moves to `0x80`

- A face named by `0x80` is omitted in 2D, in the 3D structures and in sprites (the same prim path) until the 2D amendment draws it. The texture-entry
  render-material rule stays as a second trigger. The live map's visibility rule 6 names the `0x80` source and still omits (an owner decision; the
  alpha-mode rules go with later live-map work).

### Caches and keys

- The 3D structure reuse key carries two conditional terms, `PbrGeometryVersion` and `PbrLightingVersion`, written only when a prim of the key has a
  `0x80` face. `GeometryVersion`, `LightingVersion`, `BakeVersion`, `TextureCache.ProcessorVersion` and the PNG cache version are not raised: nothing
  PBR is stored yet. Kind 6 and `ProcessorVersion` 6 belong to the 2D amendment, the drape key's terrain term to ADR 0086.

## Consequences

- A PBR face no longer shows as a stand-in on the map. Regions with PBR faces change: on the development grid, the 2D tiles of Map Lab Matériaux
  (1010,1020) and Map Lab Night (1020,1000) and their zoom ancestors (their top faces are omitted), and the 3D files of those two regions. Every other
  region should keep its 2D and 3D bytes and reuse keys (the key terms are absent for them). This is derived, not confirmed by a bake.
- Departures from Halcyon's own reader, each on the side of omission: duplicate singular fields, a bool other than 0 or 1 and a wrong wire type in
  the overrides are malformed; a truncated `0x80` or overrides blob refuses the prim's PBR faces; notation and XML material wrappers are refused; the
  viewer's epsilon nudge of default-equal factors is not reproduced (the merge replaces them outright, which is the same value).
- Cost: a material asset is read per distinct id when the 2D amendment draws it; this decision itself only reads it in tests.
- Not decided here: the shading model, the 2D and 3D drawing, terrain, the live-map producer's wire form.

## Evidence

- Halcyon (read only): `docs/pbr-materials.md`, `GltfMaterialDocument.cs`, `GltfOverride.cs`, `RenderMaterials.cs`, `PrimitiveBaseShape.cs`,
  `StoredTerrainMaterials.cs`, `MySQLRegionData.cs`, `database/upgrades/rdb/0004-terrain-pbr-materials.sql` (Halcyon 8c4dd09; hash in
  `tests/fixtures/database/provenance.json`), and the blank material asset `bin/assets/MaterialsAssetSet/blank-material.llsd` used as a reader
  vector (its hash is in `PbrReaderTests.cs`).
- Firestorm `llgltfmaterial.cpp` `applyOverride` for the merge.
- The development grid, 2026-12-18, read-only: the counts above, the `0x80` bytes of a single-face prim and the override record of the F9 panel
  (both vectors in `PbrReaderTests`), and the stop-line run of `PbrDevGridTests`: every one of the 20 material assets came back through
  `TextureCache.GetMaterialAsync` as Halcyon's canonical document, no prim had an uncertain face and the one terrain overrides blob read cleanly.
- Pending: the pixels of a PBR face (the 2D amendment onward); a bake of the development grid confirming the re-bake set.

## Amendment 2026-12-18: the baked shading model

This amendment adds the shading of a PBR fragment as a pure function, `PbrShade`, **not yet
wired into any render path**: no 2D tile, 3D file or sprite changes, and the existing goldens pass unchanged. The 2D amendment wires it into 2D and sprites,
the 3D amendment into the 3D texels, ADR 0086 into terrain. The accepted decision above is unchanged.

### The model

Followed from Firestorm `f73fec741f` (read, not copied; shader paths under `indra/newview/app_settings/shaders/`). A `PbrSample` carries the
linear base colour, metallic, perceptual roughness, occlusion, the linear emissive colour and the shading normal; inputs are clamped to their
G-buffer ranges (0 to 1; emissive at least 0) and a normal of no length counts as straight up.

- **Inputs** (`class3/deferred/softenLightF.glsl` 139-188): `calcDiffuseSpecular` (`class1/deferred/deferredUtil.glsl` 565-571), diffuse
  `base × 0.96 × (1 - m)`, `F0 = mix(0.04, base, m)`. `sunlit` and `amblit` are the legacy chain's (`SkyLight`, ADR 0049): grey linear `amblit`
  with the `ambientLighting` facing term and linear `sunlit` on the legacy and HDR paths; coloured, unlinearized `amblit` and `sunlit × 1.35` in
  classic mode. `scol` is the sun's lit share alone: the PBR G-buffer's albedo alpha is 0, so the viewer's `max(scol, alpha)` is `scol`, never
  the legacy `min(n·l, scol)`.
- **Irradiance** is `amblit` (exact for probe ambiance 0 and for classic mode, `class3/deferred/reflectionProbeF.glsl` 744-747). **Radiance**
  is `SkyStandIn(reflect(-v, n), roughness)`: the frame's `SkyRadiance` (the legacy sky colour the water reflects, E7, with
  `sky_hdr_scale` on the HDR path) along the reflected ray, mixed **linearly** by the perceptual roughness toward its cosine-weighted mean over the
  upper hemisphere about the vertical (a 32 × 64 midpoint quadrature in `sin² θ` and azimuth, once per frame).
- **`pbrBaseLight`** (`deferredUtil.glsl` 573-623), legacy and HDR paths: `irradiance × diffuse × ao` (`pbrIbl`, 375-395) + `clamp(n·l × (diff +
  spec), 0, 10) × sunlit × 3 × scol` (`pbrPunctual`, 457-519: GGX, Smith, Schlick with `R90 = clamp(25 max F0, 0, 1)`, roughness floored at
  8/255 for the punctual term only, `n·l` and `|n·v|` floored at 0.001) + `radiance × (F0 × A + B) × ao` + emissive.
- **Classic mode's branch** (591-612): the ambient is `srgb_to_linear(amblit × 0.9) × diffuse` (the diffuse IBL and the occlusion do not apply
  to it), the sun `clamp(srgb_to_linear(linear_to_srgb(min(n·l^1.2, scol)) × sunlit × 0.7) × π × (diff + spec) × scol, 0, 10)`, combined as
  `srgb_to_linear(linear_to_srgb(ambient) + 1.1 × linear_to_srgb(sun))`; then the specular IBL and the emissive. The deferred pass multiplies
  the sum by the classic `final_scale` 1.1, **emissive included**, and applies `clampHDRRange` (0 to 11.2, `softenLightF.glsl` 279-283).
- **The HDR path** keeps ADR 0049's residuals: the probe ambient mixed in by the ambiance and the settled exposure are not modelled.
- **The split-sum table `(A, B)`** (`PbrBrdfTable`): our own integration of `class1/deferred/genbrdflutF.glsl` (56-141, `pipeline.cpp` 1675),
  computed once at first use (under half a second, parallel) and never shipped: 512 × 512 texels, texel `(i, j)` at `n·v = (i + 0.5)/512` and
  roughness `1 - (j + 0.5)/512` (the gloss axis), 1024 Hammersley points, GGX importance sampling with `α = roughness²` in the generator's tangent
  frame, Smith-Schlick `k = α/2`; read bilinearly at `(|n·v|, 1 - roughness)` (the render target is bilinear, its mirrored addressing a clamp
  within 0..1).
- **Local lights, by the pass that draws the face** (`PbrLightPass`):
  - **Deferred** (`OPAQUE`, `MASK`). Point lights (`class3/deferred/pointLightF.glsl` 95-118, `multiPointLightF.glsl` 88-125): `attenuation ×
    colour × 3.25 × clamp(n·l × (diff + spec), 0, 10)`. Projectors (`spotLightF.glsl` 146-187): inside the frustum, `attenuation × colour × texel
    × 3.25 × shadow` through the same punctual term toward the frustum origin, plus the ambiance `min((n·l'/2 + 1/2 + 1 + n·l²/2 + 1/2) × ambiance ×
    attenuation, 1) × colour × the coarsest texel × 3.25` through the same term again (`n·l'` with `calcHalfVectors`' floor 1e-6, `n·l` with
    the punctual floor 0.001; the PBR branch never raises `lit`, so the cap is 1; the shadow takes away the first part only). The texels, blur,
    fades and frustum are ADR 0047's.
  - **Forward** (`BLEND`; `class2/deferred/pbralphaF.glsl` 197-220, `pbrCalcPointLightOrSpotLight`, `deferredUtil.glsl` 521-563):
    `spot² × attenuation × colour × 3`, `spot` 1 for a point light and `max(-axis · l, 0)` for a projector, which the forward pass draws as a cone
    without its image (`pipeline.cpp` 6568-6593). The lights join the sky's sum before the classic 1.1; no `clampHDRRange`, a floor of 0.
  - Each light is at least 0 and is scaled by 0.9 in classic mode. Local lights are summed in `SceneLights`' canonical order.
- **Yaw-averaged mode** (sprites, ADR 0057): the mean over 32 headings of the normal about the vertical of the whole sky-and-sun result,
  specular and IBL included; the view is not turned (straight down for a sprite); local lights are not used, as in the legacy yaw-averaged grade.
- **View direction** is the caller's: straight up for 2D tiles and sprites, `v = n` for 3D texels.
- **Fullbright and glow** do not apply to PBR samples: the emissive term is the face's light.

### Decisions taken in this amendment

- **Point lights on an opaque PBR face are `× 3.25`, not `× 3`.** ADR 0034 cites `× 3` from
  `deferredUtil.glsl` 550, which is `pbrCalcPointLightOrSpotLight`, the **forward** pass's function: an `OPAQUE` or `MASK` face is lit by the
  deferred point-light shaders, which use 3.25. Both are modelled, chosen by the pass (`BLEND` is forward).
- **The table keeps the viewer's sampling error.** The 1024-point sum is not within 0.002 of the converged integral everywhere: at grazing
  views and middling roughness its `A` falls short by up to 0.017 on a 64-point grid (0.044 at the first texel). The map draws
  what the viewer draws, so the table keeps 1024 points; the 0.002 check is applied at `n·v` 0.53 to 0.97 (roofs from above, 3D texels
  head-on at `n·v = 1`), where it holds (largest 0.0018), and the grazing error is bounded in its own test.
- **The generator's azimuth phase is 0.** The viewer adds `0.1 × random(n.xz)` to every sample's azimuth, a hash whose value depends on the GPU's
  `sin`; a phase of 0.1 moves `A` or `B` by at most 0.0015 on the grids tested. The viewer's 16-bit float storage is not reproduced.
- **No body up.** The map's light then points straight down (ADR 0049's `SkyLight`), opposite a straight-down view; the half vector of no length
  is taken as the normal. Nothing is lit by it either way (`sunlit` is 0).

### Not modelled, left for the amendments that wire it

- **The G-buffer's precision.** The deferred pass stores the linear base colour and the ORM values in 8-bit unsigned-normalized attachments
  (`pipeline.cpp` 393-410, 997; emissive is RGB16F with the default `RenderEnableEmissiveBuffer`), so a dark linear base colour is quantized
  coarsely before it is lit. `PbrShade` takes the sample as given; the 2D amendment decides whether the sampler quantizes.
- **The forward pass's fog.** `pbralphaF.glsl` applies the haze inside the shader, before the classic 1.1; the map's haze stage follows the light
  stage, so a `BLEND` face in classic mode differs by that ordering.
- **The forward pass's light set** (the seven lights nearest the camera) and the probes' scene capture, SSAO, hero probes and screen-space
  reflection.

### Evidence of the amendment

`PbrShadeTests` against an independent write-out of the viewer chain in the test project (as `LightingPathTests` does for the legacy chain; the
oracle takes from the map only `SkyRadiance`, ADR 0047's projector texels and frustum, and the legacy distance attenuation, each verified by its
own record): 2,442 sky vectors over eleven frames (the three paths, sun heights 8 to 75 degrees, a moonlit night, a hot sky with gamma 1.4,
HDR at ambiance 0.5 and 1) and hand-picked samples (base colours, metallic, roughness, occlusion, emissive, normals, both views, lit shares 1,
0.4 and 0), largest disagreement **0.32/255** after the display; 960 local-light vectors (a point light, a projector with ambiance and one with a
half shadow; deferred and forward; legacy, classic and HDR frames), largest 0.08/255; yaw averages against 32 explicit headings, exact to 1e-12
against the map's own single-heading shading and within 0.13/255 of the oracle's; `(A, B)` at 64 texels as above. No pixel of a PBR face is
produced yet.

## Amendment 2026-12-18: PBR faces drawn in 2D and sprites

This amendment draws a PBR face from its material instead of omitting it. The
omission rule of "Omission moves to `0x80`" above now applies only to the faces this amendment cannot draw with certainty. The rest of the accepted
decision is unchanged.

### One face, from texture entry to fragment

Followed from Firestorm `f73fec741f` (read, not copied):

- **Which faces.** A face listed by `0x80` whose override set is certain resolves to the PBR kind (`FaceMaterialKind.Pbr`). An uncertain override
  set (malformed member 2, more than nine override faces) and the texture-entry render-material trigger still omit. Of the texture entry only the
  mapping is read (default or planar, as for every face): its texture, colour, alpha, repeats, offsets, rotation, legacy material, fullbright and
  glow are not (`llvovolume.cpp` 6943-6984: with a glTF material the pass is chosen by the alpha mode alone). A transparent or invisiprim texture
  entry therefore does not hide a PBR face (case F10b).
- **The material.** Read through `TextureCache.GetMaterialAsync` (charged as an asset read; a sprite's eight-read budget counts it), merged with
  the face's override (`PbrMaterialMerge`), then made drawable by `PbrFaceMaterial.TryCreate`, which refuses, so the face is omitted: the
  override-to-none id left on any slot, a normal, metallic-roughness or emissive **texture** (the data-texture amendment draws them), an unknown alpha mode, a
  non-finite base colour transform, a `MASK` no texel byte can pass, and a `BLEND` whose factor alpha byte is 0 (`llvovolume.cpp` 6334-6340:
  not rendered; case F10a). A missing or unreadable material is noted as an asset miss of its own kind (`AssetMissKind.Material`), so a 3D bake that
  omitted the face is not reused once it arrives.
- **Base colour factor.** Quantized as the viewer's vertex colour, `LLColor4U` from `LLColor4` (`llface.cpp` 1459-1467, `v4color.cpp` 128-134):
  `ll_round(f × 255)` per channel, alpha included. Metallic, roughness and emissive stay floats (uniforms).
- **Base colour texture and coverage, by alpha mode** (`llfetchedgltfmaterial.cpp` 71-104, `pbropaqueF.glsl`: `basecolor = srgb_to_linear(tex.rgb) ×
  vertex_color`, discard below `minimum_alpha`). A material with no base colour texture samples one white texel, as the viewer binds white.
  - `OPAQUE`: the alpha-ignored chain (processed kind 5; at most 64 texels a side, as a terrain detail); alpha 255 everywhere.
  - `MASK`: the mask variant (kind 4, ADR 0030's source-texel coverage) at the threshold `t`, the smallest byte from 1 with `t/255 × a_F ≥ cutoff`
    in single precision, `a_F` the factor's alpha byte over 255. A texel of alpha 0 never passes (ADR 0030); the viewer at cutoff 0 would draw it,
    a departure on the side of omission.
  - `BLEND`: the alpha-weighted chain (kind 1); alpha `round(texel alpha × a_F / 255)`.
- **The texture transform** (`textureUtilV.glsl` 35-79, `texture_transform` and `khr_texture_transform`): the viewer flips V, applies offset ×
  rotation × scale (GLSL's column-major `mat3`, so `u' = cos·sx·u + sin·sy·v + ox`, `v' = -sin·sx·u + cos·sy·v + oy`) and flips back. Our image-row
  coordinate is `1 - V` (the mesh-material contract), so the transform applies unchanged to image-row coordinates and the existing conversion
  stays the single V flip. Vectors against the viewer's formula written out with both flips: `PbrFaceMaterialTests`.
- **The fragment.** The sampler stores `linear_to_srgb(srgb_to_linear(texel) × factor)` as the fragment's 8-bit sRGB colour; the light stage reads it
  back to linear (within half a step). The viewer's G-buffer holds the linear base colour in 8-bit unsigned-normalized form (`pipeline.cpp` 393-410),
  which is coarser near black; that quantization is **not modelled** (the shading-model amendment's open point, decided here: no golden showed a need).
- **The side table** is the face's sampler: `FaceTextureSampler.Pbr` holds the face's `PbrFaceShading` (metallic,
  roughness, emissive, the pass), which every fragment of the face shares. Fragments and triangles keep their layout; a legacy face pays one null
  test in the light stage. The data-texture amendment, whose data textures vary per fragment, will need the fragment's texture coordinate or sample in that table.

### Light

- **2D** (`SurfaceRasterizer.Grade` and `GradeAndFog`): a PBR fragment calls `LightGrade.ShadePbr` or `ShadePbrLinear`, which build a `PbrSample`
  (the fragment's linear base colour, the face's factors, occlusion 1, the triangle's normal) and call `PbrShade.ShadeLinear` with `v` straight up
 , the fragment's unshadowed share (E4's `1 - shadow`), its position for the local lights and the face's pass (`BLEND` forward). The
  result is clamped and encoded as the legacy `Shade` encodes; water fog and haze follow as for every fragment. `LightGrade` builds its `PbrShade`
  on first use, so a picture with no PBR fragment never pays for it.
- **Sprites** use the yaw-averaged grade, hence the yaw-averaged `PbrShade` (no local lights), as for legacy faces (ADR 0057).
- **The classic path** (`[Environment] Enabled = false`, no light stage at all; not the sky's classic mode, which `PbrShade`'s classic branch
  lights): the unlit base colour with the face's alpha mode, as legacy faces are drawn there. The emissive term is not drawn on this path.
- **Fullbright and glow** on the texture entry neither skip the light nor bake the face unshaded: the emissive factor is the face's light.

### 3D (an accepted interim until the 3D amendment)

The structure bake's transfer samples the same PBR sampler, so a 3D texel gets the factor-applied base colour, lit by `LightGrade` as a legacy
texel (no `PbrShade`, no emissive). `PbrGeometryVersion` is raised to 2 (the structure of a region with a PBR face changes); `PbrLightingVersion`
stays 1.

### Caches and keys of the 2D amendment

- **Processed kind 6** holds a material's **document** values after the reader's checks (`PbrMaterialCodec`: format 1, flags, mode, ten
  factors, the present texture ids and non-default transforms; 44 bytes for a factors-only material, 148 for the reader's full reference document),
  keyed by the material id; the override is merged at render time. Never the document itself, and never in any output: only baked pixels leave the
  process. Decoding refuses any value the reader would not produce, which discards the region file. `ProcessorVersion` is 6, so every region's
  processed file is rebuilt once.
- **The 3D structure key** used the processor version as its own term. To keep every region without a PBR face reused, the key now carries
  `TextureCache.ProcessedValuesVersion` (5), the version of the processed values a structure is baked from, which a future change to the colour,
  mask or geometry chains must raise together with `ProcessorVersion`. Kind 6 enters the key only through `PbrGeometryVersion`.
- A material is remembered in memory (1,024 entries, least recently used) and per region scope, like the other processed values.

### Not modelled, recorded

- The G-buffer's 8-bit linear base colour and ORM (above).
- **`BLEND` faces:** the forward pass hazes inside its shader, before classic mode's 1.1 (`pbralphaF.glsl`); the map hazes after the light stage.
  The forward pass lights a face with the seven local lights nearest the camera; the map uses every light the region's `SceneLights` holds
  (up to 128), as for the deferred pass.
- **Double-sided faces:** only the upward side of a face is drawn in 2D (as for every face), so a double-sided PBR face seen from its back is not
  drawn there.
- `MASK` at cutoff 0 (above). Emissive in 3D and on the classic path.

### Evidence of the 2D amendment

- `PbrFaceMaterialTests`: factor bytes, mask thresholds (`a_F` 0.6 at cutoff 0.5 gives 213), refusals, the sampled colour and alpha per mode, the
  texture transform against the viewer's formula for seven transforms (offset, scale, rotation, a mirror) at seven points, the light stage
  against `PbrShade` called directly, and kind 6's round trip and refusals.
- `PbrRenderTests` (render goldens recorded after a side-by-side review of the before and after pictures): the
  cases as synthetic panels (F1 to F11, F10a absent and F10b present, F5's three modes on one texture with and without a
  factor alpha, F6's transforms with legacy repeats ignored, F9's override, the textured F7 and F8 absent until the data-texture amendment, F11's spheres, a submerged
  panel, a legacy twin) under six frames; the night set (F7 at full strength, a point light and a projector on PBR panels and spheres) under a
  pitch-black and a moonlit sky; a sprite, lit and unlit. Pixel checks pin the classic path's exact base colours and the mode coverage.
- The existing goldens pass unchanged: no byte outside a PBR fragment changed. The before and after pictures differ only within the PBR
  panels' footprints.
- Time: a region covered with 64 PBR panels renders in 1.33 times its legacy twin's time (stop line 1.5), so the fallback was not used.
- The development grid (both builds published and run in disposable folders, read-only): of 336 output files, 298 byte-identical; the 38 that
  differ are the 2D tiles of Map Lab Matériaux (1010,1020) and Map Lab Night (1020,1000) and the zoom ancestors the change reaches, the two
  regions' 3D files and their ancestors', and `tileset.json`'s file names. Run over the old build's processed store, the new build re-baked only
  those two regions' structures and produced the same bytes.

## Amendment 2026-12-19: the sun's specular averaged over a cone, data textures, the review's fixes

This amendment (the owner's 2026-12-19 decision on a review) completes the
faces the 2D amendment omitted and changes one half of the light stage's PBR branch. The rest of the accepted decision is unchanged.

### The punctual specular is averaged over a cone of view directions

The 2D map lights every fragment as seen straight down, so a flat metal roof sat in the sun's specular glint at a high sun (rough gold read
cream, blue metal near white). The sun's and the local lights' specular is now the mean of the viewer's `pbrPunctual` specular over view directions
uniform in solid angle within a cone about the mode's view: straight down in 2D and in a sprite's yaw-averaged mode, head-on (`v = n`) in 3D when
the 3D amendment wires it. The image-based (sky) term and the diffuse keep the single view (`PbrShade(coneAveraged: false)` is the single-view model, kept for
the oracle tests of the viewer's chain).

- **Cone half-angle 60 degrees** (`PbrCone.HalfAngleDegrees`), not 30. At 30 the sun (17 degrees off vertical at the dev grid's
  midday) is inside the cone and the glint stays (F2 (255, 218, 143), F4 (172, 252, 255), the mirror white); at 60, F2 is (219, 177, 127), F4
  (114, 174, 234) and the mirror (228, 217, 244), against (255, 241, 152), (156, 229, 255) and (95, 121, 198) for the single view, and little changes
  beyond (the whole hemisphere: (192, 159, 121) and (94, 149, 218)). The owner's oblique Firestorm shot (about (136, 121, 102) and (64, 110, 190)) is
  not reached even by the hemisphere: that gap belongs to the sky term.
- **Approximation.** No single widened lobe meets 2/255 (the cone's edge makes the average a smoothed step in the sun angle), and the
  fallback of a centre and eight rim directions is worse (pinpoint glints, at least 16/255 even widened). The model is a table plus a closed form,
  blended by the normal's tilt from the view: for tilts up to 3 degrees (flat roofs, 3D texels) an exact table of the cone average (25 rows of roughness,
  logarithmic from 0.1 to 1, by 181 columns of the normal-to-light angle; the Fresnel term separates exactly into two tables `A` and `B`, so
  `spec = F0 A + (r90 - F0) B`), built by our own quadrature at first use and never shipped; from 15 degrees the widened lobe
  `alpha'^2 = alpha^2 + c tan^2(thetaC / 2)` with `c = 0.2` fitted at 60 degrees (the widening goes into `D` only); a smoothstep between.
- **Verification.** A brute-force average of the exact specular over the cone (Fibonacci sets of 50,000 to 200,000 view directions) against the
  model's flat case, after the display: 450 cases (five materials, roughness 0.1 to 1, sun heights 10 to 80 degrees), **worst 0.69/255** (bar: 2/255). The
  widened lobe for tilted normals is not within the bar: mean 16/255, worst 97/255 over random tilts; recorded as a residual.

### Data textures (kind 5 chains, tangents from the coordinate gradient)

A material naming a metallic-roughness, emissive or normal texture is drawn. Followed from Firestorm `f73fec741f` (`pbropaqueF.glsl`,
`textureUtilV.glsl`, `llfetchedgltfmaterial.cpp`; read, not copied):

- Each texture is a kind 5 chain (alpha ignored, mips to 64 per axis) with its own `KHR_texture_transform`, read per fragment at its own level.
  Roughness and metallic are the texel times the face's factor, occlusion is the texel unscaled, emissive is `factor * srgb_to_linear(texel)`;
  a missing texture is white (metallic-roughness, emissive) or a flat normal. A missing or undecodable one omits the face with an asset miss.
- **Tangents.** Per triangle from the face's coordinate gradient (default or planar mapping, before any transform): `T = dP/du` in the face's
  plane, green `-dP/dv` (our V runs down the image, the viewer's up), sign `-1` where the coordinates are mirrored, `B = sign * cross(N, T)`,
  `n = normalize(x T + y B + z N)`; the normal map's transform then turns the frame as the viewer's `tangent_space_transform` does. Flat per
  triangle where the viewer's is smooth per vertex. Prims, sculpts and meshes share the path.
- The fragment's data travels with the rasterizer's triangle (`PbrTriangleFrame`) and is evaluated at the pixel centre; `PbrFaceShading` gains an
  optional data sampler. 3D draws such a face as its base colour (the 2D amendment's interim), `PbrGeometryVersion` 3.

### Fixes from the review of the earlier amendments

- **Droppable chain.** A chain only PBR faces used (kind 5) is droppable under the store's file limit, like the other groups; a terrain slot's chain never is.
- **Integer-typed values.** An integer-typed `offset`, `scale` or `rotation` is "no value" (the viewer's `IsReal()` test); a pair holding one is ignored.
- **Varints.** A face varint above `uint.MaxValue`, or an alpha-mode varint outside `int32`, makes the override blob malformed (PBR faces omitted).
- **Sprite path.** The yaw-averaged live-sprite path was timed: 118 us a fragment against 10.4 us for its legacy twin, so at most about 0.5 s for a 64 x 64 sprite made wholly of
  PBR faces. No action. The PBR-heavy 2D region takes 1.36 times its legacy twin's time (stop line 1.5).

### Not modelled, recorded

- The widened lobe's error for tilted normals (above): curved faces, normal-mapped faces and a sprite's turned normals get a smooth specular within about
  16/255 on average, not 2/255.
- The tangent is flat per triangle.
- The direction of the normal map was derived from the viewer's shaders and pinned by tests; it was not compared with the owner's Firestorm shots at
  pixel level (the 512 px dev tile shows the brick panel in seven pixels).

### Evidence of the data-texture amendment

- `PbrConeTests`, `PbrTangentTests`, the updated `PbrFaceMaterialTests`, `PbrReaderTests` and `ProcessedGeometryStoreTests`;
  `PbrRenderTests` (goldens re-recorded after side-by-side review; F8's bricks with the normal map, flat, mirrored and rotated; F7's emissive
  pattern in the day row and at night).
- Existing non-PBR goldens pass unchanged. On the development grid only the two PBR regions, their zoom ancestors and `tileset.json`'s names changed.


## Amendment 2026-12-19: the cone shrinks with roughness, PBR in 3D structures, the normal map's green axis

This amendment (an owner decision and the owner's open question on the normal map's direction) changes the cone, wires
the PBR light stage into the 3D structure bake and corrects the sign of the normal map's green axis. The rest of the accepted decision and of the
data-texture amendment is unchanged.

### The cone scales with roughness

The owner's 2026-12-19 decision keeps the 60 degree half-angle for roughness 0.5 and above and shrinks it below, to no cone at all for a
perfect mirror, because a mirror's glint is a point and a 60 degree smear of it gave F3 (the mirror) the sun's glare instead of the sky
((221, 218, 232) under the fixed cone, (101, 119, 173) on the single view, which was the owner's expected sky blue).

- **Formula.** `thetaC(r) = 60 degrees * min(1, r / 0.5)` (`PbrCone.ConeHalfAngle`). The widened lobe's constant follows it,
  `alpha'^2 = alpha^2 + 0.2 tan^2(thetaC(r) / 2)` (`PbrCone.WideningAt`), so no cone adds no widening. At roughness 0 `PbrShade` takes the single view.
- **Each table row has its own cone.** The exact near-flat table of the data-texture amendment held one cone for every row; it now integrates each row over that row's
  `thetaC`. A cone that shrinks with roughness makes the average change faster across the sun angle, so the table is 76 rows (it was 25), logarithmic
  from `8/255` (it was 0.1) to 1, by the same 181 angles; 38 rows failed the bar at roughness 0.15 (4.5/255, row interpolation across the cone edge's
  sharp transition). Below the floor row the specular is blended to the single view by `roughness / floor`, so the mirror is continuous with it
  (at most 9/255 per 0.001 of roughness, near the roughness where the cone's edge crosses the sun's mirror image).
- **Verification.** The brute-force average over the cone against the table, after the display: from roughness 0.1, 450 cases, **worst 0.43/255**
  (bar 2/255, kept); below 0.1 (0.04 and 0.07) the bilinear row interpolation across the cone edge is the limit, **worst 4.2/255** against a bar of 5/255
  (a 16 million sample brute force showed the table's own quadrature exact there). The widened lobe for tilted normals: mean 8.8/255, worst 42/255 over
  118 random tilts (before: 16 and 97), the tilted-normal residual below roughness 0.5 smaller because the cone is.
- **At the dev grid's midday frame, display bytes.** F2 (rough gold, 0.5) unchanged at about (219, 177, 127); F3 (mirror) (228, 217, 244) to
  (95, 121, 198), the single view's sky blue; F4 (0.3) (114, 174, 234) to (155, 229, 255): its 36 degree cone still holds the sun 17 degrees off,
  so it keeps most of its glint and clips blue. Firestorm's oblique F4 reads about (64, 110, 190); a faster-than-linear shrink would keep F4 under a
  wider cone, but that is the owner's choice (open question). The dev tile at 512 px: F2 (217, 175, 128) both before and after, F3 (224, 214, 241) to
  (94, 120, 196), F4 (113, 172, 232) to (154, 225, 252).

### PBR in 3D structures

The 3D structure bake's colour transfer (ADR 0063) carries the material sample per texel instead of a colour and an emissive flag. A texel whose hit
is a PBR face is lit by `PbrShade` with the view straight along the texel's normal (`v = n`: head-on, the 3D mode of the cone, now with
the roughness-scaled cone), every other texel by `LightGrade` as before; a plant sample (PCode 95) stays legacy. A parent takes its children's
lit pages with no relighting, as before.

- **Where the sample lives.** The source triangle already carries its sampler, so a texel's face is the hit triangle's `Sampler.Pbr`; its data
  (metallic, roughness, occlusion, emissive and a normal-map tilt) is evaluated at the hit's barycentric weights into a stack-only `PbrTexel`, never
  stored per triangle or per texel. A kept sample (the nearest-sample fallback for a texel with no hit) holds a `ushort` index into a per-region
  `PbrFaces` table (distinct `PbrFaceShading` records) in the padding of its 20 byte record, so neither `SourceTriangle` (at most 144 bytes) nor
  `Sample` grows and `TheStopLinesFitTheMemoryBudgetInEveryPhase` is untouched; `StructureTextureTests` pins both sizes. A kept sample has no
  normal-map data (it takes the face's flat material).
- **Lighting.** `LightGrade.ShadePbrTexel` takes the texel's base colour, tilts the texel's own normal by the normal map's change from the source
  normal, takes the traced shadow as `lit = 1 - shadow` and calls the same `PbrShade.ShadeLinear` the 2D tile calls; the display step is the one the
  texel's frame always had. A roof texel of a PBR box therefore equals the 2D tile's pixel within 4/255 after haze (7 for the mirror, whose glint edge is
  steeper), in three legacy frames (`APbrRoofTexelIsLitAsThe2DTileLightsIt`).
- **Key.** `PbrLightingVersion` 2 (it was 1); the reuse key carries it only for a region with a PBR face, so only such regions are baked again.
- **A texel is 0.25 m,** so the bake cannot resolve a normal map's relief on a panel of 3 m (12 by 12 texels): the 3D page shows a PBR face's diffuse,
  its IBL, its emissive and the sun's specular, not the bricks' bevels (they are in the 2D tile at its full resolution).
- **Fallback not used.** The stop line (bake time above 125% of the build before's) was not crossed; the dev grid's 3D commit took the same time within 3%.

### The normal map's green axis (the open direction of the data-texture amendment)

Rendering the brick panel F8 of Map Lab Materiaux at 8192 px beside the owner's Firestorm shot showed the relief's vertical lighting inverted
(the left edges dark in both, the bottom edges dark in Firestorm, the top edges dark in ours). The data-texture amendment had taken the coordinate V to run down the
image (green `-dP/dv`); the face's native V runs up it, as the viewer's mikktspace bitangent's does, so green is `+dP/dv`. One sign in
`PbrTriangleFrame.TryTangent`; `PbrTangentTests` restated for V up, the four day-row goldens (day-classic, day-default, day-hdr, day-low-sun) re-recorded after side-by-side review (only
the brick panels F8, F8-mirror, F8-rotated and the textured F7 change). The earlier "not modelled" note about the direction is closed.

### Evidence of the 3D amendment

- `PbrConeTests` (the scaled cone, the mirror, the table at 76 rows), `PbrTangentTests`, `StructureTextureTests` (a PBR roof texel and the record sizes),
  `StructureBakeTests` (`PbrLightingVersion`), `PbrRenderTests` (goldens re-recorded after side-by-side review).

## Amendment 2026-12-20: Owner gate evidence

Information, not a pass mark: the colour difference between our 2D render of Map Lab Matériaux (1010,1020) and the owner's
Firestorm shot of the panel row straight down at midday under the map's own frame (`2026-12-18-1010-1020-panels-down.png`, 3775 by 334).

**Method.** Ours: `PbrRegionCropDevGridTests` at 8192 px (32 px per metre, production path, the region's own frame), each prim's 8 m crop. Panels are
matched by position: the row runs along y 46 m at a 6 m pitch from F1 (x 38 m) and the shot shows the same row at a 6 m (about 254 px) pitch, F10a's
slot empty in both, the F11 spheres last; prim-08 is F6 and prim-10 is F8 as the 3D amendment found. The mean is the arithmetic mean of the displayed sRGB
values over a centred square of 56% of the 3 m face's side (about 54 px ours, 71 px Firestorm, so the edges, the side faces and the shadows are out);
the textured and cut-out panels (F5a-c, F6, F7, F8) are averaged over that whole square, holes and the terrain seen through them included. A sphere
is averaged over its visible disc (an ellipse in the shot), scaled the same way. ΔE2000 is `eng/fidelity/fidcolour.py`'s, kL = kC = kH = 1, between the
two means. The shot is one perspective view from about 40 m, ours orthographic, F10a (an empty slot,
so the terrain there) differs by 2.1 and F10b by 0.4: the terrain's own difference between the two renders is therefore about 2.

| Panel | Ours (sRGB) | Firestorm | ΔE2000 | Note |
| --- | --- | --- | --- | --- |
| F1 rough dielectric | 130 160 100 | 132 161 99 | 0.7 | |
| F2 rough metal | 217 175 128 | 137 121 103 | 21.2 | Metal: the colour is the environment's. Ours is the sky stand-in averaged over the roughness-scaled cone; the viewer's probe gave pale yellow from one end of the row and grey from the other |
| F3 mirror metal | 94 120 196 | 81 114 204 | 2.8 | Excluded: judged by eye only (the viewer's probe reflection is wrong; owner). The number is a plain mean of a mirror's sky |
| F4 blue metal | 154 225 252 | 65 110 190 | 34.8 | Metal under a 36 degree cone that still holds the sun 17 degrees off; Firestorm's single view reads blue |
| F5a OPAQUE | 151 130 119 | 157 130 114 | 2.7 | Holes white in both |
| F5b MASK | 128 106 80 | 132 108 79 | 1.6 | Right half and the holes cut in both, terrain shows |
| F5c BLEND | 118 104 82 | 124 107 83 | 2.2 | |
| F6 arrows | 182 163 146 | 183 164 145 | 0.8 | |
| F7 emissive target | 126 104 69 | 127 104 66 | 1.1 | |
| F8 bricks | 129 78 76 | 132 81 73 | 2.4 | Mean over a patch of whole bricks; the relief's lighting is not separated out |
| F9 red override | 144 11 21 | 254 2 5 | 23.1 | Ours dark red, Firestorm saturated red. Not investigated; a metal's colour comes from its reflection, so it is probably the same environment effect as F2 and F4 |
| F10a hidden | terrain 120 109 81 | terrain 126 113 84 | 2.1 | Absent in both (an empty slot in the render and in the shot) |
| F10b shown | 111 149 171 | 112 150 172 | 0.4 | |
| F11 sphere in F2 | 162 151 137 | 141 128 104 | 9.0 | Information. Our sphere is a 2 m sprite at 32 px per metre; the shot's disc is an ellipse from the oblique view |
| F11 sphere in F3 | 145 188 239 | 110 135 182 | 16.2 | Excluded: mirror, by eye only |

Side-by-side crops (ours | Firestorm, with and without the inset outlined), the render's prim crops and the script (`gate_table.py`) are in
`artifacts/pbr-gate/` (git-ignored). Rebuilding: run the dev-grid crop test at `ANAX_PIXELS=8192`, then
`python3 artifacts/pbr-gate/gate_table.py RENDER_DIR OUT_DIR`.
