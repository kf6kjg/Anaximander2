# 0104. A front page and update pages for the public demo

- Status: Accepted
- Date: 2026-12-28
- Recorded: 2026-12-28
- Kind: Change
- Historical evidence: Not applicable
- Implementation: `eng/demo_pages.py` (new: the folder's shape, its checks, the pages), `eng/map-demo/pages.css` and `pages.js` (new), `--pages` in `eng/demo.py`, `eng/demo_export.py` and `eng/demo_publish.py` (the
  pages, their text and pictures in a site), `eng/map-demo/site.js` and `eng/demo_credits.py` (the 2D map's address is `map.html`), `docs/map-demo.md` ("The front page and update pages"). Tests: `PagesTests` in
  `eng/test-demo.py`, `eng/test-demo-publish.py`, `eng/test-demo-static.mjs`
- Extends: [0089](0089-a-published-static-snapshot-of-the-demo.md) (the export) and [0103](0103-the-public-demo-on-cloudflare-r2.md) (the publisher's checks)
- Supersedes: in part, [0089](0089-a-published-static-snapshot-of-the-demo.md): the 2D map is a snapshot's `map.html`, and `index.html` only when the site has no front page
- Superseded by: None

## Context

The published demo opened on the 2D map with no word about what it shows. The owner, 2026-12-28, wants "a full introduction page about the project with a couple of our most striking 2D tiles and a couple of sliders
showing viewer vs Anax renders", and for later releases "similar update and old-vs-new comparison views".

The words and pictures show one grid. This repository holds the application and no grid's content, and its history is no place for new megabytes of pictures at each release.

## Decision

**The publisher's own folder.** `demo.py --export SITE --pages FOLDER` takes the text and pictures from a folder outside this repository: `front.toml`, one `update-MAJOR.MINOR.PATCH.toml` for each update that has a page,
and `pictures/`. This repository holds only the shape, the checks, the layout and the slider. Without `--pages` a snapshot is as before.

**Text, not markup.** The text is escaped and has no way to carry HTML. Its one form is a link, `[words](address)`, to an `https:` URL or to a page of the site; each address is checked, and an update that has no page cannot be linked. The pages are made of a hero picture, sections with up to four pictures or one comparison, questions with their answers, and an update's list of changes. A site that wants more than
this wants its own generator.

**A comparison is two pictures of one view.** They must have the same size. The control is a range input over them, so it works by mouse, touch and keyboard, and the pages' only script moves the cut. Without the script both
halves still show. A comparison can have four pictures of one view, with a second cut that moves up and down: a drag moves both, and each has its range input and arrow keys. A finger that swipes up or down
beside the knob scrolls the page, so the picture is no trap on a phone. The pages allow no inline script or style.

**A picture leads to its place.** A caption can carry the fragment of a map address, and links to that very view on the 3D page or the 2D map.

**Pictures carry nothing but the picture.** A JPEG with EXIF, XMP, a color profile or a comment is refused, because those can say who made it, where and with what.

**Checked again when published.** The site holds the text as checked, `pages.json`. The publisher checks it again, makes the pages from it with its own checkout and compares every byte, as it does for the credits. The
pictures must be exactly those the pages show.

**Addresses.** With a front page, `index.html` is that page and the 2D map is `map.html`; without one, `index.html` is the 2D map too. The viewers link to `map.html` in either case, so a site can gain a front page later and
no link changes.

## Consequences

- A release's page is written by whoever publishes the grid's site. A release without one needs nothing here.
- What the pictures show and what the text claims is the publisher's to get right. Nothing here can check that two pictures show the same view.
- A viewer's camera and the 3D page's are both plain perspective cameras, so equal eye, target and vertical angle line up. The 2D tiles have no perspective, so a viewer's picture is not a fair other half for one; an older
  render's tile is.

## Alternatives considered

- **The content in this repository:** it is about one grid, and would grow by megabytes a release.
- **Markdown or HTML pages:** they need a renderer or a sanitizer, and the publisher could no longer prove what it sends.
- **A site generator, or a separate site:** another tool to pin, or a second origin, to lay out a few pictures.

## Evidence

- `eng/test-demo.py`: markup in the text comes out as text; every local link and picture on the pages exists in the site; the documented refusals; the published text makes the same pages again.
- `eng/test-demo-publish.py`: a site with pages is published whole; a changed page, changed text, a picture with metadata and a picture that no page shows are refused before anything is sent.
- `eng/test-demo-static.mjs`, headless Chrome under a subpath: the pages' pictures load, the slider follows its keys, no page is wider than the window, no console error.
