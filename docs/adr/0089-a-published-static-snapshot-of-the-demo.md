# 0089. A published static snapshot of the demo

- Status: Accepted (owner request, 2026-12-20; the export recorded, then amended with the
  export review's fixes, the committed-code rule and the deployment, and then with the release trigger, the names-from-database decision and the deployment
  review's fixes)
- Date: 2026-12-20
- Recorded: 2026-12-20
- Kind: Change
- Historical evidence: Not applicable
- Implementation: the export. `eng/demo_export.py` (the export), `eng/demo_credits.py` (the credits file and page), `eng/demo.py` (`--export`,
  `--credits`, `page_policy`, the credits routes), `eng/map-demo/site.js` (new: where the pages find their files, static mode, the footer), relative
  addresses and static mode in `index.html`, `view3d.html`, `app.js`, `view3d-page.js`, `region-directory.js`, `region-list.js`, `leaflet-view.js`,
  `classic-view.js`, `destination.js`, `labels.js`, `style.css`; the notices of `third-party/ThreeJS/` and `third-party/3DTilesRendererJS/`. Tests: the
  `ExportTests` of `eng/test-demo.py`, `eng/map-demo/site.test.js`, and `eng/test-demo-static.mjs` (run by `mise run test:demo:browser`). The deployment:
  `eng/pages_snapshot.py` (new: pack, verify and assemble a data snapshot), `.github/workflows/pages.yml` (new), `eng/pages/demo-data.json` (new: the
  pin, empty), `--data-only` and `--allow-modified` in `eng/demo.py`, the review fixes in `eng/demo_export.py`, `eng/demo_credits.py` and `site.js`,
  `docs/map-demo.md` ("Public snapshot"), a commented README placeholder; tests in `eng/test-pages-snapshot.py` (new, run by `mise run test:demo`)
  and `eng/test-demo.py`. The release trigger: the `gate` command, `read_pin`, `download`, `check_data` and the data-name pattern in `eng/pages_snapshot.py` and
  `eng/demo_export.py`, the trigger, gate, outputs and concurrency of `.github/workflows/pages.yml`, the refresh steps in `docs/map-demo.md`; tests in
  `eng/test-pages-snapshot.py`. Saved region names: `eng/demo_regions.py` (new: the saved document), `--save-regions`, `SavedDetails`, `saved_details`, `page_catalog` and
  the two failure kinds of `MetadataReader` in `eng/demo.py`, the source choice of `export_main`, `owns_checkout` in `eng/demo_export.py`,
  `docs/map-demo.md` ("Saved region details"); tests: `SavedRegionsTests` in `eng/test-demo.py`. The site is not deployed: the workflow has not run, Pages is not enabled and no data snapshot is attached or pinned
- Supersedes: in part, [0041](0041-independent-leaflet-demo.md): "This is a local demo, not a production static host" now holds for the launcher
  only; a separate export produces a site that is published
- Extends: [0052](0052-linked-2d-map-demos.md) (the linked viewers, their links and the launcher's loopback boundary) and
  [0073](0073-threejs-and-3dtilesrendererjs-replace-cesiumjs.md) (the 3D page and its Content-Security-Policy)
- Superseded by: in part, [0103](0103-the-public-demo-on-cloudflare-r2.md) (2026-12-28): "Deployment", "Release trigger", the data-only export and the public address. The site is published to Cloudflare R2, not GitHub Pages, and
  by a command, not a workflow. In part, [0104](0104-a-front-page-and-update-pages-for-the-public-demo.md) (2026-12-28): the 2D map is `map.html`, and `index.html` only when the site has no front page
- Extended by: [0096](0096-ktx2-pictures-and-quantized-structure-meshes.md): the snapshot also carries the texture worker and its transcoder with their notices, checked against the recorded hashes; [0104](0104-a-front-page-and-update-pages-for-the-public-demo.md): a site can have the publisher's own front page and update pages

## Context

The demo's three viewers (Leaflet, the Classic World Map and the 3D page) can be seen only by building the project and running `mise run demo`
against a rendered map folder. The project wants a public page with real tiles and the 3D page, at `https://kf6kjg.github.io/Anaximander2/`, with
nothing to install. GitHub Pages serves files only: no server code, no headers chosen by the site, and a project site lives under a subpath.

Everything the viewers fetch can already be a file, except the live feed: the catalog (`/api/map`), the region details (`/api/regions`, polled
every 15 s, and every 2 s for the synthetic sample), the launcher's options (`/api/demo`), the allowlisted tiles, the read-only `3d/` files and
the vendored libraries. The live feed needs a relay, which a static site cannot have.

The launcher's boundaries were justified as a loopback, read-only tool (0041, 0052), and 0059's widened policy as "a loopback-only, read-only
tool". The three.js page (0073) already narrowed that policy to `script-src 'self'` with the import map's hash and `blob:` images.

The owner answered (2026-12-19) which content goes public: a purpose-built showcase grid of the owner's own, with code-generated
content and downloaded CC0 and CC BY models and textures. CC BY requires its authors to be named where the render is published, so the publisher
supplies a credits list beside the render. The showcase is planned at about 115 regions.

## Decision

**A static export, not a new site.** `python3 eng/demo.py --export DIR --maps MAPS --render-commit SHA [--rendered DATE] [--title TEXT]
[--credits FILE] [--config TOML]` writes a snapshot of one map folder's public output and the unchanged viewers to `DIR`, which must be absent or
empty and outside the map folder. The launcher stays loopback-only and its behaviour is unchanged; the export shares its code (the catalog, the
allowlists, the no-follow opener) rather than restating its rules. It refuses `--sample`, `--live`, `--relay-url`, `--sprites`, `--grid-url` and
`--port`, and reads region names from a database only when `--config` is given explicitly.

**What a snapshot holds, and nothing else.**

- The pages `index.html`, `classic.html` (the Leaflet page under the Classic name, as the launcher's `/classic` is) and `3d.html`, the launcher's
  static list of scripts and styles less the live-activity modules, and the vendored libraries, each with its licence and notice beside it
  (three.js and 3DTilesRendererJS: `LICENSE` and `NOTICE.md`; Leaflet: `LICENSE` and `provenance.json`). The 3D engine must be the recorded build
  and Leaflet must match its recorded hashes, or the export is refused.
- `api/demo.json` (`static: true`, no grid address, no feed, `credits` when a list was given), `api/map.json` and `api/regions.json`, built by the
  launcher's catalog code (ocean-ring tiles stay imagery; the hidden ring manifest and `by_uuid/` are read, never copied) and projected to
  positions, tile file names, region names and ratings. **No user counts and no online state**: a snapshot of a grid's presence is wrong the moment
  it is taken. **Only rendered regions**: the launcher also lists a region its database knows but the render lacks, and on a snapshot that list
  would publish which regions were online at export time. No identifiers, configuration, connection settings or warnings. A catalog with a
  ring-manifest warning or a database warning is refused rather than published wrong.
- `tiles/`: exactly the catalog's tile files and the ocean image.
- `3d/`: `tileset.json` and exactly the files it and the look file it names reference. Every `uri` and every string that is or looks like a file
  name must be a name the launcher serves (the content-addressed tiles, the look file, the water normal map, the ocean tile) and must exist; an index
  naming anything else (a path, a URL, another index, itself, a missing file) refuses the export. Superseded content-addressed files stay behind.
  The index and the look file are published byte for byte, so each may hold **only the fields the renderer writes** (`Tiles3D/Tileset.cs`,
  `Environment/AerialLookFile.cs`), and each string field only the shape the renderer gives it (`asset.version` `1.0` or `1.1`, `generator`
  `Anaximander2`, `refine`, the ocean's `kind` and `source`, the look file's `format` `anaximander-aerial`; the file-name fields are checked as
  names). An operator's note, a path or an identifier added by hand or by another tool refuses the export instead of being published.
- `build.json`: the render's date (given, or the newest tile's local date), the commit that rendered it (given: the render does not record it), the
  commit that exported it, and the repository URL. **The export runs only from committed code**: if its own source (`eng/demo.py`,
  `eng/demo_export.py`, `eng/demo_credits.py`, `eng/pages_snapshot.py`, `eng/map-demo/`, `third-party/`; untracked files included, the ignored
  vendored libraries checked by hash instead) differs from `HEAD`, or the commit cannot be read, the export is refused, because the record would
  name a commit that did not write the snapshot. `--allow-modified` permits it for local tests; the record then says `exportModified: true`, and
  the publishing step refuses such a snapshot. Nothing in the published pipeline passes the flag.
- With `--credits FILE`: `credits.json` (the parsed entries written again, so nothing the check did not read is published) and `credits.html`.

**Written whole or not at all.** The tree is written into a hidden sibling of `DIR`, checked, and renamed over `DIR` in one `rename(2)` (which
replaces an empty directory), so a refused or failed export, a failed rename included, leaves `DIR` as it was. The check walks what was written:
no link, no `.`-prefixed name, no `by_uuid`, exactly the planned files, and no UUID in any file that came from the map folder, the database or the
build record, nor in its JSON and HTML files a bare 32-digit hex identifier (either case, bounded so longer hex such as hashes and the plant colour
tables is not one). The credits are the publisher's own text and the vendored libraries are third-party code, so they are not scanned. The map
folder is never written, and is read without following links: a linked `3d/` folder, index, look file or tile refuses the export with a message
that says so.

**The credits file** is a JSON list of one or more objects with exactly `title`, `author`, `authorUrl` (optional), `sourceUrl`, `licence`,
`licenceUrl` and `changes` (optional), each non-empty text without control, format (bidirectional overrides and isolates, zero-width marks,
byte-order marks), surrogate, private-use or unassigned characters or line and paragraph separators, which could reorder or hide what a credit says.
URLs must be absolute `https:` with a host and no user name or password, whitespace, backslash or any of those characters. A file that is not that shape, a missing required field, a repeated key, an unknown field or another
scheme stops the export (and the launcher) before anything is written or served. Every value is HTML-escaped in the page and every link carries
`rel="noopener noreferrer"`; the page runs no script and has its own policy (`script-src 'none'`). The renderer never reads this file. The launcher
takes the same option and serves the same page at `/credits.html` (and `/credits.json`), with `credits: true` in `/api/demo`; without it nothing
changes.

**Relative addresses.** Every address in the pages and scripts is relative to the page (the stylesheets, scripts, the import map's targets as
`./vendor/...`, `api/...`, `tiles/...`, `3d/...`), so one set of pages works at `/` and under a subpath. The 3D page resolves the tileset's address
against the document (`new URL('3d/tileset.json', document.baseURI)`), because the loader resolves tiles against it. The two hosts differ only in
names: the launcher answers `api/map` and the routes `/classic` and `/3d`; a snapshot has `api/map.json`, `classic.html` and `3d.html`. Each
exported page carries `<meta name="anaximander-static-site">`, which `site.js` reads before anything is fetched to choose the names. The links
between viewers use the launcher's routes locally (unchanged) and the `.html` names in a snapshot, so they do not depend on Pages serving
`NAME.html` for an extensionless `/NAME`; a page reached that way (`/Anaximander2/classic`) still knows it is the Classic World Map.

**Static mode.** `static: true` in `api/demo.json` turns off what needs a server: the 2 s sample poll and the 15 s region poll, Refresh, live
activity and the People switch (a snapshot's options carry no feed, and static mode drops one if a file names it), Open in viewer and Copy location
link (no grid address is published), and user counts and online state (labels and the list show the name, the rating and the coordinates). The
3D page also reads its tileset index once instead of every 60 s. A page with the static marker whose options cannot be read stays static.

**Footer.** In static mode all three pages show "Rendered DATE from commit SHORT", linking to the commit, from `build.json` (date, hex commit and
an `https:` repository are checked before use), and a Credits link when the export was given a credits list. With a list, the export also writes
that link into the page itself, so the attribution is there without JavaScript.

**Policy as a meta tag.** A static host sets no headers, so each exported viewer page carries the launcher's Content-Security-Policy as a
`<meta http-equiv>` tag, first in the head: `default-src 'self'; script-src 'self'` (plus, on the 3D page, the hash of its import map, computed from
the exported page); `style-src 'self' 'unsafe-inline'; img-src 'self' data:` (plus `blob:` on the 3D page); `connect-src 'self'; base-uri 'none'`.
`frame-ancestors` is left out because a browser ignores it in a meta tag (and reports it); a read-only public map that can be framed is accepted.
`X-Content-Type-Options` and `Cache-Control` cannot be set either; the pages do not depend on them. The launcher keeps its headers. The exported
pages' description says what they are (a read-only snapshot), not the launcher's "local".

**Deployment.** Tile data is never committed to git: every refresh would add tens to hundreds of megabytes of binaries to history for
good. Instead the owner exports the data part of a snapshot (`--export DIR --data-only`: `api/`, `tiles/`, `3d/`, `build.json`, `credits.json`),
packs it with `python3 eng/pages_snapshot.py pack DIR ARCHIVE` (which checks it first, and writes the same bytes for the same folder: sorted
names, no owners or times, fixed modes, gzip without a time), attaches the archive to a GitHub **prerelease in the `demo-data-*` tag namespace**, so
it is not taken for an application release, and commits its URL, size and SHA-256 in `eng/pages/demo-data.json`. The pin is committed empty, so
the workflow refuses until the first snapshot is pinned.

`.github/workflows/pages.yml` runs on **`workflow_dispatch` and on a published release** (see "Release trigger", below), and on nothing else:
never a push, a pull request, a schedule or another workflow. Its actions are pinned by commit (`actions/checkout` as `build.yml` pins it,
`actions/upload-pages-artifact` v5.0.1 and `actions/deploy-pages` v5.0.1; both workflows should move off checkout's Node 20 major together, so
they stay on one commit meanwhile). The workflow's token is
`contents: read`; only the deploy job has `pages: write` and `id-token: write` (0062's posture), and the checkout keeps no credentials. The build job
fetches the vendored libraries (checked against their recorded integrity) and runs `pages_snapshot.py build`, which downloads the pinned asset
(only a `https://github.com/OWNER/REPO/releases/download/demo-data-*/NAME.tar.gz` URL; redirects are followed because the hash, not the host, is what
is trusted), refuses a size other than the pinned one or a digest other than the pinned SHA-256, and only then reads the archive: member by member,
never through tarfile's own extraction, refusing a link, a hard link, a special file, an absolute or `..` or `.`-prefixed name, a repeated name, a
name a snapshot's data does not have, and more than Pages' 1 GB. It then checks that the contents agree with each other the way the export writes
them (the settings are static with no feed or grid address; the catalog lists exactly the tiles held, each under a valid ASCII tile name whose
zoom, x and y are numbers in that name and on the tile pyramid's grid; each region has only public fields, its file is the listed non-ring tile at
its own position, and its name, rating and the catalog's title hold no control, format, separator, surrogate, private-use or unassigned
character; the tileset, under the export's own field rules, names exactly the 3D files held; the credits are the checked list, present exactly
when the settings say so; the build record names a commit and was not exported from modified code), adds this commit's viewer files exactly as the export
writes them, and writes the site through the export's own checked, all-or-nothing writer. The same steps run locally as `pages_snapshot.py
assemble`, a preview of what the workflow would publish. The viewers therefore come from the commit the workflow runs, and the data from the
pinned snapshot; `build.json` keeps the commit that exported the data. The download follows a redirect only to an `https:` address (a custom
redirect handler checks every hop, not just the last), and the pin's owner and repository segments are names (never `.` or `..`) that must equal
`GITHUB_REPOSITORY` when the runner sets it, so a pin cannot point at another repository's asset. Tile names are matched as ASCII only
(case-insensitive matching alone lets the Kelvin sign and the long s through).

**Release trigger (owner 2026-12-20).** Publishing a release is itself an owner action, so the workflow also runs on `release: types:
[published]`, in addition to `workflow_dispatch`; this amends the earlier manual-only rule. A release run deploys only when all of these hold,
otherwise it ends successfully with a `::notice::` and no deploy:

1. The release is not a prerelease (a coarse job-level `if` skips the run, and the gate checks the flag again). The `demo-data-*` prereleases that
   carry the data, and release candidates, therefore never deploy.
2. Its tag is exactly `vMAJOR.MINOR.PATCH` (ASCII digits, lower-case `v`, no suffix; `V1.2.3`, `v1.2.3-rc1`, `v1.2`, `vendor-x`,
   `demo-data-2026-12-20` and anything with shell metacharacters are refused).
3. That tag is the highest such tag in the repository, compared as versions (so `v1.2.10` is above `v1.2.9`), so publishing an older line's patch
   never deploys older viewers over newer ones. This is the default chosen for a case the owner did not specify; other tags do not count,
   and the checkout fetches the full history with every tag (`fetch-depth: 0`, read-only) for the comparison, because a shallow
   checkout is not documented to bring every tag. A release whose tag is not among the fetched tags fails
   rather than guessing.
4. A snapshot is pinned. An all-null pin on a release run is a notice, because a release must not fail just because the demo has no data yet.
   A manual run with an all-null pin still fails (the owner asked for a deployment). A malformed or partly filled pin, and a download that does
   not match the pin, **fail** on every kind of run: they are mistakes, not the absence of a snapshot.

The decision is code, not shell: `python3 eng/pages_snapshot.py gate`, the first build step, which the tests exercise. The tag reaches it only as
`env: TAG: ${{ github.event.release.tag_name }}` and a quoted `"$TAG"` argument, never as an expression inside `run:` (a tag name may hold shell
metacharacters, and `${{ }}` is substituted before the shell parses the line); a test refuses any `${{` inside a `run:` line. The notice quotes the
tag as an escaped ASCII string. The gate appends `deploy=true|false` to `GITHUB_OUTPUT`; the build job exposes it as its output and its later
steps wait on it; the deploy job has `needs: build` and `if: needs.build.outputs.deploy == 'true'`, and holds the `concurrency` group (`pages`,
`cancel-in-progress: false`), so a skipped release run, which never reaches the deploy job, cannot cancel a pending real deployment, and a running
deployment is never cancelled. Two runs can still build at once; only deployments are serialized.

The trigger moves the deployment from "whoever can run a workflow" to "whoever can publish a release from a `v*` tag", so the repository settings
carry two requirements, recorded in `docs/map-demo.md` as owner actions: the `github-pages` environment restricts its deployment branches and tags
to `master` and `v*` tags, and a tag ruleset limits who can create `v*` tags. Two GitHub behaviours are accepted: `published` does not fire when a
prerelease is edited into a full release (`released` does; the owner runs the workflow by hand then), and a release created by a workflow with
`GITHUB_TOKEN` starts no runs, so the owner's publishing of the release is what deploys. A release run builds from its tag's commit, so the pin
must be committed before the tag.

**Region names from the showcase database (owner 2026-12-20).** The showcase export reads region names and ratings from the showcase database: the
refresh steps pass `--config <showcase configuration>` explicitly, as the export already required for any names (an export never picks a
configuration up on its own). Presence (users, online state) is still never exported.

**Region details saved with the render (owner direction 2026-12-21; amends the paragraph above).** The owner's showcase grid will be part of the
GitHub Pages demo, and its names live only in the grid's database. Reading them at export time has two faults: the grid must be running for every
preview and export, and names read later need not match the render (a region renamed or re-rated since). So the names are read once, at render
time, and kept beside the render: `python3 eng/demo.py --save-regions --maps DIR --config FILE` writes `DIR/regions.json`, a versioned document,
`{"format": 1, "regions": [{"x", "y", "name", "rating"}, ...]}`, and nothing else: no identifier, user count, online state, host or connection
datum, and only the regions the render drew (an offline member with no location is placed by the `by_uuid` lookup, as the page does). It is written
atomically (a temporary file beside it, flushed, renamed); a failed read exits non-zero and leaves an existing file as it was, as does a render
that no database region matches (a wrong `--config`). The renderer's own cleanup deletes only files named by the tile format, so the file is not
touched by it; the launcher serves it nowhere and the export never copies it (a snapshot's `api/regions.json` is a different file, built by the
catalog as before).

*Amended 2026-12-22 (owner): the grid's own name is saved in the same file (`grid`, optional), asked of the grid at `--grid-url` (`get_grid_info`) or given with
`--title` when the render is saved, and is the maps' title in the launcher and the export, with no grid running. The launcher asks a running grid only when none was
saved. The answer is untrusted text: size limit, no document type, no redirect, no invisible characters.*

The file is read strictly wherever it is used (a regular file in the map folder opened without following a link, at most 16 MiB, exactly the two
levels of keys, whole-number positions that are unique, and names and ratings with no control, format, separator, surrogate, private-use or unassigned
character, the rule `pages_snapshot.py` applies to the published names). Where names come from, in order: **the launcher** uses a live database read
when it succeeds, and otherwise (no `--config`, `--no-database`, or a failed read) the saved file, with online state and user counts `null` (unknown,
never zero or offline) and a short notice that the details are saved ones, shown on the page's warning line; an invalid file is ignored with a warning
on the console. **The export** with `--config` reads the database as before and still refuses if that read fails: there is no silent fallback to older
names. Without `--config` it uses the saved file when there is one (an invalid file refuses the export; with `--config` the file is not read), and
with neither it exports positions only, as before. It says which source it used. Presence is never exported from any source.

The two ways region details fail are told apart, because they are fixed differently: dotnet was not found or the helper did not build (the page
and the console say so, and the console says to run through `mise exec --`), and the helper ran but the database could not be read. Neither names a
path, a host or a driver message. The first is what the showcase hit: its demo step ran `python3 eng/demo.py` where dotnet is on the PATH only
through mise, every region read "Unknown region", and the page blamed the database configuration.

An export records the commit that wrote it, and refuses uncommitted export source. A `git archive` snapshot has no `.git`, and one inside another
repository (the showcase keeps each render's source under its own git-ignored `artifacts/`) was given that repository's `HEAD` by `git -C ... rev-parse`,
which looks upward, and a clean status (the watched paths are ignored there; checked on a scratch repository): a snapshot recorded as exported from a
clean commit that is not Anaximander's. The
export now records a commit only from a checkout that is itself the top of its work tree (`owns_checkout`); anything else is refused (and under
`--allow-modified` records no commit). The showcase therefore exports from a clean clone of Anaximander2's commit, not from the render's snapshot.

## Consequences

- The public site's content is whatever map folder the publisher exports; the format already carries only derived render values (0064, 0068,
  0069) and the instanced Linden plant models (0080). What remains is permission for the content, which the owner's answer settles with the
  showcase and its credits.
- No live activity on the public site (deferred).
- A snapshot's region names are published when the export is given a database or the render's saved details; without either the regions have
  positions only. The showcase saves them at render time (owner direction 2026-12-21), so a snapshot can be made with its grid down and its names
  match the render; the cost is one more file in the render's folder to keep with it, and names read after the render are not seen unless the render
  is saved again.
- Deployment is an owner action by two routes (a manual run, a published release); the second is only as safe as who can create `v*` tags and
  deploy to the `github-pages` environment, which the owner configures.
- Size decides whole render or subset: the 3D output grows with the regions and their plants, and Pages limits a site to 1 GB (see Evidence).
- The exported pages differ from the launcher's only by the two meta tags, the description and, with credits, the footer's link; the tests
  compare them.
- Refreshing the public demo is: render, export the data part, pack, attach to a `demo-data-*` prerelease, commit the new pin, run the workflow
  (`docs/map-demo.md`, "Public snapshot"). Each step is the owner's; the data stays out of git history and is verified by hash.
- A renderer change that adds a field to the tileset index or the look file must add it to the export's allow-list, or exports refuse.

## Evidence

- `eng/test-demo.py` `ExportTests` (6 tests) on an owned fixture with presence, extra database fields, a lookup file, a ring manifest, hidden and
  cache files, a symlinked tile and superseded 3D files: the written tree has no `.`-prefixed name, no `by_uuid`, no link and no configuration,
  cache or superseded bytes; its tiles are exactly the catalog's; every name in the exported index resolves to an exported file and nothing else is
  in `3d/`; no UUID in any page, JSON or image; no `users`, `online`, `password`, `agentUUID` or `id` key; each viewer page carries the meta policy
  (equal to `page_policy`, `connect-src 'self'`, no `frame-ancestors`, the hash only on the 3D page), the marker, only relative addresses and the
  credits link; the credits page escapes and isolates its links. Refusals that write nothing: a non-empty output, an output inside the map folder, a
  missing referenced file, an index naming `../private.toml`, a subfolder, a URL, another index or itself, an unreadable ring record, a database
  warning, an identifier in a region name, a non-hex render commit. 19 malformed credits files (not JSON, not a list, empty, a missing title, author,
  source URL, licence or licence URL, an empty author, `http:`, `javascript:`, `data:`, credentials, a space, a scheme-relative URL, an unknown
  field, a repeated key, a number) each stop the command line before anything is written. The launcher serves the same credits page only when
  given one.
- `eng/map-demo/site.test.js` (4 tests): the launcher's names, the footer's validation, static mode dropping a feed and a grid address, labels
  without presence.
- `eng/test-demo-static.mjs` (headless Chrome with SwiftShader, served by `python3 -m http.server`, which sets no headers, at `/Anaximander2/`):
  the fixture export, and the development grid's saved render of commit `3a0c3d61` (14 regions, PNG 2D tiles,
  read-only; exported without names, since the grid's database was down, and with a two-entry test credits list). Both passed: Leaflet, 3D and
  Classic loaded under the subpath; Leaflet to 3D to Classic to Leaflet kept the location within a metre; Refresh, live controls and the hand-off
  were hidden; labels showed no users or online state (on the fixture: `Harbor1000, 1000 · (General)`); the footer named the render and linked the
  commit and the credits; the 3D page with `?reload=1` read its index once in five seconds; and over the visit (180 requests for the fixture, 285 for
  the development grid) no request failed, none left the subpath, none was a WebSocket or `api/regions`, and the console reported no error, so no
  Content-Security-Policy violation.
- Exported size, development grid render `3a0c3d61` (2026-12-20): **399 files, 159.5 MB**. 2D: 187 files, 77.2 MB (PNG: 14 region tiles 4.4 MB,
  80 ocean-ring tiles 43.6 MB, parents 28.7 MB, ocean image 0.5 MB). 3D: 134 files, 78.4 MB (the index and the 133 files it names; plants 63.9 MB).
  Viewers and libraries: 3.9 MB. The 2026-12-19 measurement of the same grid with JPEG 2D tiles was 11 MB of 2D.
- Showcase extrapolation (about 115 regions), scaling per region from these 14: 3D 78.4 / 14 x 115, about **640 MB** (it follows plant density,
  most of it); 2D about 90 MB as JPEG (11 MB / 14 x 115), or up to about 630 MB as PNG if every tile scaled with the regions (the ring scales with
  the coast rather than the area, so a compact grid needs fewer). So the whole showcase fits Pages' 1 GB only with JPEG 2D output (about 0.75 GB,
  little margin); with PNG 2D, or denser planting than the development grid, publish a subset or measure the real render first.
- Checks, 2026-12-20: `mise run test:demo` (36 Python tests, 289 Node tests), `mise run build` (0 warnings), `mise run test` (438, 160 and
  1975 passed). In `mise run test:demo:browser` the 2D suite passed; its 3D check lost Chrome's GPU process at the structure-caustics
  block in all three attempts, and the unchanged base commit `3a0c3d61` fails the same way at the same block on this machine, so that failure
  predates this change and is not evidence about it.
- Not verified for the export: a real Pages deployment (whether Pages serves `NAME.html` for `/NAME` is not relied on), a phone, and the showcase render.
- Export review fixes, with tests in `eng/test-demo.py` (`ExportTests`, now 12 tests). The index and look-file allow-lists refuse an operator's note, a
  path, a bare identifier and another `format` in the look file; an identifier field (hyphenated, and hyphenless upper case) in the index's extras;
  a path or free text under the ocean's `source` and `kind`. The scan of the written JSON refuses a hyphenless identifier, lower or upper case, in a
  region name and as an ocean `source`; a 48-digit hex run passes. A linked `3d/` folder, index, glb, look file and water normal map each refuse
  with "is a link"; the names `%2e%2e/...`, `%2E%2E%2Fprivate.toml`, `/etc/passwd`, a query, a backslash path, `data:` and `file:` URIs, a number and
  `null` each refuse as "not a file the viewer serves". A region the database lists but the render lacks is absent from every published file. An
  injected rename failure leaves the empty output directory in place, with no staging folder, and the same directory then takes an export. An
  uncommitted change, an untracked file, an unreadable commit or no git refuse the export; with `--allow-modified` the record says
  `exportModified: true`; from a clean state it names the commit. The `--data-only` part holds only data names, and a tile name outside them is
  refused. The pages' description is the public one. Eight more malformed credits files are refused (a right-to-left override, a zero-width space,
  an isolate, a byte-order mark, a line separator, a C1 control, a right-to-left mark in a URL, a lone surrogate). `site.test.js` (5 tests): a
  snapshot page is classic at `/Anaximander2/classic` and `classic.html`, not at look-alikes.
- Deployment: `eng/test-pages-snapshot.py` (13 tests, no network). A packed export assembles into exactly the bytes the whole export writes, and packing
  again gives the same SHA-256. Each stops the step and writes nothing: a wrong or malformed hash and a one-bit change to the archive; a symbolic
  link (to `/etc/passwd`, to `../../private.toml`, as the `tiles` folder) or a hard link in place of a tile, a glb or `credits.json`; FIFO,
  character and block devices; a repeated `build.json`; 15 unexpected names (`notes.txt`, `index.html`, a config path, hidden names, `by_uuid/`,
  an unserved 3D name, a subfolder, an absolute path, `..`, `./`, `//`, a backslash, an extra `api/` file) and a `vendor` folder; contents the
  export would not write (a superseded 3D file, a tile the catalog does not list or a listed one missing, a named 3D file missing, an extra
  look-file field, presence in the catalog, a feed in the settings, credits the settings do not announce or not as checked, a build record from
  uncommitted code, without a commit or with an extra field, no catalog); a damaged or truncated archive. `pack` refuses a folder with an extra
  file or a link. `build` refuses the committed (empty) pin, nine malformed pins without downloading (http, another host, an application release
  tag, a query, a `.zip`, a short hash, no size, over 1 GiB, an extra field), and a different, shorter or longer download, or one redirected off
  https; the good pin assembles the site. The workflow, read as text: only `workflow_dispatch`; three actions, each pinned by a 40-digit commit;
  `contents: read` at the top and `pages: write` and `id-token: write` only in the deploy job; no secrets; no `--allow-modified`; no persisted
  checkout credentials.
- The deployment pipeline on the development grid's render `3a0c3d61` (`--allow-modified`, since the change was uncommitted): the data part is 326 files,
  155.6 MB; its archive 139.8 MB, the same SHA-256 when packed twice; `assemble` with that hash wrote 399 files, identical (`diff -r`) to a whole
  `--export` of the same render; without `--allow-modified` it refused the archive as exported from uncommitted code. The assembled site, served by
  `python3 -m http.server` at `/Anaximander2/`, passed `eng/test-demo-static.mjs --credits` (285 requests); the fixture check passed too (180
  requests).
- Checks for the deployment, 2026-12-20: `mise run test:demo` (42 and 13 Python tests, 290 Node tests), `mise run build` (0 warnings). The workflow has not
  run, and no prerelease exists.
- Not verified: a real Pages deployment and the workflow itself (it is run only by the owner), a phone, and the showcase render.
- Deployment review (fresh Coding, 2026-12-20), dispositions and evidence (`eng/test-pages-snapshot.py`, 33 tests, no network):
  - **Gate and trigger (owner decision).** `GateTests`: v1.2.3 deploys; `V1.2.3`, `v1.2.3-rc1`, `v1.2.3+build`, `v1.2`, `v1`, `1.2.3`, `v1.2.3.4`,
    `vendor-x`, an empty tag, `demo-data-2026-12-20`, tags with `$(`, backticks, `;`, a trailing newline or space, a fullwidth or Arabic-Indic
    digit and a newline followed by `::error::` each end with a notice and no deploy; an older tag (`v1.2.3` under `v1.3.0`, and `v1.2.9` under
    `v1.2.10`) is refused as not the highest, while `v1.10.0` above `v1.9.9` and a tag next to prereleases and other tags is accepted; a
    prerelease flag of `true` is a notice and a missing or odd flag fails; an unknown event fails; a tag missing from the fetched tags fails. The
    command, run against a real temporary repository with tags (one named `v1.2.3-x$(touch-pwned)`), reads the tags, writes `deploy=true` or
    `deploy=false`, never runs a tag (no file is created), and prints a one-line notice. `WorkflowTests`: the trigger is exactly `workflow_dispatch`
    and `release` with `types: [published]`, and none of push, pull request, schedule, workflow run, repository dispatch or the other release
    types; no `${{` in any `run:` line, and `github.event.release.tag_name` only on the gate step's `TAG:` environment line; the gate is the first
    step after checkout and every later build step waits on its output; the deploy job has `needs: build` and `if: needs.build.outputs.deploy ==
    'true'`; `concurrency` appears once, in the deploy job, as `group: pages` with `cancel-in-progress: false`.
  - **Pin states per kind of run.** An all-null pin: a notice on a release run, a failure on a manual run. A pin with only a URL, only a hash, only
    a size, or any one field missing, a short or upper-case hash, another host, an application release tag, a zero size, a `..` owner, malformed
    JSON, a wrong format version, an extra field and a missing file: a failure on both kinds of run. A release that is not going to deploy anyway
    (prerelease candidate, not the highest) ends with a notice even when the pin is damaged, because nothing will use it.
  - **`check_data` really cross-checks (should-fix 2).** Before, it checked shapes and left a region's `file` and a tile's coordinates unrelated to
    the tiles held. Now each tile name must match the tile-name pattern, its zoom, x and y must be numbers in its file name (the tile-name format
    is configurable, so the order is not fixed) and lie on the pyramid's grid (zoom 1 to 8, aligned, not negative), and a name is listed once; each
    region's `file` must be the listed non-ring tile at its own position; the title, region names and ratings are checked as the credits are. 21
    cases: a region file no tile has, a path, another tile's, at another position, or the ocean image; a tile name with an accent or a path; a tile
    with other coordinates than its name, off the grid, at zoom 9, at a negative position, listed twice; an ocean image that is not a tile name; a
    title with a right-to-left override or a newline; region names with a zero-width space, a NUL or a line separator; a rating with a newline. A
    name with spaces and non-ASCII letters is accepted. The docstring and the text above now say what is checked.
  - **Nits.** The tile-name pattern is ASCII-only (`re.ASCII`; the Kelvin sign and the long s matched `[A-Za-z]` case-insensitively before; tested).
    The pin's owner and repository refuse `.` and `..` and must be `GITHUB_REPOSITORY` when it is set, case-insensitively; a repository named
    `.github` is accepted (tested). `download` refuses a redirect to anything but `https:` at any hop (`http:`, `ftp:`, `file:`, scheme-relative,
    path-relative), tested on the handler and through a real opener fed a 302 to `http:`. The refresh steps write the archive outside the checkout,
    and `gh release create` has `--prerelease`, `--title` and `--notes`. `actions/checkout` stays at the commit `build.yml` pins (v4.4.0, a Node 20
    action); both workflows should move to a newer major together.
  - **Documentation (should-fix 1).** `docs/map-demo.md` tells the owner to restrict the `github-pages` environment to `master` and `v*` tags, add
    a `v*` tag ruleset, and notes that `published` does not fire on a prerelease edited into a release and that `GITHUB_TOKEN` releases start no
    runs.
  - Not verified (the workflow has not run): that a job skipped by its `if` never enters its concurrency group (the design relies on it, and does
    not depend on the build job's behaviour), and that the runner sees every tag; `fetch-depth: 0` was set, which actions/checkout documents as all
    history for all branches and tags, so the comparison does not rest on shallow-fetch behaviour; the first release run's log is still worth reading.
- Checks for the release trigger, 2026-12-20: `mise run test:demo` (42 and 33 Python tests, 290 Node tests, Python 3.14.4), the 33 Pages tests also on Python 3.12.3,
  `mise run build` (0 warnings, 0 errors). The workflow has not run, and no prerelease exists.
- Saved region names (owner direction 2026-12-21), `SavedRegionsTests` in `eng/test-demo.py` (fake `dotnet`, no database), and the end-to-end run below. The save
  writes exactly the document's keys for the drawn regions (the lookup-placed offline member in, the undrawn registration and the ring tile out, no
  identifier, presence or host in the bytes), the same bytes twice, no temporary file left; a failed read (helper exit 1, a timeout, dotnet missing, a
  helper that does not build), a render no database region matches, an invalid name, a failing `fsync` and a failing rename each exit non-zero and leave
  an existing file byte for byte. 39 invalid documents (a wrong or missing key, format or type, a position that is negative, too large, fractional, boolean or repeated, a repeated JSON key,
  and each kind of invisible character in a name or rating), an oversized file, too many regions, and a link, a folder and a pipe in the file's place are
  refused without naming a path or a name (44 refusals); a non-ASCII name is accepted. Fallback order for the launcher: live, then saved (online state and users `null`,
  a notice naming the cause), saved without a read for no `--config` or `--no-database`, and a live failure's own warning when nothing is saved; an
  invalid file is ignored with a console warning; the pages' warning line shows the notice over `/api/map` and `/api/regions`. The export: the
  database with `--config`, refused on a failed read even with a valid saved file beside it; the saved file without `--config` (and with
  `--no-database`), without asking dotnet; positions only with neither; an invalid file refuses an export that would use it, writes nothing and
  names no path. Snapshots made each way hold no `regions.json`, no copy of the saved bytes, no identifier, no `online` or `users`. Eight failures
  (five of the helper, three of the database) give two different warnings and console messages, none naming a path, host, user or driver error; the
  console reports a failure once, not once per read. A folder with no `.git` inside another repository is given no commit (refused, or `null` under
  `--allow-modified`) while a checkout that is its own work tree is.
