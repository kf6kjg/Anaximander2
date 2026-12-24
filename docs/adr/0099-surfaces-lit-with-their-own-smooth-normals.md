# 0099. Surfaces lit with their own smooth normals, alike in 2D and 3D

- Status: Accepted
- Date: 2026-12-24
- Recorded: 2026-12-24
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Geometry/SmoothNormals.cs` (new: the packing, the interpolation, the blend, the carried normal map and the bake's view), `Geometry/ParametricMesher.cs` (`WallNormals`),
  `Geometry/GeometryMesh.cs` (`Shading`), `Geometry/AnimeshPose.cs` (`PlaceNormals`), `Renderers/OBBRenderer/OBBRenderer.Prims.cs` (`ReadNormals`), `OBBRenderer.cs`, `OBBRenderer.Sprites.cs`,
  `Renderers/SurfaceRasterizer.cs` and `SurfaceRasterizer.Ground.cs`, `Environment/LightGrade.cs`, `Tiles3D/Structures/` (`StructureBake`, `StructureLighting`, `StructureMesh`, `ShadowTracer`,
  `GroundPaint`). Tests: `PrimNormalTests`, `SmoothNormalRenderTests`, `StructureTextureTests`, `AnimeshPoseTests`. Seen in 3D and 2D on the showcase grid (Evidence)
- Supersedes: in part, [0063](0063-textured-lit-structures-and-traced-shadows.md): a texel is graded "at its 3D point and face normal", and a PBR texel is seen "straight along its normal"; in part,
  [0034](0034-environment-light-and-haze.md): "Prim fragments use their own triangle's face normal"; in part, [0057](0057-light-live-sprites-for-every-heading.md): the average is over the headings "of
  each face normal"; in part, [0083](0083-pbr-materials.md): "The tangent is flat per triangle" holds for the tangent, but the normal a map tilts is now the smooth one
- Superseded by: None
- Extends: [0026](0026-coarse-prim-meshes-and-depth.md) (a parametric mesh also has smooth normals), [0092](0092-animated-objects-as-a-still-frame.md) (a pose turns normals too),
  [0097](0097-ground-hugging-surfaces-painted-into-the-ground.md) (painted surfaces are lit so)

## Context

A baked structure is not the prims: it is a voxel remesh of them, simplified to within half a voxel. Each texel took its colour from the source surface and its light from the remesh's own face, so a round
tree crown was lit as a faceted stone. The 2D tile and the sprites lit each source triangle with its one flat normal, so a ball of 12 sides showed its sides there too. The viewer lights neither so:
it interpolates the vertex normals of the asset, or those it makes for a prim.

A first version lit the texels of meshes and sculpts with the source's own normal. The owner, 2026-12-23: "keep it, but finish it properly before merge to master". Two flaws were seen in
it, a pale patch on one side of a round crown and dark wedges on top of another; round prims were still faceted; and the 2D tile still differed from the 3D page.

## Decision

**One rule for every picture.** A triangle whose three vertex normals are within 0.5 degrees of its own is flat and is lit as before. Any other is lit, at each fragment or texel, with the normal
interpolated between its vertices, of unit length (`SmoothNormals`). The 2D tile, the live sprites, the ground paint and the 3D bake call the same functions. A vertex without a usable normal makes its
triangle flat. Normals are turned to the region by the inverse transpose of the prim's scale, as in the viewer, so a stretched ball stays smooth.

**Where the normal and the surface disagree.** Leaf cards carry normals bent outward, so a normal can lie far from the surface it lights. Up to 90 degrees from the lit surface's own normal (the triangle
in 2D, the baked face in 3D) it is used as it is; from there to 120 degrees it turns into the surface's own; beyond, the surface's own is used, so nothing is lit from behind.

**Round prims follow the viewer's rule**, established from its source (Firestorm f73fec741f, `llvolume.cpp`: `LLProfile::generate`, `LLPath::generate`, `createVolumeFaces`, `LLVolumeFace::createSide`,
`createCap`). It has no smoothing angle. Each face of a prim is its own grid of vertices, profile by path, and a vertex's normal is the sum of the area vectors of the steps round it in that grid:

- the outside of a circle or half circle is one face, and so is a round hole: smooth all round;
- each side of a square or triangle is a face, and so is each cut; the sides of a square or triangular hole share one face but not their vertices: hard edges between all of them, and at every rim;
- a face is smooth along the path, so a twisted box is smooth along each side and a ring round its path;
- the grid closes on itself along a closed path and round an uncut profile, without a seam;
- where a half circle's end stays in one place along the path (a ball's poles) the normal is the axis; caps are flat;
- taper, shear, twist and skew are in the vertices before the normals are made, and the prim's scale is applied after.

Two by-products of the viewer's arithmetic are not followed. It counts one corner of each step more than the others, which leans the normals of a cylinder by up to 5 degrees to one side; and closing an uncut
profile also smooths one corner of a square hole. `MeshVertex.Normal` of a prim stays its triangle's: planar texture mapping reads it, and the classic picture must not move. The normals for light are
beside it (`GeometryMesh.Shading`) and are never stored.

**Posed meshes** ([0092](0092-animated-objects-as-a-still-frame.md)) are lit with their normals turned by the cofactors of the vertex's blended matrix, so a joint or a bind shape that stretches the skin leaves
them square to it. It costs a few multiplications a vertex.

**The two flaws, and what caused them.**

- *The pale patch.* The bake sees a PBR texel head-on ([0083](0083-pbr-materials.md)), and "head-on" was taken along the normal it is lit with. The one leaf card whose normal points at the sun was then seen
  from the sun's own direction, where the glint is whole. A texel is now seen along its baked face, as a flat one always was, but never more than 45 degrees from the normal it is lit with
  (`SmoothNormals.ViewOf`): along a face at a right angle to that normal the leaf had the grey sheen of a surface seen edge-on. Up to 45 degrees a dielectric reflects as it does head-on.
- *The dark wedges.* A third of a crown's texels meet no source along their normal and take the colour of the nearest kept sample; they had no normal and were lit as facets among smooth neighbours, black where
  the facet turned from the sun. A sample now keeps its source's normal, in 16 bits (within a degree) that the record had free, so it is no larger.

**Normal maps.** A map's normal is found on the flat triangle and carried to the lit normal by the shortest turn between the two, in 2D and 3D alike.

**Shadows are where they were.** In 3D the rays still start off the baked face; whether a surface gets direct light at all is asked of the normal it is lit with. In 2D the height field is unchanged.

**Sprites.** The yaw average turns the smooth normal through the headings, so a sprite's light still does not depend on its heading. A sprite's vertices are stretched to its picture before they are drawn, and the
flat normals were taken from the stretched ones, which laid every slope nearly flat; normals, and the frames of normal maps, now come from the linkset's own metres.

**Painted ground** ([0097](0097-ground-hugging-surfaces-painted-into-the-ground.md)) goes through the 2D tile's fragments and is lit with the same normals, in the ground's shadows as before.

**Without environments** nothing is lit and no normal is read: the classic picture is the same bytes.

**Versions.** `StructureBake.LightingVersion` 3: every region's structures and drape are baked again once, and parents follow from their children. `BakeVersion`, `GeometryVersion` and the published
formats stay. The processed store keeps its versions: mesh and sculpt records already hold the asset's normals, and a parametric prim is not stored. The 2D tile has no cache of its own: it is drawn at every start and
update. Sprites are made anew by each process.

## Consequences

Crowns, columns, balls and rounded roofs read as the viewer draws them, and the tile and the 3D page seen straight down agree on them.

What it does not do:

- **Outlines.** The baked surface keeps its shape: a crown's silhouette still has corners.
- **Self-shadow edges.** Shadows are traced through the voxels of the remesh, texel by texel and hard-edged. A facet that turns from the sun under a leaf that faces it can lie in the crown's own shadow, so a lit
  crown still has dark spots with the facets' shape.
- **Flat faces** are lit with the baked face's normal, which leans a degree or two from the roof's: a slope can differ from the tile by some 7 of 255.
- **A bake sees a surface head-on, the tile from above.** For a glossy slope the two reflections differ, as before (0083).
- Linden plants keep their own light ([0039](0039-linden-plants-as-top-down-templates.md), [0082](0082-linden-plants-lit-by-per-instance-light-grids.md)). Planar texture mapping of a round prim still uses flat normals, where
  the viewer uses the smooth ones.
- Two regions that share an object light it alike at their edge but for a point or two of 255; where a hard edge of the object crosses the seam each region's bake rounds it for itself, and there they can differ more.

Not taken: a smoothing angle over the remesh's own faces (it would round what is square and knows nothing of the asset); normals or a normal map in the published tiles (the owner's rule: shading goes into
the pictures); storing the prims' smooth normals in `MeshVertex.Normal` (it would move planar textures).

## Evidence

- [PrimNormalTests](../../Source/UnitTests/Geometry/PrimNormalTests.cs): cylinder, box, prism, ball, ring, holes, cuts, cone, shear, twist, and every combination of profile, path, hole and
  change for unit length and side; the packing; the carried map. [AnimeshPoseTests](../../Source/UnitTests/Geometry/AnimeshPoseTests.cs): posed normals are square to the posed triangles, mirrored and inverted too.
- [SmoothNormalRenderTests](../../Source/UnitTests/Rendering/SmoothNormalRenderTests.cs): seen straight down, tile and bake differ by at most 2 of 255 on a ball, 1 on a column and 1 on a round mesh (7 on a flat sloping
  roof); the classic picture is the same bytes with and without normals; a guard for each of the two flaws; the seam of two regions; sprites for every heading.
- [StructureTextureTests](../../Source/UnitTests/Rendering/StructureTextureTests.cs): a round mesh is lit as its curve, and a flat one is baked to the same bytes as without normals.
- Goldens re-recorded after comparing the pictures: `PbrRenderTests`' five day pictures and two night pictures, where the balls are round instead of faceted and nothing else changed; the two pinned reuse keys, for
  `LightingVersion` 3. No golden of the classic picture changed.
- Showcase grid, 2026-12-24, before and after from the same rows, 0.25 m cells, on a machine shared with other work (medians of two or three pairs run back to back, processor time). The 2D tile at 1024 pixels:
  a prim-heavy region 29.3 to 29.8 s (+2 %), two mesh-heavy ones 11.4 to 11.8 s and 10.6 to 10.8 s (+3 and +2 %). The 3D bake shows no difference beyond the spread between runs (182 and 172 s in one region, 129 and 128 s in another). Structure files grow, since a smooth gradient packs worse than flat facets: 0.1 to 1.5 % in
  a city, a palace and a cathedral, 4 to 5 % in two parks, 15 % in a region of balloons and clouds.
- Looked at side by side: two parks, a city street and its towers, a night palace, a region of balloons, clouds and balls, a cathedral, three regions straight down beside their 2D tiles, and a bridge with round arches across the
  edge of two regions, where no seam shows. Crowns, balloons and clouds are round, and no building looked worse. A crown in low sun keeps dark patches where it shades itself.
