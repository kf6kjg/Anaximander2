# Assets, rendering and tile output

The terrain, coarse prim surface and zoom pipeline uses SkiaSharp/CoreJ2K
and the verified Chattel library snapshot. Parametric surfaces use viewer shape
inputs, face ordinals and a top-down height buffer, including hollow/cut shapes,
combined alpha, terrain occlusion and default water fog. Unsupported or uncertain
geometry is omitted. System.Drawing Color/Point value types remain, without a
System.Drawing.Common runtime dependency.

## Ownership, failures and deadlines

The renderer consumes only average texture colors. TextureCache shares one
in-flight task per ID and retains at most 4096 decoded color summaries in LRU
order. Decoded SKBitmaps are immediately disposed; no cached native bitmap lease
can outlive an eviction. Up to four decodes run concurrently by default. Misses,
corrupt assets and per-caller fallback colors are never memoized under a real ID.
A missing asset can be found later. Zero IDs return the caller's fallback.

Chattel's Task-returning overload preserves local folder-tree reads and serial
parallel upstream groups. Reads use SkipWrite: late shared transport results
cannot write after application cancellation. Only tracked, successfully decoded
results may be persisted to the unchanged .pbasset folder-tree layout. Existing
immutable files are not rewritten. Cache shutdown cancels and drains tracked work.
Raw persistence requires a surviving caller at its authorization boundary; a late
read whose only caller cancelled may seed process memory but cannot write storage.
Optional [private processed region files](configuration-and-lifecycle.md#private-processed-data)
carry successful summaries across restarts. They remain separate from raw Chattel
assets, public tiles and png-v1 zoom caches.

A true miss uses the existing terrain fallback and omits an uncertain prim face.
Corrupt or unsupported image data logs a decode warning with the same respective
behavior, without caching it. Known invisible textures are rejected before any
asset read; the verified white built-in needs no lookup. Upstream errors/timeouts abort the tile and retain its prior complete
output. Cancellation propagates through asset waits, terrain columns, prims,
zoom traversal and pre-publication checks. Caller cancellation does not poison a
shared read needed by another caller. JPEG 2000 codestream/JP2 and JPEG signatures
are checked before AssetTools decoding; unsupported TGA stays a retryable decode
failure, rather than a silently cached color.

The following settings are available in [TOML configuration](configuration-and-lifecycle.md):

| Section / setting | Default | Meaning |
| --- | --- | --- |
| AssetsRead / ReadTimeoutSeconds | 60 | Shared texture read/decode budget |
| AssetsRead / ReadGroupTimeoutSeconds | 30 | Chattel deadline for each parallel upstream group |
| AssetsRead / DecodedColorCacheEntries | 4096 | Maximum retained decoded colors |
| AssetsRead / MaxConcurrentTextureDecodes | 4 | Maximum concurrent texture and sculpt-map decodes. Each can use about 200-250 MB at the 4096x1024 bound (pooled buffers stay until trimmed), so plan memory for roughly this value times 250 MB |
| MapTileInfo / RenderTimeoutSeconds | 120 | Cancellation budget propagated through a render |

Values must be positive. Existing synchronous codec/local disk calls cannot be
interrupted midway; cancellation is checked before/after and shutdown drains
accepted work. WHIP cannot abort every accepted transport request, so shutdown
retains connector ownership until work drains; late reads have no write authority.
See [configuration and lifecycle](configuration-and-lifecycle.md) for shutdown limits.

## PNG zoom caches and atomic output

[ADR 0017](adr/0017-skia-ownership-and-png-zoom-caches.md) supersedes only the
old TIFF intermediate choice. The selected Skia API has no TIFF encoder.
Server caches live in `raw/png-v1/<PixelScale>/<zoom>-<x>-<y>.png`, with PNG
signature and twice-PixelScale dimensions checked on load. Old `raw/*.tiff`
files are never read, renamed, converted or deleted by this migration. Public
JPEG/PNG filenames and by_uuid X,Y text remain unchanged.

A missing/corrupt required raw cache triggers rebuilding all known zoom trees
from existing public base tiles. This preserves unmodified distant children even
on the first partial update after migration. A base tile that cannot be loaded
aborts its composition instead of replacing good public output with ocean. A
cache lost after preload aborts that update; retry preloads and reconstructs it.
Raw-cache presence never authorizes public cleanup. Membership-driven cleanup
requires a successful [authoritative database snapshot](database-compatibility.md).

Safe regeneration: run a full batch to regenerate base tiles and zoom trees, or
let the next server preload reconstruct zoom trees from existing base tiles.
Changing PixelScale selects a new cache directory and likewise reconstructs it.
No owner-data sweep is required. Retained TIFFs permit historical inspection;
rollback to an older binary requires a full rebuild because those TIFFs may be
stale. Failed image encodes/copies/renames propagate instead of being logged as
successful writes.

Images, raw caches, placeholder copies and UUID files use unique, same-directory
operation-owned temporary files followed by flush/atomic replacement. Failure or
cancellation before replacement retains the previous file. Cleanup removes only
the exact temporary path created by that operation. Each file is atomic; image
and UUID lookup are not a multi-file transaction. The public image commits first.
An already-open reader can finish reading its old complete inode.

## Verification and visual review

Select the snapshot as in [the bridge documentation](halcyon-libraries.md):

```sh
export HalcyonLibraryRoot=/absolute/path/to/verified-snapshot
export HalcyonSnapshotId=EXPECTED_MANIFEST_ID
export ANAX_RENDER_REVIEW_DIR="$PWD/artifacts/render-review"
mise run build
mise run build-release
mise run test-rendering -- -c Release
python3 scripts/render-review.py "$ANAX_RENDER_REVIEW_DIR"
```

Tests cover actual AssetTools JPEG/JP2 decoding and average channels, shared reads,
cancelled waiters, misses/corruption/retry, deadlines/late responses, cache bounds,
real Chattel local storage and serial/parallel first-success behavior. Pixel/output
checks exercise the production terrain/surface path, independently calculated linked
prim corners, north-up water/zoom orientation, source-over alpha, HSV interpolation,
linear sampling, complete old/new concurrent reads, failure/cancellation retention,
PNG round trips and cache reconstruction/untouched siblings.

The generated review directory contains index.html, comparisons.json, memory.json,
native images, independent references, enlarged prim crops and a difference image.
Polygon edge coverage can differ between Pillow and Skia even when world
vertices and interior colors agree. These synthetic comparisons do not establish
visual equivalence with historical GDI+ output; compare representative grid
content before deployment.

Tolerances: exact opaque/flat colors, water source-over and lossless raw pixels;
2 channel levels allowed for JPEG fixture decoder differences; 3 for newly encoded
flat JPEG at explicit quality 75; 1 for independent bilinear-weight samples.
Polygon boundaries and resampling seams can differ from other rasterizers. PNG
public dimensions/names and JPEG/PNG format selection are tested.

The resource workload exercises repeated decoding, rendering, PNG cache
composition and disposal with a bounded color cache. Its measurements apply to
the synthetic workload; they do not define a universal memory or throughput limit.

For independent published execution:

```sh
mise exec -- dotnet publish tests/Rendering.Smoke -c Release -r linux-x64 \
  --self-contained false -o /tmp/anax-render-smoke
mise exec -- dotnet /tmp/anax-render-smoke/Rendering.Smoke.dll
```

The smoke references the actual application and shares only fixture construction
code with tests. It needs no NUnit test host or external DB/WHIP service. It checks
real Chattel persistence/task reads, JP2 pixels, terrain and rotated
linked prims, PNG output and raw quadrant pixels. Published output includes the
Linux native Skia library and snapshot notices/provenance.

Prim faces whose texture-entry mapping is spherical or cylindrical are omitted
(uncertain visibility, ADR 0024); only default and planar mapping are sampled.
Earlier versions painted such faces with the texture's average color.

The historical altitude filter still uses locally owned prim centers and the
region minimum plus256m. An adjacent unequal-terrain fixture characterizes its
boundary behavior: a crossing object's owner can omit it while a neighboring
region draws its translated portion. This known limitation is retained, not a
claim that issues19/23 are fixed by replacing bounds geometry. See
`AdjacentTerrainTests` and the execution record before changing this policy.

## Linden trees (Brief 05, ADR 0039; grass is not drawn yet)

Rows of PCode 255 (Tree) and 111 (NewTree) draw as the viewer's species, always: there is no operator setting, and no second renderer. The species is
`primshapes.State` (a value the table does not define falls back to the lowest defined species, as the viewer does; a NULL State is species 0), and the prim's own
texture entry, scale axes and materials are not used. Grass (PCode 95) rows are read and skipped without any asset read until stage T3.

- **Geometry.** The committed species table gives a skeleton in unit-radius tree space; `TreeTemplateBuilder` makes the bark as coarse tapered cylinders
  (3, 4 or 5 sides by the projected footprint: under 32 px, under 64 px, else 5, as sculpts) and each leaf cluster as one square card that turns about its branch axis
  to face up. A tree is placed at `position + rotation * (radius * p) + (0, 0, -0.1)` with `radius = |scale| * 0.05` (position and rotation of a child prim as for
  any prim) and fed to the one rasterizer beside every other surface. Plants are never light sources (the light query is PCode 9 only).
- **Texture.** Both faces (0 bark, 1 leaf) use a synthesized texture entry: the species' library texture, white, full alpha, no material, not fullbright, no glow. It goes through
  the one per-face sampler path with an alpha-mask material at cutoff 128 (the viewer's 0.5), so texels of source alpha 128 or more are drawn fully opaque and the rest not at all
  (127 is as absent as 0), reusing the processed store's mask variants. Opaque texels enter the shadow height field like any opaque surface. One sampler per species is shared
  by the whole render. A texture that is missing, undecodable, or has no texel at 128 or more omits the species' trees for that render with one warning, never with a colour
  fallback; it is not remembered, so a later render with the asset present draws them.
- **Scale filter.** The geometry query's `scale > 1` test on each axis cannot judge a plant by its prim scale (a tree's size comes from |scale| alone), so plants skip it in SQL and the
  renderer tests, per axis, `max(prim scale, rendered extent) > 1 m` where the rendered extent is the species' template bounds at unit radius (in its own rotated frame) times
  the radius. A 0.6 m prim of a large species stays; a tree that is small in both is omitted without reading its texture.
- **Budgets.** A render's trees may use at most a quarter of the rasterizer's triangle budget (65,536 of 262,144; sculpts and meshes keep their own half, so parametric prims
  keep at least the other quarter) and a quarter of its pixel-test budget (a very large tree's cards could otherwise abort the tile). Triangles are counted as the rasterizer
  counts them. A tree that would pass a share is omitted whole, in query order (GroupPositionZ, PositionZ, UUID, then neighbours), never simplified; so is a tree whose template exceeds the
  8192-triangle per-plant cap. One warning per render says how many were omitted. Templates are built once per (species, sides) per render in a bounded, thread-safe cache that lives
  and dies with the render.
- **Known limits.** The height field treats everything below the top surface as solid, so a canopy's shadow smears from the trunk to the canopy's offset (ADR 0035). A small
  plant's leaf texels are averaged by the mask mip chain into partial coverage, which is translucent: it draws softly but, like every translucent fragment, casts no shadow, so a tree a
  few pixels wide shades less than the same tree larger. Plants are lit by the card or bark normal under the light grade, not the viewer's crossed-quad lighting. Wind, LOD
  switching, radius noise and billboards are not reproduced. Nothing here was compared with a viewer, and the library textures' presence in a grid's asset store is unverified.

Review images (`plants-*.png`, from `ANAX_RENDER_REVIEW_DIR`) are synthetic: a texture per species with the viewer's layout (bark left, leaf art upper right) served under the
species' library UUID, in single-species renders with a morning sun and a mixed grove on rolling ground at default, noon and morning with and without shadows. The tests pin their pixel
hashes after inspection (exact on the recording platform only, like the environment goldens).

## Region environments (opt-in)

With `[Environment] Enabled = true`, each region's EEP environment is resolved to one
still frame ([ADR 0033](adr/0033-region-environment-frame-and-water.md)). The day cycle
is read inline from `region_environment.day_cycle` (NULL is Halcyon's shipped default)
with the llSetEnvironment layer from `script_overrides`; no settings asset is fetched. A database
without the table or the column (rdb upgrade 2 or 3 not run) renders the default environment, as
Halcyon serves it, with one warning per region and process.
A bounded LLSD notation parser (512 KiB, nesting 16, 152,000 values) validates it as the
viewer and Halcyon do. Script overrides are layered on every keyframe first; then the
ground sky track (1) is sampled at 256 positions and the position with the highest sun
is used (0.5 if the sun never rises or never moves), blending keyframes as the viewer
does (linear values, shortest-arc slerp for the sun and moon).

Calibration: a region whose frame equals Halcyon's default (row absent, NULL cycle, or
the same values) renders exactly as with the setting off; tests pin this against pixel
hashes of the previous renderer. The embedded default is provisional (transcribed from
Halcyon `d881bc44`, not verified against a live Halcyon).

E1 water: in a region with any other frame, submerged terrain is drawn as its own terrain
colour seen through the frame's water fog (Firestorm 26.5.0 straight-down form: linear
light, transmittance `0.98^(depth * density)`, in-scatter of the fog colour, minimum
0.1 m), then `WaterOverlay` is composited as before. Submerged prim fragments (opaque and
translucent) use the same function and the same overlay composite, so a sunken prim does
not punch a hole through the overlay. The overlay is oriented as the default path has always painted it (the pixel at image row `r` shows overlay row
`H - 1 - r`), for terrain, graded terrain and submerged prims alike. The ocean tile and default regions keep the configured
palette; seams between regions are hard. Parcel environments and cast shadows are described below.

E2 light and E3 haze ([ADR 0034](adr/0034-environment-light-and-haze.md)): a non-default frame also
lights its surfaces and thins them with air. Per pixel the order is surface colour, light, water fog
(if submerged), haze: the viewer lights a surface before fogging it, and water keeps its fog colour at
night. Irradiance is `ambient + direct * max(n . L, 0)` from the frame's sunlight, ambient, cloud
shadow and atmosphere (the moon, scaled by `moon_brightness`, when the sun is down), divided by the
irradiance of flat ground in the shipped default, so flat ground in the default sky is unchanged,
slopes are hillshaded from the terrain normal (prim faces use their own normal), and a darker sun
darkens everything with no floor. Fullbright and glowing faces skip the light grade; prim lights
(`ExtraParams` 0x20, colour bytes read as linear like the viewer, radius up to 20 m, at most 128 per
render) add light with the viewer's radius and falloff. Haze blends toward the
frame's haze colour for a camera 256 m (or `max_y`) above every point, calibrated to the default, so dense
fog greys the region out. A frame whose lighting or haze equals the default's skips that stage, so a
water-only frame is exactly the E1 picture.

Shadows ([ADR 0035](adr/0035-environment-shadows-from-a-height-field.md)): in a frame whose lighting is not the default's and
whose sun (else moon) is up, structures and terrain relief shade what lies away from the light. The rasterizer captures a
**height field** of the picture's own top surface (metres at each pixel centre, row 0 north: the terrain, or the highest visibly
opaque fragment found by the picture's own depth test, so translucent, alpha-masked, invisible and omitted surfaces do not cast;
clamped up to the water surface), and `HeightShadow` sweeps it once along the light's horizontal direction (a running shadow height
per ray falling by `tan(elevation)` per metre, so cost is linear in pixels at any pixel scale, 0.35 s of a 4096 x 4096 sweep
measured in a Debug build, and cancellable within a step; capped at 256 m, with a 0.3 m soft edge; no shadow for a light at or below the horizon, a vertical light or a light with no colour). A shadowed pixel loses the sun's
direct term only: the ambient, prim lights and emissive faces are untouched. Order per pixel: surface colour, light with shadow,
water fog, haze; a shadowed shallow-water pixel is darker, in deep water the fog colour hides it. Frames with the default's
lighting, water-only or haze-only edits, a night with no body up, and `Enabled = false` are byte-identical to before. The height
field is not an output; it exists only during the render, and is the server reference for a later browser shader (stage F, deferred).

Parcel environments ([ADR 0036](adr/0036-parcel-environments-as-a-per-pixel-frame-field.md)): a parcel with its own day cycle
(`parcel_environment`, joined to `land.UUID`) shows it on the 4 m cells of its `land.Bitmap`, with **hard seams** (nearest cell, no
blending). The bitmap is Halcyon's: 512 bytes, 64 x 64 cells, row-major with y outer, least significant bit first, row 0 south
(the north-up image flips it), NULL meaning the whole region; one that is not 512 bytes is ignored with a warning. Parcels are read
only when the region allows them (no `region_environment` row, or `allow_parcel_override` = 1, Halcyon's default; with the switch 0 no parcel
row is read at all). A parcel with no cycle, or an unusable one, shows the **region's** frame, not the default, and a script layer needs the
parcel's own cycle (Halcyon discards it otherwise). Bitmaps that overlap give each contested cell to the lowest parcel id with a warning; cells no
parcel claims show the region's frame. Frames are deduplicated by value in a table of at most 32, and each pixel takes the frame of its cell: a
default-frame pixel renders exactly as today even inside a custom region and the reverse, and every stage (water, light, haze, shadows) uses
the pixel's frame while the water height, terrain, prims and lamps stay region-wide. Cast shadows run one sweep per distinct light direction
among the parcels' frames (at most 4; a frame beyond them is lit but casts none), each pixel using its own frame's sweep, so a tower can shade a
neighbouring parcel in that parcel's sun direction. A region with no distinct parcel environment, `Enabled = false` or
`allow_parcel_override` = 0 renders exactly as without this stage. Reads are bounded: 128 parcel rows, 512 KiB per text column and 4 MiB of text over
all parcels of a region ([database compatibility](database-compatibility.md#parcel-environments)); more degrade with warnings, never a failed tile.
Review images are `environment-parcel-*.png`.

Memory at large tiles (counted, 4096 x 4096 = 16 777 216 pixels, 64 MiB per 4-byte array): an environment render holds, beside the caller's 64 MiB bitmap,
the 64 MiB of unfogged terrain colours and, while the shadows are swept, the 64 MiB caster field and, with more than one light direction, one more 64 MiB
planes array (directions are swept one at a time into it): **192 MiB** at most with one direction, **256 MiB** with two to four, falling back to 192 MiB
once the sweeps are done (ADR 0035). A render without a non-default environment holds only the bitmap. One shared renderer serves every parallel region
render and `Startup.MaxParallelism` defaults to unbounded, so the process total is that figure times the concurrent large renders: on large-tile
(`PixelScale` 2048 and up), many-core hosts with `[Environment] Enabled`, set `MaxParallelism` so that the concurrent renders fit the memory. Which
directions a region has is up to its parcel owners, so the operator's `MaxParallelism` is the bound.

Reproducibility: the graded pixels pass through `Math.Exp` and `Math.Pow` (sky light, haze, water fog, gamma), which .NET takes from the platform's C
library, so a golden hash of a non-default scene is exact on the platform that recorded it (this Linux x64 host, glibc) and can differ by one rounding on
another libm without any change in the code (the water-fog and default prim paths use `Math.Pow` too). The goldens have been run on no other platform yet
(including CI): treat a mismatch there as a prompt to re-inspect the review images before re-recording.

Prim lights come from their own read-only query, not from the geometry pass (ADR 0034, amendment
2026-11-28): a lamp that is too small (1 m or less), untextured, phantom, fully transparent, group-owned
or off the region square still lights its surroundings, and its geometry is not drawn. The query selects
prims (`PCode` 9, not attachments) whose `ExtraParams` contain a light parameter, at most 4096 rows (and
1024 bytes of `ExtraParams` each) per region database, neighbours included and shifted like prims, and
runs only when the frame is non-default with its own lighting: with `[Environment] Enabled = false`, a
default frame, or a water- or horizon-only frame nothing extra is read. The geometry query and every
default picture are unchanged.

Fixtures are synthesized ([brief04](../tests/fixtures/brief04/README.md)). Review images
are written as `environment-*.png` (water, default, noon, dusk, night, moonlit, fog, hillshade, water
and fog strip, night-small-lamps) when `ANAX_RENDER_REVIEW_DIR` is set.
