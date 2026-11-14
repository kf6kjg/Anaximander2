# 0013. Use application-owned TOML configuration and cooperative lifecycle

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Partial — render and Kestrel cancellation/draining plus output lease wired; TOML, complete refresh transitions and reporter lifecycle remain
- Supersedes: None; batch/server boundary in 0001 is retained
- Superseded by: None

## Context

Configuration and lifetime are currently tied to Nini, legacy executable paths,
a global named wait handle and Environment.Exit. Notifications incompletely
refresh region discovery. Terrain/prim getters do issue SQL during rendering;
commented handler calls alone do not establish stale-data behavior for all redraws.

## Decision

Use a small Anaximander-owned typed configuration for startup, DB, server,
folders, tile/zoom/default rendering and asset upstreams, parsed from TOML with
a maintained library. Do not reproduce Nini's whole API or depend on Halcyon.Framework.
Precedence is defaults, file, environment, CLI. Preserve useful CLI forms,
including `--inifile`, log config, `-p` and ServerMode, as transition aliases.

Provide an explicit non-overwriting INI-to-TOML conversion command and isolated
legacy INI reading for one transition release, with a concise migration notice.
Preserve effective settings, bool aliases, paths and upstream grouping; retain
comments where feasible and report malformed input with locations. Select parser,
environment naming and precise path-base behavior after checking actual inputs;
those details remain Proposed. Do not import Halcyon's entire config surface or
its historical permanent-compatibility framing.

Validate configuration before work, including keys, dimensions, zoom, parallelism,
ports/output and provider availability. Blank DatabaseFolderPath disables storage;
a missing nonblank directory must be explicitly created or rejected, never logged
as disabled while used. The create-versus-reject choice remains Proposed.

Use cooperative cancellation and awaited host lifetime. Batch renders then returns;
server mode retains a portable single-instance lock scoped to its output directory.
SIGINT/SIGTERM stop intake, drain/cancel to a documented deadline and dispose
resources. Use AppContext.BaseDirectory and explicit log configuration paths.
Exact lock/drain mechanism and exit-code mapping remain Proposed pending tests.

For every notification, refresh the relevant authoritative data before drawing,
including membership, moves, new regions and stop state. Regenerate affected old
and new ancestors while preserving neighbors; stop does not mean deletion. Couple
cleanup to [0011](0011-database-compatibility-and-authoritative-snapshots.md) and
the [bounded scheduler](0012-kestrel-http-contract-and-bounded-updates.md).
Restrict deletion to owned output and escape configured filename literals.

## Consequences

Operators get a conversion path and explicit precedence at the cost of temporarily
maintaining two readers. Configuration errors surface before maps are changed.
Portable shutdown requires actual ownership of host, assets, images and updates.
The full state transition must be proved with changed database rows and neighbor
images, not inferred from redraw callbacks. Telemetry fate remains Proposed in
[0016](0016-telemetry-retention-or-retirement.md).

## Evidence

- [Sample INI](../../Source/Anaximander/Anaximander.sample.ini),
  [startup/handlers/config](../../Source/Anaximander/Program.cs),
  [render-time SQL reads](../../Source/DataReader/Entities/Region.cs), at `cb1b245`.
- Halcyon [TOML decision](../../../halcyon/docs/adr/0016-toml-configuration.md) is a
  design reference, not a completed Anaximander parser. Its compatibility framing
  was superseded by [0018](../../../halcyon/docs/adr/0018-migration-path-for-myworld-grids.md).
- Pending evidence: INI/TOML effective-value equivalence, parser metadata,
  precedence/path tests, second-instance/shutdown checks and each notification's
  real DB/output effects, including failed reads and moved/offline regions.

### Rendering prerequisite recorded 2026-11-13 (brief 04)

Main returns through render/cache disposal rather than forced successful exit.
Render/update/write scopes check a shared cancellation token and drain before
native-resource release. This implements the imaging ownership prerequisite,
not this entire decision. Named IPC wait handles, Nini/TOML, real host lifecycle,
refresh correctness and portable reporter invocation remain for 07 (hosting also
requires 06). Cache cancellation tests do not claim an executed server shutdown.


### Hosting prerequisite recorded 2026-11-13 (brief 06)

Named IPC and delegate BeginInvoke/EndInvoke are removed. Main awaits the host,
cancellation, update worker and cache, holding an output-scoped portable file
lease through disposal. [0018](0018-update-queue-and-output-lease.md) specifies
the implemented mechanism. Contract tests prove host ownership and exclusive
lease acquisition; process-level startup checks follow at the 03 final checkpoint.
Authoritative discovery now refreshes before notification rendering, but complete
old/new ancestor and removal transitions, TOML precedence and reporter invocation
still require 07. No configuration migration or telemetry retirement is implied.


### Process evidence recorded 2026-11-13 (brief 03 final checkpoint)

The published process now passes batch/server startup from a disposable
directory, explicit INI/log CLI aliases, exclusive competing-process exit 2,
SIGTERM and SIGINT cancellation exit 130 and subsequent restart. These checks
exercise actual composition and release of the output lease. They include one
real terrain DB change and completed notification; they do not prove the full
move/removal/offline transition matrix above. The portable nini-core package
replaces Framework-only Trove.Nini without changing INI configuration semantics;
TOML conversion/precedence and final exit-code policy still belong to 07.
