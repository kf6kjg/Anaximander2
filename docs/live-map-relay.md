# Live map relay

The relay is a separate executable, `LiveMap.Relay`, that receives live map frames from simulators (producers) and fans
them out to public map pages (subscribers), as the [live map specification](live-map/README.md) defines and
[ADR 0045](adr/0045-live-map-relay.md) records. It shares no process, configuration file or port with the tile server and
needs no database, asset server or Halcyon snapshot. The Halcyon producer is built in Halcyon; this repository's
simulator-free stand-in producer (`Source/LiveMap.StandIn`) is what the relay is tested against.

Status: version 1.0 of the protocol on both legs, with a **fixed control** for every producer. The quality ladder policy
(when to send a richer or poorer control, raising a slow subscriber's levels) is not implemented yet; see
[What is not done yet](#what-is-not-done-yet).

## Run

Framework-dependent, Linux x64 verified, needs Microsoft.AspNetCore.App 11.0 (as the tile server). From a release archive
the relay is in `Anaximander/live-map-relay/`; from source:

```sh
cp Source/LiveMap.Relay/LiveMapRelay.sample.toml /private/path/LiveMapRelay.toml   # then set [Producers] APIKeys
mise exec -- dotnet run --project Source/LiveMap.Relay -- --config /private/path/LiveMapRelay.toml
# or, published:
dotnet live-map-relay/LiveMap.Relay.dll --config /private/path/LiveMapRelay.toml
```

The configuration is found from `--config PATH`, then `ANAX_RELAY_CONFIG`, then `LiveMapRelay.toml` in the working
directory or beside the executable. Exit codes follow the tile server: 0 success, 1 failure (for example the port is in
use), 2 invalid configuration, 130 stopped by SIGINT or SIGTERM. Logs go to standard output, one line each, UTC.

## Configuration

TOML with five tables; every key is optional except `Producers.APIKeys`. Precedence: defaults, the file,
`ANAX_RELAY__Section__Key` environment variables, then `--Section.Key value` options. Unknown keys, wrong types and
out-of-range values stop the relay with exit 2 and a message that names the setting and its location but never quotes a
value. The [sample](../Source/LiveMap.Relay/LiveMapRelay.sample.toml) lists every key.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Listener.ListenAddress` | `127.0.0.1` | IP address or `localhost` to bind |
| `Listener.Port` | 6480 | Plain HTTP/1.1 port (0 binds an ephemeral port; the bound address is logged) |
| `Listener.PathBase` | empty | Prefix of the live endpoints, for example `/anax` |
| `Listener.TrustedProxies` | empty | Proxy IPs whose `X-Forwarded-For` (rightmost entry) names the client for per-address limits |
| `Producers.APIKeys` | required | Comma-separated raw keys, the same model as the tile server's `/updateregion` |
| `Producers.AllowedRegions` | empty (any) | Comma-separated region UUIDs allowed to publish (others get 403) |
| `Producers.MaxConnections` | 4096 | Producer connections, including handshakes |
| `Producers.AttemptIntervalSeconds` | 5 | **Provisional**: one upgrade per region per address per interval (0 disables) |
| `Producers.RejectedKeysPerMinute` | 10 | **Provisional**: rejected keys per address per minute before 429 |
| `Control.SnapshotIntervalFrames` | 25 | **Provisional** control default |
| `Control.StateMinIntervalMs` | 1000 | **Provisional** per-entity state limit |
| `Control.MaxEntities` | 1000 | **Provisional** per-region dot cap |
| `Control.RotationIntervalSeconds` | 900 | **Provisional** index rotation |
| `Feed.DelayMilliseconds` | 0 | Operator delay before data reaches subscribers |
| `Feed.StaleGraceSeconds` | 10 | **Provisional**: stale time after a producer drops, before the region is gone |
| `Feed.TileDotCap` | 2000 | **Provisional**: dots per subscribed tile before that tile's regions are aggregates |
| `Feed.MaxDelayBufferBytes` | 8388608 | Delayed bytes one region may hold (relay limit, gap C-10) |
| `Subscribers.MaxConnections` | 10000 | **Provisional** total |
| `Subscribers.MaxConnectionsPerAddress` | 8 | **Provisional**; IPv6 addresses count per /64 |
| `Subscribers.MaxTiles` | 64 | `SubscriberWelcome.max_tiles` |
| `Subscribers.MaxRegions` | 4096 | **Provisional** `max_regions` |
| `Subscribers.FirstSubscribeSeconds` | 10 | **Provisional** first Subscribe deadline (4003) |
| `Subscribers.PingIntervalSeconds` | 30 | **Provisional** WebSocket ping interval (0 disables) |
| `Subscribers.PongTimeoutSeconds` | 30 | **Provisional**: no pong in time aborts the connection (gap C-03) |
| `Subscribers.OutputBytesPerSecond` | 262144 | **Provisional** output budget, averaged over 10 s |
| `Subscribers.SlowCloseSeconds` | 30 | **Provisional**: over budget this long, or a send not completed this long, closes (1008) |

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

Upgrade checks run in the specification's order: not ready 503; producer key 403 (an address that has used up its
rejected keys gets 429 first, gap C-02); malformed or nil region UUID 400, unknown path 404; missing subprotocol or not a
WebSocket request 400; region not allowed 403; region held by a live session 409; attempt and connection limits 429 with
`Retry-After`. No WebSocket extension is ever negotiated (`permessage-deflate` offers are ignored, and a frame with a
reserved bit closes 1002).

## Behaviour

- **Producers.** Every message is size-checked while it arrives (refused as soon as it passes its limit), decoded,
  rate-limited and checked with the specification's session model; any violation closes with the specified code and the
  failing message changes nothing. The relay answers the hello with the fixed control. A region is held by one session: a
  second connection gets 409 while the first is live; after 15 s of silence or a close the newcomer takes over and the old
  one is closed 4001. A hello claiming another region's grid coordinates is closed 4005.
- **Feed.** Per region the relay keeps the current live set (or last aggregate), the messages its delay holds, and a short
  window of recent published frames only until every subscriber of the region has been sent them (at most 64 frames and
  1 MiB). No history beyond that. A session that ends or is superseded loses its delayed messages; stale and gone count
  from the disconnect. A producer that ends without a clean close leaves its region stale (status 1) for the grace period,
  then `RegionGone` reason 1; a clean close (1000 or 1001 started by the producer) ends it at once.
- **Subscribers.** The welcome comes first and alone; a Subscribe (zoom 1 to 8, aligned tiles, at most `MaxTiles`)
  selects the regions, at most `MaxRegions` of them, south to north and west to east. The relay numbers every stream
  itself (stream, frame_seq, epoch, t_ms from 0): producer epochs, sequence numbers, clocks, region UUIDs, nonces and
  software strings never reach subscribers, and `hidden` is sent as `removed`. The zoom floor (zoom 3 and 4: 1 s coarse;
  zoom 5 and above: 32 m aggregates every 2 s) and the per-tile dot cap are applied per field; a kinds filter is not a
  quality reduction. Resync starts a higher stream; a new kinds filter starts every stream again.
- **Slow subscribers.** Nothing is queued for a subscriber. One message is in flight at a time; while it is, regions only
  mark themselves changed, and the next message is built from the current state: a coalesced delta relative to what that
  subscriber last received, or, when that cannot be expressed, a snapshot with the next epoch or an aggregate. A slow
  socket delays only itself. A send that has not completed for `SlowCloseSeconds`, or output over the budget for that long,
  closes the subscriber (1008).
- **Shutdown.** SIGINT or SIGTERM stops new upgrades (503), closes every connection with 1001, waits up to 5 s for the
  closing handshakes (aborting what remains), then stops the listener and exits 130.

## Security and privacy notes

- Keys are stored as SHA-256 digests and compared in fixed time; they are never logged, echoed or put in an error. Use
  `wss://` (TLS at a reverse proxy, as for the tile server) whenever the path from a simulator is not private, because the
  key travels in the upgrade request. Set `TrustedProxies` behind a proxy, or every subscriber shares the proxy's
  per-address limit.
- The relay logs region UUIDs and grid coordinates of producer sessions, their close codes and rules, and the sanitized
  `software` string; refused keys at most once per 10 s, without the value. It never logs subscriber or producer addresses,
  keys, or entity data.
- The feed is public and anonymous by design ([ADR 0040](adr/0040-live-map-wire-protocol.md)); privacy rests on the
  producer's opt-outs, which the relay cannot see or repair. An operator delay keeps data sent before an opt-out visible for
  up to the delay plus one batch span; for zoomed-out subscribers a hide can also wait for the next resampled frame, up to
  2 s (gap C-17).
- Decoding is bounded by the message sizes; per-frame counts are checked after decoding, so a hostile keyed producer can
  make the relay allocate about 40 times a message's size transiently (gap C-13).

## What is provisional

Every value marked provisional above is the specification's default until measurement (Brief 03 stage E) or an owner
decision sets it. The readings the relay implements where the specification is open are in
[stage-c-gaps.md](live-map/stage-c-gaps.md).

## What is not done yet

- **Quality ladder policy and automatic controls (stage D).** Every producer gets the same control (level 0 parameters with
  the `[Control]` defaults) and never another one. Sending a new control works (the session model registers it and checks
  later messages against it, deadline included), but nothing decides to. The relay does not ask a producer for only the
  richest level its subscribers can use, does not step levels with hysteresis, and does not raise a slow subscriber's
  levels before the budget closes it.
- No load or overload numbers (stage E). Memory and throughput have been checked only as bounds in tests.
- No container image, health-check command, systemd unit or TLS listener of its own; TLS is a reverse proxy's.
- Not run against a Halcyon producer or a browser subscriber.

## Tests

`mise run test` (and `mise run test-relay`) runs the relay tests: in process (ephemeral Kestrel, stand-in producers,
subscribers checked message by message with the specification's subscriber model, raw sockets for malformed input) and as
processes (the built executable in a disposable directory, TOML configuration, SIGTERM). `LIVEMAP_RELAY_DLL` selects another
relay build for the process tests; release verification uses it for the extracted archive.
