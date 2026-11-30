# 0047. Light projectors as textured frustum lights

- Status: Accepted
- Date: 2026-11-30
- Recorded: 2026-11-30
- Kind: Change
- Historical evidence: Not applicable
- Implementation: Brief 04 stage P1 (owner direction 2026-11-29): `ExtraParams.TryRead`/`TryReadLight` (0x40), `Projector` and `ProjectorTexture`, `SceneLight`/`SceneLights`, `OBBRenderer.SceneLightsOf` and its texture binding, `TextureCache.GetIfPresentAsync`, the light query in `Prim`; container-free unit and render tests with reviewed synthetic scenes and real-MySQL light-query tests on the disposable fixtures; one read-only before/after render of the 13-region development grid at 512 px (below); not compared with a viewer, its database counts not taken, not run on an operator grid; the constants named below are provisional
- Supersedes: [0034](0034-environment-light-and-haze.md), only (a) that every prim light is summed as a point light, now not for a light whose prim also has a light-image parameter with a non-null texture, and (b) the amendment's list of what the light query selects, which now also includes the prim's own rotation and scale. Extends [0035](0035-environment-shadows-from-a-height-field.md): projectors cast no shadow in this stage; Brief 04 stage P2 adds a shadow map per projector and amends this record. Everything else in both records stands
- Superseded by: None

## Context

A **projector** in Second Life and Halcyon is a prim light (`ExtraParams` kind `0x20`) with a second parameter, the light image (kind
`0x40`): a texture UUID, a field of view, a focus distance and an ambiance. The viewer draws it as a spot light that projects the texture
through a frustum. Before this record the map read only `0x20`, so a projector was summed as a point light ([0034](0034-environment-light-and-haze.md)):
a full sphere of 1.5 x radius at full strength, lighting everything behind and beside the projector and ignoring the texture. Since
[0043](0043-light-and-shadow-every-region.md) that shows on every graded tile, most visibly at night.

Owner direction (2026-11-29): projectors are frustum lights that project their texture's colours (and, in a later stage, cast shadows);
a malformed light-image parameter is read the way the viewer reads it; a missing or undecodable texture follows the viewer, unless that risks
licence trouble. The standing decisions apply: one renderer evolving in place, shading baked into the base tiles, everything behind
`[Environment] Enabled`.

Viewer evidence, Firestorm 26.5.0 at `e5a7184a` (`../viewers/phoenix-firestorm`, read, never copied):

- **The parameter.** `llprimitive.cpp` 2205-2225: `LLLightImageParams` defaults to a null texture and `(FOV, focus, ambiance) = (pi/2, 0, 0)`;
  `unpack` reads the UUID, then a vector of three floats. `lldatapacker.cpp` 639-649 and 695-705 with `lldatapacker.h` 212-222: each field is read
  only when enough bytes remain after the cursor, and a skipped field does not move it. `llviewerobject.cpp` 1634-1647 and 6949-6967: every
  entry is unpacked into the object's one parameter block (`getExtraParameterEntryCreate`), `unpack`'s result is ignored and the entry is marked in use.
  `llprimitive.h` 353: a light is a projector exactly when the texture is not null. `llvovolume.cpp` 3481-3485: `getIsLight` reads only the light parameter.
- **The frustum.** `pipeline.cpp` `setupSpotLight` 10088-10155: the axis is local `-Z` turned by the render rotation (10102); the perspective
  origin sits behind the `-Z` face at `dist = (scale.y / 2) / tan(fov / 2)` (10109); near is `dist`, far `1.5 radius + dist - scale.z` (10121-10125);
  vertical FOV `fov`, aspect `scale.x / scale.y` (10128); GL `glm::perspective` (10148, default right-handed, depth -1..1) then a 0..1 bias.
  The mip count is `log2(width)` of the bound image (10224).
- **The light.** `class3/deferred/spotLightF.glsl`, the legacy (non-PBR) branch 189-219, with `class1/deferred/deferredUtil.glsl`:
  `clipProjectedLightVars` (138-155) rejects a point at or beyond the light's sphere (`size = 1.5 radius`, from the prim's centre) or nearer than the near
  plane; the legacy branch then requires `0 < u, t < 1` and depth `> 0`. **No far-plane test exists**: far only sets the blur range. `calcHalfVectors`
  (114-128) clamps `n.l` (toward the frustum origin) to at least `1e-6`, so the branch's `n.l > 0` guard is always true. Diffuse is
  `colour x texel x n.l x calcLegacyDistanceAttenuation` (95-104); the texel (`getProjectedLightDiffuseColor` 247-254, `getTexture2DLodDiffuse`
  209-225) is sampled at `lod = clamp((l_dist - focus) / range, 0, 1) x mips`, where `l_dist` is the point's distance along the axis from the prim's
  centre and `range = far - near`, converted with `srgb_to_linear`, multiplied by its alpha and faded toward the border by
  `clamp(d / (0.25 min(lod / (mips / 2), 1)), 0, 1)`, a factor applied to colour and alpha alike, so it counts twice. Ambiance
  (`getProjectedLightAmbiance` 230-241, `getTexture2DLodAmbient` 193-207) is `ambiance x (n.l/2 + 1/2 + 1 + (n.l)^2/2 + 1/2) x attenuation`, at most
  `1 - n.l x attenuation`, times colour and the coarsest texel faded radially (`clamp((0.25 - r^2) / 0.25, 0, 1)`, again twice), and the legacy branch
  weights it by `max(n . -l, 0)` (218): it reaches only surfaces facing **away** from the origin. The PBR branch (161-187) weights by `n.l` and scales by 3.25.
- **The image.** `llvovolume.cpp` 3596-3613 fetches the texture; `llrender.cpp` 248-256 binds `bindDefaultImage` (`llviewertexture.cpp` 930-950) for a
  texture with no image data, which `LLViewerTextureManager::init` (378-421) generates as 128 x 128 RGB, every byte `0x7f`. Images are decoded bottom
  row first (`llimagej2coj.cpp` 917; the KDU path flips too), so texture `t = 0` is the image's bottom; textures are `GL_RGB8`/`RGBA8`, not sRGB formats
  (`llimagegl.cpp` 1406), so filtering is in encoded values; the default sampler wraps and is trilinear (`llimagegl.cpp` 566-567, `llrender.cpp` 500-502).

Halcyon at `b0b17690` (`src/Halcyon.Framework/PrimitiveBaseShape.cs`, read only): `ReadProjectionData` (1414) is called only for an entry of at least 28
bytes (1087); the FOV setter clips to 0..3 (289-292, which passes NaN) and the ambiance to at least 0 (306-310); the stored blob is regenerated from the
parsed shape with one 28-byte entry. Stored data therefore reaches the map as exactly 28 bytes once per prim, with only NaN, infinite or out-of-range focus
and NaN FOV or ambiance left to handle. The viewer-faithful length handling below is defensive.

## Decision

**Read `0x40` the way the viewer does** (`ExtraParams.TryRead` with the light image). Starting from the viewer's defaults, each `0x40` entry, in blob
order, sets the texture when it holds at least 16 bytes, then the three floats when 12 more follow; an entry of 12 to 15 bytes, too short for the UUID,
sets the floats from its first 12 bytes (the skipped UUID did not move the cursor); extra bytes are ignored. A repeated entry is laid over the earlier
ones, so the last entry long enough for a field wins it. Nothing is range-checked. The light-image parameter never refuses the blob; broken framing still
refuses it, as for every parameter. The light read of [0034](0034-environment-light-and-haze.md) keeps its strictness (a repeated or wrong-length `0x20`
gives no light): Halcyon makes both cases unreachable, and one rule for both parameters would change a shipped behaviour for no observed gain.

**What shines** (`ExtraParams.TryReadLight`). No usable light parameter: no light, with or without `0x40` (as `getIsLight`). A null texture: an ordinary
point light, exactly as before, whatever the other `0x40` values are (the viewer never uses them). A non-null texture: a projector, unless its FOV, focus
or ambiance is not finite, which gives the prim **no light at all** (the viewer's output is empty for a NaN FOV and undefined otherwise). A frustum that is
not a number anywhere (FOV 0 puts the origin at infinity; far equal to near) also gives no light, as in the viewer. A projector whose own rotation is missing,
not near unit length (the geometry loop's test) or whose scale is not finite cannot be aimed and gives no light; a point light needs neither.

**The frustum** (`Projector.Create`) follows `setupSpotLight` in double precision: `Forward`, `Right`, `Up` are the prim's local `-Z`, `+X`, `+Y` turned by
its render rotation, composed for a child exactly as the geometry loop composes it (normalized root times normalized own); origin, near, far and aspect as above.
**The gate** (`Projector.TryProject`) is the viewer's homogeneous test, literally: the GL perspective and bias, rejected when the biased depth is negative,
then `depth > 0` and `0 < u, t < 1` strictly; the sphere test and the legacy attenuation stay `SceneLight`'s, measured from the prim's centre. The far plane
is not a gate.

**The light** (`Projector.Factor`), per channel before the light colour: the legacy diffuse term, `linear(texel) x alpha x fade^2 x n.l x attenuation`, plus
the legacy ambiance term above, and the sum floored at 0 per light (the shader's final `max`). `SceneLights.Irradiance` adds `colour x factor` for a projector
in the same canonical loop as point lights, whose arithmetic is unchanged. **The legacy path is chosen** because the map has one lighting model and its surfaces
are legacy: ambiance therefore lights only surfaces inside the frustum that face away from the projector (seen from above: the tops of things above an upward
projector), never a floor under a downward one. No shadow is applied: P2 multiplies the diffuse term, and only it, by the projector's shadow.

**The image** (`ProjectorTexture`) comes through the texture cache like a face texture, so the processed store keeps the same kind-1 colour summary it keeps
for faces; nothing new is stored and no store version changes. Sampling follows the GL sampler: bilinear in the stored (sRGB-encoded) values with wrapping,
trilinear between levels, `t` from the image's bottom. The cache keeps levels of at most 32 texels on the longest axis and not the source size, so:
- the level of detail is counted the viewer's way, `log2(viewer width)` levels from the full image, and mapped onto the kept chain; finer viewer levels use
  the 32-texel level;
- a chain smaller than 32 texels is the whole image; a chain capped at 32 texels is taken to come from an image **512** texels on its longest axis
  (`ProjectorTexture.AssumedLargestAxis`, provisional), so the blur grows with distance as it would for a 512-texel image. Keeping the true size would need a
  new summary field and a processor version (every region file recomputed); not done here.
- the kept levels average colour weighted by alpha and store un-premultiplied colour; GL averages channels plainly. Only textures with partial alpha differ.

**Missing, undecodable and non-texture images project the viewer's grey.** `TextureCache.GetIfPresentAsync` tells a missing asset (null, never memoized) from
a real image; `TextureDecodeException` (a decode failure, or an asset that is not a texture) is logged and also projects grey. The grey is a constant,
`ProjectorTexture.Grey`: every channel `0x7f`, opaque, 128 texels wide for the mip count (7). No asset or code is copied, so there is no licence question and
no projector is skipped. (The viewer derives the mip count from the missing texture's own reported width, which is undefined; 128 is the grey image's.) For a
one-texel image, where the viewer divides 0 by 0 in the edge fade, the map uses `min(2 blur, 1)`, the value every other width gives. Other read failures (the
cache's deadline) fail the tile, as for any texture. Images are read only for the projectors that survive the cap, once per distinct id, with the caller's
cancellation; the cache's rule that a read finishing after every caller cancelled never persists the asset applies unchanged.

**Reach, cells and the cap.** The frustum lies inside the point light's sphere, so the 30 m reach, the 16 m cell grid and the 128-light cap are unchanged.
**Ranking is unchanged too:** a projector's `Power` is the point light's (peak colour x size squared). It is as bright where it shines as the point light
would be, and with an unchanged ranking the set of kept lights is exactly what it was before this record, so drawing projectors never moves another
lamp in or out of a crowded region; the texture is never consulted, so the ranking cannot depend on whether an asset could be read. The alternative,
scaling a projector's `Power` by the share of directions its frustum covers (`asin(sin(half FOV x) sin(half FOV y)) / pi`, 1/14 for the lab's FOV 1.0
square), was implemented first and rejected: on the development grid's Map Lab Night (200 lamps, more than the cap) it ranked every projector below the
lamp spiral, so they vanished from the map and other lamps took their places. The canonical order gains a final comparison of the projector's inputs, so it
stays total and point-light-only scenes sum in the same order.

**The light query** (`Prim.LightQuery`) also returns `pr.Rotation*` and `ps.Scale*`; `PrimLight` carries them. The schema allows NULL rotation columns: a
NULL or out-of-range value makes them unknown (that projector gives no light) instead of failing the read, so a point light's tile is never blocked by
columns it does not need. Filters, bounds, ordering and the byte pattern are unchanged: a projector's blob still holds the light parameter, and a `0x40`
alone is not returned.

## Consequences

A projector on the map now lights a textured rectangle (or a trapezoid where its frustum meets the ground obliquely) instead of a disc, nothing behind or
beside it, in its texture's colours, blurred and edge-faded with distance as in the viewer; a missing image lights it grey. Point lights, scenes without
projectors and `Enabled = false` render byte-identically (the earlier lamp goldens pass unchanged). The cost is one extra branch per light in reach of a pixel
and one texture read per distinct projector image per render.

Limits, all unverified against a viewer: projection resolution is at most 32 texels per axis; the assumed 512-texel source sets the blur for large images;
alpha-weighted mips differ from GL's for textures with partial alpha; the viewer's specular and environment-reflection terms, the PBR branch, the classic-mode
0.9 scale and HDR scaling are not modelled (as for point lights in 0034); the far plane does not clip, as in the viewer, so a long-radius projector lights to
its sphere; a scale axis of 0 or a negative FOV is evaluated literally. Projectors do not cast shadows yet (P2).

## Evidence

- Source: [ExtraParams](../../Source/Anaximander/Geometry/ExtraParams.cs), [Projector and ProjectorTexture](../../Source/Anaximander/Environment/Projector.cs),
  [SceneLights](../../Source/Anaximander/Environment/SceneLights.cs), [OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
  [TextureCache](../../Source/Anaximander/Texture/TextureCache.cs), [light query](../../Source/DataReader/Entities/Prim.cs).
- Tests: [light-image read](../../Source/UnitTests/Geometry/ExtraParamsLightImageTests.cs) (28-byte read, defaults, 12-15, 16-27 and long entries, repeats
  laid over, non-finite values, null texture, `0x40` without `0x20`, framing); [projector function](../../Source/UnitTests/Environment/ProjectorTests.cs) (frustum
  numbers, aspect and FOV against the projected footprint, axes from rotations, child composition, gate in front, behind, between origin and near plane and
  beside, far plane not a gate, null texture, non-finite and FOV 0, image orientation upright and turned with a four-quadrant image that fails if mirrored or
  rotated, linear texel value, grey constant, mip count, blur levels, edge and radial fades, ambiance at the `n.l` extremes, the cap keeping exactly what a
  point-light reading keeps, order independence); [renders](../../Source/UnitTests/Rendering/ProjectorRenderTests.cs) (textured rectangle at night, grey for missing, undecodable and
  non-texture images, disabled, null-texture and no-light cases byte-identical, one read per image, a late read after cancellation not persisted; review images
  `projector-night-square.png` and `projector-night.png`, inspected before its hash was recorded: sharp, blurred, aspect 2, grey, child under a yawed root and a
  horizontal projector, beside the same lights drawn as point lights); [MySQL light query](../../Source/UnitTests/Database/LightReadTests.cs) (own rotation and
  scale, the child's apart from its root's, NULL rotation, `0x40`-only row not returned). The point-light goldens of
  [EnvironmentLightTests](../../Source/UnitTests/Rendering/EnvironmentLightTests.cs) and
  [EnvironmentShadowTests](../../Source/UnitTests/Rendering/EnvironmentShadowTests.cs) are unchanged.
- Development grid, 2026-11-30, 512 px PNG, rendered read-only with this commit's parent and with this change (12 regions rendered, one offline): 13 of 14
  files byte-identical, including every region without projectors and the ocean tile; only Map Lab Night (1020, 1000) differs, and only where its
  projectors stand: their full white discs became small rectangles and trapezoids, one of them the four-quadrant image, upright and unmirrored as
  predicted (top-left red, top-right green, bottom-left blue, bottom-right yellow), and the 200-lamp spiral is unchanged. The region appears to hold the
  projectors Halcyon's seed builder makes (`tools/Halcyon.SeedBuilder/LabProjectors.cs` at `b0b17690`: 17 projectors, 14 cases); which drawn shape is which
  case was not established, no database count was taken, and nothing was compared with a viewer. That lab's quadrant image is 64 px, so its blur here uses the
  assumed 512 px (9 levels) where the viewer uses 6.
- Pending: the development grid's read-only counts, a case-by-case check of the lab's projectors against the manifest, the owner's look in a viewer; P2's shadows.
