# 0072. Skirt bottoms follow the edge terrain, and the look salt comes from the configuration

- Status: Accepted; partly superseded by 0074 and 0077
- Date: 2026-12-16
- Recorded: 2026-12-16
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Tiles3D/TileMesh.cs` (`SkirtBottom`, per vertex), `Tiles3D/Glb.cs` (`Write` and `WriteWater`: the terrain material is single-sided),
  `Environment/LookSalt.cs` (`Resolve`, `LoadOrCreate(directory, warn, seed)`; `Generate` removed). Tests: `OceanTilesTests`
  (`SkirtBottomsFollowTheirOwnEdgeVertexNotTheRegion`, `SkirtsFaceOutwardAndTheTerrainMaterialIsSingleSided`, the parent floor test), `LookJitterTests`
  (`TheSaltIsKeptPrivatelyIsStableAndRestoredFromItsSeedWithOneWarning`, `TwoFreshStoresOfOneConfigurationGiveOneSaltAndOnePaneRampByteForByte`).
  Dev-grid renders (read-only database, disposable output) and headless-Chrome screenshots, below
- Extends: [0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md), [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md)
- Supersedes: in part, [0070](0070-the-3d-ocean-and-a-common-skirt-floor.md): "a region with ground below 0 hangs its skirts 1 m below its own lowest point"
  (`SkirtLevel`) and the double-sided terrain material of [0058](0058-terrain-and-water-3d-tiles.md) as 0070 left it. In part,
  [0069](0069-look-jitter-keyed-per-value-under-a-private-salt.md): "32 bytes from the operating system's CSPRNG ... kept in `.anaximander.look-salt`" as the salt's
  source (the derivation from the connection strings, which 0069 used only with no store, is now the source in every case)
- Superseded by: in part, [0074](0074-outward-skirts-as-a-darkening-cross-section.md): "The terrain primitive (surface and skirts) is single-sided" (the skirts are now a primitive of their own, still unlit and single-sided) and the open owner question about the streaked wall seen from the void (answered there; the bottoms' rule stands) In part, [0077](0077-skirts-built-by-the-page.md): the server's skirt bottoms, `min(0 m, edge terrain - 1 m)` per vertex (the page builds the walls and hangs every one to the ocean's height less the fade depth, or 0 m with no water look, and no wall where the edge is already lower), and the terrain-primitive wording about the server's walls. The single-sided terrain material and outward winding stand, and the look-salt decision is untouched

## Context

**Skirts.** ADR 0070 hung every skirt to 0 m, and a region with ground below 0 hung all of its skirts 1 m below its own lowest point. The owner's rule
(2026-12-16) was: "skirts at 0 except where the edge terrain drops below 0, then follows the edge terrain at 1 meter lower", per vertex and not per region,
for parents too. The owner also compared the page with Firestorm and reported a streaked vertical wall at a void edge whose land is above the ocean, and
suspected the terrain's double-sided material (the skirt's back face drawn from inside the region).

**The salt.** Two renders of one grid and configuration, each into its own disposable processed store, differed by one colour level in region 1010,1000's
water side-pane depth ramp (present before 0070, so not caused by it). Measured on the development grid with three Release
renders of one tree: two fresh stores differed in the look file and in every file that carries look values (1010,1000's leaf, its ancestors and the index);
a third fresh store given the first's `.anaximander.look-salt` was identical to the first everywhere except region 1001,1000's family, whose object moves on
the grid. `PaneRamp.Displayed` is a pure function of the shipped look codes (no clock, ordering or parallel state), so the cause was ADR 0069's salt:
each fresh store drew its own random one.

## Decision

**Skirts.** Each skirt vertex hangs to `min(0 m, that edge vertex's terrain height - 1 m)` (`TileMesh.SkirtBottom`), per vertex, in region tiles and parents.
The owner's wording has a step: at terrain 0 the skirt would sit at 0, and just below 0 at -1. The continuous formula was chosen so there is no 1 m step at 0.
It differs from the wording only for edge terrain between 0 and 1 m, which hangs to between -1 and 0 m (a flat edge at exactly 0 m hangs to -1 m). Every wall
has height, so the "no triangles when the top is already at the floor" case is gone.

**Single-sided terrain.** The terrain primitive (surface and skirts) is single-sided in `Glb.Write` and `Glb.WriteWater` (`doubleSided` false); the water, the
panes, the ocean and structures stay double-sided, and a plain tile's water quad has its own double-sided material over the same drape. The walls already
faced outward and every surface triangle faces up (tested), so the back of a wall is culled and a ray from inside a region passes the land edge to the ocean.
Seen from below the ground, the terrain is no longer drawn. This is core glTF: generic clients get the same result.

**The salt.** The salt is always derived: HKDF-SHA256 over the two private connection strings (`LookSalt.FromConfiguration`, as ADR 0069 already did with no
store). With a processed store, `.anaximander.look-salt` is a pinned copy: a missing or damaged file is restored from the derivation with one warning, and a
kept copy wins over a later configuration (a new database password does not move it). The CSPRNG path and `LookSalt.Generate` are removed. A store with an
older random salt keeps it. Two renders of one configuration agree whatever store they start from.

**Security assumption.** The salt is only as secret as the connection strings. The shipped default (no store) already relied on that. If the strings carry
no password, the salt derives from non-secret data and the jitter protects nothing beyond the quantization: keep a password in them, or accept that. The
salt is still never logged, published or part of a name (`ToString` hides it, only a keyed fingerprint enters the private reuse key), and two
installations with different configurations ship different values, so averaging across them gains nothing.

## Consequences

- A leaf changes in its skirts' bottoms only where edge terrain is under 1 m (none on the development grid: every skirt bottom is 0 m, 49 tiles, 7500
  vertex pairs, no violations) and in its terrain material. Every installation whose salt was random changes nothing until its file is lost; one with no
  file or store is unaffected.
- **Open owner question.** The streaked wall the owner described is not reproduced from inside 1000,1000: before and after, the views west, south and north
  show land meeting the ocean cleanly, because flat land occludes a wall's inner face. The wall is visible from the void side (the `voidedge` view and
  a view from region 999,1000): the outward, front-facing cliff above the ocean (here 25 m land over a 20 m ocean), textured with stretched edge texels.
  Single-siding does not remove it. Removing it means omitting or clipping skirts on void-facing edges, which changes ADR 0058's seam design; left to the owner.
- Region 1001,1000 and its ancestors differ between any two renders on the development grid (an object moves). The 2D output is unchanged.

## Evidence

- Tests above. Before/after screenshots: `artifacts/skirt-shots/{before,after}/` (not committed: `west-far`, `west-near`, `west-low`, `south-near`,
  `north-near` from inside 1000,1000; `void-west-of-1000`, `void-west-of-1010` from the void).
- Checks: `mise run build` 0 warnings, `mise run test` 401 + 157 + 1690, `test:demo` Node 99 and Python 27, `test:demo:browser` passed; two fresh-store
  environment renders have identical 3D output; classic 2D equals the old code's render of the same day; against the baseline recorded before, env 147 of 168 and
  classic 34 of 50 are identical, the rest from grid drift (the old code rendered the same day gives the same counts).
