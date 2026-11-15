# 0020. Retire the custom Rollbar client and crash subprocess

- Status: Accepted
- Date: 2026-11-14
- Recorded: 2026-11-14
- Kind: Modernization
- Implementation: Brief 07; projects/configuration removed, explicit local logging published/tested
- Supersedes: [0016](0016-telemetry-retention-or-retirement.md)
- Superseded by: None

## Context

The proposed evaluation in 0016 deliberately did not select retention. Inspection
finds an enabled appender with an embedded token, a custom WebRequest transport,
legacy global TLS handling and an unbounded crash handoff to a .exe filename that
is absent from the main Linux publish. Compilation in brief 03 did not verify that
path. Retention requires maintaining an additional client protocol, credential
surface and crash lifecycle unrelated to map generation. No production telemetry
was contacted during evaluation.

## Decision

Retire the custom log4net.RollbarNET and RollbarCrashReporter projects, their
ProjectReferences, token/appender configuration, crash handler and forced
Environment.Exit together. Remove the now-unused Newtonsoft.Json direct pin. Retain the existing
ConfigurationManager 11.0.0 pin in the application for log4net: removing it would
downgrade log4net's transitive runtime dependency to its 4.5.0 minimum. Remove obsolete executable configuration files
and framework redirects; active logging moves to a standalone log4net.config.
The solution now contains Anaximander, Configuration, DataReader, RestApi and tests.

Keep console and rolling-file diagnostics with explicit configurable paths. Main
returns a nonzero code for failures and logs local operational exceptions. Runtime
fatal exceptions go to stderr for the operator's service manager to collect. Do not
log CLI/configuration values or parser exception text. Remote reporting is no longer
an application feature; operators can forward local logs independently. No automatic
replacement SDK, telemetry recipient or external service is introduced.

## Consequences

Operators who relied on Rollbar lose automatic remote reports and must deliberately
arrange external log collection. In return, startup/shutdown no longer launches a
platform-specific reporter or depends on a token-bearing custom client. This also
removes the two obsolete networking warnings, without suppressing any warnings.
Historical source/provenance remains in version control. No secrets are copied into
the TOML samples and no live telemetry tests are necessary for a removed transport.

## Evidence

- Previous implementation/configuration is preserved at `bd5af35` in
  Source/log4net.RollbarNET, Source/RollbarCrashReporter and
  Source/Anaximander/app.config; do not reproduce the embedded token.
- [Explicit local logging](../../Source/Anaximander/log4net.config) and
  [entry/lifetime ownership](../../Source/Anaximander/Program.cs).
- [Published process tests](../../Source/UnitTests/Database/NotificationProcessTests.cs)
  exercise the default installation log file from a disposable CWD; existing smoke
  exercises a custom explicit log path. Error/output checks exclude fixture secrets.
- [Migration notes](../modernization/configuration-and-lifecycle.md) document the
  loss of remote reporting and local diagnostics. No claim of a modern working
  Rollbar transport is made.
