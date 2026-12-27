# 0018. Serialize completed HTTP updates and hold an output lease through shutdown

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: isolated Kestrel, overlap, cancellation and ownership tests
- Supersedes: None; specifies open mechanisms in 0012 and 0013
- Superseded by: [0100](0100-draw-only-the-regions-that-changed.md), in part: a notification compares and draws only what changed, and batch runs hold the output lease too

## Context

Zoom ancestors and cleanup share mutable output. A successful notification must
mean its callback finished. Client disconnection cannot release renderer
ownership while a callback still runs. Named EventWaitHandle is not portable.

## Decision

Use a bounded FIFO channel with one application-owned worker. Default waiting
capacity is 32, configurable by UpdateQueueCapacity; the active callback is one
additional item. Do not coalesce across requests. Duplicate categories inside one
request can be reduced because every category currently invokes a full redraw.
A full queue returns 429 and Retry-After: 1; clients retry after at least one
second with bounded backoff. Admission is not completion: only a successfully
completed callback returns 204. Failed callbacks return sanitized 500.
*[Amended 2026-11-29: an Environment-only notification is acknowledged when its render is
scheduled and rendered after a window, through the same serialized update path; see
[0037](0037-delayed-environment-renders.md).]*

Link each accepted callback to client disconnection and host cancellation.
Shutdown closes admission, cancels accepted work, then awaits the worker before
disposing the listener and shared rendering resources. Queued canceled work never
invokes the callback. Cooperative active callbacks unwind; an uncooperative
callback delays disposal rather than continuing writes after ownership release.
There is no unsafe timeout that abandons owned writes. DAL/asset/render deadlines
bound cooperative operations; synchronous codec/disk calls finish before release.
A disconnected request has no reliable response; a connected canceled request
during shutdown gets 503. Cancellation is not a transaction across multiple files.

In server mode, hold an exclusive FileStream (FileShare.None) on
.anaximander.server.lock in MapTilePath, acquired before database/render work and
released only after update/cache draining. Retain the empty file to avoid an
unlink/recreate race. Independent output directories may run independently;
this is a local filesystem lease, not a distributed lock for network filesystems.
Batch concurrency against an active server remains an operator responsibility.

Use explicit PFX CertificatePath/CertificatePassword when UseSSL=true. Public DNS
and proxy prefixes can be advertised through AdvertisedBaseUri independently of
an IP/localhost ListenAddress. Reverse-proxy TLS uses UseSSL=false internally.
No automatic certificate provisioning or anonymous mutation mode is selected.

## Consequences

The queue bounds retained update work and one worker prevents overlapping
callbacks. Retry may repeat work if a client loses a completed response, so
callbacks must remain redraw operations. Operators must configure keys and TLS
deliberately. This mechanism does not settle TOML migration, moves across old/new
zoom ancestors or estate-removal orchestration.

## Evidence

[HTTP tests](../../Source/UnitTests/RestAPI/AuthenticationTests.cs) use real
ephemeral Kestrel listeners: 20 concurrent requests remain serial, capacity-one
overload returns 429, client cancellation permits a subsequent retry, shutdown
cancels active/queued requests, and disposal waits even for a disconnected
uncooperative callback. Repeated hosts release ports. A generated certificate
exercises actual HTTPS without changing global certificate validation.
[Program](../../Source/Anaximander/Program.cs) binds keys correctly and owns the
lease until final disposal. [Migration notes](../http-api.md)
describe wire differences and remaining integration work.

### Integration evidence recorded 2026-11-14

The owner/lease policy is retained. [0019](0019-typed-configuration-and-incremental-refresh.md)
adds committed-coordinate retries and current-child ancestor composition; actual
changed-row notifications and cancellation during a locked terrain DB read are
now exercised in child processes. Listener StopAsync has an explicit 30-second
deadline after worker drain; no timeout abandons accepted writes or releases the
output lease early. Independent output-directory leases remain concurrent.
