# Working on Anaximander2

Read the relevant records in [docs/adr/README.md](docs/adr/README.md) before
changing architecture. Record a deliberate change and update the ADR index in
the same commit as its implementation. Preserve accepted reasoning; use a new
record with reciprocal supersession links when the decision changes.

Work on `modernize/dotnet11` for the modernization. Protect local `.vscode/`,
configuration, assets, maps and caches. Legacy `bin/` mixes binaries and operator
data; use disposable output/workspaces for verification and never clean it.

The solution is `Anaximander.slnx`, targeting .NET 11. Briefs 03–08 have
passed the SDK, rendering, database, HTTP, configuration, lifecycle and
real-service integration checkpoints. Read
`docs/modernization/sdk-projects.md` for commands, prerequisites and remaining
09 release work.
Accepted modernization ADRs do not by themselves establish a completed port.
Halcyon remains a separate repository. Do not introduce simulator assembly
dependencies or modify its working tree as a side effect of this application's work.

Build with `mise run build` and `mise run build-release`. `mise run test` is
container-free; `mise run test:integration` requires Linux x64/Docker and a fresh
publish. Select HalcyonLibraryRoot and independently trusted HalcyonSnapshotId
explicitly; see docs/modernization/halcyon-libraries.md. Never add simulator refs.
Projects: Source/Anaximander, Configuration, DataReader, RestApi and UnitTests.
Keep serialized notification ownership, per-file atomic replacement and the
output lease through resource draining. Dispose Skia images deterministically;
caller cancellation must not give late asset reads persistence authority.
Preserve terrain doubles, texture-entry bytes, coordinate/UUID contracts and the
versioned PNG cache boundary. Packaging uses `python3 eng/release.py --version
VERSION --verify` from committed source. CI is GitHub Actions; do not restore
AppVeyor. Publication remains an explicit owner action.
