# Brief 03 review 03: relay review-02 fixes, adversarial follow-up

- Candidate: `b3fd3b4` ("Fix the relay review findings") on `b96eae8`; reviewed `git diff b96eae8..b3fd3b4` for
  `Source/LiveMap{,.Relay,.Relay.Tests,.Tests}`, `docs/live-map*`, ADR 0045/0046, `eng/release.py`, and the surrounding source.
  The LiveMap paths in the working tree were verified identical to `b3fd3b4` before building.
- Reviewer: fresh context, no history of the authors. Read: AGENTS.md, review 02 findings, `stage-cd-review-dispositions.md`,
  protocol.md (R2-1..R2-5 sections), producer.md (sampling, state changes, frame budget, connection).
- Evidence: throwaway probes in `artifacts/brief-03-review/Probe3/Review03Probes.cs` (links the tree's `TestSupport.cs` and
  `HandProducer.cs`), built with `-p:ArtifactsPath=$PWD/artifacts/brief-03-review/build3`. Every probe asserts the *desired*
  behaviour, so a failing probe is the reproduction. All 8 fail; output quoted below. Nothing in the tree was edited apart from
  this file.

Severity: blocker (must not merge), high (privacy or availability defect reachable with default settings), medium (real defect
or spec gap with a bounded or less likely trigger, or a regression introduced by a fix), low, nit.

| Id | Sev | Topic | Proof |
| --- | --- | --- | --- |
| M-1 | Medium | R2-4 timing: after an opt-out early end every later update arrives one phase shift late; opt-out vs removal is inferable | P7 fails |
| M-2 | Medium | Regression (M-4 fix): a deferred stream restart withholds published hides, up to about 60 s at defaults | P8 fails |
| M-3 | Medium | Regression (L-7 fix): a client-supplied `Forwarded` header overrides the trusted proxy's `X-Forwarded-For` | P4 fails |
| M-4 | Medium | Regression (M-5 fix): CPU overload without inbound evidence is answered by nothing | P5 fails |
| M-5 | Medium | R2-2 t_ms-ahead rule closes a compliant producer with a 50 ppm fast clock after 27.8 h (fixed 5 s, no rate term) | P6 fails |
| L-1 | Low | R2-1 residue: a pending restart (`NeedNewStream`) during a heartbeat-only takeover gets neither the hide nor stale | P1 fails |
| L-2 | Low | R2-1 residue: aggregate streams go stale still counting a hidden avatar | P2 fails |
| L-3 | Low | Shared delta templates (`HubEvent.Merged`) are not counted against the window byte cap (4.4x measured) | P3 fails |
| L-4 | Low | `AddressShares` forgets an address with no connection: reconnecting resets the squeeze; one /48 is 65,536 "addresses" | code |
| N-1..N-4 | Nit | start-budget order starvation, `AddSub`/`RemoveSub` O(N) copies under the region lock, tests that miss timing | code |

Counts: 0 blocker, 0 high, 5 medium, 4 low, 4 nit.

Suites at `b3fd3b4` (Debug, this machine, own ArtifactsPath `build2`): `LiveMap.Relay.Tests` **130/130 passed** (4 min 29 s);
`LiveMap.Tests` **399/399 passed** (17 s). Logs: `artifacts/brief-03-review/r03-relay-suite.log`, `r03-livemap-suite.log`.

## Medium

### M-1 After an opt-out early end, every later update arrives late by the phase shift (R2-4 timing)

- Where: `StreamBuilder.cs:453-467` (an incomplete relay batch is held until a frame of a later batch, `ProducerT / span`,
  arrives); producer batching is by count (`LiveMap.StandIn/ProducerCore.cs:166-176`; producer.md does not align batches to t_ms
  multiples), so after an early end the producer's message boundaries no longer coincide with the relay's batch boundaries.
- Violates: protocol.md "Batches" (R2-4: "reaches subscribers with the shape **and timing** of any other batch"); "The public
  never sees `hidden`".
- Mechanism: before the hide, relay batch k completes with the producer message that carries its last frame and goes out at
  once. After an early end at frame 2 of 5, batch k completes only when the next producer message (which also carries frames of
  batch k+1) arrives: every update from then on is sent one producer message later than its frames, i.e. 400 ms of extra lag at
  level 1, until another early end realigns. The shape is now uniform (the authors' fix works for shape), but arrival time minus
  the frames' t_ms steps up exactly at the update that carries the removal. A plain removal (no early end) causes no step.
- Repro (`P7_AfterAnOptOutEarlyEndEveryUpdateArrivesLaterThanItsFrames`, fails; producer at level 1, messages handed over when
  their last frame is sampled; per update: frames, R = removal, lag = arrival - last frame's time):
  `opt-out: 5@2ms 5@2ms 5R@401ms 5@401ms 5@401ms 5@401ms` / `plain: 5@0ms 5@1ms 5R@1ms 5@1ms 5@1ms 5@1ms 5@2ms`.
  Network jitter on the public Internet is far below 400 ms per update averaged over several updates, so the step is measurable.
- Reachable when the producer runs at 5 frames per message (levels 1 and 2: load stepping, or a control). Other early ends
  (control naming, size limit) cause steps too, but those usually coincide with a parameter change the subscriber can see.
- Fix (spec decision): release each relay batch on the relay's clock rather than on arrival, e.g. map producer time to relay time
  per session (minimum of arrival - t_ms) and send batch k at that mapped time of (k+1) x span plus one fixed allowance (one span);
  or have producers align batch boundaries to multiples of `frames_per_message x frame_interval_ms` of t_ms (then an early end does
  not shift later batches). Either costs at most one span, as R2-4 already accepts.
- Test: P7 as a regression (lag after the removal within ~100 ms of the plain case). The current
  `M7_AnOptOutHideHasTheShapeOfAPlainRemoval` checks only frame counts and would keep passing (N-4).

### M-2 A deferred stream restart withholds published hides (regression from the M-4 start budget)

- Where: `SubscriberConnection.cs:346-357`: a stream needing a start (join, Resync, **a kinds change on an existing stream**) with no
  start token is put in `_deferred` and `Build` is not called at all, so the *old* stream, still displayed by the subscriber
  (protocol: a Subscribe "discards no region by itself"), receives nothing: no removals, no hides, no motion. Tokens refill at
  `StreamStartsPerSecond` (64) with a 4 s burst, and work is ordered south to north, so after one filter toggle over N regions the
  last ones wait (N - 256) / 64 s: about 60 s at the default `MaxRegions` 4096.
- Violates: R2-1 intent and "Ordering and healing" (a hide received by the relay reaches every subscriber within the delay plus one
  batch span); intent "must not mislead": a legitimate subscriber toggling its kinds filter shows opted-out avatars for up to a
  minute.
- Repro (`P8_ADeferredStreamRestartWithholdsAPublishedHide`, fails): 8 regions with avatar 7, `StreamStartsPerSecond` 1, a zoom-1
  subscriber over all 8; after the budget refills it toggles kinds (avatars only); the last region's producer hides 7 100 ms later:
  `hide reached the subscriber after 3997 ms` (normally a few ms).
- Fix: while a restart is deferred keep building the old stream (Continue with the stream's old kinds, which `SubRegion.OwnKinds`
  still holds), or on deferral end the old stream at once with an empty new stream number (cheap: no snapshot) so nothing stale is
  shown. Also rotate the start order (round-robin) so the same regions are not always last (N-1).
- Test: P8 at defaults over a few hundred regions, asserting the hide arrives within a second.

### M-3 A client-supplied `Forwarded` header overrides the trusted proxy's `X-Forwarded-For` (regression from L-7)

- Where: `Limiters.cs:56`: when the peer is a trusted proxy, `Forwarded` is used whenever present, else `X-Forwarded-For`. The common
  reverse-proxy setup (nginx `proxy_add_x_forwarded_for`, many load balancers) appends to `X-Forwarded-For` and passes a client's
  `Forwarded` header through untouched. Before this commit only the rightmost XFF entry was read, which that setup does not let a
  client forge.
- Violates: per-address limits (subscriber connections per address, AddressShares squeeze, failed-key limiter): an anonymous
  client chooses its own address key, so it can bypass `MaxConnectionsPerAddress` without limit, escape the M-5 squeeze, or name a
  victim's address to fill that victim's 8 slots or pull it into a squeeze.
- Repro (`P4_ClientSuppliedForwardedHeaderOverridesTheTrustedProxysXForwardedFor`, fails): peer 10.0.0.1 (trusted), XFF
  `203.0.113.9` (appended by the proxy), client `Forwarded: for=198.51.100.66` → `resolved 198.51.100.66`.
- Fix: a setting naming the one header the trusted proxies set (`Listener.ForwardedHeader = "X-Forwarded-For"` by default, or
  `"Forwarded"`); never consult the other. Document it next to `TrustedProxies`.
- Test: P4, plus the mirror case (proxy sets `Forwarded`, client sends XFF).

### M-4 CPU overload without inbound evidence is answered by nothing (regression from M-5)

- Where: `QualityPolicy.cs:144-151` classifies CPU over budget without inbound evidence as subscriber load, but `AddressShares.Evaluate`
  (`QualityPolicy.cs:331-342`) squeezes only addresses whose **outbound bytes** reach `OutboundBytesPerSecond / addresses`. When the
  CPU comes from work that is not proportional to bytes (many subscribers at modest rates, aggregate rebinning, stream starts within
  budget, producer decoding below 70 % of the inbound budget) no address reaches that share and `Classify` no longer steps
  producers: nothing reacts. Before this commit producers were stepped down.
- Violates: ADR 0046 / R2-5 ("CPU without inbound evidence ... answered by making the heaviest subscriber addresses coarser"); the
  brief's bounded CPU under hostile load.
- Repro (`P5_CpuOverloadWithoutInboundEvidenceIsAnsweredByNothing`, fails): CPU 97 %, inbound 1 MB/s, outbound 20 MiB/s from 200
  addresses, 120 rounds: `subscriber over True; after 120 s: max address step 0, max producer step 0`.
- Fix: when the trigger is CPU, compare each address against the *measured* average (or its share of the measured outbound), i.e.
  squeeze the addresses above the mean, not above budget/N; if subscriber squeezing reaches its floor and CPU stays over, fall
  back to stepping producers (the old behaviour) so something always responds.
- Test: P5 as a pure policy test.

### M-5 The t_ms-ahead rule closes compliant long-lived sessions (R2-2)

- Where: `RateLimits.cs:74,104-110`: `t_ms - first_t_ms <= (now - helloAt) + 5000`, an absolute 5 s with no term proportional to the
  session's age.
- Violates: R2-2's own intent (only messages "handed over in time" are protected; a compliant producer must not be closed).
  producer.md: t_ms is "that pass's time on a monotonic clock" of the *producer's* host; two unsynchronised monotonic clocks differ
  in rate by tens of ppm (Windows QPC is not NTP-slewed; crystals are typically 10-50 ppm). Region sessions last days to weeks.
- Repro (`P6_ACompliantProducerWithA50PpmFastClockIsClosedAfterAboutADay`, fails): level 1, producer clock 50 ppm faster than the
  relay's: `closed t-ms-ahead after 27.8 h of session`. At 20 ppm about 70 h. Every affected region then flaps (4004, backoff,
  stale, new session) about once a day or few days. Not run but same arithmetic: a relay host or VM paused for more than 5 s
  (its monotonic clock does not advance while every producer's does) closes every producer with 4004 at once on resume.
- Fix: tolerance `5 s + 0.1 % x elapsed` (still bounds frames per wall second to about 1.001x), and re-anchor on a long relay
  stall (watchdog tick gap); or apply the bound only over a sliding window (producer time advanced in the last 60 s ≤ 65 s of relay
  time).
- Test: P6 for 50 and 200 ppm over 30 days of simulated time, plus the existing "runs ahead" case still closing.

## Low

### L-1 Pending restart plus heartbeat-only takeover: neither the hide nor stale (R2-1 residue)

- `StreamBuilder.cs:112`: on `!h.StreamAvailable` the flush-then-stale path requires `!s.NeedNewStream`. A stream that has a Resync
  or kinds change pending when the new session's heartbeat has been published returns null on every build: the old stream keeps its
  entities, including a hidden one, and is never marked stale until the new session's first frame. Trigger: the subscriber's
  sender was busy (slow send) through the hide, the takeover and the heartbeat, and the subscriber sent Resync or a new filter.
- Repro (`P1_...`, unit level: build, hide published, `NeedNewStream = true`, `BeginSession(2)`, heartbeat):
  `stream 1 status 0 frames 1 live [7,8]` then `null null null`.
- Fix: in that branch flush/stale regardless of `NeedNewStream` (or restart stale and empty). Test: P1.

### L-2 Aggregate streams go stale still counting a hidden avatar (R2-1 residue)

- `StreamBuilder.cs:137-141`: `FlushThenStale` skips any stream not in dots mode, and `RegionHub.ApplyBufferedEnds` (`:364`) only
  runs in dots mode. A zoom 5-8 (or pressure-stepped) subscriber whose resampling held a hide keeps the pre-hide counts on the stale
  region for the grace, or indefinitely during a heartbeat-only takeover. R2-1 says "at every zoom".
- Repro (`P2_...`): zoom 5, avatar hidden at t=200, connection lost: `status 1 frames 0 ... agg 1`.
- Fix: before stale, send the newest pending aggregate (or the published `Counts16` rebinned) as one aggregate frame; in
  `ApplyBufferedEnds` for aggregate mode, nothing can be derived, so restart the stream stale and empty when the buffer held a hide.
  Test: P2. Exposure is a count per 32 m cell, hence low.

### L-3 Shared delta templates are not counted against the window cap

- `RegionHub.cs:54`, `StreamBuilder.cs:525-529`: `HubEvent.Merged` holds one filtered delta per (kinds mask, layout) that any
  up-to-date subscriber used: up to 15 masks x 2 layouts per event, none counted in `HubEvent.Bytes`, so `MaxEventBytes` (1 MiB) no
  longer bounds the window. Anonymous subscribers choose the masks.
- Measured (`P3_...`, 1,000 entities, 20 frames, 30 subscribers with distinct kinds and layouts): `counted 662176 B, shared
  templates 600 (2937600 B, 4.4x)` (estimated object sizes). A non-reading subscriber per region pins the full window.
- Fix: add each template's size to the event's bytes (and so to `_eventBytes`) when it is created, or cap templates per event and
  fall back to `MergeDelta` per stream. Test: P3.

### L-4 Address shares are forgotten on reconnect; IPv6 /64 as the unit

- `QualityPolicy.cs:320-323` drops an address with no connection in a round, so a squeezed address that disconnects for one round
  (1 s) starts at step 0 again; the per-connection `SubscriberPressure` also resets on reconnect. One IPv6 /48 gives 65,536
  "addresses", which dilutes the fair share for everyone. Fix: keep an address's step for `UpClearMs` after its last connection;
  consider /48 for IPv6 shares. Not run.

## Nits

- N-1 `SubscriberConnection.cs:339`: starts are taken in fixed south-to-north order, so with a budget the same regions are always
  last (see M-2); rotate.
- N-2 `RegionHub.cs:189-203`: every `AddSub`/`RemoveSub` copies the whole subscriber set under the region lock (O(N) per change, a
  popular region with 10,000 subscribers and churning area Subscribes contends with `Accept`). An immutable list or copy-on-write
  outside the lock would do.
- N-3 `CopyLive` failures (`StreamBuilder.cs:198-202,240-244`) spend a start token and retry at once; harmless at producer rates,
  noted for stage E.
- N-4 Tests that pass without the property they name: `M7_AnOptOutHideHasTheShapeOfAPlainRemoval` checks shape only (timing, M-1,
  is open); `M4_KindsFlipsAndResyncFloodsAreBoundedPerConnection` does not check that deferred streams still get hides (M-2);
  `M6_...` uses no proxy and so does not cover forwarded-header resolution (M-3); `H1_*` cover dots only (L-2).

## Checked and found sound

- H-1 `FlushThenStale`: empty pending gives stale; no-dots streams advance the cursor; a non-delta or unexpressible window restarts
  the stream stale and empty (a higher stream number clears the subscriber), so every fallback errs towards removing; the flush
  frame's t_ms is strictly after the last sent frame (pending events are after the cursor; the synthetic flush event is `LastT + 1`)
  and is accepted by the subscriber model; the stale status follows via `MorePending`. Ended-and-reused indices and rotations inside
  the window fall back to the empty restart. A new session that publishes a frame starts a new stream, clearing everything.
- Retired window: set at the new generation's first publish, kept by `TrimByCursors` while any started, not-yet-stale stream of
  that generation exists; a second session change before a slow stream flushes yields `RetiredAfter == null` and the safe empty
  restart. Bounded by the 64-frame/1 MiB window and the slow-subscriber close.
- `ApplyBufferedEnds`: only the published generation's buffered messages; adds inside the buffer shadow later ends of that index; a
  removal before a re-add of the same index still ends the published entity; same-epoch snapshots end what they omit; a pause,
  aggregate, layout change or new epoch ends everything; a superseded session's buffer is applied once (in `BeginSession`; the later
  `EndSession` for it returns early); a never-published session's buffer is ignored (correct: nothing of it was shown).
- H-2: `PublishView` follows every mutation that subscribers read (publish, session begin/end, gone, trim, buffered ends); views are
  immutable arrays; cursor races with `TrimByCursors` only ever keep more or cause a harmless snapshot jump; the shared templates are
  never mutated (each stream wraps them in its own `Frame`; `Stamp` writes only the wrapper); no lock is held across an await; lock
  order unchanged (registry, then region; the sender takes only the region lock or its own `_gate`, never nested); a build exception
  closes only that subscriber (1011).
- M-2 dwell and control interval: a candidate need resets when it flips back, applies after it held `NeedDwellMs`; the session model
  forgets controls older than the last named one, keeping deadline checks for those in flight.
- M-3: up rounds every `DownIntervalMs`, per-region 30 s pacing; the regression test bounds recovery.
- M-6: the key is compared in fixed time first; the failure limiter is consulted only for a wrong key, so no path refuses a valid
  key; forwarding headers from an untrusted peer are ignored (no spoofing without `TrustedProxies`), with a one-time warning.
- Rate budget (other than M-5): buckets start full (a slow first message is fine), the per-second bucket allows 200 messages of
  backlog, the averaged bucket is capped per message's own parameters (a step-down cannot be used to bank tokens); 4004 for
  subscriber message floods; L-1 claim release in `finally`; L-2 `Active` and `CurrentStep` ordering; L-8 `Producers.APIKeys` is
  refused on the command line case-insensitively, while the file and `ANAX_RELAY__Producers__APIKeys` remain; unreadable files exit 2
  without quoting contents.
- `eng/release.py`: absolute names, `..` parts, drive or stream colons and backslash forms are refused before any write; SPDX
  identifiers from the nuspec cannot form a path.
