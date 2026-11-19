# 0006. HTTP rules and change notifications

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: `3a61812`, 2016-08-22; `0a09489`/`ecd611c`, 2016-08-28 (author dates)
- Implementation: Nancy source and five tests inspected at `cb1b245`; tests unrun
- Supersedes: None
- Superseded by: [0032](0032-environment-change-notification.md), only the list of five categories and the rules' event list; the rest of the protocol surface stands

## Context

Server mode accepts notifications and advertises rules describing map-relevant
changes. Nancy provides the existing host and delegates connect it to Program.
Why Nancy was selected is not recorded in the inspected evidence.

## Decision

Record the protocol surface: `GET /test` returns `OK`; `GET /maprules` and
`GET /maprules/{uuid}` return rules; `POST /updateregion/{uuid}` reads a raw
Authorization key and a `changes` array. JSON uses camel-case properties and
string enums. Categories are RegionStart, RegionStop, TerrainElevation,
TerrainTexture and Prim. Default listener port is 6473.

The update route returns 403 for a rejected key, 502 when required delegates are
unavailable, and 204 after its update delegate returns. The author explained
the empty notification response in `0a09489`. The current implementation waits
via BeginInvoke/EndInvoke; completion does not establish that data actually changed.

## Consequences

Keep the useful wire contract while characterizing defects separately. The global
rules test expects null from a Guid-based delegate; this is inconsistent. Program
reads the wrong configuration keys for listener domain/port and logs can disclose
rejected keys. Authentication depends on configuration, including a permissive
null-section fallback; the sample's general permissiveness claim is not verified.

New-region creation and explicit refresh calls in the handler are commented out.
However, Region.GetTerrain/GetPrims perform DB reads during rendering, so those
comments alone do not prove all terrain/prim redraws use stale data. Membership,
moves, stop state and failure/cleanup behavior need actual tests. The existing
static host and fixed-port tests do not establish concurrency or lifecycle safety.

## Evidence

- [Routes/delegates](../../Source/RestApi/RestAPI.cs),
  [JSON bootstrapper](https://github.com/kf6kjg/Anaximander2/blob/cb1b24541fe9557a32b47adc12b7855b0b630e11/Source/RestApi/RestAPIBootstrapper.cs),
  [changes](../../Source/RestApi/DataModels/ChangeInfo.cs),
  [rules](../../Source/RestApi/DataModels/RulesModel.cs),
  [five tests](../../Source/UnitTests/RestAPI/AuthenticationTests.cs), at `cb1b245`.
- [Program handlers](../../Source/Anaximander/Program.cs) and
  [render-time reads](../../Source/DataReader/Entities/Region.cs), at the same baseline.
- `git show 3a61812` (2016-08-22), initial API;
  `git show 0a09489` and `git show ecd611c` (2016-08-28), empty response/string enums;
  `git show 56b5b20` (2017-01-08), server composition with acknowledged TODOs.
