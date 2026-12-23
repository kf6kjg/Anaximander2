// The shelf (ADR 0098): the sea floor the page draws outside a region whose water stands at the ocean's height, so that region water and ocean are one sea.
// From the region's edge the floor goes on at the edge's own height and falls away, easing into a slope of SHELF_SLOPE, while its colour, the region's
// ground mirrored at the edge, fades to black over SHELF_METRES: by then what the water shows of it is the bottomless colour. It is geometry in the opaque
// pass; built with a terrain tile's walls (view3d-wall.js) and drawn whether or not the tile itself is in view, which the ocean looks at through its water; a region's own shader, whose ray leaves the tile
// under water, goes on over the same floor by the same arithmetic (`shelfFall`, `shelfShare`; view3d-water-glsl.js), so both sides show the same thing.
//
// A region at another level has no shelf (the owner's rule: it stands as a column over the ocean or a pit under it), nor has an edge between two regions.
// This file is engine-free, so Node can test it.

/** How far the shelf reaches from a region's edge (m), and how its floor falls: easing in over SHELF_EASE metres to SHELF_SLOPE metres a metre. The slope
 * stays under the shallowest bent ray's (0.88: Snell's law at grazing), so every ray that goes down meets the floor and it has no edge of its own. */
export const SHELF_METRES = 64, SHELF_EASE = 32, SHELF_SLOPE = 0.5;
/** The camera layer the shelves are on: the opaque pass draws it, the mirrors, which keep what stands above the water, do not. */
export const SHELF_LAYER = 3;
/** Water levels within this many metres are one level (the server's TileMesh.PaneThreshold, up to which it draws no pane). */
export const LEVEL_STEP = 0.25;
/** An open face mirrors the bed only in a tile whose water is at most this deep (m): in deeper water most rays cross into the next tile first, and the reflection
 * would end in straight lines at the tiles' sides. */
export const MIRROR_DEPTH = 64;

/** How far a region's water look reaches into the ocean beside it (m; `oceanLooks`): over it the region's fog, reflectance, sun and display step give way to the
 * grid default's. */
export const LOOK_METRES = 128;

/** How far the floor lies under the region's edge at `d` metres from it. */
export const shelfFall = d => d < SHELF_EASE ? SHELF_SLOPE * d * d / (2 * SHELF_EASE) : SHELF_SLOPE * (d - SHELF_EASE / 2);
/** The share of its colour the floor keeps at `d` metres: 1 at the edge, 0 from SHELF_METRES. */
export const shelfShare = d => { const t = Math.min(Math.max(d / SHELF_METRES, 0), 1); return 1 - t * t * (3 - 2 * t); };
/** The floor's height at an edge whose ground stands at `h`: the ground itself under water; at a dry edge as far under the ocean as the ground stands over it. */
export const shelfTop = (h, ocean) => h <= ocean ? h : 2 * ocean - h;

/** Whether a region (of the parsed look file) holds its water at the ocean's height. */
export const level = (region, ocean) => Boolean(region) && Number.isFinite(ocean) && Math.abs(region.water - ocean) <= LEVEL_STEP;

/**
 * What a ray in a region's water finds where it leaves its tile's square: `top` its water's height, `across` the column beyond ({water, region}: its water's
 * height, or null for none, and whether a region stands there), `z` the height it leaves at and `facing` its share across the side (the cosine to the side's
 * normal); `range` is the tile's depth range. 'shelf': the ocean at the same level, over whose floor it goes on; 'mirror': an open face into the air, met beyond the critical angle, which
 * reflects it whole (in water up to MIRROR_DEPTH deep); 'open': the ocean at another level, or the air, into which it goes on; 'edge': a region, whose own ground the opaque pass drew.
 */
export function pastEdge({top, across, z, facing, ior, range = MIRROR_DEPTH}) {
  if (across.water === null) return 'edge';
  if (!across.region && Math.abs(top - across.water) <= LEVEL_STEP) return 'shelf';
  if (range <= MIRROR_DEPTH && top - across.water > LEVEL_STEP && z > across.water && 1 - ior * ior * (1 - facing * facing) < 0) return 'mirror';
  return across.region ? 'edge' : 'open';
}

/** The distances from the edge the shelf's rows of vertices lie at. */
export const SHELF_ROWS = [0, 2, 4, 6, 9, 12, 16, 20, 25, 32, 40, 50, SHELF_METRES];
const FAN = 6, NEAR = 0.01;

/**
 * The shelf under a terrain tile's coasts, or null without any. `positions`, `uvs` and `loops` are the terrain's vertices and border (view3d-wall.js: the frame
 * (east, up, -north) in the tile's own metres, loops counter-clockwise from above), `corner` the tile's south-west corner (grid metres), `regions` the look
 * file's Map, `ocean` the ocean's height and `bottom` the height nothing need hang under. Each border edge on a region's side with its water at the ocean's level
 * and no region across gets a strip; at each end of a coast a quarter circle about the corner fills the empty column beyond, so coasts of different depth meet in
 * a slope and an outer corner is round. Returns {positions, uvs, colours (the share, three bytes a vertex), indices, strips, fans}.
 */
export function buildShelf({positions, uvs, loops, corner, regions, ocean, bottom}) {
  if (!Number.isFinite(ocean) || !corner) return null;
  // The drape's coordinate at a point of the tile: u = east / side, v = 1 - north / side (docs/map-demo.md), the side from the border's own coordinates
  // (the server's own coordinates stand up to a texel off that, so the side is a whole number of regions).
  let last = -1;
  for (const loop of loops) for (const i of loop) if (last < 0 || uvs[2 * i] > uvs[2 * last]) last = i;
  const side = last >= 0 && uvs[2 * last] > 1e-6 ? 256 * Math.max(1, Math.round(positions[3 * last] / uvs[2 * last] / 256)) : 0;
  const out = {positions: [], uvs: [], colours: [], indices: []};
  let strips = 0, fans = 0;
  const at = (x, y) => regions.get(`${Math.floor((corner[0] + x) / 256)},${Math.floor((corner[1] + y) / 256)}`);
  const whole = v => Math.abs(v - 256 * Math.round(v / 256)) < NEAR;
  /** A vertex d metres from the edge point (x, y) of height h along the unit direction (dx, dy), its picture mirrored at the edge. */
  const vertex = (x, y, h, dx, dy, d) => {
    const z = Math.max(shelfTop(h, ocean) - shelfFall(d), Math.min(shelfTop(h, ocean), bottom)), share = Math.round(255 * shelfShare(d));
    out.positions.push(x + dx * d, z, -(y + dy * d));
    out.uvs.push(...(side > 0 ? [(x - dx * d) / side, 1 - (y - dy * d) / side] : [0, 0]));
    out.colours.push(share, share, share);
  };
  /** Rows of vertices from each of `spokes` [x, y, h, dx, dy] out, joined from each spoke to the next, which lies counter-clockwise of it. */
  const sheet = spokes => {
    const first = out.positions.length / 3, rows = SHELF_ROWS.length;
    for (const spoke of spokes) for (const d of SHELF_ROWS) vertex(...spoke, d);
    for (let i = 0; i + 1 < spokes.length; i++) {
      for (let j = 0; j + 1 < rows; j++) {
        const a = first + i * rows + j, b = a + rows;
        out.indices.push(a, a + 1, b + 1, a, b + 1, b);
      }
    }
  };
  for (const loop of loops) {
    for (let k = 0; k < loop.length; k++) {
      const [a, b] = [loop[k], loop[(k + 1) % loop.length]].map(i => ({x: positions[3 * i], y: -positions[3 * i + 2], h: positions[3 * i + 1]}));
      const length = Math.hypot(b.x - a.x, b.y - a.y), tx = (b.x - a.x) / length, ty = (b.y - a.y) / length;
      // A side of a region: along an axis, on a whole region line. The outside is on its right.
      const alongX = Math.abs(ty) < 1e-6, alongY = Math.abs(tx) < 1e-6;
      if (!(length > NEAR) || !(alongX && whole(corner[1] + a.y) || alongY && whole(corner[0] + a.x))) continue;
      const nx = ty, ny = -tx, mx = (a.x + b.x) / 2, my = (a.y + b.y) / 2;
      if (at(mx + nx, my + ny) || !level(at(mx - nx, my - ny), ocean)) continue;
      const points = [a, b];
      if ((a.h - ocean) * (b.h - ocean) < 0) { // the shoreline: the floor turns there
        const s = (ocean - a.h) / (b.h - a.h);
        points.splice(1, 0, {x: a.x + s * (b.x - a.x), y: a.y + s * (b.y - a.y), h: ocean});
      }
      sheet(points.map(p => [p.x, p.y, p.h, nx, ny]));
      strips++;
      for (const [p, sign] of [[a, -1], [b, 1]]) {
        if (!whole(corner[0] + p.x) || !whole(corner[1] + p.y)) continue;
        const ex = sign * tx, ey = sign * ty;
        if (at(p.x + nx + ex, p.y + ny + ey)) continue; // an inner corner: a region stands there
        // At an outer corner both sides meet the same quarter: the one along x draws it.
        if (!at(p.x - nx + ex, p.y - ny + ey) && !alongX) continue;
        const turn = Array.from({length: FAN + 1}, (_, i) => { const q = i / FAN * Math.PI / 2, c = Math.cos(q), s = Math.sin(q); return [p.x, p.y, p.h, c * nx + s * ex, c * ny + s * ey]; });
        sheet(sign > 0 ? turn : turn.reverse());
        fans++;
      }
    }
  }
  if (!strips) return null;
  return {positions: Float32Array.from(out.positions), uvs: Float32Array.from(out.uvs), colours: Uint8Array.from(out.colours),
    indices: out.positions.length / 3 > 65535 ? Uint32Array.from(out.indices) : Uint16Array.from(out.indices), strips, fans};
}

/**
 * The tileset plugin that gives each node its south-west corner (`tile.internal.anaxCorner`, grid metres; null where it is not under pure translations) and says
 * whether any region in its box has a coast a shelf stands at (`tile.internal.anaxCoast`).
 */
export function shelfPlugin({regions, ocean}) {
  return {
    name: 'ANAX_SHELF',
    preprocessNode(tile, base, parent) {
      const t = tile.transform, up = parent ? parent.internal?.anaxCorner : [0, 0];
      const moved = !Array.isArray(t) ? [0, 0] : t.length === 16 && t.every((c, i) => i >= 12 && i < 15 ? Number.isFinite(c) : c === (i % 5 === 0 ? 1 : 0)) ? [t[12], t[13]] : null;
      tile.internal.anaxCorner = up && moved ? [up[0] + moved[0], up[1] + moved[1]] : null;
      tile.internal.anaxCoast = tile.internal.anaxCorner !== null && hasCoast(tile.boundingVolume?.box, tile.internal.anaxCorner, regions, ocean);
    },
  };
}

/** Whether a node's upright box (3D Tiles order, in the node's frame, whose origin is at `corner`) holds a region at the ocean's level with an empty side. */
export function hasCoast(box, corner, regions, ocean) {
  if (!Array.isArray(box) || box.length !== 12 || !Number.isFinite(ocean)) return false;
  const from = [0, 1].map(k => Math.floor((box[k] - Math.abs(box[k ? 7 : 3]) + corner[k]) / 256 + NEAR)), to = [0, 1].map(k => Math.ceil((box[k] + Math.abs(box[k ? 7 : 3]) + corner[k]) / 256 - NEAR) - 1);
  const coast = ({x, y}) => [[x - 1, y], [x + 1, y], [x, y - 1], [x, y + 1]].some(([i, j]) => !regions.has(`${i},${j}`));
  const within = region => region.x >= from[0] && region.x <= to[0] && region.y >= from[1] && region.y <= to[1] && level(region, ocean) && coast(region);
  if ((to[0] - from[0] + 1) * (to[1] - from[1] + 1) > regions.size) return [...regions.values()].some(within);
  for (let j = from[1]; j <= to[1]; j++) for (let i = from[0]; i <= to[0]; i++) { const region = regions.get(`${i},${j}`); if (region && within(region)) return true; }
  return false;
}

/**
 * Which tiles' shelves are drawn: a Set of tiles. A shelf reaches 64 m past its tile, so it can be in view while the tile is not, and is therefore drawn on its own:
 * the shelves of the tiles in force (`active`) and, where the renderer holds no tile in force, of what is still loaded (`loaded`, a Map by the tiles with a shelf), the
 * finest that makes up the whole of a tile's coasts. Never two for one coast.
 */
export function shownShelves(loaded, active) {
  const shown = new Set(), over = new Set(), left = [];
  for (const tile of active) for (let up = tile.parent; up && !over.has(up); up = up.parent) over.add(up);
  const under = (tile, set) => { for (let up = tile.parent; up; up = up.parent) if (set.has(up)) return true; return false; };
  for (const tile of loaded.keys()) {
    if (active.has(tile)) shown.add(tile);
    else if (!over.has(tile) && !under(tile, active)) left.push(tile);
  }
  const coasts = tile => (tile.children ?? []).filter(child => child.internal?.anaxCoast);
  const made = tile => { const parts = coasts(tile); return loaded.has(tile) || parts.length > 0 && parts.every(made); };
  const take = tile => { const parts = coasts(tile); if (parts.length > 0 && parts.every(made)) parts.forEach(take); else shown.add(tile); };
  const rest = new Set(left);
  for (const tile of left) if (!under(tile, rest)) take(tile);
  return shown;
}

/**
 * The water looks the ocean is shaded with at the grid point (x, y): the grid default's far from land, and near a region at the ocean's level that region's, at
 * its nearest point, fading out over LOOK_METRES (oceanLooks of view3d-water-glsl.js). `lookAt(x, y)` is a region's look at a point of it. Returns [{look,
 * weight}], the grid default's (`voidLook`) first, the weights adding up to 1; of the regions' looks at most two, the first two met from the south-west.
 */
export function oceanLooks(x, y, {regions, ocean, voidLook, lookAt}) {
  const cx = Math.floor(x / 256), cy = Math.floor(y / 256), found = [{look: voidLook, weight: 0}];
  let nearest = Infinity, sum = 0;
  for (let j = -1; j <= 1; j++) {
    for (let i = -1; i <= 1; i++) {
      if (!level(regions.get(`${cx + i},${cy + j}`), ocean)) continue;
      const west = (cx + i) * 256, south = (cy + j) * 256;
      const at = [Math.min(Math.max(x, west + 0.5), west + 255.5), Math.min(Math.max(y, south + 0.5), south + 255.5)];
      const d = Math.hypot(Math.max(west - x, 0, x - west - 256), Math.max(south - y, 0, y - south - 256));
      if (d >= LOOK_METRES) continue;
      const look = lookAt(...at), weight = lookShare(d) / (d * d + 0.01);
      let slot = found.find(f => f.look === look);
      if (!slot) { if (found.length === 3) continue; found.push(slot = {look, weight: 0}); }
      slot.weight += weight;
      sum += weight;
      nearest = Math.min(nearest, d);
    }
  }
  const share = nearest < Infinity ? lookShare(nearest) : 0;
  for (const slot of found) slot.weight *= sum > 0 ? share / sum : 0;
  found[0].weight += 1 - share;
  return found;
}
/** The share a region's water look has of the ocean's at `d` metres from it: 1 at its edge, 0 from LOOK_METRES. */
export const lookShare = d => { const t = Math.min(Math.max(d / LOOK_METRES, 0), 1); return 1 - t * t * (3 - 2 * t); };
