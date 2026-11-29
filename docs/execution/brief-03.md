# Brief 03 execution

- Owner instruction (2026-11-29): execute the not-yet-implemented briefs (02, 03, 05) from `../anaximander2-design-briefs`, committing logically, one branch per brief. Brief 03 scope is the Anax side, stages A to E; the Halcyon producer and the website stay excluded. Pushing and publication remain owner actions.
- Branch: `brief/03-live-maps`, based on `brief/05-linden-plants` at `0250bb4` (stacked; Brief 03 needs only Brief 01's visibility contract, ADR 0024/0038). Starting HEAD: `0250bb4`.
- Pre-existing dirty files: untracked `.vscode/` only. Protected: `.vscode/`, configuration, assets, maps, caches, legacy `bin/`. Halcyon and viewers are read-only evidence.
- Models: coordinator Sonnet 5.5; Deep stages (A spec, C/D relay) Opus; Coding stages (B, E) Sonnet; reviews fresh Opus.
- External instruction SHA-256 (prefix): Brief 03 `see git log`; README and EXECUTION as in `brief-05.md`.

| Task/stage | Dependencies | Status | Worker and owned paths | Acceptance/evidence |
| --- | --- | --- | --- | --- |
| A protocol and producer spec, conformance vectors | Brief 01 step 1 visibility contract (ADR 0024, 0038) | ready | A worker (Opus, high) | self-contained versioned spec + vectors; fresh cold-read review |
| A review | A | pending | fresh Opus, spec cold read | what would you have to guess |
| B codec and stand-in producer | A reviewed | pending | fresh Sonnet, spec only | executable conformance; gap list written back into the spec |
| C relay project and ADR | B + corrected spec | pending | Opus, streak with D | separate executable, bounded drop-stale fan-out, auth; wiring |
| D quality ladder, control channel | C | pending | same | ladder, hysteresis, overload tests; combined C+D fresh review |
| E load measurement | D + stand-in | pending | Sonnet | numbers recorded in-tree; no claim about simulator cost |

## Contracts and decisions

(Recorded as they are made.)

## Checks

## Reviews

## Handoff
