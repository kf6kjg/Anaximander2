# Working on Anaximander2

Read the relevant records in [docs/adr/README.md](docs/adr/README.md) before
changing architecture. Record a deliberate change and update the ADR index in
the same commit as its implementation. Preserve accepted reasoning; use a new
record with reciprocal supersession links when the decision changes.

History belongs in git and decisions in ADRs. Plans, work queues and progress
records do not belong in this repository, and nothing in it may refer to documents
kept elsewhere. Evidence a decision needs goes in its ADR's Evidence section; the
rest goes in the commit message.

Work on `modernize/dotnet11` for the modernization. Protect local `.vscode/`,
configuration, assets, maps and caches. Legacy `bin/` mixes binaries and operator
data; use disposable output/workspaces for verification and never clean it.

The solution is `Anaximander.slnx`, targeting .NET 11. Read
`docs/building.md` for commands and prerequisites, `docs/integration-tests.md`
for service verification and `docs/delivery.md` for release requirements.
Accepted ADRs do not by themselves establish runtime verification.
Halcyon remains a separate repository. Do not introduce simulator assembly
dependencies or modify its working tree as a side effect of this application's work.

Build with `mise run build` and `mise run build-release`. `mise run test` is
container-free; `mise run test:integration` requires Linux x64/Docker and a fresh
publish. The Halcyon libraries are published NuGet packages pinned by the committed
packages.lock.json files (docs/halcyon-libraries.md). Never add simulator refs.
Projects: Source/Anaximander, Configuration, DataReader, RestApi, UnitTests, and the live-map
codec (LiveMap), its simulator-free stand-in producer (LiveMap.StandIn), LiveMap.Tests, and
the separate relay executable LiveMap.Relay with LiveMap.Relay.Tests (docs/live-map-relay.md), and the
load harness LiveMap.Load (docs/live-map-load.md; `mise run load:live-map` needs a quiet machine).
Keep serialized notification ownership, per-file atomic replacement and the
output lease through resource draining. Dispose Skia images deterministically;
caller cancellation must not give late asset reads persistence authority.
Preserve terrain doubles, texture-entry bytes, coordinate/UUID contracts and the
versioned PNG cache boundary. Packaging uses `python3 eng/release.py --version
VERSION --verify` from committed source. A pushed `vX.Y.Z[-pre]` tag runs
`.github/workflows/release.yml` (draft release plus GHCR image, ADR 0084); only the owner tags. CI is GitHub Actions; do not restore
AppVeyor. Publication remains an explicit owner action.
