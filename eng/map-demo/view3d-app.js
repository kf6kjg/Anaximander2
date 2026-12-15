// The 3D demo page (ADR 0059): a CesiumJS widget showing the renderer's 3D Tiles tileset (ADR 0058) in the grid frame.
// Read-only. The tileset's frame is grid metres (x east, y north, z up, region (0,0)'s south-west corner at the origin).
// Only this page places it in the viewer's world: the grid's ENU frame at one point of the ellipsoid, shifted by `origin`
// so numbers stay small. Nothing here is geographic and nothing is written back.
import {readViewFragment, viewerNavigation} from './destination.js';
import {RELOAD_SECONDS, framing, framingRegions, fromFragmentView, occupiedRegions, orbit, pan, region, reloadSeconds,
  toFragmentView, zoomRange} from './view3d-logic.js';

const $ = id => document.getElementById(id);
const Cesium = window.Cesium;
const TILESET_URL = '/3d/tileset.json';
const INITIAL_LOAD_TIMEOUT_MS = 30000;
const updateLinks = viewerNavigation($('viewer-links'), '/3d');
if (!Cesium) {
  // The engine is fetched, not committed (ADR 0059); the 2D viewers do not need it.
  $('tileset-state').textContent = 'CesiumJS is not installed';
  $('notice').textContent = 'The 3D page needs CesiumJS, which is fetched rather than committed. ' +
    'Run python3 eng/vendor-cesium.py from the repository root, then reload.';
  $('notice').hidden = false;
  throw new Error('CesiumJS is missing: run python3 eng/vendor-cesium.py');
}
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

async function buildTileset(index) {
  const next = await Cesium.Cesium3DTileset.fromUrl(TILESET_URL, {maximumScreenSpaceError: 8});
  next.modelMatrix = gridModelMatrix();
  next.tileLoad.addEventListener(() => { stats.loaded++; publishStats(); });
  next.tileFailed.addEventListener(error => {
    stats.failed++;
    publishStats();
    console.warn('3D tile failed', error.url, error.message);
  });
  scene.primitives.add(next);
  scene.requestRender();
  // Keep the old tileset until the new one has what the current view needs, then drop it.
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
    const index = await fetchIndex();
    if (!index) {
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
    if (firstIndex) origin = {x: Math.round(box[0] / 256) * 256, y: Math.round(box[1] / 256) * 256};
    const next = await buildTileset(index);
    const previous = tileset;
    tileset = next;
    if (previous) scene.primitives.remove(previous);
    stats.lastIndex = index.text;
    stats.revision++;
    if (!firstIndex) stats.reloads++;
    notice('');
    $('tileset-state').textContent = `Tileset revision ${stats.revision}, checked ${new Date().toLocaleTimeString()}`;
    publishStats();
    if (firstIndex) {
      firstIndex = false;
      const shape = cameraShape();
      const regions = occupiedRegions(index.json);
      fitted = regions.length ? framingRegions(regions, shape) : framing(box, shape);
      view = supplied ? fromFragmentView(supplied.view, shape) : fitted;
      if (supplied) view.z = Math.max(view.z, 0);
      applyView();
      document.body.dataset.ready = 'true';
      window.dispatchEvent(new CustomEvent('anax3d:ready', {detail: window.anax3d}));
    } else {
      scene.requestRender();
    }
  } catch (error) {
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
