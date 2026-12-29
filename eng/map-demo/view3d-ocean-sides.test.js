import assert from 'node:assert/strict';
import test from 'node:test';
import {SIDE_LAP, buildOceanSides, deepColour, hasOceanSides, isPit, oceanSidesOf} from './view3d-ocean-sides.js';
import {raiseBoxTop, wallBoxPlugin} from './view3d-wall.js';
import {fragmentShader} from './view3d-water-glsl.js';
import {MAX_PATH} from './view3d-water.js';

const OCEAN = 20;

/** A terrain mesh over [0, side]², `step` metres between vertices, its ground `height(east, north)`, y up as in a tile. */
function terrain(height, {side = 256, step = 64} = {}) {
  const n = side / step + 1, positions = [], indices = [];
  for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) positions.push(i * step, height(i * step, j * step), -j * step);
  for (let j = 0; j + 1 < n; j++) for (let i = 0; i + 1 < n; i++) { const a = j * n + i; indices.push(a, a + 1, a + n + 1, a, a + n + 1, a + n); }
  return {positions: Float32Array.from(positions), indices: Uint16Array.from(indices)};
}
/** The sides of a tile whose south-west corner is region (`x`, `y`)'s; `water` region 'x,y' -> its height. Triangles in grid metres, with the face each looks to. */
function sidesOf(height, water, {x = 0, y = 0, lap = 0, ...mesh} = {}) {
  const offset = [x * 256, y * 256, 0], built = buildOceanSides({...terrain(height, mesh), offset, ocean: OCEAN, waterIn: (i, j) => water[`${i},${j}`], lap});
  const at = i => [built.positions[3 * i] + offset[0], -built.positions[3 * i + 2] + offset[1], built.positions[3 * i + 1]], triangles = [];
  for (let t = 0; t < built.indices.length; t += 3) {
    const p = [0, 1, 2].map(k => at(built.indices[t + k])), u = p[1].map((c, k) => c - p[0][k]), v = p[2].map((c, k) => c - p[0][k]);
    const normal = [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]], twice = Math.hypot(...normal);
    assert.ok(twice > 1e-6, 'no empty triangle');
    triangles.push({p, area: twice / 2, faces: normal.map(c => Math.round(c / twice) + 0).join()});
  }
  const areas = {};
  for (const {faces, area} of triangles) areas[faces] = (areas[faces] ?? 0) + area;
  return {...built, triangles, areas, heights: triangles.flatMap(t => t.p.map(q => q[2]))};
}
const near = (actual, expected, message) => assert.ok(Math.abs(actual - expected) < 1e-3, `${message ?? ''} ${actual} is not ${expected}`);

test('a pit alone in the ocean has the ocean\'s side at every edge, from its water up, facing in, closed at the corners', () => {
  const {areas, triangles, heights} = sidesOf(() => 4, {'0,0': 10});
  assert.deepEqual(Object.keys(areas).sort(), ['-1,0,0', '0,-1,0', '0,1,0', '1,0,0'], 'each faces the pit');
  for (const area of Object.values(areas)) near(area, 256 * 10);
  assert.deepEqual([Math.min(...heights), Math.max(...heights)], [10, OCEAN]);
  // Each corner of the square has the side's whole height in both of the edges that meet there.
  for (const x of [0, 256]) for (const y of [0, 256]) for (const z of [10, OCEAN]) {
    const meeting = new Set(triangles.filter(t => t.p.some(q => q[0] === x && q[1] === y && q[2] === z)).map(t => t.faces));
    assert.equal(meeting.size, 2, `the corner ${x}, ${y} at ${z}`);
  }
});

test('a dry pit\'s side stands on its ground, and none stands where the land reaches the ocean', () => {
  near(sidesOf(() => 12, {'0,0': 0}).areas['1,0,0'], 256 * 8, 'on the ground');
  assert.equal(sidesOf(() => OCEAN, {'0,0': 0}).pieces, 0);
  assert.equal(sidesOf(() => 32, {'0,0': 0}).pieces, 0);
  // The ground climbs from 0 m in the west to 32 m in the east: it comes out of the pit's water (8 m) at 64 m and through the ocean's height at 160 m.
  const climbing = sidesOf(x => x / 8, {'0,0': 8});
  assert.deepEqual(Object.keys(climbing.areas).sort(), ['0,-1,0', '0,1,0', '1,0,0'], 'no side in the east');
  near(climbing.areas['0,1,0'], 64 * 12 + 96 * 12 / 2, 'down to the water, then along the ground');
  const south = climbing.triangles.filter(t => t.faces === '0,1,0').flatMap(t => t.p);
  near(Math.max(...south.map(q => q[0])), 160, 'it ends where the land comes through');
  for (const [x, , z] of south) assert.ok(z === OCEAN || Math.abs(z - Math.max(8, x / 8)) < 1e-3, `${x}, ${z}`);
  // A shore between two vertices of the mesh, whose crossings are points of their own.
  near(sidesOf(x => x / 8, {'0,0': 8}, {step: 256}).areas['0,1,0'], climbing.areas['0,1,0']);
});

test('none stands between two regions, at the ocean\'s own level or over it, nor under water on both sides', () => {
  assert.deepEqual(Object.keys(sidesOf(() => 4, {'0,0': 10, '1,0': 10}).areas).sort(), ['-1,0,0', '0,-1,0', '0,1,0', '1,0,0'].filter(f => f !== '-1,0,0'), 'a neighbour at the same level');
  assert.ok(!('-1,0,0' in sidesOf(() => 4, {'0,0': 10, '1,0': 60}).areas), 'a higher neighbour, whose own tile has the pane');
  assert.ok(!('-1,0,0' in sidesOf(() => 4, {'0,0': 10, '1,0': 2}).areas), 'a lower one, over which this region\'s tile has it');
  for (const water of [OCEAN, OCEAN - 0.25, OCEAN + 0.25, 60]) assert.equal(sidesOf(() => 4, {'0,0': water}).pieces, 0, `water at ${water}`);
  assert.ok(isPit(19.7, OCEAN) && !isPit(19.8, OCEAN) && !isPit(undefined, OCEAN) && !isPit(4, null));
});

test('a parent\'s border passes several regions, each with its own water, and an edge of a hole has sides too', () => {
  const two = sidesOf(() => 4, {'5,7': 10, '6,7': 14, '5,8': OCEAN, '6,8': 10}, {x: 5, y: 7, side: 512, step: 512});
  near(two.areas['0,1,0'], 256 * 10 + 256 * 6, 'the south edge, one edge of the mesh');
  near(two.areas['1,0,0'], 256 * 10, 'the west edge, but for the region at the ocean\'s level');
  near(two.areas['-1,0,0'], 256 * 6 + 256 * 10);
  near(two.areas['0,-1,0'], 256 * 10);
});

test('drawn, a side goes on behind the ground it stands on, and its top and its ends stay', () => {
  const lapped = sidesOf(x => x / 8, {'0,0': 8}, {lap: SIDE_LAP}), bare = sidesOf(x => x / 8, {'0,0': 8});
  assert.deepEqual([Math.max(...lapped.heights), Math.min(...lapped.heights)], [OCEAN, 8 - SIDE_LAP]);
  assert.equal(lapped.pieces, bare.pieces);
  const ends = built => Math.max(...built.triangles.filter(t => t.faces === '0,1,0').flatMap(t => t.p).map(q => q[0]));
  near(ends(lapped), ends(bare));
});

const look = {tone: Array.from({length: 17}, (_, k) => k / 16), water: {fog: [0.1, 0.5, 0.7], thick: 2, light: [0.2, 0.3, 0.9]}};
const parsedOf = (regions, ocean = OCEAN) => ({ocean, void: 0, looks: [look], regions: new Map(regions.map(([x, y, water]) => [`${x},${y}`, {x, y, water}]))});

test('a grid without a pit at an open edge has nothing to build', () => {
  assert.equal(oceanSidesOf(parsedOf([[0, 0, OCEAN], [1, 0, 60]])), null);
  assert.equal(oceanSidesOf(parsedOf([[0, 0, 4]], null)), null, 'no ocean');
  assert.equal(oceanSidesOf(null), null);
  const ringed = [];
  for (let x = 0; x < 3; x++) for (let y = 0; y < 3; y++) ringed.push([x, y, x === 1 && y === 1 ? 4 : OCEAN]);
  assert.equal(hasOceanSides(parsedOf(ringed)), false, 'a pit with regions all round');
  const sides = oceanSidesOf(parsedOf([[3, 3, 4], [9, 9, OCEAN]]));
  assert.deepEqual([sides.ocean, sides.waterIn(3, 3), sides.waterIn(4, 3)], [OCEAN, 4, undefined]);
  assert.deepEqual([sides.holds(768, 768, 1024, 1024), sides.holds(0, 0, 2048, 2048), sides.holds(1024, 768, 1280, 1024)], [true, true, false]);
  assert.ok(deepColour(parsedOf([])).every(c => c > 0 && c < 1) && MAX_PATH === 4096);
});

test('the box of a tile over a pit goes up to the ocean, and no other', () => {
  assert.deepEqual(raiseBoxTop([0, 0, 5, 128, 0, 0, 0, 128, 0, 0, 0, 5], 20), [0, 0, 10, 128, 0, 0, 0, 128, 0, 0, 0, 10]);
  const high = [0, 0, 20, 128, 0, 0, 0, 128, 0, 0, 0, 5];
  assert.equal(raiseBoxTop(high, 20), high);
  const box = (x, y) => [x, y, 5, 128, 0, 0, 0, 128, 0, 0, 0, 5], plugin = wallBoxPlugin(-120, {top: OCEAN, holds: (x0, y0, x1, y1) => x0 < 1000 && x1 > 800 && y0 < 200 && y1 > 100});
  const root = {internal: {}, transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 768, 0, 0, 1], boundingVolume: {box: box(128, 128)}}, child = {internal: {}, boundingVolume: {box: box(-640, 128)}};
  plugin.preprocessNode(root, '', null);
  plugin.preprocessNode(child, '', root);
  assert.deepEqual([root.boundingVolume.box[2] + root.boundingVolume.box[11], child.boundingVolume.box[2] + child.boundingVolume.box[11], plugin.raised], [OCEAN, 10, 1]);
});

test('the side\'s shader is a pane\'s with the ocean\'s water: one ray, no tile, and the share of a pixel the ground leaves bare', () => {
  const text = fragmentShader('side'), pane = fragmentShader('pane');
  assert.ok(!text.includes('$' + '{') && !text.includes('`') && text.includes('#define PANE 1') && !text.includes('#define OCEAN 1'));
  for (const gone of ['u_propTex', 'u_bedTex', 'u_fieldTop', 'u_tile', 'traceBed', 'traceField', 'u_occ']) assert.ok(!new RegExp(`\\b${gone}\\b`).test(text.replaceAll(/\/\/.*$/gm, '')), gone);
  const samplers = text => [...text.matchAll(/^\s*uniform (?:highp )?sampler\w+ (\w+);/gm)].map(m => m[1]);
  assert.ok(samplers(text).length < samplers(pane).length && samplers(text).every(name => samplers(pane).includes(name)), 'no sampler of its own');
  assert.ok(text.includes('followRay(p, v, bentAt,') && text.includes('min(w_fresnel(-dot(v, face)), PANE_REFLECT_CAP)'));
  assert.ok(text.includes('else if (exitKind == X_TOP) return;') && !pane.includes('else if (exitKind == X_TOP) return;'), 'unbent, it does not show the sky through the ocean\'s surface');
  assert.ok(text.includes('if (bare) fragColor.rgb = clamp(sceneSeen.rgb') && !pane.includes('if (bare)'));
});
