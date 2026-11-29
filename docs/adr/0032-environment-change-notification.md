# 0032. Accept an Environment change notification

- Status: Accepted
- Date: 2026-11-18
- Recorded: 2026-11-18
- Kind: Change
- Implementation: Brief 04 stage N; contract tests in `Source/UnitTests/RestAPI/AuthenticationTests.cs`; not exercised against a Halcyon notifier
- Supersedes: [0006](0006-http-rules-and-change-notifications.md), only the list of five change categories and the rules' event list
- Superseded by: None

## Context

[0006](0006-http-rules-and-change-notifications.md) records the update route and
its five categories (RegionStart, RegionStop, TerrainElevation, TerrainTexture,
Prim). Region environment (EEP) settings are edited through the simulator's
`ExtEnvironment` capability, which is a natural point to notify Anaximander2, but
no category describes it. [0012](0012-kestrel-http-contract-and-bounded-updates.md)
and [0018](0018-update-queue-and-output-lease.md) require unknown category names to
return 400 and every accepted update to run through one bounded FIFO worker. A
notifier therefore cannot send a new name until the server accepts and advertises it.

## Decision

Add `ChangeCategory.Environment` and a matching `PushNotifyOn.EnvironmentUpdate`
rule, published in `info.pushNotifyEvents` at `/maprules` and `/maprules/{uuid}`
beside the existing two events. Both are appended to their enums.

`Environment` is validated, deduplicated, queued, serialized and completed exactly
like the other categories. The application's update callback already ignores the
category and re-renders the notified region after refreshing authoritative
membership, so no new renderer or coordinator path is introduced. The rule list
remains fixed in code; no configuration selects it.

*[Amended 2026-11-29: in server mode an Environment-only notification is now acknowledged when
scheduled and re-rendered after a fixed window; see [0037](0037-delayed-environment-renders.md).
Validation, queueing and the other categories are as written here.]*

The Halcyon notifier, and any environment-aware rendering, are separate work.

## Consequences

Anaximander2 must be deployed before a notifier that sends `Environment`; older
servers answer 400. A re-render triggered by `Environment` produces a different
image only when environment rendering exists and is enabled; otherwise it is a
redundant but harmless redraw. A malformed or unknown name remains 400, so a
misspelled category is not silently accepted.

## Evidence

- [Change categories](../../Source/RestApi/DataModels/ChangeInfo.cs),
  [rules model](../../Source/RestApi/DataModels/RulesModel.cs),
  [published rules and update callback](../../Source/Anaximander/Program.cs).
- [HTTP contract](../http-api.md#change-categories-and-published-rules).
- Contract tests for authentication, invalid names, both rules routes, request
  filtering and serialized/bounded queueing:
  [AuthenticationTests](../../Source/UnitTests/RestAPI/AuthenticationTests.cs).
- Pending: verification against a real Halcyon `ExtEnvironment` notifier.
