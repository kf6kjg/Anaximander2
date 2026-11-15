# 0023. Run local development with hot reload and watched runtime containers

- Status: Accepted
- Date: 2026-11-14
- Kind: Change
- Implementation: mise launchers, private run directories and Compose watch; execution evidence below
- Supersedes: None; extends 0008 and 0022 for development
- Superseded by: None

## Context and decision

Source builds and release containers exist, but there is no repeatable development
launcher. Halcyon's brief 26 decision 11 plans a developer grid using host-networked
loopback dependencies, host `dotnet watch` processes and runtime containers that
restart on successful builds. Keep Anaximander independently runnable against that
network contract without editing Halcyon, importing its assemblies/config schema,
or controlling its Compose lifecycle.

Use `mise run dev` with Debug `dotnet watch`, noninteractive hot reload and automatic
restart for unsupported edits. Use `dev:container` with the pinned runtime image,
read-only published Debug output and private config, caller UID/GID, writable data,
host networking and the existing readiness command. `dev:build` signals Compose
only after a successful publish; `develop.watch action: restart` requires Compose
2.32.0+. No SDK/application image build is needed for this loop.

Create private non-overwriting config on explicit `dev:init`. Force separate
host/container map and asset paths under the ignored dev workspace and use console
logging. Keep existing application configuration semantics for dependency settings.
Retain release image/archive workflows and lifecycle/lease ownership unchanged.

## Consequences and evidence

Host edits can apply immediately; container edits require `dev:build`. Hot reload
does not render by itself. Both modes use a common loopback port, so stop one before
starting the other. Configuration and startup-only changes need restart. No custom
orchestrator, service discovery or implicit library snapshot selection is added.
Only Linux x64 and native host networking are execution targets. Actual attachment
to the planned brief-26 developer grid remains pending its implementation.

See [development instructions](../developing.md), `eng/dev.py`, and
`deploy/compose.dev.yaml`.

### Execution evidence, 2026-11-14

Debug and Release builds through mise passed with zero warnings; all 81
container-free tests and 18 fresh-publish MySQL/WHIP integration tests passed.
An additional disposable source copy and MySQL schema exercised the launchers
against an empty authoritative grid, including a native ocean image in each mode:

- Config initialization created mode 0600 and a repeated initialization preserved
  the existing bytes.
- Host readiness took 4.9 seconds. An edit to the referenced RestApi project's
  `/test` method applied live in 1.2 seconds. Editing the executable project file
  automatically restarted the process and returned to readiness without a prompt
  or competing output lease failure.
- Compose 2.32.4 ran the actual pinned runtime with a read-only root/app/config,
  caller UID/GID and host networking. A changed `/test` response reached the
  container after `dev:build`, a watched restart and recovery to healthy in 6.9
  seconds. An intentional compile error preserved the completion marker and
  running response. Stopping/removing the container retained its maps.
- A separate container-creation check confirmed literal dollar signs survive
  Compose interpolation in environment values and bind paths; the generated
  private Compose configuration has mode 0600.

The installed Compose 2.15.1 was rejected with an upgrade diagnostic. Verification
used a checksummed temporary upstream Compose 2.32.4 executable without replacing
the system installation. No owner configuration, maps, assets, legacy bin contents,
or Halcyon working tree were changed. These checks do not claim a live brief-26
grid connection, Desktop support or representative region-render loop timings.
