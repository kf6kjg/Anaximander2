# Modernization baseline

Recorded 2026-11-13 on `modernize/dotnet11`, starting HEAD
`bd516e937fbde82e9297f1774b797891a9af462a`; application source base
`cb1b24541fe9557a32b47adc12b7855b0b630e11` (the commits between add ADRs).
Initial status: only pre-existing untracked `.vscode/`. Local bin, INI,
assets/maps/caches and the separate Halcyon working tree were left untouched.

## Evidence boundary

**Executed:** mise .NET SDK info, an isolated legacy build attempt, synthetic
fixture generation and independent fixture/codec validation. **Source-derived:**
all application behavior described below. No application executable, DB query,
HTTP listener, legacy render or image backend comparison ran. No existing `bin/`
executable is offered as checkout evidence. [Inventory](inventory.md) lists all
six projects, every compiled file, project/assembly references, content and
package declarations. A manifest/reference is not proof of runtime use.

## CLI, defaults and process

Source: [Program.cs](../../Source/Anaximander/Program.cs),
[Constants.cs](../../Source/Anaximander/Constants.cs),
[tracked source template](../../Source/Anaximander/Anaximander.sample.ini).
`Anaximander.ini` is ignored local configuration, not a distribution template.
The legacy project declares both INI names; the sample is the tracked source.

Nini registers `inifile`, `logconfig`, `MaxParallelism` (alias `p`) and `ServerMode`
in Startup. The sample documents `-p=X`; exact Nini parsing/precedence has not
been executed. INI defaults to `Anaximander.ini`, searched at the supplied/CWD
path then relative to executable location; failures log and continue.
Log config defaults to executable config. Boolean aliases include On/Off,
True/False, Yes/No. Working culture is set to en-US. Relative output paths are
relative to working directory; default local asset store is `localStorage` and
must already exist. Asset servers use comma-separated serial groups with
ampersand-separated parallel servers (legacy WHIP and Cloud Files).

Defaults: batch mode (`ServerMode=false`), MaxParallelism=-1, OBB renderer,
JPEG, 256 pixels/side, highest zoom 8, map folder `./maptiles`, blue ocean
(0,0,255), cyan beach (0,255,255), no overlays. Unknown renderer names fall back
to OBB; the sample's MonoGame option does not establish an implementation.
Application server defaults are HTTP localhost:6473; RestAPI.StartHost's own
optional SSL argument defaults true, but Program passes its explicit setting.

Both modes initialize assets and DB discovery, write ocean, render regions,
preload zoom tree, remove dead outputs and compose zooms. Server mode then starts
the notification host and waits on a named EventWaitHandle; Ctrl-C sets it.
Normal completion forcibly calls Environment.Exit(0). Source return codes:
1 for caught discovery DatabaseException, 2 for an already existing server handle;
unhandled exception handler can exit 1. Per-region render errors are caught and
logged, so exit 0 does not prove all tiles rendered. Other startup exceptions
have no uniform documented CLI result. None of these exit paths were executed.

## Tiles, coordinates and persisted lookup

Source: [writer](../../Source/Anaximander/FileIO/TileImageWriter.cs),
[zoom composition](../../Source/Anaximander/TileZooming/SuperTileGenerator.cs),
[terrain/OBB](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).
Default public name is `map-{Z}-{X}-{Y}-objects.jpg` (PNG selectable), with
`ocean.jpg` as fallback. Z=1 is a region; Z spans 2^(Z-1) regions per axis.
Origins align down using shifts; e.g. base (1001,1001) has Z=2 origin
(1000,1000), Z=3 origin (1000,1000). Grid Y increases north; image Y increases
down. Northern child tiles go above southern ones. Terrain writes row 255-y at
256 pixels; prim vertex projection uses height minus scaled Y (edge convention
is not identical to terrain). Preserve and test these details in the backend port.

Zoom composition assembles four tile-size children into a double-size image,
then reduces it to public tile size. In server mode, `raw/{Z}-{X}-{Y}.tiff`
preserves full-resolution intermediate state for partial regeneration; untouched
quadrants must survive. TIFF migration remains a separate proposed decision.
At base zoom, `by_uuid/<guid>` contains plain `X,Y` coordinates, for UUID lookup
and offline recovery. Removed estate membership drives cleanup; being offline
alone is not removal. Atomic writes and safe authoritative cleanup are not proven.

## Region states and geometry

Source: Program.UpdateRegionTile and DataReader.Entities.
Online + default `CrashedRegion=IGNORE` bypasses the live accessibility probe and
renders persisted data. Here IGNORE means ignore the crashed-state override,
not skip all rendering. With IMAGE/COLOR, an inaccessible online region gets the
configured substitute. Default `OfflineRegion=IGNORE` skips rendering. Offline
IMAGE/COLOR needs a readable `by_uuid` coordinate record; missing/unreadable
lookup skips the tile; malformed coordinates can be logged as a region error.
Default colors are black and image names `./images/offline.jpg`/`crashed.jpg`.
These files' existence in operator storage is not assumed.

Terrain is 256×256 little-endian BinaryReader doubles, x outer/y inner. Settings
supply water/elevation/texture IDs separately. Interior sampling is bilinear.
The final row/column branches multiply by the remaining fractional weights,
which can attenuate fractional edge samples; this is a source observation to
characterize during the port, not an approved mathematical requirement.
Child world position is group position + local position rotated by root rotation;
world rotation is root × local. Root/childless position uses group position.
OBB is an approximation, with SQL/render filtering and adjacent-region prims.
The synthetic linked box records a numeric oracle, not a captured scene render.

## HTTP contract and known defects

Source: [RestAPI](../../Source/RestApi/RestAPI.cs), models, bootstrapper,
Program.MapRulesDelegate/CheckAPIKeyDelegate/UpdateRegionDelegate and the five
legacy AuthenticationTests (fixed port 6473, NUnit/RestSharp; unexecuted).

| Request | Source-derived behavior / intended contract |
| --- | --- |
| GET /test | Unauthenticated `OK`, intended 200 |
| GET /maprules | Global rules; missing UUID dispatch is defective/uncertain |
| GET /maprules/{uuid} | Rules for UUID, no authentication check; 502 if delegate missing |
| POST /updateregion/{uuid} | Raw Authorization header, body-only ChangeInfo binding; 403 if denied, 502 if delegates absent, 204 after delegate completes |

JSON uses camel-case model properties and string enums. Change body example:
`{"changes":["TerrainElevation","Prim"]}`. Rules contain info.pushNotifyUri,
info.pushNotifyEvents, nullable filters, offRegionPrims=All. Program advertises
ValidatedPrimDBUpdate and TerrainUpdate but leaves the filters unpopulated.
[Protocol examples](../../tests/fixtures/baseline/protocol.json) are derived,
including illustrative null fields/URI spelling; they are not captured bytes.
Unhandled errors map to 500 JSON with the fixed error text in that fixture.
Malformed UUID/body behavior needs actual host tests; no status is invented here.

Known defects/unfinished behavior, not contracts to perpetuate:

- Host startup reads domain and port from `UseSSL`, unlike advertised rules
  which read Domain/Port. Configured binding can fail or differ from advertisement.
- Delegate BeginInvoke/EndInvoke does not port to modern .NET. The global route
  passes an absent dynamic UUID rather than explicitly Guid.Empty; the existing
  test's null UUID expectation conflicts with the Guid delegate signature.
- Sample claims an empty/whitespace API key list permits all. Actual checker
  uses trimmed split entries plus Contains, with `?? true` for absent Server
  section. Missing/null/empty Authorization and absent/empty section therefore
  differ. Failed keys are logged. Secure default policy requires deliberate tests.
- Notification new-region creation and RegionStart logic are commented out;
  membership/location refresh is unfinished. Terrain/prim explicit refresh calls
  are also commented out, but Region.GetTerrain/GetPrims do DB reads when
  rendering. Do not infer all redraws use stale terrain/prims from those comments.
- RegionStop redraw does not itself refresh discovery state. There is no bounded
  update scheduler or cooperative drain/shutdown. Updates synchronously wait for
  delegate completion before returning 204; acceptance-only queuing is a change.
- Removal SQL selects `regionID` but orders/reads `region_id`; real schema proof
  is pending. Partial query failure versus authoritative absence is not proven safe.
- Decoded texture cache is unbounded; misses are intentionally not cached.
  The 60-second wait follows callback registration and cannot bound blocking
  registration in the modern Chattel API.

## Toolchain and legacy attempt

[mise.toml](../../mise.toml) pins 11.0.100, matching the read-only inspection of
Halcyon's current mise pin. Checked Microsoft's official
[11.0 metadata](https://builds.dotnet.microsoft.com/dotnet/release-metadata/11.0/releases.json)
on 2026-11-13: SDK 11.0.100, release 2026-11-10. `mise trust mise.toml` then
`mise exec -- dotnet --info` succeeded: SDK 11.0.100, MSBuild 18.12.2,
Microsoft.NETCore.App/Microsoft.AspNetCore.App 11.0.0, linux-x64, telemetry opt-out
1 and no-logo 1. SDK was already installed via mise; no legacy stack installed.
No build/test mise tasks exist until their modern commands exist. Docker is a
later MySQL/WHIP integration prerequisite, not a unit-test installation step.

Used `git archive HEAD` extracted into `/tmp/anax-legacy-57qhdpws` (tracked files
only, no local config/assets). Attempted `msbuild Source/Anaximander.sln
/p:Configuration=Debug /p:OutputPath=/tmp/anax-legacy-57qhdpws/output` there:
executable missing; `mono --version` also missing. Fallback from repo root:

```sh
mise exec -- dotnet build /tmp/anax-legacy-57qhdpws/Source/Anaximander.sln \
  --no-restore -p:OutputPath=/tmp/anax-legacy-57qhdpws/output/ \
  -p:BaseIntermediateOutputPath=/tmp/anax-legacy-57qhdpws/obj/
```

Failed exit 1 with MSB3644 for all six projects: .NET Framework v4.7 reference
assemblies unavailable. An initial attempt omitted the trailing slash on obj,
failed validation, then was corrected as above. No package restore was attempted
because the required runtime/reference stack was unavailable. No old rendering
ran; a legacy stack install is not required to move forward.

## Fixture foundation and next verification

[Synthetic fixtures and provenance](../../tests/fixtures/baseline/README.md)
include asymmetric persisted terrain, rotated linked prim geometry, distinguishable
quadrants, RGBA overlay, JPEG/lossless JPEG 2000 and HTTP examples.
`python3 scripts/verify-baseline-fixtures.py` runs six independent fixture checks,
including measured Pillow decodes. These checks validate the inputs/oracles only.
This stage supplies fixtures for the existing NUnit project’s conversion while
the legacy solution remains unchanged. Convert/extend that project with
production behavior tests once
real modern components can consume the fixtures. MySQL/WHIP require Integration
classification and disposable services. Pixel/host/DB tests, builds and release
smoke evidence remain outstanding; they are not implied by a baseline completion.
