// The 3D demo page (ADR 0059): a CesiumJS widget showing the renderer's 3D Tiles tileset (ADR 0058) in the grid frame.
// Read-only. The tileset's frame is grid metres (x east, y north, z up, region (0,0)'s south-west corner at the origin).
// Only this page places it in the viewer's world: the grid's ENU frame at one point of the ellipsoid, shifted by `origin`
// so numbers stay small. Nothing here is geographic and nothing is written back.
import {readViewFragment, viewerNavigation} from './destination.js';
import {IDLE_HIDE_MS, RELOAD_SECONDS, framing, framingRegions, fromFragmentView, loadSummary, occupiedRegions, orbit, pan, region,
  reloadSeconds, toFragmentView, zoomRange} from './view3d-logic.js';

const $ = id => document.getElementById(id);
const Cesium = window.Cesium;
const TILESET_URL = '/3d/tileset.json';
const INITIAL_LOAD_TIMEOUT_MS = 30000;
const updateLinks = viewerNavigation($('viewer-links'), '/3d');
if (!Cesium) {
  // The engine is fetched, not committed (ADR 0059); the 2D viewers do not need it.
  $('load-progress').hidden = true;
  $('tileset-state').textContent = 'CesiumJS is not installed';
  $('notice').textContent = 'The 3D page needs CesiumJS, which is fetched rather than committed. ' +
    'Run python3 eng/vendor-cesium.py from the repository root, then reload.';
  $('notice').hidden = false;
  throw new Error('CesiumJS is missing: run python3 eng/vendor-cesium.py');
}
// The index is fetched while the widget below creates its WebGL context, which takes hundreds of milliseconds on its own.
let earlyIndex = fetchIndex();
earlyIndex.catch(() => {}); // refreshTileset reports the failure when it awaits this
const supplied = readViewFragment(location.hash);
const intervalMs = reloadSeconds(location.search) * 1000;
let target = supplied?.target ?? null;

const notice = message => { $('notice').textContent = message; $('notice').hidden = !message; };
const stats = {loaded: 0, failed: 0, revision: 0, reloads: 0, lastIndex: null};

function publishStats() {
  const data = document.body.dataset;
  data.tilesLoaded = stats.loaded;
  data.tilesFailed = stats.failed;
  data.tilesetRevision = stats.revision;
  data.tilesetReloads = stats.reloads;
  $('tile-stats').textContent = `${stats.loaded.toLocaleString()} tiles loaded` +
    (stats.failed ? `, ${stats.failed} failed` : '');
}

// Load progress (ADR 0059): what the tilesets still have to fetch or decode for the current view. A tileset's `loadProgress` event
// reports requests in flight and tiles being decoded; the page adds the tiles finished since it last went idle, so the bar shows how
// much of the work seen so far is done (the total grows as a closer view asks for finer tiles). It hides when nothing is left.
const progress = (() => {
  const bar = $('load-progress'), fill = $('load-fill'), text = $('load-text'), live = $('load-status');
  const open = new Map(); // watched tileset -> {pending, processing}
  let done = 0, hideTimer = 0, announced = false;
  const show = summary => {
    bar.hidden = false;
    bar.setAttribute('aria-valuenow', summary.percent);
    bar.setAttribute('aria-valuetext', summary.text);
    fill.style.width = summary.percent + '%';
    text.textContent = summary.text;
  };
  function update() {
    let pending = 0, processing = 0;
    for (const counts of open.values()) { pending += counts.pending; processing += counts.processing; }
    const summary = loadSummary({pending, processing, done});
    const data = document.body.dataset;
    data.tilesPending = pending;
    data.tilesProcessing = processing;
    data.tilesBusy = summary.busy;
    if (summary.busy) {
      data.allTilesLoaded = 'false';
      clearTimeout(hideTimer);
      hideTimer = 0;
      show(summary);
      if (!announced) { announced = true; live.textContent = 'Loading 3D tiles'; }
    } else if (!hideTimer && !bar.hidden) {
      // A view change can ask for more tiles a moment after the last ones arrive: wait before hiding.
      show(summary);
      hideTimer = setTimeout(() => {
        hideTimer = 0;
        bar.hidden = true;
        done = 0;
        announced = false;
        live.textContent = '3D tiles loaded';
      }, IDLE_HIDE_MS);
    }
  }
  return {
    // Before any tileset exists the bar has no count to show, only what the page is waiting for.
    waiting(message) {
      bar.hidden = false;
      bar.removeAttribute('aria-valuenow');
      bar.setAttribute('aria-valuetext', message);
      fill.style.width = '0%';
      text.textContent = message;
    },
    watch(tileset) {
      open.set(tileset, {pending: 0, processing: 0});
      tileset.loadProgress.addEventListener((pending, processing) => { open.set(tileset, {pending, processing}); update(); });
      tileset.initialTilesLoaded.addEventListener(() => { document.body.dataset.initialTilesLoaded = 'true'; });
      tileset.allTilesLoaded.addEventListener(() => { document.body.dataset.allTilesLoaded = 'true'; });
    },
    unwatch(tileset) { open.delete(tileset); update(); },
    stop() { clearTimeout(hideTimer); hideTimer = 0; bar.hidden = true; announced = false; },
    loaded() { done++; },
  };
})();

let widget;
try {
  widget = new Cesium.CesiumWidget($('stage'), {
    baseLayer: false, globe: false, skyBox: false, skyAtmosphere: false, requestRenderMode: true,
    useBrowserRecommendedResolution: false, msaaSamples: 4,
  });
} catch (error) {
  notice('This browser could not start WebGL, which the 3D map needs.');
  $('tileset-state').textContent = 'WebGL unavailable';
  throw error;
}
const {scene, camera} = widget;
scene.backgroundColor = Cesium.Color.fromCssColorString('#25484e');
scene.screenSpaceCameraController.enableInputs = false; // this page's orbit controls below own the camera
widget.resolutionScale = Math.min(window.devicePixelRatio || 1, 2);

// The grid's frame in the viewer's world.
const enu = Cesium.Transforms.eastNorthUpToFixedFrame(Cesium.Cartesian3.fromDegrees(0, 0, 0));
let origin = {x: 0, y: 0};
const gridToWorld = (x, y, z = 0, result = new Cesium.Cartesian3()) =>
  Cesium.Matrix4.multiplyByPoint(enu, Cesium.Cartesian3.fromElements(x - origin.x, y - origin.y, z, result), result);
const gridModelMatrix = () => Cesium.Matrix4.multiplyByTranslation(enu,
  Cesium.Cartesian3.fromElements(-origin.x, -origin.y, 0), new Cesium.Matrix4());

// Orbit state: pivot (grid metres), heading, pitch and distance. The camera looks at the pivot in the grid's own axes.
let view = null;
const cameraShape = () => ({heightPx: Math.max(1, widget.canvas.clientHeight), fovy: camera.frustum.fovy});
let reportPending = false;

function applyView() {
  const frame = Cesium.Matrix4.multiplyByTranslation(enu,
    Cesium.Cartesian3.fromElements(view.x - origin.x, view.y - origin.y, view.z), new Cesium.Matrix4());
  camera.lookAtTransform(frame, new Cesium.HeadingPitchRange(view.heading, view.pitch, view.range));
  scene.requestRender();
  if (!reportPending) {
    reportPending = true;
    requestAnimationFrame(() => { reportPending = false; report(); });
  }
}

function report() {
  const at = region(view);
  $('position').textContent = `Region ${at.x}, ${at.y} · local ${at.localX.toFixed(0)}, ${at.localY.toFixed(0)} · ${view.range.toFixed(0)} m away`;
  if (document.activeElement !== $('goto-x') && document.activeElement !== $('goto-y')) {
    $('goto-x').value = at.x;
    $('goto-y').value = at.y;
  }
  updateLinks(toFragmentView(view, cameraShape()), target);
}

function changeView(next) {
  view = next;
  applyView();
}

// Orbit with a drag, pan with shift, ctrl or a right or middle drag, zoom with the wheel or a pinch.
function bindControls(canvas) {
  const pointers = new Map();
  canvas.addEventListener('contextmenu', event => event.preventDefault());
  canvas.addEventListener('pointerdown', event => {
    canvas.focus();
    canvas.setPointerCapture(event.pointerId);
    pointers.set(event.pointerId, {x: event.clientX, y: event.clientY});
  });
  const end = event => pointers.delete(event.pointerId);
  canvas.addEventListener('pointerup', end);
  canvas.addEventListener('pointercancel', end);
  canvas.addEventListener('pointermove', event => {
    const last = pointers.get(event.pointerId);
    if (!last || !view) return;
    const dx = event.clientX - last.x, dy = event.clientY - last.y;
    if (pointers.size === 2) {
      const other = [...pointers].find(([id]) => id !== event.pointerId)[1];
      const before = Math.hypot(last.x - other.x, last.y - other.y);
      const after = Math.hypot(event.clientX - other.x, event.clientY - other.y);
      last.x = event.clientX;
      last.y = event.clientY;
      if (before > 0 && after > 0) changeView({...view, range: zoomRange(view.range, Math.log(before / after) / 0.0015)});
      return;
    }
    last.x = event.clientX;
    last.y = event.clientY;
    const panning = (event.buttons & 6) !== 0 || event.shiftKey || event.ctrlKey || event.metaKey;
    changeView(panning ? pan(view, dx, dy, cameraShape()) : {...view, ...orbit(view, dx, dy)});
  });
  canvas.addEventListener('wheel', event => {
    event.preventDefault();
    if (!view) return;
    const pixels = event.deltaMode === 1 ? event.deltaY * 33 : event.deltaMode === 2 ? event.deltaY * 800 : event.deltaY;
    changeView({...view, range: zoomRange(view.range, Math.max(-300, Math.min(300, pixels)))});
  }, {passive: false});
  canvas.addEventListener('keydown', event => {
    if (!view || event.altKey || event.ctrlKey || event.metaKey) return;
    const step = 60;
    const moves = {ArrowLeft: [step, 0], ArrowRight: [-step, 0], ArrowUp: [0, step], ArrowDown: [0, -step]};
    if (moves[event.key]) changeView(pan(view, ...moves[event.key], cameraShape()));
    else if (event.key === '+' || event.key === '=') changeView({...view, range: zoomRange(view.range, -200)});
    else if (event.key === '-' || event.key === '_') changeView({...view, range: zoomRange(view.range, 200)});
    else if (event.key === 'Home' && fitted) changeView(fitted);
    else return;
    event.preventDefault();
  });
}

// The tileset. Names inside it change with content, so the page rebuilds the whole object when the index changes:
// a long-lived page then never asks for a file that retention has removed (ADR 0058, viewer contract).
let tileset = null, fitted = null, firstIndex = true, reloading = false, lastCheck = 0;

async function fetchIndex() {
  const response = await fetch(TILESET_URL, {cache: 'no-cache'});
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`The server answered ${response.status} for the tileset index.`);
  const text = await response.text();
  return {text, json: JSON.parse(text)};
}

// `wait` is false for the first tileset: the page has nothing else to show, so the coarse tiles must draw as they arrive.
// A rebuild keeps the old tileset on screen until the new one has what the current view needs.
async function buildTileset(wait) {
  const next = await Cesium.Cesium3DTileset.fromUrl(TILESET_URL, {maximumScreenSpaceError: 8});
  next.modelMatrix = gridModelMatrix();
  next.tileLoad.addEventListener(() => { stats.loaded++; publishStats(); progress.loaded(next); });
  next.tileFailed.addEventListener(error => {
    stats.failed++;
    publishStats();
    console.warn('3D tile failed', error.url, error.message);
  });
  progress.watch(next);
  scene.primitives.add(next);
  scene.requestRender();
  if (!wait) return next;
  await new Promise(resolve => {
    const timer = setTimeout(resolve, INITIAL_LOAD_TIMEOUT_MS);
    next.initialTilesLoaded.addEventListener(() => { clearTimeout(timer); resolve(); });
  });
  return next;
}

async function refreshTileset() {
  if (reloading) return;
  reloading = true;
  lastCheck = performance.now();
  try {
    if (!view) progress.waiting('Loading the tileset index…');
    const fetching = earlyIndex ?? fetchIndex();
    earlyIndex = null;
    const index = await fetching;
    if (!index) {
      progress.stop();
      $('tileset-state').textContent = 'No 3D tileset in this map folder';
      notice('There is no 3D tileset here. The renderer writes 3d/tileset.json beside the 2D tiles ([Tiles3D] Enabled), ' +
        'and the built-in sample has none.');
      return;
    }
    if (stats.lastIndex === index.text) {
      $('tileset-state').textContent = `Tileset revision ${stats.revision}, checked ${new Date().toLocaleTimeString()}`;
      return;
    }
    const rootBox = index.json.root?.boundingVolume?.box;
    const box = Array.isArray(rootBox) && rootBox.length === 12 && rootBox.every(Number.isFinite) ?
      rootBox : [128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 25];
    if (!view) {
      // The first view is placed from the index alone, before the tileset object exists: a tileset looks at the camera to decide
      // what to fetch, and with the default camera (which sees none of the grid) it would fetch nothing at all.
      origin = {x: Math.round(box[0] / 256) * 256, y: Math.round(box[1] / 256) * 256};
      const shape = cameraShape();
      const regions = occupiedRegions(index.json);
      fitted = regions.length ? framingRegions(regions, shape) : framing(box, shape);
      view = supplied ? fromFragmentView(supplied.view, shape) : fitted;
      if (supplied) view.z = Math.max(view.z, 0);
      applyView();
      report(); // the position readout and the 2D links are right from the first moment, not a frame later
    }
    progress.waiting('Loading 3D tiles…');
    const next = await buildTileset(!firstIndex);
    const previous = tileset;
    tileset = next;
    if (previous) {
      scene.primitives.remove(previous);
      progress.unwatch(previous);
    }
    stats.lastIndex = index.text;
    stats.revision++;
    if (!firstIndex) stats.reloads++;
    notice('');
    $('tileset-state').textContent = `Tileset revision ${stats.revision}, checked ${new Date().toLocaleTimeString()}`;
    publishStats();
    scene.requestRender();
    if (firstIndex) {
      firstIndex = false;
      document.body.dataset.ready = 'true';
      window.dispatchEvent(new CustomEvent('anax3d:ready', {detail: window.anax3d}));
    }
  } catch (error) {
    progress.stop();
    notice(`The 3D tileset could not be loaded (${error.message}). It will be tried again.`);
    $('tileset-state').textContent = 'Tileset unavailable';
    console.warn('3D tileset load failed', error);
  } finally {
    reloading = false;
  }
}

$('goto-form').addEventListener('submit', event => {
  event.preventDefault();
  const x = Number($('goto-x').value), y = Number($('goto-y').value);
  if (view && Number.isInteger(x) && Number.isInteger(y) && x >= 0 && y >= 0) {
    changeView({...view, x: x * 256 + 128, y: y * 256 + 128});
  }
});

// Extension point (ADR 0059). The limits-pushing page and the 3D live layer build on this and nothing else here: the
// engine, the grid-to-world mapping, the current view and an empty panel. Both are filled later; nothing in this stage
// adds objects, sprites or avatars. `anax3d:ready` fires on window after the first tileset is shown.
window.anax3d = Object.freeze({
  Cesium,
  widget,
  scene,
  panel: $('extension-panel'),
  gridToWorld,
  getView: () => view && {...view},
  setView: next => changeView({...view, ...next}),
  get tileset() { return tileset; },
  get stats() { return {...stats}; },
});

bindControls(widget.canvas);
setInterval(refreshTileset, intervalMs);
document.addEventListener('visibilitychange', () => {
  if (!document.hidden && performance.now() - lastCheck >= intervalMs) refreshTileset();
});
refreshTileset();
publishStats();
console.info(`3D page reloads the tileset index every ${intervalMs / 1000} s (default ${RELOAD_SECONDS} s).`);
