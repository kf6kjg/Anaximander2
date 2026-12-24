# 0026. Render coarse parametric surfaces with per-pixel height

- Status: Accepted
- Date: 2026-11-17
- Recorded: 2026-11-17
- Kind: Change
- Implementation: coarse prim meshes and depth
- Supersedes: [0003](0003-render-terrain-and-oriented-prim-bounds.md), its oriented-bounds prim geometry and renderer selection
- Superseded by: [0029](0029-viewer-faithful-sculpt-geometry.md), only the omission of sculpt types 1-4; and [0030](0030-meshes-materials-and-processed-geometry.md), only the omission of mesh references (type 5)
- Extended by: [0091](0091-unlimited-detail.md): with a size in `[MapTileInfo] DetailCellSize` ([0093](0093-a-cell-size-instead-of-unlimited-detail.md)), the rasterizer's triangle and pixel-test budgets do not apply. The default is this record as written; [0093](0093-a-cell-size-instead-of-unlimited-detail.md): with a size, a round prim whose 12 sides lie more than half a cell from its curve is drawn with the viewer's finest 24, and one prim may have 24,576 triangles; [0099](0099-surfaces-lit-with-their-own-smooth-normals.md): a round prim also carries smooth normals, by the viewer's rule, for its light; its shape, faces and texture coordinates are unchanged

## Context

The author described oriented bounds as a better-than-nothing placeholder. The
owner now selects one renderer that progresses toward coarse triangle geometry
and top-down depth compositing, rather than retaining selectable historical
renderers. Cylinders, hollow and cut profiles and circular paths need actual
surfaces, viewer face ordinals and UVs. Unknown geometry must not become a box.
The incomplete realrender experiment at 3597068 did not implement prim meshing.

## Decision

Read protocol-packed path/profile columns and ExtraParams/Materials blobs from
primshapes, without simulator assembly references. Keep terrain doubles,
texture-entry bytes and established UUID/root-child coordinates unchanged.
Missing or out-of-range shape values mark the geometry unusable; database read
failures still abort the tile. Synthetic fixtures explicitly select a shape.

Vendor the required managed BSD-3-Clause profile/path primitives from
LibreMetaverse.PrimMesher 3.3.0 source revision
`7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91` into a private application namespace,
with an application-owned checked stitching adapter.
Inspection and fixtures found defects in the package's higher-level faceted
wrapper (omitted first cap, hollow/cut flags, twist units and cap numbering).
Remove the dependency's unbounded static angle cache. Normalize generic angle
metadata to fractional turns before cap triangulation and side UV generation,
and retain viewer hole sizing and raw sphere openness. Use explicit radians,
construct both caps, retain holes/cuts, and assign compact viewer TE ordinals. Do not call a wrapper that silently defaults unknown input
to a square or another LOD. The processor accepts only supported, bounded
construction domains and omits unsupported combinations. Retain source copyright/license and exact provenance in the source and
`third-party/PrimMesher/`, copied into published `third-party-notices/PrimMesher/`.
No PrimMesher or MeshFoundry package dependency remains.

The immutable normalized local mesh contains positions, normals, UVs and
triangles with face ordinals. Scale, normalized rotation and translation produce
region-local world coordinates; UVs retain the documented package/image convention
for later texture sampling. Cache complete shape parameter records in a bounded
process LRU. Propagate cancellation around synchronous bounded generation.

Rasterize upward-facing triangles with per-pixel interpolated height, terrain
occlusion, combined alpha and water behavior from [0024](0024-top-down-visibility.md).
Remove the guessed 200 m megaprim filter: legitimate ground-cover surfaces draw.
Keep the documented altitude policy (local prim centers at least 256 m above the
region minimum are omitted). Remove RenderTechnique configuration and fallback
selection; flat ocean/constant tile generation remains a special case. The
historical OBBRenderer type name and ComputeVertices fixture utility do not
provide a second selectable rendering path.

Validate ExtraParams framing before dispatch. Sculpt/mesh references are omitted
until their asset processors are present; malformed or undecodable geometry has
no box fallback. The private processed region store and raw png-v1 zoom namespace
retain their independent ownership and authority contracts.

## Consequences

Silhouettes, holes, face colors and overlap deliberately change. Startup rebuilds
known region/zoom output; offline retained images may temporarily show older
style. Parametric meshes are coarse and support a bounded subset of the viewer
construction domains; uncertain geometry is omitted. The local altitude policy
and terrain-driven visibility remain approximations, not a claim of full viewer
rendering. Existing configs must remove the obsolete RenderTechnique setting.

## Evidence

- [Pinned source investigation](../evidence/upstream-geometry.md).
- [Packed shape contract](../../Source/DataReader/Entities/PrimShape.cs),
  [mesher](../../Source/Anaximander/Geometry/ParametricMesher.cs),
  [rasterizer](../../Source/Anaximander/Renderers/SurfaceRasterizer.cs).
- [Geometry fixtures](../../Source/UnitTests/Geometry/ShapeMeshTests.cs),
  [schema-backed reads](../../Source/UnitTests/Database/ShapeReadTests.cs),
  [native shape renders](../../Source/UnitTests/Rendering/ShapeRenderTests.cs).
