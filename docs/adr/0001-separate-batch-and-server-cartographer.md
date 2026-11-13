# 0001. Separate batch and server cartographer

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: `1ee2606`, 2017-01-01 (author date), introduces run-once/server flag
- Responsible brief: 00; preservation and lifecycle work in 01/07
- Implementation: Observed in source at `cb1b245`; not executed in this session
- Supersedes: None
- Superseded by: None

## Context

The README describes a Halcyon map tile generator with parallel processing.
The checked-in solution builds a standalone executable and supporting projects,
separate from Halcyon's simulator. No inspected evidence explains why the
repository boundary was originally chosen or compares alternative deployment designs.

## Decision

Record the existing design: run the cartographer as a separate process. It reads
configuration and grid data, renders ocean and region tiles, composes zoom levels
and performs output cleanup. Batch mode exits after this work. Server mode does
the same initial batch and then listens for region-change notifications.

`ServerMode` defaults false. The existing executable owns composition; the HTTP
project supplies the notification host. Public tile serving is outside the four
notification routes. Retain this separate application boundary during modernization.

## Consequences

Operators can render without a permanently running notification listener.
Parallel region work and shared zoom/output state need coordination. The existing
named wait handle and forced process exit are observed lifecycle mechanisms,
not architectural requirements; brief 07 will replace them. Independence adds
configuration and deployment work; that tradeoff is our assessment, not recovered
author rationale.

## Evidence

- [README](../../README.md), [solution](../../Source/Anaximander.sln),
  [Program.Main](../../Source/Anaximander/Program.cs),
  [defaults](../../Source/Anaximander/Constants.cs), inspected at `cb1b245`.
- `git show 1ee2606` (2017-01-01) changes the flag, sample and control flow;
  `git show 56b5b20` (2017-01-08) wires the server, while explicitly noting
  unfinished details in its message. These show implementation, not production proof.
