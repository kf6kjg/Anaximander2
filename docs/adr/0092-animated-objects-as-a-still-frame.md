# 0092. Animated objects as a still frame: rigged meshes drawn, and posed from one frame of their animation

- Status: Accepted
- Date: 2026-12-22
- Recorded: 2026-12-22
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `Geometry/RiggedMesh.cs`, `AvatarSkeleton.cs`, `KeyframeAnimation.cs` and `AnimeshPose.cs`, `Texture/TextureCache.Rig.cs` and
  `Renderers/OBBRenderer/OBBRenderer.Animesh.cs` (new); `MeshAssetParser` and `MeshLimits`; the per-prim path (`OBBRenderer.Prims.cs`), `StructureBake.Inputs`,
  `StructureInputKey` and `RegionStructureBaker`; the sprite path; in `DataReader` `LinksetAnimation` (new), the geometry query and `Region.GetPrimsAsync`; a check in
  `eng/release.py`. Both queries have run against MySQL in the container suite. Synthetic rigs and animations only: not run on a grid. A review's fixes of 2026-12-22 bounded the
  cost of posing and corrected the viewer's box (Review)
- Extends: [0060](0060-structure-mesh-in-3d-tiles.md) and [0063](0063-textured-lit-structures-and-traced-shadows.md) (a posed prim's inputs and key),
  [0044](0044-keep-prims-with-any-large-axis.md) (the size rule, on what a skeleton draws), [0056](0056-anax-rendered-live-demo-sprites.md) (a sprite's rest pose),
  [0091](0091-unlimited-detail.md) (the output budget of a posed mesh is the same in both modes; the share of posed vertices is lifted without detail limits)
- Supersedes: [0030](0030-meshes-materials-and-processed-geometry.md) in part: the omission of rigged and skinned meshes, and for the meshes of an animated object the
  output cap of 8,192 triangles and 16,384 vertices and the simplification
- Superseded by: None
- Extended by: [0099](0099-surfaces-lit-with-their-own-smooth-normals.md): the pose turns the mesh's normals too, for its light

## Context

A mesh with a skin or weights was left out of the map, in 2D and 3D, because a stored prim does not say how its skeleton is posed. The viewer draws such meshes, so the
map had holes: 25 rejections in the showcase's render of 2026-12-21, among them a 30 m creature and a giant dancer.

The owner's direction (2026-12-21) is a **static frame**: one animation in the object is used, several mean the rest pose, and the frame is always the start of the loop, so
the same grid gives the same map. Scripts are not read and Halcyon is not asked to store what runs. The inputs are in the mesh asset (joints, weights, bind matrices, joint
positions), the root prim's extra parameters (the animated mark, kind `0x70`), the prims' inventories (`primitems`) and the viewers' standard skeleton.

## Decision

### What is drawn

| Object | Drawn as |
| --- | --- |
| Rigged mesh, root not marked animated | An ordinary mesh in its prim's place and box, under ADR 0030's rules; skin and weights are not read |
| Marked, one distinct animation asset in the linkset's inventories | Posed at the loop-in time |
| The one animation does not loop | Posed at time 0 |
| Marked, several distinct animations, or none | The rest pose, no warning |
| The animation is missing, damaged, over a limit or has no usable id, or the inventories cannot be read | The rest pose, one warning |
| A skin block that cannot be fetched, inflated or read | An ordinary mesh, as the viewer draws it, one warning |
| A joint the skeleton does not have | The pelvis takes its place, as in the viewer |
| A skin that reads but cannot pose the mesh (names and matrices that differ in number, a missing or malformed matrix, weights that end early, over a limit) | Omitted, one warning |
| Unrigged prims of a marked linkset | Where they are stored |
| Physical or temporary objects | Left out, as before |

"Rest pose" is the standard skeleton with the linkset's own joint positions and no animation. A warning is given once a cause for the life of the renderer.

### What the viewer does

Read in the pinned viewer (Evidence); the questions left open are the first five.

- **Prim scale does not touch a rigged mesh of an animated object.** Its vertices go through the bind shape, inverse bind and joint matrices; the bind shape takes the place
  of the prim's transform (`llface.cpp` `LLFace::getGeometryVolume`, `llskinningutil.cpp` `initSkinningMatrixPalette`, `llvovolume.cpp` `LLRiggedVolume::update`). Nor does a
  child prim's own place or turn: the skeleton stands at the root prim (`llcontrolavatar.cpp` `matchVolumeTransform`). Texture coordinates stay those of the stored mesh.
- **A rigged mesh in the world without the mark is an ordinary mesh**: a face is rigged only for an attachment or an animated object (`llvovolume.cpp`,
  `LLVolumeGeometryManager::rebuildGeom`).
- **Joint positions of several meshes combine joint by joint**: of the meshes that move a joint, the one with the greatest asset id wins
  (`lljoint.cpp` `LLVector3OverrideMap::findActiveOverride`), every prim of the linkset counting (`llvoavatar.cpp` `addAttachmentOverridesForObject`), and only positions
  more than 0.1 mm from the skeleton's own (`LLJoint::aboveJointPosThreshold`). An animation's position keys win over them (`llpose.cpp` `blendJointStates` sets the position
  without asking for the overrides).
- **An animated object with nothing running stands in the rest pose**: it gets its skeleton as soon as a mesh of it is rigged and counts as playing from then on
  (`llviewerobject.cpp` `updateControlAvatar`, `linkControlAvatar`). No body shape is applied to it (`llvoavatar.cpp` `setOverallAppearanceNormal` returns early).
- **An unknown joint** becomes joint 0, the pelvis (`llskinningutil.cpp` `initJointNums`).
- **The pelvis of the rest pose is at the root prim, not 1.067 m above it.** The skeleton file puts it there, but the viewer moves it to the root once the skeleton is built
  (`llavatarappearance.cpp` `buildCharacter`), and a mesh that gives the pelvis the file's own height moves nothing, by the 0.1 mm rule. A mesh modelled on the skeleton
  file's heights is therefore drawn 1.067 m lower than modelled, unless its animation moves the pelvis.
- The root turns by the inverse of the root mesh's bind shape rotation and then by the prim's. The object's box is brought within 3 m of the root prim and shrunk to 64 m on its
  longest side; both limits are applied to the viewer's own box (the pelvis with 0.25 m of padding, and a box for each joint that mainly moves a vertex;
  `llvoavatar.cpp` `calculateSpatialExtents`, `llcontrolavatar.cpp` `getNewConstraintFixups`).
- **A joint's box holds the joint's own place besides its vertices.** It begins as the point at the joint's origin, not empty (`llrigginginfo.cpp`, `LLJointRiggingInfo`'s constructor),
  and `merge` keeps that point. A vertex counts for it when its **stored** weight, clamped to 0.001 to 0.999 and not divided by the vertex's sum, is over 0.2
  (`llskinningutil.cpp` `updateRiggingInfo`; the division is only in `getPerVertexSkinMatrix`, which draws), and for the joint the asset names, not the last of 110; a joint past
  the skin's list counts for none.
- **A vertex that no triangle names is nothing**: the viewer rebuilds a face's vertices from its triangles (`llvolume.cpp` `cacheOptimize`, `MikktData`).

### How

- **One skeleton a linkset, worked out once a read**, before anything asks where a prim is. The pose stays with the prim (`Prim.Pose`): for each joint of its mesh one 4 x 3
  matrix from the asset's box to metres from the root, and the extents of the drawn vertices. The posed triangles enter the existing per-prim path, so shadows, light, water,
  textures and the 3D bake take them like any other.
- **Bounds first, vertices last.** Parsing a rigged mesh also makes its *rig*: the skin, the viewer's box of each joint, and for each joint the box of the stored positions that follow
  it at all. The skeleton, the viewer's limits and the matrices need the rig alone. Each joint's second box, carried by the joint's matrix, bounds what it moves, and a blended
  vertex lies among the places its joints carry it to, so together they hold the posed mesh, loosely where joints blend or turn. What these bounds place outside the region and its
  8 m margin is left there without a vertex being touched. The rest have their vertices placed once for exact extents, and only exact extents decide anything else, so tiles, inputs
  and keys are those of posing everything. A region's own prims over a void edge are always worked out.
- **A share of posed vertices.** One read places at most 33,554,432 (2^25) vertices for extents, 256 of the largest meshes. A linkset that does not fit is left out whole; the
  region's own come first (by their roots' places), then the order is that of the linkset ids; one warning names the count and the first. The number: placing them takes about a second,
  and a tile of 256 of the largest meshes, 200 of them distinct, about 10 s (Evidence) of the 120 s it has; any single linkset fits (255 prims of 131,072); and so do Halcyon's 100 running objects
  a region at the 300,000 vertices past which it refuses the mark, where 50 dancers have half a million. Without detail limits there is no share.
- **A mesh at a time.** Posing holds rigs, never a linkset's meshes: these come through the cache one by one. The cache remembers 2,097,152 triangles of rigged meshes (sixteen of the
  largest, some 150 MB, up from eight) and, apart from them, the rigs of 65,536 joints (some 25 MB at most), so what lies far off is posed without its mesh. A read of a region's prims reads each
  mesh at most twice for posing, once for the rig and once for the vertices, however many linksets share it; only when a region has more than the cache holds does the second happen.
- **The render deadline before a 3D bake covers the asset reads together and not the work between them**, in both modes (ADR 0091). Cancellation is seen in both.
- **Extents** come from the pose wherever the prim's box was used: the 2D cull, the 3D inputs and their 8 m neighbour margin, and the altitude rule and ownership by the root's
  place. Shadows, footprints and tile bounds follow the triangles. The size rule (largest side over 1 m) holds for what is drawn. As a creature can be rigged to a prim smaller
  than that, the geometry query also returns the small mesh prims of a marked linkset, which are dropped again unless they are posed. A pose that reaches more than 256 m from its
  root is not drawn (only a hostile skin gets past the viewer's limits, and a region reads no farther than its eight neighbours).
- **The skeleton** is `linden/character/avatar_skeleton.xml`, a content file of the LibreMetaverse package this application references, so it is in every build, publish,
  archive and container; it equals the pinned viewer's joint for joint. The release script fails without it. An installation that lost it omits rigged meshes of animated objects
  with one warning.
- **Two bounded readers.** The skin and weights are read by the mesh parser with its LLSD scanner, inflater, checked counts and cancellation, and limits of their own (1 MiB, 255
  joints). The animation reader accepts what the viewer accepts (versions 1.0 and 0.1, 60 s, 216 joints, up to 4 MiB), compares every count with the bytes left, and keeps no keys: it
  finds the pose while it reads. Neither has an unlimited mode.
- **Memory of assets.** A rigged mesh (up to 2,097,152 triangles in all), its rig and an animation's frame are remembered by asset id; a pose, which also depends on the linkset, never is, and
  nothing of either goes to the processed store.
- **The reuse key** gains the pose's matrices for a posed prim and nothing for any other. So whatever changes the picture changes the key: another animation, another mesh's joint
  positions, an asset that was missing.

### The triangle limit

A mesh of an animated object is drawn at full detail, up to the parser's 131,072 triangles and vertices, in both detail modes. It is not simplified: a flat patch that may lose its
inner vertices at rest bends once it is posed.

ADR 0030's cap of 8,192 keeps one mesh from taking too much of a tile's share and bounds the stored payload. Posed meshes are not stored, and the share still applies. The
showcase's dancer has 11,728 triangles. Only those that face up and cover a pixel centre count, about half of a closed body's at most, so it takes some 4.5 percent of the
131,072 share, and the largest object Halcyon allows by default (100,000 triangles) some 38 percent. In memory a rigged mesh is 52 bytes a vertex and 16 a triangle: under 1 MB for the dancer, 9 MB
at the bound. A creature that finds the share spent is left out with the existing warning. An unmarked rigged mesh keeps ADR 0030's cap.

Not taken: a lower level of detail or an approximate simplification (a visible loss, a second exception to ADR 0030, and no budget that needs it).

### The inventory read

One statement a region database that holds a marked linkset, on a connection of its own after the prims are read, in no transaction. It asks for animation items (asset type 20)
of the marked linksets' prims only, and returns one row a linkset: the least and greatest asset id, equal when there is one distinct animation. A missing table, a refused grant,
any other error and its deadline are an answer, not a failure: rest poses and one warning, and no loss of cleanup authority. See
[database compatibility](../database-compatibility.md).

### Live sprites

A sprite of an animated object shows its **rest pose**, by the same path: the snapshot carries the mark and the mesh ids but nothing about animations, and the protocol is
unchanged. The size rule does not apply to sprites; their budgets (8,192 triangles, eight asset reads) do.

## Consequences

- **What is baked again:** each region with a rigged mesh, once. An unmarked one is found because the old reuse record lists the mesh among the reads that gave nothing, and it now
  gives a mesh; a marked one because its pose is in the key, also in a neighbour the creature reaches into. All other regions keep their keys, files and bytes. 2D tiles are drawn at
  every start anyway.
- A region with a marked linkset reads its rigged meshes before its key is known, so a start that reuses the region reads and parses them too. Its neighbours do as well.
- The geometry query joins one more row a prim. It returns the same rows for a region without a marked linkset, and one more column, NULL for every prim of an unmarked one.
- The pose differs from a viewer's, where the animation runs, or several do, or a script moves the root.
- Differences from the viewer: an animation's constraints (`llkeyframemotion.cpp` `applyConstraints`, which hold a foot or a hand to a point or the ground) are read past and not
  applied; a joint named after an attachment point is taken for an unknown one; a face without weights is left out; an emote's effect on an animated object is
  not modelled; duplicate keys in a skin make it unreadable, where the viewer takes the last.
- Still unbounded: the rigs of distinct meshes. A region whose neighbours hold thousands of different large rigged meshes reads and parses each once before it can tell that they are
  far away, some 20 ms each beside the transfer.
- No rig, joint, weight, animation or id reaches an output, and nothing in a tile marks an animated object: it is baked geometry like the rest.

## Evidence

- Viewer: phoenix-firestorm `f73fec741ffc02c89923ce05e0e0568bc37ad3e3` (26.5.0), `indra/`, the files and functions named above, and `llkeyframemotion.cpp` `deserialize` and
  `getValue`, `llmodel.cpp` `LLMeshSkinInfo::fromLLSD`, `llvolume.cpp` `unpackVolumeFacesInternal`. Halcyon `289bd660fc577a89f0301afbd55bc3962d5a6a01`: `docs/animated-mesh.md`,
  `database/halcyon-rdb-base.sql`.
- Against `be40f2cb`, one probe built on both and run in Release: 90 prims a region (boxes, sculpts, meshes, mirrored, translucent, textured, some of the neighbour's, some in marked
  linksets without a rig), eight 2D tiles (256 and 1024 px, plain and lit, both detail modes) and two regions with their zoom 2 and 3 parents in both modes: pixel hashes, reuse keys,
  file names, sizes and hashes are identical, 30 lines of 30, and the new build reuses all four of the old build's bakes.
- The same probe with a rigged mesh: baked by `be40f2cb` (one missed read each, 12 triangles, a hole), the new build bakes the unmarked and the marked region again once and reuses them
  after; the region without one is reused at once.
- Skinning by hand-worked numbers with and without joint positions, blended weights, turned bind shapes, the viewer's limits:
  [AnimeshPoseTests](../../Source/UnitTests/Geometry/AnimeshPoseTests.cs). Truncated, corrupted and hostile skins and animations: [RigParserTests](../../Source/UnitTests/Geometry/RigParserTests.cs).
  The rules table, region edges, reuse and leaks: [AnimeshRenderTests](../../Source/UnitTests/Rendering/AnimeshRenderTests.cs). The mark, the rows and refusals, against a stand-in
  server: [AnimeshRowTests](../../Source/UnitTests/Database/AnimeshRowTests.cs).
- Both queries against MySQL: `mise run test:integration` passed, 62 tests, on 2026-12-22, with [AnimeshReadTests](../../Source/UnitTests/Database/AnimeshReadTests.cs) among them.
- The pelvis: two independent readings of the viewer's source agree that it stands at the root prim unless the animation has position keys for `mPelvis`.
- Pending: a real grid, and the owner's comparison beside the viewer, above all the pelvis's height.

## Review

An independent review of the first implementation, 2026-12-22, and what became of its findings. Each fix in the code has a guard test that fails on it.

| Finding | Disposition |
| --- | --- |
| Posing is unbudgeted and precedes every cull, so a neighbour's region can use up a tile's deadline | Fixed: bounds from the rigs, then the share of posed vertices (How) |
| A linkset holds all its meshes at once; more than eight large meshes make the cache read one for every linkset | Fixed: rigs while posing, a mesh at a time, a cache of sixteen |
| Without detail limits a 3D bake still times out while posing | Fixed: the deadline counts reads only |
| A vertex in no triangle wrecks a sprite's ground shadow | Fixed for every use: such vertices are dropped when the asset is parsed |
| The viewer's joint box holds the joint's own place | Fixed |
| The viewer compares the stored weight, not the normalised one, with 0.2 | Confirmed in the source and fixed |
| The documents say the queries have not run | Corrected |
| The pelvis's height | No change: the review confirms the rule |

Measured before and after, one probe on both builds in Release on a busy machine, assets from memory, meshes of 131,040 triangles and 87,360 vertices; "tile" is a 256 px tile with
its own posing:

| | Before | After |
| --- | --- | --- |
| 200 marked prims far outside: posing, tile | 850 to 1,200 ms, 850 to 920 ms | 7 to 50 ms, 10 to 90 ms |
| 100 inside: posing, tile | 410 to 450 ms, 1.2 to 1.8 s | 190 to 200 ms, 1.1 to 1.8 s |
| 64 distinct in one linkset: live memory at the peak of posing | 399 MiB | 97 to 104 MiB |
| The same: posing | 1.2 to 1.4 s, 64 reads | 2.4 to 2.9 s, 111 reads |
| The same: tile after it | 2.3 to 2.4 s, 128 reads | 2.7 to 2.8 s, 112 reads |
| 48 linksets over 12 meshes: posing, then a tile | 48 reads, 96 reads | 11 reads, none |
| 256 inside, 200 distinct: posing, tile | 4.5 to 4.9 s, 7.2 to 7.7 s | 8.7 to 8.8 s, 9.7 to 10.3 s |

So a read with more large distinct meshes than the cache holds takes longer than before; that is the price of not holding them.

What changed in the output: a creature at the viewer's 3 m or 64 m limit whose joint lies outside its vertices' box or whose weights share a vertex among several joints near the
fifth, and a mesh with vertices in no triangle, which no longer count for its limits, extents or shadow. Their matrices, and so their regions' keys, change with them. Everything else is
identical: the same probe on both builds, with 12 random rigs of blended, turned and mirrored parts under 6 random animations, and with none marked, in both detail modes, gives in each of the four
cases the same four 2D tiles, 3,000 keys of single prims round both edges, two bakes (with and without a void edge) with their keys and files, and 12 sprites: 76 lines of 76. The count in the
warning about a tile's share of asset triangles no longer takes in marked prims that lie outside the region.
