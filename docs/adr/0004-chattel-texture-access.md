# 0004. Use Chattel for texture access

- Status: Accepted
- Date: 2026-11-13
- Recorded: 2026-11-13
- Kind: Retrospective
- Historical evidence: `048b86b`, 2017-03-11 (author date), replaces the local AssetReader
- Responsible brief: 00; dependency bridge and consumer port in 02/04
- Implementation: Legacy Chattel integration observed at `cb1b245`; no asset reads executed
- Supersedes: None
- Superseded by: None

## Context

Terrain and prim coloring need decoded texture assets. Anaximander2 originally
carried an AssetReader project; `048b86b` replaces it with the Chattel package.
The diff establishes extraction/reuse, but a broader rationale for the library
boundary or rejected alternatives was not found.

## Decision

Record the integration: construct Chattel with optional local storage and ordered
groups of upstreams. Commas separate serial groups and ampersands parallel members.
The legacy application constructs WHIP and Cloud Files connectors. Texture uses
Chattel's callback API, AssetTools `ToImage<Bitmap>()`, and CSJ2K registration.

Decoded textures are reused in a static concurrent dictionary. A missing texture
uses fallback colors and is deliberately not cached: the source comment explicitly
says it may become available later. The wait after registration is limited to
60 seconds; this does not prove registration itself is bounded.

## Consequences

Asset access and decoding depend on the library contracts and local-store format.
The existing decoded-image cache has no explicit memory bound or disposal policy.
Modern Chattel has a blocking callback wrapper, so a Task-based consumer port is
needed; retaining the old wait is insufficient. These are present-day findings,
not claimed original design motives. Cloud Files removal is a future migration
change and is not represented as already implemented.

## Evidence

- [Texture](../../Source/Anaximander/Texture/Texture.cs),
  [GetServers/GetConfig](../../Source/Anaximander/Program.cs),
  [legacy packages](../../Source/Anaximander/packages.config), at `cb1b245`.
- `git show 048b86b` (2017-03-11) removes `Source/AssetReader` and adds Chattel;
  `4482fc3` (2017-03-05) implements serial/parallel grouping in the earlier reader.
- `git show c31fa43` (2018-03-04) adds the 60-second wait; its message discusses
  absent responses. Modern [callback contract](../../../halcyon/docs/chattel/adr/0011-first-successful-read-and-callback-contract.md)
  is a separate, later library decision.
