# Mesh and material formats, and the limits proposed for them

Investigated 2026-11-17, before the implementation; the probe it cites was a
throwaway project and is not committed.
Read this with [source evidence](upstream-geometry.md),
[texture contract](texture-averaging.md) and
[decode evidence](texture-decoding.md).
ADR 0029 records the implementation.

## Primary evidence and source identity

- Halcyon source revision `aad4d4b7939b188eb3cadfaaae398aac55bfd6a9`, inspected
  using `git -C ../halcyon show REV:PATH`. The sibling's current HEAD is
  `f8e926d20846ba0f28bcf5c3af2697631ea548ed`; do not mistake its renamed namespace
  or working files for the pinned evidence. Relevant pinned paths are
  `OpenSim/Framework/RenderMaterials.cs` (19–26, 128–132, 370–385, 475–494),
  `PrimitiveBaseShape.cs` (1134–1146),
  `OpenSim/Region/Framework/Scenes/SceneObjectPartMeshCost.cs` (54–108,148–165),
  and `OpenSim/Region/CoreModules/Capabilities/InventoryCapsModule.cs` (755–772).
- LibreMetaverse 3.3.0 source revision
  `7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91`:
  [TextureEntry.cs](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Assets/Primitives/TextureEntry.cs#L435)
  (435–452,601,936–974),
  [Enums.cs](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Types/Enums.cs#L121)
  (AssetType.Mesh=49),
  [BinaryLLSD.cs](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.StructuredData/LLSD/BinaryLLSD.cs#L55)
  (55–71,108–147,294–432),
  [AssetMesh.cs](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Assets/Assets/AssetTypes/AssetMesh.cs#L81)
  (81–143) and
  [MeshFoundry.cs](https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/LibreMetaverse.Rendering.MeshFoundry/MeshFoundry.cs#L366)
  (366–403). Pinned copies of the first four are in the probe's `source/`.
  An older local LibreMetaverse checkout is **not** revision 3.3.0.
- Phoenix Firestorm revision `f0d759899192a4e33269a879aae299b4f1a7c76b`, current
  checked-out source under `../viewers/phoenix-firestorm`: `indra/llprimitive/llmodel.cpp`
  (714–820), `llmodel.h` (41), `indra/llmath/llvolume.h` (188–204),
  `llvolume.cpp` (2395–2710), `indra/newview/llface.cpp` (840–866),
  `llvovolume.cpp` (2433–2460,4953–5043,5433–5434,5766–5772,6770–6800),
  `indra/llprimitive/llmaterial.cpp` (107,430–446) and `llmaterial.h` (44–48).
  Shader paths are relative to `indra/newview/app_settings/shaders/`:
  `class1/deferred/materialF.glsl` (536–545) and
  `class1/lighting/lightAlphaMaskF.glsl` (40–52).
- protobuf-net 3.4.40 pinned
  [Guid serializer](https://github.com/protobuf-net/protobuf-net/blob/3aa672eaaf7763b86d62bec9ed7d7896b0511a8b/src/protobuf-net.Core/Internal/PrimaryTypeProvider.Guid.cs#L26)
  at `3aa672eaaf7763b86d62bec9ed7d7896b0511a8b`, lines26–79; actual cached
  3.4.40 net8.0 DLLs were used in the native DTO probe. Assembly version
  `3.0.0.0` in output is not the NuGet version.
- Actual .NET 11 compression assembly identifies source as dotnet/dotnet
  `297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f`.
  [DeflateStream.cs](https://github.com/dotnet/dotnet/blob/297acf930fb0f5c07fd4e51d78e521b4ad2e5d1f/src/runtime/src/libraries/System.IO.Compression/src/System/IO/Compression/DeflateZLib/DeflateStream.cs#L304)
  lines304–379,687–707,1146–1147 explains the native probe below. This matches
  dotnet/runtime tag v11.0.0, commit `deae2e32bf0e018e09d64597b7c59b62b73bb3ce`.
  Both source copies compare byte-identically. Source SHA256s are retained in
  the probe's `source/sha256.json`.

## High LOD parsing and geometry

Read asset type49 only when the validated sculpt ExtraParams entry has base
type5. Type49 is the asset type; 5 is the sculpt discriminator. UUID bytes in
ExtraParams remain canonical network order, distinct from protobuf GUIDs.
`ExtraParams.TryRead` already validates count/record lengths and returns mirror
and invert separately. Use `GeometryMesh`'s immutable normalized local
positions/normals/UVs and original TE face ordinals; prim scale/rotation/world
translation remain outside the shared asset cache.

The asset starts with a binary LLSD map. An optional recognized ASCII marker
`<?llsd/binary?>` or `<? llsd/binary ?>` and bounded ASCII whitespace may precede
it; the pinned parser also accepts a missing marker. Do not search arbitrarily
through data for a marker. Record the exact position immediately after the
header map's closing `}` as the offset origin. Do not skip whitespace after
that delimiter: it could be a first block byte. Require exactly one `high_lod`
map with signed32 integer `offset>=0` and `size>0`. Check the extent with
subtractions or checked64-bit arithmetic against actual input before slicing.
Never select medium/low/lowest/physics when high is absent, bad or too large.
Other block descriptors may be skipped as LLSD values without following or
inflating them. Duplicate map keys are ambiguous and rejected.

A binary reader should retain slices into bounded input rather than build a
generic OSD object graph. Relevant tokens are `{` + signed32 BE count + `k` +
signed32 BE UTF8-key length + key/value pairs + `}`, and `[` + count + values +
`]`; `i` is signed32 BE, `r` is IEEE754 binary64 BE, `b` is signed32 BE length
then raw bytes, `s`/`l` are length-delimited UTF8 strings/URIs, `u` is16 bytes,
`!`, `0`, `1` have no payload, and `d` has8 raw date bytes. Date decoding is
unnecessary for skipped metadata. Validate all lengths/counts, even skipped
values. Consume exact delimiters after exact declared element counts. Reject
negative counts, invalid UTF8 keys, unknown tokens and truncated values. Unknown
metadata may be bounded-skipped; an unknown geometry modifier must cause omission.
Inflated data may have the same optional marker, must contain one array, and
must end after its closing `]` except bounded trailing ASCII whitespace.

Each array slot is a map; its ordinal is the TE face index. Firestorm checks
**presence** of `NoGeometry`, regardless of the value, whereas Halcyon's cost
reader checks truth. Conservatively treat any bounded value with that key as an
empty slot and never compress ordinals. Zero slots is failure. The viewer upload
constants `MAX_MODEL_FACES` and `LL_SCULPT_MESH_MAX_FACES` are8. Propose1–8 slots
for this reader, despite LMV's more general `TextureEntry.MAX_FACES=45`.

For each nonempty slot:

- `Position` must be a nonempty binary whose byte length is divisible by6 and
  supplies at least3 vertices. `TriangleList` must be nonempty and divisible by6;
  decode LE ushort index triples; every index must be less than that face's
  vertex count. Counts come from validated buffer lengths, never domain bounds.
- `PositionDomain.Min`/`Max` must each be exactly3 finite numeric components,
  ordered per axis. Degenerate axes are valid. Compute each position in double
  as `min + ushort/65535d*(max-min)`, validate the range/result, then cast.
  Propose normalized domain endpoints within[-0.5001,0.5001], a conservative
  exporter-format policy; reject out-of-range domains instead of constructing
  bounds geometry. This policy deliberately omits otherwise unusual assets.
- Optional `TexCoord0` must be exactly4 bytes per vertex, with exactly2 finite,
  ordered components in each `TexCoord0Domain.Min`/`Max`. Decode identically;
  allow signed/outside-unit UV domains (fixture U[0,2],V[-1,1]). Propose absolute
  endpoint bound4096. Absent UVs yield(0,0), as the viewer does; do not invent
  box projection. Encoded mesh UVs are native viewer bottom-origin coordinates.
  The accepted shared GeometryMesh convention is image-row UV: the mesh adapter
  converts exactly once at that boundary, `imageRowV=1-nativeV`. The shared texture-averaging
  sampler conjugates the viewer's centered TE transform into image-row space:
  `FlipV(ViewerTE(FlipV(imageRowUV)))`. This is equivalent to native viewer TE
  followed by one image-row conversion. Do not feed native V directly into that
  sampler, add a per-mesh origin flag, or flip again after sampling. Verify known
  encoded native UVs against their expected GeometryMesh image-row UVs, and
  compare asymmetric colors under signed repeats, positive/negative V offset
  and centered rotation against the explicit native-transform-then-flip formula.
  The simplifier below retains native quantized UVs privately until the adapter
  publishes image-row GeometryMesh vertices.
- Optional `Normal` must be exactly6 bytes per vertex. Viewer decodes unsigned
  values as `sample/65535*2-1`, independent of a domain. Keep finite normals;
  derive geometric normals for top-down shading if absent. Planar TE mapping
  without reliable source normals should conservatively omit that face until a
  viewer-equivalent fallback is independently proven. Native UV mapping does
  not require source normals. Ignore bounded optional TexCoord1 for diffuse
  rendering; its existence does not alter TexCoord0.
- Reject nonempty `Weights` or a skin block descriptor indicating skinning for
  this contract. Firestorm applies bind-shape and per-joint palette matrices to
  rigged attachments/animated objects; persisted prim transforms alone do not
  establish their pose. A static rezzed asset with weights can use an unrigged
  path in the viewer, but omitting it is conservative. Never draw bind-pose
  geometry as if it established top-down runtime visibility.

Mesh modifier behavior is distinct from sculpt sampling. At llvolume.cpp
2622–2675 the pinned viewer's mesh mirror branch multiplies **all XYZ** positions
and normals by-1 (`p[i].mul(-1.0f)`), despite a variable named `do_reflect_x`.
Invert additionally negates normals; mirror XOR invert swaps the second and
third index. UVs are unchanged. Do not copy the sculpt's X-only reflection into
this path. Implement exactly with asymmetric XYZ/UV fixtures, or explicitly
omit flagged meshes until that behavior passes review. No modifier may mutate
the cached base mesh. A test must independently inspect Z and winding; a
symmetric flat ring alone cannot distinguish X reflection from point reflection.

### Proposed processing limits and simplification

These are application limits, not upstream maxima. Put them in one immutable
limits value, injectable downward in tests; failed limits produce omission and
no success cache. Check cancellation between bounded LLSD reads, inflate blocks,
faces and at most every1024 vertices/triangles. Concurrency is bounded by the
shared asset decoder semaphore, with per-operation deadline and caller authority
as described below.

| Resource | Proposed maximum |
| --- | ---: |
| Whole mesh input / selected compressed high block |16MiB /8MiB |
| Header bytes / inflated high block |64KiB /16MiB |
| LLSD nesting / values plus keys |16 /4096 |
| Entries per map / UTF8 key bytes |64 /128 |
| Skipped string or URI bytes |4096 |
| Face slots |8 |
| Vertices per face / total input vertices |65536 /131072 |
| Total triangles / indices |131072 /393216 |
| Simplified output vertices / triangles |16384 /8192 |
| Materials blob / entries / protobuf fields total |64KiB /256 /8192 |
| Material protobuf nesting / varint bytes |4 /10 |
| Mask variants per texture / encoded group |16 /existing1MiB value cap |

A binary/blob span must also fit remaining inflated bytes and the aggregate
budget; a large unknown padding blob cannot allocate independently of that cap.
Check requested allocation before allocating. A fixed maximum inflate buffer
may be rented and returned; buffer growth cannot exceed the injected cap.

Use only validated high triangles for simplification. The proposed bounded
simplifier performs **actual interior-edge collapse on exact planar patches**;
it can reduce a dense planar roof/grid substantially without closing holes or
changing a material or texture mapping. Curved/non-affine patches remain exact.
When permitted collapses cannot meet output caps, omit the asset. Do not select
another uploaded LOD or substitute a convex hull, box, arbitrary triangle subset
or unconstrained vertex cluster.

Retain the table's input caps (131072 vertices/131072 triangles) and output caps
(16384 vertices/8192 triangles). They admit useful high-detail inputs while
bounding a single simplified GeometryMesh well below the existing1MiB durable
value cap with32-byte vertices and16-byte triangles. They are proposed policy,
not a measured seconds-per-region guarantee. Mesh-wide limits apply across all
face slots, including patches that cannot simplify. Add injected simplifier
budgets: at most524288 candidate pops,16777216 geometric/attribute predicate
steps, and at most the original vertex count successful collapses. A predicate
step includes a plane/UV test, orientation, segment/triangle intersection or
link-set comparison; budget checks also cover initial adjacency/patch work.
These bound difficult rejection workloads as well as successful reductions.
Cancellation is checked at every candidate pop and before each bounded local
scan. Budget exhaustion produces omission without a success entry.

First validate indices and remove zero-area triangles, exact duplicate triangles
with equal orientation and attributes, and unused vertices. Merge identical
vertex tuples **within one face only**, including position, normal and UV in
identity; never weld differing attributes. Use source triangle order and
first-use vertex order for deterministic cleanup. Simplification then proceeds:

1. Build bounded per-face edge/triangle adjacency and connected planar patches.
   A patch must have one plane, one coherent affine native-UV field, and constant
   encoded normals (or one derived geometric normal when normals are absent).
   This condition applies to every triangle affected by a collapse, not merely
   the two sharing its edge. Different UV gradients on coplanar triangles form
   a seam and split patches. Never cross TE face/material boundaries.
2. Lock every outer and hole boundary vertex, every patch/UV/normal/crease seam
   vertex, and every vertex incident to ambiguous/nonmanifold adjacency. Reject
   collapse on any edge without exactly two incident triangles. A removed vertex
   must be an unlocked manifold interior vertex with a single incident fan;
   a locked endpoint may survive unchanged. Thus a dense interior can collapse
   toward a boundary while no boundary vertex/edge or hole contour moves.
3. Visit eligible edges through a bounded indexed priority queue containing at
   most one entry per live edge (never an unbounded queue of stale candidates).
   Order by integer squared edge length in source quantized coordinates, then
   canonical original endpoint IDs. Try the lower original ID as survivor first,
   then the other direction if permitted. A candidate only relocates the removed
   endpoint onto the existing survivor; it creates no new position/UV/normal.
   Re-evaluate candidates whose local fan changed, with generation checks and
   the same stable tie-breakers. Heap and adjacency capacity cannot exceed
   three times the original triangle count, with prechecked allocation sizes.
4. Require the manifold edge link condition: the intersection of the endpoint
   vertex links must equal the edge link (the two opposite vertices). Reject
   duplicate resulting triangles, an edge with more than two incident faces,
   disconnected vertex fans, a moved locked vertex, or a removed boundary edge.
   Check the removed vertex's original projected fan boundary is a simple cycle
   with no self-intersections or overlapping triangle interiors. Limit a local
   fan to64 incident triangles for simplification; higher-valence neighborhoods
   remain exact. Reject the candidate rather than doing an unbounded local scan.
5. Project onto a nondegenerate pair of patch coordinate axes. The edge's two
   incident triangles disappear. Every other changed triangle must retain a
   strictly positive signed projected area in the original orientation; no
   new zero-area or flipped triangle is accepted. Require the new fan's boundary
   edges to be exactly the old fan boundary, no triangle-interior overlaps or
   crossings, and exactly equal summed signed area before/after. Together these
   establish a triangulation of the identical simple patch polygon; they do
   not merely preserve a scalar area while permitting cancelling overlaps.
   Existing source geometry outside that polygon is unchanged.
6. Require each changed vertex/triangle to satisfy the patch's identical affine
   UV field and constant-normal condition. The survivor retains its original
   attributes; it does not average UVs or interpolate across seams. Commit only
   after every topology, coverage, attribute and budget check passes. Stop once
   output caps are met; compact vertices in first-use order and triangles in
   stable surviving source order, preserving original face ordinals.

Do not establish “exact coplanar” or “equal area” through a loose floating-point
threshold that permits an attacker to accumulate changed coverage. The reader
and simplifier should share private face data retaining original ushort
positions/UVs until simplification completes; publish GeometryMesh only after
simplification. For a fixed face, PositionDomain is one affine axis transform of
those integers. Set an integer coordinate to zero on a zero-width domain axis,
then perform plane, projected orientation/area and affine-UV identities on the
remaining quantized coordinates with checked Int64/Int128 intermediates. Ignore
an encoded UV component on its zero-width domain axis similarly. Products of
ushort differences admit explicit checked bounds; reject on overflow rather
than falling back to approximate equality. A fixed patch seed triangle supplies
the plane and affine-UV equations; prove every member against that same seed,
not a chain of near-equal neighbors. Positive-area tests are exact on this
representation. Existing floating source-domain values must already pass
finite/ordered/bounded validation before the affine output transform.

This restriction intentionally leaves curved surfaces, non-affine texture
patches, varying encoded normals, nonmanifold neighborhoods and very high
valence exact. If enough such geometry remains above output caps, omission is
explicit. A broader error-bounded decimator is outside this proposed contract.
The bounded planar route still satisfies high-derived simplification with a
useful reduction, rather than merely cleaning duplicate/degenerate input.

Add a new deterministic **129×129 planar grid** fixture to the acceptance
work (do not change the corpus during this investigation):16641 unique vertices,
32768 nondegenerate, nonduplicate triangles, consistent winding, constant normal
and coherent UVs with quantized U=X,V=Y (non-unit decoded domains may be used).
It starts above both proposed output caps and must reduce to at most16384
vertices/8192 triangles under default budgets. Require unchanged boundary vertex
positions/UVs and exact projected coverage/UV interpolation at independently
chosen points; require a second run to produce byte-identical output. The input
has no trivial duplicate/degenerate cleanup opportunity, so output reduction
proves the actual collapse path ran. Add a version with a rectangular hole,
a material-face split and a deliberately different affine UV patch: those
boundaries/vertices must remain fixed, pixels in the hole must remain absent,
and no collapse may cross either seam. Finally inject a low operation budget
and an unsimplifiable curved/non-affine input to prove bounded omission without
LOD fallback or success caching. Fixture geometry/parser/native-render checks
and fresh review still establish this proposed algorithm's correctness and
runtime cost; this record makes no implementation claim.

### Strict zlib completion: native finding

`ZLibStream.CopyTo` or ordinary `Read` to0 alone is insufficient on this runtime.
The native probe's valid high block is287 compressed bytes,732 inflated bytes.
Removing1–5 final bytes still returned all732 bytes and a fully parseable LLSD
array through plain ZLibStream. A corrupt Adler trailer rejects; a missing
trailer does not necessarily reject. Manually comparing Adler32 alone is not a
proof that the deflate end marker was reached.

Use a private **finite, seekable** input stream for exactly the selected block
whose nonempty reads at physical EOF throw `EndOfStreamException` rather than
return0. Repeatedly call ZLibStream.Read with a nonempty bounded buffer, account
bytes and check cancellation before every iteration; avoid CopyTo's specialized
path. Source304–379 only returns0 without requiring more input after the inflater
reports completion. Source367/687 rewinds unused read-ahead bytes when completed.
After draining, require input.Position==input.Length to reject trailing junk and
concatenated streams. Keep the input readable for this check. ZLibStream validates
the zlib envelope and Adler32; do not skip its two-byte header as the legacy
Halcyon cost reader does. Do not rely on the process-global
`System.IO.Compression.UseStrictValidation` switch or mutate it per request.

The isolated strict probe accepted both good fixture blocks, rejected all1–8
byte truncations, corrupt checksum, appended junk and concatenated streams, and
rejected the2MiB synthetic bomb at an injected64KiB output budget. This verifies
the proposed completion mechanism on installed .NET11, not a production parser's
bounds or application cancellation. Production tests must exercise the wrapper
with fragmented input and multiple inflate-buffer boundaries as well.

## Material lookup and bounded protobuf plan

Halcyon's `primshapes.Materials` is root field1 repeated dictionary entries;
entry key is field1 bcl.Guid message, entry value is field2 RenderMaterial.
The GUID message's fixed64 field1 bytes then fixed64 field2 bytes form the16
bytes expected by `new Guid(bytes)` / Guid.ToByteArray(), **not**
`new Guid(bytes,bigEndian:true)`. Omitted halves are zero. Known asymmetric key
`01234567-89ab-cdef-1032-547698badcfe` uses bytes
`67452301ab89efcd1032547698badcfe`; ExtraParams and TE UUID bytes instead use
`0123456789abcdef1032547698badcfe` for that same UUID.

LMV3.3.0's effective `face.MaterialID` at435–442 reads the legacy ID with default
inheritance. `face.RenderMaterialID` at445–452 is explicitly PBR/glTF and is a
separate TE wire section. **Only MaterialID selects this dictionary.** Halcyon
PrimitiveBaseShape.GetMaterialID and Firestorm llvovolume.cpp2433–2460 use that
legacy material identity. Preserve separate tests for inherited default,
face override, explicit zero and a different nonzero PBR ID. Unsupported PBR
presence should conservatively omit that face rather than reinterpret it as a
legacy record; PBR texture/alpha state is not established by this database blob.

> Update 2026-12-18 ([ADR 0083](../adr/0083-pbr-materials.md), partly superseding ADR 0030): Halcyon stores a face's PBR material in the prim's
> extra parameter `0x80`, not in the texture entry's render-material section, so the omission now follows `0x80`; the texture-entry rule stays as a
> second trigger. The legacy dictionary is still selected only by `MaterialID`.

Use a small bounded span protobuf reader for just this schema rather than
bringing simulator references into the application. Validate length-delimited
extents and wire types; permit bounded unknown wire0/1/2/5 fields and reject
groups/wire3/4. Limit varints to10 bytes, reject overflow, invalid field0,
truncated fixed fields and lengths. Reject duplicate material keys and duplicate
known entry/material/GUID fields instead of accepting last-wins ambiguity. The
GUID key and value must each be present; Guid.Empty keys are not material
references. Explicitly validate mode/cutoff varints<=255 before casting.
Material fields19(mode) and20(cutoff) are varints; all other fields can be
bounded-skipped. Parse once per Prim/render or use a bounded in-memory immutable
blob-digest cache; there is no material-asset UUID in this per-prim mutable blob,
so do not invent a persistent (kind,UUID) entry for it.

Omitted material scalars have protobuf zero defaults: mode0,cutoff0. Do not call
RenderMaterial's application constructor, whose separately constructed default
uses blend1. Native DTO deserialize/serialize of mask128, blend and omitted
fixtures is byte-exact with protobuf-net3.4.40, including the asymmetric GUID;
truncated fixture throws EndOfStreamException. This confirms the fixture wire
shape, without simulator assembly references.

| Effective material state | Proposed rendering behavior |
| --- | --- |
| MaterialID zero, no unsupported PBR | Ordinary texture-averaging combined texture/face alpha. |
| Known mode0 none | Preserve the texture-averaging combined alpha conservatively; never promote source-alpha0 RGB to opaque. Viewer can ignore diffuse alpha in this mode, so this may omit visible pixels. |
| Known mode1 blend | Ordinary combined alpha. |
| Known mode2 mask | Source-texel cutoff variant below; never threshold mean mip alpha. |
| Known mode3 emissive | Preserve ordinary combined alpha; emission lighting is outside map shading. This can be more transparent than the viewer. |
| Known mode4 default | Omit referenced face. It is a viewer API sentinel selecting a material's mode in getShaderMask, not a proven standalone serialized diffuse mode. |
| Unknown mode/ID, malformed referenced blob, unsupported PBR | Omit affected face; do not use ordinary texture fallback. |
| Face alpha at/near0 or known invisible texture | Omit before any asset read. |

A malformed blob should not hide a zero-ID unrelated face, but must not silently
turn any nonzero referenced material into ordinary blend. Blob parse failure
is distinct from upstream asset transport failure: preserve existing render
failure/previous-output semantics for transport failures.

## Exact source-texel mask reduction and interfaces

For cutoff c (0–255), the deferred shader discards texture alpha<c/255;
equality passes. The forward shader applies vertex/face alpha before that test.
Partial face alpha also changes pass selection in llvovolume.cpp6770–6800.
The available sources do not establish a single pixel-identical rule across
viewer render settings. Preserve a conservative intersection: source alpha>0,
sourceAlpha>=c, and sourceAlpha*faceAlpha>=c in consistent normalized units.
Known invisible IDs and transparent faces remain omitted even at cutoff0.

For an effective face alpha f, determine the smallest source byte t in1..255
passing both comparisons, using the same double predicate on the at most256
byte candidates to avoid ceil/float-boundary errors. If none passes, omit.
For f=1, t=max(1,c). Thus variants can be keyed by (textureUUID,t) without
putting floating face alpha into cache identity. Face alpha is still applied
at draw time, outside the immutable shared summary.

Process the **full original decoded straight RGBA** once for the requested
variant. For each source pixel select on `A>=t`; failing pixels contribute zero
visible RGB and zero coverage. Accumulate area weights for every source pixel,
including NPOT cell edges. Build mips from unrounded accumulated sums as in
the texture averaging. Never compare c to an averaged alpha or reduced JPEG2000 reconstruction.

The immutable variant can carry two area-reduced chains in the same bounded
record: (a) binary-mask RGB/coverage, with passing alpha255, and (b) passing
original-RGBA with original alpha retained and failed pixels zero. The binary
chain averages RGB of selected texels by selected area, not original alpha;
the second uses the ordinary alpha-weighted texture-averaging accumulation. Full-alpha
faces use chain(a), giving exact selected coverage. Partial-alpha faces can
use chain(b) times f after the conservative combined cutoff, avoiding promotion
of partially transparent texels if that viewer takes an alpha-blend path.
Omitting partial-alpha mask faces is also safe if that secondary chain is not
implemented; silently switching them to unmasked mips is not safe.

Example: alpha-mask fixture has alpha[0,64,128,255]. With cutoff128, full-face
binary mask coverage is1/2, despite mean alpha111.75/255; cutoff255 is1/4 and
cutoff equality passes. With face alpha1/2 and cutoff128 no texel passes the
combined test. Selected-pixel RGB must ignore vivid RGB under rejected alpha;
add an unequal-RGB/unequal-alpha fixture to distinguish selected-area color
from ordinary alpha-weighted color.

Suggested internal APIs (names can follow the accepted texture and sculpt implementation):

```csharp
GeometryMesh? MeshAssetReader.ReadHigh(ReadOnlyMemory<byte> asset,
    MeshLimits limits, CancellationToken ct); // no lower LOD, immutable base
GeometryMesh? MeshSimplifier.SimplifyExact(GeometryMesh high,
    MeshLimits limits, CancellationToken ct); // null if safe output cap unmet
bool MaterialReader.TryRead(ReadOnlySpan<byte> blob,
    MaterialLimits limits, out ImmutableDictionary<Guid, MaterialAlpha> materials);
readonly record struct MaterialAlpha(byte Mode, byte Cutoff);
MaskVariant MaskMipBuilder.Build(DecodedRgba source, byte effectiveCutoff,
    CancellationToken ct); // immutable binary + conservative blend chains
Task<MaskVariant?> AssetCache.GetMaskAsync(Guid texture, byte effectiveCutoff,
    CancellationToken caller); // null only for omitted/invalid decode
```

`DecodedRgba` means the accepted texture-averaging bounded caller-owned source pixels; it
must preserve RGB under alpha0 for the sculpt path. No new decode facade, live
SKBitmap or decoder buffer may escape into the variant. Builder ownership and
source lifetime must be explicit. Do not keep all full-size images merely to
avoid repeat cutoff decode: a cache miss can perform another bounded full decode.
An in-flight shared full decode may supply multiple requested cutoffs only
while its managed bytes remain bounded and cancellation/drain tracked.

## Cache, durable format and authority

Keep existing `ProcessedAssetKey(byte Kind, Guid Id)`, sorted region table,
per-file atomic replacement, region membership cleanup and output lifetime lease.
Coordinate kind allocation with the sculpt work: provisionally1=color,2=sculpt,3=mesh,
4=mask, but do not assume these numbers before checking its accepted code.
Cache base mesh geometry by (mesh-kind,assetUUID) and apply flags/prim transforms
per instance. Successful decode/simplification only may enter memory or durable
success caches; malformed/over-limit/missing input must not be remembered as
success or as a bounding box. Transport failures still fail the render.

Mask memory keys include kind,assetUUID,effectiveCutoff. Persist all used cutoff
variants for one texture **inside one** `(maskKind,textureUUID)` value, sorted by
cutoff, with a versioned bounded count and complete validated mip payloads.
Never manufacture another UUID from a cutoff or overwrite a previous cutoff
under the same key. The render scope merges its used variants into an immutable
snapshot at commit. It need not retain unused historical variants. Enforce count
and encoded byte caps before adding; on cap exhaustion omit the extra request
(or fail the render if required by the common work-budget contract), never
substitute an unmasked variant. LRU eviction must not remove a summary already
registered as used by an active render scope.

Bump the shared processor version when kinds/payloads change and explicitly
validate every kind and variant on region load. The current RegionScope rejects
all kinds other than1, so adding a cache alone cannot persist mesh/masks. The
shared scope load/use/commit wiring must be integrated in one place,
after the sculpt work. Keep png-v1 unchanged.

Reuse tracked in-flight sharing, bounded LRU/decode concurrency, deadline and
shutdown draining. Background shared tasks have no AsyncLocal render scope.
A caller registers a successful used value only after its wait completes and
its cancellation token is checked. A cancelled caller never gains authority
because the shared read later succeeds. Raw persistence requires a still-live
waiter at the persistence boundary. A surviving second waiter can authorize its
own successful result; a late sole waiter cannot. Region commit remains only
after completed image/UUID lookup publication; failed/cancelled renders preserve
the previous region file. The output lease lasts through all owned resource
and callback draining, including strict inflate and mask builds.

## Probe reproduction and required acceptance work

The isolated csproj uses direct package DLL references only, no simulator refs.
It disables ancestor build/package props, and all obj/bin files are inside its
owned ignored directory. From repository root:

```sh
mise exec -- dotnet run --project artifacts/mesh-material-probe/Probe.csproj -p:ImportDirectoryBuildProps=false -p:ImportDirectoryPackagesProps=false
MESH_PROBE_PERMISSIVE=1 mise exec -- dotnet run --project artifacts/mesh-material-probe/Probe.csproj -p:ImportDirectoryBuildProps=false -p:ImportDirectoryPackagesProps=false
```

Both commands exited0. Final outputs are `native-strict-final-results.txt` and
`native-permissive-results.txt`. They verify the DLL-based protobuf roundtrip,
actual TE inherited legacy/PBR IDs, AssetType49, valid mesh LLSD headers/array
slot count, zlib failure mechanism and injected inflate bound. Probe source and
results are disposable evidence; this record preserves essential findings.

Before acceptance: add native production-reader tests for every existing
`tests/fixtures/geometry/meshes/*`/`materials/*`, plus duplicate/truncated LLSD
keys, each length/count boundary, descriptor overflow, unknown token, malformed
optional buffers, fragmented strict-zlib reads/large-block/trailer cases,
NoGeometry=false preservation, missing optional UV/normals, nonzero UV domains,
mesh flags and rigged omission. Add exact simplification/unchanged hole and
seam tests, face0 empty face1/2 distinct TE colors, high-ring/low-solid native
pixels, exact mask1/2 and1/4 plus combined face-alpha tests, hidden RGB rejection,
legacy inherited-vs-PBR lookup tests, bounded variant-LRU/grouped persistence,
restart reuse/corrupt variants, sole/surviving waiter cancellation and no success
cache on invalid geometry. Exercise resource/cancellation limits inside inflate,
LLSD scanning, simplification and mask accumulation rather than only before calls.

No unresolved external dependency prevents the conservative scoped plan. Source
inspection and the isolated probe do not prove a production parser, live-map
appearance, whole-application memory/time bounds or viewer GPU agreement. Those
remain implementation/fixture/review requirements; unusual domains, rigged meshes,
PBR and unresolved default/partial-mask cases have explicit omission behavior.
