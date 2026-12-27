# 0037. Re-render on Environment-only notifications after a fixed window

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Implementation: `EnvironmentRenderScheduler`, `[Server] EnvironmentRenderDelaySeconds`, a gate in `MapUpdateCoordinator`; container-free unit and HTTP contract tests with a manual clock; not exercised in a live server process, against Halcyon, or over a real ten-minute window
- Supersedes: None; extends [0032](0032-environment-change-notification.md) and makes a scoped exception to the completion rule of [0012](0012-kestrel-http-contract-and-bounded-updates.md) and [0018](0018-update-queue-and-output-lease.md) (a 204 means the callback finished) for one kind of notification
- Superseded by: None; amended by [0048](0048-environment-auto-detects-eep.md), only the default of `[Environment] Enabled` (now `"auto"`), whose resolved value this record's gate reads; [0100](0100-draw-only-the-regions-that-changed.md), in part: a start draws only what changed, which includes a changed environment

## Context

[0032](0032-environment-change-notification.md) made `Environment` an ordinary
category, so each notification re-renders its region before the request is answered.
Environment edits arrive in bursts: a viewer slider, or an `llSetEnvironment` script,
can change a region many times a minute, and every render reads the same current
row. Rendering a region once per change spends the single worker, and the output
lease holder's whole update queue, on pictures that are replaced seconds later.
The owner asked (2026-11-29) that server mode re-render on environment changes
"but debounced over like 10 min".

## Decision

Only a notification whose changes are exactly `Environment` is delayed. A notification
with any other category renders immediately, as before. That render reads the current
environment, so it also satisfies, and cancels, a window that has not yet ended for the
same region.

**Fixed coalescing window, not a sliding debounce.** The first Environment-only
notification for a region opens a window of `[Server] EnvironmentRenderDelaySeconds`
(default 600). Further Environment-only notifications for that region during the window
join it and do not extend it. When it ends, one render runs. A sliding trailing debounce
would starve the render for as long as a script or slider keeps changing the environment;
a fixed window bounds the age of the picture to the window length and still collapses a
burst into one render. A notification that arrives after the window ended but while its
render is queued or running may predate the change that render read, so it opens one
follow-up window measured from its own arrival; such notifications coalesce into that one.

**Acknowledgement.** For a delayed notification, 204 means accepted and scheduled, and the
request returns without waiting for any render. Authentication, 400 for unknown or malformed
names, the 429/Retry-After admission rule and FIFO order of the handler call are unchanged:
the handler still runs on the one worker, only its work is shorter.

**Settings.** `EnvironmentRenderDelaySeconds` is an integer 0..86400. 0 keeps the
previous behaviour exactly (every Environment-only notification renders immediately,
whether or not `[Environment] Enabled` is set). When `[Environment] Enabled` is false and
the delay is positive, an Environment-only notification is accepted (204) and schedules
nothing, because it cannot change the picture; other categories render as always.

**Unknown ids.** Only a region id that was a member at the last committed update can open a
window; the check reads the coordinator's replaced-not-mutated snapshot. Any other id takes
the existing immediate path, which refreshes membership and either renders a new region or
fails as it does today. A flood of junk ids therefore cannot create timers; the table holds at
most one entry per known region.

**Serialization and shutdown.** A fired window calls `MapUpdateCoordinator.UpdateAsync`, the same
refresh, render, zoom and cleanup path as other updates. Because that now has two callers (the
HTTP worker and window renders), the coordinator holds an async gate so only one update runs at a
time. A window render does not occupy an HTTP queue slot: it waits for the gate, at most one per
region, and is never dropped for want of room. The 429 rule continues to bound HTTP admission only.
A render that fails is logged and not retried; the next notification, or any other update of that
region, renders it. Cancellation is not a failure and is not logged as one. Shutdown cancels the
application token the windows are linked to, then the process closes HTTP admission and drains
the worker, then cancels and awaits every window, and only then releases the renderer, caches and
output lease, so an accepted callback never runs after ownership is released ([0018](0018-update-queue-and-output-lease.md)).
Windows are in memory: a restart discards them, and the initial full render at start already
reads current environments.

## Consequences

A changed environment can take up to the window length (plus queue time) to appear on the map,
and a 204 for it no longer tells the notifier the picture is current. A window render that was
already queued behind the gate when an immediate render of the same region finished is redundant
but harmless. Deployments that want the old behaviour set the delay to 0. Cross-request coalescing,
which [0018](0018-update-queue-and-output-lease.md) declined for completed updates, is accepted
here only because nothing awaits the delayed work.

## Evidence

- [Scheduler](../../Source/Anaximander/EnvironmentRenderScheduler.cs),
  [coordinator gate and membership snapshot](../../Source/Anaximander/MapUpdateCoordinator.cs),
  [wiring and shutdown order](../../Source/Anaximander/Program.cs),
  [validation](../../Source/Anaximander/ConfigurationValidation.cs).
- [Scheduler tests](../../Source/UnitTests/RestAPI/EnvironmentRenderSchedulerTests.cs) (fixed window, 50-notification burst,
  follow-up window, immediate cancellation, disabled and zero delay, unknown ids, busy gate, failure, shutdown),
  [HTTP contract tests](../../Source/UnitTests/RestAPI/EnvironmentNotificationApiTests.cs) and
  [configuration tests](../../Source/UnitTests/Configuration/EnvironmentRenderDelayTests.cs).
- [HTTP contract](../http-api.md), [settings](../configuration-reference.md).
- Pending: a server process observed across a real window, the coordinator gate under concurrent HTTP and window updates against a database.
