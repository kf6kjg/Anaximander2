// The 3D demo page (ADR 0059, ADR 0073): three.js with 3DTilesRendererJS showing the renderer's 3D Tiles tileset (ADR 0058) in the grid frame.
// Read-only. The tileset's frame is grid metres (x east, y north, z up, region (0,0)'s south-west corner at the origin), which is also the
// engine's world frame, shifted by `origin` so numbers stay small. Nothing here is geographic and nothing is written back.
import {mainGroup, readViewFragment, viewFragment, viewerNavigation} from './destination.js';
import {bindLayerSettings} from './layer-settings.js';
import {createRegionDirectory, fetchCatalog, regionKey} from './region-directory.js';
import {createRegionList} from './region-list.js';
import {parseLookFile} from './view3d-aerial.js';
import {createEngine} from './view3d-engine.js';
import {createHaze} from './view3d-haze.js';
import {bindControls} from './view3d-input.js';
import {MAX_REGIONS, boundsFaces, createBounds, regionHeights} from './view3d-bounds.js';
import {LIFT, MAX_LABELS, createLabels} from './view3d-labels.js';
import {createOcean} from './view3d-ocean.js';
import {oceanSidesOf} from './view3d-ocean-sides.js';
import {createPictures} from './view3d-pictures.js';
import {createPrograms, createPulse, drawnSignature} from './view3d-programs.js';
import {createTileset, skirtUniforms} from './view3d-tiles.js';
import {MIB, chooseBudget} from './view3d-budget.js';
import {plantLightUniforms} from './view3d-plants.js';
import {wallBottom} from './view3d-wall.js';
import {causticTextureSteps, createWaterPass, normalPixels, plainCausticArray} from './view3d-water-pass.js';
import {lostVariance} from './view3d-water.js';
import {CAUSTIC_CODES} from './view3d-caustics.js';
import {traceCaustics} from './view3d-caustics-trace.js';
import {MAX_PLANES, createPlanePasses, planeKey} from './view3d-planes.js';
import {createFieldPasses} from './view3d-field.js';
import {createStructureCaustics} from './view3d-structure-caustics.js';
import {fieldSolids, PANE_SLOTS, TIER_SETTINGS, ladderHold, ladderState, ladderStep, ladderWantsFrames, pinLadder, rankMirrorPlanes, rankPanePlanes} from './view3d-reflect.js';
import {IDLE_HIDE_MS, POSE_KEY, PITCH_MIN, RANGE_MAX, RANGE_MIN, RELOAD_SECONDS, boxExtent, defaultView, fragmentKey, fromFragmentView, hasPose, loadSummary, occupiedRegions, poseRecord, restorePose,
  nearestRegions, region, regionExtent, regionFlight, regionTops, regionsPollSeconds, reloadSeconds, toFragmentView, toHashView} from './view3d-logic.js';
import {anchorAtDepth, cameraPosition, constrainView, depthOf, easeOut, groundPoint, lerpView, maximumRange, projectToScreen} from './view3d-controls.js';
import {presetFromSearch, viewForPreset} from './view3d-presets.js';
import {showPresence} from './labels.js';
import {loadSettings, showSiteFooter} from './site.js';

const $ = id => document.getElementById(id);
// Absolute, from the page's own address (a launcher at `/`, or a snapshot under a subpath, ADR 0089): the loader resolves the tiles against it.
const TILESET_URL = new URL('3d/tileset.json', document.baseURI).href;
const INITIAL_LOAD_TIMEOUT_MS = 30000;
const QUIET_MS = 300; // the tileset counts as loaded once nothing has been outstanding for this long (the view's next tiles are asked for a frame later)
const params = new URLSearchParams(location.search);
const notice = message => { $('notice').textContent = message; $('notice').hidden = !message; };
const updateLinks = viewerNavigation($('viewer-links'), '/3d');

let engine;
try {
  engine = createEngine({stage: $('stage'), depth: params.get('depth') ?? 'auto'});
} catch (error) {
  $('load-progress').hidden = true;
  notice('This browser could not start WebGL, which the 3D map needs.');
  $('tileset-state').textContent = 'WebGL unavailable';
  error.handled = true;
  throw error;
}
const {THREE, renderer, scene, camera} = engine;
engine.renderer.domElement.tabIndex = -1; // the stage around it is the one tab stop

// The index is fetched while the page does the rest of its start-up, and so are the launcher's options (`site`: static mode turns off the polls,
// Refresh and presence, ADR 0089).
let earlyIndex = fetchIndex();
const siteReady = loadSettings();
earlyIndex.catch(() => {}); // refreshTileset reports the failure when it awaits this
const supplied = readViewFragment(location.hash);
const requested = presetFromSearch(location.search);
const intervalMs = reloadSeconds(location.search) * 1000;
let target = supplied?.target ?? null; // the destination the links carry: from the fragment, or the region last chosen in the directory
const stats = {loaded: 0, failed: 0, revision: 0, reloads: 0, lastIndex: null, frames: 0};
const state = {view: null, busy: false, fitted: null, limits: {rangeMin: RANGE_MIN, rangeMax: RANGE_MAX}};
let origin = {x: 0, y: 0};
let dirty = true, lastChange = performance.now(), lastMotion = performance.now(), reportPending = false;
// Whether the tilesets still fetch, decode or upload (`data-tiles-busy` also says so while shader programs that change the picture are made).
let loading = true;

// Shader programs and pictures (ADR 0095): both are made ready away from the frames, and drawn only then. `disturbed` counts the drawn frames whose time is
// not the picture's cost but the loading's, which the reflection ladder must not measure.
let disturbed = 0;
const noteWork = () => { disturbed = 2; };
const pulse = createPulse(engine.gl);
const programs = createPrograms({THREE, renderer, camera, pulse, worked: noteWork, idle: () => !loading && !state.busy && performance.now() - lastMotion > 700});
const pictures = createPictures({THREE, renderer, worked: noteWork, busy: () => programs.busy, unavailable(reason) {
  console.warn('3D pictures cannot be read', reason);
  notice(/not found/.test(reason) ? 'The 3D map\'s texture transcoder is missing, so the ground and buildings are drawn without pictures. Run python3 eng/vendor-basis.py.'
    : 'This browser cannot read the 3D map\'s pictures (it needs WebAssembly), so the ground and buildings are drawn without them. The 2D maps work.');
}});
const prepare = (entries, options) => { const job = programs.prepare(entries, options); if (!job.ready) void job.promise.then(() => { dirty = true; }); return job; };
/** The programs every frame needs, and those of the look file's passes and of what stands in for the water: nothing is drawn before them. */
let screenJob = prepare(engine.programEntries(false)), looksJob = null;
const drawable = () => screenJob.ready && Boolean(looksJob?.ready);
// The opaque materials of the tiles held, by what decides their program: signature -> [{mesh, material}].
const opaque = new Map();
/** A model's opaque meshes with their materials; its water and panes only while the tiles' own are drawn. */
function opaqueOf(root, ownWater = false) {
  const list = [];
  root.traverse(mesh => {
    if (!mesh.isMesh || !ownWater && ['water', 'pane', 'side'].includes(mesh.userData.anaxKind)) return;
    for (const material of Array.isArray(mesh.material) ? mesh.material : [mesh.material]) list.push({mesh, material, signature: drawnSignature(mesh, material)});
  });
  return list;
}
/** The numbers of clipping planes the opaque scene is drawn with at a tier of the ladder: the mirrors and refraction planes clip at their plane, a pane's also at the ocean. */
const clipsAt = tier => [0, ...(planeCap > 0 || TIER_SETTINGS[tier].planes > 0 ? [1] : []), ...(TIER_SETTINGS[tier].panes > 0 ? [2] : [])];
function opaqueEntries(list, config) {
  const seen = new Set(), code = CAUSTIC_CODES[config.tier] ?? 0, clips = clipsAt(config.ladder);
  return list.filter(({signature}) => !seen.has(signature) && seen.add(signature)).map(({mesh, material, signature}) => ({key: signature, mesh, material,
    defines: structureCaustics.definesAt(material, code), clips: material.isRawShaderMaterial ? [0] : clips}));
}
let lost = false; // the WebGL context is lost: nothing is drawn, and nothing counts as loaded
/**
 * The water pass's gate (view3d-water-pass.js): whether everything a config draws with is ready. The first config is needed for the picture; later ones are
 * the ladder's, which wait for the page to rest, one program at a time.
 */
let gateJob = null, atOnce = false, nextAtOnce = false, fieldsAtOnce = false;
const fieldJobs = new Map();
const waterWanted = () => water.requested && Boolean(look.parsed?.water) && (!look.loaded || look.normalTexture !== null);
function gate(config) {
  if (atOnce || nextAtOnce) return true;
  // After the small programs and the first tiles: a driver may hold the card for seconds while it compiles the water's, and nothing would show until then.
  if (!drawable() || !look.loaded || firstTiles === null) return false;
  const key = JSON.stringify([config, waterWanted()]);
  if (gateJob?.key !== key) {
    programs.drop(gateJob?.job);
    const code = CAUSTIC_CODES[config.tier] ?? 0;
    gateJob = {key, job: prepare([...opaqueEntries([...opaque].map(([signature, [first]]) => ({...first, signature})), config),
      ...(waterWanted() ? [...engine.programEntries(true), ...(config.refract ? fields.programEntries(code) : []), ...water.programEntries(config, water.ready)] : water.flatEntries(config))],
    {optional: water.ready})};
  }
  return gateJob.job.ready;
}
gate.fielded = (material, defines) => {
  if (atOnce || fieldsAtOnce) return true;
  const entry = water.entryFor(material, defines), key = entry.key + JSON.stringify(defines);
  if (!fieldJobs.has(key)) fieldJobs.set(key, prepare([entry]));
  return fieldJobs.get(key).ready;
};
/** A change asked for through `anax3d` is drawn by the next frame, whatever it has to wait for: checks and measurements read the picture right after it. */
function now3d(change) {
  atOnce = true;
  try {
    const result = change();
    water.force();
    return result;
  } finally {
    atOnce = false;
    nextAtOnce = fieldsAtOnce = true;
    dirty = true;
  }
}
/** A model's programs, before its tile is shown: at the config drawn and the one the gate holds back, should they change while it waits, again. */
async function prepareTile(root, alive) {
  structureCaustics.dress(root);
  const list = opaqueOf(root, !water.active), configs = () => [water.config, water.waiting].filter(Boolean);
  await screenJob.promise;
  await looksJob?.promise;
  for (let turn = 0; turn < 4 && alive(); turn++) {
    const at = configs(), key = JSON.stringify(at);
    await prepare(at.flatMap(config => opaqueEntries(list, config))).promise;
    if (key === JSON.stringify(configs())) return;
  }
}
/**
 * Whether programs, or the caustic patterns, that will still change the settled picture are being made, or will be: the first config's are asked for only once the first
 * tiles show, also where there is no water to draw, and the page must not call itself loaded before.
 */
const compiling = () => lost || !drawable() || programs.required > 0 || !water.ready || water.unfielded > 0 || look.causticPending;
/** Whether a call that waits for the GPU process would wait for a shader compile. */
const stalled = () => programs.making > 0 && !pulse.near;

// The most memory a view's tiles may take (ADR 0073, amended 2026-12-21; view3d-budget.js): by the device, or `?tileBudget=MIB`. A view that needs more is
// drawn with less detail.
const tileBudget = chooseBudget({pinned: params.get('tileBudget'), touch: matchMedia('(hover: none) and (pointer: coarse)').matches, deviceMemory: navigator.deviceMemory});

function publishStats() {
  const data = document.body.dataset, detail = current?.stats.detail ?? 'full';
  data.tilesDetail = detail;
  data.tilesLoaded = stats.loaded;
  data.tilesFailed = stats.failed;
  data.tilesetRevision = stats.revision;
  data.tilesetReloads = stats.reloads;
  $('tile-stats').textContent = `${stats.loaded.toLocaleString()} tiles loaded` + (stats.failed ? `, ${stats.failed} failed` : '')
    + (detail === 'reduced' ? `, less detail to fit ${Math.round(tileBudget.bytes / MIB).toLocaleString()} MiB` : '');
}

// The tilesets the page holds: the one shown (`current`), and while the index has changed the new one being filled (`building`).
let current = null, building = null;
const layers = () => [current, building].filter(Boolean);

// Load progress (ADR 0059): what the tilesets still have to fetch or decode for the current view. The renderer counts requests queued or in
// flight and tiles being decoded; the page adds the tiles finished since it last went idle, so the bar shows how much of the work seen so far
// is done (the total grows as a closer view asks for finer tiles). It hides when nothing is left.
const progress = (() => {
  const bar = $('load-progress'), fill = $('load-fill'), text = $('load-text'), live = $('load-status');
  let done = 0, hideTimer = 0, announced = false, idleSince = null;
  const show = summary => {
    bar.hidden = false;
    bar.setAttribute('aria-valuenow', summary.percent);
    bar.setAttribute('aria-valuetext', summary.text);
    fill.style.width = summary.percent + '%';
    text.textContent = summary.text;
  };
  function update() {
    let pending = 0, processing = 0, rooting = false, unsettled = false;
    for (const layer of layers()) { const c = layer.counts(); pending += c.pending; processing += c.processing; rooting ||= !layer.rootLoaded; unsettled ||= layer.rootLoaded && c.unsettled; }
    const summary = loadSummary({pending, processing, done});
    // Tiles refused, or a finer view still to be tried (the budget): not all loaded, so frames go on, but nothing is on its way for the bar to show.
    loading = summary.busy || rooting || unsettled;
    // Tiles in place but a program that changes the picture still being made (ADR 0095): not all loaded either.
    const making = compiling(), busy = loading || making;
    const now = performance.now(), data = document.body.dataset;
    if (busy) idleSince = null; else idleSince ??= now;
    for (const layer of layers()) layer.busy = loading;
    data.tilesPending = pending;
    data.tilesProcessing = processing;
    data.tilesBusy = busy;
    data.programsBusy = making;
    if (current && data.tilesDetail !== current.stats.detail) publishStats();
    if (loading) lastChange = now;
    if (busy && !rooting) {
      data.allTilesLoaded = 'false';
      clearTimeout(hideTimer);
      hideTimer = 0;
      if (summary.busy) {
        show(summary);
        if (!announced) { announced = true; live.textContent = 'Loading 3D tiles'; }
      } else if (making && !bar.hidden) {
        text.textContent = 'Preparing the picture…';
        bar.setAttribute('aria-valuetext', text.textContent);
      }
    } else if (!busy) {
      if (idleSince !== null && now - idleSince >= QUIET_MS && current) {
        if (data.allTilesLoaded !== 'true') data.allTilesLoaded = 'true';
        if (data.initialTilesLoaded !== 'true' && state.view) data.initialTilesLoaded = 'true';
      }
      // Before the first tileset there is nothing to call loaded: the bar goes on saying what the page waits for.
      if (!hideTimer && !bar.hidden && current) {
        // A view change can ask for more tiles a moment after the last ones arrive: wait before hiding.
        show(summary);
        hideTimer = setTimeout(() => {
          hideTimer = 0;
          data.allTilesLoaded = 'true'; // quiet for longer than the quiet period by now
          if (state.view) data.initialTilesLoaded = 'true';
          bar.hidden = true;
          done = 0;
          announced = false;
          live.textContent = data.tilesDetail === 'reduced' ? '3D tiles loaded, with less detail to fit in memory' : '3D tiles loaded';
        }, IDLE_HIDE_MS);
      }
    }
  }
  return {
    update,
    // Before any tileset exists the bar has no count to show, only what the page is waiting for.
    waiting(message) {
      bar.hidden = false;
      bar.removeAttribute('aria-valuenow');
      bar.setAttribute('aria-valuetext', message);
      fill.style.width = '0%';
      text.textContent = message;
    },
    stop() { clearTimeout(hideTimer); hideTimer = 0; bar.hidden = true; announced = false; },
    loaded() { done++; },
  };
})();
setInterval(progress.update, 100);

// The look file's parsed values (ADR 0064): read for the camera's water floor and reported in `anax3d.aerial`; the haze and sky pass
// (view3d-haze.js) and the water pass (view3d-water-pass.js) draw from them.
const LOOK_NAME = /^environment-[0-9a-f]{16}\.json$/;
const WATER_NORMAL_NAME = /^water-normal-[0-9a-f]{16}\.png$/;
const look = {name: null, parsed: null, ocean: null, normalName: null, normalTexture: null, normalPixels: null, causticArray: null, causticKey: null, causticMap: null, causticMs: null, causticTrace: null,
  causticWorker: null, causticData: null, causticPending: false, loaded: false};
const flags = {water: params.get('water') !== 'off'};
// The skirts' strata (ADR 0075): on by default, off with /3d?strata=off or `anax3d.setStrata(false)` (the edge colour and the gradient stay).
skirtUniforms.u_strata.value = params.get('strata') === 'off' ? 0 : 1;
// The plants' baked light (ADR 0082): on by default, off with /3d?plantLight=off or `anax3d.setPlantLight(false)` (the plants as ADR 0080 drew them).
plantLightUniforms.anaxPlantLightOn.value = params.get('plantLight') === 'off' ? 0 : 1;
// The haze and sky pass (ADR 0064): on by default, off with /3d?aerial=off, or one of its diagnostics through `anax3d.setAerial`.
const haze = createHaze();
haze.setMode(params.get('aerial') !== 'off');
// With the pass on, silhouettes blend into the sky's horizon colour, not the page's flat one.
const syncBackground = () => { engine.background = haze.background; dirty = true; };
// The water pass (ADR 0076): region water and its side panes drawn over the opaque pass's colour and depth. On by default, off with
// /3d?water=off or `anax3d.setWater(false)` (the tiles' own baked water and opaque panes show); it needs a schema 3 look file and the normal map.
const water = createWaterPass({haze, THREE, gate});
// `?water=nosun`: the water without the sun's specular, the seam check's switch (`anax3d.setWater('nosun')` likewise). `?water=hidden`: no region water
// or side panes at all, what is under them left in plain sight (`anax3d.setWater('hidden')`), for looking into a deep region.
water.setMode(['nosun', 'hidden'].includes(params.get('water')) ? params.get('water') : flags.water);
// Refraction (ADR 0076 amended): on by default (REFRACTION_ON); off with /3d?refraction=off or
// `anax3d.setRefraction(false)`. The regions' water bends by the bed trace; the ocean bends only with its clipped source (below), not drawn by default.
if (params.has('refraction')) water.setRefraction(params.get('refraction') !== 'off');
// The bed caustics (ADR 0087): on by default, their tier following the reflection ladder's (below): `best` and `full` draw every
// wave layer's photon pattern ('layers'), `reduced` the finest layer's ('fine'), `off` the procedural lines ('procedural'). The patterns are traced here
// from the normal map after it loads (`buildCaustics`). /3d?caustics=layers|fine|procedural or `anax3d.setCaustics(<tier>)` pins a tier ('auto' follows
// the ladder again); /3d?caustics=off or `anax3d.setCaustics(false)` draws the water exactly as before the bed caustics.
if (params.has('caustics')) water.setCaustics(params.get('caustics'));
// The ocean (ADR 0076): bottomless water at the index's ocean height outside every region, drawn by the page with the water pass's shader (over the
// scene while the pass draws, flat into the opaque pass while it is off). On by default, off with /3d?ocean=off or `anax3d.setOcean(false)`, or a diagnostic
// ('coast'). The server's ocean nodes are skipped whenever the index names an ocean and the look file has the water values (`createTileset({skipOcean})`).
const ocean = createOcean({THREE, haze, water, makeMaterial: water.oceanMaterial});
ocean.setMode(params.get('ocean') !== 'off');
scene.add(ocean.mesh);
// The refraction sources (ADR 0076 amended): the opaque scene drawn again under a water plane in view, which the water's shaders march
// the bent ray through. Since the bed trace the regions trace their beds instead and only the ocean's plane is a candidate; its pass cost SwiftShader
// about 60 ms a frame wherever the ocean is in view, past the quarter-frame budget, so by default none is drawn and the bottomless ocean shows the
// unbent ray (the deep colour, or terrain beyond through the skirts, as before). The skirts' raw shader clips itself.
let lastCandidates = [];
// `?refractionPlanes=N` draws up to N planes a frame (default 0; at most MAX_PLANES): 1 bends the ocean through its clipped source.
const planeCap = params.has('refractionPlanes') ? Math.min(MAX_PLANES, Math.max(0, Math.floor(Number(params.get('refractionPlanes')) || 0))) : 0;
// The skirts' raw shader clips itself to the plane a per-plane pass keeps (null: none).
const clipUniform = (u, plane) => (plane ? u.value.set(plane.normal.x, plane.normal.y, plane.normal.z, plane.constant) : u.value.set(0, 0, 0, 0));
const clipSkirts = (plane, under = null) => { clipUniform(skirtUniforms.u_clip, plane); clipUniform(skirtUniforms.u_clipUnder, under); };
const refraction = createPlanePasses({THREE, engine, keep: 'below', cap: planeCap,
  onClip: clipSkirts});
// Reflections (ADR 0076 amended): the opaque scene drawn again for the ocean's plane and the most prominent other water height in view, from
// the eye mirrored under each and kept above it, which the water reads in place of the sky where it has content. The quality ladder (view3d-reflect.js)
// chooses the tier from the measured frame time: `best`, `full`, `reduced` or `off`; `?reflections=<tier>` or `anax3d.setReflections(<tier>)` pins it
// (`'auto'` lets the ladder choose again).
let ladder = ladderState(params.get('reflections'), performance.now());
const followLadder = () => water.setLadder(ladder.tier, TIER_SETTINGS[ladder.tier].planes > 0);
followLadder();
let lastMirrors = [];
const mirrors = createPlanePasses({THREE, engine, keep: 'above', mirror: true, cap: 0, scale: TIER_SETTINGS.full.scale,
  onClip: clipSkirts});
// The panes' mirrors (ADR 0076 amended): on the tiers that give panes their own (`best` and `full`), the vertical plane of each pane side the
// eye is outside of, up to PANE_SLOTS a frame (the sides of a water box seen from outside), drawn side by side into one target the pane shader reads.
// What the page's ocean hides is left out of them (`floor`).
const paneMirrors = createPlanePasses({THREE, engine, keep: 'above', mirror: true, cap: 0, scale: TIER_SETTINGS.full.scale, slots: PANE_SLOTS,
  onClip: clipSkirts, floor: () => (ocean.drawn === 'water' ? ocean.height : null)});
let lastPanes = [];
// The structure fields (ADR 0076 amended): the submerged structures under each water plane in view (nearest first, up to FIELD_PLANES),
// drawn from above and below into a height field the region water traces its bent ray through with the bed. `?refraction=off` draws none.
// Caustics on the structures and plants (ADR 0087): their materials and the fields' top pass take the bed's gain on what lies under the water.
const structureCaustics = createStructureCaustics({THREE, water});
const fields = createFieldPasses({THREE, engine, caustics: structureCaustics});
let solids = 2; // how many a texel holds: `fieldSolids`, a step under the reflection ladder
const fieldCorners = [[-1, -1], [1, -1], [1, 1], [-1, 1]];
function cameraRays() {
  camera.updateMatrixWorld();
  const m = camera.matrixWorld.elements, tanY = Math.tan(camera.fov * Math.PI / 360), tanX = tanY * camera.aspect;
  const eye = [m[12] + origin.x, m[13] + origin.y, m[14]];
  const corners = fieldCorners.map(([x, y]) => {
    const d = [0, 1, 2].map(k => m[k] * x * tanX + m[4 + k] * y * tanY - m[8 + k]), l = Math.hypot(...d);
    return d.map(c => c / l);
  });
  return {eye, corners};
}
// The mirrors' cameras for the tile renderer, copies kept from frame to frame, and last frame's views.
const tileCameras = [], cssSize = new THREE.Vector2();
const tileCamera = offset => i => (tileCameras[offset + i] ??= new THREE.PerspectiveCamera());
let mirrorViews = [];
// The view's changes, so a drawn frame knows whether the camera moved since the last (the ladder drops only from frames it measured, and climbs once settled).
let viewVersion = 0, sampledVersion = 0, lastDrawn = null;
// The water the camera must stay above: a region's, or the ocean's over the void (the camera floor; the server's ocean tiles gave it).
const waterAt = (x, y) => look.parsed?.regions.get(`${Math.floor(x / 256)},${Math.floor(y / 256)}`)?.water ?? ocean.height;

// Region bounds and labels (ADR 0073 amended): hatched faces drawn after the haze and DOM tags over the canvas, from the catalog (`/api/map`, polled
// at `/api/regions`) and the index. Each follows its shared layer switch (`anaximander.demo.layer.grid` and `.labels`) unless pinned off by `?bounds=off`,
// `?labels=off` or `anax3d.setBounds(false)` / `setLabels(false)`.
const bounds = createBounds({THREE});
const labels = createLabels({container: $('label-layer'), size: () => ({width: Math.max(1, $('stage').clientWidth), height: Math.max(1, $('stage').clientHeight)})});
const layerFlags = {bounds: true, labels: true}; // the API's say (the switches and the URL are read where they apply)
function applyLayers() {
  bounds.setRequested($('grid-toggle').checked && layerFlags.bounds && params.get('bounds') !== 'off');
  labels.setRequested($('labels-toggle').checked && layerFlags.labels && params.get('labels') !== 'off');
  dirty = true;
}
// The region directory: Leaflet's list, search and polling, from the shared modules.
const directory = createRegionDirectory();
const regionList = createRegionList($('regions'), region => flyToRegion(region));
let regionTopMap = new Map(), overlayRevision = 0, overlayKey = '';

const cameraShape = () => ({heightPx: Math.max(1, $('stage').clientHeight), width: Math.max(1, $('stage').clientWidth),
  height: Math.max(1, $('stage').clientHeight), fovy: THREE.MathUtils.degToRad(camera.fov)});
const requestRender = () => { dirty = true; };

function applyView() {
  engine.setView(state.view);
  dirty = true;
  lastMotion = performance.now();
  viewVersion++;
  if (!reportPending) {
    reportPending = true;
    requestAnimationFrame(() => { reportPending = false; report(); });
  }
}

function report() {
  const view = state.view, at = region(view);
  $('position').textContent = `Region ${at.x}, ${at.y} · local ${at.localX.toFixed(0)}, ${at.localY.toFixed(0)} · ${view.range.toFixed(0)} m away`;
  const degrees = Math.round(view.heading * 180 / Math.PI) % 360;
  $('compass').firstElementChild.style.transform = `rotate(${-view.heading}rad)`;
  $('compass').setAttribute('aria-label', degrees === 0 ? 'Compass: north is up. Press to turn the map to north.' :
    `Compass: the map is turned ${degrees} degrees clockwise from north. Press to turn the map to north.`);
  $('tilt-toggle').setAttribute('aria-pressed', String(view.pitch > PITCH_MIN + 0.05));
  document.body.dataset.heading = view.heading.toFixed(4);
  document.body.dataset.pitch = view.pitch.toFixed(4);
  updateLinks(toFragmentView(view, cameraShape()), target);
}

// The address follows the camera (ADR 0076 amended): HASH_MS after a move settles (a gesture, a flight or `anax3d.setView`), the view's
// fragment (the 2D viewers' x, y and zoom, the pose and the destination: toHashView) replaces the page's history entry, so a reload or a shared link
// comes back to the view; so does a pose the tab kept and restored on a reload. The arrival view and the ground adjustments as tiles arrive leave
// the address as it was entered.
const HASH_MS = 400;
let hashTimer = 0;
function followHash() {
  clearTimeout(hashTimer);
  hashTimer = setTimeout(() => {
    hashTimer = 0;
    if (!state.view) return;
    const fragment = viewFragment(toHashView(state.view, cameraShape()), target);
    if (fragment !== location.hash) history.replaceState(history.state, '', fragment);
  }, HASH_MS);
}

// The ground under the camera, from the tiles themselves, so the camera can be kept above terrain and structures. The sample is reused
// while the camera stays within a few metres of where it was taken.
function sampleGround(x, y) { return current?.sampleHeight(x, y) ?? null; }

let floorSample = null;
function groundFloor(candidate) {
  const at = cameraPosition(candidate);
  const now = performance.now();
  // A sample costs a few ray tests, so a moving camera reuses one for 100 ms whatever its distance (the settle step after the gesture
  // samples again), and a still one for 2 s within 25 m.
  if (floorSample && (now - floorSample.at < 100 ||
      (Math.hypot(at[0] - floorSample.x, at[1] - floorSample.y) < 25 && now - floorSample.at < 2000))) return floorSample.z;
  let z = sampleGround(at[0], at[1]);
  // The camera stays above the water: the page's water is drawn as seen from above only.
  const waterHeight = waterAt(at[0], at[1]);
  if (waterHeight !== null) z = Math.max(z ?? waterHeight, waterHeight);
  floorSample = {x: at[0], y: at[1], z, at: now};
  return z;
}

// Gestures that change the pitch clamp it themselves (`orbit`, `tiltBy`), so a view looking straight down, as the first view and the presets
// do, stays exactly so through zooming, panning and settling.
function changeView(next) {
  state.view = constrainView(next, {...state.limits, floor: groundFloor(next), clampPitch: false});
  applyView();
}

// A view with its pivot on the ground under it, from the tiles, once they are drawn. A 2D position has no height, so the page starts at a
// nominal one; the camera keeps its distance to the pivot, so the ground keeps the scale of the 2D zoom it came from.
function onGround(candidate) {
  const z = sampleGround(candidate.x, candidate.y);
  return z === null ? candidate : {...candidate, z: Math.max(z, 0)};
}
let placed = null; // the view the page took on arrival; while `state.view` is still it, the ground height is adjusted as tiles arrive
function adjustToGround() {
  if (!state.view || state.view !== placed) return;
  const grounded = onGround(state.view);
  if (Math.abs(grounded.z - state.view.z) < 0.01) return;
  changeView(grounded);
  placed = state.view;
}
// A restored pose is checked against the ground once the tiles are drawn: a camera that ended up under the terrain is lifted, as after any gesture.
let liftRestored = false;
function adjustRestored() {
  if (!liftRestored || !state.view || document.body.dataset.allTilesLoaded !== 'true') return;
  liftRestored = false;
  floorSample = null;
  changeView(state.view);
}
setInterval(() => { adjustToGround(); adjustRestored(); }, 300);

// Drawing: the tiles are brought up to date for the camera, then the scene is drawn. A frame is drawn when something changed and shortly after the last
// tiles arrived, so an idle page costs nothing.
const updateTiles = () => { for (const layer of layers()) layer.update(camera, renderer, mirrorViews); };
function drawFrame() {
  updateTiles();
  const view = state.view;
  haze.update(camera, cameraPosition(view), [view.x, view.y], engine.planes, engine.reversed);
  water.update(engine);
  const drawWater = water.active;
  ocean.update([view.x, view.y], drawWater);
  haze.setWater(drawWater);
  let easing = false;
  lastCandidates = [];
  const settings = TIER_SETTINGS[water.config.ladder]; // the ladder's tier, once its programs are ready
  // The region surfaces' planes in view, with each surface's height (`anaxTop`), for refraction's plane list and the mirror's.
  const regionPlanes = drawWater && (water.refraction || settings.planes > 0) ? water.candidates(camera) : [];
  if (!drawWater || !water.refraction) {
    ocean.bindRefraction(engine.target, null);
    water.bindField(() => null);
  } else {
    // The structure fields of the region planes in view.
    const {eye, corners} = cameraRays();
    fields.frame(regionPlanes, eye, corners, 2 * Math.tan(camera.fov * Math.PI / 360) / Math.max(1, engine.size.y), solids);
    water.bindField(fields.sourceFor);
    // The planes in view: only the ocean's, while it draws over the scene. A region surface traces its bent ray to its own bed and
    // marches A for what stands on it, so it needs no clipped source of its own (`water.candidates` still finds each surface's height); one at the
    // ocean's height shares the ocean's source.
    const candidates = [];
    if (ocean.drawn === 'water') candidates.push({key: planeKey(ocean.height), height: ocean.height, distance: Math.abs(camera.position.z - ocean.height)});
    lastCandidates = candidates;
    refraction.frame(candidates);
    ocean.bindRefraction(engine.target, ocean.drawn === 'water' ? refraction.sourceFor(ocean.height) : null);
    easing = refraction.easing;
  }
  // The mirrors: for the tier in force, the ocean's plane and (but for `reduced`) the most prominent other water height the eye is above.
  lastMirrors = [];
  if (drawWater && settings.planes > 0) {
    lastMirrors = rankMirrorPlanes({regions: regionPlanes, ocean: ocean.drawn === 'water' ? {key: planeKey(ocean.height), height: ocean.height} : null,
      eyeZ: camera.position.z, others: settings.others});
    mirrors.setQuality({cap: settings.planes, scale: settings.scale});
    mirrors.frame(lastMirrors);
    water.bindMirror(mirrors.sourceFor);
    ocean.bindMirror(ocean.drawn === 'water' ? mirrors.sourceFor(ocean.height) : null);
    easing ||= mirrors.easing;
  } else {
    // Off (or no water drawn): the targets go, so GL memory is what it was without reflections.
    if (mirrors.targets) mirrors.release();
    water.bindMirror(() => null);
    ocean.bindMirror(null);
  }
  // The panes' own mirrors: the pane planes in view that the eye is outside of, on the tiers that draw them.
  lastPanes = [];
  if (drawWater && settings.panes > 0) {
    const eye = cameraPosition(view);
    lastPanes = rankPanePlanes({panes: water.paneCandidates(camera), eye, cap: settings.panes});
    paneMirrors.setQuality({cap: settings.panes, scale: settings.scale});
    paneMirrors.frame(lastPanes);
    water.bindPaneMirrors(paneMirrors.drawnPlanes, paneMirrors.slots, paneMirrors.count ? paneMirrors.sourceForKey(paneMirrors.drawnPlanes[0].key) : null);
    easing ||= paneMirrors.easing;
  } else {
    if (paneMirrors.targets) paneMirrors.release();
    water.bindPaneMirrors([], PANE_SLOTS, null);
  }
  // The mirrors' cameras go to the tile renderer for the next frame: what stands behind the eye, which only a mirror shows, is loaded and drawn.
  renderer.getSize(cssSize);
  mirrorViews = [...(drawWater && settings.planes > 0 ? mirrors.mirrorViews(tileCamera(0), cssSize) : []),
    ...(drawWater && settings.panes > 0 ? paneMirrors.mirrorViews(tileCamera(MAX_PLANES), cssSize) : [])];
  updateOverlays();
  engine.render(haze.material, drawWater ? water : null, bounds.on ? bounds : null);
  // Terrain hides a tag whose anchor is behind it; the sight lines and the stamp are made only while the tags are on.
  labels.update(point => projectToScreen(view, cameraShape(), point), {sight: labels.requested ? current?.terrainSight(cameraPosition(view)) : null, stamp: () => `${viewVersion}|${current?.terrainStamp}`});
  programs.look();
  if (programs.making) pulse.mark();
  nextAtOnce = false;
  stats.frames++;
  stats.refractionPlanes = drawWater && water.refraction ? refraction.count : 0;
  stats.structureFields = drawWater && water.refraction ? fields.count : 0;
  stats.mirrorPlanes = drawWater && settings.planes > 0 ? mirrors.count : 0;
  stats.paneMirrors = drawWater && settings.panes > 0 ? paneMirrors.count : 0;
  dirty = easing || labels.pending; // a tag's terrain verdict that waits out its 100 ms interval wants one more frame
}
// The animation loop draws when something changed, shortly after the last tiles arrived, and while the reflection ladder measures. A frame drawn
// in the animation frame right after another gives the ladder the interval between them (what the eye sees); the ladder may climb on any animation frame.
const LEAVE_OUT = 6;
let leftOut = 0, shownChanged = false;
// The first frame waits for the first tiles (the sea alone has holes where the regions belong) and then this long for the water's programs (ms), which a browser
// that has them stored makes in less: a returning visitor never sees the flat water that stands in for it.
const WATER_WAIT_MS = 500;
let firstTiles = null, begun = false;
function begin(now) {
  if (begun) return true;
  if (firstTiles === null && (layers().some(layer => layer.tiles.visibleTiles.size > 0) || !loading)) firstTiles = now;
  if (firstTiles === null) return false;
  const view = state.view;
  haze.update(camera, cameraPosition(view), [view.x, view.y], engine.planes, engine.reversed);
  water.update(engine); // asks for its programs, and takes them once they are ready
  begun = !waterWanted() || water.ready || now - firstTiles > WATER_WAIT_MS;
  return begun;
}
function loop(now) {
  requestAnimationFrame(loop);
  if (!state.view) return;
  if (!drawable() || !begin(now)) {
    updateTiles();
    lastDrawn = null;
    return;
  }
  // A new program's first use waits for the GPU process to be done with the frames before: a few are left out rather than have it wait for them.
  if (programs.wantsQuiet && leftOut < LEAVE_OUT) { leftOut++; updateTiles(); lastDrawn = null; return; }
  if (!programs.wantsQuiet) leftOut = 0;
  const before = ladder.tier, holding = water.waiting !== null || (waterWanted() && !water.ready);
  const step = event => (holding ? ladderHold(ladder, event) : ladderStep(ladder, event));
  // While tiles load under a camera at rest the tilesets are updated every frame and drawn only when what they show changed: the card is needed for the uploads.
  if (!dirty && loading) { updateTiles(); dirty = shownChanged; }
  if (dirty || (!loading && performance.now() - lastChange < QUIET_MS) || (!loading && !holding && ladderWantsFrames(ladder, now))) {
    shownChanged = false;
    drawFrame();
    const moving = viewVersion !== sampledVersion;
    sampledVersion = viewVersion;
    ladder = step({now, ms: lastDrawn === null || disturbed > 0 || programs.making > 0 ? null : now - lastDrawn, moving});
    disturbed = Math.max(0, disturbed - 1);
    lastDrawn = now;
  } else {
    lastDrawn = null;
    ladder = step({now});
  }
  if (ladder.tier !== before) { dirty = true; followLadder(); }
  const held = solids;
  solids = fieldSolids(ladder, held, now);
  if (solids !== held) dirty = true;
}

// Picking reads the last frame's depth, which belongs to the camera only if it has not moved since: draw first if it has.
/** The tiles' surface under a screen point (CSS pixels from the canvas corner), in grid metres, or null. */
function pickGround(x, y) {
  if (!state.view) return null;
  if (!engine.depthIsCurrent()) drawFrame();
  return engine.pickGround(x, y);
}
// A gesture does without the depth while reading it would wait for a shader compile (the point is then taken at the pivot's height, as where nothing is drawn).
const groundAt = (x, y) => groundPoint(state.view, cameraShape(), x, y, stalled() ? null : pickGround(x, y));

// Move the pivot to the ground at the middle of the screen without moving the camera, so turning and zooming happen about what is in view.
function reanchor() {
  const shape = cameraShape();
  const hit = pickGround(shape.width / 2, shape.height / 2);
  if (hit) state.view = anchorAtDepth(state.view, depthOf(state.view, hit));
}

// After a gesture: draw once so the depth is current, then re-anchor and lift a camera that ended up too low.
// The camera's full pose is kept for this tab (ADR 0073, amended): when the view settles and when the page is hidden or left, so a reload comes back to it.
const arrival = fragmentKey(supplied?.view ?? null);
function savePose() {
  if (!state.view || !poseKept) return;
  try { sessionStorage.setItem(POSE_KEY, JSON.stringify(poseRecord(arrival, state.view, cameraShape()))); } catch { /* no storage: the view starts fresh next time */ }
}
let poseKept = false; // nothing is saved until the camera has been placed, so an early hide never overwrites a pose with the first view
addEventListener('pagehide', savePose);
let settleTimer = 0;
function settle() {
  settleTimer = 0;
  if (!state.view || state.busy) return;
  if (stalled()) { scheduleSettle(); return; }
  drawFrame();
  reanchor();
  floorSample = null;
  changeView(state.view);
  report();
  savePose();
  followHash();
}
function scheduleSettle() { clearTimeout(settleTimer); settleTimer = setTimeout(settle, 250); }

const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
const controls = bindControls({canvas: renderer.domElement, stage: $('stage'), state, changeView, groundAt, reanchor, scheduleSettle, cameraShape, onGround, reducedMotion});

// The directory and the overlays. The list, search and Refresh are Leaflet's (region-directory.js, region-list.js); choosing a region flies to it
// as Leaflet's `fit(bounds, {maxZoom: 1})` does, keeping the heading and pitch, and makes it the destination the links to the other viewers carry.
function renderRegions(reset = false) {
  regionList.setRegions(directory.matching($('search').value), directory.regions.length ? 'No matching regions.' : 'No base tiles found. Render map output, then refresh.', reset);
}
function indexDirectory() {
  directory.reindex();
  $('region-count').textContent = directory.regions.length.toLocaleString();
  renderRegions();
  overlayRevision++;
  dirty = true;
}
function setTarget(next) {
  target = next;
  regionList.setSelected(target ? regionKey(target) : null);
  labels.setSelected(target ? regionKey(target) : null);
  overlayRevision++;
  dirty = true;
  if (state.view) report();
}
function flyToRegion(region) {
  setTarget({x: region.x, y: region.y, localX: 128, localY: 128, z: 128});
  const start = state.view;
  if (!start) return;
  const ground = sampleGround(region.x * 256 + 128, region.y * 256 + 128);
  const end = constrainView(regionFlight(start, region, cameraShape(), ground === null ? start.z : Math.max(ground, 0)), {...state.limits, clampPitch: false});
  controls.animate(500, t => lerpView(start, end, easeOut(t)));
}
async function loadCatalog() {
  $('refresh').disabled = true;
  directory.beginLoad();
  try {
    const [catalog] = await Promise.all([fetchCatalog(), siteReady]); // presence is decided before the first label is written
    directory.setCatalog(catalog);
    if (catalog.title) {
      $('map-title').textContent = catalog.title;
      document.title = `${catalog.title} · 3D map · Anaximander`;
    }
    if (target && !directory.has(regionKey(target))) target = null;
    indexDirectory();
    setTarget(target);
  } catch (error) {
    regionList.setRegions([], `Could not load the region list. ${error.message}. Use Refresh to try again.`, true);
  } finally {
    $('refresh').disabled = false;
  }
}
// The region metadata poll: names, users, ratings and online state (a label follows a region going offline).
async function pollMetadata() {
  if ($('refresh').disabled || !await directory.pollMetadata()) return;
  if (target && !directory.regions.some(region => regionKey(region) === regionKey(target))) target = null;
  indexDirectory();
  setTarget(target);
  labels.refresh();
}
async function pollSample() {
  if ($('refresh').disabled || !await directory.pollSample()) return;
  regionList.refresh();
  labels.refresh();
  dirty = true;
}
// What an overlay frame draws from: the regions nearest the pivot (at most 64, both for faces and tags), rebuilt when the catalog, the index, the look
// file or the destination changed, or the pivot crossed into another region.
const heightsOf = region => {
  const key = regionKey(region);
  return regionHeights({look: look.parsed?.regions.get(key) ?? null, top: regionTopMap.get(key) ?? null, wallBottom: wallBottom(look.parsed), ocean: ocean.height});
};
function updateOverlays() {
  const view = state.view;
  if (!view || !directory.data) return;
  const key = `${overlayRevision}|${Math.floor(view.x / 256)},${Math.floor(view.y / 256)}`;
  if (key === overlayKey) return;
  overlayKey = key;
  const near = nearestRegions(directory.regions, [view.x, view.y], Math.max(MAX_REGIONS, MAX_LABELS));
  bounds.set({faces: boundsFaces(near.slice(0, MAX_REGIONS), heightsOf, target ? regionKey(target) : null), origin: engine.origin});
  labels.setRegions(near.slice(0, MAX_LABELS).map(region => ({region, anchor: [region.x * 256 + 128, region.y * 256 + 128, heightsOf(region).top + LIFT]})));
  labels.setSelected(target ? regionKey(target) : null);
}
$('search').addEventListener('input', () => {
  if (directory.data) renderRegions(true);
  $('search-status').textContent = '';
});
$('search-form').addEventListener('submit', event => {
  event.preventDefault();
  if (!directory.data) return;
  const {region, message} = directory.lookup($('search').value);
  $('search-status').textContent = message;
  if (region) flyToRegion(region);
});
$('refresh').addEventListener('click', () => { void loadCatalog(); void refreshTileset(); });
bindLayerSettings([{name: 'grid', control: $('grid-toggle')}, {name: 'labels', control: $('labels-toggle')}], applyLayers);
void loadCatalog();
// A static snapshot (ADR 0089) never changes: no polls, no Refresh, no presence; its footer names the render.
void siteReady.then(site => {
  void showSiteFooter($('site-footer'), site);
  if (site.static) {
    showPresence(false);
    $('refresh').hidden = true;
    $('labels-toggle').closest('.toggle-row').querySelector('small').textContent = 'Name, rating and coordinates';
  } else {
    setInterval(pollMetadata, regionsPollSeconds(location.search) * 1000);
    setInterval(pollSample, 2000);
  }
});

// The tileset. Names inside it change with content, so the page rebuilds the whole object when the index changes:
// a long-lived page then never asks for a file that retention has removed (ADR 0058, viewer contract).
let firstIndex = true, reloading = false, lastCheck = 0, retries = 0, retryTimer = 0;
const RETRY_FIRST_MS = 2000;

async function loadLooks(index) {
  const extras = index.json.root?.extras?.anaximander;
  const name = typeof extras?.environment === 'string' && LOOK_NAME.test(extras.environment) ? extras.environment : null;
  // The ocean (ADR 0070): its height (grid metres) when the index lists ocean tiles.
  const height = extras?.ocean?.height;
  const oceanHeight = Number.isFinite(height) && Math.abs(height) <= 4096 ? height : null;
  const normal = typeof extras?.waterNormal === 'string' && WATER_NORMAL_NAME.test(extras.waterNormal) ? extras.waterNormal : null;
  if (name !== look.name || oceanHeight !== look.ocean) {
    look.parsed = null;
    look.name = look.ocean = null;
    if (name) {
      try {
        const response = await fetch(`3d/${name}`);
        if (!response.ok) throw new Error(`the server answered ${response.status}`);
        look.parsed = parseLookFile(await response.json(), {ocean: oceanHeight});
        look.name = name;
        look.ocean = oceanHeight;
      } catch (error) {
        // The tiles still show, as ADR 0059 drew them; the next index change tries again.
        console.warn('3D look file not loaded', name, error);
      }
    }
    haze.set(look.parsed, look.name, state.view ? [state.view.x, state.view.y] : [0, 0]);
    water.sync();
    ocean.sync();
    syncBackground();
  }
  if (!looksJob || name !== null) looksJob = prepareLooks();
  if (normal !== look.normalName) {
    // The map in use goes on until the new one is here.
    let next = null, table = [];
    if (normal) {
      try {
        const texture = await new THREE.TextureLoader().loadAsync(`3d/${normal}`);
        texture.wrapS = texture.wrapT = THREE.RepeatWrapping;
        texture.colorSpace = THREE.NoColorSpace;
        // The slope its mip levels average away, which widens the glitter's lobe where a pixel covers many waves.
        const rgb = normalPixels(texture.image);
        next = {texture, rgb};
        table = rgb ? lostVariance(rgb, texture.image.width) : [];
      } catch (error) {
        console.warn('3D water normal map not loaded', normal, error);
      }
    }
    const old = look.normalTexture;
    look.normalName = next && normal;
    look.normalTexture = next?.texture ?? null;
    look.normalPixels = next?.rgb ?? null;
    water.setNormal(look.normalTexture, table);
    old?.dispose();
  }
  void buildCaustics();
  look.loaded = true;
}
const prepareLooks = () => prepare([...haze.programEntries(), ...water.flatEntries(water.config), ...bounds.programEntries()]);

// ADR 0087: the caustic patterns, traced from the normal map's bytes (never shipped) for the look of the camera's region at load (its
// sun and lean; the shader scales the depth to each look's), in a worker (ADR 0095, view3d-caustics-trace.js). Until they arrive the water reads the map
// alone and draws no caustics, or goes on with the patterns of the last look. A new map or look file starts again; a build overtaken by another is dropped.
let causticBuild = 0;
function showCaustics(array) {
  const old = look.causticArray;
  look.causticArray = array;
  water.setCausticArray(array);
  if (old !== array) old?.texture.dispose();
  dirty = true;
}
async function buildCaustics() {
  const at = state.view ? `${Math.floor(state.view.x / 256)},${Math.floor(state.view.y / 256)}` : null;
  const parsed = look.parsed, rgb = look.normalPixels, size = look.normalTexture?.image.width;
  const traced = parsed?.looks[parsed.regions.get(at)?.common ?? parsed.void]?.water ?? parsed?.looks.find(l => l.water)?.water ?? null;
  const key = rgb && traced ? `${look.normalName} ${look.name} ${traced.light.join()} ${traced.lean.join()}` : null;
  if (key === look.causticKey) return;
  const build = ++causticBuild, overtaken = () => build !== causticBuild;
  look.causticKey = key;
  look.causticPending = Boolean(key);
  if (!key || look.causticMap !== look.normalName) {
    look.causticTrace = look.causticData = null;
    showCaustics(key ? plainCausticArray(THREE, rgb, size) : null);
    look.causticMap = key && look.normalName;
  }
  if (!key) return;
  const started = performance.now();
  let made = null, array = null;
  try {
    made = await traceCaustics({rgb, size, sun: traced.light, lean: traced.lean}, {stale: overtaken});
    if (made?.patterns && !overtaken()) array = await pictures.steps(causticTextureSteps(THREE, renderer, size, made.bytes, made.patterns), () => !overtaken());
  } catch (error) {
    console.warn('3D caustic patterns not traced', error);
  }
  if (overtaken()) { array?.texture.dispose(); return; }
  look.causticPending = false;
  look.causticMs = performance.now() - started;
  look.causticWorker = made?.worker ?? null;
  look.causticTrace = array ? {sun: [...traced.light], lean: [...traced.lean]} : null;
  look.causticData = array && made;
  showCaustics(array ?? plainCausticArray(THREE, rgb, size));
}

async function fetchIndex() {
  const response = await fetch(TILESET_URL, {cache: 'no-cache'});
  if (response.status === 404) return null;
  if (!response.ok) throw new Error(`The server answered ${response.status} for the tileset index.`);
  const text = await response.text();
  return {text, json: JSON.parse(text)};
}

// `wait` is false for the first tileset: the page has nothing else to show, so the coarse tiles must draw as they arrive (it waits only for the root).
// A rebuild keeps the old tileset on screen until the new one has what the current view needs. The renderer reads the index text the page fetched
// (`rootText`), so the tiles, the look file and the revision belong to one index. A root the renderer refuses makes the layer
// `failed`, and the caller keeps what it had.
async function buildTileset(wait, rootText) {
  // The server's ocean nodes (ring and far tiles) are not fetched when the page draws the ocean: the index names an ocean height and the look file has water values.
  const skipOcean = Boolean(look.parsed?.water && look.parsed.ocean !== null);
  const layer = createTileset({url: TILESET_URL, origin, budget: tileBudget.bytes, rootText, loadAncestors: params.get('load') !== 'lean', loadSiblings: params.get('load') === 'full', skipOcean,
    wallBottom: wallBottom(look.parsed), sides: oceanSidesOf(look.parsed),
    pictures, prepare: prepareTile,
    onModel(root) {
      structureCaustics.adopt(root);
      for (const {signature, ...drawn} of opaqueOf(root)) opaque.set(signature, [...opaque.get(signature) ?? [], drawn]);
      water.adopt(root);
      fields.adopt(root);
      noteWork();
    },
    onDispose(root) {
      for (const {signature, material, mesh} of opaqueOf(root)) {
        const left = (opaque.get(signature) ?? []).filter(drawn => drawn.material !== material || drawn.mesh !== mesh);
        if (left.length) opaque.set(signature, left); else opaque.delete(signature);
      }
      water.release(root);
      fields.release(root);
      structureCaustics.release(root);
    }});
  layer.rootLoaded = false;
  layer.failed = null;
  layer.busy = true;
  layer.tiles.addEventListener('load-root-tileset', () => { layer.rootLoaded = true; dirty = true; });
  layer.tiles.addEventListener('load-model', () => { stats.loaded++; publishStats(); progress.loaded(); dirty = true; });
  layer.tiles.addEventListener('needs-update', () => { dirty = true; });
  layer.tiles.addEventListener('tile-visibility-change', () => { shownChanged = true; });
  layer.tiles.addEventListener('load-error', event => {
    if (event.tile === null) { layer.failed = event.error ?? new Error('the tileset root did not load'); return; }
    stats.failed++;
    publishStats();
    console.warn('3D tile failed', event.url, event.error?.message);
  });
  scene.add(layer.group);
  building = layer;
  dirty = true;
  // The new tileset is drawn too while it fills (so it has a camera and asks for the view's tiles); the old one goes when it is quiet.
  const deadline = performance.now() + INITIAL_LOAD_TIMEOUT_MS;
  let quiet = null;
  while (performance.now() < deadline && !layer.failed) {
    if (!wait && layer.rootLoaded) break;
    await new Promise(resolve => setTimeout(resolve, wait ? 100 : 20));
    const c = layer.counts();
    const idle = layer.rootLoaded && c.pending + c.processing === 0 && !c.unsettled;
    quiet = idle ? quiet ?? performance.now() : null;
    if (quiet !== null && performance.now() - quiet >= QUIET_MS) break;
  }
  if (layer.failed || !layer.rootLoaded) throw new Error(`the renderer did not load the tileset root (${layer.failed?.message ?? 'timed out'})`);
  return layer;
}

async function refreshTileset() {
  if (reloading) return;
  reloading = true;
  lastCheck = performance.now();
  try {
    if (!state.view) progress.waiting('Loading the tileset index…');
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
      // The index shown is back (a failed new one was replaced by the old text): nothing to rebuild, and no failure to report.
      retries = 0;
      notice('');
      $('tileset-state').textContent = `Tileset revision ${stats.revision}, checked ${new Date().toLocaleTimeString()}`;
      return;
    }
    const rootBox = index.json.root?.boundingVolume?.box;
    const box = Array.isArray(rootBox) && rootBox.length === 12 && rootBox.every(Number.isFinite) ?
      rootBox : [128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 25];
    if (!state.view) {
      // The first view is placed from the index alone, before the tileset object exists: a tileset looks at the camera to decide
      // what to fetch, and with a camera that sees none of the grid it would fetch nothing at all.
      origin = {x: Math.round(box[0] / 256) * 256, y: Math.round(box[1] / 256) * 256};
      engine.origin = origin;
      const regions = occupiedRegions(index.json);
      if (requested.preset) camera.fov = requested.preset.fov;
      camera.aspect = cameraShape().width / cameraShape().height;
      camera.updateProjectionMatrix();
      const shape = cameraShape();
      // Like the 2D viewers: with no location in the URL, the bounding box of the largest group of regions fitted into the map, straight down and north
      // up. The camera may still go out as far as the box of every region needs.
      state.fitted = defaultView(regions.length ? regionExtent(mainGroup(regions)) : boxExtent(box), shape);
      state.limits.rangeMax = maximumRange(defaultView(regions.length ? regionExtent(regions) : boxExtent(box), shape).range);
      // A reload, or a return to this tab's page, comes back to the camera it left (a preset wins; a fresh visit starts straight down).
      let stored = null;
      try { stored = sessionStorage.getItem(POSE_KEY); } catch { /* no storage */ }
      // A fragment with the pose (the address following the camera: a reload or a shared link) is taken as it is, as a stored pose is.
      const posed = !requested.preset && hasPose(supplied?.view) ? fromFragmentView(supplied.view, shape) : null;
      const restored = posed ? constrainView(posed, {...state.limits, clampPitch: false})
        : restorePose(stored, supplied?.view ?? null, {navigation: performance.getEntriesByType('navigation')[0]?.type, preset: Boolean(requested.preset), limits: state.limits});
      let view = requested.preset ? viewForPreset(requested.preset) : restored ?? (supplied ? fromFragmentView(supplied.view, shape) : state.fitted);
      if (supplied && !requested.preset && !restored) view.z = Math.max(view.z, 0);
      state.view = constrainView(view, {...state.limits, clampPitch: false});
      placed = requested.preset || restored ? null : state.view; // a recorded camera is taken as it is
      if (restored) liftRestored = true;
      poseKept = !requested.preset || Boolean(restored);
      applyView();
      report(); // the position readout and the 2D links are right from the first moment, not a frame later
      if (restored && !posed) followHash(); // a pose kept by the tab (a reload before the address caught up) is the camera's: the address follows it
    }
    progress.waiting('Loading 3D tiles…');
    await loadLooks(index);
    regionTopMap = regionTops(index.json);
    overlayRevision++;
    const next = await buildTileset(!firstIndex, index.text);
    const previous = current;
    current = next;
    building = null;
    if (previous) previous.dispose();
    stats.lastIndex = index.text;
    retries = 0;
    stats.revision++;
    if (!firstIndex) stats.reloads++;
    notice('');
    $('tileset-state').textContent = `Tileset revision ${stats.revision}, checked ${new Date().toLocaleTimeString()}`;
    publishStats();
    dirty = true;
    if (firstIndex) {
      firstIndex = false;
      document.body.dataset.ready = 'true';
      window.dispatchEvent(new CustomEvent('anax3d:ready', {detail: window.anax3d}));
    }
  } catch (error) {
    progress.stop();
    if (building) { building.dispose(); building = null; }
    // The tileset shown stays (or the page stays empty on a first load), `lastIndex` is not recorded, and the index is read again soon: after 2 s,
    // doubling to the reload interval.
    const delay = Math.min(intervalMs, RETRY_FIRST_MS * 2 ** retries);
    retries++;
    clearTimeout(retryTimer);
    retryTimer = setTimeout(refreshTileset, delay);
    notice(`The 3D tileset could not be loaded (${error.message}). It will be tried again in ${Math.round(delay / 1000)} s.`);
    $('tileset-state').textContent = current ? `Tileset revision ${stats.revision}; the new index did not load` : 'Tileset unavailable';
    console.warn('3D tileset load failed', error.message);
  } finally {
    reloading = false;
    if (restored) { restored = false; void restoreContext(); }
  }
}

// A lost WebGL context takes the programs and the pictures, and the page has let the decoded pictures go (ADR 0095): with the new context it makes its programs
// again and loads the tileset again. The passes' own textures still have their data. What belongs to the old context is let go while it is lost: the browser
// warns of every object of it that is deleted later.
let restored = false;
function loseContext() {
  lost = true;
  document.body.dataset.allTilesLoaded = 'false';
  if (!reloading) { current?.dispose(); current = null; }
  for (const passes of [mirrors, paneMirrors, refraction, fields]) passes.release();
  for (const texture of [...Object.values(haze.textures ?? {}), look.normalTexture, look.causticArray?.texture]) texture?.dispose();
  engine.resize();
  pictures.reset();
}
async function restoreContext() {
  if (reloading) { restored = true; return; } // after the reload under way, whose tiles are lost too
  lost = begun = false;
  firstTiles = null;
  programs.reset();
  gateJob = null;
  fieldJobs.clear();
  water.restart();
  screenJob = prepare(engine.programEntries(false));
  looksJob = prepareLooks();
  if (look.causticArray) {
    const {causticData: data} = look, size = look.normalTexture.image.width, build = causticBuild;
    showCaustics(plainCausticArray(THREE, look.normalPixels, size));
    if (data) {
      look.causticPending = true;
      const array = await pictures.steps(causticTextureSteps(THREE, renderer, size, data.bytes, data.patterns));
      if (build === causticBuild) { look.causticPending = false; if (array) showCaustics(array); } else array?.texture.dispose();
    }
  }
  current?.dispose();
  current = null;
  stats.lastIndex = null;
  dirty = true;
  await refreshTileset();
}
renderer.domElement.addEventListener('webglcontextlost', loseContext);
renderer.domElement.addEventListener('webglcontextrestored', () => { void restoreContext(); });

function resize() {
  engine.resize();
  dirty = true;
}
new ResizeObserver(resize).observe($('stage'));

// Frame cost for measurements: draws `count` frames and waits for each to finish (a pixel read does; `finish` does not on every driver).
function bench(count = 12) {
  const pixel = new Uint8Array(4), times = [];
  for (let i = 0; i < count + 2; i++) {
    const started = performance.now();
    drawFrame();
    engine.gl.readPixels(0, 0, 1, 1, engine.gl.RGBA, engine.gl.UNSIGNED_BYTE, pixel);
    if (i >= 2) times.push(performance.now() - started);
  }
  times.sort((a, b) => a - b);
  return {median: times[times.length >> 1], min: times[0], max: times[times.length - 1], n: times.length};
}

// Extension point (ADR 0059, ADR 0073). The limits-pushing page and the 3D live layer build on this and nothing else here: the engine, the
// grid-to-world mapping, the current view and an empty panel. Live objects attach to `scene` through `gridToWorld`; nothing here adds objects,
// sprites or avatars. `anax3d:ready` fires on window after the first tileset is shown.
window.anax3d = Object.freeze({
  THREE,
  renderer,
  scene,
  camera,
  panel: $('extension-panel'),
  gridToWorld: (x, y, z = 0) => engine.gridToWorld(x, y, z),
  getView: () => state.view && {...state.view},
  setView: next => { changeView({...state.view, ...next}); followHash(); },
  /** The grid height of the highest drawn surface at (x, y), or null while none is drawn there. */
  groundHeight: sampleGround,
  /** The vertical field of view in degrees (the viewer's default is 60); the presets set it. */
  setFov: degrees => { camera.fov = degrees; camera.updateProjectionMatrix(); engine.setView(state.view); dirty = true; },
  get fovy() { return THREE.MathUtils.degToRad(camera.fov); },
  requestRender,
  resize,
  /** The tiles' surface under a canvas pixel (CSS pixels from its top-left corner), in grid metres, or null. */
  pick: pickGround,
  bench,
  get tiles() { return current?.tiles ?? null; },
  // The page's counters and the tileset's (view3d-tiles.js `stats`): `refused` counts the tiles the view wants and the cache has no room for (none once the
  // view has settled), `detail` is 'reduced' while the budget holds the view below its usual detail, `tileBudgetSource` what set the budget ('url', 'touch',
  // 'memory' or 'desktop').
  get stats() { const {lastIndex, ...counters} = stats; return {...counters, tileBudget: tileBudget.bytes, tileBudgetSource: tileBudget.source, ...(current?.stats ?? {}),
    compiling: compiling(), programsMaking: programs.making, programsHeld: programs.held, programsMissed: programs.missed, picturesUploaded: pictures.uploaded, picturesPending: pictures.pending, picturesCompressed: pictures.compressed, pictureFormat: pictures.format,
    reversedDepth: engine.reversed, planes: [...engine.planes]}; },
  // ADR 0064: the look file shown and the haze and sky pass. `on` is true while the pass draws; `requested` is whether the page asked for it
  // (`?aerial=off`, `setAerial`); `mode` names a diagnostic ('sky' no haze, 'mask', 'haze') or is null.
  get aerial() { return {...haze.state(), on: haze.on, requested: haze.requested, mode: haze.mode}; },
  /** true or false, or a diagnostic: 'sky' (no haze: the drawn colour, or the sky where nothing was drawn), 'mask' (red 255 where something was drawn with log2 of its distance in green and blue, 128 for sky seen through a fog box, 0 for clear sky), 'haze' (the haze terms: T.r, and the in-scatter in green and blue). */
  setAerial: on => now3d(() => { haze.setMode(on); syncBackground(); }),
  // ADR 0076: the water pass. `on` is true while it draws (it needs `requested`, a schema 3 look file's water `values` and the `normalMap`);
  // `mode` is 'terms' for the diagnostic; `meshes` counts the region water surfaces and panes it holds, `materials` the shader materials it made that are alive.
  get water() { return {normalMap: look.normalName, on: water.active, requested: water.requested, mode: water.mode, values: Boolean(look.parsed?.water), meshes: water.count, materials: water.materials,
    glintVariance: water.glintVariance}; },
  /** true, false (the tiles' own baked water and opaque panes), 'terms' (red the path in the water / 64 m, 1 for none behind; green the property depth / 64 m; blue the lit share),
   * 'glint' (red the glitter's brightest channel in linear light, to 1; green the lit share; blue the lobe's widening, 1 - shipped alpha / widened alpha),
   * 'caustic' (with a caustic tier drawn: red k' / 4, the faded caustic gain; green the bed's sun share f; blue the fade; (0.25, 0, 0) where no bed is hit),
   * 'nosun' (the water as drawn without the sun's specular, the glitter and a pane's glint; a measurement switch for the seam check),
   * or 'hidden' (the regions' water surfaces and panes are not drawn at all, so what is under them shows as the tiles hold it; the ocean stays). */
  setWater: on => { flags.water = Boolean(on); now3d(() => water.setMode(on)); },
  // ADR 0087: the bed caustics. `on` is true while a tier is drawn (it needs the water pass and the patterns traced from the
  // normal map), `tier` the tier drawn ('layers', 'fine', 'procedural' or 'off'), `requested` the switch ('auto' follows the reflection ladder, or a
  // pinned tier, or 'off'), `ladder` the reflection tier it follows, `layer` whether the patterns are in place, `buildMs` their trace's time and `trace`
  // the look they were traced for ({sun, lean}: the look file's derived values, for checks); `water` and `bed` count the region
  // water pixels of the last frame and those with a bed hit, and `bedShare` is their ratio (read back from B's alpha marks: slow, for checks; 0 while off).
  // `structures` counts the structure materials with a sun page and the submerged plants' materials given the gain: {structures, plants, live}.
  get caustics() {
    const {tier, requested, ladder: following, layer} = water.caustics, on = water.active && tier !== 'off';
    const marks = on ? engine.readWaterMarks() : {water: 0, bed: 0};
    return {on, tier: on ? tier : 'off', requested, ladder: following, layer, buildMs: look.causticMs, worker: look.causticWorker, trace: look.causticTrace, water: marks.water, bed: marks.bed,
      bedShare: marks.water > 0 ? marks.bed / marks.water : 0, structures: structureCaustics.counts};
  },
  /** true, 'on' or 'auto' (follow the reflection ladder), false or 'off' (the water exactly as before the bed caustics), or a tier's name ('layers', 'fine',
   * 'procedural') to pin it; returns false for anything else. */
  setCaustics: value => now3d(() => water.setCaustics(value)),
  // ADR 0076: the page-drawn ocean. `on` is true while it draws; `drawn` is 'water' (over the scene, in the water pass), 'flat' (the deep colour in
  // the opaque pass, with the water pass off) or 'none'; `height` is the index's ocean height; `origin` is the first region of the occupancy square;
  // `skipped` counts the server's ocean nodes the tileset dropped; `mode` is 'coast' for the diagnostic.
  get ocean() { return {on: ocean.on, requested: ocean.requested, drawn: ocean.drawn, height: ocean.height, origin: ocean.origin, mode: ocean.mode, skipped: current?.oceanSkipped ?? 0}; },
  /** true, false, or 'coast' (red the ripple strength, green the distance to the nearest region / 256 m, blue 1 where a region is near). */
  setOcean: on => { ocean.setMode(on); dirty = true; },
  /** The refraction sources of the last frame: whether refraction is on, the planes in view [{key, height, distance}], how many were drawn and their shares. */
  // `fields` the structure fields drawn last frame [{height, levels: [{x0, y0, texel, n}] (near first), box}] (grid metres), `structures`
  // the structure meshes held, `solids` how many a texel of a field holds (1 while the camera moves in very slow frames).
  get refraction() { return {on: water.refraction, candidates: lastCandidates.map(c => ({...c})), drawn: refraction.count, shares: [...refraction.shares],
    fields: fields.fields, structures: fields.structures, solids}; },
  /** The structure field drawn last frame for the water plane at `height`, read back (slow; for checks), or null: view3d-field.js `read`. */
  readStructureField: height => fields.read(height),
  /** Bend the view ray at the water (the default), or not. */
  setRefraction: on => now3d(() => water.setRefraction(on)),
  // ADR 0076: reflections. `tier` is the quality in force ('best', 'full', 'reduced' or 'off'), `pinned` the tier pinned by `?reflections=` or
  // `setReflections` (null: the ladder chooses from the frame time), `planes` the planes ranked for a mirror last frame [{key, height, distance: rank}],
  // `drawn` the mirrors drawn, `shares` their eased shares, `scale` their size as a share of the drawing buffer, `frameMs` the smoothed frame time at
  // the tier and `costs` the last smoothed frame time seen at each tier.
  get reflections() {
    const {pinned, cost, costs} = ladder, tier = water.config.ladder;
    return {tier, preparing: ladder.tier === tier ? null : ladder.tier, pinned, planes: lastMirrors.map(p => ({...p})), drawn: mirrors.count, shares: [...mirrors.shares], scale: TIER_SETTINGS[tier].scale,
      frameMs: cost, costs: {...costs},
      // The pane planes mirrored this frame and how many were drawn.
      panes: lastPanes.map(p => ({...p})), panesDrawn: paneMirrors.count};
  },
  /** Pin a tier ('best', 'full', 'reduced', 'off'), or let the ladder choose ('auto' or null). */
  setReflections: tier => now3d(() => { ladder = pinLadder(ladder, tier); followLadder(); }),
  // ADR 0075: the skirts' procedural strata; the skirt's edge colour and depth gradient always draw.
  get strata() { return skirtUniforms.u_strata.value > 0.5; },
  setStrata: on => { skirtUniforms.u_strata.value = on ? 1 : 0; dirty = true; },
  setPlantLight: on => { plantLightUniforms.anaxPlantLightOn.value = on ? 1 : 0; dirty = true; },
  // The last frame's opaque coverage (target A's resolved alpha) over drawing-buffer pixels [x0, y0, x1, y1] (y up), read back for
  // checks: {pixels, empty, full, partial}.
  readCoverage: rect => engine.readCoverage(rect),
  /** The plants' baked light the current tileset read: {on, contents, meshes, grids, bytes}. */
  get plantLight() { return {on: plantLightUniforms.anaxPlantLightOn.value === 1, ...((current ?? building)?.plantLight ?? {contents: 0, meshes: 0, grids: 0, bytes: 0})}; },
  // ADR 0073 amended: the region bounds and labels. `on` is true while they draw (the shared layer switch, the URL's `?bounds=off` or `?labels=off` and
  // the API's `setBounds` / `setLabels` all have a say; `requested` is the combined answer to the first of those). `faces` lists the bounds' faces
  // [{edge, horizontal, x0, y0, x1, y1, bottom, top, selected}], `inspect()` counts the GPU triangles and those that are not vertical (none: no top). The labels'
  // `shown` lists [{key, left, top, opacity}] and `hidden` [{key, reason}] ('behind', 'far', 'off-screen', 'overlap' or 'limit') of the last frame.
  get bounds() { return {on: bounds.on, requested: bounds.requested, faces: bounds.faces.map(face => ({...face})), inspect: () => bounds.inspect()}; },
  setBounds: on => { layerFlags.bounds = Boolean(on); applyLayers(); },
  get labels() { return labels.state; },
  setLabels: on => { layerFlags.labels = Boolean(on); applyLayers(); },
  /** The directory: how many regions the catalog holds, and the destination the links carry (`{x, y, localX, localY, z}` or null). */
  get directory() { return {regions: directory.regions.length, target: target && {...target}}; },
  // ADR 0077: the skirt walls the page builds under every terrain tile's border. `bottom` is the height they hang to (the ocean's height less the
  // fade depth, or 0 with no water look or ocean), `built` the walls made, `triangles` their triangles and `dropped` the server's skirt primitives it left out; `sides` the tiles
  // with a side of the ocean over a pit (ADR 0101 amended).
  get skirts() { return (current ?? building)?.walls ?? {bottom: wallBottom(look.parsed), built: 0, dropped: 0, triangles: 0, sides: 0}; },
});

// A snapshot's index never changes, so it is read once (a failed read is still retried).
void siteReady.then(site => {
  if (site.static) {
    console.info('3D page reads the snapshot\'s tileset index once.');
    return;
  }
  setInterval(refreshTileset, intervalMs);
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && performance.now() - lastCheck >= intervalMs) refreshTileset();
  });
  console.info(`3D page reloads the tileset index every ${intervalMs / 1000} s (default ${RELOAD_SECONDS} s).`);
});
requestAnimationFrame(loop);
refreshTileset();
publishStats();
