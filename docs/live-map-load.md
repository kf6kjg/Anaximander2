# Live map relay: load measurements (Brief 03, stage E)

What the relay does under load, measured against the stand-in producer with the harness `Source/LiveMap.Load`, and the
settings that follow ([ADR 0046](adr/0046-live-map-quality-policy.md), [operator guide](live-map-relay.md)). Raw results are in
[live-map-load/](live-map-load/); the gaps found are [stage-e-gaps.md](live-map/stage-e-gaps.md). Measured 2026-11-30 and
2026-12-01.

**What this is not.** The stand-in measures offered load and the relay's behaviour. It cannot measure what Halcyon's sampling
costs or whether it disturbs a simulation frame; the producer frame budget below is a proposal for separate Halcyon
verification, and nothing here says a simulator passed. Everything ran on loopback against one process: no real network, no
browser, no WAN latency, no TLS or reverse proxy, no container limits ([Limitations](#limitations-and-what-is-not-verified)).

## Host and method

| | |
| --- | --- |
| CPU | AMD Ryzen 9 5950X, 16 cores / 32 threads, `powersave` governor (cores at 67% of 5.2 GHz when idle, boosting under load) |
| Memory, OS | 128 GiB; Ubuntu 26.04.1, kernel 7.0.0-44-generic; transparent hugepages `madvise` |
| Runtime | .NET 11.0.0 (SDK 11.0.100), Microsoft.AspNetCore.App 11.0.0 |
| Relay | commit `f7aa90b` plus the stage E working tree (defaults changed only as listed below); `dotnet publish -c Release -r linux-x64 --self-contained false`, run as `dotnet LiveMap.Relay.dll --config ...` in its own process on 127.0.0.1, ephemeral port, generated TOML |
| GC | the framework default for this build: workstation, concurrent (the published `runtimeconfig.json` sets no GC property); `gc-mode` compares server GC |
| Relay CPUs | pinned with `taskset -c 8-11` (four distinct physical cores, their SMT siblings idle), so `Environment.ProcessorCount` is 4 and the relay's CPU gauge (share of all cores) is a share of four cores |
| Load generator | one process (stand-in producers and subscriber clients), re-executed under `taskset -c 0-7,16-23` (8 cores, 16 threads) |
| Order | strictly sequential: one relay and one load generator at a time, scenarios and repetitions one after another (`artifacts/brief-03-e/logs`: sequential timestamps, one `runall.sh` chain). The only other activity was reading `progress.txt` |

The machine is shared with the owner's own work (an editor and its language servers, a browser). Before and after every run the
harness records the load average and the busiest user-space processes over one second ([host-snapshots.txt](live-map-load/host-snapshots.txt),
285 lines): across all runs the one-minute load average was 1.0 to 9.5 (median 3.1, which includes the load generator's own
cores), the machine's busy time before runs 0.6 to 5.9 cores of 32 (median 1.6), and the usual consumers were the editor's
`dotnet` language servers (about 0.07 cores each), `code` (up to 1.6 cores), `chrome` and, for the first run after each of my own
build or publish steps, the tail of MSBuild/VBCSCompiler (about 1 core). A run during which user-space processes other than the
relay and the load generator averaged more than 3 cores is discarded and repeated (up to twice); the user-space "other" figure was
1.2 to 1.8 cores in every kept run (`other_cores_mean` in [results.csv](live-map-load/results.csv)), kernel network time is counted
apart (`kernel_cores_mean`). An earlier criterion of 2 cores that included kernel threads discarded heavy-traffic runs for the
relay's own loopback traffic and was replaced before the kept runs below were taken. The runs it discarded were repeated; a few
scenarios were run a second time after harness or scenario changes (superseded results are not in the tree; the changes are
listed under [Run history](#run-history)).

### Harness

`Source/LiveMap.Load` (console project, net11, `mise run load:live-map`, [building.md](building.md#load-test-the-live-map-relay)):

- **Producers.** One stand-in producer (`Source/LiveMap.StandIn`) per region, each with its own synthetic world: N entities of
  the four kinds (40% avatars, 30% physical objects, 20% vehicles, 10% emitters by default), moving at up to 4 m/s with random
  velocity changes and reflecting at the region's edge, at the relay's 5 fps (the stand-in wakes on 20 ms ticks aligned to
  the clock, so the achieved rate is 4.9 fps). Scripts per region: flickering colours, entities replaced per second,
  avatar opt-outs. Every world holds one **age probe**: an avatar at 250 m altitude whose x position is the load generator's
  clock (milliseconds, low 16 bits, exact at layout 1, 256 ms steps at layout 2), so a client that decodes the motion record
  knows how old the frame it holds is. All producers and clients share one monotonic clock; "latency" below is receive time minus
  sample time of the newest probe record, so it includes the producer's tick (at most 20 ms), the producer's and relay's batching
  at levels 1 and 2 (a batch is released one span after its end), the 1 s resampling at levels 3 and 4, and the layout 2
  quantisation (plus or minus 128 ms): it is the age of what the viewer sees, not the transit time. It is available at zoom 1 to 4
  at the relay's dot levels and not at aggregates (probes are not in aggregate frames; a zoom-4 viewer of 64 regions of 100 entities
  gets aggregates from the 2,000-dot tile cap).
- **Subscribers.** Light clients (connect from their own loopback source address, 8 per address as the relay's default per-address
  limit allows, subscribe to a random aligned viewport, decode every message, count bytes, messages, levels, snapshots, stream
  restarts, record probe age and the time to the first snapshot of each region), a few per scenario also checked message by message
  with the specification's subscriber model (violations are counted, none occurred), slow readers (a pause after every message),
  stalled readers (do not read for a time), reconnects.
- **Measurements.** Once a second from `/proc`: the relay's CPU (utime plus stime), RSS, threads, file descriptors; the load
  generator's CPU; user-space CPU of everything else; producers' bytes sent (the stand-in counts encoded message bytes),
  messages, frames and each region's current ladder step (from the control it applied); clients' messages, bytes and levels
  seen; probe age histograms (1 ms buckets to 1 s, then 10 ms). Results: one JSON and one CSV series per run, a flat
  [results.csv](live-map-load/results.csv), [summary.md](live-map-load/summary.md) with median (min-max) over repetitions, the
  relay's own log (warnings, closes).
- **Reproducible.** Deterministic seeds (`scenario.seed`, region UUIDs from the seed, per-producer and per-client generators);
  scenarios are JSON ([default.json](../Source/LiveMap.Load/scenarios/default.json), parameters in `Scenario.cs`; a `sweep`
  expands to points, `zip` or cartesian) and can be overridden on the command line. Defaults of 3 repetitions where cheap (2 for
  the heavy sweeps, 1 for the long ramps and the soak). Warm-up and measurement window per scenario are in the file. The offline
  matrix (`offline`) drives `ProducerCore` with an explicit clock and no relay.
- **Checked by tests.** `LoadHarnessTests` (in `mise run test-relay`): histogram and statistics, sweep expansion, every default
  scenario point produces configuration the relay accepts, the probe at both layouts, a smoke scenario against the built relay
  executable with an event.

The scenario list is in `scenarios/default.json`; each section below names its scenario.

## (a) Bytes on the wire inbound

Scenario `inbound-by-entities` (8 regions, level 0 held with `Quality.UnwatchedLevel = 0`, policy budgets off, 3 repetitions),
measured at the producers and so equal to what the relay received (it counts the same message bytes):

| Entities per region | Inbound B/s per region | Frames/s | B per entity per frame | B per message | Relay CPU (8 regions) |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 25 | 1,349 (1,347-1,364) | 4.83 | 11.2 | 279 | 0.01 core |
| 100 | 5,192 (5,140-5,248) | 4.89 | 10.6 | 1,063 | 0.01 |
| 500 | 25,773 (25,673-25,960) | 4.89 | 10.5 | 5,269 | 0.02 |
| 1,000 | 51,585 (51,174-51,720) | 4.90 | 10.5 | 10,525 | 0.03 |

Every moving entity costs one 11-byte motion record per frame plus framing, so a region is about 10.5 B x entities x 4.9 fps
(52 KB/s at the default cap of 1,000). Stationary entities send nothing between snapshots. Region totals scale linearly: 100
regions of 100 entities is 0.52 MB/s, 400 regions of 1,000 entities is 20.3 MB/s.

**By level.** The offline matrix ([offline.md](live-map-load/offline.md): `ProducerCore` fed 60 simulated seconds at each ladder
step, 5 repetitions, a 25-frame snapshot interval) and the live scenario `inbound-by-level` (8 unwatched regions of 250 entities,
`Quality.UnwatchedLevel` 0 to 6, 2 repetitions) agree:

| Step (level) | Offline B per live entity-frame | Offline B/s, 1,000 entities | Live B/s per 250-entity region | Live frames/s | Live B per message |
| --- | ---: | ---: | ---: | ---: | ---: |
| 0, 5 fps, full layout | 10.6 | 53,204 | 12,862 | 4.87 | 2,641 |
| 1, five frames per message | 10.5 | 52,699 | 13,062 | 4.98 | 13,114 |
| 2, five frames, coarse layout | 5.2 | 26,185 | 6,657 | 5.0 | 6,658 |
| 3, 1 fps, coarse | 7.1 | 7,178 | 1,586 | 1.0 | 1,587 |
| 4, kinds 7 (emitters dropped) | 7.7 | 7,005 (898 live) | 1,586 | 1.0 | 1,586 |
| 4, kinds 5 (physical dropped) | 7.6 | 4,638 (599 live) | not run live | | |
| 4, kinds 1 (avatars only) | 7.5 | 3,061 (400 live) | not run live | | |
| 5, 32 m aggregates at 0.5 fps | | 151 | 146 | 0.5 | 292 |
| 6, paused (heartbeats) | | 5 | 4.7 | 0 | 19 |

Level 1 saves messages, not bytes; dropping emitters saves nothing when they do not move ([E-05](live-map/stage-e-gaps.md)).
The live and offline numbers differ only by the live region's 250 entities and ten-times-shorter window.

## (b) Relay cost and the knees

All of this is for the relay pinned to four physical cores.

**Producer leg alone** (`knee-inbound`, no subscribers, level 0 held, the pre-stage-E budgets written out, 2 repetitions):

| Regions x entities | Entities | Inbound | Relay CPU (cores, mean / p95 of 1 s) | Relay CPU per kB received | Peak RSS | Load generator | Result |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 100 x 100 | 10 k | 0.52 MB/s | 0.06 / 0.07 | 128 us | 127 MB | 0.2 cores | |
| 100 x 500 | 50 k | 2.6 MB/s | 0.24 / 0.26 | 97 us | 152 MB | 0.4 | |
| 200 x 500 | 100 k | 5.2 MB/s | 0.62 / 0.64 | 123 us | 192 MB | 0.8 | |
| 400 x 500 | 200 k | 10.3 MB/s | 1.19 / 1.26 | 119 us | 293 MB | 1.7 | |
| 400 x 1,000 | 400 k | 20.3 MB/s | 2.00 / 2.08 | 101 us | 588 MB | 3.5 | |
| 800 x 500 | 400 k | 20.0 MB/s | 1.96 / 2.11 | 100 us | 729 MB | 4.1 | |
| 800 x 1,000 | 800 k | 25-29 MB/s | 2.2 / 2.3 | 83 us | 661 MB | 5.1 | **fails: only 540 of 800 regions stay connected** ([E-03](live-map/stage-e-gaps.md)) |

The relay costs about 0.1 core per MB/s received, linear to 20 MB/s (2 of its 4 cores). At 800 regions of 1,000 entities the
first snapshots saturate the relay while 800 producers connect within 6 s, hellos wait longer than the 5 s deadline and about 150
producers (a lower bound: the kept log is capped) are closed 4003 and reconnect. No policy gauge tripped anywhere in this sweep
at the old budgets (CPU 80% of 4 cores = 3.2 cores). Memory is about 0.9 to 1.3 KB per live entity above a 120 MB base.

**Per subscriber, by zoom** (`fanout-zoom`: 200 subscribers, 64 regions of 100 entities, budgets off, per-subscriber budget raised,
3 repetitions; every client received every message the relay sent, no violations, no stream restarts):

| Zoom (level shown) | Regions viewed | B/s per subscriber | Messages/s per subscriber | Relay CPU for 200 | CPU per subscriber | us CPU per kB sent | Ready after connect (p50 / max) | Probe age (p50 / p99) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | --- |
| 1 (0) | 16 | 78,007 | 72.1 | 0.37 core | 1.9 ms/s | 25 | 1 / 48 ms | 1 / 5 ms |
| 2 (0) | 16 | 78,036 | 70.0 | 0.36 | 1.8 | 24 | 1 / 50 | 1 / 5 |
| 3 (3) | 16 | 10,420 | 14.2 | 0.10 | 0.5 | 49 | 1 / 47 | 128 / 128 (1 s steps, 256 ms clock) |
| 4 (aggregates, tile cap) | 64 | 9,589 | 25.9 | 0.16 | 0.8 | 85 | 2 / 45 | none |
| 5 (5) | 64 | 9,967 | 26.6 | 0.12 | 0.6 | 63 | 2 / 42 | none |
| 8 (5) | 64 | 9,984 | 27.0 | 0.12 | 0.6 | 63 | 2 / 42 | none |

A full-detail viewer of 16 busy regions costs the relay about 2 ms of CPU per second and 78 KB/s (about 25 us per kB sent,
independent of the zoom floor); a zoomed-out viewer costs 10 KB/s and 0.5 to 0.8 ms/s. The relay does not share encoded
frames between subscribers (ADR 0045); this is the price.

**Subscribers x load** (`knee-subscribers`: 64 regions of 100 entities; 50% zoom 1 over 16 regions, 30% zoom 3, 20% zoom 5; pre-stage-E
budgets; 2 repetitions). Probe age is for the zoom-1 clients at level 0:

| Connections | Outbound | Messages/s | Relay CPU (mean / p95) | CPU of 4 cores | Peak RSS | Age p50 / p99 | Ready p50 / max | Policy steps |
| ---: | ---: | ---: | ---: | ---: | ---: | --- | --- | ---: |
| 100 | 4.4 MB/s | 4,669 | 0.24 / 0.25 | 6% | 152 MB | 0 / 4 ms | 1 / 54 ms | 0 |
| 300 | 13.3 MB/s | 13,556 | 0.46 / 0.48 | 12% | 170 MB | 1 / 6 | 1 / 44 | 0 |
| 1,000 | 44.3 MB/s | 42,768 | 1.38 / 1.43 | 35% | 224 MB | 2 / 16 | 2 / 48 | 0 |
| 2,000 | 88.3 MB/s | 44,682 | 2.18 / 2.23 | 55% | 295 MB | 47 / 114 | 9 / 209 | 0 |
| 4,000 | 74.7 MB/s | 5,962 | 2.86 / 2.98 | 72% | 444 MB | **494 / 898** | 568 / 2,305 | 0 |

The knee is between 2,000 and 4,000 connections: 2,000 mixed connections (1,000 full-detail viewers, 88 MB/s out) is healthy at 55%
CPU; at 4,000 the relay's CPU is 72% yet it sends fewer, larger messages (the per-subscriber coalescing: 6 k messages/s of 12.5 kB
against 45 k of 2 kB), the age of full-detail frames is half a second and a new viewer waits 0.6 s for its first snapshot. Nothing
tripped: the old CPU budget (80% = 3.2 cores) and outbound budget (100 MiB/s) were never reached, which is why they changed
([E-07](live-map/stage-e-gaps.md)). Memory is 75 KB per connection plus 150 MB, 444 MB at 4,000. The load generator was not the limit
(0.7 to 2.0 cores of 8).

**Regions x entities x subscribers.** On this host and four relay cores, with the stage E defaults, the sustainable envelope is
about 20 MB/s inbound (for example 400 regions of 1,000 entities, or 800 of 500) **or** about 2,000 mixed subscribers at 88 MB/s,
and the two share the CPU: the producer leg uses about 0.1 core per MB/s received and a full-detail viewer of 16 busy regions about
2 ms/s, so 200 regions of 500 entities (5 MB/s, 0.6 core) leave room for roughly 900 such viewers inside the 60% budget (2.4 cores; an estimate by adding the measured costs, not a measured point). Beyond that the CPU gauge acts
(see below).

**GC mode** (`gc-mode`, 400 regions of 500 entities, 2 repetitions): server GC used 0.81 cores (0.79-0.83) against 1.19 (1.19-1.19)
for the default workstation GC at the same inbound load (10.3 MB/s), 29 threads against 22, and 329 MB peak RSS against 289 MB:
about a third less CPU for 40 MB more memory. Not applied (it is a build property of the relay, outside this stage's writable
paths); a candidate for the next change.

## (c) Producer-to-subscriber latency against load

Probe age of full-detail frames (zoom 1 and 2, level 0), median / 99th percentile in ms, from `knee-subscribers` and `fanout-zoom`
(the 1 ms bucket edge is the resolution): 0 / 4 at 100 connections, 1 / 6 at 300, 2 / 16 at 1,000, 47 / 114 at 2,000 (CPU 55%), 494 / 898
at 4,000 (CPU 72%). Zoom 3 viewers see 128 / 384 ms up to 2,000 connections (the 1 s resample, 256 ms clock steps) and 896 / 1,400 at
4,000. The latency knee coincides with CPU between 55% and 72% of the relay's four cores and with a relay that has stopped
keeping one message per subscriber per producer frame (coalescing), not with a byte rate. Level 2 and 3 frames are older by
design: in the rejected 64 MiB/s trial (below) full-detail viewers squeezed to level 2 saw 1.7 s at the median, which is five
frames of batching plus the relay's one span, not queueing; under the stage E defaults at 4,000 connections the zoom-3 viewers' median was 0.9-1.2 s with a tail to 10 s ([E-08](live-map/stage-e-gaps.md)).

## (d) Memory, soak, slow and stalled readers

**Soak** (`soak`, 6 minutes after a 20 s warm-up, 1 repetition): 100 regions of 100 entities (70% moving, 5 flickering, one replaced per
second, six opt-outs per minute per region), 330 subscribers (zoom 1, 3, 5, ten slow readers), pre-stage-E budgets, workstation
GC. RSS peaked at 233 MB while the clients connected (80 s), then fell and held at 181 MB from 2 minutes to the end (slope -1.4
MB/min over the window, 174 MB at its start and 181 MB at its end); threads 18 to 22, file descriptors 599 to 609, relay CPU 0.43
cores, no policy step, no violation. Ten slow readers were dropped after about 2.5 minutes (below). Series:
[soak.rep1.csv](live-map-load/series/soak.rep1.csv). Five to ten minutes was asked: six was run; the relay's memory is flat
well inside it, and a longer soak or a leak that needs hours is not excluded.

**Slow and stalled** (`slow-stalled`, 3 repetitions of 93 s: 50 normal zoom-1 readers of 16 regions of 200 entities, 20 slow readers
that wait 250 ms after every message, 10 that stop reading for 45 s, 10 for 80 s; default relay settings):

- Producers are not stalled: 4.88-4.92 frames/s per region, 10.3 KB/s per region, identical to the run without them; the relay's
  CPU 0.17 cores; peak RSS 180 MB (181, 184, 180 over the three), 135 at the start, 145-148 MB at the end. Nothing is queued
  in the relay per subscriber.
- Normal readers get 147 KB/s each and 71 messages/s; they are not coarsened (57% of the 256 KiB/s budget, under the 75% line).
- Slow readers get 7.1 KB/s and 3.1 messages/s (the relay builds each message from the current state, so a slow reader skips
  intermediate frames instead of lagging) and **were dropped in all three repetitions, 20 of 20, 62 to 73 s after connecting**, as a
  dropped connection without a close frame; none was coarsened first (their output is under the budget and their sends were not
  pending 2 s when measured).
- The 80 s stalled readers all found their connection dropped when they resumed (the drop time is not observable from the client). The 45 s stalled readers resumed in time: all ten had been made
  coarser by the relay, and what they read first was **stale**: the age of frames read by stalled and slow clients was 35.0 s at the median
  and 41.0 s at the 99th percentile. The kernel's socket buffers held what the relay had already written ([E-01, E-02](live-map/stage-e-gaps.md)).

So the relay's memory and the producers stay unaffected, and a stalled or slow reader is eventually removed, but "coarsening before
close" happens only for a reader that resumes, and a reader that falls behind reads old data until it is dropped.

## (e) The ladder under overload

Budgets are scaled down in these scenarios so overload is reachable on one host; they measure the reaction, not the thresholds.

**Inbound** (`ladder-inbound-ramp`, series [ladder-inbound-ramp.rep1.csv](live-map-load/series/ladder-inbound-ramp.rep1.csv)): inbound
budget 3 MiB/s (3.15 MB/s); 40 regions of 200 entities (10.3 KB/s each, 16 watchers at zoom 1), plus 40 every 10 s up to 400 (4.2 MB/s
at level 0), hold, then 300 regions leave at 130 s.

| Time | Event |
| --- | --- |
| 72 s | inbound passes the budget (3.27 MB/s at 320 regions) |
| 73 s | first step down (the next 2 s round; 10% of regions, fewest subscribers first); by 105 s 126 regions at step 3, 42 at step 2, 231 at step 0, one at step 4 |
| 105-130 s | held between 2.68 and 2.93 MB/s (85% to 93% of the budget, inside the band between 70% and 100%): nothing moves, no flapping |
| 130 s | 300 regions leave; inbound 0.6 MB/s |
| 163 s | first step up (30 s clear) |
| 264 s | every remaining region back at step 0: **134 s after the load went**, per-region pacing (30 s per step, three steps) |

460 steps down and 145 steps up in the run; no region went above step 4. CPU was under 0.6 core throughout.

**Anonymous subscribers** (`ladder-outbound-ramp`, series [ladder-outbound-ramp.rep1.csv](live-map-load/series/ladder-outbound-ramp.rep1.csv)): outbound budget
4 MiB/s, six groups of 60 zoom-1 viewers (8 per address, 360 in all, 30 MB/s if served in full) joining every 20 s from 10 s, 95% of
them leaving at 160 s. The outbound gauge passed the budget at 13 s; the first producer step came at 21 s; the addresses were squeezed
to levels 1 to 5 (up to level 5 aggregates; never pause) and delivered 1.6 to 5.6 MB/s while 360 were connected. No subscriber was
closed, no violation, no connect failure. Each join wave took every region from step 3 back to step 0 for about 10 s before the new
addresses were squeezed ([E-04](live-map/stage-e-gaps.md)); after the last wave (130 s) all regions held at step 3. After the leavers
went at 160 s the rest recovered to step 0 by 315 s (**155 s**).

**CPU gauge without inbound evidence** (`ladder-cpu-gauge`, series [ladder-cpu-gauge.rep1.csv](live-map-load/series/ladder-cpu-gauge.rep1.csv)): CPU budget 8% of four cores (0.32
core), inbound and outbound budgets off, 400 zoom-1 viewers of 16 of 64 regions arriving at 6 s. The relay used 0.36 core at 10 to 20
s; the first step came at 18 s and by 40 s all 64 regions were at step 3 (the viewers' levels followed: 1 then 2 then 3), the relay's
CPU fell to 0.16-0.18 core and outbound from 31 to 3-4 MB/s; the gauge later released one step (81 s, region step 2, CPU 0.33 core,
13 MB/s) and held there. 380 viewers left at 140 s; every region was back at step 0 at 203 s (**63 s**). Producers were stepped
only through their subscribers' needs, as designed (R2-5). 192 steps down and 192 up in the run.
In an earlier run with a 15% budget the relay sat at 11.8% (inside the hysteresis band) and a quarter of the viewers stayed one step
coarser for 100 s ([E-06](live-map/stage-e-gaps.md)).

**Pause and resume** (`pause-resume`, 3 repetitions: 20 unwatched regions paused after 1 s, 40 zoom-1 viewers arrive, leave, 40 more
arrive): time from connect to a snapshot of every region of the viewport (resume included): median 2.96 s (2.85-3.00), 95th percentile 3.54 s,
maximum 3.65 s, 80 of 80 viewers, no violation. The 3 s need-dwell dominates; a viewer's first snapshot of a region that is already
live comes in 1 to 2 ms (`fanout-zoom`: ready 1 ms median, 48 ms maximum).

**Flapping.** In the runs above the policy never reversed a region within a pacing interval except on arrivals (E-04); the `step_changes`,
`step_down` and `step_up` columns are per-region counts per window. The tested pure properties (oscillating load at 2, 10 and 61 s, 550
subscribers near their budget) stand.

## (f) Reconnect storms

`reconnect-storm` (2 repetitions of 175 s): 50 regions of 100 entities; 1,000 subscribers (600 zoom 1, 400 zoom 3, 6 per address)
connect within 5 s, then 20%, 50% and all reconnect within 2, 3 and 3 s; later half the producers restart cleanly (close 1001, new
session) and half drop their connection (abort). "Ready" is the time from the connect attempt to a snapshot or aggregate of every region
the viewport holds; "heal" is a restarted producer's start to its region's snapshot reaching a viewer. Both repetitions:

| Event | Clients | Ready / heal p50 | p95 | Max |
| --- | ---: | ---: | ---: | ---: |
| Initial connect, 1,000 within 5 s | 1,000 | 1 ms | 12-13 ms | 50-74 ms |
| Reconnect 20% within 2 s | 200 | 1 | 11-22 | 27-35 |
| Reconnect 50% within 3 s | 500 | 1 | 13-15 | 31-33 |
| Reconnect 100% within 3 s | 1,000 | 1 | 11-16 | 42-47 |
| Producer restart, clean (25 regions) | 6,700 region views | 33-34 | 45-50 | 53-54 |
| Producer restart, abort (25 regions) | 6,700 region views | 33-36 | 42-54 | 49-68 |

The relay's CPU peaked at 1.4 to 1.5 cores, RSS at 217 MB, zero connect failures, zero violations, no connection closed; checked
clients saw correct state throughout. A restarted producer's region is consistent for a viewer after about 35 ms, a reconnecting viewer after
about 1 ms (loopback: no network time and no TLS). The storm of 1,000 is easy for the relay; 4,000 simultaneous connections took
0.6 s median in the heavy `knee-subscribers` point while CPU was saturated by the load, not by the storm.

## (g) The per-entity state limit

`state-rate` (3 repetitions): 20 regions of 200 entities, 100 per region changing colour four times a second (a flickering-texture
script), 20 zoom-1 viewers of 16 regions, per-subscriber budget raised. `Control.StateMinIntervalMs` is the producer's per-entity limit:

| Limit | Inbound B/s per region | Over no flicker | Outbound B/s per viewer | Messages: B per message |
| --- | ---: | ---: | ---: | ---: |
| No flicker (`state-rate-baseline`, 1 s) | 10,310 (10,292-10,382) | | 155,320 | 2,117 |
| 4 s (0.25/s) | 10,711 (10,616-10,724) | +4% | 161,424 | 2,199 |
| 1 s (1/s) | 11,870 (11,856-11,912) | +15% | 180,218 | 2,444 |
| 0.5 s (2/s) | 12,964 (12,881-13,018) | +26% | 197,817 | 2,646 |
| 0.25 s (4/s) | 14,170 (14,152-14,200) | +37% | 217,059 | 2,906 |

A state change is about 9.5 bytes; at four per second it adds 3.8 KB/s to a 10.3 KB/s region (the script is a worst case: half of
a region flickering at the limit). In an earlier run with the default per-subscriber budget the 0.25 and 0.5 s limits pushed 16-region
viewers over 75% of their 256 KiB/s budget and coarsened them (`step0_frac` 0.2): a faster limit costs the viewers detail
before it costs the relay CPU (0.08 to 0.10 core in all cases). The default of 1 s is kept: it costs 15% in this worst case and
2 s is not measured.

## (h) Proposed producer frame budget (pending Halcyon verification)

**This is a proposed value, not a result.** The stand-in measures the protocol's cost of generating and encoding frames; it cannot
measure Halcyon's sampling of its own objects, locks held, or the effect on a simulation frame. [producer.md](live-map/producer.md#frame-budget)
already proposes at most 1 ms of synchronous sampling per frame and under 2% of one core in total.

Measured (offline matrix, `ProducerCore` plus protobuf encoding, `DOTNET_TieredCompilation=0`, one core of the host, 5 repetitions,
[offline.md](live-map-load/offline.md)): the engine (visibility rules, quantization, index mapping, diffs, batching) plus the encode, level 0:

| Entities | Engine + encode per frame | Share of a 200 ms frame (= share of a core at 5 fps) | Stand-in's own synthetic sampling (not Halcyon's) |
| ---: | ---: | ---: | ---: |
| 25 | 0.013 ms | 0.006% | 0.001 ms |
| 100 | 0.039 ms | 0.02% | 0.004 ms |
| 500 | 0.180 ms | 0.09% | 0.015 ms |
| 1,000 | 0.372 ms | 0.19% | 0.033 ms |

At level 3 (1 fps) 1,000 entities cost 0.43 ms per frame (0.04% of a core); at level 5 0.08 ms; paused costs heartbeats only. The cost is
about 0.37 microseconds per entity and frame, linear. **Proposal:** keep the 2% of one core ceiling and the 1 ms synchronous sample per
frame of producer.md, and add that the producer's protocol work (everything after the sample is copied) takes at most 0.5 ms per
frame at 1,000 entities (measured 0.37 ms, so a producer well inside 1.5 ms per 200 ms frame, 0.75% of a core, has headroom for the
real sampling it adds); a producer that exceeds the 2% over three 10 s windows steps itself down as producer.md says. The numbers
above are the stand-in's on one host's core; Halcyon's .NET runtime, its object model and its lock behaviour are what decide
whether 1 ms of sampling is achievable, and that needs the separate Halcyon verification.

## Proposed and changed settings

Evidence for each, and what was left alone. The measurements are for a relay on four physical cores; byte budgets are absolute,
so operators with more cores raise them (the guide says so), those with fewer lower them.

| Setting | Before | After | Evidence |
| --- | --- | --- | --- |
| `Quality.CpuPercent` | 80 | **60** | 2,000 mixed connections ran at 55% of four cores with full-detail age p99 114 ms; at 72% (4,000) the age was 494 / 898 ms and new viewers waited 0.6 s, while 80% (3.2 cores) was never reached. With 60% the gauge leaves the 2,000 point untouched (0 steps, level 0, p50 40 ms, p99 100-118 ms, 2 repetitions) and acts at 4,000 (all zoom-1 viewers coarsened, 64 region steps, CPU mean 1.5-1.7 cores) |
| `Quality.InboundBytesPerSecond` | 50 MiB/s | **24 MiB/s** | 20 MB/s inbound (19 MiB/s) was carried at 2.0 cores (50%); 25-29 MB/s failed at start-up with the relay at 2.2 cores (E-03); 0.1 core per MB/s received. 50 MiB/s is twice the point where four cores fail. At 24 MiB/s with `ClearPercent` 70 a load of 17-24 MiB/s holds any transient step: in the check run 800 x 500 (19 MiB/s) had its CPU at 3.4-3.7 cores while the 800 producers connected, the CPU gauge stepped 80 regions one step (step 1, which saves no bytes) at 10 s, and they stayed there because inbound never fell below 17 MiB/s |
| `Quality.OutboundBytesPerSecond` | 100 MiB/s | unchanged | a 64 MiB/s trial (scenario `trial-outbound-64`) coarsened every zoom-1 viewer at 2,000 connections where the relay was healthy, and the age rose to 1.7 s (level 2 batching, 2 repetitions); the CPU gauge is the protective one here, as the relay failed at 4,000 connections on CPU and message rate, not at a byte rate (75 MB/s) the budget could name |
| `Quality.ClearPercent` | 70 | unchanged | the ramp held at 85-93% of its budget in the band without movement, and recovered when load fell |
| `Quality.EvaluateMilliseconds`, `DownPercent`, `DownIntervalMilliseconds` | 1000, 10, 2000 | unchanged | the first step came 1 s after inbound crossed the budget (inbound ramp), 8 s after the outbound gauge crossed (outbound ramp) and 18 s into the CPU run (clients arrive 6-12 s); the inbound ladder balanced within 30 s |
| `Quality.UpPercent`, `UpClearSeconds`, `UpIntervalSeconds` | 10, 30, 30 | unchanged (specification) | full recovery 63 s (CPU), 134 s (inbound, 400 regions of which 100 stayed), 155 s (anonymous), per-region 30 s steps |
| `Quality.UnwatchedLevel`, `UnwatchedDelaySeconds` | 3, 10 | unchanged | a viewer's first snapshot of a paused region took 3.0 s (the 3 s need dwell); level 3 costs 1.6 KB/s per 250-entity region against 12.9 KB/s at level 0 |
| `Quality.SubscriberDownPercent`, `SubscriberUpPercent`, `Subscribers.OutputBytesPerSecond` | 75, 40, 256 KiB/s | unchanged | a full-detail viewer of 16 regions of 100 entities uses 78 KB/s (30% of the budget), 16 of 200 entities 147 KB/s (57%), so a viewer over about 24 regions of 200 entities is coarsened as designed; the slow-reader result (E-01, E-02) shows the budget does not catch a reader that falls behind in time, which is a design gap, not a threshold |
| `Subscribers.MaxConnections`, `MaxConnectionsPerAddress` | 10,000, 8 | unchanged | 4,000 connections cost 444 MB and 2.9 cores of four; 10,000 connections of full-detail viewers would exceed four cores: the CPU gauge decides, not the cap |
| `Control.StateMinIntervalMs` | 1000 | unchanged | +15% over no flicker in a worst case, +4% at 4 s, +37% at 250 ms (g) |
| `Control.MaxEntities`, `SnapshotIntervalFrames`, `RotationIntervalSeconds`, `Feed.*`, `DeadlineGraceMilliseconds`, `NeedDwellMilliseconds`, `ControlIntervalMilliseconds` | | unchanged | no measurement contradicted them; `MaxEntities` 1,000 gives 52 KB/s per region and about 1 MB of RSS |

Changed in code: the defaults in `QualityTomlSettings` and `QualitySettings` (CPU 60, inbound 24 MiB/s), the sample file,
the tests that pin them (`StageEDefaultsArePinnedAndTheSampleFileAgrees`, the validation test) and [live-map-relay.md](live-map-relay.md).

## Limitations and what is not verified

- **Halcyon's real producer cost and its frame impact are not measured.** The offline cost is the stand-in's protocol work with
  synthetic sampling; the frame budget is a proposal (h).
- **Loopback only.** No network latency, loss, congestion, MTU, or TCP behaviour beyond the host's loopback; kernel send buffers were
  large, which shapes E-01. Bytes per second were never limited by a link.
- **No browser.** Clients are .NET `ClientWebSocket`s decoding with protobuf-net; no JavaScript decode cost, rendering or tab
  throttling. 4,000 connections are not 4,000 browsers.
- **No TLS, reverse proxy or forwarding headers**: TLS termination, a proxy's buffering and the per-address limits behind one proxy address are
  untested here. All clients come from loopback aliases, 8 per address.
- **No container limits** (CPU quota, memory limit, file descriptor limit) and no other host: one 16-core machine, relay pinned to four
  cores, shared with unrelated work (see above). The byte budgets do not transfer to other core counts without scaling.
- **A single relay process**, framework-default GC, one runtime build. The soak is six minutes, the ramps are single runs, the state
  and level tables have 2 to 3 repetitions with ranges shown; the knees are located between measured points (2,000 and 4,000
  connections; 20 and 29 MB/s), not bracketed more finely.
- **The synthetic world** moves every entity continuously at up to 4 m/s: a worse case than a typical region for bytes (stationary
  entities send nothing), and a milder one for state churn. Opt-out, churn and flicker scripts run only in the soak and `state-rate`.
- **Latency is the age of the newest probe record**, a lower bound on what a viewer perceives (no rendering, no interpolation delay)
  and includes designed batching and resampling at levels 1 to 4.
- **No relay-side gauge is exported**: the relay's own gauges are read only through their effects (steps, levels); its CPU is read from
  `/proc` and agrees with the policy's own gauge definition (process CPU over all cores).
- The pure policy's unit and in-process tests are in `Source/LiveMap.Relay.Tests` and were not repeated.

## Run history

Changes made to the harness and scenarios after first runs, so the tables above can be reproduced: the interference criterion counts
user-space processes only; relay logs keep close and refusal lines; subscriber "closed" counts a dropped connection; the age probe
excludes slow and stalled clients from the main histogram (kept as `lat_slow_*`); `state-rate` raises the per-subscriber budget; the
CPU-gauge scenario's budget moved from 15% to 8% after the first run showed the gauge inside its hysteresis band. Scenarios whose
results used the pre-stage-E budgets write them out in the scenario file, so they do not move with the defaults.
`defaults-check-subscribers` and `defaults-check-inbound` were run with the new defaults after they were set; `trial-outbound-64`
records the rejected outbound candidate. Superseded raw results stay in `artifacts/brief-03-e/results-superseded`.

## Reproduce

```sh
export HalcyonLibraryRoot=$PWD/artifacts/vendor/halcyon/captured-02 HalcyonSnapshotId=...   # as for the build; the relay needs neither
mise run load:live-map                       # publish, build, offline matrix, every default scenario (about 2.5 hours)
mise exec -- dotnet artifacts/brief-03-e/build/bin/LiveMap.Load/release/LiveMap.Load.dll run \
  --relay-dll artifacts/brief-03-e/relay/LiveMap.Relay.dll --only knee-subscribers --self-cpus 0-7,16-23
mise exec -- dotnet .../LiveMap.Load.dll report --in artifacts/brief-03-e/results
```

The relay CPU list is `relay.cpus` in the scenario file (8-11) or `--relay-cpus`; both CPU lists are for this host.
