# Brief 01 synthetic asset fixtures

These small, newly authored fixtures are dedicated to the public domain under
[CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/). They contain no
uploaded creator assets or extracted upstream artwork. The generator and
expectations use the same dedication. Synthetic fixtures establish the stated
local byte/pixel contracts; they do **not** establish upstream compatibility,
viewer pixel agreement, live-map appearance, or application resource bounds.

Run `python3 tests/fixtures/brief01/generate.py` from the repository root. It
requires Python 3 and Pillow with OpenJPEG. It writes only this directory,
encodes reversible RGBA JP2s, decodes each through Pillow/OpenJPEG, and checks
every decoded byte against its source. PNGs retain the same pixels for visual
inspection. `manifest.json` hashes every artifact, this README, and the
generator; `expected.json` records analytical values and byte contracts.
Byte reproducibility requires the recorded Pillow/OpenJPEG/zlib versions.
No renderer build, CoreJ2K decode, service test, or simulator access is
performed by the generator.

## Texture contracts

Image coordinates are `(x,y)` with source row zero at the top. All images use
8-bit unassociated RGBA. `expected.json` includes raw-channel means, normalized
alpha means, alpha-weighted visible RGB, premultiplied means, opaque share,
cutoff128 coverage, and representative exact pixels. Averages use all source
pixels; RGB beneath alpha zero must not become visible color.

| JP2 basename under `textures/` | Analytical expectation |
| --- | --- |
| `solid-gray84` | Every texel and mip is opaque RGB84, isolating service transport/geometry from texture sampling. |
| `fence-cutout` | 64×64, each 8×8 cell has two-pixel vertical/horizontal bars. Exactly 7/16 opaque, 9/16 clear. Mean alpha byte111.5625. Visible RGB(32,180,80); clear holes contain RGB(250,1,240). |
| `asymmetric-repeat` | 16×16 asymmetric colored quadrants and dark checker cells; source orientation, TE rotation, positive/negative repeats and offsets are distinguishable. |
| `hidden-picture` | 64×64. Every aligned 4×4 block averages exactly RGBA(128,128,128,255). Sampling block origins yields a bright X on near-black. All aligned 16×16-and-smaller power-of-two reductions must be uniform gray. |
| `alpha-zero-rgb` | 16×16 asymmetric nonzero RGB, alpha zero everywhere; no visible contribution. |
| `alpha-mask` | 4×4, each row alpha(0,64,128,255), constant RGB(200,100,40). Mean alpha111.75/255; cutoff128 passes1/2, cutoff255 passes1/4. Equality passes the cutoff. |

## Sculpt contracts

`sculpts/{plane,sphere,cylinder,torus}-{16,32}.jp2` hold RGB coordinate bytes:
each component decodes as `byte/255 - 0.5`. The plane is deliberately asymmetric
in all three components. Sphere/cylinder/torus maps provide recognizable
coordinate geometry with unequal axes/radii. Periodic dimensions do not include
a duplicate endpoint. Endpoint source sampling wraps X for sphere/cylinder/
torus and Y only for torus; other endpoints clamp to the last source sample
(raw viewer rows, see Row origin below).
Sphere poles sample central X. `plane-alpha-zero-16.jp2` preserves identical
plane coordinates with alpha zero, detecting accidental color premultiplication.
Production-shaped storage variants of the same plane coordinates: `plane-rgb-16.jp2`
(three components, reversible JP2), `plane-bare-16.j2k` (bare codestream, no JP2
wrapper, three components, reversible) and `plane-lossy-16.jp2` (three components,
irreversible 9/7 with MCT, 50 dB target). The lossless files decode byte-exact;
`expected.json` records the lossy file's maximum absolute byte error as decoded by
Pillow/OpenJPEG (`lossy_max_abs_error_bytes`), which another decoder may exceed by a
small margin.

**Row origin.** Image pixels, `pixels`, `probe_local_xyz` and the PNGs use source
row zero at the top. The viewer samples differently: its decoded raw image is stored
bottom row first (Firestorm `indra/llimagej2coj/llimagej2coj.cpp` 281-296 copies rows
from `height - 1` down to 0; KDU does the same through
`indra/llkdu/llimagej2ckdu.cpp` 449 `change_appearance(false, true, false)`), and
`LLVolume::sculptGenerateMapVertices` (`indra/llmath/llvolume.cpp` 3031-3115) indexes
that raw image. **Viewer grid row 0 therefore samples the bottom image row**; a sample
at viewer row `y` is image row `n - 1 - y`. The y endpoint rules (`y == height`: wrap to
raw row 0 for torus, else clamp to raw row `height - 1`) apply to raw viewer rows. The
sphere pole pinch applies at raw `y == 0` and `y == height`. With this orientation
the fixture sphere (north pole in the top image row, X increasing counterclockwise to
the right) faces outward under the viewer's fixed quad winding; the fixture plane
(G increasing down the image), cylinder and torus face inward/down and show their
front face from above only when inverted or turned over. The fixtures make no claim of
authoring convention beyond these local byte contracts.

Use the asymmetric **plane** map under all four topology types for diagnostic
seam and pole tests. `topology_grid9_probes` gives, for the 16x16 plane, the exact
sample for a 9x9 output grid, all four types, and independent invert/mirror/both
flags: `viewer_raw_xy` is the viewer's raw `(x, y)` (y from the bottom image row),
`source_xy` is the same pixel in top-origin image coordinates, and `local_xyz` is its
decoded coordinate. Rows `s` run `0..8` and columns `t` `0..8`; row `s=8` exercises
the y wrap or clamp. Horizontal sampling reverses on mirror XOR invert; mirror
additionally negates local X. The smooth sphere's already coincident pole positions alone
cannot detect a missed pole pinch. These geometry maps must not be replaced by
area-averaged diffuse-color mips.

## Mesh contracts

Files use an ASCII `<?llsd/binary?>` line followed by a binary LLSD map.
Container/string/blob lengths and integers are signed32 network byte order;
real values are IEEE754 binary64 network byte order. The end of the header map
is the block-offset origin. Each block is a zlib stream containing a binary
LLSD array (including its binary marker line). Geometry buffers are ushort
little-endian, position triples, optional UV pairs, and triangle index triples.
Domain decoding is `min + sample/65535*(max-min)`.

`meshes/high-ring-low-solid.llmesh` has high_lod face0 `NoGeometry`, face1 an
eight-triangle ring at Z0.125, and face2 a separate asymmetric triangle at Z0.25.
Face ordinals must remain `[1,2]`. The ring hole contains local XY(-0.2,0).
The divergent two-triangle low_lod fills that hole and spans the whole square,
so rendering it is observable. UV domains are U[0,2], V[-1,1].
`high-only.llmesh` provides the same high geometry without alternatives.

Malformed cases are `invalid-index` (index8 with8 vertices), `nan-domain`,
`huge-bounds-truncated-position` (finite ±1e300 domain plus47 position bytes),
`oversized-descriptor` (out-of-input and signed32 addition overflow),
`negative-offset`, `truncated-zlib`, `unrecognized-encoding`, and `low-only`
(no authorized high_lod). These must not produce box geometry or success caches.
`decompression-bomb` expands only about2MiB: configure a smaller injected byte
budget when testing early rejection. Its padding is intentionally synthetic;
it is not evidence that production decode limits are adequate.

## Materials and ExtraParams

`materials/{mask128,omitted-scalars,blend}.pb` encode root field1 dictionary
entries with key field1 and material value field2. The asymmetric dictionary
key is `01234567-89ab-cdef-1032-547698badcfe`. The nested bcl.Guid has fixed64
field1 then field2, copying two halves of .NET `Guid.ToByteArray()`:
`67452301ab89efcd1032547698badcfe`. This differs from canonical UUID bytes.
`mask128` has varint field19 mode2 and field20 cutoff128. `omitted-scalars`
includes an empty value message and has protobuf zero defaults mode0/cutoff0;
it must not inherit the separately constructed application's blend default.
`blend` has mode1 and omitted cutoff0. `truncated.pb` is an incomplete entry.

`extra-params/*.bin` use count byte, little-endian ushort type0x30,
little-endian uint length17, canonical UUID bytes for
`12345678-9abc-def0-1234-56789abcdef0`, then type/flags. Files cover sphere1,
torus2, plane3, cylinder4, mesh5, plane invert0x43, mirror0x83 and both0xc3.
Additional fixtures truncate the payload, claim length0xffffffff, or prepend a
well-formed unknown record to verify bounded skipping.

## Inspected source provenance

No upstream implementation is copied into this corpus. Source inspection used
Halcyon `aad4d4b7939b188eb3cadfaaae398aac55bfd6a9` and Firestorm
`f0d759899192a4e33269a879aae299b4f1a7c76b`, the same revisions as
`docs/execution/brief-01-source-evidence.md`. SHA256 below is of the inspected
local source file, not a fixture or a claim about an upstream binary.

| Source and contract | Source file SHA256 |
| --- | --- |
| [Halcyon RenderMaterials.cs](https://github.com/InWorldz/halcyon/blob/aad4d4b7939b188eb3cadfaaae398aac55bfd6a9/OpenSim/Framework/RenderMaterials.cs), fields19/20 and dictionary serialization | `839888a429bf4ba7a585bbe439bae07baf80dbc442d22f8e21d80ed1da650f90` |
| [Halcyon PrimitiveBaseShape.cs](https://github.com/InWorldz/halcyon/blob/aad4d4b7939b188eb3cadfaaae398aac55bfd6a9/OpenSim/Framework/PrimitiveBaseShape.cs), ExtraParams603–707/836–875 | `2e5a1d917cd6d36055c52dfaa7dcd83126ae7833048277418bac3a3b7a4bc0e8` |
| [Halcyon SceneObjectPartMeshCost.cs](https://github.com/InWorldz/halcyon/blob/aad4d4b7939b188eb3cadfaaae398aac55bfd6a9/OpenSim/Region/Framework/Scenes/SceneObjectPartMeshCost.cs), header end/offsets54–108 | `b2443ba505b1ab0e5ebc7d850e3a36271a4d90b23af3296fd0d04a27685cb379` |
| [Firestorm llmodel.cpp](https://vcs.firestormviewer.org/phoenix-firestorm/file/f0d759899192a4e33269a879aae299b4f1a7c76b/indra/llprimitive/llmodel.cpp), mesh buffer writer714–820 | `492910862085ca25e1f85a612132dd0da193f54e59f9ba8c61f98ebdbef4743a` |
| [Firestorm llvolume.cpp](https://vcs.firestormviewer.org/phoenix-firestorm/file/f0d759899192a4e33269a879aae299b4f1a7c76b/indra/llmath/llvolume.cpp), RGB2873–2890 and sampler3031–3115 | `44750ba09d708870f01185e32a9611322895f11efb1717a9a5cc6e2343db6104` |

The [protobuf-net GUID serializer](https://github.com/protobuf-net/protobuf-net/blob/3aa672eaaf7763b86d62bec9ed7d7896b0511a8b/src/protobuf-net.Core/Internal/PrimaryTypeProvider.Guid.cs#L60)
and its source coordinates are recorded in the repository source-evidence
document. The generator manually encodes this documented wire layout; it has
not executed Halcyon's serializer. The native application tests must validate
these assets through production readers and retain renders separately.
