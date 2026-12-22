// Where the viewers run (ADR 0089). The same pages are served by the local launcher (eng/demo.py) at `/`, and published as files of a static
// snapshot (`demo.py --export DIR`) that a static host serves at its root or under a subpath (GitHub Pages: `/Anaximander2/`). Every URL the pages
// use is relative to the page, so both work; the two hosts differ only in names: the launcher answers `api/map` and the routes `/classic` and
// `/3d`, a snapshot has the files `api/map.json`, `classic.html` and `3d.html`. The export marks each page it writes with
// <meta name="anaximander-static-site">, which is how a page knows the names before it has fetched anything.
//
// `static: true` in the snapshot's `api/demo.json` is static mode: no polls, no Refresh, no live activity, no viewer hand-off, and no user counts or
// online state (which would be a frozen picture of a grid's presence). The footer then names the render and its commit, from `build.json`.

export const staticSite = Boolean(globalThis.document?.querySelector?.('meta[name="anaximander-static-site"]'));

/** The URL of one of the launcher's answers (`demo`, `map`, `regions`), relative to the page. */
export const apiUrl = name => staticSite ? `api/${name}.json` : `api/${name}`;

/** The viewers' addresses: the launcher's routes, or the snapshot's files (relative, so they keep a subpath). */
export const viewerPaths = staticSite ? {leaflet: './', classic: 'classic.html', '3d': '3d.html'} : {leaflet: '/', classic: '/classic', '3d': '/3d'};

/** True when the page is the Classic World Map: the launcher's `/classic`, or the snapshot's `classic.html`, which GitHub Pages also serves
 * without its extension (`/Anaximander2/classic`). */
export const isClassicPath = (pathname, isStatic = staticSite) => pathname === '/classic' || (isStatic && /\/classic(?:\.html)?$/.test(pathname));

/** The launcher's options (`api/demo`): `{gridAuthority, live, static?, credits?}`. A snapshot page that cannot read its options stays static. */
export async function loadSettings() {
  const fallback = {gridAuthority: null, live: null, static: staticSite};
  try {
    const response = await fetch(apiUrl('demo'), {cache: 'no-store'});
    if (!response.ok) return fallback;
    const settings = await response.json();
    // Static mode is never live and never hands off to a viewer, whatever the file says.
    return settings?.static ? {...settings, static: true, live: null, gridAuthority: null} : settings;
  } catch {
    return fallback;
  }
}

const COMMIT = /^[0-9a-f]{7,40}$/;
const DATE = /^\d{4}-\d{2}-\d{2}$/;
const REPOSITORY = /^https:\/\/[^\s"<>]+$/;

/** The footer's parts from `build.json` and the options: `{rendered, commit, commitUrl}` (or null) and whether to link the credits page. */
export function footerParts(build, settings) {
  const valid = build && DATE.test(build.rendered) && COMMIT.test(build.renderCommit) && REPOSITORY.test(build.repository);
  return {
    render: settings?.static && valid ? {rendered: build.rendered, commit: build.renderCommit.slice(0, 7),
      commitUrl: `${build.repository.replace(/\/+$/, '')}/commit/${build.renderCommit}`} : null,
    credits: Boolean(settings?.credits),
  };
}

/** Fill the page's footer element: "Rendered DATE from commit SHORT" (static mode) and a Credits link (when a credits list was given). */
export async function showSiteFooter(element, settings) {
  if (!element || !(settings?.static || settings?.credits)) return;
  let build = null;
  if (settings.static) {
    try {
      const response = await fetch('build.json', {cache: 'no-store'});
      if (response.ok) build = await response.json();
    } catch { /* the footer then says less */ }
  }
  const {render, credits} = footerParts(build, settings);
  const parts = [];
  if (render) {
    const link = document.createElement('a');
    link.href = render.commitUrl;
    link.rel = 'noopener noreferrer';
    link.textContent = render.commit;
    parts.push(document.createTextNode(`Rendered ${render.rendered} from commit `), link);
  } else if (settings.static) {
    parts.push(document.createTextNode('A static snapshot of rendered map output.'));
  }
  if (credits) {
    const link = document.createElement('a');
    link.href = 'credits.html';
    link.textContent = 'Credits';
    if (parts.length) parts.push(document.createTextNode(' · '));
    parts.push(link);
  }
  element.replaceChildren(...parts);
  element.hidden = !parts.length;
}
