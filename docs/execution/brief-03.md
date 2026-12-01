# Brief 03 execution

- Owner instruction (2026-11-29): execute the not-yet-implemented briefs (02, 03, 05) from `../anaximander2-design-briefs`, committing logically, one branch per brief. Brief 03 scope is the Anax side, stages A to E; the Halcyon producer and the website stay excluded. Pushing and publication remain owner actions.
- Branch: `brief/03-live-maps`, based on `brief/05-linden-plants` at `0250bb4` (stacked; Brief 03 needs only Brief 01's visibility contract, ADR 0024/0038). Starting HEAD: `0250bb4`.
- Pre-existing dirty files: untracked `.vscode/` only. Protected: `.vscode/`, configuration, assets, maps, caches, legacy `bin/`. Halcyon and viewers are read-only evidence.
- Models: coordinator Sonnet 5.5; Deep stages (A spec, C/D relay) Opus; Coding stages (B, E) Sonnet; reviews fresh Opus.
- External instruction SHA-256 (prefix): Brief 03 `see git log`; README and EXECUTION as in `brief-05.md`.

| Task/stage | Dependencies | Status | Worker and owned paths | Acceptance/evidence |
| --- | --- | --- | --- | --- |
| A protocol and producer spec, conformance vectors | Brief 01 step 1 visibility contract (ADR 0024, 0038) | verified for scope (spec, ADR 0040, 5 vector files; generator `--check` ok; protobuf-net cross-check 288/288; reworked after review; commits `5b1ca01`, `f1be5e7`) | A worker (Opus, high) | self-contained versioned spec + vectors; fresh cold-read review |
| A review | A | done (see Reviews) | fresh Opus, spec cold read | what would you have to guess |
| B codec and stand-in producer | A reviewed | verified for scope (394 tests Debug+Release, 259 vector cases; 23 gaps found and written back into the spec; two vector defects fixed in the generator; no real relay, simulator or browser) | fresh Sonnet, spec only | executable conformance; gap list written back into the spec |
| C relay project and ADR | B + corrected spec | verified for scope except stage E numbers (reviews 02 and 03 fixed; see Reviews); previously: implemented (`d1205fa`, `6b16da2`; build 0 warnings; LiveMap 395, Relay 80 incl. 4 process tests, full container-free suite exit 0; 17 spec gaps C-01..C-17 logged, C-12 fixed; ADR 0045; ADR 0040 accepted; release.py publishes the relay but release verification is NOT done) | Opus, streak with D | separate executable, bounded drop-stale fan-out, auth; wiring |
| D quality ladder, control channel | C | verified for scope (ADR 0046; provisional constants; no load numbers) | same | ladder, hysteresis, overload tests; combined C+D fresh review |
| E load measurement | D + stand-in | verified for scope (docs/live-map-load.md; harness `LiveMap.Load`, `mise run load:live-map`; 4-core relay on loopback vs stand-in producers, scenarios sequential; defaults changed: Quality.CpuPercent 80->60, InboundBytesPerSecond 50->24 MiB/s; 8 relay gaps E-01..E-08 logged not fixed; not verified: real Halcyon producer cost, real network/browsers/TLS; machine was not fully quiet, runs over 3 foreign cores discarded) | Sonnet | numbers recorded in-tree; no claim about simulator cost |

## Contracts and decisions

Owner decisions, 2026-11-29 (on stage A's open items): avatar altitude travels in 4 m bands (position precision, not body height; hides posture); live visibility needs combined alpha of at least 64/255, provisional until a real grid shows a problem; texture alpha summaries are a requirement on the future Halcyon producer (background decode with a cache) and not an Anax-served interface; non-physical scripted movers and attachments are excluded from version 1; a region opted out of everything looks like an offline one; Halcyon has no `SeeAVs` parcel flag, which the spec treats as an avatar opt-out if one is added.

Stage B decisions (coordinator, routine): gaps B-12 (hide timing counts toward the 20/s message bound only; healing snapshot still waits for spacing), B-13 (first frame after a control change spaced by 0.9 x the smaller interval; partial batches end early at 1 s) and B-14 accepted as the worker chose them; vector weakness B-11 is covered by `RuleTests`. Stage C starts from the corrected spec. ADR 0040 stays Proposed until the relay verifies it.

Process: stage A spec cold-read review (fresh Opus) found blocker 1, high 9, medium 12, low 12, nit 5; all fixed except nit N5 (kept with a note); dispositions in `docs/live-map/README.md`; commit `f1be5e7`. No second cold read: stage B's fresh codec worker is the follow-up consumer check. ADR numbers: 0040 live-map wire protocol; 0041 and 0042 were taken by the Leaflet demo prototype; 0043 and 0044 reserved for light-everywhere and the prim size rule; the relay ADR takes the next free number.

## Checks

Stage C checkpoint 2026-11-29: relay and tests committed; packaging change is in `eng/release.py` (`publish_relay`, relay process tests under `--verify`), unverified as a release. Open owner-ish note C-17: resampling for zoomed-out subscribers can delay a hide by 1-2 s (dots at that zoom are sub-pixel); accepted as provisional.

## Reviews

Stage E measured numbers and proposals: see `docs/live-map-load.md`; producer frame budget is a PROPOSAL (protocol encode cost only: 0.37 ms per frame at 1,000 entities, linear) pending Halcyon verification.

- Review 01 (spec cold read, fresh Opus): blocker 1, high 9, medium 12, low 12, nit 5; all fixed or dispositioned (`brief-03-review-01-findings.md`, README dispositions).
- Review 02 (relay C+D adversarial, fresh Opus, `b96eae8`): 0 blocker, 2 high, 7 medium, 8 low, 6 nit (`brief-03-review-02-findings.md`); all fixed except nit N-4 (stage E); dispositions in `docs/live-map/stage-cd-review-dispositions.md`; commit `b3fd3b4`.
- Review 03 (follow-up on the fixes, fresh Opus, `b3fd3b4`): 0 blocker, 0 high, 5 medium (four regressions caused by fixes), 4 low, 4 nit (`brief-03-review-03-findings.md`); all fixed with 16 regression tests that failed before; commit `dc1f6e2`. No fourth review; the worker's own list of what to probe if one more look is wanted is in the dispositions file.

## Handoff
