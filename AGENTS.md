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
