# Working on Anaximander2

Read the relevant records in [docs/adr/README.md](docs/adr/README.md) before
changing architecture. Record a deliberate change and update the ADR index in
the same commit as its implementation. Preserve accepted reasoning; use a new
record with reciprocal supersession links when the decision changes.

Work on `modernize/dotnet11` for the modernization. Protect local `.vscode/`,
configuration, assets, maps and caches. Legacy `bin/` mixes binaries and operator
data; use disposable output/workspaces for verification and never clean it.

The solution is `Anaximander.slnx`; the SDK foundation targets .NET 11.
Brief 03 remains partial until the leaf ports and final build/publish checks pass.
Read `docs/modernization/sdk-projects.md` for commands and known failures.
Accepted modernization ADRs do not by themselves establish a completed port.
Halcyon remains a separate repository. Do not introduce simulator assembly
dependencies or modify its working tree as a side effect of this application's work.
