# 0012. Host the notification contract on Kestrel with bounded updates

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Modernization
- Implementation: Kestrel protocol, authentication, TLS and bounded scheduler tested
- Supersedes: None; historical protocol in 0006 is retained pending implementation
- Superseded by: None; extended by [0100](0100-draw-only-the-regions-that-changed.md): `?force=true`, and 204 also when nothing had to be drawn

## Context

The Nancy host uses static state and delegate BeginInvoke/EndInvoke, which does
not provide a viable modern .NET host. Concurrent region updates share zoom
ancestors and cleanup. The sample's permissive API-key description and source
fallback need a deliberate authentication policy.

## Decision

Use ASP.NET Core minimal APIs on Kestrel with isolated host instances and normal
async handlers. Preserve `/test`, global/region `/maprules`, raw Authorization
keys, camel-case JSON and string enums. A completed successful update returns
204; a queued, discarded or failed update must not return successful completion.
*[Amended 2026-11-29: Environment-only notifications are the one scheduled exception; see
[0037](0037-delayed-environment-renders.md).]*
Retain useful 502 unavailable-handler behavior where callbacks remain.

Require configured nonblank keys in server mode, rejecting missing/whitespace/wrong
keys without logging values. An explicit anonymous development option restricted
to loopback remains Proposed; it is not the default. Validate UUID/body/enums and
size; return 400 for malformed input, 403 for rejected keys and sanitized 500 for
real failures. Define the global Guid explicitly in wire-contract tests rather
than preserving an impossible null assertion on a Guid value.

Bind Domain, Port and UseSSL from their correct keys; default port remains 6473.
Distinguish listening address and advertised URI when required. TLS needs actual
certificate configuration or a documented reverse proxy; UseSSL alone cannot
provision it. Exact TLS configuration surface remains Proposed.

Use an application-owned bounded scheduler, initially with one rendering worker.
Coalesce only when each request awaits work covering all its changes. Capacity,
overload status/retry policy and cancellation/drain mechanics remain Proposed
pending real overlap tests. Moving to 202/job IDs would be a separate protocol
decision, not an incidental host port. Do not adopt Halcyon's separate admin-token
service or launch unbounded tasks per request.

## Consequences

Existing clients retain useful routes and key syntax, with intentional tightening
for blank-key configurations and invalid input. One worker limits throughput but
provides a clear initial boundary for shared output. Contract tests need real HTTP
on ephemeral loopback ports, repeated host lifetimes and overlap/failure cases.
Mock handlers cannot prove database refresh or tile correctness.

## Evidence

- [Historical protocol/defects](0006-http-rules-and-change-notifications.md),
  [Nancy routes](../../Source/RestApi/RestAPI.cs),
  [Program binding/handlers](../../Source/Anaximander/Program.cs),
  [existing tests](../../Source/UnitTests/RestAPI/AuthenticationTests.cs), at `cb1b245`.
- Pending evidence: HTTP serialization/auth/validation/lifecycle tests, nondefault
  binding/URI tests, measured scheduler bounds, cancellation/overload semantics
  and database-backed notification effects. No host port is complete yet.


### Implementation evidence recorded 2026-11-13

Nancy/bootstrapper/enum converter and RestSharp are removed. Isolated Kestrel
hosts use explicit System.Text.Json options, raw-key validation and bounded
single-worker channels. [0018](0018-update-queue-and-output-lease.md) resolves the
previously Proposed queue, overload, TLS and ownership mechanisms without
changing this decision's protocol. [Migration notes](../http-api.md)
record validation tightening and configuration. Real ephemeral HTTP/TLS tests
cover the original useful assertions, all enum names, nondefault binding,
sanitized failures, cancellation, overlap, overload and repeated disposal.
DB notification transition correctness remains 07–08.
