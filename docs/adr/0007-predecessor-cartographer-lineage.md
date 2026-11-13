# 0007. Preserve evidence from the predecessor cartographer

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: Anaximander `3732acf` (2014-08-05), `5ed856a` (2014-08-18), author dates
- Implementation: Documentation/source comparison only; neither application executed
- Supersedes: None; predecessor and successor records describe different codebases
- Superseded by: None

## Context

The owner identified `kf6kjg/Anaximander` as Anaximander2's predecessor during
the architecture review on 2026-11-13. Its README describes a D/ImageMagick cartographer and explains that
slow, Linux-only PHP scripts and a need to run on Windows Server motivated that
earlier tool. That is evidence about the PHP-to-D step, not the reason for the
later C# implementation. No inspected commit documents why that rewrite occurred.

## Decision

Include the predecessor in this application's architectural evidence. At
`57ddc75def7f68b8917d2844618d86823b285bcc` it is a separate batch executable,
discovers registered regions with SQL, optionally downloads base images from
their `regionImage` HTTP endpoints, composes zoom tiles with D/ImageMagick, and
stages an output directory before renaming it into place. Its integration docs
describe scheduling through cron and serving files with a separate web server.

The zoom code already uses 256-pixel images, zoom 1 leaves, power-of-two aligned
parent origins and reversed image Y coordinates; the default maximum is 8 levels.
Those conventions also appear in [0005](0005-coordinate-tiles-and-zoom-hierarchy.md).
This establishes similar earlier behavior, not a proven line-by-line port.

Distinguish the changes: Anaximander2 renders base tiles from terrain/prim SQL and
Chattel assets and has notification server mode, as recorded in
[0001](0001-separate-batch-and-server-cartographer.md),
[0002](0002-read-core-and-region-databases-directly.md),
[0003](0003-render-terrain-and-oriented-prim-bounds.md) and
[0006](0006-http-rules-and-change-notifications.md). The predecessor's executable
default naming is `%d-%d-%d` (X,Y,Z), so its filename default must not be confused
with Anaximander2's `map-{Z}-{X}-{Y}-objects` default.

## Consequences

The separate generator and zoom conventions predate this C# repository. The
earlier README supplies actual motivation for its own platform choices; it does
not imply current Windows support or justify modernizing back to HTTP tile grabs.
Its documented directory swap is historical behavior, not evidence that
Anaximander2 already publishes files atomically. The predecessor checkout has
local configuration changes and untracked experiments; these were left untouched
and are excluded from claims about committed behavior.

## Evidence

- GitHub repository and default-branch README read on 2026-11-13:
  [repository](https://github.com/kf6kjg/Anaximander),
  [README at inspected revision](https://github.com/kf6kjg/Anaximander/blob/57ddc75def7f68b8917d2844618d86823b285bcc/README.md).
  The remote master SHA matches local `../Anaximander` HEAD; README blob is `568cb93c67197ee13814e93dbe9b8c8ac7ec5a3f`.
- Committed predecessor [main](../../../Anaximander/src/anaximander.d),
  [region discovery/download](../../../Anaximander/src/atilegrabber.d),
  [zoom composition](../../../Anaximander/src/atilezoomer.d),
  [integration docs](../../../Anaximander/examples/README.md), at `57ddc75`.
  `git show HEAD:etc/anaximander.json` was used for sample comments instead of
  the locally edited configuration; untracked `src/atilegenerator.d` was not used.
- In the predecessor repository, `git show 3732acf` (2014-08-05) records SQL discovery
  and downloads; `5ed856a` (2014-08-18) adds zoom composition and `88901f1`
  (2014-08-24) changes the default to eight levels. Original reasons for these
  individual conventions remain unknown.

### Additional author evidence recorded 2026-11-13

After inspecting the predecessor, the author explained the move to Anax-owned
base rendering: better tiles than region servers could produce, theming, fast
execution and no requirement for the region to be online. This is first-person
retrospective testimony supplied on 2026-11-13. It provides rationale for the
change from downloaded region images to independent rendering. It does not claim
an original decision date, measured performance, or a separate reason for choosing
C# over D; the earlier statement about missing commit evidence remains true.

The author subsequently clarified the language choice on the same day: use the
same language as Halcyon to make help from its peers more likely. That hoped-for
help had not materialized, but remains a reason the author values the choice.
This resolves the language-motivation unknown through direct retrospective
testimony, rather than an inferred technical advantage or a newly found commit.
The author also described OBB as a temporary "better than nothing" renderer;
[0003](0003-render-terrain-and-oriented-prim-bounds.md) records that clarification.
