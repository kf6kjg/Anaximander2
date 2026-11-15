# 0016. Evaluate retention or retirement of legacy telemetry

- Status: Superseded by 0020
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Evaluation complete in brief 07; custom reporting retired by 0020
- Supersedes: None
- Superseded by: [0020](0020-retire-legacy-telemetry.md)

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
  [log configuration](https://github.com/kf6kjg/Anaximander2/blob/cb1b24541fe9557a32b47adc12b7855b0b630e11/Source/Anaximander/app.config),
  [reporter](https://github.com/kf6kjg/Anaximander2/blob/cb1b24541fe9557a32b47adc12b7855b0b630e11/Source/RollbarCrashReporter/CrashReporter.cs),
  [appender](https://github.com/kf6kjg/Anaximander2/blob/cb1b24541fe9557a32b47adc12b7855b0b630e11/Source/log4net.RollbarNET/RollbarAppender.cs), at `cb1b245`.
- [Lifecycle decision](0013-toml-transition-and-cooperative-lifecycle.md) and
  [distribution decision](0014-reproducible-source-builds-and-distribution.md).
- Pending evidence: an explicit retain/retire decision, local-only fake-transport
  tests where retained, portable process execution and bounded failure/shutdown.

### Foundation evidence recorded 2026-11-13 (brief 03)

Both reporting projects remain in the SDK solution. ConfigurationManager preserves
appSettings; Newtonsoft.Json and log4net are centrally versioned. Generated build
metadata replaces source patching, and the stdin reporter now detects truncated
input with ReadExactly. A Linux publish was executed with a disposable console-only
configuration: UTF-8 reporting passed and incomplete input failed explicitly.
No production telemetry was contacted. The old TLS callback/WebRequest transport,
.exe invocation, delivery bounds, redaction and shutdown still need the evaluation
above; compilation does not accept a retention decision or retire any behavior.

### Evaluation outcome recorded 2026-11-14 (brief 07)

[0020](0020-retire-legacy-telemetry.md) selects retirement after reviewing the
embedded-token configuration, obsolete transport and missing Linux crash path.
The historical evaluation above is retained; no transport test was substituted
for this explicit removal decision. Local console/file diagnostics are tested.
