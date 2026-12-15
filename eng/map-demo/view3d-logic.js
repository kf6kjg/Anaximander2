// Pure camera and fragment arithmetic for the 3D page (ADR 0059). No Cesium and no DOM, so Node can test it.
// The orbit state is a pivot in grid metres, a heading (clockwise from north), a pitch (negative looks down) and the
// distance from the pivot. Zoom is the 2D viewers' Leaflet zoom: 2^zoom CSS pixels per metre at the pivot.

export const ZOOM_MIN = -10;
export const ZOOM_MAX = 5;
export const PITCH_MIN = -Math.PI / 2 + 0.01;
export const PITCH_MAX = -0.07;
export const RANGE_MIN = 8;
export const RANGE_MAX = 2e6;
export const NOMINAL_PIVOT_HEIGHT = 25; // a 2D position has no height: the viewers meet at a nominal ground level
export const DEFAULT_PITCH = -Math.PI / 4;
export const RELOAD_SECONDS = 60;
export const RELOAD_MIN_SECONDS = 1;
export const RELOAD_MAX_SECONDS = 600; // well under the smallest [Tiles3D] RetainHours of 1 hour

const clamp = (value, low, high) => Math.min(high, Math.max(low, value));

export function metersPerPixel(range, {heightPx, fovy}) { return 2 * range * Math.tan(fovy / 2) / heightPx; }

export function rangeForZoom(zoom, camera) { return clamp(2 ** -zoom / metersPerPixel(1, camera), RANGE_MIN, RANGE_MAX); }

export function zoomForRange(range, camera) {
  return clamp(-Math.log2(metersPerPixel(range, camera)), ZOOM_MIN, ZOOM_MAX);
}

// A drag of (dx, dy) CSS pixels turns the scene with the cursor: right lowers the heading, down lowers the pitch.
export function orbit({heading, pitch}, dx, dy, radiansPerPixel = 0.005) {
  const turn = 2 * Math.PI;
  return {heading: (((heading - dx * radiansPerPixel) % turn) + turn) % turn,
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

export function fromFragmentView(supplied, camera, heading = 0, pitch = DEFAULT_PITCH) {
  return {x: supplied.x, y: supplied.y, z: NOMINAL_PIVOT_HEIGHT, heading, pitch,
    range: rangeForZoom(supplied.zoom, camera)};
}

// A view that frames a tileset's root bounding box (its tileset.json `box`, centre and three half-axes).
export function framing(box, camera) {
  const [cx, cy, cz] = box;
  const extent = 2 * Math.max(Math.hypot(box[3], box[4], box[5]), Math.hypot(box[6], box[7], box[8]));
  const span = Math.max(extent, 256);
  return {x: cx, y: cy, z: Math.max(cz, NOMINAL_PIVOT_HEIGHT), heading: 0, pitch: DEFAULT_PITCH,
    range: clamp(span * 1.1 / (2 * Math.tan(camera.fovy / 2)), RANGE_MIN, RANGE_MAX)};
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

export function framingRegions(regions, camera) {
  const xs = regions.map(r => r.x), ys = regions.map(r => r.y);
  const west = Math.min(...xs) * 256, east = (Math.max(...xs) + 1) * 256;
  const south = Math.min(...ys) * 256, north = (Math.max(...ys) + 1) * 256;
  return framing([(west + east) / 2, (south + north) / 2, NOMINAL_PIVOT_HEIGHT, (east - west) / 2, 0, 0, 0, (north - south) / 2, 0, 0, 0, NOMINAL_PIVOT_HEIGHT], camera);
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
