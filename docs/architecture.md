# Runtime architecture

Anaximander is a separate application, not a simulator plugin. Configuration
loads defaults, TOML/transition INI, environment, then CLI overrides. The five
projects separate application orchestration, typed configuration, read-only data
access, HTTP hosting and tests. No simulator assembly is required.

RDBMap discovers estate membership, online registration and local/remote routing.
Terrain remains x-major 256×256 little-endian doubles; prims retain legacy texture
entries and linked transforms. Reads stage complete authoritative snapshots;
failed/partial reads cannot authorize cleanup. Offline membership survives stops.

Chattel reads serial groups of parallel WHIP upstreams, optionally using an
explicit local asset folder. TextureCache bounds immutable decoded colors and
shares pending reads. Misses/corruption can retry; failures/timeouts abort output.
Skia/CoreJ2K decode and render caller-owned images. Coarse parametric surfaces
carry viewer face ordinals and UVs; a top-down height buffer enforces terrain
occlusion and depth-ordered alpha. Unknown visibility and undecodable geometry
are omitted. See [ADR 0026](adr/0026-coarse-prim-meshes-and-depth.md).

TileImageWriter atomically replaces each public JPEG/PNG and UUID lookup.
SuperTileGenerator composes north-up ancestors; its raw caches are versioned
lossless PNG, never legacy TIFF. Incremental refresh tracks committed and pending
coordinates, compares affected neighbors with the records of what they were drawn from, draws those that changed
([ADR 0100](adr/0100-draw-only-the-regions-that-changed.md)) and recomposes old/new ancestor chains. Batch runs and server starts do the same for the whole grid.
Only authoritative successful work cleans recognized owned filenames. Atomicity
is per file, not a transaction over an entire map.

Kestrel exposes rules/health and authenticated notifications. A bounded FIFO with
one worker serializes completed updates; overload returns 429, success 204 follows
completion. Static tiles are served separately. A portable exclusive output lease
lasts through shutdown. SIGINT/SIGTERM cancel accepted work, drain owners and then
dispose cache, native resources and transports. Synchronous native/disk/transport
work cannot safely be abandoned while retaining write authority.

See ADRs 0001–0006 for historical boundaries, 0008–0013 for toolchain and service decisions,
0017–0021 for concrete ownership, cache, refresh and integration decisions, and
[the decision index](adr/README.md) for implementation evidence.
