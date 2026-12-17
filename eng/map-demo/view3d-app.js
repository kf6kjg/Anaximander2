// The 3D demo page's entry (ADR 0059, ADR 0073). three.js and 3DTilesRendererJS are fetched, not committed, so the page itself is loaded
// behind a dynamic import: when the engine modules are missing the page says what to run instead of staying blank. The 2D viewers do not
// need the engine.
import {viewerNavigation} from './destination.js';

const $ = id => document.getElementById(id);

try {
  await import('./view3d-page.js');
} catch (error) {
  if (error.handled) throw error; // the page explained itself (no WebGL)
  if (!$('viewer-links').childElementCount) viewerNavigation($('viewer-links'), '/3d'); // the links to the 2D viewers still work
  $('load-progress').hidden = true;
  $('tileset-state').textContent = 'The 3D engine did not load';
  $('notice').textContent = `The 3D page could not load three.js and 3DTilesRendererJS (${error.message}). They are fetched rather than committed: ` +
    'run python3 eng/vendor-three.py from the repository root, then reload.';
  $('notice').hidden = false;
  throw error;
}
await import('./view3d-presets-page.js'); // after the page, so `window.anax3d` exists for it
// `/3d?stats`: the frame-time readout is fetched and started only when asked for.
if (new URLSearchParams(location.search).has('stats')) {
  const {createStatsOverlay} = await import('./view3d-stats.js');
  createStatsOverlay({anax3d: window.anax3d, container: $('stage-shell'), search: location.search});
}
