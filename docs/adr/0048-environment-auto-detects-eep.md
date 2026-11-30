# 0048. Let `[Environment] Enabled` follow the grid's EEP schema

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `AutoBool` and `EnvironmentOptions.Enabled` (Configuration), `EnvironmentSchema` and `EnvironmentSwitch` (DataReader), `RDBMap.ProbeEnvironmentSchemaAsync`, wiring in `Program`, `MapUpdateCoordinator`, `EnvironmentRenderScheduler`, `TileGenerator` and `OBBRenderer` (Brief 03 branch, owner instruction 2026-11-29); container-free unit tests, real-MySQL tests on the disposable fixtures including the executable's log line, and one read-only run against the 13-region development grid; not run against an operator grid, and the re-probe at a membership refresh is covered by unit tests with a fake probe but not by a live server process
- Supersedes: None; replaces only the default value of `[Environment] Enabled` stated in [0033](0033-region-environment-frame-and-water.md) ("default false"), [0037](0037-delayed-environment-renders.md) (the disabled setting's gate keeps its meaning, with the resolved value) and [0043](0043-light-and-shadow-every-region.md) ("its default stays `false`"; the owner's question there is answered). Everything else in those records stands
- Superseded by: None

## Context

`[Environment] Enabled` was a plain boolean that defaulted to `false` ([0033](0033-region-environment-frame-and-water.md)); [0043](0043-light-and-shadow-every-region.md)
kept it, and noted that whether it should now default to `true` was the owner's call. The owner decided (2026-11-29): "Set Environment Enabled to
default true if the grid is set up for EEP, default false if not."

Observed: EEP's storage is Halcyon's `region_environment` table, created by region database upgrades 2 and 3 (0002 and 0003 in Halcyon,
[0033](0033-region-environment-frame-and-water.md), `EnvironmentRow`). It lives in the **region** databases reached through
`RDBConnectionStringPartial`/`RdbHosts`, not in the core database. A region database without it already behaves as the default environment with one
warning per region. The database account is SELECT-only.

## Decision

**Tri-state.** `[Environment] Enabled` is `true`, `false` or `"auto"` (any case, as a string), and the default, also an absent key or section,
is `"auto"`. The typed setting is `AutoBool`, whose `default` is auto and which converts implicitly from `bool`. The TOML file takes the native booleans or
the string `auto`; the `ANAX__Environment__Enabled` variable and `--Environment.Enabled` take `true`, `false`, `auto` and the existing boolean aliases.
Any other value is rejected with the standard sanitized message, which names the setting and its place and never echoes the value: `invalid value for
Enabled; expected true, false or "auto".`. The legacy INI has no such key, so conversion is unchanged; an INI that names it loads through the same setter.

**Explicit values win.** `true` and `false` behave exactly as before and are never probed.

**Auto resolves at grid level.** Auto is on if and only if **at least one** distinct region database that the current members use has the
`region_environment` table. On a mixed grid, where some databases ran upgrade 2 and some did not, it is on: that matches what a missing table already
means per region (the default environment, one warning), so the renderer degrades region by region instead of the whole grid losing EEP because one
database is old. A grid with no members has nothing to ask and stays off, without a warning.

**The probe.** `EnvironmentSchema` runs `SELECT 1 FROM region_environment LIMIT 0` on each distinct endpoint (server, port, schema) among the
members' routes, using the renderer's own routes and no new connection options; it reads no row and writes nothing. Error 1146 is absent. Every
other error is a failure, including a missing SELECT grant (1142). `information_schema` was rejected on purpose: it lists only the objects the account
holds a privilege on, so a table the account cannot read would look absent and read as "no EEP"; asking the table itself needs only the privilege the
environment read needs anyway, no new grant. Each endpoint is asked under the database command timeout and the caller's cancellation; endpoints are
asked in a fixed order and the probe stops at the first that has the table. A table found is remembered per endpoint while a current member uses it; one not
found, or an endpoint that failed, is asked again at the next probe.

**Failure.** If no endpoint has the table and at least one could not be asked, auto is **false for this run**, and one warning names the sanitized cause (an
error code or "did not answer within N s", never a connection string, a host or a driver message), repeated only when the cause changes. In server mode the
question is asked again at every membership refresh (`MapUpdateCoordinator`, after the refresh and before rendering) and when an `Environment` notification
arrives while auto is still off, so a database that comes back, or one upgraded while the server runs, turns it on without a restart; the change is logged.
A batch run resolves once, at startup, after membership discovery and before any tile is rendered. Tiles already written are not redrawn when the value
changes; they take the new picture when their region next renders.

**One resolved value.** `EnvironmentSwitch` holds the boolean. `OBBRenderer` and `EnvironmentRenderScheduler` read it and neither probes. Without a switch (tests,
a renderer built from a configuration alone) an explicit value is used and auto is off, never probed. Startup logs one info line with the value and why:
`[Environment] Enabled resolved to true (auto: region database has region_environment).`, `... false (auto: no EEP schema found).`, or `... (explicit).`; with
no answer it says `auto: could not probe the region databases, so not enabled for now`.

## Consequences

An operator on an EEP grid gets lit and shadowed tiles without setting anything, and one on a grid that never ran the upgrades keeps the flat picture with
no extra read per render. **A deployment that left the key out and whose region databases have the table now renders with environments after upgrading;**
that is the intended change and `Enabled = false` restores the old behaviour. The grid-level rule means a mixed grid renders environments, and an
operator who wants flat tiles there sets `false`. Auto adds one small query per distinct region database at startup and, in server mode, per refresh while no
table has been found (nothing while one has), on top of the `SELECT 1` the refresh already runs per route. An outage at startup makes a batch run flat for that run,
by design, with a warning; an operator who needs certainty sets `true` or `false`. The probe finds the table, not that upgrade 3's column or any rows exist; the
existing per-region warnings still cover a missing `script_overrides` column. Alternatives rejected: `information_schema` (privilege-dependent), requiring every
database to have the table (one old database would switch EEP off for a grid whose other regions have it), probing in the renderer or the scheduler (several
answers for one setting), and failing startup when the probe cannot answer (a render of flat tiles is the safe degradation, and the explicit values remain).

## Evidence

- Source: [AutoBool](../../Source/Configuration/AutoBool.cs), [loader](../../Source/Configuration/ConfigurationLoader.cs),
  [EnvironmentSchema and EnvironmentSwitch](../../Source/DataReader/EnvironmentSchema.cs), [RDBMap](../../Source/DataReader/RDBMap.cs),
  [Program](../../Source/Anaximander/Program.cs), [MapUpdateCoordinator](../../Source/Anaximander/MapUpdateCoordinator.cs),
  [EnvironmentRenderScheduler](../../Source/Anaximander/EnvironmentRenderScheduler.cs), [OBBRenderer](../../Source/Anaximander/Renderers/OBBRenderer/OBBRenderer.cs).
- Tests: [setting, parsing, overrides, conversion](../../Source/UnitTests/Configuration/EnvironmentEnabledSettingTests.cs) (true, false, `auto` in any case; rejection of other
  values; environment and command-line forms; the sample; INI conversion); [resolution with a fake probe](../../Source/UnitTests/Environment/EnvironmentSwitchTests.cs)
  (explicit values do not probe, auto with the table, without it, with an error, mixed endpoints, distinct endpoints, caching, cancellation and deadline, and that the renderer and scheduler follow the
  resolved value); [real MySQL](../../Source/UnitTests/Database/EnvironmentSchemaTests.cs) on the disposable fixtures with the real `region-environment.sql` (mixed local and
  remote databases, an account with only the table's SELECT, an account with no grant on it where `information_schema` would have said absent, an unreachable database with a
  sanitized message, cancellation, no writes) and the executable's log line for an absent key, `"auto"`, and explicit values, with and without the table.
- Development grid, read-only, 13 regions, 512 px JPEG, Release: with the key absent the log said `resolved to true (auto: region database has region_environment)` and every tile
  (46 files, all zoom levels) was byte-identical to a run with `Enabled = true` on the same build; `Enabled = false` produced different tiles in 45 of them, as ADR 0043 describes.
  The false branch was run through the executable against a disposable MySQL without the table: `resolved to false (auto: no EEP schema found)`.
- Not verified: an operator grid, a live server process across a membership refresh, a mixed-version production grid.
