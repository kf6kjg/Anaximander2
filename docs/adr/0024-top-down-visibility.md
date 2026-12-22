# 0024. Enforce top-down visibility before improving shape fidelity

- Status: Accepted
- Date: 2026-11-17
- Recorded: 2026-11-17
- Kind: Change
- Implementation: top-down visibility
- Supersedes: None; refines the visibility behavior of 0003 and 0017
- Superseded by: None
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the 16-layer capacity of a pixel and the abort when a tile's raster work is exhausted do not apply. The default is this record as written

## Context

The bounding-box renderer ignored face and texture alpha and painted buried
geometry over terrain. Invisible objects could therefore paint visible map art.
Owner direction selects one renderer that progressively gains geometry fidelity,
with omission preferred whenever visibility cannot be established. Persisted
state remains the source; scripted changes between persistence events are outside
this renderer's contract.

## Decision

Multiply texture-entry face alpha by texture alpha. Process every source pixel
for an area-weighted summary; RGB is weighted by alpha so invisible RGB cannot
contribute color. Retain mean alpha and the fraction of source pixels whose alpha
is at least 250/255. Omit effectively transparent faces, known invisiprim and
transparent built-ins, malformed texture entries, and unknown or undecodable
prim textures. Terrain retains its established fallback palette. Transport
failures abort the render and retain prior output; misses are not success-cached.

Depth-test interpolated surface heights against terrain in region-local metres.
Composite partial-alpha fragments in increasing height order. Whole-tile work exhaustion aborts publication. A pixel exceeding the bounded
translucent-layer capacity omits its entire object composite and retains only
the terrain/water baseline, rather than drawing an arbitrary subset.
Keep the altitude policy until separately changed; an invalid prim must not
suppress unrelated valid prims.

Water approximates the pinned viewer's top-down attenuation using default density
16 and attenuation pow(0.98, max(submerged depth, 0.1) * density), toward the
existing water palette. Terrain still occludes submerged geometry. This is a
deterministic approximation; it does not add environment settings, refraction,
reflection or a physically complete water model.

## Consequences

Output pixels deliberately change. Startup already re-renders known regions and
rebuilds zoom trees; offline retained images keep their former style until an
update. PNG zoom cache format/meaning is unchanged, so png-v1 remains valid.
Missing prim textures now omit geometry, which reduces fidelity during missing
assets but closes the uncertain-visibility abuse path. A future live overlay
must use the same combined-alpha, invisiprim and omit-if-uncertain contract.

## Evidence

- [Pinned upstream findings](../evidence/upstream-geometry.md) identify
  Firestorm invisiprim IDs, transparent built-ins and water shader semantics.
- [Renderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs),
  [texture summary](../../Source/Anaximander/Texture/Texture.cs), and
  [visibility fixtures](../../Source/UnitTests/Rendering/VisibilityTests.cs).
