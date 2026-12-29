# Setting reference

For operators: every setting, with its values, its default and what it does. [Configuration and
lifecycle](configuration-and-lifecycle.md) explains where settings go, how to override one, and how paths work. The
[sample file](../Source/Anaximander/Anaximander.sample.toml) shows every setting in place; a few of its values are examples, not defaults.

The headings below are the tables of the TOML file: `Port` under [Server](#server) is `Port = 6473` below a `[Server]` line.
The program refuses a setting it does not know and a value outside the range given here. Text values that are choices, such as `"partial"`, may be written in any case.

Most grids need to set only the connection strings, the output folder and an asset server.

## Startup

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `ServerMode` | true, false | `false` | False draws the map once and exits. True keeps running and draws on [notification](http-api.md) |
| `MaxParallelism` | -1, or 1 and up | `-1` | How much is drawn at the same time. -1 uses every processor; a smaller number leaves room for other programs |
| `LogConfig` | path | `""` | A log4net file to use in place of the one supplied. See [logging](configuration-and-lifecycle.md#logging) |
| `Update` | `"partial"`, `"full"` | `"partial"` | `"full"` draws every region at this start. See [partial updates](configuration-and-lifecycle.md#partial-updates) |
| `ScriptedRedrawThreshold` | 0 to 100 | `0.1` | How much of a region, in percent, scripted objects have to change before that alone draws it again |

## Database

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `MasterDatabaseConnectionString` | connection string | `""` | The grid's core database. **Required** |
| `RDBConnectionStringPartial` | connection string without a server | `""` | Schema and account for the region databases. The server comes from the grid's own routing. See [database compatibility](database-compatibility.md) |
| `CommandTimeoutSeconds` | 1 to 3600 | `30` | The longest one query may take |

Connection strings are those of [MySqlConnector](https://mysqlconnector.net/connection-options/). An account that may only read is enough.

## Server

Used in server mode only. See the [HTTP API](http-api.md).

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `APIKeys` | keys, separated by commas | `""` | The keys that callers may present. Server mode needs at least one |
| `ListenAddress` | an IP address or `localhost` | `""` | Where the server listens. Blank uses `Domain`, which then has to be an address or `localhost` too |
| `Port` | 0 to 65535 | `6473` | The port. 0 takes any free one and logs it |
| `Domain` | host name | `"localhost"` | The name in the address that the server gives out for itself |
| `AdvertisedBaseUri` | http or https address | `""` | The full address to give out instead, for use behind a proxy |
| `UseSSL` | true, false | `false` | Serve HTTPS. Needs a certificate |
| `CertificatePath` | path | `""` | The certificate with its key, a PFX file |
| `CertificatePassword` | text | `""` | The password of that file, if it has one |
| `UpdateQueueCapacity` | 1 and up | `32` | How many updates may wait. Beyond that, callers get 429 |
| `MaxRequestBodyBytes` | 1 and up | `16384` | The largest request accepted. Beyond that, callers get 413 |
| `EnvironmentRenderDelaySeconds` | 0 to 86400 | `600` | How long to collect changes that are only to an environment before drawing the region. 0 draws at once. See [ADR 0037](adr/0037-delayed-environment-renders.md) |

## Folders

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `MapTilePath` | path | `"./maptiles"` | Where the map is written. Created if needed. See [output files](configuration-and-lifecycle.md#output-files) |
| `ProcessedDataPath` | path | `""` | A private folder that makes restarts faster. Blank turns it off. See [private processed data](configuration-and-lifecycle.md#private-processed-data) |

## MapTileInfo

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `PixelScale` | even, 2 to 4096 | `256` | The width and height of a tile in pixels. A region is 256 m wide, so 256 is 1 m a pixel and 1024 is 0.25 m |
| `ImageFormat` | `"JPEG"`, `"PNG"` | `"JPEG"` | The format of the tiles. Viewers ask for JPEG |
| `TileNameFormat` | file name with `{X}`, `{Y}` and `{Z}` once each | `"map-{Z}-{X}-{Y}-objects"` | The name of a tile, without its extension. Viewers ask for the default |
| `OceanTileName` | file name | `"ocean"` | The name of the ocean picture, without its extension |
| `RenderTimeoutSeconds` | 1 to 3600 | `120` | The longest a region may take to draw. Not used for drawing when `DetailCellSize` is a size |
| `DetailCellSize` | `"auto"`, or 0.25, 0.5, 1, 2, 4 or 8 | `"auto"` | The size in meters of the smallest details in 3D. See [below](#detailcellsize) |
| `OceanColorRed`, `OceanColorGreen`, `OceanColorBlue` | 0 to 255 | `0`, `0`, `255` | The color of water (classic water) |
| `BeachColorRed`, `BeachColorGreen`, `BeachColorBlue` | 0 to 255 | `0`, `255`, `255` | The color of shallow water at a shore (classic water) |
| `OceanOverlay` | path | `""` | A picture to lay over the ocean tile (classic water) |
| `WaterOverlay` | path | `""` | A picture to lay over the water of regions (classic water) |

**Classic water** is the look with environments off. The settings marked so apply **only while
[`Environment.Enabled`](#environment) is false**, or `"auto"` came out as false. Otherwise the water follows each region's
environment, these settings are ignored, and the log names those that differ from their defaults
([ADR 0049](adr/0049-the-default-environment-follows-eep.md)).

### DetailCellSize

The 3D map builds objects from cells. This setting is the size of the smallest, in meters. Give a size as a number or as
text (`DetailCellSize = 0.5`), always with a decimal point. The log states the value at each start.

- **`auto`** uses 0.25 m, within a fixed budget for each region. In a crowded region the 3D objects get cells of 0.5 m or more, and may then not
  meet those of the next region exactly. The 2D tile leaves out some sculpts and meshes, and very large meshes are never drawn. The
  log names each case.
- **A size** gives every region exactly that size, however crowded it is, and each zoomed-out level twice the one below. Nothing is left out or made
  coarser to save effort, in 2D or 3D. Round prims and large pictures are drawn as finely as the size needs. The log names whatever cannot
  be drawn at that size.

| Size | For |
| --- | --- |
| `0.25` | The finest there is. It costs the most, see below |
| `0.5`, `1` | A quarter and a sixteenth of the picture data. What is thinner than a cell, such as a railing, is thickened to about one or merges with its neighbors |
| `2`, `4`, `8` | Building masses only. A prim smaller than a cell is drawn about a cell large |

**What `0.25` costs:**

- **Memory.** One crowded region needed 4.5 GiB, where `auto` needed 1.5 GiB. The program waits until a region's estimated need fits in three quarters of the
  memory available, also in a container with a limit, so large regions are done one at a time.
- **Regions that do not fit.** A region that needs more than three quarters of all the machine's memory (56 percent of a container's limit) is skipped in 3D,
  with a warning that gives the need and the limit. It keeps its 3D tile, or shows only ground and water if it had none with objects. It is tried again
  at its next update and at the next start. A coarser size or more memory brings it back.
- **Time.** Several times as long for a crowded region. `RenderTimeoutSeconds` then stops no drawing. It still limits the reads before a 3D tile is made, and
  stopping the program works at once as always.
- **Output.** Larger 3D files, and a 3D page that loads and draws more.

**What it does not change.** The 2D tile's resolution stays `PixelScale`. The ground of the 3D map always has 0.25 m detail, and paths, floors and
other surfaces within 0.25 m of the ground are painted into it
([ADR 0097](adr/0097-ground-hugging-surfaces-painted-into-the-ground.md)). Limits that guard against damaged or hostile assets stay.

**Changing it** draws all 2D tiles again, and the 3D tiles of almost every region with objects. The reasons for this setting are in
[ADR 0093](adr/0093-a-cell-size-instead-of-unlimited-detail.md).

## TileZooming

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `HighestZoomLevel` | 1 to 24 | `8` | How far out the map zooms. Level 1 is one tile for each region; each level up covers twice the width. It also sets the depth of the 3D map |

## DefaultTiles

What to show for regions that are [offline or crashed](configuration-and-lifecycle.md#offline-and-crashed-regions).

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `OfflineRegion` | `"ignore"`, `"image"`, `"color"` | `"ignore"` | Keep the last tile, show a picture, or show a color |
| `OfflineRegionImage` | path | `"./images/offline.jpg"` | The picture for `"image"`. It must exist then |
| `OfflineRegionRed`, `OfflineRegionGreen`, `OfflineRegionBlue` | 0 to 255 | `0`, `0`, `0` | The color for `"color"` |
| `CrashedRegion` | `"ignore"`, `"image"`, `"color"` | `"ignore"` | The same for a region that is registered but does not answer. With `"ignore"`, simulators are not asked |
| `CrashedRegionImage` | path | `"./images/crashed.jpg"` | The picture for `"image"`. It must exist then |
| `CrashedRegionRed`, `CrashedRegionGreen`, `CrashedRegionBlue` | 0 to 255 | `0`, `0`, `0` | The color for `"color"` |

## AssetsRead

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `Servers` | names of `[Upstreams.NAME]` tables | `""` | The asset servers, in order. See [asset servers](configuration-and-lifecycle.md#asset-servers). Blank uses none |
| `DatabaseFolderPath` | path to an existing folder | `""` | Where to keep a copy of each asset read, so that it is not fetched again. Blank keeps none |
| `ReadTimeoutSeconds` | 1 to 3600 | `60` | The longest to wait for one asset, decoding included |
| `ReadGroupTimeoutSeconds` | 1 to 3600 | `30` | The longest to wait for a group of servers asked at the same time |
| `MaxConcurrentTextureDecodes` | 1 and up | `4` | How many textures are decoded at the same time. Each can take up to about 250 MB of memory while it is |
| `DecodedColorCacheEntries` | 1 and up | `4096` | How many decoded textures are kept in memory, each in small sizes only |

## Environment

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `Enabled` | true, false, `"auto"` | `"auto"` | Draw each region by its environment (EEP): light, shadows, haze and water. `"auto"` turns it on when the grid stores environments |

[Region environments](configuration-and-lifecycle.md#region-environments) explains the choice.

With environments on, the empty places around your regions get ring tiles with rippled water, named like any other tile. The ring is one
tile wide. If it would need more than 2048 tiles it is left out, with a warning. There are no settings for it. With environments off, ring
tiles from earlier runs are removed ([ADR 0051](adr/0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)).

Water with ripples compresses poorly. A ring tile takes about 2.2 bytes a pixel as PNG (about 2 MB at `PixelScale = 1024`), and about an eighth of that as JPEG. For a
grid with much ocean, JPEG is the cheaper choice.

## Tiles3D

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `Enabled` | true, false | `true` | Write the 3D map to `3d/` in the output folder. False does no 3D work and leaves an existing folder as it is; delete that to remove the 3D map |
| `RetainHours` | 1 to 720 | `24` | How long a replaced 3D file stays, for pages that still use it |

The 3D map is a set of [3D Tiles](rendering.md#3d-tiles-terrain-and-water): `3d/tileset.json`, and `.glb` files with the ground, the water
and the objects of each region and each zoomed-out tile. A region's ground file is about 0.1 to 0.7 MB, and its objects come on top. Its ground picture is always
1024 pixels wide, whatever `PixelScale` is; those of zoomed-out tiles follow `PixelScale`.

**Caching.** A page that loads `tileset.json` again at least once every `RetainHours` never misses a file. So let caches in front of it keep `tileset.json` for
much less than that. The `.glb` files may be cached for long, since a changed one has a new name. The clock starts again when the program starts, so a
file may stay longer. The price is disk space: about one region tile and the zoomed-out tiles above it for each change in that time.

If `3d` is a symbolic link or not a folder, the program leaves it alone and writes no 3D map, with a warning.

## Upstreams.NAME

One table for each asset server, with a name of your choice. See [asset servers](configuration-and-lifecycle.md#asset-servers).

| Key | Values | Default | What it does |
| --- | --- | --- | --- |
| `Host` | host name or address | `""` | The WHIP server. Required if the table is used |
| `Port` | 1 to 65535 | `32700` | Its port |
| `Password` | text | `"changeme"` | Its password |
| `Type` | `"WHIP"` | `"WHIP"` | The kind of server. `"CF"` (Cloud Files) is accepted only in a table that is not used |

`Username`, `APIKey`, `UseInternalURL` (default `true`), `DefaultRegion` and `ContainerPrefix` belonged to Cloud Files. They are accepted so
that old configurations load, and do nothing.
