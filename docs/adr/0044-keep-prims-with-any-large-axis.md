# 0044. Keep a prim when any axis is larger than a metre

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Historical evidence: the all-axes comparison is in the inline query of the legacy bulk prim read (`c124cbf`, 2017-01-01), and in Halcyon's `Scene.MarkMapTileTainted` (`part.Scale.X > 1f && part.Scale.Y > 1f && part.Scale.Z > 1f`), which the query mirrors. Neither says why every axis was required
- Implementation: the geometry query in `Source/DataReader/Entities/Prim.cs`; Docker MySQL read tests; a before/after count and render of the development grid; not compared with a live Halcyon database or an operator grid
- Supersedes: None; replaces only the geometry query's "scale above 1 m on every axis" test for non-plant prims, as stated in [0034](0034-environment-light-and-haze.md) ("excludes prims with any scale axis of 1 m or less") and carried by [0039](0039-linden-plants-as-top-down-templates.md) ("every other PCode still passes those tests exactly as before"); the 2017 rule itself was never recorded as a decision
- Superseded by: None
- Extended by: [0092](0092-animated-objects-as-a-still-frame.md): for a mesh posed on a skeleton the rule holds for what is drawn, not for its prim's box

## Context

The geometry query kept a non-plant prim only if `LENGTH(Texture) > 0 AND ScaleX > 1.0 AND ScaleY > 1.0 AND ScaleZ > 1.0`. A thin or flat prim has
one axis at or under a metre, so it was dropped however large it was in the other two: a 10 x 10 x 0.1 m plate (a floor, a road, a pad, a roof)
and a 0.1 x 0.1 x 5 m pole are not on the map. Owner direction, 2026-11-29: "large flat but not thick prims should show".

Evidence from the development grid database (read-only counts with the query's other filters, flags, `GroupPositionZ` and non-null PCode,
applied to both rules; plants are selected by PCode and are unaffected):

| Region | rows | non-plant kept before | after | newly kept |
| --- | --- | --- | --- | --- |
| Test Region A (`…0a0001`) | 51 | 16 | 41 | 25 |
| Test Region B (`…0b0001`) | 43 | 2 | 41 | 39 |
| Map Lab Shapes (`…0c0002`) | 324 (187 plants) | 92 | 102 | 10 |
| Map Lab Materials (`…0c0003`) | 216 (187 plants) | 1 | 29 | 28 |
| Map Lab Night, Fog, Dusk, Parcels, Parcels Locked, Edge (`…0c0004`–`…0c0008`, `…0c000b`) | 220–489 | 14–99 | 30–116 | 16–17 |
| Map Lab Offline, Crashed (`…0c0009`, `…0c000a`) | 173, 172 | 25, 24 | 25, 24 | 0 |

(The owner's figures, A losing 25 of 61 prims, B 39 of 52 and Materials 28 of 29, are these "newly kept" counts against the regions' prim
totals.) The renderer was checked for the same flaw: for ordinary prims it has no size test beyond non-positive scales and prims wholly off the tile;
a prim's footprint chooses only sculpt and mesh detail. The plants' renderer-side scale filter is the same all-axes shape (per axis,
`max(prim scale, rendered extent) > 1 m`) but is judged against the species' rendered size, not the prim's, and the owner kept plants as they are.

## Decision

For every non-plant PCode the query keeps a prim when `GREATEST(ps.ScaleX, ps.ScaleY, ps.ScaleZ) > 1.0` and the texture entry is nonempty; it
drops only a prim no larger than 1 m on every axis. A NULL scale column gives a NULL `GREATEST` and excludes the row, as the old comparison did. The
nonempty-texture test, the moving-prim flags ([0038](0038-exclude-moving-prims-by-real-flags.md)), `GroupPositionZ < 766`, the non-null PCode and
the plants' exemption are unchanged. The plants' renderer filter, the light query and the renderer's own omissions are unchanged. No setting is
added; the 1 m threshold stays a constant of the query.

## Consequences

More prims reach the rasterizer in prim-heavy regions (up to 39 of 52 in Test Region B, 28 of 29 non-plant rows in Map Lab Materials), so the
triangle and pixel-test budgets of [0026](0026-coarse-prim-meshes-and-depth.md) are reached sooner in a region full of flat or thin prims; a
region that exceeds the budget fails its tile as before, not silently. Thin prims seen from above are a roof only: a pole is a small square and may
cover no pixel centre of a coarse tile. Halcyon's own `MarkMapTileTainted` still ignores a change to a prim that is 1 m or less on any axis, so
Halcyon will not notify for an edit of such a prim alone until that rule changes (Halcyon is a separate repository and is not touched here); a later
render of the region still shows it. Prim data in the processed region store is keyed by asset, not by the prim list, so no cache migration is
needed. Not covered: any real operator grid; the effect on render time for a region full of thin prims.

## Evidence

- Query: [Prim.cs](../../Source/DataReader/Entities/Prim.cs). Tests: [MySQL reads](../../Source/UnitTests/Database/DatabaseTests.cs) (plate, pole, wall, a 1 x 1 x 1.01 plank kept; a
  1 m cube, a 0.5 x 1 x 0.3 pebble and a zero-scale prim dropped; empty texture still dropped), [query text](../../Source/UnitTests/Database/PlantRowTests.cs),
  [plant reads](../../Source/UnitTests/Database/PlantReadTests.cs) (non-plants and plants as before).
- Development grid counts as in the table above (`GREATEST(...) > 1` against the three-comparison form, one SQL aggregate per region); before and after renders of Test
  Regions A and B at 512 px, inspected.
- Upstream (read only): Halcyon `Scene.MarkMapTileTainted`.
