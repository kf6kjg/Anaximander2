# 0081. PCode 111 (NewTree) is not drawn

- Status: Accepted
- Date: 2026-12-18
- Recorded: 2026-12-18
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the geometry query no longer selects PCode 111 (`Source/DataReader/Entities/Prim.cs`, `AND ps.PCode <> 111`),
  `Prim.IsTree` and `Prim.IsPlant` no longer include it and `Prim.IsNeverDrawn` names it; the shared prim loop (`OBBRenderer.ForEachRegionPrimAsync`),
  the structure bake's inputs (`StructureBake.Inputs`) and the sprite path skip such a row if one arrives some other way. Tests:
  `Source/UnitTests/Plants/NewTreeTests.cs` (a 111 row leaves the 2D tile byte-identical, lit and classic; it has no plant instance, casts nothing and
  is in no reuse key; a region whose plant rows held one gets a new key), `PlantRowTests` and `PlantReadTests` (the query and the row; the latter
  against Docker MySQL). Verified on fixtures; not rendered on the development grid
- Supersedes: in part, [0039](0039-linden-plants-as-top-down-templates.md): PCode 111 as a tree (its Context's "the geometry query drops PCodes
  255 (Tree), 111 (NewTree) and 95" as the plants to draw, and Integration's `PCode IN (255,111,95)`); everything else in it stands. In part,
  [0080](0080-linden-plants-as-instanced-species-models.md): "Linden plants (PCode 255, 111, 95)" now means 255 and 95
- Superseded by: None

## Context

ADR 0039 selected PCodes 255 (Tree), 111 (NewTree) and 95 (Grass) and drew 111 as a tree of its species. The owner checked the viewers' own source
(2026-12-18): in both secondlife/viewer and FirestormViewer/phoenix-firestorm, `indra/newview/llviewerobject.cpp`, `LLViewerObject::createObject`
creates an `LLVOGrass` for `LL_PCODE_LEGACY_GRASS` and an `LLVOTree` for `LL_PCODE_LEGACY_TREE`, but under `case LL_PCODE_TREE_NEW:` the `LLVOTree`
line is commented out and the result is `NULL`. In `indra/llmath/llvolume.h`, `LL_PCODE_LEGACY` is 15, `LL_PCODE_LEGACY_GRASS` is `0x50 | 15` = 95,
`LL_PCODE_TREE_NEW` is `0x60 | 15` = 111 and `LL_PCODE_LEGACY_TREE` is `0xF0 | 15` = 255. A viewer therefore makes no object for a 111 row: it
draws nothing and casts nothing.

## Decision

Owner, 2026-12-18: Anaximander draws only the plant types the viewers draw. PCode 95 and 255 stay; PCode 111 is not drawn, in 2D or 3D.

- **Dropped, not demoted.** A 111 row is not treated as an ordinary prim (it would fall through to the prim path when textured and over 1 m): the
  geometry query does not select it at all (`AND ps.PCode IS NOT NULL AND ps.PCode <> 111`, whatever its scale and texture entry), matching the viewer,
  which creates no object. It casts no shadow, lights nothing, is in no plant set and no reuse key.
- **Narrowest durable point.** The query is the only source of region rows. A row from elsewhere (a test, a live snapshot) is skipped by the one
  prim loop every 2D and 3D pass shares, by the structure bake's inputs, and refused by the sprite path as a plant row is.
- The light query is unchanged (it reads PCode 9 only).

## Consequences

- 2D tiles change only where a 111 row was drawn: those trees disappear. A region with no 111 row draws the same bytes (every region's 2D tile is
  drawn again at each render; there is no 2D reuse key).
- 3D: a region whose rows held a 111 tree gets a new reuse key (its plant rows, which the key lists, lose the row; a region of only 111 trees falls
  back to the plant-free key and has no plant content), so it is baked again, and its parents are recomposed. Regions without a 111 row keep their
  keys (ADR 0082's own plant changes aside).
- Test fixtures that used 111 as a tree now use 255 (the plant grove: every third tree; it drew the same pixels, so the pinned 2D hashes stand).

## Evidence

- Viewer source as cited above (secondlife/viewer and FirestormViewer/phoenix-firestorm, `indra/newview/llviewerobject.cpp`,
  `LLViewerObject::createObject`; `indra/llmath/llvolume.h`), read by the owner 2026-12-18.
- Tests: [NewTreeTests](../../Source/UnitTests/Plants/NewTreeTests.cs), [PlantRowTests](../../Source/UnitTests/Database/PlantRowTests.cs),
  [PlantReadTests](../../Source/UnitTests/Database/PlantReadTests.cs).
