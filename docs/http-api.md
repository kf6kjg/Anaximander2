# HTTP API

RestApi is an ASP.NET Core minimal API host with one bounded asynchronous update
worker. The application owns its host and awaits callback completion and shutdown.

| Request | Contract |
| --- | --- |
| GET /health/live, /health/startup, /health/ready | Lifecycle probes; 200 or 503, sanitized JSON |
| GET /test | 200, plain text OK |
| GET /maprules | Global rules, explicit Guid.Empty callback |
| GET /maprules/{uuid} | Region rules; malformed UUID is 400 |
| POST /updateregion/{uuid} | Raw Authorization key, JSON changes, 204 after successful completion |

JSON uses camel case, including pCodesToIgnore, with named string enums,
null fields and URI strings. All four enum types' names are exercised over HTTP, including `Environment`.

Kestrel starts before the initial render. Rules and mutations return 503 until
initialization completes and during shutdown. Health probes bypass authentication
and the update queue; see [probe semantics](containers.md).

For example, the notification body `{"changes":["TerrainElevation","Prim"]}`
requests a refresh of the named region after persisted data changes.

## Change categories and published rules

The `changes` array accepts these `ChangeCategory` names, spelled exactly:
`RegionStart`, `RegionStop`, `TerrainElevation`, `TerrainTexture`, `Prim` and
`Environment`. Names are case-sensitive; numbers, numeric strings and any other
name (for example `environment` or `EnvironmentUpdate`) return 400 without
scheduling work. Repeated names in one request are collapsed.

`Environment` reports that a region's environment (EEP sky, water or day-cycle
settings) was set or removed. The category is not interpreted by the HTTP layer:
like every other category it joins the same bounded FIFO queue and runs the same
serialized refresh-and-render callback, so an `Environment` request is answered
with 204 only after the region has been re-rendered, and a full queue returns 429.
Whether the render output changes depends on environment rendering being
enabled and implemented; the notification itself is accepted regardless.

The rules at `/maprules` and `/maprules/{uuid}` list the events a simulator
should push in `info.pushNotifyEvents`, using `PushNotifyOn` names:
`ValidatedPrimDBUpdate`, `TerrainUpdate` and `EnvironmentUpdate`.
`EnvironmentUpdate` corresponds to the `Environment` change category. The list is
built in code and is not configurable. Because unknown names are rejected, a
notifier must only send `Environment` after the server advertises
`EnvironmentUpdate`; older Anaximander2 builds answer 400 to it. See
[ADR 0032](adr/0032-environment-change-notification.md).

## Operator configuration

ServerMode requires at least one nonblank APIKeys entry. Comma-separated
configured keys are trimmed. Clients continue to send the raw key in
Authorization, without an imposed Bearer prefix. Missing, whitespace and incorrect
keys get 403. Authentication values and callback exception messages are never
logged by the host; failure responses contain only generic errors. Framework
logging providers are cleared to avoid accidental request/header capture.

The default port is 6473. ListenAddress accepts an IP address or localhost; it
defaults to Domain for existing localhost/IP configurations. Set it explicitly when Domain
is public DNS. AdvertisedBaseUri overrides the public HTTP(S) base URI and can
include a reverse-proxy path prefix. Configure the proxy to strip that prefix.
Without an override, the advertised URI uses Domain, UseSSL and the bound port.

UseSSL=true requires an actual PFX at CertificatePath, optionally with
CertificatePassword. UseSSL alone does not obtain a certificate. For TLS at a
reverse proxy, bind an appropriate internal interface with UseSSL=false and set
AdvertisedBaseUri to the external HTTPS URI. The host does not infer public URLs
from untrusted forwarding headers. Relative certificate/config/output paths
resolve from the process working directory.

## Validation, overload and lifetime

Only nonempty UUIDs and JSON objects with 1–64 named changes are accepted.
Unknown fields, duplicate property names, numeric/unknown enum values, missing
changes and malformed JSON return 400. Canonical ChangeCategory spellings are
required. MaxRequestBodyBytes defaults to 16384; larger requests return 413.
Unavailable callbacks return 502; callback failures return sanitized 500.
An estate UUID absent from the refreshed map fails rather than returning 204.

UpdateQueueCapacity defaults to 32 waiting requests plus one active callback.
A single FIFO worker owns refresh, rendering, zoom and cleanup. There is no
cross-request coalescing and no unbounded per-request Task.Run. A full queue
returns 429 with Retry-After: 1. Retry after at least one second, then use bounded
backoff; a lost response can require an idempotent redraw retry. 204 is tied to
completion, never merely to queue admission.

Client cancellation cancels that work. Disposal stops admission, cancels accepted
work and awaits the worker before releasing rendering/cache ownership and the
output lease. Connected canceled requests receive 503 on shutdown; disconnected
clients cannot rely on any response. An uncooperative callback delays disposal.
Synchronous native codec/disk calls cannot be interrupted midway. Cancellation
does not roll back files already atomically replaced.

Server mode holds .anaximander.server.lock exclusively in MapTilePath until
updates and assets drain. The empty file remains after release. A competing
server for the same local output returns exit code 2; separate directories are
independent. The application awaits host lifetime and forwards SIGINT/host
SIGTERM cancellation; cancellation returns 130. See [configuration and lifecycle](configuration-and-lifecycle.md)
for exit codes and batch output coordination.

## Verification

Run mise run test-http with an explicit verified Halcyon snapshot. The contract
suite uses real HttpClient requests and ephemeral loopback listeners, including
HTTPS, all enum names, both rules forms, malformed input, key rejection,
sanitized errors, capacity-one overload, twenty concurrent serial callbacks,
client cancellation/retry, shutdown draining and repeated host lifetimes.
No external database is used by these contract tests.

The application refreshes authoritative membership before each update and passes
request cancellation into rendering and writes. [Integration tests](integration-tests.md)
cover changed DB rows, region moves, old/new ancestors, removals and stopped regions.
