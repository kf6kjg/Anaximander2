# Brief 01 renderer source evidence

Investigation on 2026-11-17 used Anaximander2 starting commit
`eb998b1f78f838f9a890e776cdffdf10d6536787`, Halcyon
`aad4d4b7939b188eb3cadfaaae398aac55bfd6a9` and Phoenix Firestorm
`f0d759899192a4e33269a879aae299b4f1a7c76b`. The Halcyon and viewer
paths below are relative to those revisions. This record describes inspected
source and package contents. The [execution record](brief-01.md) tracks
implementation choices, rendered fixtures and runtime verification.

## Face visibility and water

| Texture UUID | Meaning and source |
| --- | --- |
| `e97cf410-8e61-7005-ec06-629eba4cd1fb` | First legacy invisiprim. Firestorm `indra/newview/llviewertexture.cpp` lines 136–137, 494–500, 1083–1085. |
| `38b86f85-2575-52a9-a531-23108d8da837` | Second legacy invisiprim. Same definitions and predicate. |
| `3a367d1c-bef1-6d43-7595-e88c1e3aadb3` | Viewer `IMG_INVISIBLE` in `indra/llcommon/indra_constants.cpp` line 52. Halcyon `bin/assets/TexturesAssetSet/TexturesAssetSet.xml` lines 480–486 assigns the default alpha-layer texture to `default_clear.jp2`. |
| `8dcd4a48-2d37-4909-9f78-f7a9eb4ef903` | Halcyon `TEXTURE_TRANSPARENT` in `InWorldz/InWorldz.Phlox.Engine/ScriptEngine/Shared/Api/Runtime/LSL_Constants.cs` line 699. The same asset-set XML lines 473–478 points at `default_clear.jp2`. |

Firestorm's invisible pass has depth-only effects on later viewer draws
(`indra/newview/lldrawpool.h` lines 66–72). A cartographic face bearing one
of these known invisible IDs can be discarded before reading an asset. The
opaque white blank UUID is `5748decc-f629-461c-9a36-a35a221fe21f` in
Halcyon's `OpenSim/Framework/Util.cs` line 153. It permits a verified solid
tint when no texture fetch is available.

Firestorm `indra/newview/pipeline.cpp` lines 10164–10214 renders the scene
on the opposite side of the water plane for refraction. In
`indra/newview/app_settings/shaders/class1/environment/waterFogF.glsl`
lines 36–72 the submerged fragment's RGB contribution is multiplied by
`pow(0.98, max(thickness, 0.1) * waterFogDensity)` and a water-color
contribution is added. `waterF.glsl` lines 126–138 combines that scene with
reflection and specular light. The WindLight default at
`indra/newview/app_settings/windlight/water/Default.xml` lines 23–31 uses
density 16. `indra/newview/llwaterparammanager.cpp` lines 416–431 applies
the underwater-camera exponent only when the camera is at or below the
surface. For a map looking straight down, thickness is surface height minus
fragment height. Using the default density and existing water color is a
deterministic approximation. Viewer-specific environmental settings, waves,
refraction, and lighting determine the exact final color in-world.

## Parametric shape inputs and face numbering

Halcyon `database/halcyon-rdb-base.sql` lines 228–264 gives the SQL shape
fields, including signed nullable SQL integers and longblob texture,
extra-parameter and material data. `OpenSim/Region/Data/MySQL/MySQLRegionData.cs`
lines 2277–2323 identifies each field's application type.
`OpenSim/Framework/PrimitiveBaseShape.cs` lines 152–193 and 1214–1240
establish these conversions to LibreMetaverse construction data.

| Fields | Conversion |
| --- | --- |
| ProfileCurve | Low nibble profile, high nibble hollow shape. |
| PathBegin, ProfileBegin, ProfileHollow | Unsigned 16-bit value × 0.00002. |
| PathEnd, ProfileEnd | 1 minus unsigned 16-bit value × 0.00002. |
| PathScaleX/Y | (200 minus unsigned byte) × 0.01. |
| PathShearX/Y | Byte storage carrying signed two's-complement hundredths. |
| PathTaperX/Y, PathTwist, PathTwistBegin, PathSkew, PathRadiusOffset | Signed byte × 0.01. |
| PathRevolutions | 1 + unsigned byte × 0.015. |

LibreMetaverse 3.3.0 was built from
`7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91`. The existing Assets package
defines `IRendering`. The separate MeshFoundry 3.3.0 NuGet provides
`LibreMetaverse.Rendering.MeshFoundry` and pulls in PrimMesher 3.3.0.
Their archives contain managed net10.0 DLLs and BSD-3-Clause license texts.
The remaining net10.0 dependencies are LibreMetaverse Assets, Types,
StructuredData and Imaging.Abstractions, already in the package graph.
Binary distribution requires reproducing the notices, terms and disclaimers.
The existing release collector in `eng/release.py` gathers package licenses
from the resolved publish closure. [MeshFoundry package](https://www.nuget.org/packages/LibreMetaverse.Rendering.MeshFoundry/3.3.0)
and [PrimMesher package](https://www.nuget.org/packages/LibreMetaverse.PrimMesher/3.3.0).

`GenerateFacetedMesh(Primitive, DetailLevel)` generates normalized local
positions, normals and per-face index lists. The position must still be
scaled, rotated and translated by the caller. The **ordinal of the returned
face** is the texture-entry index. The implementation looks up the TE by
that ordinal and leaves the parametric face's `ID` field at its default.
Preserve the ordinal even for an empty face. The returned parametric UV is
`(m.uv.U, 1 - m.uv.V)`. The adapter's `TransformTexCoords` first computes
planar coordinates, when requested, from local normals/positions and prim
scale. It rotates around (0.5, 0.5), applies signed repeats, adds offsets
and restores the center. Texture wrapping and image-row orientation remain
sampler responsibilities. Firestorm's equivalent TE transform is in
`indra/newview/llface.cpp` at line 840. [MeshFoundry implementation, lines 149–202 and 318–355](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Rendering.MeshFoundry/MeshFoundry.cs#L149).

PrimMesher assigns the top cap, outer wall(s), inner wall, bottom cap and
profile cut faces in order, with adjustments for closed paths and cuts.
An ordinary cylinder has one outer face and top index 0. A solid box
has four outer faces. MeshFoundry's low and medium circular resolutions are
6 and 12 steps. The wrapper handles Circle, EqualTriangle, HalfCircle and
Square explicitly or by square default. RightTriangle and IsometricTriangle
would also take that square default. Unknown path values fall through to a
circular path. Validate supported combinations and omit uncertain geometry.
The wrapper exposes a synchronous API. Bounded valid input and cancellation
checks around the call limit work done after cancellation. [PrimMesher numbering](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/PrimMesher/PrimMesher.cs#L1070)
and [MeshFoundry parameter conversion](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Rendering.MeshFoundry/MeshFoundry.cs#L762).

The historical `origin/realrender` tip
`359706897afe53e75807ae37a4f36c181e68b84c` has a terrain triangle/shader
experiment in `Source/Anaximander/Renderers/renderXFRenderer/xfRenderer.cs`.
Lines 491–497 draw terrain, lines 500–510 leave prim generation as a TODO,
and lines 516–518 blit to System.Drawing and flip Y. Its renderXF submodule
pins `d4a9ea1918bef639cc977323c724c79920e45139`. The modernization follow-up
11 calls for before/after maps, adjacent unequal terrain with an
altitude-crossing prim, north-up coordinates, neighbor refresh, headless
rendering and native memory measurements. The brief selects a single
production renderer and permits historical comparisons in disposable output.

## Color and sculpt decoding

The pinned CoreJ2K 2.4.1.108 source revision is
`f5895ac7f8371d6cf1c23828516c66675e07a87a`.
`WithResolutionLevel(0)` requests the lowest wavelet reconstruction.
`WithHighestResolution()` selects full size. Resolution affects inverse
wavelet reconstruction and has no independent guarantee of an area mean of
the full-resolution decoded RGBA pixels. Halcyon's
`InWorldz/Chattel-AssetTools/StratusAssetExtensions.cs` lines 125–146
decodes full-size JPEG 2000 to Skia and copies the result into a caller-owned
bitmap, or uses Skia for JPEG. This path permits calculation of exact area
averages and alpha coverage using all original decoded pixels. [CoreJ2K decoder options](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/J2kImage.cs#L2176)
and [decoder configuration](https://github.com/cinderblocks/CoreJ2K/blob/f5895ac7f8371d6cf1c23828516c66675e07a87a/CoreJ2K/Configuration/J2KDecoderConfiguration.cs#L104).

Halcyon's `OpenSim/Framework/PrimitiveBaseShape.cs` lines 603–707, 836–875
emits ExtraParams as a count byte followed by records with little-endian
16-bit type, little-endian 32-bit length, then the payload. Type 0x30
contains 16 canonical UUID bytes from `UUID.GetBytes()` and one type/flags byte.
Known other types are flexible 0x10, light 0x20, and projection 0x40.
Validate lengths before reading, including for skipped records. Firestorm
`indra/llmath/llvolume.h` lines 188–202 gives sphere 1, torus 2, plane 3,
cylinder 4, mesh 5, invert 0x40 and mirror 0x80.

Sculpt RGB bytes encode local XYZ with each component `byte / 255 - 0.5`.
Firestorm `indra/llmath/llvolume.cpp` lines 2873–2890, 3031–3115 and
3152–3185 define geometry sampling. Take integer grid samples, pinch both
sphere poles at the central X, wrap X on sphere/cylinder/torus, and wrap Y
only on torus. Clamp unwrapped endpoints to the last source sample. Mirror
negates local X, and mirror XOR invert reverses horizontal sampling. Viewer
grid size depends on detail, map size and aspect ratio. Verify image row
orientation with an asymmetric RGB sculpt and exercise winding/UVs with
separate mirror and invert fixtures. Diffuse-color premultiplication and
area-averaged color mips can destroy coordinate data in a sculpt.

MeshFoundry's `GenerateFacetedSculptMesh` accepts `ManagedImage`, produces
one TE face 0, and passes mirror and invert flags to PrimMesher. It defaults
unknown types to a plane. PrimMesher's `SculptMap` bilinearly resizes
some large maps before sampling, then stitches the result in `SculptMesh`.
The Firestorm grid contract gives a direct reference for a bounded sampler
when those differences affect geometry. [SculptMap sampling](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/PrimMesher/SculptMap.cs#L46)
and [MeshFoundry sculpt adapter](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Rendering.MeshFoundry/MeshFoundry.cs#L212).

## Mesh assets and material masks

Halcyon preserves uploaded mesh bytes and puts the asset UUID in the
sculpt entry with type 5 in `OpenSim/Region/CoreModules/Capabilities/InventoryCapsModule.cs`
lines 755–772. `OpenSim/Region/Framework/Scenes/SceneObjectPartMeshCost.cs`
lines 54–108 and 148–165 read a binary LLSD map. Its end position is the
base for each block's byte offset. The `high_lod` descriptor's nonnegative
offset and positive size select one zlib-compressed binary LLSD array. A
face's array ordinal selects its TE. Firestorm `indra/llprimitive/llmodel.cpp`
lines 714–820 writes `NoGeometry`, 16-bit little-endian triples in
`Position`, optional 16-bit pairs in `TexCoord0` and 16-bit index triples
in `TriangleList`. Each component interpolates its corresponding Min/Max
domain by the unsigned sample divided by 65535. LLSD integer and container
length fields use network byte order. `indra/llmath/llvolume.cpp` lines
2423–2505 and 2622–2675 handle empty slots, domains and modifier flags.
Keep empty face slots in material indexing. Check every domain and buffer
length, finite coordinate, count, index and offset before use.

The high-level `GenerateFacetedMeshMesh` supports automatic LOD fallback.
Its `Highest` enum selects `high_lod`, while `High` selects `medium_lod`.
`AssetMesh.Decode()` visits every header entry and inflates the available
parts. A bounded high-LOD-only reader can select, inflate, validate and
simplify the one permitted block, with limits on compressed input,
decompressed bytes, nesting, LLSD allocations, faces, vertices and triangles.
Simplification should retain holes, per-face indices and UVs. Omitting geometry
when a limit is exceeded preserves the map's visibility contract.
[MeshFoundry LOD selection](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Rendering.MeshFoundry/MeshFoundry.cs#L366)
and [AssetMesh block loading](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Assets/Assets/AssetTypes/AssetMesh.cs#L81).

Halcyon's persisted `primshapes.Materials` is protobuf-net. The SQL writer
calls `RenderMaterials.ToBytes()` and the reader calls `FromBytes()` in
`OpenSim/Region/Data/MySQL/MySQLRegionData.cs` lines 378, 2317–2321 and
2375. `OpenSim/Framework/RenderMaterials.cs` lines 19–26, 128–132, 370–385
and 475–494 declare a root field 1 dictionary of GUID to RenderMaterial.
Each entry has key field 1 and value field 2. The TE's effective
`MaterialID` selects its entry, including inherited defaults. Material
field 19 is the unsigned-byte diffuse alpha mode, field 20 the unsigned-byte
cutoff. Modes are none 0, blend 1, mask 2, emissive 3, default 4.
In a serialized value, omitted scalar fields have protobuf zero defaults.
The separately constructed application default material uses blend.
The standard protobuf-net GUID is a nested message with fixed64 fields
1 and 2 containing the two halves of the .NET GUID byte representation.
Test with an asymmetric GUID to distinguish this layout from raw texture-entry
UUID bytes. Halcyon pins protobuf-net 3.4.40. [GUID serializer](https://github.com/protobuf-net/protobuf-net/blob/3aa672eaaf7763b86d62bec9ed7d7896b0511a8b/src/protobuf-net.Core/Internal/PrimaryTypeProvider.Guid.cs#L60).

Firestorm `indra/newview/llvovolume.cpp` line 5433 normalizes cutoff by
255. In `app_settings/shaders/class1/deferred/materialF.glsl` lines 536–544
the test discards texture alpha below the cutoff. The forward shader
`app_settings/shaders/class1/lighting/lightAlphaMaskF.glsl` lines 40–52
first multiplies by the face/vertex color. For uncertain visibility, retaining
both the face-alpha and diffuse-alpha tests is conservative. Preserve the
fraction of original texels that pass a cutoff within a reduced footprint.
An averaged alpha alone cannot recover that fraction. Unknown material IDs,
malformed blobs and zero-alpha faces require explicit omission behavior.

Source inspection does not establish GPU pixel agreement, representative
live-map appearance, archive license inventory, performance, or resource
bounds under malformed input. Those require the stage fixtures, native
renders, checks and distribution verification in the execution record.

### Parametric adapter verification findings

Implementation investigation found that the pinned package facade is unsuitable
without correction. At the same LibreMetaverse revision, `PrimMesher/PrimMesher.cs`
lines 1624–1626 expose `HasProfileCut`/`HasHollow` with private setters but do not
assign them, although extrusion consumes them at 1820–1833, 1939 and 1965.
Only the final cap enters `viewerFaces` at 2059–2092. Profile seam bookkeeping
at 1083–1102 produces an extra face number (box bottom 6 instead of 5; hollow
box bottom 7 instead of 6). MeshFoundry lines 861–875 supplies degree twist
integers, while PrimMesh line 1848 passes them into Path's radian calculations
at 1375–1420 and 1510–1523. Pinned copies retained for inspection at
`artifacts/brief-01/source/{PrimMesher,MeshFoundry}.cs` are disposable evidence;
the source URLs/revisions above reproduce them.

The application therefore vendors only the required BSD Profile/Path primitives
into a private namespace, with the unbounded angle cache removed and generic angle
metadata corrected to turns before cap triangulation and UV construction. No
PrimMesher package reference remains. The checked in-tree adapter owns side
stitching, both caps, radian twist, contour sizing and compact face numbering. Firestorm
`indra/llmath/llvolume.cpp` lines 843–1110 orders top, present outer sides, inner,
bottom and cut faces; the adapter follows that contract rather than trusting
facade faceNumbers. Geometry/native fixtures and independent review must establish
this implementation separately; this source finding alone is not verification.
