// The ocean's own sides (ADR 0101 amended). The ocean has one height, and a region whose water and ground stand below it at an edge that faces the open ocean is a pit in it:
// there the ocean's water ends in an upright face, from the higher of the region's water and its ground at that point of the edge up to the ocean's height. The tiles
// hold the sides of water that stands higher than what is beside it (their panes); no tile holds the ocean, so the page builds its sides, as it builds the
// walls under the regions' edges (view3d-wall.js), from the border of each terrain mesh as it loads: they follow the terrain at the level of detail it is drawn at.
//
// No side stands between two regions (the higher one's tile has the pane), under water on both sides, where the levels are within LEVEL_STEP, or where the land
// reaches the ocean. The sides are drawn as any pane is (view3d-water-glsl.js, kind 'side'), and in the mirrors as the flat deep colour (view3d-planes.js).
//
// This file is engine-free, so Node can test it. Frame: a tile's own (y up), as in view3d-wall.js; `offset` puts it on the grid.
import {srgbToLinear, linearToSrgb, toneForward} from './view3d-aerial.js';
import {borderLoops} from './view3d-wall.js';
import {FALLOFF} from './view3d-water.js';
import {LEVEL_STEP} from './view3d-water-ray.js';

/** The camera layer of the flat sides, which only the mirrors draw. */
export const SIDE_MIRROR_LAYER = 3;
/**
 * How far a drawn side goes on down behind the ground and the lower water it stands on (m): a pixel their edge crosses, whose middle lies on the ground, has the
 * side behind it too, which fills the share of the pixel the ground leaves bare. It is never seen itself.
 */
export const SIDE_LAP = 2;
/** How far from a region line a vertex may lie and still be on it (m). */
const ON_LINE = 0.01;
const NEXT = [[1, 0], [-1, 0], [0, 1], [0, -1]];

/** Whether a region with its water at `water` can be a pit in the ocean at `ocean`. */
export const isPit = (water, ocean) => Number.isFinite(water) && Number.isFinite(ocean) && ocean - water > LEVEL_STEP;

/** Whether any region of the parsed look file can have a side of the ocean at an edge: its water below the ocean and no region beyond one of its edges. */
export function hasOceanSides(parsed) {
  if (!parsed || !Number.isFinite(parsed.ocean)) return false;
  for (const {x, y, water} of parsed.regions.values()) {
    if (isPit(water, parsed.ocean) && NEXT.some(([i, j]) => !parsed.regions.has(`${x + i},${y + j}`))) return true;
  }
  return false;
}

/**
 * The sides of the ocean at a terrain mesh's border: `positions` and `indices` the mesh, `offset` the grid point (east, north, up) of its origin, `ocean` the ocean's height,
 * `waterIn(cx, cy)` a region's water, or undefined where there is no region. `lap` is SIDE_LAP for drawing, 0 for the sides alone.
 *
 * Returns {positions, indices, pieces}: single-sided triangles that face into the pit, and how many stretches of the border have a side.
 */
export function buildOceanSides({positions, indices, offset, ocean, waterIn, lap = 0}) {
  const out = [], triangles = [];
  let pieces = 0;
  const grid = i => [positions[3 * i] + offset[0], -positions[3 * i + 2] + offset[1], positions[3 * i + 1] + offset[2]];
  for (const loop of borderLoops(indices)) for (let k = 0; k < loop.length; k++) {
    const from = loop[k], to = loop[(k + 1) % loop.length], a = grid(from), b = grid(to);
    const axis = [0, 1].find(i => { const line = Math.round(a[i] / 256) * 256; return Math.abs(a[i] - line) < ON_LINE && Math.abs(b[i] - line) < ON_LINE; });
    if (axis === undefined || a[1 - axis] === b[1 - axis]) continue;
    // The outside is on the right of the border's direction.
    const line = Math.round(a[axis] / 256), along = 1 - axis, run = b[along] - a[along], outside = axis === 0 ? Math.sign(run) : -Math.sign(run);
    const point = (s, up) => { // `up` in grid metres; the ends are the mesh's own vertices to the last bit
      const at = c => (s === 0 ? positions[3 * from + c] : s === 1 ? positions[3 * to + c] : positions[3 * from + c] + s * (positions[3 * to + c] - positions[3 * from + c]));
      out.push(at(0), up - offset[2], at(2));
      return out.length / 3 - 1;
    };
    // A parent's edge may pass several regions.
    const cuts = [0, 1], ground = s => a[2] + s * (b[2] - a[2]), cutAt = s => { if (s > 1e-9 && s < 1 - 1e-9) cuts.push(s); };
    for (let c = Math.floor(Math.min(a[along], b[along]) / 256) + 1; c * 256 < Math.max(a[along], b[along]); c++) cutAt((c * 256 - a[along]) / run);
    const waterOver = s => {
      const cell = [0, 0];
      cell[along] = Math.floor((a[along] + s * run) / 256);
      cell[axis] = outside > 0 ? line : line - 1;
      if (waterIn(...cell) !== undefined) return null;
      cell[axis] = outside > 0 ? line - 1 : line;
      const water = waterIn(...cell);
      return isPit(water, ocean) ? water : null;
    };
    cuts.sort((p, q) => p - q);
    for (let i = 0; i + 1 < cuts.length; i++) {
      const water = waterOver((cuts[i] + cuts[i + 1]) / 2);
      if (water === null) continue;
      // Where the ground comes out of the lower water, and where it reaches the ocean's height.
      const levels = a[2] === b[2] ? [] : [water, ocean].map(h => (h - a[2]) / (b[2] - a[2])).filter(s => s > cuts[i] + 1e-9 && s < cuts[i + 1] - 1e-9);
      const stops = [cuts[i], ...levels.sort((p, q) => p - q), cuts[i + 1]];
      for (let j = 0; j + 1 < stops.length; j++) {
        const [s0, s1] = [stops[j], stops[j + 1]];
        if (!(ground((s0 + s1) / 2) < ocean)) continue;
        const low = s => Math.min(Math.max(ground(s), water), ocean) - lap, l0 = low(s0), l1 = low(s1);
        const t0 = point(s0, ocean), t1 = point(s1, ocean), open0 = l0 < ocean - 1e-9, p0 = open0 ? point(s0, l0) : t0;
        if (open0) triangles.push(t0, t1, p0);
        if (l1 < ocean - 1e-9) triangles.push(t1, point(s1, l1), p0);
        pieces++;
      }
    }
  }
  return {positions: Float32Array.from(out), indices: out.length / 3 > 65535 ? Uint32Array.from(triangles) : Uint16Array.from(triangles), pieces};
}

/**
 * What the tiles build the ocean's sides from (view3d-tiles.js), or null for a grid that has none: {ocean, waterIn (buildOceanSides'), holds(x0, y0, x1, y1) (whether a square of
 * the grid holds a pit with an open edge), colour (deepColour)}.
 */
export function oceanSidesOf(parsed) {
  if (!parsed?.looks[parsed.void]?.water || !hasOceanSides(parsed)) return null;
  const waterIn = (x, y) => parsed.regions.get(`${x},${y}`)?.water;
  const pits = [...parsed.regions.values()].filter(({x, y, water}) => isPit(water, parsed.ocean) && NEXT.some(([i, j]) => waterIn(x + i, y + j) === undefined));
  return {ocean: parsed.ocean, waterIn, colour: deepColour(parsed),
    holds: (x0, y0, x1, y1) => pits.some(({x, y}) => x * 256 < x1 && x * 256 + 256 > x0 && y * 256 < y1 && y * 256 + 256 > y0)};
}

/** The displayed colour of bottomless water of the grid default's look (what the flat ocean's shader draws): the sides' in the mirrors and with the water pass off. */
export function deepColour(parsed) {
  const look = parsed.looks[parsed.void], {fog, thick, light} = look.water;
  const kd = thick, ks = 1 / Math.max(light[0], 0.3), inScatter = Math.min(kd / (kd + ks) * (1 - FALLOFF ** ((kd + ks) * 4096)), 1) ** (1 / 1.7);
  return fog.map(c => toneForward(look, linearToSrgb(Math.min(Math.max(srgbToLinear(c) * inScatter, 0), 1))));
}
