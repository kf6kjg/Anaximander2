# 0045. Live map relay: a separate executable that drops stale data

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Implementation: Brief 03 stage C: `Source/LiveMap.Relay` (executable) and `Source/LiveMap.Relay.Tests`, on the stage B
  codec and session models in `Source/LiveMap`; operator guide [docs/live-map-relay.md](../live-map-relay.md); readings
  where the specification is open in [docs/live-map/stage-c-gaps.md](../live-map/stage-c-gaps.md). Release archives carry
  it in `live-map-relay/`. Quality ladder policy (stage D) and load measurement (stage E) are not implemented
- Supersedes: None
- Superseded by: None

## Context

[ADR 0040](0040-live-map-wire-protocol.md) specifies the live map wire protocol: producers inside simulators send
per-region frames over WebSocket to a relay, which validates them, keeps each region's current state, and fans it out
to public browser subscribers with its own stream numbering. The specification ([docs/live-map/](../live-map/README.md))
leaves the relay's form to this repository. The owner's direction for it (Brief 03, out-of-tree design brief,
restated here):

- The relay is its own executable and project, separate from the tile renderer, as the renderer itself is separate from
  the simulator ([ADR 0001](0001-separate-batch-and-server-cartographer.md)).
- It receives frames from many simulators and fans them out to many subscribers.
- Live data is dropped when stale and never queued, unlike the renderer's serialized update queue
  ([ADR 0018](0018-update-queue-and-output-lease.md)).
- The feed is public and identity-free; producers authenticate with the same API-key model as `/updateregion`.
- No history is kept beyond what the configured delay and snapshots need; the delay is an operator setting.
- The Halcyon producer is not built here; a simulator-free stand-in producer is the test producer.

The tile server's hosting conventions apply where they fit: Kestrel with isolated slim hosts and raw `Authorization` keys
compared by SHA-256 in fixed time ([ADR 0012](0012-kestrel-http-contract-and-bounded-updates.md)), typed TOML
configuration with defaults, file, environment and command-line precedence and sanitized diagnostics
([ADR 0013](0013-toml-transition-and-cooperative-lifecycle.md), [ADR 0019](0019-typed-configuration-and-incremental-refresh.md)),
cooperative shutdown with the same exit codes, anonymous `/health/live` and `/health/ready`
([ADR 0022](0022-container-image-and-health-probes.md)), and process-level tests in disposable workspaces
([ADR 0021](0021-isolated-service-integration.md)).

## Decision

**A separate executable.** `LiveMap.Relay` is its own process, project, configuration file (`LiveMapRelay.toml`, prefix
`ANAX_RELAY__`), port and lifecycle. It references only the live map codec (`Source/LiveMap`, protobuf-net), Tomlyn and
ASP.NET Core; not the renderer, its configuration assembly, the database reader, Halcyon libraries or any simulator
assembly. Reasons:

- Different workloads: the renderer does long, serialized, disk-owning batch work and must not lose a completed update; the
  relay holds thousands of long-lived sockets doing small, latency-bound work and must lose stale data. Sharing a process
  would couple their failure, shutdown and scaling: a render holding the output lease would delay relay shutdown, and a
  burst of subscribers would compete with rendering for the same thread pool and memory.
- Different trust: the relay faces anonymous public connections; the renderer's notification port faces simulators only.
  Separate processes keep a relay fault or overload away from the tile output and its lease.
- Separate deployment: a grid can run live maps without changing its renderer, and on another host near the subscribers.
- The renderer's configuration loader (`Source/Configuration`) binds the renderer's own sections only; the relay keeps a
  small loader of its own with the same precedence, error style and no-quoting rule instead of widening that assembly.

**Drop stale, never queue.** Each subscriber connection has one message in flight. While a send is in progress nothing is
queued for it: regions only mark themselves changed, and the next message is built from the region's state at that moment,
as a coalesced delta relative to what that subscriber last received, or (when the gap spans a reassignment, a mode, layout
or kinds change, a reused index, or frames no longer held) a snapshot with the next epoch or an aggregate. Per region the
relay keeps the current live set and a window of recent published frames that it drops as soon as every subscriber of the
region has been sent them (at most 64 frames and 1 MiB). A slow subscriber therefore costs one message and a few numbers
per region, slows only itself, and is closed (1008) when its sends stop completing. The renderer's FIFO is the opposite
choice for the opposite reason: there every accepted update must complete, here only the newest state matters.

**Public and identity-free.** Subscribers need no key, cookie or origin; the relay never logs their addresses, forwards no
region UUID, nonce, producer clock, epoch or sequence number, and sends `hidden` as `removed`. Per-address caps (IPv6 per
/64, behind configured trusted proxies the forwarded client), message rates and sizes bound anonymous use.

**Producer keys as for `/updateregion`.** One raw key in `Authorization`, SHA-256 digests compared in fixed time, 403 before
the upgrade, never logged; an address that has used up its rejected keys gets 429 before its key is looked at (gap C-02).

**Fixed control in this stage.** Every producer receives the same initial control (level 0 parameters with the configured
`[Control]` defaults). The plumbing for later controls (registration in the session model before sending, naming checks,
deadline) works and is tested; deciding when to send one is stage D.
*[Amended 2026-11-29: the quality policy of [0046](0046-live-map-quality-policy.md) now chooses each producer's control and
raises slow subscribers' levels (with every `Quality` budget disabled, controls still follow the subscribers' zoom ceilings).]*

**Specification provisional values are settings; normative ones are not.** Delay, stale grace, connection and attempt caps,
subscriber budgets, `max_tiles`, `max_regions`, the tile dot cap and the control defaults are settings with the
specification's defaults. Message sizes, per-frame counts, hello and silence deadlines and message rates are fixed.

## Consequences

- Operators run and configure a second process. Release archives carry it in `live-map-relay/` with its own notices and
  provenance; the application's own files are unchanged.
- A subscriber that falls behind sees a jump (a new epoch, so its interpolation restarts) rather than late motion. That is
  the intended trade: no subscriber can make the relay hold data for it.
- Fan-out builds each subscriber's frames separately from shared region state; there is no per-subscriber entity copy but
  also no sharing of encoded frames between subscribers with the same parameters. Stage E measures whether that is enough.
- Where the specification is open the relay implements a stated reading (17 entries in
  [stage-c-gaps.md](../live-map/stage-c-gaps.md), none High); one was a defect in the stage B subscriber model, fixed with a
  regression test (C-12).
- Alternatives considered: hosting the relay in the tile server's process (rejected for the reasons above); per-subscriber
  bounded queues that drop the oldest message (rejected: dropping a delta silently breaks the stream, and coalescing from
  state gives the same bound without a queue); sharing `Source/Configuration` (rejected: it would add relay sections to the
  renderer's configuration surface).

## Evidence

Verification performed on 2026-11-29 (Linux x64, .NET SDK 11.0.100):

- `mise run build` and `mise run build-release`: 0 warnings, 0 errors with the relay and its tests in the solution.
- `Source/LiveMap.Relay.Tests`, in process (ephemeral Kestrel, stand-in producers, every relay message checked with the
  specification's `SubscriberModel`, raw sockets for hand-built input): upgrade checks and their order (403 variants,
  rejected-key 429, 400/404, subprotocol, 503 while stopping), 409 and takeover after silence (4001), 4005, handshake and
  deadlines (4000, 4003), malformed input (wire type 7, truncation, wrong wire types, overlong varints, field 0, both or
  neither `oneof` member, deeply nested groups, unknown fields skipped, unknown frame kind, oversize and fragmented
  oversize 1009, text 1003, reserved bits 1002 with `permessage-deflate` offered and refused, 5,000 states 1008, message
  flood 4004), the producer-leg `wire.json` rejections, producer discards healed by authoritative snapshots, subscriber
  streams (join, reconnect, Resync, zoom floor aggregates and back, coarse 1 s floor, kinds filter, pause and aggregate
  through the control channel, many regions and tiles, `max_regions`), hidden as removed, opt-outs failing closed, stale
  then gone, delay and its drop on session end, a slow subscriber under backpressure next to a fast one (no queue, bounded
  window, healed with the next epoch), 100 subscribers on one region, the output budget and an undrained socket (1008),
  pings without pongs, the tile dot cap, shutdown with 1001, health endpoints, and no UUID, software string or key on the
  wire or in the logs. Randomised ladder scenarios (4 seeds in the suite, 14 tried) drive the stand-in through every level
  while entities hide, opt out and leave and one subscriber stalls; every stream stays valid and the producer is never closed.
- The same suite's process tests run the built executable from a TOML file in a disposable directory on an ephemeral port:
  stand-in producers and model-checked subscribers end to end, 403, 409 and 1007 from the real process, a region appearing,
  SIGTERM giving 1001 to every socket and exit 130, SIGINT, environment and command-line overrides, exit 2 for invalid
  configuration without quoting values, and resident memory under 200 non-reading subscribers (165 MiB after 3 s, 195 MiB
  after 13 s in the recorded run, while a reading subscriber kept up).
- The relay publish step of `eng/release.py` was run against the working tree (outside Git, so not a release): the
  published `live-map-relay/` passed the process tests through `LIVEMAP_RELAY_DLL`.

Not verified: a release archive built and verified by `eng/release.py --verify`; any Halcyon producer, browser subscriber or
reverse proxy; load and overload numbers; behaviour over days; macOS or Windows.

### Review 02 amendments (2026-11-29)

A fresh adversarial review (`docs/execution/brief-03-review-02-findings.md`) found 2 high and 7 medium defects; every finding's
disposition is in [stage-cd-review-dispositions.md](../live-map/stage-cd-review-dispositions.md). Changes to this decision's
mechanisms, without changing its direction:

- **Ends before stale (R2-1, H-1).** "Drop stale" never drops an end: before a stream shows stale it is sent every pending end
  as one coalesced delta, whatever its resampling or batching; a new session's first publish keeps the old generation's frames
  for its streams; at a session's end or supersession the hides and removals in its delayed messages are applied at once and
  only the rest is dropped.
- **No region lock in fan-out (H-2).** Streams are built from an immutable per-region view; the window is trimmed once per tick
  by cursors, never per build, so a producer's messages are never held up by its subscribers (benchmark: 10,000 subscribers on
  one region, Accept plus trim under 40 ms worst and 5 ms mean per frame with builders running). Each frame's delta is built once
  per kinds masks and layout and shared by the up-to-date streams, so the per-subscriber cost is numbering and encoding (with 200
  subscribers on a 3,000-entity region the reading one now receives every producer message; before sharing it got a quarter).
- **Bursts are not violations (R2-2, M-1, L-6).** Producer bounds are token buckets with a 10 s burst; producer time may not run
  ahead of the relay's clock by more than 5 s.
- **Anonymous work is budgeted (M-4, L-4).** Per connection: stream starts and messages per second; relay-wide region streams;
  no rescan or sort for a kinds-only Subscribe; the tile cap uses counts kept at publish.
- **Failed keys only (R2-3, M-6).** The key is compared first; only failures are limited per address.
- **The relay's own batch cadence (R2-4, M-7).** A producer's early-ended batch never reaches subscribers as such.
- Lows: claims released on any upgrade failure (L-1); a session is Active only after its hello (L-2); the delay buffer counts
  decoded size (L-3); pressure excludes the relay's own snapshot bursts (L-5); forwarding chains walked from the right over
  trusted proxies, `Forwarded` and `X-Forwarded-For` (L-7); unreadable configuration exits 2 and keys are refused on the command
  line (L-8); shutdown race, process disposal, log throttling and test hygiene (N-1, N-2, N-3, N-5); release script entry names (N-6).
  Accepted: N-4 (the session model's per-message clone) for stage E.

Evidence: `Source/LiveMap.Relay.Tests/ReviewRegressionTests.cs` and `Source/LiveMap.Tests` `ReviewRuleTests`; the eight converted
probes failed before the fixes (`artifacts/brief-03-c/review-regressions-before-fix.txt`) and pass after.

### Review 03 amendments (2026-11-30)

The follow-up review (`docs/execution/brief-03-review-03-findings.md`; [dispositions](../live-map/stage-cd-review-dispositions.md#review-03))
found regressions in four of the review 02 fixes; mechanisms changed again, direction unchanged:

- R2-4: batches are released on the relay's clock (producer time mapped by the smallest arrival-minus-t_ms; batch end plus one
  span), so an early-ended producer batch changes neither shape nor timing.
- The start budget only delays new streams: the stream a subscriber still shows keeps receiving hides and removals, and the
  flush before stale; aggregate streams get the newest counts before stale (or restart empty when they cannot be known).
- One configured forwarding header (`Listener.ForwardedHeader`) is read from trusted proxies; the other is ignored.
- R2-2: the producer-time rule allows 5 s plus 1,000 ppm of elapsed time plus relay pauses the watchdog detects and credits.
- Shared delta templates count toward the 1 MiB window cap (at most 8 per frame); a region's subscriber set is an immutable set.

Evidence: `Source/LiveMap.Relay.Tests/Review03RegressionTests.cs` (P1 to P8 failed before, pass after; plus mirror, proxy,
recovery, drift and pause cases).

### Stage E amendment (2026-12-01): load measurement

The relay was load-tested as a published process against the stand-in producer ([live-map-load.md](../live-map-load.md); harness
`Source/LiveMap.Load`; loopback only, four pinned cores, Halcyon and browsers not involved). Findings that bear on this decision, none
changing it: per-subscriber coalescing keeps producers and relay memory unaffected by stalled and slow subscribers (peak 180 MB with 40
of them; 444 MB at 4,000 connections; 181 MB flat over a 6-minute soak), a reconnect storm of 1,000 subscribers is served in 47 ms
at worst and a restarted producer heals in about 35 ms; but "drops stale data" holds only above the socket: the kernel's send
buffers delivered frames up to 41 s old to a reader that resumed, and slow or long-stalled readers were removed as dropped
connections, not with 1008 ([E-01, E-02](../live-map/stage-e-gaps.md)). Not sharing encoded frames costs about 25 us of CPU per kB sent;
a relay on four cores serves about 2,000 full-detail-heavy connections (88 MB/s). Server GC used a third less CPU than the default
workstation GC at the same load for 40 MB more memory (not applied). The budgets are in [ADR 0046](0046-live-map-quality-policy.md).
