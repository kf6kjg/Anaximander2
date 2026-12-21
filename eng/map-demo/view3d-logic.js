// Pure camera and fragment arithmetic for the 3D page (ADR 0059). No engine and no DOM, so Node can test it.
// The orbit state is a pivot in grid metres, a heading (clockwise from north), a pitch (negative looks down) and the
// distance from the pivot. Zoom is the 2D viewers' Leaflet zoom: 2^zoom CSS pixels per metre at the pivot.

export const ZOOM_MIN = -10;
export const ZOOM_MAX = 5;
export const PITCH_MIN = -Math.PI / 2 + 0.01;
export const PITCH_MAX = -0.07;
export const RANGE_MIN = 8;
export const RANGE_MAX = 2e6;
export const NOMINAL_PIVOT_HEIGHT = 25; // a 2D position has no height: the viewers meet at a nominal ground level
export const DEFAULT_PITCH = -Math.PI / 4;  // the tilt the tilt button goes to
export const STRAIGHT_DOWN = -Math.PI / 2;  // the first view and every view arriving from a 2D viewer look straight down, north up
export const RELOAD_SECONDS = 60;
export const RELOAD_MIN_SECONDS = 1;
export const RELOAD_MAX_SECONDS = 600; // well under the smallest [Tiles3D] RetainHours of 1 hour

const clamp = (value, low, high) => Math.min(high, Math.max(low, value));

export function metersPerPixel(range, {heightPx, fovy}) { return 2 * range * Math.tan(fovy / 2) / heightPx; }

export function rangeForZoom(zoom, camera) { return clamp(2 ** -zoom / metersPerPixel(1, camera), RANGE_MIN, RANGE_MAX); }

export function zoomForRange(range, camera) {
  return clamp(-Math.log2(metersPerPixel(range, camera)), ZOOM_MIN, ZOOM_MAX);
}

// A drag of (dx, dy) CSS pixels turns and tilts the view: right raises the heading (the camera swings right, as in Google Maps; reversed
// 2026-12-15 after the owner found it backwards), down lowers the pitch.
export function orbit({heading, pitch}, dx, dy, radiansPerPixel = 0.005) {
  const turn = 2 * Math.PI;
  return {heading: (((heading + dx * radiansPerPixel) % turn) + turn) % turn,
    pitch: clamp(pitch - dy * radiansPerPixel, PITCH_MIN, PITCH_MAX)};
}

// A pan drag moves the pivot so the ground follows the cursor. Vertical drags are stretched by the ground's foreshortening.
export function pan(view, dx, dy, camera) {
  const step = metersPerPixel(view.range, camera);
  const forward = Math.sin(-view.pitch) > 0.05 ? 1 / Math.sin(-view.pitch) : 1 / 0.05;
  const right = [Math.cos(view.heading), -Math.sin(view.heading)];
  const ahead = [Math.sin(view.heading), Math.cos(view.heading)];
  return {...view,
    x: view.x - right[0] * dx * step + ahead[0] * dy * step * forward,
    y: view.y - right[1] * dx * step + ahead[1] * dy * step * forward};
}

export function zoomRange(range, wheelDelta, perPixel = 0.0015) {
  return clamp(range * Math.exp(wheelDelta * perPixel), RANGE_MIN, RANGE_MAX);
}

// The 2D viewers' location fragment (x, y, zoom, destination) from a 3D view and back.
export function toFragmentView(view, camera) { return {x: view.x, y: view.y, zoom: zoomForRange(view.range, camera)}; }

// A 2D location as a 3D view: straight down, north up, at the height where the ground under the pivot is `zoom` scale (the same
// metres per screen pixel as the 2D viewer). The ground height of a 2D position is unknown, so the pivot starts at the nominal one.
// A fragment with the 3D page's pose (z, heading and pitch: toHashView) gives that pose instead, the pitch kept within its limits.
export function fromFragmentView(supplied, camera, heading = 0, pitch = STRAIGHT_DOWN) {
  if (hasPose(supplied)) {
    return {x: supplied.x, y: supplied.y, z: supplied.z, heading: supplied.heading, pitch: clamp(supplied.pitch, STRAIGHT_DOWN, PITCH_MAX),
      range: rangeForZoom(supplied.zoom, camera)};
  }
  return {x: supplied.x, y: supplied.y, z: NOMINAL_PIVOT_HEIGHT, heading, pitch,
    range: rangeForZoom(supplied.zoom, camera)};
}

/** Whether a fragment's view carries the 3D page's pose (readViewFragment of destination.js gives z, heading and pitch only together). */
export const hasPose = supplied => Boolean(supplied) && [supplied.z, supplied.heading, supplied.pitch].every(Number.isFinite);

/**
 * The 3D page's own URL fragment view (ADR 0076 amended): the 2D viewers' {x, y, zoom} and the camera's pose (the pivot's height, the
 * heading and the pitch), which the page writes into its address as the camera moves, so a reload or a shared link comes back to the view.
 */
export function toHashView(view, camera) { return {...toFragmentView(view, camera), z: view.z, heading: view.heading, pitch: view.pitch}; }

// The tab's camera pose (owner, 2026-12-16, ADR 0073's amendment): a reload of /3d, or coming back to it by back and forward, restores the full pose,
// where a fresh visit (a new tab, a pasted or shared link, a 2D viewer's link after the view moved there) still starts straight down (ADR 0059).
// The page keeps the pose in `sessionStorage` (per tab, never shared). It is restored only (a) on a reload or a history step (the navigation type), when
// the fragment the page was entered with is the fragment it was saved under, or (b) when the fragment is the one this pose's own links carry, which is
// a round trip through a 2D viewer that did not move; nothing stored is trusted. A pasted link is a plain navigation, so it starts fresh, unless it
// carries the 3D page's pose (the page's address follows its camera, toHashView), which the page takes as it is.
export const POSE_SCHEMA = 1;
export const POSE_KEY = 'anaximander.demo.3d.pose';
const GRID_LIMIT = 16777216 * 256; // the unsigned grid's edge in metres; a view may sit over the ocean up to one grid width outside it

/** A fragment's view ({x, y, zoom}, or null for no fragment) as the page writes it into its links (viewFragment's precision), for comparing. */
export const fragmentKey = view => view ? `${view.x.toFixed(4)},${view.y.toFixed(4)},${view.zoom.toFixed(6)}` : '';

/** The record to store: the fragment the page was entered with (`arrival`, a `fragmentKey`), what its links carry for this pose, and the pose. */
export function poseRecord(arrival, view, camera) {
  const {x, y, z, heading, pitch, range} = view;
  return {schema: POSE_SCHEMA, arrival, link: fragmentKey(toFragmentView(view, camera)), pose: {x, y, z, heading, pitch, range}};
}

/**
 * The view to start from, or null for the page's usual first view: `stored` is the stored text or object, `supplied` the fragment's `{x, y, zoom}`
 * (null without one), `navigation` the page's navigation type (`performance.getEntriesByType('navigation')[0].type`), `preset` whether a preset or
 * `?camera=` was asked for (it wins). Anything malformed, of another schema or out of range is
 * ignored. The pitch is kept within straight down and the tilt limit and the range within `limits`; the ground clearance is the caller's.
 */
export function restorePose(stored, supplied, {navigation = 'navigate', preset = false, limits = {}} = {}) {
  if (preset) return null;
  let record = stored;
  if (typeof stored === 'string') { try { record = JSON.parse(stored); } catch { return null; } }
  if (!record || typeof record !== 'object' || record.schema !== POSE_SCHEMA || typeof record.arrival !== 'string' || typeof record.link !== 'string') return null;
  const key = fragmentKey(supplied);
  const again = navigation === 'reload' || navigation === 'back_forward';
  if (!(again && key === record.arrival) && !(key !== '' && key === record.link)) return null;
  const p = record.pose;
  if (!p || typeof p !== 'object') return null;
  if (!['x', 'y', 'z', 'heading', 'pitch', 'range'].every(name => typeof p[name] === 'number' && Number.isFinite(p[name]))) return null;
  if (Math.abs(p.x) > 2 * GRID_LIMIT || Math.abs(p.y) > 2 * GRID_LIMIT || Math.abs(p.z) > 1e6 || p.range <= 0) return null;
  const turn = 2 * Math.PI;
  return {x: p.x, y: p.y, z: p.z, heading: p.heading >= 0 && p.heading < turn ? p.heading : ((p.heading % turn) + turn) % turn, pitch: clamp(p.pitch, STRAIGHT_DOWN, PITCH_MAX),
    range: clamp(p.range, limits.rangeMin ?? RANGE_MIN, limits.rangeMax ?? RANGE_MAX)};
}

// The area the 2D viewers show first: the bounding box of the grid's regions, fitted into the map with the padding the viewers use
// (Leaflet's `fitBounds` and the Classic viewer's `fittedView`, both at most zoom 0), and the 2D zoom that gives.
export function defaultFit(extent, {width, height}, maxZoom = 0) {
  const available = (size, pad) => Math.max(size / 2, size - pad * 2, 1);
  const zoom = Math.log2(Math.min(available(width, Math.min(70, width / 4)) / (extent.east - extent.west),
    available(height, Math.min(85, height / 4)) / (extent.north - extent.south)));
  return {x: (extent.west + extent.east) / 2, y: (extent.south + extent.north) / 2, zoom: clamp(Math.min(maxZoom, zoom), ZOOM_MIN, ZOOM_MAX)};
}

/**
 * The view that shows one region as Leaflet's `fit(regionBounds, {maxZoom: 1})` does: the region's 256 m square centred, at the 2D zoom that
 * fits it with the viewers' padding (at most zoom 1, two pixels a metre), keeping the current view's heading and pitch. `z` is the pivot's height, which
 * the caller knows better than a 2D position does (the ground under the region's centre).
 */
export function regionFlight(view, {x, y}, camera, z = view.z) {
  const fit = defaultFit({west: x * 256, south: y * 256, east: (x + 1) * 256, north: (y + 1) * 256}, camera, 1);
  return {...fromFragmentView(fit, camera, view.heading, view.pitch), z};
}

/** The regions of `regions` ({x, y} region numbers) nearest to the grid point `at`, at most `count`, nearest first (ties by x, then y). */
export function nearestRegions(regions, at, count) {
  const cx = at[0] / 256 - 0.5, cy = at[1] / 256 - 0.5;
  return regions.map(region => ({region, d: Math.hypot(region.x - cx, region.y - cy)}))
    .sort((a, b) => a.d - b.d || a.region.x - b.region.x || a.region.y - b.region.y).slice(0, count).map(entry => entry.region);
}

export const defaultView = (extent, camera) => fromFragmentView(defaultFit(extent, camera), camera);

// The extent of a list of regions ({x, y} region numbers), or of a tileset root's bounding `box` (centre and three half axes, axis aligned)
// when there are none; the 2D viewers' extent is the bounding box of the grid's regions.
export function regionExtent(regions) {
  const xs = regions.map(r => r.x), ys = regions.map(r => r.y);
  return {west: Math.min(...xs) * 256, east: (Math.max(...xs) + 1) * 256, south: Math.min(...ys) * 256, north: (Math.max(...ys) + 1) * 256};
}

export function boxExtent(box) {
  const halfX = Math.max(Math.abs(box[3]) + Math.abs(box[6]) + Math.abs(box[9]), 128);
  const halfY = Math.max(Math.abs(box[4]) + Math.abs(box[7]) + Math.abs(box[10]), 128);
  return {west: box[0] - halfX, east: box[0] + halfX, south: box[1] - halfY, north: box[1] + halfY};
}

// The region tiles (zoom 1, terrain named 1-x-y-hash.glb) of a tileset index. A node with structures has `contents`, terrain first
// (ADR 0060). Ancestors cover whole aligned quadtree squares, mostly ocean, so the first view frames these rather than the root's box.
export function occupiedRegions(index) {
  const found = [];
  const walk = node => {
    const match = /^1-([0-9]+)-([0-9]+)-[0-9a-f]{16}\.glb$/.exec(String(node?.content?.uri ?? node?.contents?.[0]?.uri ?? ''));
    if (match) found.push({x: Number(match[1]), y: Number(match[2])});
    for (const child of node?.children ?? []) walk(child);
  };
  walk(index?.root);
  return found;
}

/**
 * The height of the top of each region leaf's bounding box in a tileset index, by "x,y" (grid metres): the highest thing the tile holds, structures
 * included. The bounds and the labels stand on it. Regions with no leaf in the index have none.
 */
export function regionTops(index) {
  const tops = new Map();
  const walk = node => {
    const match = /^1-([0-9]+)-([0-9]+)-[0-9a-f]{16}\.glb$/.exec(String(node?.content?.uri ?? node?.contents?.[0]?.uri ?? ''));
    const box = node?.boundingVolume?.box;
    if (match && Array.isArray(box) && box.length === 12 && box.every(Number.isFinite)) {
      const lift = Array.isArray(node.transform) && node.transform.length === 16 && Number.isFinite(node.transform[14]) ? node.transform[14] : 0;
      tops.set(`${Number(match[1])},${Number(match[2])}`, lift + box[2] + Math.abs(box[9]) + Math.abs(box[10]) + Math.abs(box[11]));
    }
    for (const child of node?.children ?? []) walk(child);
  };
  walk(index?.root);
  return tops;
}

export function region({x, y}) {
  const rx = Math.floor(x / 256), ry = Math.floor(y / 256);
  return {x: rx, y: ry, localX: x - rx * 256, localY: y - ry * 256};
}

// `?reload=SECONDS` for tests and unusual hosts; clamped so a long-lived page always revalidates well inside retention.
export function reloadSeconds(search) {
  const value = Number(new URLSearchParams(search).get('reload'));
  return Number.isFinite(value) && value > 0 ? clamp(value, RELOAD_MIN_SECONDS, RELOAD_MAX_SECONDS) : RELOAD_SECONDS;
}

// `?regions=SECONDS`: how often the page asks `/api/regions` for names, users, ratings and online state; default 15 s, as Leaflet's.
export const REGIONS_POLL_SECONDS = 15;
export function regionsPollSeconds(search) {
  const value = Number(new URLSearchParams(search).get('regions'));
  return Number.isFinite(value) && value > 0 ? clamp(value, 1, 600) : REGIONS_POLL_SECONDS;
}

// How long the load indicator stays after the last tile arrived: a view change often asks for more tiles a moment later.
export const IDLE_HIDE_MS = 400;

// The load indicator's text and fill from a tileset's counts: tiles being requested, tiles being decoded, and tiles finished since the
// indicator last showed. The total is what has been asked for so far, so a closer view that needs finer tiles lowers the fill again.
export function loadSummary({pending, processing, done}) {
  const open = Math.max(0, pending) + Math.max(0, processing);
  if (open === 0) return {busy: false, percent: 100, text: 'All tiles loaded'};
  const percent = Math.min(99, Math.floor(100 * done / (done + open)));
  const part = (count, word) => count > 0 ? `${count.toLocaleString('en-US')} ${word}` : '';
  const detail = [part(pending, 'requested'), part(processing, 'decoding')].filter(Boolean).join(', ');
  return {busy: true, percent, text: `Loading 3D tiles: ${done.toLocaleString('en-US')} done, ${detail}`};
}

// The tileset's names change whenever its content does, so identical text means nothing to rebuild.
export function indexChanged(previousText, nextText) { return previousText !== nextText; }

// The clip planes of a view (ADR 0073, depth strategy): near and far follow the distance to the pivot every frame, so the 24-bit depth buffer of
// a browser without EXT_clip_control keeps its precision close up (near 0.3 m to 100 m, 0.2 % of the distance) and still reaches the horizon
// (far at least 150 km, 40 times the distance). The same numbers serve reversed floating-point depth, where they matter much less.
export const NEAR_MIN = 0.3, NEAR_MAX = 100, NEAR_PER_RANGE = 0.002, FAR_MIN = 150000, FAR_PER_RANGE = 40;
export const nearFar = range => [clamp(range * NEAR_PER_RANGE, NEAR_MIN, NEAR_MAX), Math.max(FAR_MIN, range * FAR_PER_RANGE)];

/** The distance along the view axis that a depth-buffer value (0 near plane to 1 far plane, or the reverse when `reversed`) stands for. */
export function viewDepth(depth, near, far, reversed = false) {
  if (reversed) return near * far / (depth * (far - near) + near);
  const ndc = 2 * depth - 1;
  return 2 * near * far / (far + near - ndc * (far - near));
}

/**
 * How far behind the opaque depth a water fragment may lie and still be drawn (ADR 0076): max(2 cm, 2e-4 of the distance), and with
 * the 24-bit standard buffer at least two of its depth steps at that distance (one step is about z² (f - n) / (f n 2^24)), so the engine's
 * pushed-back depth survives re-quantisation. The engine's depth prime and the water shader use the same rule (DEPTH_TOLERANCE_GLSL).
 */
export function depthTolerance(z, near, far, reversed = false) {
  const base = Math.max(0.02, 2e-4 * z);
  return reversed ? base : Math.max(base, 2 * z * z * (far - near) / (far * near * 16777216));
}
/** depthTolerance in GLSL: `float depthTolerance(float z, vec2 nearFar, float reversed)`. */
export const DEPTH_TOLERANCE_GLSL = `float depthTolerance(float z, vec2 nearFar, float reversed) {
  float base = max(0.02, 2.0e-4 * z);
  return reversed > 0.5 ? base : max(base, 2.0 * z * z * (nearFar.y - nearFar.x) / (nearFar.y * nearFar.x * 16777216.0));
}`;
