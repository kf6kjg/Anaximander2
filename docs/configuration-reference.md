# Configuration defaults

Generated from Source/Configuration/AppConfiguration.cs. TOML sample values may intentionally override these defaults.
See [binding, validation, aliases and precedence](configuration-and-lifecycle.md). Upstreams.NAME uses UpstreamOptions; unsupported Cloud Files is rejected.

| Section | Key | Type | Default |
| --- | --- | --- | --- |
| Startup | ServerMode | bool | `false` |
| Startup | MaxParallelism | int | `-1` |
| Startup | LogConfig | string | `""` |
| Startup | Update | string | `"partial"` |
| Startup | ScriptedRedrawThreshold | double | `0.1` |
| Database | MasterDatabaseConnectionString | string | `""` |
| Database | RDBConnectionStringPartial | string | `""` |
| Database | CommandTimeoutSeconds | int | `30` |
| Server | Domain | string | `"localhost"` |
| Server | ListenAddress | string | `""` |
| Server | Port | int | `6473` |
| Server | UseSSL | bool | `false` |
| Server | CertificatePath | string | `""` |
| Server | CertificatePassword | string | `""` |
| Server | AdvertisedBaseUri | string | `""` |
| Server | APIKeys | string | `""` |
| Server | UpdateQueueCapacity | int | `32` |
| Server | MaxRequestBodyBytes | int | `16384` |
| Server | EnvironmentRenderDelaySeconds | int | `600` |
| Folders | MapTilePath | string | `"./maptiles"` |
| MapTileInfo | PixelScale | int | `256` |
| MapTileInfo | ImageFormat | string | `"JPEG"` |
| MapTileInfo | TileNameFormat | string | `"map-{Z}-{X}-{Y}-objects"` |
| MapTileInfo | OceanTileName | string | `"ocean"` |
| MapTileInfo | OceanColorRed | int | `0` |
| MapTileInfo | OceanColorGreen | int | `0` |
| MapTileInfo | OceanColorBlue | int | `255` |
| MapTileInfo | BeachColorRed | int | `0` |
| MapTileInfo | BeachColorGreen | int | `255` |
| MapTileInfo | BeachColorBlue | int | `255` |
| MapTileInfo | OceanOverlay | string | `""` |
| MapTileInfo | WaterOverlay | string | `""` |
| MapTileInfo | RenderTimeoutSeconds | int | `120` |
| MapTileInfo | DetailCellSize | `"auto"`, or `0.25`, `0.5`, `1`, `2`, `4` or `8` (metres) | `"auto"` |
| TileZooming | HighestZoomLevel | int | `8` |
| DefaultTiles | OfflineRegion | string | `"ignore"` |
| DefaultTiles | OfflineRegionImage | string | `"./images/offline.jpg"` |
| DefaultTiles | OfflineRegionRed | int | `0` |
| DefaultTiles | OfflineRegionGreen | int | `0` |
| DefaultTiles | OfflineRegionBlue | int | `0` |
| DefaultTiles | CrashedRegion | string | `"ignore"` |
| DefaultTiles | CrashedRegionImage | string | `"./images/crashed.jpg"` |
| DefaultTiles | CrashedRegionRed | int | `0` |
| DefaultTiles | CrashedRegionGreen | int | `0` |
| DefaultTiles | CrashedRegionBlue | int | `0` |
| AssetsRead | DatabaseFolderPath | string | `""` |
| AssetsRead | Servers | string | `""` |
| AssetsRead | DecodedColorCacheEntries | int | `4096` |
| AssetsRead | ReadTimeoutSeconds | int | `60` |
| AssetsRead | ReadGroupTimeoutSeconds | int | `30` |
| AssetsRead | MaxConcurrentTextureDecodes | int | `4` |
| Environment | Enabled | `true`, `false` or `"auto"` | `"auto"` |
| Tiles3D | Enabled | bool | `true` |
| Tiles3D | RetainHours | int | `24` |
| Upstreams.NAME | Type | string | `"WHIP"` |
| Upstreams.NAME | Host | string | `""` |
| Upstreams.NAME | Port | int | `32700` |
| Upstreams.NAME | Password | string | `"changeme"` |
| Upstreams.NAME | Username | string | `""` |
| Upstreams.NAME | APIKey | string | `""` |
| Upstreams.NAME | UseInternalURL | bool | `true` |
| Upstreams.NAME | DefaultRegion | string | `""` |
| Upstreams.NAME | ContainerPrefix | string | `""` |

`MapTileInfo.DetailCellSize` ([ADR 0093](adr/0093-a-cell-size-instead-of-unlimited-detail.md)) is the size of the smallest cells of the 3D structures, in metres. It takes `auto` in any
case, or one of the sizes, as a number or as text in TOML (`DetailCellSize = 0.5`), `ANAX__MapTileInfo__DetailCellSize=0.5` in the environment or
`--MapTileInfo.DetailCellSize=0.5` on the command line. The decimal sign is a point whatever the system's language is. Other values are rejected, and the value is logged at start.

- `auto` (the default): 0.25 m, inside fixed budgets. A crowded region's 3D structures are made with 0.5 m or coarser voxels, which meet only neighbours made
  with the same voxels exactly; its 2D tile leaves out sculpts and meshes past its triangle share, and very large meshes are never drawn. The log names each case.
- a size: every region's 3D structures have exactly that voxel and texel, however crowded or empty the region is, and each coarser map level twice the one below. No budget leaves
  anything out or makes it coarser, in 2D or 3D. Round prims get the viewer's finest 24 sides where 12 would show, and pictures on large faces are read as sharp as the size needs, at
  most at their own resolution. Whatever cannot be drawn at the size is named in the log.

At every size, paths, floors and other surfaces within 0.25 m of the ground are painted into the ground's picture, which always has 0.25 m texels, and are not cells
([ADR 0097](adr/0097-ground-hugging-surfaces-painted-into-the-ground.md)). There is no setting for that height.

What to expect of the sizes:

| Size | For |
| --- | --- |
| `0.25` | The finest there is. It costs the most, see below |
| `0.5`, `1` | A quarter and a sixteenth of the texels; what is thinner than a cell, such as a railing, is thickened to about one or merges with its neighbours |
| `2`, `4`, `8` | Massing only: a prim smaller than a cell is drawn about a cell large |

**`0.25` costs:**

- **memory**: a crowded region's 3D bake can need many GiB (4.5 GiB for a region that `auto` bakes in 1.5 GiB). Work waits until its estimated memory fits in three quarters
  of what is available, a container's limit included, so large bakes run one at a time. A region whose 3D bake needs more than three quarters of all the memory of the machine (56 percent of a
  container's limit) is skipped with a warning that names the region, the need and the limit: it keeps its published 3D tile, or shows its ground and water without structures when it has none
  with structures, and is tried again at its next update and at the next start. A coarser size, or more memory, brings it back;
- **time**: several times as long for a crowded region. With any size `RenderTimeoutSeconds` stops no drawing and no bake; it still bounds the reads before a 3D bake, and stopping the
  program still works at once;
- **output**: larger 3D files, and a 3D page that loads and draws more.

The 2D tile's own resolution is `PixelScale`, whatever this setting is: 1024 is 0.25 m a pixel. With any size the 2D budgets are lifted, and its round prims and textures are drawn as finely as
its pixels need. The ground of the 3D map stays at 0.25 m a texel. Limits that guard against damaged or hostile assets stay.

Changing the value draws the 2D tiles and the 3D parents again and bakes **almost every region with objects** again: only regions without any, and between `auto` and `0.25` uncrowded ones
of plain untextured shapes, keep their 3D tiles.

`Environment.Enabled` controls region environments (EEP); see
[region environments](configuration-and-lifecycle.md#region-environments). With it on every region, the default
environment included, is lit, shadowed, hazed and its water fogged and given the viewer's wavelets by its own environment, and the void
ocean tile is the grid's default water and sky ([ADR 0043](adr/0043-light-and-shadow-every-region.md), [ADR 0049](adr/0049-the-default-environment-follows-eep.md),
[ADR 0050](adr/0050-water-surface-wavelets.md)); a water normal map is read through the texture cache like any texture;
with it off tiles are as `MapTileInfo` describes. It takes `true`, `false` or the string `"auto"` (any case), and its default, also an absent
key, is `"auto"`: on when the grid is set up for EEP, that is when at least one region database the current regions use has
Halcyon's `region_environment` table, off otherwise ([ADR 0048](adr/0048-environment-auto-detects-eep.md)). An explicit
`true` or `false` is never probed. Other values are rejected. The environment variable and command line forms
(`ANAX__Environment__Enabled=auto`, `--Environment.Enabled=false`) take the same three values, and the boolean aliases for the two booleans.

The `MapTileInfo` water keys `OceanColorRed`, `OceanColorGreen`, `OceanColorBlue`, `BeachColorRed`, `BeachColorGreen`,
`BeachColorBlue`, `OceanOverlay` and `WaterOverlay` describe the classic water and apply **only when `Environment.Enabled` is false**
(explicit, or `"auto"` resolved to false). When it is true they are ignored: region water, beaches and the void ocean tile follow
the environment (EEP) instead ([ADR 0049](adr/0049-the-default-environment-follows-eep.md)), and startup logs one info line naming
the keys that are set to something other than their defaults. They stay valid settings and are not converted or removed. Zoomed-out
tiles follow the same rule for empty grid space.

The ocean around the grid ([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)) has **no keys of its own**: with
`Environment.Enabled` true, the ocean tile (`OceanTileName`) is a repeating wavelet tile and the empty positions next to a region get ring
tiles named by `TileNameFormat` and `ImageFormat` like any tile; the ring's width (one tile) and its ceiling (2048 ring tiles, above which the
ring is not drawn and the repeating tile serves all ocean, with one warning) are fixed constants. With it false nothing of the ring is written and
any ring tiles an earlier run wrote are removed. Textured water compresses poorly: as PNG a ring tile is about 2.2 bytes per pixel (about 2 MB at
`PixelScale = 1024`), as JPEG about eight times less, so `ImageFormat = "JPEG"` is the cheaper choice for grids with much ocean.

`Tiles3D.Enabled` (default `true`) writes a 3D Tiles 1.1 tileset of terrain and water into MapTilePath's `3d/` folder next to the 2D
tiles: `3d/tileset.json` and content-addressed `3d/<z>-<x>-<y>-<hash>.glb` tiles in grid metres, one per region and one per 2D zoom tile above
it, each draped with the region's ground as the 2D tile draws it before any prim ([ADR 0058](adr/0058-terrain-and-water-3d-tiles.md),
[rendering](rendering.md#3d-tiles-terrain-and-water)). A region tile's drape is a constant 0.25 m per texel (1024 px) KTX2 picture whatever `PixelScale` is ([ADR 0067](adr/0067-constant-quarter-metre-region-drape-stored-as-jpeg.md)); a parent's drape follows `PixelScale`, and `HighestZoomLevel` sets the tree depth. A region tile is about 0.1 to 0.7 MB. With it `false` no 3D work is done and an existing `3d/` folder is left
as it is; delete it to remove the output. A `3d` that is a symbolic link or not a directory is the operator's: 3D output is skipped with a warning.

`Tiles3D.RetainHours` (default `24`, 1..720) is how long a superseded 3D content file stays on disk after `3d/tileset.json` stopped naming it.
A viewer that reloads `tileset.json` at least once per that many hours never meets a missing file. The clock is kept in memory and restarts
when the process starts, so nothing is removed sooner than that after a start. A cache or CDN in front should serve `3d/tileset.json` with a
max-age (or revalidation) well below it; the `.glb` files may be served as immutable with a long max-age, because their names change with
their content. The cost is disk: roughly one region tile plus its ancestor chain per region edit within the period.

`Server.EnvironmentRenderDelaySeconds` (0..86400, server mode) is the fixed window after which
an `Environment`-only change notification re-renders its region; further such notifications in
the window join it, and 0 renders immediately. See [HTTP API](http-api.md#change-categories-and-published-rules)
and [ADR 0037](adr/0037-delayed-environment-renders.md).
