# 0042. Region labels with a read-only demo MySQL backend

- Status: Accepted
- Date: 2026-11-29
- Kind: Change
- Implementation: `eng/map-demo/backend/`, `eng/demo.py`, browser labels and tests;
  verification below
- Supersedes: [0041](0041-independent-leaflet-demo.md), only its database-free
  limitation for real region details; image-only/sample operation remains
- Superseded by: None

## Context

The owner requested bold labels inside each region's lower-left corner:
`Region name (offline)`, `(N - Rating)`, `X, Y`, where N is the user count.
The owner identified MySQL as the source and explicitly authorized adding a
small backend. Public images alone contain none of this metadata.

## Decision

Keep 0041's HTTP/static-file boundary and tile consumer, adding a small .NET 11
metadata reader outside `Anaximander.slnx`. It references Configuration and the
already pinned MySqlConnector, with no simulator or rendering dependencies.
The Python launcher selects a private config and builds the reader automatically;
the helper returns a public projection over process stdout. Credentials are
read server-side with the existing loader and never appear in process arguments,
HTTP responses or driver-error output. No new operator data is written.

Use bounded read-only MySQL transactions, with a ten-second helper deadline,
five-second command/connection bounds, a 15-second parent process timeout and
five-second in-memory caching under one lock. Both core and routed RDB queries
work with SELECT-only database credentials. No schema migration is performed.

- `estate_map` plus `regions` establish membership and online registration.
  `region_definitions`, when present, supplies the durable name/location of
  an offline member. Missing registration is offline only after a successful
  authoritative read identifies that member. Missing legacy offline metadata
  remains unknown. This is not a simulator health probe.
- Aggregate `agents.agentOnline <> 0` by `currentRegion`; select no individual
  identities, session keys, network addresses or positions. Offline registrations
  have zero current users. Database presence may be stale.
- Fetch `regionsettings.maturity` in each mapped region database using the
  existing core/partial/host:port routing convention. Map 0/1/2 to PG/Mature/Adult;
  do not infer maturity from unreliable registration `access` values.
- Expose only coordinates, name, online state, user count, rating and public tile
  filenames. Failures yield unknown details and a generic warning, preserving
  the map imagery. Never turn a failed read into offline or zero users.

The browser builds labels with DOM text nodes, anchors the three bold lines
eight pixels inside each southwest corner, and polls `/api/regions` every
15 seconds while visible without reloading the map raster. Name search and
the selection card use the same metadata. Keep sample names/status/counts
explicitly synthetic. The sample and `--no-database` remain Python-only.

## Consequences

Real MySQL details require the pinned SDK/runtime and packages at launch; they
need no Halcyon snapshot. This scoped addition supersedes 0041's no-database
restriction while preserving its original read-only public file serving.
It changes neither the application's source/dependencies nor Halcyon's tree.
This is not Brief 03's live subscriber and claims no real-time simulator count.

## Evidence

- User's label request, MySQL clarification and explicit backend authorization,
  2026-11-29.
- [Database compatibility](../database-compatibility.md), existing RDBMap routing,
  and recorded core/region fixtures establish the existing reader conventions.
- Read-only inspection of Halcyon `6d08c8a4`: `database/halcyon-core-base.sql`
  (`agents`, `region_definitions`), core upgrade 8, `halcyon-rdb-base.sql`
  (`regionsettings.maturity`) and `src/Halcyon.Framework/Util.cs` maturity mapping.
  These are evidence sources, not build/runtime dependencies.

### Execution, 2026-11-29

- Metadata helper built in Debug and Release with zero warnings/errors. No
  Halcyon snapshot or simulator reference was supplied or needed.
- `mise run test:demo`: all 8 HTTP/filesystem tests and 5 coordinate/label tests
  passed, including public-field projection and unknown status/count on failure.
- `mise run test:demo:database`: passed against the pinned owned MySQL container
  with SELECT-only helper credentials. Verified two online users excluding an
  offline agent row, zero users for an offline region, its durable name/location,
  core registration taking precedence over a stale definition, routed RDB
  maturity, changed count/rating, legacy missing-definitions fallback, and
  sanitized failure after a table became unavailable. The fixture cleaned only
  its own container and temporary files.
- A read-only query against the configured local developer grid returned 13
  region names, actual Mature ratings and the aggregate user count; no grid
  records or services were changed.
- Chrome verified real data, name search, all three bold lines and the eight-pixel
  southwest inset, 15-second polling, offline formatting, unknown status/count
  after a failed lookup, and region-name text containing HTML without creating
  markup. Desktop 1440×1000 and mobile 390×844 loaded without JavaScript errors;
  the mobile page had no horizontal overflow. Screenshots were inspected.
- Python compilation, JavaScript syntax checks and `git diff --check` passed.
  Main-solution builds and its service integration suite were not rerun: this
  extension changes the isolated demo, not the application service.

## Amendment 2026-11-30 (Brief 04): ocean ring, ocean tile and 1024 px output

The renderer now writes ring tiles around every region, a repeating ocean tile
and 1024 px tiles ([0051](0051-ocean-ripples-near-the-coast-and-a-repeating-far-tile.md)).
The decisions above stand; the demo follows the output:

- Ring tiles, found by position in the hidden `.anaximander.ocean-ring` (version 2),
  are served as tiles and are not regions: not in the catalog's `regions`, sidebar,
  search or labels (tiles carry `ring: true`). The manifest is read by the catalog
  only through a descriptor-relative, no-symlink open with a size cap, and is never
  served; every `.`-prefixed name stays a 404. Registered regions override a stale
  line; an unrecognised manifest hides nothing and warns.
- The browser paints the repeating ocean image under and around tiles, measures
  the tile pixel size for native zoom and canvas resolution, and the layer is
  unbounded (panning is limited instead). Regions the database lists without a
  tile are shown as ocean.
- An estate member with no `regions` row and no `region_definitions` row (the offline
  member of an older core, which the renderer treats as offline and places from
  `by_uuid/<id>`) has no location in MySQL. The helper reports such members as
  `unlocated` (id, name if known, routed rating) to the launcher only; the launcher
  reads `by_uuid/<id>` (`X,Y` text, no symlink, regular file, 64 bytes, 0..16777215)
  and lists the member as an offline region (users 0, name unknown unless defined).
  Membership stays the authority for "is a region"; without a lookup file the member
  is not shown. Neither the id nor the lookup folder is sent to browsers or served.
  The legacy query now left-joins `regions` for the same reason.
- Responses carry ETag/Last-Modified with `no-cache` and conditional 304s; the
  default port falls back to the next free one. Name search accepts a partial name.

Evidence, 2026-11-30: against the development grid's fresh 152-entry output
(13 regions, 64 ring tiles, 150 tiles at 1024 px) `mise run demo` listed exactly
the 13 non-ring tiles as regions, served ring, zoom and ocean tiles and refused
the manifest and `by_uuid`. Headless Chrome 156 (one browser, no real viewer
comparison) rendered the overview, coast, magnified view at device scale 2,
selection, search, boundaries and unrendered/corrupt tile notice with no script
errors and no non-loopback request. `mise run test:demo` passes (15 HTTP tests,
8 coordinate tests). `mise run test:demo:database` passed with a member lacking a `regions`
row (reported as unlocated) and in the legacy schema. On the development grid the
region at 1022,1000 (Map Lab Offline) now shows as `Unknown region (offline)`,
`(0 - Mature)`, with 13 regions and 64 ring tiles; headless Chrome showed it in the
sidebar, label and selection card with no errors.
