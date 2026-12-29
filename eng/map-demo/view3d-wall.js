// Skirts built by the page (ADR 0077): the geometry of the walls the 3D page drops from a terrain tile's border, with no engine and no DOM
// so Node can test it. As each tile's terrain content loads, the page finds the border of the terrain mesh (every edge used by one triangle: the
// tile's own edge, region and parent alike, plus the edge of any hole a parent has where a region is missing) and hangs a wall from it to one depth for
// the whole grid: the ocean's height minus the fade depth, the depth under water at which the grid default look's transmittance straight down is gone
// (`fadeDepth`). The walls hide the cracks between levels of detail and the paper edge of a region beside the void. The material is ADR 0075's, unchanged
// (view3d-skirt-glsl.js): the walls carry the border vertex's own terrain UV and, per vertex, the depth below the edge (`_anaxskirt`, which the server's
// skirt used to carry).
//
// Frame. Positions are a glTF tile's own (y up): (east, up, -north) in metres, the frame the loader keeps in the geometry. The terrain's triangles
// run counter-clockwise seen from above (east, north), which this frame preserves (it is a rotation), so the outside of a border edge a -> b is on
// its right and the walls built here face outward; they are meant to be drawn single-sided.

import {FALLOFF} from './view3d-water.js';

/** The transmittance below which a wall's bottom is not seen through the water: less than one level of an 8-bit channel. */
export const TRANSMITTANCE_LIMIT = 1 / 255;
/** The fade depth is rounded up to a multiple of this many metres. */
export const DEPTH_STEP = 10;
/** The deepest a wall hangs below the ocean (m), for a look whose water is nearly clear (`kd` under about 0.28): the page's own limit, not the rule's. */
export const MAX_FADE_DEPTH = 1000;
/** The bottom when there is no water look or no ocean height: the old floor. */
export const OLD_FLOOR = 0;

/**
 * The vertical depth, in metres, at which the water's transmittance straight down, `FALLOFF ** (l * kd)`, falls below 1/255, rounded up to the next
 * DEPTH_STEP and capped at MAX_FADE_DEPTH. `kd` is the water's `thick` as the page decodes it (`2 ** (thick / 128 - 24)`). With kd 2 (thick 3200, the
 * development grid) l is 137.1 m and the result 140 m. A look with no absorption (kd 0 or not a number) gets the cap.
 */
export function fadeDepth(kd) {
  if (!(kd > 0)) return MAX_FADE_DEPTH;
  const l = Math.log(TRANSMITTANCE_LIMIT) / (Math.log(FALLOFF) * kd);
  if (!Number.isFinite(l)) return MAX_FADE_DEPTH;
  return Math.min(Math.ceil(l / DEPTH_STEP - 1e-9) * DEPTH_STEP, MAX_FADE_DEPTH);
}

/**
 * The height every wall's bottom hangs to, in metres: the ocean's height minus the fade depth of the grid default look's water. `parsed` is the page's
 * parsed look file (`parseLookFile`: `looks`, `void`, `ocean`); with no look, no water values in it (schema 2) or no ocean height it is OLD_FLOOR.
 */
export function wallBottom(parsed) {
  const kd = parsed?.looks?.[parsed.void]?.water?.thick;
  const ocean = parsed?.ocean;
  if (!(kd >= 0) || !Number.isFinite(ocean)) return OLD_FLOOR;
  return ocean - fadeDepth(kd);
}

/**
 * A tileset node's oriented box (3D Tiles `boundingVolume.box`: centre, then the x, y and z half-axes, z up, in the frame of the node) with its
 * bottom lowered to `bottom` (m, the same frame) when it lies higher, its top kept: the walls hang below the terrain to `bottom`, and a box that
 * stopped at the surface would let the renderer cull a tile whose walls are in view (a low look at a coast from over the void). Returns a new array,
 * or `box` itself when it already reaches `bottom`, is not a box of 12 finite numbers, or is tilted (a half-axis other than z with a vertical part,
 * or a z half-axis with a horizontal one, which no server box has): only an upright box is changed.
 */
export function lowerBoxBottom(box, bottom) {
  if (!Array.isArray(box) || box.length !== 12 || !box.every(Number.isFinite) || !Number.isFinite(bottom)) return box;
  if (box[5] !== 0 || box[8] !== 0 || box[9] !== 0 || box[10] !== 0) return box;
  const half = Math.abs(box[11]), top = box[2] + half, low = box[2] - half;
  if (!(low > bottom)) return box;
  const lowered = [...box];
  lowered[2] = (top + bottom) / 2;
  lowered[11] = (top - bottom) / 2;
  return lowered;
}

/** The same box with its top raised to `top` (m, its frame) when it lies lower and its bottom kept, or `box` itself (as lowerBoxBottom). */
export function raiseBoxTop(box, top) {
  if (!Array.isArray(box) || box.length !== 12 || !box.every(Number.isFinite) || !Number.isFinite(top)) return box;
  if (box[5] !== 0 || box[8] !== 0 || box[9] !== 0 || box[10] !== 0) return box;
  const half = Math.abs(box[11]), low = box[2] - half;
  if (!(box[2] + half < top)) return box;
  const raised = [...box];
  raised[2] = (top + low) / 2;
  raised[11] = (top - low) / 2;
  return raised;
}

/**
 * The tileset plugin that lowers every node's box (and a content's own box) to the walls' `bottom` as the renderer reads the node, before it builds
 * the volume it culls by (3DTilesRendererJS runs a plugin's `preprocessNode` inside its own, before the three.js renderer reads the box). A node under
 * a `transform` that is not a pure translation is left as it is; a translation's height is taken off `bottom`. `lowered` counts the boxes changed.
 * Where the ocean has sides (view3d-ocean-sides.js), the box of a node over a pit goes up to them for the same reason: `top` is the ocean's height and `holds(x0, y0, x1, y1)` says
 * whether that square of the grid holds a pit; `raised` counts those.
 */
export function wallBoxPlugin(bottom, {top = null, holds = () => false} = {}) {
  const plugin = {
    name: 'ANAX_WALL_BOXES',
    lowered: 0,
    raised: 0,
    preprocessNode(tile, base, parent) {
      const t = tile.transform;
      // Column-major: a pure translation is the identity with (t[12], t[13], t[14]) added.
      const translation = Array.isArray(t) && t.length === 16 && t.every((c, i) => i >= 12 && i < 15 ? Number.isFinite(c) : c === (i % 5 === 0 ? 1 : 0));
      const own = !Array.isArray(t) ? 0 : translation ? t[14] : NaN;
      const lift = (parent?.internal?.anaxLift ?? 0) + own;
      const shift = [12, 13].map((i, k) => (parent?.internal?.anaxShift?.[k] ?? 0) + (translation ? t[i] : 0));
      tile.internal.anaxLift = lift;
      tile.internal.anaxShift = shift;
      if (!Number.isFinite(lift)) return;
      for (const volume of [tile.boundingVolume, tile.content?.boundingVolume]) {
        if (!volume?.box) continue;
        const lowered = lowerBoxBottom(volume.box, bottom - lift);
        if (lowered !== volume.box) { volume.box = lowered; plugin.lowered++; }
        if (top === null) continue;
        const [x, y] = [0, 1].map(k => volume.box[k] + shift[k]), [rx, ry] = [0, 1].map(k => Math.abs(volume.box[3 + k]) + Math.abs(volume.box[6 + k]));
        const raised = holds(x - rx, y - ry, x + rx, y + ry) ? raiseBoxTop(volume.box, top - lift) : volume.box;
        if (raised !== volume.box) { volume.box = raised; plugin.raised++; }
      }
    },
  };
  return plugin;
}

/**
 * The border of a triangle mesh as loops of vertex indices, each in the triangles' direction: an edge a -> b of a triangle belongs to the border when
 * no triangle holds b -> a. A loop is followed from its lowest starting vertex, so the order is the same for the same mesh; where two loops touch at
 * a vertex the chain takes the lowest unused edge. Degenerate triangles are ignored. Returns an array of arrays of vertex indices (each loop closed:
 * the last vertex is followed by the first).
 */
export function borderLoops(indices) {
  const key = (a, b) => a * 4294967296 + b;
  const seen = new Set();
  for (let i = 0; i + 2 < indices.length; i += 3) {
    const a = indices[i], b = indices[i + 1], c = indices[i + 2];
    if (a === b || b === c || c === a) continue;
    seen.add(key(a, b)); seen.add(key(b, c)); seen.add(key(c, a));
  }
  const outgoing = new Map();
  for (const edge of seen) {
    const a = Math.floor(edge / 4294967296), b = edge - a * 4294967296;
    if (seen.has(key(b, a))) continue;
    if (!outgoing.has(a)) outgoing.set(a, []);
    outgoing.get(a).push(b);
  }
  for (const list of outgoing.values()) list.sort((p, q) => q - p); // popped from the end: lowest first
  const loops = [];
  for (const start of [...outgoing.keys()].sort((p, q) => p - q)) {
    while (outgoing.get(start)?.length) {
      const loop = [start];
      let at = start;
      for (;;) {
        const next = outgoing.get(at)?.pop();
        if (next === undefined) break; // an open chain (a mesh that is not closed along its border): the loop ends where it ran out
        if (next === start) break;
        loop.push(next);
        at = next;
      }
      loops.push(loop);
    }
  }
  return loops;
}

/**
 * The walls under a mesh's border, hung to `bottom` (metres, the frame's y). `positions` is flat x, y, z; `uvs` flat u, v (the terrain's own, one pair
 * per vertex); `indices` the terrain's triangles. Returns {positions, uvs, depths, indices, loops, columns, crossings}:
 * - every border vertex whose height is above `bottom` gets a top vertex (the terrain's own position and UV, depth 0) and a bottom vertex under it
 *   (the same UV, depth = the drop), shared by the two walls that meet there, so walls close at corners;
 * - a border vertex at or below `bottom` has no column: a wall segment between two such vertices is left out, and where the edge climbs from one to
 *   the other the wall is a triangle that ends where the edge crosses `bottom` (a vertex of its own at that point, its UV interpolated), so no vertex
 *   is ever lower than `bottom`;
 * - the walls face outward (the quad of the server's skirt, toTop, fromTop, fromLow and toTop, fromLow, toLow, for an edge from -> to).
 * The index array is Uint16 when it can be and Uint32 otherwise; positions, UVs and depths are Float32.
 */
export function buildWalls({positions, uvs, indices, bottom}) {
  const out = {positions: [], uvs: [], depths: []}, triangles = [];
  const loops = borderLoops(indices);
  const columns = new Map();
  let crossings = 0;
  const vertex = (x, y, z, u, v, depth) => { out.positions.push(x, y, z); out.uvs.push(u, v); out.depths.push(depth); return out.depths.length - 1; };
  const top = i => vertex(positions[3 * i], positions[3 * i + 1], positions[3 * i + 2], uvs[2 * i], uvs[2 * i + 1], 0);
  const low = i => vertex(positions[3 * i], bottom, positions[3 * i + 2], uvs[2 * i], uvs[2 * i + 1], positions[3 * i + 1] - bottom);
  const column = i => {
    let known = columns.get(i);
    if (!known) { const t = top(i); known = {top: t, low: low(i)}; columns.set(i, known); }
    return known;
  };
  // The point of the edge a -> b where its height is `bottom`, as a vertex of its own at that height: s is the share of the way from a to b.
  const cross = (a, b, s) => {
    crossings++;
    const at = k => positions[3 * a + k] + s * (positions[3 * b + k] - positions[3 * a + k]);
    return vertex(at(0), bottom, at(2), uvs[2 * a] + s * (uvs[2 * b] - uvs[2 * a]), uvs[2 * a + 1] + s * (uvs[2 * b + 1] - uvs[2 * a + 1]), 0);
  };
  for (const loop of loops) {
    for (let k = 0; k < loop.length; k++) {
      const from = loop[k], to = loop[(k + 1) % loop.length];
      const hf = positions[3 * from + 1] - bottom, ht = positions[3 * to + 1] - bottom;
      if (hf > 0 && ht > 0) {
        const f = column(from), t = column(to);
        triangles.push(t.top, f.top, f.low, t.top, f.low, t.low);
      } else if (hf > 0) {
        const f = column(from);
        triangles.push(cross(from, to, hf / (hf - ht)), f.top, f.low);
      } else if (ht > 0) {
        const t = column(to);
        triangles.push(t.top, cross(from, to, -hf / (ht - hf)), t.low);
      }
    }
  }
  const count = out.depths.length;
  return {
    positions: Float32Array.from(out.positions), uvs: Float32Array.from(out.uvs), depths: Float32Array.from(out.depths),
    indices: count > 65535 ? Uint32Array.from(triangles) : Uint16Array.from(triangles),
    loops: loops.length, columns: columns.size, crossings,
  };
}
