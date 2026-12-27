# 0019. Specify the TOML transition and committed-coordinate refresh policy

- Status: Accepted
- Date: 2026-11-14
- Recorded: 2026-11-14
- Kind: Modernization
- Implementation: typed readers, conversion, executable and MySQL/image tests
- Supersedes: None; specifies mechanisms left open in 0013, preserving 0011/0018
- Superseded by: [0100](0100-draw-only-the-regions-that-changed.md), in part: neighbours of old and new coordinates are compared with what they were drawn from, and drawn only if they changed
- Partly superseded by: [0061](0061-skip-members-with-unknown-positions.md), only "Unknown member coordinates stop output changes until lookup data is available" (Decision) and "Unknown-coordinate grids require restoring lookup data" (Consequences): a member with an unknown position is now skipped and cleanup is withheld

## Context

Earlier records provide rendering, authoritative discovery and a serialized host.
Nini still reaches renderers/the DAL, CLI precedence is opaque, logging depends on
exe.config and refresh loses old coordinates. Reusing raw ancestor images retains
vacated quadrants after moves/removals. A successful new discovery followed by a
failed render must not lose the last rendered coordinate needed by the next retry.

## Decision

Use a small Configuration assembly of application-owned typed section options.
The TOML parser is Tomlyn **2.11.1**, BSD-2-Clause, verified against official NuGet
nuspec and upstream source at execution. The package has dependency-free net10.0
and net8.0 assets; net10.0 is selected on net11.0. This is a deliberate compatible
pin, not an assertion that every future release is appropriate. Consumers receive
options directly; a narrow loader binds known properties and rejects unknown keys.
No Nini facade, simulator dependency or plugin discovery is introduced.

Precedence: defaults, file, ANAX__Section__Key environment, CLI. Preserve --inifile,
--logconfig, -p and --ServerMode aliases for one transition release. Modern options,
file selection, all-CWD relative path semantics and conversion are specified in
[operator notes](../configuration-and-lifecycle.md). Conversion creates
new private files, serializes effective settings and preserves comments at the top.
An isolated INI reader remains, without a Nini dependency. Broken/duplicate/unknown
settings fail with sanitized source diagnostics. Default blank asset storage is
disabled; missing nonblank storage is rejected rather than implicitly created.
Output creation/writeability is deliberate. Logging uses an explicit file under
AppContext.BaseDirectory by default; never log the full command line.

Retain ADR 0018's serialized owner and server output lease. Install cancellation
before startup work, cancel accepted work immediately, drain before disposal and
bound listener StopAsync to 30 seconds after worker drain. Synchronous native/disk
calls must finish before their resources/lease are released; no unsafe abandon-write
timeout is introduced. Probes use one shared four-slot gate, a five-second timeout
and caller cancellation. Exit codes are 0 success, 1 operational failure, 2 invalid
configuration/competing lease, 130 cancellation. Dispose WHIP connectors after
cache drain. Telemetry retirement is separate in [0020](0020-retire-legacy-telemetry.md).

Use a coordinator with committed coordinate/online state distinct from the latest
published DB snapshot, retaining pending old/intermediate coordinates through failed
updates. Refresh discovery for every category; reread affected terrain/prims before
writing. New/moved/removed members and neighbors of old/new coordinates are redrawn
because adjacent prim bounds may cross borders. Recompose only the union of affected
ancestors, bottom-up, from all live children and ocean; no stale parent raw quadrant is
inherited. Current lossless child caches avoid JPEG generation loss in unchanged
siblings; missing/corrupt child caches fall back to public images. Initial batch/server rendering rebuilds zooms from scratch. Offline
membership survives; ignore retains a tile or writes ocean if none exists. Unknown
member coordinates stop output changes until lookup data is available.

Only successful authoritative discovery and successful render/zoom completion lead
to cleanup under the DAL lease. Match owned public filename/extension, UUID lookups
and selected raw PNG schema/scale, escape all format literals and use portable
filenames. Unknown notifications and partial failures do not delete good output.
No multi-file transaction is promised; retries converge after partial replacement.

## Consequences

INI compatibility has a bounded transition cost. Existing working-directory paths
survive conversion, but malformed legacy configs that Nini silently tolerated now
need correction. Old configurations with implicit localStorage must explicitly
select an existing folder. Unknown-coordinate grids require restoring lookup data.
Correct moved ancestors cost extra neighboring renders and child-image reads; they
do not require recomposing unrelated ancestors. Atomic files plus retry coordinates
protect failure recovery without copying the whole output tree for each request.

## Evidence

- [Official nuspec](https://api.nuget.org/v3-flatcontainer/tomlyn/2.11.1/tomlyn.nuspec),
  repository commit aad5eb369cf6790d7dbf493aa7dd191b4dbd876b and
  [serialization API](https://xoofx.github.io/Tomlyn/docs/serialization/).
- [Typed options/loader](../../Source/Configuration/ConfigurationLoader.cs),
  [validation](../../Source/Anaximander/ConfigurationValidation.cs),
  [coordinator](../../Source/Anaximander/MapUpdateCoordinator.cs),
  [ancestor composition](../../Source/Anaximander/TileZooming/SuperTileGenerator.cs).
- [Configuration tests](../../Source/UnitTests/Configuration/ConfigurationTests.cs),
  [notification process tests](../../Source/UnitTests/Database/NotificationProcessTests.cs),
  [failed-move recovery](../../Source/UnitTests/Database/UpdateFailureTests.cs),
  [active shutdown](../../Source/UnitTests/Database/ProcessSmokeTests.cs),
  [bounded probes](../../Source/UnitTests/Database/ProbeTests.cs).
- Actual WHIP transport integration and release packaging remain to be done;
  copied library provenance remains ADR 0009's verified snapshot.

### Service-boundary evidence (2026-11-14)

[0021](0021-isolated-service-integration.md) supplies the deferred real WHIP and
published-process checks. TOML-configured batch/server processes run with no
source or legacy-bin mount against disposable MySQL and the source-pinned C++
server. Missing assets recover under the same ID; corrupt assets use documented
fallbacks; outages/delayed replies preserve complete images and retries recover.
Every notification category, movement/removal/empty membership, concurrent
convergence, atomic readability and in-flight WHIP shutdown are exercised. This
adds evidence without changing the accepted refresh/ownership decisions.
