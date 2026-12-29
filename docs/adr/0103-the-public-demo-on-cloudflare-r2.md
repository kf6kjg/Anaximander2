# 0103. The public demo on Cloudflare R2

- Status: Accepted
- Date: 2026-12-28
- Recorded: 2026-12-28
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `eng/demo_publish.py` (new: the checks, the upload, the check of the live site), `eng/demo.py` and `eng/demo_export.py` (`--data-only` is gone), `docs/map-demo.md` ("Public snapshot"),
  the link in `README.md`. Removed: `.github/workflows/pages.yml`, `eng/pages/demo-data.json`, `eng/pages_snapshot.py` and its tests. Tests: `eng/test-demo-publish.py`, run by `mise run test:demo`.
- Extends: None
- Supersedes: in part, [0089](0089-a-published-static-snapshot-of-the-demo.md): its "Deployment" and "Release trigger" (GitHub Pages, the workflow, the data snapshot in a prerelease and its pin, the data-only export) and the
  public address. The export itself, what it refuses, static mode, the credits and the saved region names stand
- Superseded by: None
- Extended by: [0104](0104-a-front-page-and-update-pages-for-the-public-demo.md): a site's front page and update pages, checked the same way

## Context

The owner, 2026-12-28, wants the public demo at 0.25 m, the finest detail, because "it has the most impact". The showcase grid's render of 127 regions at that size exports to 4.5 GB. GitHub Pages allows a site 1 GB, and a
release asset, which carried the data to the Pages workflow, must be under 2 GiB.

Making the files smaller does not close the gap. Headers and JSON are 0.1 % of the bytes, so neither stripping them nor joining files gains anything. Trials of mesh compression (meshopt) and of a smaller texture format
(XUBC7) on samples of the render project to about 2.7 GB together.

The owner's domains are on Cloudflare. Its object store, R2, serves a bucket at a custom domain of the same account, holds 10 GB free, and does not charge for traffic out.

## Decision

**One host.** The whole site, viewers and data, is in one R2 bucket served at `https://anaxdemo.halcyongrid.xyz/`. Pages is not used, not even for the viewers: with one origin there is no CORS, the pages' policy stays
`'self'`, and pages and tiles cannot come from two deployments that disagree. The export is unchanged and still works on any static host, at its root or under a subpath.

**Published from the owner's machine.** `eng/demo_publish.py SITE` sends an exported site to the bucket. No workflow holds a credential, no tile data passes through GitHub, and a release does not deploy the demo: the two
are separate owner actions. The credentials are an R2 token that can read and write objects in this one bucket. They come from the environment only and are never printed.

**Checked before anything is sent.** The checks 0089 made on a data snapshot now cover the whole site: regular files under expected names only; a catalog, tileset, build record and credits that agree with each other; no
identifier; an export from committed code. The viewers' files must also be the publisher's own checkout's, byte for byte.

**The order of the upload.** Only files whose MD5 differs from the bucket's are sent: first the 3D files, whose names change with their bytes, then tiles, scripts and libraries, then the indexes and pages. No index names
a 3D file that is not there yet, and a failure stops before the next step. The 2D tiles and the scripts keep their names, so for the length of an upload a visitor can get new ones with an old page; a reload
mends it. An atomic switch would need a second full copy of the site.

**Checked afterwards.** Every file is asked for at the public address: text must be the exact bytes, other files the right type and length.

**Nothing is deleted unasked.** Superseded files stay, for visitors with the old page open. `--prune` deletes them after the live check, and only files that have a site's data names; anything else in the bucket is reported
and left.

**Caching.** Files are stored with the launcher's own cache headers: a year and `immutable` for the 3D files named by content, and revalidation at each visit for everything else.

## Consequences

- The size limit is now 10 GB free, not 1 GB, and it is a price and not a wall. Two whole 0.25 m renders fit side by side, so prune at least every second refresh. The renderer's smaller formats
  ([0096](0096-ktx2-pictures-and-quantized-structure-meshes.md)) stay worth having for the visitor's download.
- The site depends on settings in the owner's Cloudflare account that no file here can make: the custom domain, the rule that serves `index.html` at `/`, and the cache rule. `docs/map-demo.md` lists them, and the
  publisher's live check fails without the first two.
- R2 lets the site send headers Pages could not, `frame-ancestors` and `nosniff` among them, by one more rule. The pages do not depend on it.
- A Cloudflare feature that rewrites pages (email obfuscation, Rocket Loader) would break the script policy. The live check compares the pages' bytes, so it finds this.
- Publishing no longer leaves a record in git of which data is live. The site's own `build.json` names the render's and the export's commits.
- The demo's viewers are updated only when the owner publishes, not with each release.

## Evidence

- Render `render-20261227-190551` (commit `2d81ee60`, 127 regions, 0.25 m): 1,158 files, 4,506,932,232 bytes, 6.5 MB of them the viewers and their libraries. 3D is 4,399 MB in 504 files (structures 4,245, ground 144, plants 10), the 2D tiles 101 MB. The largest
  file is 153 MB, under the 512 MB that Cloudflare caches on its free plan.
- Trials on samples of that render: meshopt 0.46 of the mesh bytes; XUBC7 at quality 100, 0.77 of today's texture bytes at about 57.6 dB.
- `eng/test-demo-publish.py`, against a loopback stand-in for the bucket and the public site: the signature matches Amazon's four published examples for Signature Version 4; the tests cover the refusals, the order, the
  retries, an unchanged site, a dry run, pruning and the live check.
- That whole site, exported from a clean clone and published to the same stand-in: every file sent and checked; a second run sent nothing. Headless Chrome then opened all three viewers from it at the root of a host:
  298 requests, none failed, no console error (`eng/test-demo-static.mjs --site`).
- Published on 2026-12-28: 1,197 files, 4,523,578,956 bytes. The browser check (`eng/test-demo-static.mjs --site`) passed against the public address: 341 requests, none failed. Every page, script, index and
  picture and 25 of the 3D files, read back, were the exported bytes. The owner opened the 3D page on a phone.
- That day the 3D files had the right `cache-control` but were answered from the bucket, not from Cloudflare's cache, and `/` answered 404 over plain HTTP, so the cache and HTTP rules were still to be made.
