// Leaflet CRS.Simple uses meters: north = +Y, east = +X; 256 m per region.
// Leaflet zoom 0 is Anax zoom 1; increasing Anax zoom covers more regions.
export function anaxTile({x, y, z}) {
  const span = 2 ** -z;
  return {z: 1 - z, x: x * span, y: (-y - 1) * span};
}

export function gridPosition({lat, lng}) {
  const x = Math.floor(lng / 256), y = Math.floor(lat / 256);
  return {x, y, localX: Math.floor(lng - x * 256), localY: Math.floor(lat - y * 256)};
}

export function tileKey({z, x, y}) { return `${z}/${x}/${y}`; }

// Sub-region requests (request.z < 1, magnified views) crop the containing base tile.
// Fill a missing pyramid level from a containing ancestor, or available children.
// Each result gives the destination rectangle in the requested tile (north up).
export function tilePlan(request, tiles, index) {
  const span = 2 ** (request.z - 1);
  const exact = index.get(tileKey(request));
  if (exact) return [{tile: exact, x: 0, y: 0, size: 256}];
  for (let z = Math.max(1, request.z + 1); z <= 8; z++) {
    const parentSpan = 2 ** (z - 1);
    const parent = index.get(tileKey({z, x: Math.floor(request.x / parentSpan) * parentSpan,
      y: Math.floor(request.y / parentSpan) * parentSpan}));
    if (parent) return [{tile: parent, x: (parent.x - request.x) * 256 / span,
      y: (request.y + span - parent.y - parentSpan) * 256 / span, size: parentSpan * 256 / span}];
  }
  const selected = [];
  for (const tile of tiles.filter(t => t.z < request.z && t.x >= request.x && t.x < request.x + span &&
      t.y >= request.y && t.y < request.y + span).sort((a, b) => b.z - a.z)) {
    if (selected.some(p => tile.x >= p.tile.x && tile.x < p.tile.x + 2 ** (p.tile.z - 1) &&
        tile.y >= p.tile.y && tile.y < p.tile.y + 2 ** (p.tile.z - 1))) continue;
    const childSpan = 2 ** (tile.z - 1);
    selected.push({tile, x: (tile.x - request.x) * 256 / span,
      y: (request.y + span - tile.y - childSpan) * 256 / span, size: childSpan * 256 / span});
  }
  return selected;
}

// Ocean imagery repeats once per region (256 m). Destination squares, in the same
// 0..256 tile units as tilePlan, for the ocean cells a request covers; empty when
// the cells are too small to be worth drawing (the caller then paints the mean colour).
export function oceanCells(request, maxSpan = 4) {
  const span = 2 ** (request.z - 1);
  if (span > maxSpan) return [];
  const cells = [];
  for (let i = Math.floor(request.x); i < request.x + span; i++) {
    for (let j = Math.floor(request.y); j < request.y + span; j++) {
      cells.push({x: (i - request.x) * 256 / span, y: (request.y + span - j - 1) * 256 / span, size: 256 / span});
    }
  }
  return cells;
}

// Native zoom of the finest rendered level for square tiles of `pixels` per region.
// 256 px is Leaflet zoom 0, 512 px zoom 1, 1024 px zoom 2; capped to keep canvases small.
export function nativeMaxZoom(pixels) {
  return pixels >= 256 ? Math.min(3, Math.floor(Math.log2(pixels / 256))) : 0;
}

// Wheel sensitivity, in zoom levels per pixel of scroll. A mouse notch is about
// 100 px (Chrome) and changes the zoom by 0.4 of a level; a trackpad scrolls the
// same way in proportion to its pixels, so it is smooth. Pinch on a trackpad arrives
// as ctrl+wheel with much smaller deltas, hence its own, larger factor.
export const WHEEL_ZOOM_PER_PIXEL = 0.004;
export const PINCH_ZOOM_PER_PIXEL = 0.01;
export const WHEEL_LINE_PIXELS = 100 / 3; // Firefox-style line deltas: 3 lines per notch
export const WHEEL_MAX_STEP = 1;          // never more than one level for a single event

// Zoom change (positive zooms in) for a wheel event. deltaMode: 0 pixels, 1 lines, 2 pages.
export function wheelZoomDelta({deltaY, deltaMode = 0, ctrlKey = false}, pageHeight = 800) {
  if (!Number.isFinite(deltaY)) return 0;
  const pixels = deltaMode === 1 ? deltaY * WHEEL_LINE_PIXELS : deltaMode === 2 ? deltaY * pageHeight : deltaY;
  const change = 0 - pixels * (ctrlKey ? PINCH_ZOOM_PER_PIXEL : WHEEL_ZOOM_PER_PIXEL);
  return Math.max(-WHEEL_MAX_STEP, Math.min(WHEEL_MAX_STEP, change)) + 0; // + 0: never -0
}
