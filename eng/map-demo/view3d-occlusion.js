// Terrain line of sight for the region name tags (ADR 0073 amended). A tag is DOM over the canvas, so
// the depth buffer cannot hide it; instead the page asks whether terrain stands between the eye and the tag's anchor. Only terrain counts: structures
// and water are not occluders (the owner asked for terrain).
//
// How. Each terrain mesh the tileset draws is rasterised once into a coarse height grid (`buildHeightGrid`, the highest surface in each cell, in grid
// metres). A sight line is marched across the grids that its footprint touches and the lowest clearance of the line above the terrain is the answer
// (`terrainClearance`): negative where the ground stands above the line. That is a few hundred table lookups per tag, against tens of thousands of
// triangle tests for a ray cast through the meshes themselves (a terrain tile holds up to 60,000 triangles). Pure arithmetic, so Node tests it.
//
// When. `createOcclusion` caches each tag's verdict and re-asks only when the view or the tiles changed (the caller's `stamp`), at most every
// `interval` ms, so a camera in motion costs one pass of at most 64 sight lines about ten times a second and a still one costs nothing. A verdict has a
// dead band (HYSTERESIS metres of clearance) so a tag at a ridge's edge does not flicker between hidden and shown.

export const HYSTERESIS = 3;       // metres of clearance a hidden tag needs to show again, and of blockage a shown tag needs to hide
export const SKIP = 12;            // metres from the eye that are not tested: the camera is kept above the ground, and its own foot is not a hill
export const MIN_INTERVAL = 100;   // ms between re-tests while the view changes
export const MIN_STEP = 2;         // the sight line is sampled every distance / 300 metres, within these limits
export const MAX_STEP = 6;
export const GRID_CELL = 4;        // metres per cell of a terrain tile's height grid (coarser, up to MAX_CELLS a side, for a larger tile)
export const MAX_CELLS = 128;

/**
 * The height grid of a terrain mesh. `positions` is a flat [x, y, z, ...] array of its vertices in grid metres (the caller applies the mesh's transform) and
 * `indices` its triangles. Each cell holds the highest terrain over its centre or vertices; a cell the mesh does not cover holds -Infinity. Returns
 * `{x0, y0, cx, cy, nx, ny, heights}` (cell size `cx` by `cy`), or null for a mesh with no extent.
 */
export function buildHeightGrid({positions, indices, cell = GRID_CELL, maxCells = MAX_CELLS}) {
  const count = positions.length / 3;
  if (count < 3 || !indices || indices.length < 3) return null;
  let minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
  for (let i = 0; i < count; i++) {
    const x = positions[i * 3], y = positions[i * 3 + 1];
    if (x < minX) minX = x; if (x > maxX) maxX = x; if (y < minY) minY = y; if (y > maxY) maxY = y;
  }
  if (!(maxX > minX) || !(maxY > minY)) return null;
  const nx = Math.min(maxCells, Math.max(1, Math.ceil((maxX - minX) / cell))), ny = Math.min(maxCells, Math.max(1, Math.ceil((maxY - minY) / cell)));
  const cx = (maxX - minX) / nx, cy = (maxY - minY) / ny;
  const heights = new Float32Array(nx * ny).fill(-Infinity);
  const cellX = x => Math.min(nx - 1, Math.max(0, Math.floor((x - minX) / cx))), cellY = y => Math.min(ny - 1, Math.max(0, Math.floor((y - minY) / cy)));
  const raise = (i, j, z) => { const at = j * nx + i; if (z > heights[at]) heights[at] = z; };
  for (let t = 0; t + 2 < indices.length; t += 3) {
    const a = indices[t] * 3, b = indices[t + 1] * 3, c = indices[t + 2] * 3;
    const ax = positions[a], ay = positions[a + 1], az = positions[a + 2], bx = positions[b], by = positions[b + 1], bz = positions[b + 2];
    const px = positions[c], py = positions[c + 1], pz = positions[c + 2];
    // The vertices' own cells take their heights, so a ridge line of vertices is never lowered by a centre sample.
    raise(cellX(ax), cellY(ay), az); raise(cellX(bx), cellY(by), bz); raise(cellX(px), cellY(py), pz);
    const i0 = cellX(Math.min(ax, bx, px)), i1 = cellX(Math.max(ax, bx, px)), j0 = cellY(Math.min(ay, by, py)), j1 = cellY(Math.max(ay, by, py));
    if (i0 === i1 && j0 === j1) continue;
    const det = (by - py) * (ax - px) + (px - bx) * (ay - py);
    if (Math.abs(det) < 1e-9) continue; // a vertical or degenerate triangle covers no ground
    for (let j = j0; j <= j1; j++) {
      const y = minY + (j + 0.5) * cy;
      for (let i = i0; i <= i1; i++) {
        const x = minX + (i + 0.5) * cx;
        const u = ((by - py) * (x - px) + (px - bx) * (y - py)) / det, v = ((py - ay) * (x - px) + (ax - px) * (y - py)) / det, w = 1 - u - v;
        if (u < -1e-6 || v < -1e-6 || w < -1e-6) continue;
        raise(i, j, u * az + v * bz + w * pz);
      }
    }
  }
  return {x0: minX, y0: minY, cx, cy, nx, ny, x1: maxX, y1: maxY, heights};
}

/** The grid's terrain height at (x, y), or -Infinity where the grid has none (outside it). */
export function gridHeight(grid, x, y) {
  if (x < grid.x0 || x > grid.x1 || y < grid.y0 || y > grid.y1) return -Infinity;
  return grid.heights[Math.min(grid.ny - 1, Math.floor((y - grid.y0) / grid.cy)) * grid.nx + Math.min(grid.nx - 1, Math.floor((x - grid.x0) / grid.cx))];
}

/**
 * How far the sight line from `eye` to `target` ([x, y, z] in grid metres) clears the terrain of `grids`: the lowest height of the line above the ground along
 * it, past the first SKIP metres from the eye. Negative when terrain stands above the line (the target is hidden), positive when it is clear, Infinity when
 * the line is shorter than SKIP, and null when no grid lies under the line at all (nothing is known, so nothing hides).
 */
export function terrainClearance(grids, eye, target, {skip = SKIP} = {}) {
  const dx = target[0] - eye[0], dy = target[1] - eye[1], dz = target[2] - eye[2], distance = Math.hypot(dx, dy, dz);
  if (!(distance > skip)) return Infinity;
  const lowX = Math.min(eye[0], target[0]), highX = Math.max(eye[0], target[0]), lowY = Math.min(eye[1], target[1]), highY = Math.max(eye[1], target[1]);
  const near = grids.filter(grid => grid.x0 <= highX && grid.x1 >= lowX && grid.y0 <= highY && grid.y1 >= lowY);
  if (!near.length) return null;
  const step = Math.min(MAX_STEP, Math.max(MIN_STEP, distance / 300)), steps = Math.ceil((distance - skip) / step);
  let clearance = Infinity, covered = false;
  for (let s = 0; s <= steps; s++) {
    const t = (skip + (distance - skip) * (s / steps)) / distance;
    const x = eye[0] + dx * t, y = eye[1] + dy * t, z = eye[2] + dz * t;
    let ground = -Infinity;
    for (const grid of near) {
      const h = gridHeight(grid, x, y);
      if (h > ground) ground = h;
    }
    if (ground === -Infinity) continue;
    covered = true;
    if (z - ground < clearance) clearance = z - ground;
  }
  return covered ? clearance : null;
}

/**
 * A tag's verdict from its clearance, with a dead band. With no earlier verdict (`was` undefined) the tag is hidden when terrain stands above its sight
 * line. A hidden tag shows again only once the line clears the ground by `margin`; a shown tag hides only once the ground stands above the line by `margin`.
 * An unknown clearance (null) hides nothing.
 */
export function occludedAfter(was, clearance, margin = HYSTERESIS) {
  if (clearance === null || clearance === undefined) return false;
  if (was === undefined) return clearance < 0;
  return was ? clearance <= margin : clearance < -margin;
}

/**
 * The cache of verdicts. `update(wanted, {stamp, sight})`: `wanted` is [{key, anchor}], the tags that need a verdict now; `stamp` names the state of the
 * view and the tiles (any value compared with ===); `sight(anchor)` gives a clearance as `terrainClearance` does. A tag with no verdict is tested at once;
 * the others are re-tested when the stamp changed and at least `interval` ms have passed since the last such pass, else they keep their verdict and
 * `pending` is true (the caller should draw again later). Returns `{occluded: Set of keys, pending}`. Tags no longer wanted are forgotten.
 */
export function createOcclusion({interval = MIN_INTERVAL, now = () => performance.now()} = {}) {
  const verdicts = new Map(); // key -> {occluded, clearance, stamp}
  let passAt = -Infinity;
  return {
    update(wanted, {stamp, sight}) {
      const time = now();
      const refresh = time - passAt >= interval;
      let pending = false, ran = false;
      const keep = new Set();
      const occluded = new Set();
      for (const {key, anchor} of wanted) {
        keep.add(key);
        const known = verdicts.get(key);
        if (known && known.stamp === stamp) { if (known.occluded) occluded.add(key); continue; }
        if (known && !refresh) { pending = true; if (known.occluded) occluded.add(key); continue; }
        const clearance = sight(anchor);
        const verdict = {occluded: occludedAfter(known?.occluded, clearance), clearance, stamp};
        verdicts.set(key, verdict);
        if (known) ran = true;
        if (verdict.occluded) occluded.add(key);
      }
      if (ran) passAt = time;
      for (const key of [...verdicts.keys()]) if (!keep.has(key)) verdicts.delete(key);
      return {occluded, pending};
    },
    /** The clearance each tag had when last tested: {key: metres or null}. */
    get clearances() { return Object.fromEntries([...verdicts].map(([key, verdict]) => [key, verdict.clearance])); },
    clear() { verdicts.clear(); passAt = -Infinity; },
  };
}
