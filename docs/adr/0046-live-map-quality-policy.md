# 0046. Live map quality policy: needs at once, load down fast and up slowly

- Status: Accepted
- Date: 2026-11-29
- Recorded: 2026-11-29
- Kind: Change
- Implementation: Brief 03 stage D: `Source/LiveMap.Relay/QualityPolicy.cs` (pure policy), wired in `RelayCore`,
  `ProducerConnection` and `SubscriberConnection`; settings `[Quality]` in the relay's TOML
  ([docs/live-map-relay.md](../live-map-relay.md#quality-policy)); readings where the specification is open in
  [docs/live-map/stage-d-gaps.md](../live-map/stage-d-gaps.md). CPU and inbound budgets measured in stage E ([live-map-load.md](../live-map-load.md)), the rest provisional
- Supersedes: None; completes the policy that [0045](0045-live-map-relay.md) left fixed
- Superseded by: None

## Context

The live map protocol ([ADR 0040](0040-live-map-wire-protocol.md), [protocol.md](../live-map/protocol.md)) defines a quality
ladder (levels 0 to 6, each a function of the parameters), a control channel from relay to producer, a zoom ceiling per
subscriber, per-region and per-tile dot caps and a slow-subscriber budget, and leaves the policy to the relay: step down as soon
as a budget is exceeded and up at most one step per 30 s after 30 s clear; a producer only needs the richest level any of its
subscribers can use; beyond its output budget a subscriber's levels are raised. The relay of [ADR 0045](0045-live-map-relay.md)
sent every producer one fixed control. The owner's direction (Brief 03): degradation under load is a reversible ladder from
batching to pausing; the relay never queues stale data. The coordinator added: the policy is a pure, deterministic state
machine separate from the sockets; regions with the fewest subscribers drop first; the relay never sends a control it then
punishes the producer for not applying in time.

## Decision

**Steps.** The ladder is walked one step at a time: levels 0 to 3, level 4 with kinds 7, 5 and 1 (emitters, then physical
objects, then vehicles; avatars last), level 5 (32 m aggregates) and level 6 (paused), using the specification's default
parameter rows. A control is a step's row with the configured snapshot interval, state limit, dot cap and rotation.

**A region's step is the poorer of its need and its load step.**

- Need: the richest step any subscriber of the region can use, from its zoom ceiling (a far-zoomed subscriber never needs
  level 0) made poorer by that subscriber's own step. It applies at once. A region nobody has watched for 10 s falls to level 3
  (configurable, 6 pauses); a new region starts at level 0.
- Load: gauges the relay measures itself (process CPU share of all cores, producer bytes in, subscriber bytes out, smoothed
  over two rounds), each with a budget. While any is exceeded, a round every 2 s steps 10% of the regions (at least one) one
  step down, fewest subscribers first, then the heaviest. Only after every gauge has been below 70% of its budget for 30 s does
  a round step 10% of the load-limited regions one step up, most watched first, each at most once per 30 s and never sooner
  than 30 s after its last step down. Between 70% and 100% nothing moves.

**Controls, one at a time.** The next control goes out only after a data message names the previous one; the specification's
deadline (2 s plus one frame interval of the older control) is enforced with a 3 s grace on top; a new session's hello
carries the region's current step, so a reconnect needs no control. The relay never changes the per-entity state limit:
producers keep it and the relay closes those that do not (4000).

**Subscribers' own steps.** One step coarser (at most every 2 s) above 75% of its output budget or with a send pending 2 s;
one step richer per 30 s after 30 s below 40%. The step combines with the zoom floor field by field, the subscriber sees it as
its level, and a change of its delivered kinds, layout or mode starts the next epoch with a snapshot. The 30 s budget close
remains for a subscriber that stays over budget anyway.

**Pure and separate.** `QualityPolicy` and `SubscriberPressure` take inputs and a clock and return steps; they hold no sockets,
threads or timers. The relay evaluates the policy every second and applies its output.

All constants are operator settings with these provisional defaults, chosen to act late (budgets 80% CPU, 50 MiB/s in,
100 MiB/s out) until stage E measures them.

## Consequences

- Viewers zoomed out cost producers and the relay little (aggregates), and under load the least watched regions lose detail
  first; the most watched recover first. A level change on a stream is a snapshot with a new epoch, so subscribers restart
  interpolation at each change; the 30 s up-interval bounds how often that happens under oscillating load (tested).
- The gauges are the relay's own: a congested network or a slow reverse proxy shows up only as slow subscribers, which their own
  steps handle.
- Producers are trusted with their own budget (they may always send less than the control allows); the policy does not
  distinguish a producer that degrades itself from one that follows the control.
- Alternatives considered: one global level for every region (rejected: a single busy region would degrade the whole grid);
  hysteresis on needs as well as load (rejected: a subscriber zooming in would wait minutes for detail the relay can afford);
  several controls in flight (rejected: it is what makes a correct producer miss a deadline).

## Evidence

Verification performed on 2026-11-29 (Linux x64, .NET SDK 11.0.100), in `Source/LiveMap.Relay.Tests`:

- Pure policy tests (`QualityPolicyTests`): ladder rows, kinds order and levels for every step, zoom ceilings; need at once;
  unwatched delay; fast down fewest-subscribers-first, tie to the heaviest, one step per round, 2 s rounds; the hysteresis
  band holds; slow recovery one step per 30 s per region, most watched first, back to level 0 through every step; reversible
  to pause and back; oscillating load at 2 s, 10 s and 61 s periods without flapping; randomised invariants (never richer than
  needed, steps in range); subscriber pressure transitions; settings validation.
- In process with stand-in producers and model-checked subscribers (`QualityTests`): the producer follows the richest zoom and
  clients see the level; an unwatched region falls back and recovers; a flood producer with one subscriber is stepped down
  while a well-watched region keeps level 0, and recovers when the flood ends; pause at the top of the ladder with level 6
  shown, then resumption; a slow subscriber made coarser instead of closed; a reconnecting producer's hello carries the current
  step; a producer whose sends stall while controls change is never closed; per-entity state rate enforced (4000).
- Process test: the relay executable with a TOML `[Quality]` budget steps a flood producer's region down, its subscriber sees the
  level, the other region keeps level 0, nobody is closed, SIGTERM exits 130.
- Every stage C test still passes with the policy on (tests that drive controls by hand turn it off).

Not verified: thresholds or any load or overload number (stage E, below); behaviour with many hundreds of regions; a Halcyon producer
applying controls; the CPU gauge under contention from other processes.

### Review 02 amendments (2026-11-29)

From the same review ([dispositions](../live-map/stage-cd-review-dispositions.md)); the policy's direction is unchanged:

- **Needs dwell (M-2).** A region's need applies once it has held for 3 s (`Quality.NeedDwellMilliseconds`); a producer gets
  at most one control per 2 s (`Quality.ControlIntervalMilliseconds`); the session model forgets controls that can no longer be
  named. A subscriber flipping zoom 1 and 5 for 20 s now sends the producer no control (it sent 75).
- **Per-region up pacing (M-3).** Up rounds run every 2 s like down rounds; each takes 10% of all load-limited regions from
  those whose own 30 s interval has passed. 200 paused regions recover in 309 s (was 8,401 s).
- **Producer load needs inbound evidence (R2-5, M-5).** Producers are stepped down only when the inbound budget is exceeded, or
  CPU is over budget while inbound is above its clear fraction. Outbound load, and CPU without inbound evidence, make every
  subscriber address (IPv4 or IPv6 /64) at or above its fair share of the outbound budget one step coarser per round
  (`AddressShares`), recovering one step per 30 s after 30 s clear. 550 subscribers near their own budgets no longer walk the
  grid to pause (pure test over 10 simulated minutes; in-process test with a small outbound budget).
- **Pressure ignores the relay's own bursts (L-5).**

### Review 03 amendments (2026-11-30)

- **CPU without inbound evidence is always answered (M-4).** Subscriber addresses at or above the lower of their fair share of
  the outbound budget and the measured mean get one step coarser per round (the heaviest first, up to pause), with the same
  hysteresis and recovery; producers are still never stepped down for CPU unless the inbound gauge supports it. Test: CPU at 97%
  for 120 rounds steps the heaviest addresses, bounded, and they recover when clear.
- **Shares survive reconnects; IPv6 counts per /56 (L-4).** A disconnected address keeps its step and recovers like the others.

### Stage E amendment (2026-12-01): measured thresholds

Measured with the load harness `Source/LiveMap.Load` against the published relay executable (relay pinned to four physical cores of a
Ryzen 9 5950X, stand-in producers and subscribers on loopback, strictly sequential runs); full tables, host, method and limitations in
[live-map-load.md](../live-map-load.md), gaps in [stage-e-gaps.md](../live-map/stage-e-gaps.md). The direction of the policy is
unchanged. Not verified: Halcyon's sampling cost or simulation impact (the producer frame budget is a proposal only), a real network,
browsers, TLS or a proxy, container limits, other core counts.

- **Costs.** A moving entity is 10.5 bytes per frame inbound (52 KB/s for a 1,000-entity region at 4.9 fps); the relay costs about 0.1
  core per MB/s received (linear to 20 MB/s, 2 of 4 cores) and about 2 ms of CPU per second per full-detail viewer of 16 busy regions
  (78 KB/s, 25 us per kB sent), 0.5 to 0.8 ms/s for a zoomed-out viewer (10 KB/s). Level 1 saves messages not bytes; level 2 halves
  bytes, level 3 is 1/8, level 5 about 1/350, paused 5 B/s. Memory: 120 MB base, about 1.3 KB per live entity, 75 KB per connection.
- **Knees.** 2,000 mixed connections (88 MB/s out) at 55% of four cores: full-detail age 47 ms median, 114 ms 99th percentile. 4,000
  at 72%: 494 / 898 ms, new viewers wait 0.6 s, coalescing sends 6 k messages/s instead of 45 k. 20 MB/s inbound at 50% CPU is carried;
  800 regions of 1,000 entities (25-29 MB/s) is not (start-up closes producers 4003, E-03).
- **Defaults changed.** `Quality.CpuPercent` 80 to **60**: the old budget (3.2 cores) was never reached before the age collapsed
  at 4,000 connections; at 60% the gauge leaves 2,000 connections alone and acts at 4,000 (viewers coarsened, CPU 1.5-1.7 cores).
  `Quality.InboundBytesPerSecond` 50 to **24 MiB/s**, between the 20 MB/s carried and the 29 MB/s that failed. **Not changed:**
  `Quality.OutboundBytesPerSecond` (a 64 MiB/s trial squeezed a healthy 2,000-connection relay and raised the age to 1.7 s), `ClearPercent`,
  the round and pacing intervals (the specification's), `UnwatchedLevel`/delay, the subscriber thresholds, the caps and the control values
  (state limit 1 s: +15% inbound against none in a worst-case flicker, +37% at 250 ms).
- **Ladder under overload (scaled budgets).** Inbound: first step 1 s after the budget was crossed, balanced at 85-93% of the budget in the
  band without movement or flapping, back to step 0 in 134 s once the load left (30 s clear, per-region 30 s steps). CPU gauge: all
  regions stepped within about 23 s of the first step, outbound fell from 31 to 3-4 MB/s, recovered in 63 s. Anonymous subscribers: squeezed to levels 1 to 5
  within 8 s, recovered in 155 s; each join wave returned producers to full detail for about 10 s (E-04). Pause to the first snapshot
  of a viewport 3.0 s median (the need dwell). Reconnect storm of 1,000 viewers: 1 ms median, 47 ms worst; restarted producer healed
  in about 35 ms.
- **Gaps found, not fixed** (stage-e-gaps.md): stale data in kernel buffers delivered after a stall (35 s median age) and slow readers
  dropped without a close frame (E-01, E-02), producer start-up storms at the CPU limit (E-03), join waves (E-04), steps that save no bytes
  (E-05), hysteresis freezing a squeeze inside the band (E-06), a long tail at level 3 during a squeeze (E-08).
- Evidence: `mise run load:live-map` and `Source/LiveMap.Relay.Tests` (`LoadHarnessTests`, `StageEDefaultsArePinnedAndTheSampleFileAgrees`).
