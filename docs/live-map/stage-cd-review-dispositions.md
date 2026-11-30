# Review 02 dispositions (relay stages C and D)

Findings: `docs/execution/brief-03-review-02-findings.md` (fresh adversarial review of `b96eae8`). Coordinator dispositions,
2026-11-29; implemented in `Source/LiveMap.Relay`, `Source/LiveMap` and their tests. Spec decisions are marked **R2-n** in
[protocol.md](protocol.md) and [producer.md](producer.md) and recorded in ADRs [0045](../adr/0045-live-map-relay.md) and
[0046](../adr/0046-live-map-quality-policy.md). Each reproduced finding has a permanent regression test that failed before its
fix (`Source/LiveMap.Relay.Tests/ReviewRegressionTests.cs`, LiveMap `ReviewRuleTests`; the before-fix run is in
`artifacts/brief-03-c/review-regressions-before-fix.txt`).

| Id | Sev | Disposition | What changed | Regression test |
| --- | --- | --- | --- | --- |
| H-1 | High | Fixed; decision R2-1 | Before a stream shows stale it is sent one coalesced delta of everything pending, regardless of resampling or batching; a new session's first publish keeps the old generation's frames for its streams (retired window); at a session's end or supersession the hides and removals in its delayed messages are applied at once as a relay-made removal-only frame and only the rest is dropped; when the pending frames cannot be expressed as a delta, the stream restarts stale and empty | `H1_AHideHeldByResampling…BeforeTheStaleStatus`, `…SurvivesATakeoverByAHeartbeatOnlySession`, `H1_ADelayedHideIsAppliedAtOnceWhenTheSessionEnds` |
| H-2 | High | Fixed | Streams are built from an immutable per-region view without the region's lock (only a snapshot from dots copies the live set, briefly); the window is trimmed by cursors once per watchdog tick per region, never per build; frames append in O(1); each frame's delta is built once per kinds masks and layout and shared by every up-to-date stream (only numbering and encoding are per subscriber) | `H2_PerFrameCostAtTenThousandSubscribers…` (worst Accept plus trim under 40 ms, mean under 5 ms, with builders running); process `MemoryStaysBoundedUnderManyNonReadingSubscribers` (the reading subscriber gets every producer message with 200 others connected) |
| M-1 | Medium | Fixed; decision R2-2 | Producer bounds are token buckets with a 10 s burst allowance (20 messages per second; the averaged bound per message's own parameters); producer time may not run ahead of the relay's clock by more than 5 s (bounds frames per wall second) | `M1_ABacklogBurst…`, `M1_ProducerTimeCannotRunAhead…`; LiveMap `ReviewRuleTests` |
| M-2 | Medium | Fixed | A region's need must hold for `Quality.NeedDwellMilliseconds` (3000) before it applies; at most one control per `Quality.ControlIntervalMilliseconds` (2000) per producer; the session model forgets controls older than the last named one | `M2_AZoomFlippingSubscriberCannotFlipTheProducer`; `ANeedMustHoldForTheDwellBeforeItApplies`; LiveMap `TheSessionKeepsOnlyControlsThatCanStillBeNamed` |
| M-3 | Medium | Fixed | Up rounds run as often as down rounds; the 30 s pacing is per region only | `M3_RecoveryOf200RegionsTakesAboutTheDocumentedTime` |
| M-4 | Medium | Fixed | Per connection: stream starts (joins, Resync, a kinds change) budgeted at `Subscribers.StreamStartsPerSecond` (64, burst four seconds; the rest wait); all Subscribe and Resync messages at `Subscribers.MessagesPerSecond` (100, burst four seconds; beyond 4004); a kinds-only Subscribe does not rescan; the registry keeps regions sorted (no sort per Subscribe); the tile-cap check is skipped for aggregated subscribers and uses per-kind counts kept at publish | `M4_KindsFlipsAndResyncFloodsAreBoundedPerConnection` |
| M-5 | Medium | Fixed; decision R2-5 | Producers are stepped down only on inbound evidence (inbound over budget, or CPU over budget while inbound is above its clear fraction); outbound load, and CPU without inbound evidence, make every address above its fair share of the outbound budget one step coarser (`AddressShares`, per IPv4 or IPv6 /64), recovering one step per 30 s after 30 s clear | `OutboundAndCpuWithoutInboundEvidenceNeverStepProducers` (550 subscribers near budget), `OnlyTheHeaviestAddressesAreSqueezed`, `M5_OutboundPressureMakesSubscribersCoarserNotProducers` |
| M-6 | Medium | Fixed; decision R2-3 (supersedes the C-02 reading) | The key is compared first; only failed attempts are limited, so a valid key is never refused by the failure limiter; a warning is logged once when forwarding headers come from an untrusted peer; the operator guide puts `TrustedProxies` next to the producer key | `M6_BadKeysThroughAProxyNeverLockOutAValidKey` |
| M-7 | Medium | Fixed; decision R2-4 | With several frames per update the relay sends batches on its own cadence (frames_per_message × frame_interval_ms of producer time) and holds an incomplete batch until it ends, so an early-ended producer batch is never passed through; hidden stays removed at every level | `M7_AnOptOutHideHasTheShapeOfAPlainRemoval` |
| L-1 | Low | Fixed | The claim is released in a `finally` for any exception before the session runs | `L1_AFailedUpgradeReleasesItsClaim` |
| L-2 | Low | Fixed | A session is Active only after its hello is registered and sent; the current step is written only after a control was accepted by the model and sent | covered by `AReconnectingProducerStartsAtTheRegionsCurrentStep` and the quality suites (no deterministic race hook) |
| L-3 | Low | Fixed | The delay buffer counts an estimate of the decoded objects (72 bytes per state, 96 per frame, blobs, wire size) | `L3_TheDelayBufferCountsDecodedObjects` |
| L-4 | Low | Fixed | Relay-wide `Subscribers.MaxTotalRegions` (1,000,000) streams; the need computation reads a cached subscriber array | none beyond the suites (a cap check) |
| L-5 | Low | Fixed | Subscriber pressure excludes the bytes of stream starts and jumps (the relay's own snapshot bursts) | `L5_JoiningManyRegionsIsNotSlowness` |
| L-6 | Low | Fixed; decision R2-2 | The producer-time bound limits frames, and so hide-only messages, per wall second | `M1_ProducerTimeCannotRunAhead…`; LiveMap `ProducerTimeMayNotRunAheadOfTheRelay` |
| L-7 | Low | Fixed | Forwarding chains walked from the right over trusted proxies, `Forwarded` (RFC 7239 `for=`) or `X-Forwarded-For`, ports and brackets stripped, IPv6, obfuscated entries stop the walk | `L7_ForwardedChainsAreWalkedFromTheRight` (6 cases), `L7_Rfc7239ForwardedIsParsed` |
| L-8 | Low | Fixed | Unreadable configuration exits 2; `Producers.APIKeys` is refused on the command line (file or environment only) | `KeysOnTheCommandLineAndUnreadableFilesExit2` (process) |
| N-1 | Nit | Fixed | A connection accepted after the shutdown snapshot is closed 1001 at once | (shutdown tests) |
| N-2 | Nit | Fixed | `Process` disposed every round | — |
| N-3 | Nit | Fixed | Anonymous-triggered log lines throttled (one per 10 s) | — |
| N-4 | Nit | Accepted, stage E | The per-message clone of the session's stream model is the stage B model's all-or-nothing rule; its cost belongs to stage E's measurements | — |
| N-5 | Nit | Fixed | Process tests dispose raw sockets in a `finally`; the memory test now asserts no growth over time (first against second five seconds) and that the reader keeps pace with what the producer actually sent; `TearDown` catches any directory error | — |
| N-6 | Nit | Fixed | `eng/release.py` refuses absolute or `..` package entry names | not run (release script) |

## Spec decisions

- **R2-1 (H-1)**: a pending hide or removal reaches every subscriber before, or with, any stale status, at every zoom and
  resampling level, after supersession and after a reconnect whose new session has sent only heartbeats. On a session's end
  or supersession the relay applies the hides and removals in its delayed, unpublished messages at once and drops only the
  rest; with an operator delay, hides are not delayed beyond the delay window and are never lost.
- **R2-2 (M-1, L-6)**: the producer rate bounds are token buckets with a 10 s burst allowance (steady-state averages
  unchanged); a producer's t_ms may not run ahead of the relay's clock (time since its hello) by more than 5 s (4004).
- **R2-3 (M-6)**: only failed key attempts are rate-limited per address; a valid key is never refused by that limiter.
- **R2-4 (M-7)**: on the subscriber leg the relay sends batches on its own cadence and never passes a producer's early-ended
  batch through; a hide costs at most one batch span more, the exposure the specification already accepts.
- **R2-5 (M-5)**: producers are stepped down for load only on inbound evidence; outbound and CPU without inbound evidence are
  answered by making the heaviest subscriber addresses coarser.

## Review 03

Findings: `docs/execution/brief-03-review-03-findings.md` (follow-up review of `b3fd3b4`; 5 medium, 4 low, 4 nit; four mediums were
regressions of the review 02 fixes). Coordinator dispositions, 2026-11-30. Every probe P1 to P8 is a permanent regression test in
`Source/LiveMap.Relay.Tests/Review03RegressionTests.cs`; all eight failed before the fixes
(`artifacts/brief-03-c/review03-regressions-before-fix.txt`) and pass after.

| Id | Sev | Disposition | What changed | Regression test |
| --- | --- | --- | --- | --- |
| M-1 | Medium | Fixed; R2-4 amended | A batch is released on the relay's clock, not when a later producer message arrives: producer time is mapped to the relay's clock by the smallest arrival-minus-t_ms of the generation, and batch b goes out when that clock reaches the end of the batch plus one span (a held stream is woken by the connection's 100 ms tick). Shape and timing no longer depend on an early end | `P7_…` (opt-out and plain removal: the same shape and lags within 150 ms; measured 1,225 against 1,278 ms) |
| M-2 | Medium | Fixed | While a restart waits for the start budget, the stream the subscriber still shows keeps being built under its own kinds (hides, removals, the stale flush); the restart only delays the new stream. Starts are taken in rotated order each round, and a build that retries because the view moved on spends no token | `P8_…` (kinds toggle: hide after 10 ms), `P8b_…` (deferred Resyncs) |
| M-3 | Medium | Fixed | New `Listener.ForwardedHeader` (`X-Forwarded-For` by default, or `Forwarded`): exactly that header is read from trusted proxies and the other is ignored | `P4_…`, `P4b_…` (mirror), `P4c_…` (setting), `M6b_…` (failed-key limit behind a proxy, with a spoofed `Forwarded`) |
| M-4 | Medium | Fixed; R2-5 amended | Subscriber load triggered by CPU (no inbound evidence) squeezes the addresses at or above the lower of their fair share of the outbound budget and the measured mean, so the heaviest are always made coarser, one step per round up to pause, with the same hysteresis and recovery. Producers are still never stepped down for CPU without inbound evidence | `P5_…`, `P5b_…` (heaviest first, bounded, recovers) |
| M-5 | Medium | Fixed; R2-2 amended | The producer-time rule allows 5 s plus 0.1% (1,000 ppm) of the session's elapsed time, plus any relay pause: the watchdog detects a stopped monotonic clock (wall clock ran) or a tick more than 2 s late and credits each producer's budget with the pause, in time and in tokens (balances above capacity are kept until spent) | `P6_…` (50 ppm, 4 days), `P6b_…` (50 and 200 ppm over 30 days; a 60 s relay pause with 300 queued messages) |
| L-1 | Low | Fixed | A pending restart no longer exempts the old stream from the flush and stale status | `P1_…` |
| L-2 | Low | Fixed | An aggregate stream gets the newest pending counts before it shows stale; when a dropped session's delayed messages held aggregates (ends unknown), it restarts stale and empty | `P2_…` |
| L-3 | Low | Fixed | Shared delta templates count toward the window's 1 MiB cap (frames plus templates) and at most 8 are kept per frame; others are merged per stream | `P3_…` |
| L-4 | Low | Fixed | Address shares keep a disconnected address's step (it recovers like the others and is forgotten only at step 0); IPv6 shares are counted per /56 | `L4_…` |
| N-1 | Nit | Fixed | Start order rotates each round (with M-2) | `P8b_…` |
| N-2 | Nit | Fixed | A region's subscribers are an immutable set swapped without its lock (O(log n) per change) | — |
| N-3 | Nit | Fixed | A retried build spends no start token | — |
| N-4 | Nit | Fixed | The tests that missed their property now have timing (P7), hides during deferral (P8, P8b), a proxy (M6b, P4b) and aggregate streams (P2) | — |
