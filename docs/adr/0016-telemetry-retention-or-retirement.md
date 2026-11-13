# 0016. Evaluate retention or retirement of legacy telemetry

- Status: Proposed
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Not started; Rollbar projects and configuration remain
- Supersedes: None
- Superseded by: None

## Context

The application has a custom log4net Rollbar appender and a crash-reporter
executable. The crash path starts `RollbarCrashReporter.exe` using legacy process
assumptions. Package presence or successful compilation would not establish that
reporting works or shuts down on a modern Linux runtime.

## Decision

Evaluate retaining optional reporting with portable invocation, bounded delivery,
redaction and no recursive crash loop, versus retiring the custom client and
reporter together. Preserve useful local console/file diagnostics either way.
Do not contact production telemetry while evaluating behavior.

Before acceptance, inventory actual use, maintenance/API compatibility, test
configuration/disabling behavior and shutdown. If retired, remove dead projects
and configuration together, document the operator-visible loss/replacement and
record the implementation evidence. No telemetry removal is selected by this
Proposed record.

## Consequences

Retention carries network/client/lifecycle maintenance; retirement removes remote
diagnostics some operators may rely on. The current evidence does not justify
silently deleting the projects or promising a working modern reporter. This
choice is independent of SDK telemetry opt-out.

## Evidence

- [Crash startup](../../Source/Anaximander/Program.cs),
  [log configuration](../../Source/Anaximander/app.config),
  [reporter](../../Source/RollbarCrashReporter/CrashReporter.cs),
  [appender](../../Source/log4net.RollbarNET/RollbarAppender.cs), at `cb1b245`.
- [Lifecycle decision](0013-toml-transition-and-cooperative-lifecycle.md) and
  [distribution decision](0014-reproducible-source-builds-and-distribution.md).
- Pending evidence: an explicit retain/retire decision, local-only fake-transport
  tests where retained, portable process execution and bounded failure/shutdown.
