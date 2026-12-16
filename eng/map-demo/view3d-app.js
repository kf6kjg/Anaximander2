// The 3D demo page (ADR 0059): a CesiumJS widget showing the renderer's 3D Tiles tileset (ADR 0058) in the grid frame.
// Read-only. The tileset's frame is grid metres (x east, y north, z up, region (0,0)'s south-west corner at the origin).
// Only this page places it in the viewer's world: the grid's ENU frame at one point of the ellipsoid, shifted by `origin`
// so numbers stay small. Nothing here is geographic and nothing is written back.
import {readViewFragment, viewerNavigation} from './destination.js';
import {createAerial} from './view3d-aerial.js';
import {createWater} from './view3d-water.js';
import {IDLE_HIDE_MS, PITCH_MIN, RANGE_MAX, RANGE_MIN, RELOAD_SECONDS, boxExtent, defaultView, fromFragmentView, loadSummary, occupiedRegions, orbit,
  region, regionExtent, reloadSeconds, toFragmentView} from './view3d-logic.js';
import {DOUBLE_CLICK_ZOOM, KEY_SLIDE_RATE, KEY_TILT_RATE, KEY_TURN_RATE, TILT_PER_PIXEL, TOUCH_TILT_DEAD_PIXELS, TOUCH_TWIST_DEAD_RADIANS, anchorAtDepth, cameraPosition, constrainView, depthOf,
  dragKind, easeOut, groundPoint, grabPan, keyAction, lerpView, maximumRange, northUp, rampSpeed, easedSpeed, slideForward, tiltBy, toggleTilt, turnBy, twoFingers, wheelExponent,
  zoomAbout} from './view3d-controls.js';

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
// ADR 0059's flat background; with a look file (ADR 0064) the sky's horizon colour, behind the pass's sky.
const FLAT_BACKGROUND = Cesium.Color.fromCssColorString('#25484e');
scene.backgroundColor = FLAT_BACKGROUND;
scene.screenSpaceCameraController.enableInputs = false; // this page's own controls below (ADR 0059, Controls) own the camera
widget.canvas.tabIndex = -1; // the stage around it is the one tab stop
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
const cameraShape = () => ({heightPx: Math.max(1, widget.canvas.clientHeight), width: Math.max(1, widget.canvas.clientWidth),
  height: Math.max(1, widget.canvas.clientHeight), fovy: camera.frustum.fovy});
// The distance limits of the controls (ADR 0059, Controls): the farthest zoom-out is set once the first view is framed.
const limits = {rangeMin: RANGE_MIN, rangeMax: RANGE_MAX};
let reportPending = false, changes = 0, drawnChanges = -1, depthChanges = -2;

function applyView() {
  const frame = Cesium.Matrix4.multiplyByTranslation(enu,
    Cesium.Cartesian3.fromElements(view.x - origin.x, view.y - origin.y, view.z), new Cesium.Matrix4());
  camera.lookAtTransform(frame, new Cesium.HeadingPitchRange(view.heading, view.pitch, view.range));
  changes++;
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
  const degrees = Math.round(view.heading * 180 / Math.PI) % 360;
  $('compass').firstElementChild.style.transform = `rotate(${-view.heading}rad)`;
  $('compass').setAttribute('aria-label', degrees === 0 ? 'Compass: north is up. Press to turn the map to north.' :
    `Compass: the map is turned ${degrees} degrees clockwise from north. Press to turn the map to north.`);
  $('tilt-toggle').setAttribute('aria-pressed', String(view.pitch > PITCH_MIN + 0.05));
  document.body.dataset.heading = view.heading.toFixed(4);
  document.body.dataset.pitch = view.pitch.toFixed(4);
  updateLinks(toFragmentView(view, cameraShape()), target);
}

// The ground under the camera, from the tileset itself, so the camera can be kept above terrain and structures. The sample is reused
// while the camera stays within a few metres of where it was taken.
// The grid height of the tileset's surface under a point (any height; the surface is found from above), or null before its tiles are drawn.
function sampleGround(x, y, z) {
  try {
    if (scene.sampleHeightSupported && tileset && z < 5000) {
      const place = Cesium.Cartographic.fromCartesian(gridToWorld(x, y, z));
      const height = scene.sampleHeight(place);
      // The grid frame is flat and the ellipsoid curves, so measure the ground as a height below the point, not from the ellipsoid.
      if (Number.isFinite(height)) return z - (place.height - height);
    }
  } catch (error) { /* no sample: the callers go without */ }
  return null;
}

let floorSample = null;
function groundFloor(candidate) {
  const at = cameraPosition(candidate);
  const now = performance.now();
  // A sample costs a small extra draw, so a moving camera reuses one for 100 ms whatever its distance (the settle step after the gesture
  // samples again), and a still one for 2 s within 25 m.
  if (floorSample && (now - floorSample.at < 100 ||
      (Math.hypot(at[0] - floorSample.x, at[1] - floorSample.y) < 25 && now - floorSample.at < 2000))) return floorSample.z;
  let z = sampleGround(at[0], at[1], at[2]);
  // The camera stays above the water: the shader draws the water seen from above only.
  const waterHeight = aerial.waterAt(at[0], at[1]);
  if (waterHeight !== null) z = Math.max(z ?? waterHeight, waterHeight);
  floorSample = {x: at[0], y: at[1], z, at: now};
  return z;
}

// Gestures that change the pitch clamp it themselves (`orbit`, `tiltBy`), so a view looking straight down, as the first view and the presets
// do, stays exactly so through zooming, panning and settling.
function changeView(next) {
  view = constrainView(next, {...limits, floor: groundFloor(next), clampPitch: false});
  applyView();
}

// A view with its pivot on the ground under it, from the tileset, once the tiles there are drawn. A 2D position has no height, so the page
// starts at a nominal one; the camera keeps its distance to the pivot, so the ground keeps the scale of the 2D zoom it came from.
function onGround(candidate) {
  const z = sampleGround(candidate.x, candidate.y, candidate.z);
  return z === null ? candidate : {...candidate, z: Math.max(z, 0)};
}
let placed = null; // the view the page took on arrival; while `view` is still it, the ground height is adjusted as tiles arrive
function adjustToGround() {
  if (!view || view !== placed) return;
  const grounded = onGround(view);
  if (Math.abs(grounded.z - view.z) < 0.01) return;
  changeView(grounded);
  placed = view;
}

// Picking reads the last frame's depth buffer, which is current only if the camera has not moved since that frame was drawn.
scene.preRender.addEventListener(() => { drawnChanges = changes; });
scene.postRender.addEventListener(() => { depthChanges = drawnChanges; });
const depthIsCurrent = () => depthChanges === changes;

/** The tileset's surface under a screen point, in grid metres, or null (nothing drawn there, or the depth buffer is stale). */
function pickGround(x, y) {
  if (!depthIsCurrent() || !scene.pickPositionSupported) return null;
  const world = scene.pickPosition(new Cesium.Cartesian2(x, y));
  if (!world) return null;
  const local = Cesium.Matrix4.multiplyByPoint(Cesium.Matrix4.inverseTransformation(gridModelMatrix(), new Cesium.Matrix4()), world, new Cesium.Cartesian3());
  return [local.x, local.y, local.z];
}
const groundAt = (x, y) => groundPoint(view, cameraShape(), x, y, pickGround(x, y));

// Move the pivot to the ground at the middle of the screen without moving the camera, so turning and zooming happen about what is in view.
function reanchor() {
  const shape = cameraShape();
  const hit = pickGround(shape.width / 2, shape.height / 2);
  if (hit) view = anchorAtDepth(view, depthOf(view, hit));
}

// After a gesture: draw once so the depth buffer is current, then re-anchor and lift a camera that ended up too low.
let settleTimer = 0, busy = false;
function settle() {
  settleTimer = 0;
  if (!view || busy) return;
  widget.render();
  reanchor();
  floorSample = null;
  changeView(view);
  report();
}
function scheduleSettle() { clearTimeout(settleTimer); settleTimer = setTimeout(settle, 250); }

const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
let animation = 0;
const cancelAnimation = () => { cancelAnimationFrame(animation); animation = 0; };
// Animate the view: `frame(t)` gives the view at t from 0 to 1. Any input cancels it. Reduced motion jumps to the end.
function animate(milliseconds, frame) {
  cancelAnimation();
  if (reducedMotion.matches) { changeView(frame(1)); scheduleSettle(); return; }
  const started = performance.now();
  const step = now => {
    const t = Math.min(1, (now - started) / milliseconds);
    changeView(frame(t));
    if (t < 1) animation = requestAnimationFrame(step); else { animation = 0; scheduleSettle(); }
  };
  animation = requestAnimationFrame(step);
}
const zoomLevels = levels => {
  const start = view, target = [view.x, view.y, view.z];
  animate(250, t => zoomAbout(start, target, 0.5 ** (levels * easeOut(t)), limits));
};

// Google Maps' controls (ADR 0059, Controls). Mouse: drag pans by grabbing the ground; right-drag, middle-drag or Ctrl-drag turns and tilts; the
// wheel zooms toward the cursor; a double click zooms in toward the point. Touch: one finger pans; two fingers pinch to zoom, twist to turn
// and drag together up or down to tilt. Pressing or releasing Ctrl (or Cmd) during a left-drag switches between panning and turning at the
// next move, as holding it from the start would. Keys (map focused): arrows pan, Shift+arrows turn and tilt, + and - zoom, Home returns.
function bindControls(canvas, stage) {
  const pointers = new Map();
  let gesture = null, wheel = null;
  const at = event => { const box = canvas.getBoundingClientRect(); return {x: event.clientX - box.left, y: event.clientY - box.top}; };
  const finish = () => { gesture = null; busy = false; scheduleSettle(); };
  const startPan = (x, y, button = 0) => { gesture = {kind: 'pan', grab: groundAt(x, y), button}; };
  const startRotate = button => { reanchor(); gesture = {kind: 'rotate', button}; };
  canvas.addEventListener('contextmenu', event => event.preventDefault());
  canvas.addEventListener('pointerdown', event => {
    if (!view || (event.pointerType === 'mouse' && event.button > 2)) return;
    stage.focus({preventScroll: true});
    cancelAnimation();
    canvas.setPointerCapture(event.pointerId);
    pointers.set(event.pointerId, {...at(event), type: event.pointerType});
    busy = true;
    if (pointers.size === 1) {
      const point = pointers.get(event.pointerId);
      // The button is kept: a move event does not say which button is down, and the modifiers are read again on every move.
      const button = event.pointerType === 'mouse' ? event.button : 0;
      if (dragKind(event) === 'rotate') startRotate(button); else startPan(point.x, point.y, button);
    } else if (pointers.size === 2) {
      const [a, b] = [...pointers.values()];
      const middle = {x: (a.x + b.x) / 2, y: (a.y + b.y) / 2};
      reanchor();
      gesture = {kind: 'touch', last: [{x: a.x, y: a.y}, {x: b.x, y: b.y}], target: groundAt(middle.x, middle.y), lockY: middle.y,
        tilt: 0, tilting: false, twist: 0, twisting: false};
    }
  });
  const release = event => {
    if (!pointers.delete(event.pointerId)) return;
    if (pointers.size === 0) finish();
    else if (pointers.size === 1 && gesture?.kind === 'touch') { const [rest] = pointers.values(); startPan(rest.x, rest.y); }
  };
  canvas.addEventListener('pointerup', release);
  canvas.addEventListener('pointercancel', release);
  canvas.addEventListener('pointermove', event => {
    const last = pointers.get(event.pointerId);
    if (!last || !view || !gesture) return;
    const now = at(event), dx = now.x - last.x, dy = now.y - last.y;
    last.x = now.x;
    last.y = now.y;
    if (last.type === 'mouse' && (gesture.kind === 'pan' || gesture.kind === 'rotate')) {
      const kind = dragKind({pointerType: 'mouse', button: gesture.button, ctrlKey: event.ctrlKey, metaKey: event.metaKey});
      // A pan taken over grabs the ground under the cursor now, so the view does not jump.
      if (kind !== gesture.kind) { if (kind === 'rotate') startRotate(gesture.button); else startPan(now.x, now.y, gesture.button); }
    }
    if (gesture.kind === 'pan') {
      if (gesture.grab) changeView(grabPan(view, cameraShape(), gesture.grab, now.x, now.y));
    } else if (gesture.kind === 'rotate') {
      changeView({...view, ...orbit(view, dx, dy)});
    } else if (gesture.kind === 'touch' && pointers.size >= 2) {
      const [a, b] = [...pointers.values()];
      const change = twoFingers(gesture.last, [{x: a.x, y: a.y}, {x: b.x, y: b.y}]);
      gesture.last = [{x: a.x, y: a.y}, {x: b.x, y: b.y}];
      let next = gesture.target && change.scale > 0 ? zoomAbout(view, gesture.target, 1 / change.scale, limits) : view;
      // Turning and tilting wait for a deliberate move, so a plain pinch does not wobble the view.
      gesture.twist += change.twist;
      const turn = gesture.twisting ? change.twist : Math.abs(gesture.twist) > TOUCH_TWIST_DEAD_RADIANS ?
        gesture.twist - Math.sign(gesture.twist) * TOUCH_TWIST_DEAD_RADIANS : 0;
      if (turn !== 0) gesture.twisting = true;
      gesture.tilt += change.dy;
      const lift = gesture.tilting ? change.dy : Math.abs(gesture.tilt) > TOUCH_TILT_DEAD_PIXELS ?
        gesture.tilt - Math.sign(gesture.tilt) * TOUCH_TILT_DEAD_PIXELS : 0;
      if (lift !== 0) gesture.tilting = true;
      if (turn !== 0) next = turnBy(next, -turn);
      if (lift !== 0) next = tiltBy(next, -lift * TILT_PER_PIXEL); // (tilting clamps the pitch, so a pinch alone leaves straight down alone)
      // The point first under the middle of the fingers stays under it (the height of the middle is held), so the view also pans.
      if (gesture.target) next = grabPan(next, cameraShape(), gesture.target, change.midpoint.x, gesture.lockY);
      changeView(next);
    }
  });
  canvas.addEventListener('wheel', event => {
    event.preventDefault();
    if (!view) return;
    cancelAnimation();
    const point = at(event), now = performance.now();
    // Every wheel event of one burst zooms about the same ground point: the depth buffer is not redrawn between them.
    if (!wheel || now - wheel.time > 300 || Math.hypot(point.x - wheel.x, point.y - wheel.y) > 3) {
      wheel = {...point, target: groundAt(point.x, point.y) ?? [view.x, view.y, view.z]};
    }
    wheel.time = now;
    changeView(zoomAbout(view, wheel.target, Math.exp(wheelExponent(event)), limits));
    scheduleSettle();
  }, {passive: false});
  canvas.addEventListener('dblclick', event => {
    if (!view || event.ctrlKey || event.metaKey || event.button !== 0) return;
    const point = at(event), start = view, target = groundAt(point.x, point.y) ?? [view.x, view.y, view.z];
    animate(250, t => zoomAbout(start, target, DOUBLE_CLICK_ZOOM ** easeOut(t), limits));
  });
  // Held arrow keys (ADR 0059, Controls): each key down is one direction on its axis; a frame loop ramps each axis's speed toward the sum of
  // the held directions, so motion eases in on press and out on release. Reduced motion skips the ramps, not the motion.
  const held = new Map(); // key -> {axis, direction}
  let motion = null;      // {turn, slide, tilt, time, frame} while moving
  const target = axis => Math.max(-1, Math.min(1, [...held.values()].reduce((sum, hold) => sum + (hold.axis === axis ? hold.direction : 0), 0)));
  const moveHeld = now => {
    const seconds = Math.min(0.1, (now - motion.time) / 1000);
    motion.time = now;
    for (const axis of ['turn', 'slide', 'tilt']) {
      motion[axis] = reducedMotion.matches ? target(axis) : rampSpeed(motion[axis], target(axis), seconds);
    }
    let next = view;
    if (motion.turn) next = turnBy(next, easedSpeed(motion.turn) * KEY_TURN_RATE * seconds);
    if (motion.slide) next = slideForward(next, easedSpeed(motion.slide) * KEY_SLIDE_RATE * view.range * seconds);
    if (motion.tilt) next = tiltBy(next, easedSpeed(motion.tilt) * KEY_TILT_RATE * seconds);
    if (next !== view) changeView(next);
    if (motion.turn === 0 && motion.slide === 0 && motion.tilt === 0 && held.size === 0) { motion = null; busy = false; scheduleSettle(); return; }
    motion.frame = requestAnimationFrame(moveHeld);
  };
  const releaseAll = () => held.clear();
  stage.addEventListener('keyup', event => { held.delete(event.key); });
  stage.addEventListener('blur', releaseAll);
  stage.addEventListener('keydown', event => {
    if (event.key === 'Control' || event.key === 'Meta' || event.key === 'Alt') { releaseAll(); return; }
    const action = view && keyAction(event);
    if (!action) return;
    event.preventDefault();
    cancelAnimation();
    if (action.type === 'hold') {
      held.set(event.key, action);
      if (!motion) {
        if (action.axis !== 'slide') reanchor(); // turn and tilt about what is in the middle of the screen, as a drag does
        busy = true;
        motion = {turn: 0, slide: 0, tilt: 0, time: performance.now()};
        motion.frame = requestAnimationFrame(moveHeld);
      }
      return;
    }
    if (action.type === 'zoom') changeView(zoomAbout(view, [view.x, view.y, view.z], action.factor, limits));
    else if (action.type === 'home' && fitted) changeView(onGround(fitted));
    scheduleSettle();
  });
  // The on-screen controls, for a pointer without the gestures and for assistive technology.
  $('compass').addEventListener('click', () => { const start = view; if (start) animate(250, t => lerpView(start, northUp(start), easeOut(t))); });
  $('tilt-toggle').addEventListener('click', () => { const start = view; if (start) animate(250, t => lerpView(start, toggleTilt(start), easeOut(t))); });
  $('zoom-in').addEventListener('click', () => { if (view) zoomLevels(1); });
  $('zoom-out').addEventListener('click', () => { if (view) zoomLevels(-1); });
}

// The tileset. Names inside it change with content, so the page rebuilds the whole object when the index changes:
// a long-lived page then never asks for a file that retention has removed (ADR 0058, viewer contract).
let tileset = null, fitted = null, firstIndex = true, reloading = false, lastCheck = 0;

// Aerial perspective, sky and the display step (ADR 0064), from the look file the index names. `?aerial=off` leaves the pass
// out for comparisons; without a look file (environments disabled, or an older output) the page is as ADR 0059 drew it.
const LOOK_NAME = /^environment-[0-9a-f]{16}\.json$/;
const aerial = createAerial(Cesium, scene, {
  tileset: () => tileset,
  pivot: () => view,
  onBackground: rgb => { scene.backgroundColor = rgb ? Cesium.Color.fromBytes(rgb[0], rgb[1], rgb[2], 255) : FLAT_BACKGROUND; },
});
aerial.setEnabled(new URLSearchParams(location.search).get('aerial') !== 'off');
let lookName = null, oceanHeight = null;

// View-dependent water (ADR 0068): the water primitives get the page's shader when the look file carries water values and the index
// names the water normal map. `?water=off` shows the baked water every other client sees.
const WATER_NORMAL_NAME = /^water-normal-[0-9a-f]{16}\.png$/;
const water = createWater(Cesium, scene, {aerial, tileset: () => tileset});
water.setEnabled(new URLSearchParams(location.search).get('water') !== 'off');
function loadWaterNormal(index) {
  const name = index.json.root?.extras?.anaximander?.waterNormal;
  water.load(typeof name === 'string' && WATER_NORMAL_NAME.test(name) ? name : null);
}

async function loadLooks(index) {
  const name = index.json.root?.extras?.anaximander?.environment;
  const wanted = typeof name === 'string' && LOOK_NAME.test(name) ? name : null;
  // The ocean (ADR 0070): its height (grid metres) when the index lists ocean tiles; the aerial pass then gives the void its fog and plane.
  const height = index.json.root?.extras?.anaximander?.ocean?.height;
  const ocean = Number.isFinite(height) && Math.abs(height) <= 4096 ? height : null;
  if (wanted === lookName && ocean === oceanHeight) return;
  if (!wanted) { aerial.load(null); lookName = null; oceanHeight = null; return; }
  try {
    const response = await fetch(`/3d/${wanted}`);
    if (!response.ok) throw new Error(`the server answered ${response.status}`);
    aerial.load(await response.json(), wanted, {ocean});
    lookName = wanted;
    oceanHeight = ocean;
  } catch (error) {
    // The tiles still show, as ADR 0059 drew them; the next index change tries again.
    console.warn('3D look file not loaded', wanted, error);
    aerial.load(null);
    lookName = null;
    oceanHeight = null;
  }
}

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
  next.initialTilesLoaded.addEventListener(adjustToGround);
  next.allTilesLoaded.addEventListener(adjustToGround);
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
      // Like the 2D viewers: with no location in the URL, the bounding box of the grid's regions fitted into the map, straight down and north up.
      fitted = defaultView(regions.length ? regionExtent(regions) : boxExtent(box), shape);
      limits.rangeMax = maximumRange(fitted.range);
      view = supplied ? fromFragmentView(supplied.view, shape) : fitted;
      if (supplied) view.z = Math.max(view.z, 0);
      view = constrainView(view, {...limits, clampPitch: false});
      placed = view;
      applyView();
      report(); // the position readout and the 2D links are right from the first moment, not a frame later
    }
    progress.waiting('Loading 3D tiles…');
    await loadLooks(index);
    loadWaterNormal(index);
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
  // The look file shown and whether the pass is on; `setAerial(false)` for comparisons, and the diagnostics 'sky',
  // 'mask' and 'haze' for tests.
  get aerial() { return aerial.state(); },
  setAerial: on => aerial.setEnabled(on),
  // The water normal map and whether the water shader is on; `setWater(false)` shows the baked water, 'terms' the
  // shader's alpha, depth and sun share for tests.
  get water() { return water.state(); },
  setWater: on => water.setEnabled(on),
});

bindControls(widget.canvas, $('stage'));
setInterval(refreshTileset, intervalMs);
document.addEventListener('visibilitychange', () => {
  if (!document.hidden && performance.now() - lastCheck >= intervalMs) refreshTileset();
});
refreshTileset();
publishStats();
console.info(`3D page reloads the tileset index every ${intervalMs / 1000} s (default ${RELOAD_SECONDS} s).`);
