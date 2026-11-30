# Brief 03 review 02: live map relay (stages C and D), adversarial findings

- Candidate: `brief/03-live-maps` at `b96eae8`, diff from `b4a784f` (`Source/LiveMap.Relay`, `Source/LiveMap.Relay.Tests`,
  `Source/LiveMap`, `eng/release.py`, `docs/live-map-relay.md`, ADR 0045 and 0046).
- Reviewer: fresh context, no history of the authors. Read: AGENTS.md; ADRs 0001, 0005, 0006, 0012, 0018, 0040, 0045, 0046;
  `docs/live-map/{README,protocol,producer,visibility}.md`, `live-map.proto`, stage B/C/D gap lists; `docs/live-map-relay.md`;
  all of `Source/LiveMap.Relay`; the `Source/LiveMap` codec, session and stream models it uses.
- Evidence: throwaway probes in `artifacts/brief-03-review/Probe/` (`ProbeTests.cs`, `BenchTests.cs`; a copy of the test
  project that links `TestSupport.cs`), built with `-p:ArtifactsPath=$PWD/artifacts/brief-03-review/build`. Every probe
  asserts the *desired* behaviour, so a failing probe is the reproduction. Nothing in the tree was edited apart from this file.

Severity: blocker (must not merge), high (privacy or availability defect reachable with default settings), medium (real
defect or spec gap with a bounded or less likely trigger), low (robustness, documentation, unlikely corner), nit.

| Id | Sev | Topic | Proof |
| --- | --- | --- | --- |
| H-1 | High | A hide held back by resampling is never sent when the region goes stale; the hidden entity stays on the map | probe fails |
| H-2 | High | `RegionHub.Trim` runs once per subscriber per frame and walks every subscriber: quadratic, under the region lock | measured |
| M-1 | Medium | A compliant producer whose queued messages arrive as a burst is closed 4004 | probe fails |
| M-2 | Medium | Anonymous zoom flipping drives unbounded controls; the session model keeps and scans every control | probe fails |
| M-3 | Medium | Load recovery is about ten times slower than documented (global up-round gate) | probe fails |
| M-4 | Medium | Anonymous CPU amplification: stream restarts, rescans and tile-cap scans per Subscribe/Resync/second | code |
| M-5 | Medium | Global outbound and CPU gauges are driven by anonymous subscribers but only producers are stepped down | code + M-3 |
| M-6 | Medium | Rejected-key limiter before the key lets anyone sharing an address (a proxy) lock out every producer | code |
| M-7 | Medium | Opt-out hides are distinguishable from removals by batch shape at producer levels 1 and 2 | probe fails |
| L-1 | Low | A claim leaks (permanent 409) if the upgrade throws anything but the three caught exception types | code |
| L-2 | Low | `Active` is set before the hello is registered; a racing policy control is refused but `CurrentStep` is overwritten | code |
| L-3 | Low | The delay buffer bounds wire bytes, not the decoded objects it holds (4.6x measured) | measured |
| L-4 | Low | Per-connection region state times `MaxRegions` times connections is unbounded in practice | code |
| L-5 | Low | Subscriber pressure counts the relay's own snapshot bursts (join, rotation, step changes) as slowness | code |
| L-6 | Low | A keyed producer can bypass the averaged message bound with one hide per message; t_ms is not tied to wall time | code |
| L-7 | Low | Forwarded-address handling: rightmost entry only, unparsable entries fall back to the proxy's bucket | code |
| L-8 | Low | Config loader: I/O errors escape as unhandled exceptions; keys on the command line | code |
| N-1..N-6 | Nit | Shutdown snapshot, `Process` not disposed, log flooding, per-message `Stream.Clone`, test hygiene, zip extraction | code |

Counts: 0 blocker, 2 high, 7 medium, 8 low, 6 nit.

## High

### H-1 A hide held back by resampling is never sent when the region goes stale

- Where: `Source/LiveMap.Relay/StreamBuilder.cs:94-100` (`sameStream && h.Stale` returns `StaleUpdate` without looking at
  `h.EventsAfter(s.Cursor)`), `:105-108` (a new session's first publish also resets the region, `RegionHub.cs:238-251`,
  destroying the unsent events); `Continue` resampling `:301-326`.
- Violates: protocol.md "Ordering and healing" (hide and remove win over motion; "builds every subscriber frame from state that
  already includes the hide"), "Relay obligations" (exposure is the delay plus one batch span), producer.md "State changes"
  (hides are never delayed). The relay received the hide and never delivers it.
- Repro (`ProbeTests.HideWaitingForResamplingIsLostWhenTheProducerDrops`, fails): a hand-driven producer at level 0 publishes
  avatar 7, moves it at t=200 and 400 and hides it (op 3) at t=600; a zoom-1 subscriber drops it at once; a zoom-3 subscriber
  (1 s floor, next kept frame at t=1000) has the three frames pending. The producer's connection is then lost. The zoom-3
  subscriber is sent status 1 with no frames and keeps avatar 7 live: `far: status 1 live [7]`. It stays on that map for the
  whole stale grace (10 s default); on a takeover it stays until the new session's first frame, indefinitely if the new
  session sends only heartbeats (C-06, C-07). Any subscriber whose floor or own pressure step resamples (zoom 3 and above, or a
  slow subscriber) is affected; the probe's subscriber is not slow.
- Same outcome, specification level: with `Feed.DelayMilliseconds > 0`, `RegionHub.EndSession`/`BeginSession` drop the delayed
  messages (as protocol.md "Delay" requires), so a hide sent just before a disconnect reaches no subscriber at all and every
  subscriber shows the opted-out entity as stale for the grace.
- Fix: before a stream is marked stale (both branches in `Build`) and before `PublishLocked` resets the region for a new
  session, flush the stream's pending events as one coalesced delta regardless of resampling (`MergeDelta` already gives
  "removed" for ended entities; a removal-only frame is enough), then send the stale status in the next update (status 1 cannot
  carry frames). For the delay: on session end apply only the ends (hidden/removed) of the dropped messages to the published
  state and publish them as a removal-only frame, or have stale regions shown without dots; that needs a spec decision
  (add to stage-c-gaps C-06/C-10).
- Test: the probe above (zoom 3, abort after a hide; also with a takeover and with a delay); assert the entity is gone from
  every subscriber before or with the stale status.

### H-2 `RegionHub.Trim` is quadratic in a region's subscribers and runs under the region lock

- Where: `SubscriberConnection.cs:306-310` calls `s.Hub.Trim()` after every `Build`; `RegionHub.cs:479-488` walks every
  subscriber of the region to find the minimum cursor; `RegionHub.Add` (every published frame) calls it too.
- Violates: ADR 0045 ("a slow subscriber ... slows only itself"; fan-out must not block producers); the brief's "memory and
  CPU bounded by configuration" (default `Subscribers.MaxConnections` 10,000 makes this reachable by one popular region or
  1,250 addresses at the default 8 per address).
- Evidence (`BenchTests.TrimPerFrameIsQuadraticInSubscribers`): one published frame costs N trims of N subscribers under
  `hub.Gate`: 16.6 ms at 1,000 subscribers, 2,001 ms at 10,000, against a 200 ms frame interval. `ProducerConnection` calls
  `Hub.Accept` (same lock) on its receive loop, so the producer of a popular region stalls, its messages back up in TCP, and
  the backlog then arrives as a burst that M-1 closes with 4004.
- Fix: keep the minimum cursor incrementally (only a stream whose cursor was the minimum can raise it), or trim only on `Add`
  and when a stream advances past `Events[0].Seq`; never call it per build. Separately (stage E), do not build per subscriber
  inside the region lock for identical parameters.
- Test: the benchmark above as a bound (one frame with 10,000 subscribers under, say, 5 ms of lock time), plus an in-process
  test with a few thousand raw subscribers on one region asserting the producer is never closed.

## Medium

### M-1 A compliant producer whose queued messages arrive as a burst is closed 4004

- Where: `Source/LiveMap/RateLimits.cs:15-23` and `:35-45` (both bounds measured on the relay's arrival clock), used at
  `ProducerConnection.cs:107`.
- Violates: protocol.md "Messages and frames" bounds what a producer *sends*; producer.md "Frame budget" lets messages that were
  handed to the socket queue in the kernel. A network stall of about 4 s at level 0 (5 messages a second) delivers 20+ messages
  back to back, and the relay closes a producer that never broke a rule.
- Repro (`ProbeTests.BacklogBurstAfterANetworkStallCloses4004`, fails): 25 valid level-0 messages, t_ms spaced 200 ms, sent
  without pauses: close 4004.
- Fix (needs a spec decision, record as a stage C gap): measure the bounds by producer time (`t_ms` already has a normative
  spacing, so frames cannot be faster than the control by construction), or a token bucket with a burst allowance of several
  seconds, and keep the per-second bound for heartbeats only. H-2 and any GC pause on the relay produce the same burst.
- Test: the probe, expecting the session to stay open; a second case with a 10 s backlog against the averaged bound.

### M-2 Anonymous zoom flipping drives unbounded controls; every control is kept and scanned

- Where: `QualityPolicy.cs:164-168` (need applies at once, both directions), `RelayCore.cs:153-163` (a control whenever the step
  differs and none is in flight); `Source/LiveMap/ProducerSessionModel.cs:16-17,130-131` (`_controls`, `_controlSentAt` grow
  for the whole session) and `:173-179` (the deadline loop scans all of them on every data message).
- Violates: bounded memory and CPU per session independent of attacker input; ADR 0046's "the 30 s up-interval bounds how often
  that happens" holds for load, not for need.
- Repro (`ProbeTests.ZoomFlippingSubscriberDrivesUnboundedControls`, fails): one anonymous subscriber alternating Subscribe
  between zoom 1 and zoom 5 (within the 4/s limit) on a region nobody else watches, `EvaluateMs` 200: 75 controls in 20 s, all 75
  retained; each one switches the producer between dots and 32 m aggregates (a new-epoch snapshot for every viewer). At the
  default 1 s rounds that is about one control per 1-2 s for as long as the subscriber keeps flipping: tens of thousands of
  retained controls per day per region, each scanned per message, and a simulator made to re-sample and re-index continuously.
- Fix: drop controls older than the last named one from both dictionaries (nothing can name them again: naming never goes back);
  add a short dwell (for example 5 s, a setting) before a need change that alters mode, layout or kinds is sent, or a minimum
  interval between controls per region.
- Test: the probe asserting the retained-control count stays small, and a pure policy test of the dwell.

### M-3 Load recovery is about ten times slower than documented

- Where: `QualityPolicy.cs:207` (`now - _lastUpAt >= UpIntervalMs` gates *every* up round globally) with `:210-219` (10% of
  the limited regions per round).
- Violates: ADR 0046 and `docs/live-map-relay.md` ("each at most once per `UpIntervalSeconds`"; protocol.md "step up at most one
  step per 30 s after it has been clear for 30 s", per region). The per-region `LastChangeAt` check already enforces that; the
  extra global gate means one up round per 30 s for the whole relay.
- Repro (`ProbeTests.RecoveryOfAGridTakesTenTimesTheStatedRate`, fails): 200 watched regions under constant CPU overload reach
  pause in 559 s; once clear they need 8,401 s (2 h 20 min) to return to level 0, where per-region 30 s steps would take about
  5 minutes.
- Fix: remove the global `_lastUpAt` gate (or make up rounds as frequent as down rounds and rely on `LastChangeAt`); keep
  `UpPercent` as the per-round share.
- Test: the probe with a bound of 8 x 30 s + `UpClearSeconds` plus slack for 200 regions.

### M-4 Anonymous CPU amplification per Subscribe, Resync and second

- Where: `SubscriberConnection.cs:253-268` (a kinds change restarts every stream: a full snapshot of up to `MaxRegions` regions,
  built under each region's lock, for one 20-byte Subscribe, 4 per second); `:280-287` (Resync: one new stream per region per
  second, up to 4,096 per second per connection; Resync for regions outside the subscription is free and unlimited);
  `:275-278`/`:416-426` (every Subscribe sorts all published regions); `:290-294`/`:487-509` (every second, for every subscriber,
  `LiveCount` walks the live set of every subscribed region under its lock, even when the zoom floor already aggregates, as it
  does for every zoom 5-8 subscriber).
- Violates: the brief's "CPU bounded by configuration, not by attacker-chosen sizes"; pressure (stage D) only reacts after the
  bytes are sent, the build cost is paid first, and reconnecting resets it (8 connections per address).
- Fix: a per-connection token bucket for stream restarts (Resync and kinds changes) and for snapshot bytes built; skip the tile
  cap when the delivered parameters already aggregate; keep per-region, per-kind live counts updated at publish instead of
  walking `Live`; reuse the previous wanted set when only kinds change.
- Test: in process, one subscriber at zoom 4 over many regions flipping kinds at 4/s and Resyncing every region each second;
  assert relay CPU (process time) and builds per second stay under a bound.

### M-5 Global gauges driven by anonymous subscribers step every producer down

- Where: `RelayCore.cs:110-117` (CPU and outbound are relay-wide), `QualityPolicy.cs:188-206` (the only response is stepping
  regions down, fewest subscribers first).
- Violates: the coordinator's fairness direction ("regions with the fewest subscribers drop first" assumes load comes from
  producers); "a slow subscriber must never block producers or other subscribers". About 550 anonymous connections each just
  under their own 75% pressure threshold (190 KiB/s; about 70 addresses or /64s) exceed the 100 MiB/s outbound budget; M-4's
  churn raises CPU the same way. Stepping producers down barely reduces that load, so rounds continue until every region is
  paused (minutes), and recovery then takes hours (M-3).
- Fix: when outbound or CPU is over budget, first raise the steps of the heaviest subscribers (per address or /64), and attribute
  load to producers only for inbound and for bytes proportional to their subscribers; consider a per-address output budget.
- Test: pure policy plus an in-process test where many fast subscribers exceed a small outbound budget: the heaviest subscribers
  get coarser, the producers keep their need.

### M-6 Rejected-key limiter before the key lets an address-sharer lock out every producer

- Where: `RelayCore.cs:229-234`, `Limiters.cs:88-117` (gap C-02 reading: 429 before the key once 10 rejections per minute).
- Violates: availability of the producer leg. Behind a reverse proxy without `TrustedProxies` (the documentation only ties that
  setting to subscriber limits, `docs/live-map-relay.md:164-166`), every upgrade comes from the proxy's address, so 10 bad-key
  requests a minute from anyone on the Internet make every producer reconnect in the grid get 429 indefinitely. Same for
  simulators behind a NAT shared with untrusted hosts.
- Fix: document `TrustedProxies` as required for producers behind a proxy; offer `Producers.TrustedAddresses` (exempt from the
  rejected-key limiter), or apply the limiter per address and region UUID; record the trade-off in C-02.
- Test: with a proxy address and no `TrustedProxies`, 10 bad keys then a correct key from another "client" through the same
  proxy: document or assert the chosen behaviour.

### M-7 Opt-out hides are distinguishable from removals by batch shape

- Where: `StreamBuilder.cs:301-321` and `:378-395` (at the producer's own interval every frame of a producer message is kept
  and one update carries them: the subscriber leg mirrors the producer's batches); producer.md:110-112 (only a hide caused by an
  opt-out ends the batch early).
- Violates: protocol.md "The public never sees `hidden`" (it would tell that an avatar is still there but in a private parcel or
  has just opted out). At producer levels 1 and 2 (5 frames per message) a zoom 1-2 subscriber gets updates of 5 frames, except
  an update of fewer frames, off the batch cadence, whose last frame carries the removal: an opt-out or private-parcel crossing,
  not a derez or a region exit (those wait for the batch).
- Repro (`ProbeTests.OptOutHideIsDistinguishableByBatchShape`, fails): control and effective at level 1; producer messages of 5
  frames, then a 2-frame message ending early with a hide; the zoom-1 subscriber's updates are `1 5 2R` (frames per update, R =
  carries a removal). A plain removal would have come in a 5-frame update on the batch cadence.
- Fix (spec decision): on the subscriber leg, emit batches on the delivered cadence by t_ms (coalesce an early batch into the
  next update, which costs at most one batch span for the hide, the same exposure the spec already accepts), or have producers
  end batches early for every end, not only opt-out hides.
- Test: the probe asserting that the update carrying the removal has the cadence and frame count of a plain removal.

## Low

### L-1 A claim leaks if the upgrade throws an unexpected exception

- `RelayCore.cs:266-294`: after `TryClaim` the slot's `Pending` holds the region; only `WebSocketException`, `IOException` and
  `InvalidOperationException` from `AcceptWebSocketAsync` release it. Anything else (an `OperationCanceledException` or
  `ConnectionAbortedException` from a future Kestrel, an exception from `Attach`) leaves `Pending` set forever: the region gets
  409 until restart and `_connections` never decreases. Fix: `try/finally` that calls `Registry.End` unless `RunAsync` started.
  Test: inject a throwing accept (a test hook) and assert a later claim succeeds.

### L-2 `Active` before the hello is registered

- `ProducerConnection.cs:138-145`: `Active = true` precedes `SendRelayMessageAsync(hello)`. A policy round in that window calls
  `SendStepAsync` (`:213-221`), which writes `_currentStep` before the model refuses the control ("control-before-hello", logged
  as an error). If that write lands after the hello path's own write, the relay believes the producer is on a step it never
  received and, seeing no control in flight, never resends. Fix: set `Active` after the hello is registered; write
  `_currentStep` only after the model accepted and the send succeeded. Test: a hook that runs `SendStepAsync` between the two.

### L-3 The delay buffer bounds wire bytes, not what it holds

- `RegionHub.cs:205-211` counts the wire length but queues decoded `RegionData`. `BenchTests` measured 4.6x for a valid
  add/remove churn message: 8 MiB of wire holds about 37 MiB per region, times up to 4,096 producers. Fix: count an estimate of
  the decoded size (states x object size), and a relay-wide delay budget. Test: memory with a delay and churning producers.

### L-4 Per-connection region state is effectively unbounded

- `SubscriberConnection.cs:416-466`: each connection holds up to `MaxRegions` `SubRegion` objects plus entries in each
  `hub.Subs`; defaults allow 10,000 x 4,096 (about 41 million, several GB) on a large grid, and `RelayCore.NeedOf` copies every
  hub's `Subs` each second. Fix: a relay-wide cap on the sum of streamed regions, or lower defaults until stage E. Test: RSS with
  many zoom-8 subscribers over a few thousand stand-in regions.

### L-5 Pressure counts the relay's own bursts

- `SubscriberConnection.cs:536-558`: the 2 s byte window includes a subscriber's join snapshots, rotations and the snapshots that
  a layout, kinds or mode step itself causes, so a fast subscriber over many dots regions is made one step coarser on joining
  and stays so for 60 s; a step that changes layout can trigger the next. Not run. Fix: exclude stream-start bytes from the
  pressure rate or use the pending-send time only for steps. Test: a fast subscriber joining 16 regions of static entities keeps
  step 0.

### L-6 Hidden-state exemption and producer time

- `RateLimits.cs:26-45`: a message with one `hidden` state is exempt from the averaged bound, and t_ms only has to advance by 0.9
  intervals of producer time. Alternating two dummy entities lets a keyed producer send 20 messages a second of up to 10 frames
  each (200 frames per second at level 0) indefinitely. Keyed, so low; record as a spec gap (bound frames, not messages, or tie
  t_ms to wall time within a tolerance).

### L-7 Forwarded addresses

- `Limiters.cs:46-54`: only the rightmost X-Forwarded-For entry is used; an unparsable entry (some proxies append a port) silently
  falls back to the proxy's own address, putting all such clients in one bucket (8 subscribers per proxy). Chains of trusted
  proxies are not walked. Fix: strip ports, walk back over trusted entries, log once when a trusted proxy sends nothing usable.

### L-8 Configuration loader

- `RelayConfiguration.cs:381-391` and `Program.cs:17-25`: an unreadable or locked configuration file throws
  `UnauthorizedAccessException`/`IOException`, which escapes `Main` (unhandled, not exit 2). `--Producers.APIKeys` works on the
  command line, which exposes keys in the process list; the documentation lists command-line overrides without that caution.

## Nits

- N-1 `RelayCore.cs:426-438`: connections accepted after the shutdown snapshot of `_producers`/`_subscribers` get no 1001 and
  are aborted by Kestrel's 10 s stop instead.
- N-2 `RelayCore.cs:110`: `Process.GetCurrentProcess()` every round without `Dispose`.
- N-3 Unthrottled log lines that anonymous subscribers trigger (`SubscriberConnection.cs:529,568`, `:329`).
- N-4 `ProducerSessionModel.cs:213`: every producer message clones the whole stream model (up to 4,096 entities); stage E.
- N-5 Process test hygiene: `MemoryStaysBoundedUnderManyNonReadingSubscribers` disposes the 200 raw sockets only on success; the
  150 MiB growth bound is loose; `TearDown` catches only `IOException` from `Directory.Delete`.
- N-6 `eng/release.py` `collect_notices`: `dest=target/name` writes nupkg entry names without normalising (pre-existing, now
  also used for the relay); refuse names with `..` or absolute paths.

## Checked and found sound

- Keys: one nonblank `Authorization` header, SHA-256 of its UTF-8 bytes, `FixedTimeEquals` against every digest without early
  exit; repeated headers 403; keys never logged; refusals logged at most once per 10 s; configuration errors never quote values
  (TOML parser messages reduced to a location).
- Upgrade order: 503, rejected-key 429 (C-02), 403, 400/404, subprotocol 400, allowed regions 403, 409, 429 with `Retry-After`;
  `Pending` makes two simultaneous upgrades for a region impossible; takeover closes the old session 4001 only after the new
  hello, and the old session's late messages are dropped by the generation check; 4005 leaves the earlier region untouched.
- Transport: no extension negotiated, RSV bits 1002, text 1003, sizes enforced while receiving (buffers grow with data and never
  past the limit), fragmentation, keep-alive for subscribers, 1 KiB subscriber messages.
- Identity: no region UUID, nonce, `start_unix_ms`, software string, producer epoch or sequence on the subscriber leg; t_ms
  rebased to 0 per stream; `hidden` collapsed to `removed` in every published event (delta and same-epoch snapshot diff); close
  reasons are rule identifiers, never peer data; addresses never logged.
- Stream building: `MergeDelta` handles added-and-ended, ended-and-reused (falls back to a snapshot), kind changes into and out
  of the filter, layout changes; mode, layout, delivered-kinds changes and producer resets always take the next-epoch snapshot;
  aggregates keep the epoch; resumption starts the next epoch; `frames_per_message` respected; one update never split; gone
  before regions; region at most once per list. The randomised and model-checked tests support this; I found no case that
  breaks the subscriber model apart from H-1's omission.
- Backpressure: one message in flight, a dirty set instead of a queue, a bounded window (64 frames, about 1 MiB) per region, a
  stalled subscriber holds no lock; lock order registry then region, policy then registry/region/model; no lock held across an
  await; no deadlock found.
- Policy: pure and deterministic; NaN and division by zero guarded; hysteresis band; one control in flight with the deadline
  grace; the hello carries the current step; settings validated (ranges, `SubscriberUpPercent < SubscriberDownPercent`).
- Packaging: the application's notices and provenance are still computed from the application's own assets; the relay gets its
  own `dependency-notices` and `release-provenance.json` (no Halcyon snapshot, correctly); `--verify` runs the relay process
  tests against the extracted archive. Process tests use port 0, disposable directories and kill their child in `TearDown`.
- Suite: `dotnet test Source/LiveMap.Relay.Tests` at `b96eae8` passed 103 of 103 (3 min 11 s, Debug, this machine), so the
  findings above are gaps in coverage, not regressions the suite would catch.
