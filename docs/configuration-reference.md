# Configuration defaults

Generated from Source/Configuration/AppConfiguration.cs. TOML sample values may intentionally override these defaults.
See [binding, validation, aliases and precedence](configuration-and-lifecycle.md). Upstreams.NAME uses UpstreamOptions; unsupported Cloud Files is rejected.

| Section | Key | Type | Default |
| --- | --- | --- | --- |
| Startup | ServerMode | bool | `false` |
| Startup | MaxParallelism | int | `-1` |
| Startup | LogConfig | string | `""` |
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
| Upstreams.NAME | Type | string | `"WHIP"` |
| Upstreams.NAME | Host | string | `""` |
| Upstreams.NAME | Port | int | `32700` |
| Upstreams.NAME | Password | string | `"changeme"` |
| Upstreams.NAME | Username | string | `""` |
| Upstreams.NAME | APIKey | string | `""` |
| Upstreams.NAME | UseInternalURL | bool | `true` |
| Upstreams.NAME | DefaultRegion | string | `""` |
| Upstreams.NAME | ContainerPrefix | string | `""` |

`Environment.Enabled` controls region environments (EEP); see
[region environments](configuration-and-lifecycle.md#region-environments). With it on every region is lit and shadowed,
the default environment included ([ADR 0043](adr/0043-light-and-shadow-every-region.md)); with it off tiles are as
`MapTileInfo` describes. It takes `true`, `false` or the string `"auto"` (any case), and its default, also an absent
key, is `"auto"`: on when the grid is set up for EEP, that is when at least one region database the current regions use has
Halcyon's `region_environment` table, off otherwise ([ADR 0048](adr/0048-environment-auto-detects-eep.md)). An explicit
`true` or `false` is never probed. Other values are rejected. The environment variable and command line forms
(`ANAX__Environment__Enabled=auto`, `--Environment.Enabled=false`) take the same three values, and the boolean aliases for the two booleans.

`Server.EnvironmentRenderDelaySeconds` (0..86400, server mode) is the fixed window after which
an `Environment`-only change notification re-renders its region; further such notifications in
the window join it, and 0 renders immediately. See [HTTP API](http-api.md#change-categories-and-published-rules)
and [ADR 0037](adr/0037-delayed-environment-renders.md).
