# 0022. Standardize the OCI image and lifecycle health probes

- Status: Accepted; partly superseded by 0084
- Date: 2026-11-14
- Kind: Modernization
- Implementation: Docker build, gated GitHub publish workflow, real HTTP/process tests
- Supersedes: None; refines delivery and lifecycle mechanisms in 0014/0018/0019
- Superseded by: None
- Partly superseded by: [0084](0084-release-from-a-version-tag.md), only "publishing requires the explicit dispatch flag": a pushed version tag starts the release workflow, which publishes the image that its verification saved. The separate packages:write job, version/source-SHA tags and owner-provisioned registry stand

## Context and decision

Owner requests a standard published Docker image and Kubernetes-observable server
health. Define GHCR version/source-SHA tags for Linux amd64 from a verified release
archive, pinned runtime base, nonroot account, explicit writable data/private config
mounts and stdout logging. Keep notices/source/snapshot provenance. Build/test
locally and in GitHub; publishing requires the explicit dispatch flag, with a
separate packages:write job. Registry provisioning/visibility is an owner action.

Start the server listener after validation/lease acquisition, before initial DB
and rendering. Provide anonymous sanitized /health/live, /health/startup and
/health/ready status JSON with 200/503. Startup latches only after complete initial
rendering; readiness requires initialization and an available worker and becomes
false during shutdown. Until ready, rules/mutations return 503. Preserve /test.
Probes run outside the bounded work queue and never query remote dependencies.
External outages retain last-good maps without restart loops. No data-freshness,
arbitrary deadlock detection or multi-writer safety guarantee is implied.

## Consequences and evidence

A single Recreate replica owns each output volume. Probe/shutdown budgets are
operator-tuned. Batch operation still needs no listener. Health tests exercise
initializing, active and draining hosts over real HTTP; existing published-process
checks verify unchanged lifecycle/notification semantics. The image integration
option runs the actual installed image app without a host publish mount. See
[container contract and deployment example](../containers.md), Dockerfile,
eng/container-image.py and AuthenticationTests. No registry push or Kubernetes
cluster deployment is implied by local verification.

### Compose refinement (2026-11-14)

The image also declares an exec-form HEALTHCHECK using the application's
standalone --health-check command. It checks local readiness with a three-second
HTTP deadline, no proxy/redirects, normal TLS validation and no configuration/data
side effects. Docker/Compose can inherit it without curl/wget installation.
ANAX_HEALTHCHECK_URL supports alternate ports/TLS. Docker timing defaults provide
30 minutes of initial-render grace; batch operators disable health checks.
This refines the existing image/probe decision without changing endpoint semantics.
