# Working on Anaximander2

Read the relevant records in [docs/adr/README.md](docs/adr/README.md) before
changing architecture. Record a deliberate change and update the ADR index in
the same commit as its implementation. Preserve accepted reasoning; use a new
record with reciprocal supersession links when the decision changes.

Work on `modernize/dotnet11` for the modernization. Protect local `.vscode/`,
configuration, assets, maps and caches. Legacy `bin/` mixes binaries and operator
data; use disposable output/workspaces for verification and never clean it.

The solution is currently the legacy `Source/Anaximander.sln`; modernization
ADRs describe selected direction, not a completed port or verified build commands.
Halcyon remains a separate repository. Do not introduce simulator assembly
dependencies or modify its working tree as a side effect of this application's work.
