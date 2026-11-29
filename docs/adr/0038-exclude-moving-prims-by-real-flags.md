# 0038. Exclude prims that move on their own by their real flags

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Correction
- Implementation: Brief 04 follow-up; `Prim.MovingPrimFlags`, the geometry and light queries in `Source/DataReader/Entities/Prim.cs`; container-free build and the Docker MySQL read tests; not compared with a live region database
- Supersedes: None; corrects the flag rule stated in [0034](0034-environment-light-and-haze.md) ("unchanged ... not examined here") and in the persisted terrain and prims section of the database compatibility guide. The rule dates from the 2017 bulk prim read
- Superseded by: None

## Context

The geometry query has excluded prims by `ObjectFlags & (0x40000 | 0x20000) = 0` since the bulk prim read (`c124cbf`, 2017-01-01; the same text,
`0 | 0x40000 | 0x20000`, was in the inline query before it). Those are bits 18 and 17: `ObjectGroupOwned` and `ObjectTransfer`
(`object_flags.h`), per-viewer permission flags that Halcyon's `PermissionsModule` clears from the base flags and recomputes for each client, and
so are very likely never persisted.

The author's own design note for the notification rules (`56b5b20`, `9e4a506`) records the intended mask as
`PrimFlags.Physics | PrimFlags.Temporary | PrimFlags.TemporaryOnRez`, and Halcyon's `Scene.MarkMapTileTainted` uses exactly that mask, next to the same
scale, vegetation and altitude conditions the query applies, to decide whether a change may invalidate a map tile. `Temporary` is 1 << 30
(`0x40000000`) and `TemporaryOnRez` 1 << 29 (`0x20000000`): the query's two constants are those values with three zeros dropped.

## Decision

Owner confirmation, 2026-11-29: the flags were meant to be physical and temporary, things that move on their own and must neither be rendered nor
invalidate a tile. Both prim queries now exclude a prim when `ObjectFlags & 0x60000001` (Physics, TemporaryOnRez, Temporary) is non-zero on the
prim **or on its root**, since Halcyon sets these on the root part only and a physical linkset moves as a whole. `ObjectGroupOwned` and
`ObjectTransfer` no longer exclude anything. The light query, which ignores scale, texture and phantom, now also ignores moving prims: a lamp
that is carried away would paint a fixed glow where nothing stays. The mask is the single constant `Prim.MovingPrimFlags`; a test keeps the SQL
literal in step with it.

## Consequences

Physical prims and linksets, and temporary objects, disappear from maps and from night lighting. Stored flags are unlikely to have carried the old
bits, so the old rule probably excluded nothing; whether any real database does is unverified. Nothing is published to simulators: the rules'
flag mask is still unhooked (`BuildMapRules`), and Halcyon already ignores these flags when deciding to notify. Default renders of a region
with physical prims change once, on the next full render.

## Evidence

`git show c124cbf`, `56b5b20`, `9e4a506`; Firestorm `indra/llprimitive/object_flags.h` (e5a7184a); Halcyon `Scene.cs` `MarkMapTileTainted`,
`SceneGraph.cs`/`Scene.cs` `AddFlag(PrimFlags.TemporaryOnRez)` on the root part, `PermissionsModule.cs` base-flag handling (d881bc44).
