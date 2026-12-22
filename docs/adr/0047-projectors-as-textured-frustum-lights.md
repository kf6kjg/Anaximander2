# 0047. Light projectors as textured frustum lights

- Status: Accepted
- Date: 2026-11-30
- Recorded: 2026-11-30
- Kind: Change
- Historical evidence: Not applicable
- Implementation: owner direction 2026-11-29: `ExtraParams.TryRead`/`TryReadLight` (0x40), `Projector` and `ProjectorTexture`, `SceneLight`/`SceneLights`, `OBBRenderer.SceneLightsOf` and its texture binding, `TextureCache.GetIfPresentAsync`, the light query in `Prim`; the shadow amendment below: `ProjectorShadowMap`, `ProjectorCasters`, `ProjectorShadowBudget`, `TerrainCaster` and the caster collection in `OBBRenderer`, amended after a review; container-free unit and render tests with reviewed synthetic scenes and real-MySQL light-query tests on the disposable fixtures; one read-only before/after render of the 13-region development grid at 512 px (below); not compared with a viewer, its database counts not taken, not run on an operator grid; the constants named below are provisional
- Supersedes: [0034](0034-environment-light-and-haze.md), only (a) that every prim light is summed as a point light, now not for a light whose prim also has a light-image parameter with a non-null texture, and (b) the amendment's list of what the light query selects, which now also includes the prim's own rotation and scale. Extends [0035](0035-environment-shadows-from-a-height-field.md): projectors are shadowed by a depth map of their own (the amendment below), not by its height field. Everything else in both records stands
- Superseded by: None
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the projector shadow budget does not apply. The default is this record as written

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
projector), never a floor under a downward one. The projector's shadow (amendment below) multiplies the diffuse term and only it.

**The image** (`ProjectorTexture`) comes through the texture cache like a face texture, so the processed store keeps the same kind-1 colour summary it keeps
for faces; nothing new is stored and no store version changes. Sampling follows the GL sampler: bilinear in the stored (sRGB-encoded) values with wrapping,
trilinear between levels, `t` from the image's bottom. The cache keeps levels of at most 32 texels on the longest axis and not the source size, so:
- the level of detail is counted the viewer's way, `log2(viewer width)` levels from the full image, and mapped onto the kept chain; finer viewer levels use
  the 32-texel level;
- a chain smaller than 32 texels is the whole image; a chain capped at 32 texels is taken to come from an image **512** texels on its longest axis
  (`ProjectorTexture.AssumedLargestAxis`, provisional), so the blur grows with distance as it would for a 512-texel image. A genuine 32-texel image
  cannot be told from a capped chain and is treated the same way, as a 512-texel source. Keeping the true size would need a
  new summary field and a processor version (every region file recomputed); not done here.
- the kept levels average colour weighted by alpha and store un-premultiplied colour; GL averages channels plainly. Only textures with partial alpha differ.

**Missing, undecodable and non-texture images project the viewer's grey.** `TextureCache.GetIfPresentAsync` tells a missing asset (null, never memoized) from
a real image; `TextureDecodeException` (a decode failure, or an asset that is not a texture) is logged and also projects grey. The grey is a constant,
`ProjectorTexture.Grey`: every channel `0x7f`, opaque, 128 texels wide for the mip count (7). No asset or code is copied, so there is no licence question and
no projector is skipped. (The viewer derives the mip count from the bound texture object's own width: an image that never received data reports width 1
(`LLImageGL::getWidth` returns the larger of `width >> discard` and 1, and the width starts at 0; `llimagegl.cpp` 549, 2034-2042), so its
`proj_lod` is 0 and the shader's edge fade divides 0 by 0. The map uses the grey image's 128 px instead, which changes nothing for a uniform
image and keeps the fade defined.) For a
one-texel image, where the viewer divides 0 by 0 in the edge fade, the map uses `min(2 blur, 1)`, the value every other width gives. Other read failures (the
cache's deadline) fail the tile, as for any texture. Images are read only for the projectors that survive the cap, once per distinct id, with the caller's
cancellation; the cache's rule that a read finishing after every caller cancelled never persists the asset applies unchanged.

**Reach, cells and the cap.** The frustum lies inside the point light's sphere, so the 30 m reach, the 16 m cell grid and the 128-light cap are unchanged.
**Ranking is unchanged too:** a projector's `Power` is the point light's (peak colour x size squared). It is as bright where it shines as the point light
would be, and with an unchanged ranking every projector that gives light keeps exactly the slot it had as a point light, so drawing projectors moves
no other lamp in or out of a crowded region. The one exception is deliberate: a projector that gives no light (FOV 0, a non-finite
value, a missing or unusable rotation or scale) is dropped before the cap, where before this record it was a point light holding a slot, so in a
region over the cap the next lamp takes that slot; a light that lights nothing should not displace one that does
(`ProjectorShadowTests.AProjectorThatGivesNoLightHoldsNoSlotUnderTheCap`); the texture is never consulted, so the ranking cannot depend on whether an asset could be read. The alternative,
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
its sphere; a negative FOV is evaluated literally; a zero x or y scale gives no light here (the frustum is not a number), where the viewer, for
`scale.y = 0`, still lights a fan along the texture's centre column: a recorded difference, unreachable through Halcyon's minimum prim scale
. Shadows: see the amendment.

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
- Pending: the development grid's read-only counts, a case-by-case check of the lab's projectors against the manifest, the owner's look in a viewer; the projector shadows.

## Amendment 2026-11-30: projector shadows

Owner direction (2026-11-29): every projector the map renders casts shadows, deliberately past the viewer's limit of two; point lights cast
none, and that stays; the shadow takes the diffuse term only; use a depth map per projector over the render's own triangles and terrain,
not [0035](0035-environment-shadows-from-a-height-field.md)'s height field, which treats everything below a top surface as solid and so would
put a projector under a ceiling or an eave in the shadow of the roof above it.

**Viewer evidence** (Firestorm `e5a7184a`, read only). `pipeline.cpp` 11497-11629: at most two spot shadows (`mShadowSpotLight[0..1]`, chosen by
`updateSpotLightPriority`, faded in and out), only with `RenderShadowDetail` above 1 (1139-1150, two maps the size of the screen times
`RenderShadowResolutionScale`, default 1.0). Each is rendered (11548-11619) with the projector's own view and `glm::perspective(fov, aspect,
dist + 0.01, dist + 1.5 radius)`, depth clamp off, by `renderShadow` (10442-10600): back faces culled (`LLGLEnable cull(GL_CULL_FACE)` with
`glCullFace(GL_BACK)`, `llrender.cpp` 786), the opaque passes drawn as plain volumes, alpha-masked faces cut by their mask, alpha-blended faces by
`ALPHA_BLEND_CUTOFF` 0.598 with those below 0.88 dithered to half (`shadowAlphaMaskF.glsl` 40-58), and the draw pools with shadow passes, the
terrain among them (`renderGeomShadow` 4525-4565, `lldrawpoolterrain.cpp` 187-198). The projector's own prim is left out (3480, SL-11353). The
lookup (`shadowUtil.glsl` 73-94, 197-230) moves the receiver `RenderSpotShadowOffset` (0.04 m) along its normal, biases the depth by
`RenderSpotShadowBias` (-0.0002) times 0.8 in the 0..1 depth range, and averages five jittered shadow-sampler taps; `spotLightF.glsl` 114-122 and 211
multiply the diffuse term only by it. **Differences from the request:** none in substance; the request does not mention back-face culling, the own-prim
exclusion, the 0.04 m normal offset or that alpha-blended faces cast above 0.598.

**Decision.**

- *One depth map per kept projector* (`ProjectorShadowMap`), a perspective raster of the projector's frustum at **256 x 256** texels
  (provisional; 256 KiB of floats each, at most 32 MiB at the 128-light cap), near `dist + 0.01` and far `dist + 1.5 radius` as in the viewer,
  storing for each texel the distance along the axis of the nearest caster, with perspective-correct depth and texture coordinates and near-plane
  clipping. A dedicated depth-only rasterizer is used, not `SurfaceRasterizer`: that one projects straight down, keeps only faces that point up
  and lie on the tile, and composites colour, water and layers; a projector needs a perspective view, faces of every orientation (a wall, an
  underside) and geometry off the tile square. It is about a hundred lines and shares the picture's samplers.
- *Casters follow the picture* ([0024](0024-top-down-visibility.md), [0026](0026-coarse-prim-meshes-and-depth.md)): every triangle the geometry
  pass draws for a prim (or a plant) whose bounds the projector's light sphere reaches, with the face's own sampler, so omitted prims and faces
  (invisible, culled, unmappable, over a budget) never cast; a face that points away from the projector does not cast (the viewer's culling).
  Only *visibly opaque* texels cast, sampled alpha 255 (face alpha times texel alpha; the plant mask cut gives 255 or 0), the same rule as the E4
  height field ([0035](0035-environment-shadows-from-a-height-field.md)). This differs from the viewer, whose blended faces cast above alpha 0.598 and
  dither below 0.88: the map has no second depth layer for a half shadow, and one rule for what blocks light keeps both shadow kinds consistent.
  The projector's own prim (the light row's UUID) never casts.
- *Terrain casts shadows onto terrain and prims*, as in the viewer: a ridge shades its lee side. It is not rasterized into the depth map
  (amended after a review, which found the first version's whole-metre caster lattice half a sample away from the receivers, so on concave
  ground a point was shadowed by its own surface). Instead `TerrainCaster` tests the segment from the receiver to the projector's origin against
  the picture's own terrain surface (`OBBRenderer.TerrainSurfaceAt` inverts the terrain pass's pixel-to-sample mapping), sampled every 0.25 m,
  stopping once a rising segment is above the highest terrain sample under the projector's reach (`OBBRenderer.TerrainTopUnder`, exact because
  the blended height is bilinear) or leaves the region: the receiver is shadowed exactly where that surface rises above the segment. A surface
  point is therefore never shadowed by its own surface (no sampling-mismatch acne), by construction and without a bias; a ridge thinner than the
  sampling step can be missed (a shadow absent, never one that is wrong). Water does not cast. Neighbouring regions' prims do not cast (not read),
  as for E4. Tests: identity renders (no prims, shadows on equals off byte for byte) at 256 and 512 px over flat ground, a plane, a convex ridge,
  two parabolas, V valleys of slope 0.25 and 0.5 and sine hills, all seen from where no genuine occlusion exists; an independent oracle (a 2 cm
  march over the picture's terrain from each lit pixel) for oblique projectors over the V valleys and the sine hills, which must agree on every
  pixel outside a 5 cm terminator band (the hills have 32 genuinely occluded pixels, darkened); and a ridge-in-the-lee case (40 lee pixels
  shadowed by the ridge, 88 windward pixels lit).
- *Lookup* (`Visibility`): the receiver moves 0.04 m along its normal (the viewer's default offset); then each of the four nearest texels is
  compared with the depth at which that texel's own ray meets the receiver's plane, less a constant 0.02 m (receiver-plane depth; provisional
  constant covering single-precision rounding; the viewer's bias lives in non-linear depth and does not carry over), and the comparisons are
  blended bilinearly: a one-texel soft edge, the 2 x 2 filtering a GL shadow sampler does per tap. A point of a planar receiver is never
  shadowed by its own surface at any angle or FOV, and there is no slope-scaled bias. The first version's slope bias (1.5 texels times the
  tangent of the angle to the ray) detached shadows from their casters where texels are coarse, 0.27 m at FOV 2.8 and 0.52 m at FOV 3.0
 ; with the receiver-plane depth the first shadowed receiver past a thin wall's foot is 0.00 m away at FOV 1.5, 2.0, 2.8 and 3.0
  (`ProjectorShadowTests.AWideFovShadowStaysAttachedToItsCaster`, bound 0.10 m, 0.15 m at 3.0), and the shadow's far end stays within 1.5
  texels. The viewer's 5-tap jittered filter is not reproduced (its offsets are in screen-resolution texels, and the jitter is a screen
  pattern). A receiver outside the map or before its near plane is lit by the map; the terrain test still applies.
- *Use*: `Projector.Factor` multiplies the diffuse term by the visibility; the ambiance is never shadowed; point lights are untouched.
- *Order and memory*: the lights are resolved before the geometry pass (they come from their own query), the pass collects the casters only when a
  kept projector exists, then the maps are built one after the other (each is independent; a texel keeps the minimum depth, so neither prim order
  nor threads change a bit) and the caster lists are released as each map is done; the maps live with the render's looks and are released when
  the render returns. Cancellation is checked per caster. A caster entry (`ShadowCaster`) is about 144 bytes and is held once per projector that
  sees the triangle: at the triangle budget about 36 MiB, up to about 72 MiB while a list grows, beside the at most 32 MiB of maps, per
  concurrent render (`Startup.MaxParallelism` bounds the concurrent renders).
- *What is collected and read* (amended after a review): a triangle is kept for a projector only when that projector *sees* it
  (`ProjectorShadowMap.Sees`: it faces the projector and is not wholly outside the frustum's four side planes, before the shadow near plane or
  beyond its far plane), among the projectors whose light sphere reaches the prim's bounds. The cull is exact for the map: a rejected triangle
  never writes a texel. A face that only a projector could need (one that does not face up, so the picture never draws it) is textured only when
  some projector sees one of its triangles; for a prim outside every frustum no texture is read, no decode warning is logged and no read deadline
  can fail the tile that the picture would not have read (`ProjectorReviewRegressionTests.FacesNoProjectorCanSeeReadNoTexture`). The picture's
  own facing test is unchanged, a NaN cross product included.
- *Budget per tile* (`ProjectorShadowBudget`, provisional): at most 262 144 caster triangles, each counted once for every projector that sees it
  (the rasterizer's own triangle budget), and 268 435 456 shadow-map texel tests (the rasterizer's pixel-test budget) over all of a render's maps.
  A triangle no projector sees costs nothing. Exceeding either throws `ProjectorShadowBudgetException`, an `InvalidOperationException` like the
  rasterizer's budget, and the tile fails the same way, never with a shadow dropped; the message names the projector count, both counts and both
  limits, and what brings a region within the budget ("fewer projectors, narrower ones, or less detailed geometry inside their cones"). In batch
  mode the run then fails with "Map generation failed; existing complete tiles are retained." and that message, as for any render failure.
  Every render with projectors logs one line, "Projector shadows: N map(s), T of at most 262144 caster triangles, X of at most 268435456
  shadow-map texel tests." *Measured headroom:* the review's club (a floor, 100 cylinders and 60 spheres, about 12 000 triangles within reach)
  charges 6 463 triangles and 3.0 M texel tests with 16 projectors and 8 596 and 4.5 M with 24 (`ABusyClubWithManyProjectorsRendersWithinTheBudget`,
  which asserts under half the budget); the development grid's Map Lab Night (15 projector maps among 200 lamps) charges 8 triangles and
  100 106 texel tests at 512 px; eight projectors that see none of the club's 12 000 triangles charge nothing
  (`PrimsNoProjectorCanSeeSpendNoBudget`, run with a budget of 0).

**Consequences.** A projector's light now stops at what stands in front of it: a box casts its shadow inside the lit rectangle, a wall darkens
the ground behind it, overlapping projectors shadow each other's light, and a projector under an eave lights the ground beyond the roof's edge
exactly as without shadows. Every rendered projector casts, including the many a viewer would leave unshadowed, and the map shows no fading
between them. Scenes without projectors, point lights, `Enabled = false` and projectors with nothing in their frustum render byte for byte as before
(the first version's review golden is unchanged). Cost: one depth raster per kept projector of the triangles it sees (bounded by the budget), four depth
comparisons per lit pixel and a terrain march that ends once the segment rises above the local terrain. Limits, unverified against a viewer:
the 256-texel map is coarse for a wide FOV far away (a 2.8 rad FOV at 10 m is about 45 cm per texel), so a thin caster can miss every texel
centre (an absent shadow); translucent faces do not cast; neighbour prims do not cast; prims the geometry query omits do not cast, so a
lattice, a railing or a pot of prims no larger than 1 m on every axis ([0044](0044-keep-prims-with-any-large-axis.md)) lets a projector's
light through, and prims wholly off the tile square are not collected either; the constants are provisional.

**Evidence (projector shadows).** Source: [ProjectorShadow](../../Source/Anaximander/Environment/ProjectorShadow.cs), [Projector](../../Source/Anaximander/Environment/Projector.cs),
[OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs) and [its plant pass](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.Plants.cs).
Tests: [shadow maps](../../Source/UnitTests/Environment/ProjectorShadowTests.cs) (near and far, a box between projector and ground and its own
lit top, no peter-panning at the box's foot, no point of flat or sloped ground shadowed by its own surface at four tilts, the eave, a caster
behind the projector, inside its prim, beyond far and crossing the near plane, the own prim, terrain casting onto terrain behind a ridge, opaque,
translucent-face, translucent-texel and masked casters, order independence, receivers off the map, tiny casters, both budgets, diffuse-only,
wide-FOV attachment, an unaimable projector holding no slot); [review regressions](../../Source/UnitTests/Rendering/ProjectorReviewRegressionTests.cs)
(terrain identity renders and oracle, the ridge's lee, the club, unseen prims spending nothing, unseen faces reading nothing); [renders](../../Source/UnitTests/Rendering/ProjectorShadowRenderTests.cs)
(review image `projector-shadows.png`, inspected before its hash was recorded: the textured projector with a box's shadow, the eave lit as without
shadows, two projectors each shading the other's light, a wall's shadow; determinism across prim and light order; opaque, translucent and invisible
slabs; the own prim; the budget failure). Development grid, 512 px, rendered read-only with the first version (`bda7e58`) and with this change: Map Lab Night
(1020,1000) differs only by 339 darker pixels, at lab case 10 (a 3 m box 2.5 m east and 1.5 m north of a projector 12 m up: the shadow falls
north-east of the box, about 1 m past it) and lab case 3 (a projector 2 m up aimed north at a wall 8 m away: the ground behind the wall darkens);
case 11 (under the eave) is unchanged, as it must be for a depth map, and no other projector or region changed through this stage (region
1001,1000 changed between two runs of the same first-version build, a live change on the grid, and was excluded). Cases identified from Halcyon `b0b17690`
`deploy/compose/maplab/README.md` (positions table) and `tools/Halcyon.SeedBuilder/LabProjectors.cs`. After the review fixes, the same 12
regions rendered with `8b07a9d` and with the fixes: 13 of 14 files byte-identical, Map Lab Night differs by 14 pixels along the top of lab case
3's wall (at most 2 levels darker: the receiver-plane lookup), and the render logs 15 maps, 8 caster triangles and 100 106 texel tests. Pending:
database counts, the owner's look in a viewer at the highest shadow setting.

## Note 2026-12-18: PBR faces (ADR 0083)

The PBR branch of `spotLightF.glsl` (161-187: `n.l`, the punctual term toward the frustum origin, 3.25) was left aside above because the map
drew no PBR face. Since [0083](0083-pbr-materials.md) a PBR face is lit by it through `PbrShade`, with this record's frustum,
texels, fades, ambiance input and projector shadows unchanged; a `BLEND` face takes the forward pass's cone without the image, as the viewer sets
it up. Legacy faces keep this record's legacy branch.
