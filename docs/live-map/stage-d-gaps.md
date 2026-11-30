# Stage D gap list

What building the relay's quality policy ([ADR 0046](../adr/0046-live-map-quality-policy.md), `Source/LiveMap.Relay`
`QualityPolicy.cs`, 2026-11-29) from these documents found. Format and severities as in
[stage-c-gaps.md](stage-c-gaps.md). None is corrected in the specification text; each needs a coordinator or owner decision.

| Id | Sev | Status | Topic |
| --- | --- | --- | --- |
| D-01 | Medium | open; producer and subscriber load split (R2-5) | "Budget" is never defined |
| D-02 | Medium | revised (review 02 M-2) | Hysteresis for load, but what about needs? |
| D-03 | Medium | revised (review 02 M-3) | "One step at a time": per region, and how many regions per round |
| D-04 | Low | open | Which regions drop first |
| D-05 | Low | open | Regions nobody watches |
| D-06 | Medium | open | A subscriber-only kinds change needs a snapshot the text does not name |
| D-07 | Low | open | The control deadline against a relay that wants no false closes |
| D-08 | Low | open | `state_min_interval_ms` and the ladder |
| D-09 | Low | open | "Still beyond it for 30 s" after levels were raised |
| D-10 | Low | open | A transition frame closer than the delivered interval |
| D-11 | Low | open | The need ignores the tile cap and kinds filters |

11 entries: 0 High, 4 Medium, 7 Low.

## Entries

### D-01 "Budget" is never defined

- Where: protocol.md "Control channel and quality ladder" ("step down as soon as a budget is exceeded").
- Reading: three relay-measured gauges, each with an operator budget (0 disables): process CPU as a share of all cores,
  producer bytes received per second, subscriber bytes sent per second, smoothed over two rounds. Per-subscriber output is a
  separate, per-subscriber budget (Limits, "Slow subscriber").
- Suggested: name the budgets the relay may use, or leave them to the relay explicitly.
- *Review 02 (M-5, decision R2-5): only inbound evidence steps producers down; outbound load, and CPU without inbound evidence,
  make the heaviest subscriber addresses coarser.*

### D-02 Hysteresis for load, but what about needs?

- Where: protocol.md "Levels" (fast down, slow up, 30 s) and "Zoom ceiling" ("A region's producer only needs the richest level
  any of its subscribers can use").
- Open: does a subscriber zooming in wait 30 s per step?
- Reading: the hysteresis applies to the load-driven step only; the need (zoom ceilings, subscribers' own steps) applies at
  once in both directions, limited by one control in flight. A load step that a richer need would exceed still holds.
- Suggested: state it.
- *Review 02 (M-2): a need now applies only after it has held for 3 s (`Quality.NeedDwellMilliseconds`), and a producer gets
  at most one control per 2 s (`Quality.ControlIntervalMilliseconds`), so a subscriber flipping zoom cannot flip a producer.*

### D-03 "One step at a time": per region, and how many regions per round

- Where: protocol.md "Levels".
- Reading: per region, one step per round; a down round every 2 s steps 10% of the eligible regions (at least one); an up
  round, after 30 s clear, steps 10% of the load-limited regions, each region at most once per 30 s (also counted from its last
  step down). One region per 30 s across a whole grid would never recover; all at once would flap.
- Suggested: give the fraction or leave it to the relay.
- *Review 02 (M-3): the global 30 s gate on up rounds is gone; up rounds run every 2 s like down rounds and the 30 s pacing is
  per region, so 200 regions recover from pause in about 8 x 30 s plus the 30 s clear.*

### D-04 Which regions drop first

- Reading (coordinator direction): the regions with the fewest subscribers first, then the heaviest inbound, then by region
  UUID for determinism; up-steps go to the most watched first.
- Suggested: record the fairness rule in protocol.md.

### D-05 Regions nobody watches

- Where: protocol.md "Zoom ceiling".
- Open: with no subscribers, "the richest level any of its subscribers can use" is undefined.
- Reading: a region falls to `Quality.UnwatchedLevel` (default 3) after `UnwatchedDelaySeconds` (default 10) without
  subscribers, keeps its last need until then (a page reload), and starts at level 0 when it first appears. Level 6 is
  allowed but would show a joining subscriber "Live data paused" until the next control applies.
- Suggested: say what an unwatched region gets, or let the relay pause it.

### D-06 A subscriber-only kinds change needs a snapshot the text does not name

- Where: protocol.md "Subscriber streams" (the relay increments its epoch on reassignment, on resuming dots and on its own
  layout changes) and "Ordering and healing" (a gap spanning a kinds change needs a snapshot with the next epoch).
- Open: a slow subscriber raised to level 4 drops kinds for that subscriber alone; the producer sends no removals, so a delta
  cannot end the dropped entities (step 6 would then fail at the subscriber), and a raised kinds set has no adds.
- Reading: any change of a subscriber's delivered kinds starts the next epoch with a snapshot.
- Suggested: add "and whenever the kinds it sends this subscriber change" to the epoch rule.

### D-07 The control deadline against a relay that wants no false closes

- Where: protocol.md "Control channel" (Deadline: the relay MAY close 2 s plus one frame interval after a newer control).
- Open: a producer whose messages queue in its socket names the old control after the deadline through no fault of its
  own (B-13 c).
- Reading: one control in flight (the next only after a data message names the previous); the deadline is enforced with an
  operator grace on top (default 3 s). The heartbeat rule (B-17) means a paused producer acknowledges a resume only with its
  first frame, which the 1 s application rule bounds.
- Suggested: none needed (the deadline is a MAY); recommend the one-in-flight rule to relays.

### D-08 `state_min_interval_ms` and the ladder

- Where: protocol.md "Control channel" (Control carries the per-entity state limit) and producer.md "State changes".
- Reading: the ladder does not touch it; every control carries the configured value (default 1000 ms), and the relay closes a
  producer that updates an entity sooner (4000, `update-rate`).
- Suggested: say whether the ladder may raise it under load.

### D-09 "Still beyond it for 30 s" after levels were raised

- Where: protocol.md Limits ("Slow subscriber").
- Reading: the relay raises a subscriber's step from 75% of its budget (one step per 2 s, up to pause within 16 s) and closes
  it only when it has been over the budget itself for 30 s continuously, whatever its levels.
- Suggested: state when the 30 s start.

### D-10 A transition frame closer than the delivered interval

- Where: protocol.md "Messages and frames" (the first frame under a slower control may follow within the old interval, B-13)
  and "Relay derivations" (resampling).
- Open: at the producer's own interval the relay forwards every frame, so a producer's transition frame (for example the first
  2 s aggregate 200 ms after the last dots frame) reaches subscribers sooner than the delivered `frame_interval_ms` says.
- Reading: at the producer's interval the relay forwards a frame only when it is at least 0.9 of the interval after the last
  one sent, otherwise it coalesces it into the next.
- Suggested: say that the subscriber leg keeps the delivered spacing.

### D-11 The need ignores the tile cap and kinds filters

- Reading: a region's need comes from its subscribers' zoom ceilings and own steps only. A tile cap (per subscriber, relay-side)
  and a kinds filter (not a quality reduction) do not make the producer send less.
- Suggested: none; recorded so that a reviewer does not read it as an omission.
