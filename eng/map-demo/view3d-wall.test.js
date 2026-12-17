import assert from 'node:assert/strict';
import test from 'node:test';
import {DEPTH_STEP, MAX_FADE_DEPTH, OLD_FLOOR, TRANSMITTANCE_LIMIT, borderLoops, buildWalls, fadeDepth, lowerBoxBottom, wallBottom, wallBoxPlugin} from './view3d-wall.js';
import {FALLOFF} from './view3d-water.js';
import {FORMAT, SKY_COLUMNS, SKY_ROWS, decodeWater, parseLookFile} from './view3d-aerial.js';

const near = (actual, expected, tolerance = 1e-9, message) => assert.ok(Math.abs(actual - expected) <= tolerance, message ?? `${actual} is not ${expected}`);

// A terrain mesh as the glTF tile has it (y up: (east, up, -north)): `cells` is a list of [i, j] unit squares of `step` metres, each two triangles
// counter-clockwise seen from above (east, north); heights are `height(i, j)` at the grid points, which are shared between squares.
function terrain(cells, height, step = 64) {
  const ids = new Map(), positions = [], uvs = [], indices = [];
  const point = (i, j) => {
    const key = `${i},${j}`;
    if (!ids.has(key)) { ids.set(key, ids.size); positions.push(i * step, height(i, j), -j * step); uvs.push(i / 4, 1 - j / 4); }
    return ids.get(key);
  };
  for (const [i, j] of cells) {
    const a = point(i, j), b = point(i + 1, j), c = point(i + 1, j + 1), d = point(i, j + 1);
    indices.push(a, b, c, a, c, d);
  }
  return {positions: Float32Array.from(positions), uvs: Float32Array.from(uvs), indices: Uint32Array.from(indices), ids};
}
const square = n => { const cells = []; for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) cells.push([i, j]); return cells; };

// The faces of the walls: each triangle's centre, its unit normal and its area.
function faces(walls) {
  const p = walls.positions, out = [];
  for (let t = 0; t < walls.indices.length; t += 3) {
    const [a, b, c] = [0, 1, 2].map(k => walls.indices[t + k] * 3);
    const u = [0, 1, 2].map(k => p[b + k] - p[a + k]), v = [0, 1, 2].map(k => p[c + k] - p[a + k]);
    const n = [u[1] * v[2] - u[2] * v[1], u[2] * v[0] - u[0] * v[2], u[0] * v[1] - u[1] * v[0]];
    const area = Math.hypot(...n) / 2;
    out.push({centre: [0, 1, 2].map(k => (p[a + k] + p[b + k] + p[c + k]) / 3), normal: n.map(x => x / (2 * area || 1)), area});
  }
  return out;
}

test('the fade depth is the depth at which the straight-down transmittance is below 1/255, rounded up to 10 m', () => {
  assert.equal(FALLOFF, 0.98);
  assert.equal(DEPTH_STEP, 10);
  // The development grid's default look: thick 3200 is kd 2 (decodeWater: 2 ** (thick / 128 - 24)), l = ln(255) / (ln(1/0.98) * 2) = 137.1 m.
  const kd = decodeWater({fog: [0, 0, 0], thick: 3200, reflect: new Array(9).fill(0), lean: [0, 0], sun: [0, 0], glint: new Array(7).fill(0)}).thick;
  assert.equal(kd, 2);
  near(Math.log(TRANSMITTANCE_LIMIT) / (Math.log(FALLOFF) * kd), 137.1, 0.05);
  assert.equal(fadeDepth(kd), 140);
  // Other looks: kd 1 is 274.3 m, 4 is 68.6 m, 0.5 is 548.6 m; a depth exactly on a multiple of 10 stays.
  assert.equal(fadeDepth(1), 280);
  assert.equal(fadeDepth(4), 70);
  assert.equal(fadeDepth(0.5), 550);
  assert.equal(fadeDepth(Math.log(TRANSMITTANCE_LIMIT) / (Math.log(FALLOFF) * 100)), 100);
  // At the rule's depth the transmittance is below the limit and ten metres less it is not.
  for (const k of [0.3, 0.8, 2, 7, 33]) {
    const d = fadeDepth(k);
    assert.ok(Math.pow(FALLOFF, d * k) < TRANSMITTANCE_LIMIT, `kd ${k}: ${d} m`);
    assert.ok(d === MAX_FADE_DEPTH || Math.pow(FALLOFF, (d - DEPTH_STEP) * k) >= TRANSMITTANCE_LIMIT, `kd ${k}: ${d - DEPTH_STEP} m is not enough`);
  }
  // A water that absorbs nothing gets the page's own cap.
  assert.equal(fadeDepth(0), MAX_FADE_DEPTH);
  assert.equal(fadeDepth(NaN), MAX_FADE_DEPTH);
  assert.equal(fadeDepth(2 ** -24), MAX_FADE_DEPTH);
});

test('the bottom is the ocean height less the fade depth of the grid default look, and the old floor with no water look or no ocean', () => {
  const water = thick => ({thick: 2 ** (thick / 128 - 24)});
  const parsed = {looks: [{water: water(2000)}, {water: water(3200)}], void: 1, ocean: 20};
  assert.equal(wallBottom(parsed), -120, 'the development grid: 20 m ocean, 140 m fade depth');
  assert.equal(wallBottom({...parsed, ocean: -5.5}), -145.5);
  assert.equal(wallBottom({...parsed, void: 0}), 20 - fadeDepth(2 ** (2000 / 128 - 24)));
  assert.equal(wallBottom({...parsed, ocean: null}), OLD_FLOOR, 'no ocean height');
  assert.equal(wallBottom({...parsed, looks: [{water: null}, {water: null}]}), OLD_FLOOR, 'a look file with no water values (schema 2)');
  assert.equal(wallBottom(null), OLD_FLOOR, 'no look file');
  assert.equal(wallBottom({looks: [{water: water(3200)}], void: 0}), OLD_FLOOR, 'an undefined ocean height');
  assert.equal(OLD_FLOOR, 0);
});

test('the grid default look of a parsed look file is the one that sets the bottom', () => {
  const water = {fog: [100, 200, 300], thick: 3200, reflect: new Array(9).fill(1), lean: [1, 1], sun: [10, 20], glint: new Array(7).fill(1)};
  const look = {ext: [1, 2, 3], scatter: new Array(27).fill(1), reach: 100, light: [10, 20], tone: new Array(17).fill(1), hdr: 256, water};
  const file = {format: FORMAT, version: 3, void: 0, sky: new Array(3 * SKY_ROWS * SKY_COLUMNS).fill(1), looks: [look], regions: []};
  assert.equal(wallBottom(parseLookFile(file, {ocean: 20})), -120);
  const shallow = {...look, water: {...water, thick: 2000}};
  const two = parseLookFile({...file, looks: [shallow, look], void: 1}, {ocean: 20});
  assert.equal(wallBottom(two), -120, 'the void look (the grid default) decides, not the first');
  assert.notEqual(wallBottom({...two, void: 0}), -120);
});

test('the border of a region tile is its edge, in order, counter-clockwise outside, one closed loop', () => {
  const mesh = terrain(square(2), () => 10);
  const loops = borderLoops(mesh.indices);
  assert.equal(loops.length, 1);
  assert.equal(loops[0].length, 8, 'a 3 by 3 grid has 8 border points');
  // Each step runs along the edge to a neighbouring point, and the loop closes.
  const at = id => { for (const [key, value] of mesh.ids) if (value === id) return key.split(',').map(Number); };
  for (let k = 0; k < 8; k++) {
    const [a, b] = [at(loops[0][k]), at(loops[0][(k + 1) % 8])];
    assert.equal(Math.abs(a[0] - b[0]) + Math.abs(a[1] - b[1]), 1, `${a} to ${b}`);
  }
  assert.ok(!loops[0].includes(mesh.ids.get('1,1')), 'the middle point is not on the border');
  // The same mesh gives the same loop, and an index order shuffled by triangle gives the same set of edges.
  assert.deepEqual(borderLoops(mesh.indices), loops);
  const shuffled = [];
  for (const t of [3, 0, 7, 1, 6, 2, 5, 4]) shuffled.push(...mesh.indices.slice(t * 3, t * 3 + 3));
  assert.deepEqual([...borderLoops(Uint16Array.from(shuffled))[0]].sort(), [...loops[0]].sort());
  assert.deepEqual(borderLoops(Uint16Array.of()), []);
  assert.deepEqual(borderLoops(Uint16Array.of(0, 0, 1)), [], 'a degenerate triangle has no border');
});

test('a region tile: walls close the border to the bottom, outward, with the terrain\'s own UVs, one pair of vertices per border point', () => {
  const heights = {'0,0': 12, '1,0': 14, '2,0': 11, '0,1': 20, '1,1': 25, '2,1': 22, '0,2': 5, '1,2': 6, '2,2': 8};
  const mesh = terrain(square(2), (i, j) => heights[`${i},${j}`]);
  const walls = buildWalls({positions: mesh.positions, uvs: mesh.uvs, indices: mesh.indices, bottom: -120});
  assert.equal(walls.loops, 1);
  assert.equal(walls.columns, 8);
  assert.equal(walls.crossings, 0);
  assert.equal(walls.depths.length, 16, 'a top and a bottom vertex for each of the 8 border points');
  assert.equal(walls.indices.length, 8 * 6, 'two triangles for each of the 8 border edges');
  assert.ok(walls.indices instanceof Uint16Array);
  // Every vertex is a terrain border vertex at its own height (depth 0) or the point under it at the bottom (depth: the drop).
  const border = new Set(borderLoops(mesh.indices)[0]);
  const tops = new Map();
  for (let v = 0; v < 16; v++) {
    const [x, y, z] = [0, 1, 2].map(k => walls.positions[3 * v + k]);
    const own = [...border].find(id => mesh.positions[3 * id] === x && mesh.positions[3 * id + 2] === z);
    assert.notEqual(own, undefined, `vertex ${v} is under a border vertex`);
    assert.deepEqual([walls.uvs[2 * v], walls.uvs[2 * v + 1]], [mesh.uvs[2 * own], mesh.uvs[2 * own + 1]], 'the UV is the border vertex\'s own');
    if (walls.depths[v] === 0) { assert.equal(y, mesh.positions[3 * own + 1]); tops.set(own, true); }
    else { assert.equal(y, -120); near(walls.depths[v], mesh.positions[3 * own + 1] + 120, 1e-4); }
  }
  assert.equal(tops.size, 8);
  // Outward and single-sided: each face's normal points away from the tile's middle, horizontally.
  for (const f of faces(walls)) {
    assert.ok(f.area > 0);
    near(f.normal[1], 0, 1e-6);
    const outward = (f.centre[0] - 64) * f.normal[0] + (f.centre[2] + 64) * f.normal[2];
    assert.ok(outward > 0, `a wall at ${f.centre} faces inward`);
  }
  // Closed at the corners: every column is in the two walls that meet there (4 triangles' vertices at a corner... each index count even), and no bottom hangs
  // above the rule: nothing is lower or higher than the bottom and the terrain.
  const use = new Map();
  for (const index of walls.indices) use.set(index, (use.get(index) ?? 0) + 1);
  for (const [index, count] of use) assert.ok(count >= 2, `vertex ${index} is used by ${count} triangles`);
  assert.equal(Math.min(...walls.positions.filter((_, k) => k % 3 === 1)), -120);
});

test('a corner of a region tile: the two walls share the corner column, so the wall closes there with no gap or overlap', () => {
  const mesh = terrain(square(1), (i, j) => 30 + 5 * i - 2 * j);
  const walls = buildWalls({positions: mesh.positions, uvs: mesh.uvs, indices: mesh.indices, bottom: 0});
  assert.equal(walls.columns, 4);
  assert.equal(walls.depths.length, 8, 'four corners, each a top and a bottom shared by its two walls');
  assert.equal(walls.indices.length, 4 * 6);
  // The east wall meets the north wall at the corner (64, 64 north): the same two vertex indices serve both.
  const corner = [];
  for (let v = 0; v < 8; v++) if (walls.positions[3 * v] === 64 && walls.positions[3 * v + 2] === -64) corner.push(v);
  assert.equal(corner.length, 2);
  let walls_using = 0;
  for (let t = 0; t < walls.indices.length; t += 3) if (walls.indices.slice(t, t + 3).some(index => corner.includes(index))) walls_using++;
  assert.ok(walls_using >= 3 && walls_using <= 4, `triangles at the corner: ${walls_using}`);
  const area = faces(walls).reduce((sum, f) => sum + f.area, 0);
  // The four walls of a 64 m square under a sloping top: trapezoids of height (top - 0) over 64 m, the mean of their end heights.
  const top = (i, j) => 30 + 5 * i - 2 * j;
  const expected = [[0, 0, 1, 0], [1, 0, 1, 1], [1, 1, 0, 1], [0, 1, 0, 0]].reduce((sum, [a, b, c, d]) => sum + 64 * (top(a, b) + top(c, d)) / 2, 0);
  near(area, expected, 1e-2);
});

test('a parent tile: the walls close the tile\'s border and the border of a hole where a region is missing, facing out of the land', () => {
  // A 2 by 2 parent of 64 m cells with the south-east cell missing (it spans east 64 to 128, north 0 to 64): an L of three cells.
  const mesh = terrain([[0, 0], [0, 1], [1, 1]], () => 40);
  const loops = borderLoops(mesh.indices);
  assert.equal(loops.length, 1, 'the L is one loop');
  assert.equal(loops[0].length, 8);
  const walls = buildWalls({positions: mesh.positions, uvs: mesh.uvs, indices: mesh.indices, bottom: -120});
  assert.equal(walls.columns, 8);
  assert.equal(walls.indices.length, 8 * 6);
  const hole = [96, -32]; // the missing cell's middle (east, -north)
  let inner = 0;
  for (const f of faces(walls)) {
    near(f.normal[1], 0, 1e-6);
    const [x, , z] = f.centre, north = -z;
    const onHole = (Math.abs(x - 64) < 1e-3 && north > 0 && north < 64) || (Math.abs(north - 64) < 1e-3 && x > 64);
    const towardHole = (hole[0] - x) * f.normal[0] + (hole[1] - z) * f.normal[2];
    if (onHole) { inner++; assert.ok(towardHole > 0, `the wall at ${x}, ${north} faces the hole`); }
  }
  assert.equal(inner, 4, 'the hole\'s two sides, two triangles each');
});

test('a hole\'s walls face into the hole and the tile\'s edge faces out (checked by the signed area of the loop)', () => {
  // A 3 by 3 tile with the middle cell missing: two loops, the outer counter-clockwise, the hole's clockwise seen from above.
  const cells = square(3).filter(([i, j]) => !(i === 1 && j === 1));
  const mesh = terrain(cells, () => 30);
  const loops = borderLoops(mesh.indices);
  assert.equal(loops.length, 2);
  const area = loop => {
    let a = 0;
    for (let k = 0; k < loop.length; k++) {
      const p = loop[k], q = loop[(k + 1) % loop.length];
      a += mesh.positions[3 * p] * -mesh.positions[3 * q + 2] - mesh.positions[3 * q] * -mesh.positions[3 * p + 2];
    }
    return a / 2;
  };
  const signed = loops.map(area).sort((a, b) => a - b);
  assert.ok(signed[0] < 0 && signed[1] > 0, `signed areas ${signed}`);
  near(Math.abs(signed[0]), 64 * 64, 1e-3);
  near(signed[1], 192 * 192, 1e-3);
  const walls = buildWalls({positions: mesh.positions, uvs: mesh.uvs, indices: mesh.indices, bottom: 0});
  assert.equal(walls.loops, 2);
  // A face on the outer edge faces away from the middle (96, -96); a face of the hole faces toward it.
  for (const f of faces(walls)) {
    const [x, , z] = f.centre;
    const away = (x - 96) * f.normal[0] + (z + 96) * f.normal[2];
    const inHole = x > 64 - 1e-3 && x < 128 + 1e-3 && z < -64 + 1e-3 && z > -128 - 1e-3;
    assert.ok(inHole ? away < 0 : away > 0, `the wall at ${x}, ${-z}: ${away}`);
  }
});

test('an edge below the bottom has no wall; where an edge crosses the bottom the wall is a triangle that ends there', () => {
  // A one-cell tile whose west edge is below the bottom (-150 m) and whose east edge is above it.
  const bottom = -120;
  const heights = {'0,0': -150, '0,1': -150, '1,0': 10, '1,1': 10};
  const flat = terrain(square(1), (i, j) => heights[`${i},${j}`]);
  const walls = buildWalls({positions: flat.positions, uvs: flat.uvs, indices: flat.indices, bottom});
  assert.equal(walls.columns, 2, 'only the east edge\'s two points have columns');
  assert.equal(walls.crossings, 2, 'the south and north edges cross the bottom');
  assert.equal(walls.indices.length, 2 * 3 + 3 + 3);
  for (let v = 0; v < walls.depths.length; v++) assert.ok(walls.positions[3 * v + 1] >= bottom, `vertex ${v} is below the rule`);
  assert.ok(faces(walls).every(f => f.area > 0));
  // The south edge runs from (0, -150) to (64, 10) (west to east); it crosses -120 at 30/160 of the way: x = 12, and the crossing's UV is interpolated.
  const crossing = [...Array(walls.depths.length).keys()].filter(v => walls.depths[v] === 0 && walls.positions[3 * v + 1] === bottom);
  assert.equal(crossing.length, 2);
  for (const v of crossing) near(walls.positions[3 * v], 12, 1e-4);
  const u = crossing.map(v => walls.uvs[2 * v]).sort();
  near(u[0], 0.25 * 12 / 64, 1e-6);
  // Everything below the bottom: no wall at all.
  const deep = terrain(square(2), () => -300);
  const none = buildWalls({positions: deep.positions, uvs: deep.uvs, indices: deep.indices, bottom});
  assert.equal(none.indices.length, 0);
  assert.equal(none.depths.length, 0);
  assert.equal(none.loops, 1);
  // The edge exactly at the bottom has no wall either (zero height).
  const level = terrain(square(1), () => bottom);
  assert.equal(buildWalls({positions: level.positions, uvs: level.uvs, indices: level.indices, bottom}).indices.length, 0);
});

test('with no look the bottom is the old floor of 0 m: an edge above 0 m hangs to 0, a lower edge has no wall', () => {
  const bottom = wallBottom(null);
  assert.equal(bottom, 0);
  const mesh = terrain(square(1), (i, j) => [[8, 0], [-3, 2]][j][i]);
  const walls = buildWalls({positions: mesh.positions, uvs: mesh.uvs, indices: mesh.indices, bottom});
  for (let v = 0; v < walls.depths.length; v++) assert.ok(walls.positions[3 * v + 1] >= 0);
  assert.ok(walls.depths.every(d => d >= 0));
  assert.ok(walls.crossings >= 1);
});

test('the wall of a mesh with more than 65535 vertices uses 32-bit indices', () => {
  // A long thin strip of 40000 cells: 80002 border points, each a top and a bottom.
  const cells = []; for (let i = 0; i < 40000; i++) cells.push([i, 0]);
  const mesh = terrain(cells, () => 10, 1);
  const walls = buildWalls({positions: mesh.positions, uvs: mesh.uvs, indices: mesh.indices, bottom: 0});
  assert.equal(walls.depths.length, 2 * 80002);
  assert.ok(walls.indices instanceof Uint32Array);
});

// Whether a point (grid metres, z up) lies in an oriented box, by its coordinates along each half-axis.
const inBox = (box, point) => [3, 6, 9].every(k => {
  const axis = box.slice(k, k + 3), length2 = axis.reduce((sum, c) => sum + c * c, 0);
  return Math.abs(axis.reduce((sum, c, i) => sum + c * (point[i] - box[i]), 0)) <= length2 + 1e-9;
});

test('a tile\'s box reaches down to the walls\' bottom, so a coastal tile is not culled while its walls are in view', () => {
  // A region tile's box as the server writes it once it ships no skirts: from the surface, about 20 m, to the tallest structure, 30 m.
  const region = [128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5];
  const wallPoint = [0, 128, -60]; // on the region's west wall, under the ocean, seen from over the void
  assert.ok(!inBox(region, wallPoint), 'the server\'s box leaves the wall out');
  const lowered = lowerBoxBottom(region, -120);
  assert.deepEqual(lowered, [128, 128, -45, 128, 0, 0, 0, 128, 0, 0, 0, 75]);
  assert.ok(inBox(lowered, wallPoint) && inBox(lowered, [128, 128, 30]) && !inBox(lowered, [128, 128, 30.5]) && !inBox(lowered, [128, 128, -120.5]));
  assert.deepEqual(region, [128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5], 'the input is not changed');
  // Already low enough, tilted, or not a box: as it was.
  const low = [128, 128, -50, 128, 0, 0, 0, 128, 0, 0, 0, 80];
  assert.equal(lowerBoxBottom(low, -120), low);
  const tilted = [128, 128, 25, 128, 0, 10, 0, 128, 0, 0, 0, 5];
  assert.equal(lowerBoxBottom(tilted, -120), tilted);
  assert.equal(lowerBoxBottom([1, 2, 3], -120).length, 3);
  // A negative z half-axis is the same box.
  assert.deepEqual(lowerBoxBottom([0, 0, 25, 1, 0, 0, 0, 1, 0, 0, 0, -5], 0), [0, 0, 15, 1, 0, 0, 0, 1, 0, 0, 0, 15]);
});

test('the box plugin lowers every node and content box as the renderer reads it, under a translation too, and leaves a rotated node alone', () => {
  const plugin = wallBoxPlugin(-120);
  const node = (box, extra = {}) => ({boundingVolume: {box: [...box]}, internal: {}, ...extra});
  const root = node([512, 512, 25, 512, 0, 0, 0, 512, 0, 0, 0, 5]);
  plugin.preprocessNode(root, '', null);
  assert.deepEqual(root.boundingVolume.box, [512, 512, -45, 512, 0, 0, 0, 512, 0, 0, 0, 75]);
  // A child with a content box, under a translation of 100 m up: its local bottom is -220.
  const lifted = node([128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5], {transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 5, 6, 100, 1],
    content: {uri: 'x.glb', boundingVolume: {box: [128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5]}}});
  plugin.preprocessNode(lifted, '', root);
  assert.deepEqual(lifted.boundingVolume.box, [128, 128, -95, 128, 0, 0, 0, 128, 0, 0, 0, 125]);
  assert.deepEqual(lifted.content.boundingVolume.box, [128, 128, -95, 128, 0, 0, 0, 128, 0, 0, 0, 125]);
  // A rotated node, and everything under it, keeps its box.
  const turned = node([128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5], {transform: [0, 1, 0, 0, -1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]});
  plugin.preprocessNode(turned, '', root);
  const under = node([128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5]);
  plugin.preprocessNode(under, '', turned);
  assert.deepEqual([turned.boundingVolume.box[2], under.boundingVolume.box[2]], [25, 25]);
  // A node with a sphere has nothing to lower.
  plugin.preprocessNode({boundingVolume: {sphere: [0, 0, 0, 10]}, internal: {}}, '', root);
  assert.equal(plugin.lowered, 3);
  // With no look the bottom is the old floor: a box from 20 m reaches 0 m.
  const flat = node([128, 128, 25, 128, 0, 0, 0, 128, 0, 0, 0, 5]);
  wallBoxPlugin(OLD_FLOOR).preprocessNode(flat, '', null);
  assert.deepEqual(flat.boundingVolume.box, [128, 128, 15, 128, 0, 0, 0, 128, 0, 0, 0, 15]);
});
