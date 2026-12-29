# Live map relay

The live map relay shows avatars, vehicles and moving objects on a web map as they move. It is for operators who want a live map, and it is optional:
Anaximander draws its tiles without it.

It is a program of its own, `LiveMap.Relay`. Simulators send it the positions (the *producers*), and it passes them on to every open map page (the
*subscribers*). It shares no process, configuration file or port with Anaximander, and needs no database or asset server.

Before you plan with it:

- **No Halcyon release sends live positions yet.** Until one does, you can try the relay with made-up activity in the
  [map demo](map-demo.md#live-activity).
- **The feed is public.** Anyone who can reach it can read it, without a key. Read the [security and privacy notes](#security-and-privacy-notes).
- **You need your own map page.** The one in the [map demo](map-demo.md) is demo grade.
- Linux x64 is the only verified platform. Some limits are still provisional; see [what is not done yet](#what-is-not-done-yet).

**For developers.** The relay speaks version 1.1 of the protocol in the [live map specification](live-map/README.md) on both sides: 1.0 plus sprites and
orientation ([ADR 0088](adr/0088-live-map-orientation-and-the-producer-appearance-snapshot.md)). [ADR 0045](adr/0045-live-map-relay.md) records its design,
and [ADR 0046](adr/0046-live-map-quality-policy.md) how it lowers the quality under load: each simulator is asked for no more detail than its viewers need
and the relay can carry, and a slow viewer gets coarser data before it is disconnected. The tests use a stand-in for the simulator,
`Source/LiveMap.StandIn`. The CPU and inbound budgets come from [load measurements](live-map-load.md) on four cores.

## Run

The relay needs the ASP.NET Core 11.0 runtime, as Anaximander does. A release archive has it in `Anaximander/live-map-relay/`.

1. Copy the sample configuration, which lies beside the program, to a private place:

   ```sh
   cp live-map-relay/LiveMapRelay.sample.toml /private/path/LiveMapRelay.toml
   ```

2. In the copy, set `APIKeys` under `[Producers]` to a long random key. The simulators send the same key.
3. Start it:

   ```sh
   dotnet live-map-relay/LiveMap.Relay.dll --config /private/path/LiveMapRelay.toml
   ```

4. Check it. The answer is `{"status":"Healthy"}`:

   ```sh
   curl http://127.0.0.1:6480/health/ready
   ```

5. To let others reach it, put a reverse proxy with TLS in front, and set `Listener.TrustedProxies` to the proxy's address. The relay has no TLS of its own.

From source, copy `Source/LiveMap.Relay/LiveMapRelay.sample.toml` and start it with:

```sh
mise exec -- dotnet run --project Source/LiveMap.Relay -- --config /private/path/LiveMapRelay.toml
```

Without `--config`, the relay looks at the file that `ANAX_RELAY_CONFIG` names, then for `LiveMapRelay.toml` in the working directory, then beside the
program.

It logs to standard output, one line each, in UTC. The exit codes are those of Anaximander:

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | Failure, for example the port is in use |
| 2 | Invalid configuration |
| 130 | Stopped by SIGINT or SIGTERM |

## Configuration

Only `Producers.APIKeys` is required. Everything else has a default that you can keep at first. The
[sample](../Source/LiveMap.Relay/LiveMapRelay.sample.toml) lists every setting.

A later source wins over an earlier one: the defaults, the file, environment variables (`ANAX_RELAY__Section__Key`), then options on the command line
(`--Section.Key value`).

An unknown key, a wrong type or a value out of range stops the relay with exit code 2. The message names the setting and where it is, but never quotes a
value.

**Provisional** in the tables below marks a default that comes from the specification and has not been confirmed by a measurement.

**`[Listener]`**: the address it answers on.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Listener.ListenAddress` | `127.0.0.1` | IP address or `localhost` to bind |
| `Listener.Port` | 6480 | Plain HTTP/1.1 port (0 binds an ephemeral port; the bound address is logged) |
| `Listener.PathBase` | empty | Prefix of the live endpoints, for example `/anax` |
| `Listener.TrustedProxies` | empty | Proxy IPs whose forwarding header names the client for per-address limits |
| `Listener.ForwardedHeader` | `X-Forwarded-For` | The one header those proxies set: `X-Forwarded-For` or `Forwarded` (RFC 7239). The other is ignored entirely, so a header a client sends and the proxy passes through never chooses its address. Set it to what the proxy writes |

**`[Producers]`**: the simulators that may send.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Producers.APIKeys` | required | Comma-separated raw keys, the same model as the tile server's `/updateregion`. In the file or `ANAX_RELAY__Producers__APIKeys` only: refused on the command line (the process list shows it). Behind a reverse proxy also set `Listener.TrustedProxies`, or every producer shares the proxy's address for the failed-key limit |
| `Producers.AllowedRegions` | empty (any) | Comma-separated region UUIDs allowed to publish (others get 403) |
| `Producers.MaxConnections` | 4096 | Producer connections, including handshakes |
| `Producers.AttemptIntervalSeconds` | 5 | **Provisional**: one upgrade per region per address per interval (0 disables) |
| `Producers.RejectedKeysPerMinute` | 10 | **Provisional**: failed keys per address per minute before further failures get 429; a valid key is never refused by it |

**`[Control]`**: what the relay asks of a simulator.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Control.SnapshotIntervalFrames` | 25 | **Provisional** control default |
| `Control.StateMinIntervalMs` | 1000 | **Provisional** per-entity state limit |
| `Control.MaxEntities` | 1000 | **Provisional** per-region dot cap |
| `Control.RotationIntervalSeconds` | 900 | **Provisional** index rotation |

**`[Feed]`**: what is held and combined before it goes out.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Feed.DelayMilliseconds` | 0 | Operator delay before data reaches subscribers |
| `Feed.StaleGraceSeconds` | 10 | **Provisional**: stale time after a producer drops, before the region is gone |
| `Feed.TileDotCap` | 2000 | **Provisional**: dots per subscribed tile before that tile's regions are aggregates |
| `Feed.MaxDelayBufferBytes` | 8388608 | Delayed bytes one region may hold |

**`[Subscribers]`**: limits for map pages.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Subscribers.MaxConnections` | 10000 | **Provisional** total |
| `Subscribers.MaxConnectionsPerAddress` | 8 | **Provisional**; IPv6 addresses count per /64 |
| `Subscribers.MaxTiles` | 64 | `SubscriberWelcome.max_tiles` |
| `Subscribers.MaxRegions` | 4096 | **Provisional** `max_regions` |
| `Subscribers.FirstSubscribeSeconds` | 10 | **Provisional** first Subscribe deadline (4003) |
| `Subscribers.PingIntervalSeconds` | 30 | **Provisional** WebSocket ping interval (0 disables) |
| `Subscribers.PongTimeoutSeconds` | 30 | **Provisional**: no pong in time aborts the connection |
| `Subscribers.OutputBytesPerSecond` | 262144 | **Provisional** output budget, averaged over 10 s |
| `Subscribers.SlowCloseSeconds` | 30 | **Provisional**: over budget this long, or a send not completed this long, closes (1008) |
| `Subscribers.StreamStartsPerSecond` | 64 | **Provisional**: stream starts (joins, Resync, a new kinds filter) per connection per second, burst of four seconds; more wait |
| `Subscribers.MessagesPerSecond` | 100 | **Provisional**: Subscribe and Resync per connection per second, burst of four seconds; beyond it closes (4004) |
| `Subscribers.MaxTotalRegions` | 1000000 | Region streams across all connections; beyond it new regions are not added to subscriptions |

**`[Quality]`**: when the relay asks for less detail; see the [quality policy](#quality-policy).

| Setting | Default | Meaning |
| --- | --- | --- |
| `Quality.EvaluateMilliseconds` | 1000 | One policy round per interval |
| `Quality.CpuPercent` | 60 | Budget (load tests: 2,000 mixed connections ran at 55% of four cores with a 114 ms age, 4,000 at 72% with 0.5 s): process CPU as a share of all cores (0 disables) |
| `Quality.InboundBytesPerSecond` | 25165824 | Budget (load tests: the relay costs about 0.1 core per MB/s received; 20 MB/s was carried by four cores, 29 MB/s was not): producer bytes received (0 disables) |
| `Quality.OutboundBytesPerSecond` | 104857600 | **Provisional** budget: subscriber bytes sent (0 disables). The load tests could not name a better byte rate: the relay failed on CPU first, so the CPU budget is the protective one |
| `Quality.ClearPercent` | 70 | Clear means every gauge below this share of its budget; nothing moves in between |
| `Quality.DownPercent` | 10 | Share of the regions stepped down per round (at least one), fewest subscribers first |
| `Quality.DownIntervalMilliseconds` | 2000 | Time between down rounds, so a step can take effect before the next |
| `Quality.UpPercent` | 10 | Share of the load-limited regions stepped up per round (at least one), most subscribers first |
| `Quality.UpClearSeconds` | 30 | Clear this long before any step up (the specification's 30 s) |
| `Quality.UpIntervalSeconds` | 30 | At most one step up per region per interval, also after its last step down |
| `Quality.UnwatchedLevel` | 3 | Level of a region nobody has watched for `UnwatchedDelaySeconds` (6 pauses it) |
| `Quality.UnwatchedDelaySeconds` | 10 | So that a page reload does not change the level |
| `Quality.DeadlineGraceMilliseconds` | 3000 | Added to the control deadline (2 s plus one frame interval) before a producer is closed for it |
| `Quality.SubscriberDownPercent` | 75 | A subscriber above this share of its output budget gets one step coarser |
| `Quality.SubscriberUpPercent` | 40 | Below this share (and no stalled send) for `UpClearSeconds`, one step richer per `UpIntervalSeconds` |
| `Quality.SlowSendMilliseconds` | 2000 | A send pending this long also makes the subscriber coarser |
| `Quality.SubscriberDownIntervalMilliseconds` | 2000 | At most one subscriber step down per interval |
| `Quality.NeedDwellMilliseconds` | 3000 | A region's need must hold this long before its producer is sent it |
| `Quality.ControlIntervalMilliseconds` | 2000 | Minimum time between two controls to one producer |

### What is not a setting

The specification's normative values are fixed, because another value would close conforming peers or accept
nonconforming ones: message sizes (producer 256 KiB, relay to producer 4 KiB, subscriber 1 KiB, relay to subscriber
1 MiB), 4,096 states, records and live entities per frame or stream, the 5 s hello deadline, the 15 s producer silence
and takeover time, 20 producer messages per second and the averaged message bound, 4 Subscribe per second and one
Resync per region per second. The zoom floor uses the specification's default ladder rows.

## Endpoints

| Path | Use |
| --- | --- |
| `{PathBase}/live/v1/producer/{regionUuid}` | Producers: WebSocket, subprotocol `anax-live.v1`, raw key in `Authorization` |
| `{PathBase}/live/v1/subscriber` | Public subscribers: WebSocket, subprotocol `anax-live.v1`, no key, cookie or `Origin` check |
| `/health/live` | 200 `{"status":"Healthy"}` while the relay runs |
| `/health/ready` | 200 when accepting connections, 503 before start and while shutting down |

Upgrade checks run in the specification's order: not ready 503; producer key 403 (the key is compared first; an address that
has used up its failed attempts for the minute gets 429 for further wrong keys, never for a valid one, decision R2-3); malformed or nil region UUID 400, unknown path 404; missing subprotocol or not a
WebSocket request 400; region not allowed 403; region held by a live session 409; attempt and connection limits 429 with
`Retry-After`. No WebSocket extension is ever negotiated (`permessage-deflate` offers are ignored, and a frame with a
reserved bit closes 1002).

## Behaviour

- **Producers.** Every message is size-checked while it arrives (refused as soon as it passes its limit), decoded,
  rate-limited and checked with the specification's session model; any violation closes with the specified code and the
  failing message changes nothing. The relay answers the hello with the region's current policy step (below). A region is held by one session: a
  second connection gets 409 while the first is live; after 15 s of silence or a close the newcomer takes over and the old
  one is closed 4001. A hello claiming another region's grid coordinates is closed 4005.
- **Feed.** Per region the relay keeps the current live set (or last aggregate), the messages its delay holds, and a short
  window of recent published frames only until every subscriber of the region has been sent them (at most 64 frames and
  1 MiB, counting the deltas shared between subscribers). No history beyond that. Streams are built from an immutable view of the region, without its lock, so a producer is
  never held up by its subscribers; the window is trimmed once per 100 ms tick. A session that ends or is superseded loses its delayed messages; stale and gone count
  from the disconnect. A producer that ends without a clean close leaves its region stale (status 1) for the grace period,
  then `RegionGone` reason 1; a clean close (1000 or 1001 started by the producer) ends it at once. Before any stream shows
  stale it is sent every end already received (one coalesced delta, whatever its resampling), and the hides and removals in
  a dropped session's delayed messages are applied at once (decision R2-1).
- **Subscribers.** The welcome comes first and alone; a Subscribe (zoom 1 to 8, aligned tiles, at most `MaxTiles`)
  selects the regions, at most `MaxRegions` of them, south to north and west to east. The relay numbers every stream
  itself (stream, frame_seq, epoch, t_ms from 0): producer epochs, sequence numbers, clocks, region UUIDs, nonces and
  software strings never reach subscribers, and `hidden` is sent as `removed`. The zoom floor (zoom 3 and 4: 1 s coarse;
  zoom 5 and above: 32 m aggregates every 2 s) and the per-tile dot cap are applied per field; a kinds filter is not a
  quality reduction. Resync starts a higher stream; a new kinds filter starts every stream again, within the per-connection
  stream-start budget; while a restart waits, the stream the subscriber still shows keeps getting hides and removals. With
  several frames per update the relay sends batches on its own cadence and clock (each batch about one span after its end in
  producer time), so a producer's early-ended batch (an opt-out hide) is visible neither in shape nor in timing (decision R2-4).
- **Slow subscribers.** Nothing is queued for a subscriber. One message is in flight at a time; while it is, regions only
  mark themselves changed, and the next message is built from the current state: a coalesced delta relative to what that
  subscriber last received, or, when that cannot be expressed, a snapshot with the next epoch or an aggregate. A slow
  socket delays only itself. A send that has not completed for `SlowCloseSeconds`, or output over the budget for that long,
  closes the subscriber (1008).
- **Shutdown.** SIGINT or SIGTERM stops new upgrades (503), closes every connection with 1001, waits up to 5 s for the
  closing handshakes (aborting what remains), then stops the listener and exits 130.

## Quality policy

The ladder is walked in steps: levels 0, 1, 2, 3, then level 4 with kinds 7, 5 and 1 (emitters, then physical objects, then
vehicles dropped; avatars last), level 5 (32 m aggregates at 2 s) and level 6 (paused), with the specification's default
rows. Every round the relay computes, per region with a live session:

- **Need**: the richest step any of its subscribers can use: each subscriber's zoom ceiling (zoom 1-2 level 0, 3-4 level 3,
  5-8 level 5), made poorer by that subscriber's own raised step. A region nobody watches falls to `UnwatchedLevel` after
  `UnwatchedDelaySeconds`; a new region starts at level 0. A changed need applies once it has held for
  `NeedDwellMilliseconds`, so a subscriber flipping zoom cannot flip a producer.
- **Load** (decision R2-5): producers are stepped down only on inbound evidence, when the inbound budget is exceeded or CPU
  is over budget while inbound is above `ClearPercent` of its budget. Then a round every `DownIntervalMilliseconds` steps
  `DownPercent` of the regions one step down, the regions with the fewest subscribers first (then the heaviest inbound).
  Once inbound has been below `ClearPercent` for `UpClearSeconds`, a round every `DownIntervalMilliseconds` steps `UpPercent`
  of the load-limited regions one step up, the most watched first, each region at most once per `UpIntervalSeconds`.
  Between `ClearPercent` and the budget nothing moves.
- **Subscriber load**: when the outbound budget is exceeded, or CPU without inbound evidence, every subscriber address (IPv4,
  or IPv6 per /56) sending at least the lower of its fair share of the outbound budget and the measured mean gets one step
  coarser per round, so the heaviest are always answered first, up to pause; once clear for `UpClearSeconds` each recovers one
  step per `UpIntervalSeconds`. An address keeps its step across reconnects. Producers are not stepped down for subscriber load; a
  region's need follows only what its (coarser) subscribers can use.
- The region's step is the poorer of the two; its control is that step's parameters with the `[Control]` values.

Controls go out through the session one at a time and at most one per `ControlIntervalMilliseconds`: the next is sent only
after a data message names the previous one (its acknowledgement), the session forgets controls that can no longer be named, and the specification's deadline (2 s plus one frame interval of the older control) is enforced only with
`DeadlineGraceMilliseconds` on top, so the relay never closes a producer for a control it just sent. Per-entity state rates
are the producer's duty and the relay enforces them against the named control's `state_min_interval_ms` (4000); the
policy never changes that value. The per-region dot cap is `Control.MaxEntities` (the producer aggregates beyond it) and the
per-tile cap is `Feed.TileDotCap`.

Each subscriber also has its own step: one step coarser (at most every `SubscriberDownIntervalMilliseconds`) while its
output is above `SubscriberDownPercent` of its budget or a send has been pending for `SlowSendMilliseconds`, one step
richer per `UpIntervalSeconds` after `UpClearSeconds` below `SubscriberUpPercent`. The step combines with its zoom floor field
by field, so it sees the level it gets (6 shows "paused"); a change of its delivered kinds, layout or mode starts the next
epoch with a snapshot. The budget close (1008 after `SlowCloseSeconds`) remains for a subscriber that stays over budget.

## Security and privacy notes

- Keys are stored as SHA-256 digests and compared in fixed time; they are never logged, echoed or put in an error. Use
  `wss://` (TLS at a reverse proxy, as for the tile server) whenever the path from a simulator is not private, because the
  key travels in the upgrade request. Behind a reverse proxy set `TrustedProxies`: otherwise every producer and subscriber
  shares the proxy's address for the per-address limits; the relay logs a warning once when forwarding headers arrive from a
  peer it does not trust. The chain in the configured header (`Listener.ForwardedHeader`) is walked from the right over trusted
  proxies; the other forwarding header is never read.
- Producer message bounds are token buckets with a 10 s burst allowance (a stalled network delivering a backlog is not a
  violation), and producer time may not run ahead of the relay's clock by more than 5 s plus 0.1% of the session's age; a
  relay that did not run (a suspended host, a stall over 2 s) credits every producer with the pause and logs a warning
  (decision R2-2).
- The relay logs region UUIDs and grid coordinates of producer sessions, their close codes and rules, and the sanitized
  `software` string; refused keys at most once per 10 s, without the value. It never logs subscriber or producer addresses,
  keys, or entity data.
- The feed is public and anonymous by design ([ADR 0040](adr/0040-live-map-wire-protocol.md)); privacy rests on the
  producer's opt-outs, which the relay cannot see or repair. An operator delay keeps data sent before an opt-out visible for
  up to the delay plus one batch span; for zoomed-out subscribers a hide can also wait for the next resampled frame, up to
  2 s (gap C-17).
- Decoding is bounded by the message sizes; per-frame counts are checked after decoding, so a hostile keyed producer can
  make the relay allocate about 40 times a message's size transiently (gap C-13). The delay buffer counts decoded size.
- Anonymous work is budgeted per connection: stream starts and messages per second, a relay-wide cap on region streams, and
  no rescan or sort for a kinds-only Subscribe.

## What is provisional

Every value marked provisional above is the specification's default until a measurement sets it; the load tests
([live-map-load.md](live-map-load.md)) set `Quality.CpuPercent` and `Quality.InboundBytesPerSecond` and left the rest. The readings the relay implements where the specification is open are in
[relay-gaps.md](live-map/relay-gaps.md).

## What is not done yet

- The load tests measured the relay on loopback with the stand-in producer on four pinned cores ([live-map-load.md](live-map-load.md)):
  what it found beyond the thresholds is in [load-gaps.md](live-map/load-gaps.md) (stale data in socket buffers, slow readers
  dropped without a close frame, start-up storms at the CPU limit, join waves). The byte budgets are absolute: with more cores raise
  `InboundBytesPerSecond` (about 6 MiB/s per core here) and the CPU budget stays a share; with fewer, lower them. The gauges are
  the relay's own (process CPU, bytes in and out); there is no per-host network measurement.
- The policy does not share encoded frames between subscribers and does not change `state_min_interval_ms`,
  `snapshot_interval_frames`, `max_entities` or the rotation interval.
- No container image, health-check command, systemd unit or TLS listener of its own; TLS is a reverse proxy's.
- The [2D demos](map-demo.md) have browser verification against the relay and
  stand-in. The load numbers come from loopback with stand-in producers, and
  the producer frame budget for Halcyon remains a proposal.

## Tests

`mise run test` (and `mise run test-relay`) runs the relay tests: in process (ephemeral Kestrel, stand-in producers,
subscribers checked message by message with the specification's subscriber model, raw sockets for malformed input) and as
processes (the built executable in a disposable directory, TOML configuration, SIGTERM). `LIVEMAP_RELAY_DLL` selects another
relay build for the process tests; release verification uses it for the extracted archive.
