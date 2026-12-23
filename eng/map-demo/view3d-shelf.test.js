import assert from 'node:assert/strict';
import test from 'node:test';
import {LEVEL_STEP, LOOK_METRES, MIRROR_DEPTH, SHELF_EASE, SHELF_METRES, SHELF_ROWS, SHELF_SLOPE, buildShelf, hasCoast, level, lookShare, oceanLooks, pastEdge, shelfFall, shelfPlugin, shelfShare, shelfTop,
  shownShelves} from './view3d-shelf.js';
import {borderLoops} from './view3d-wall.js';
import {DEPTH_RANGE, IOR, bedLimit, bedRay, followWater, outside, refract, traceBed} from './view3d-water.js';
import {fragmentShader} from './view3d-water-glsl.js';

const near = (actual, expected, tolerance = 1e-9, message) => assert.ok(Math.abs(actual - expected) <= tolerance, message ?? `${actual} is not ${expected}`);
const OCEAN = 20;
const regions = list => new Map(list.map(([x, y, water = OCEAN]) => [`${x},${y}`, {x, y, water}]));

// A terrain mesh as the glTF tile has it (y up: (east, up, -north)): `n` x `n` squares of `step` metres with heights `height(east, north)`; squares for which
// `hole(i, j)` holds are left out.
function terrain(n, step, height, hole = () => false) {
  const positions = [], uvs = [], indices = [], side = n * step, id = (i, j) => j * (n + 1) + i;
  for (let j = 0; j <= n; j++) for (let i = 0; i <= n; i++) { positions.push(i * step, height(i * step, j * step), -j * step); uvs.push(i * step / side, 1 - j * step / side); }
  for (let j = 0; j < n; j++) for (let i = 0; i < n; i++) if (!hole(i, j)) indices.push(id(i, j), id(i + 1, j), id(i + 1, j + 1), id(i, j), id(i + 1, j + 1), id(i, j + 1));
  return {positions: Float32Array.from(positions), uvs: Float32Array.from(uvs), loops: borderLoops(indices)};
}
const shelfOf = (mesh, corner, map, bottom = -120) => buildShelf({...mesh, corner, regions: map, ocean: OCEAN, bottom});
/** The shelf's vertices as {e, n, z, u, v, share}, and the height of its topmost sheet over a point (null off it). */
const vertices = shelf => Array.from({length: shelf.positions.length / 3}, (_, i) => ({e: shelf.positions[3 * i], n: -shelf.positions[3 * i + 2], z: shelf.positions[3 * i + 1],
  u: shelf.uvs[2 * i], v: shelf.uvs[2 * i + 1], share: shelf.colours[3 * i] / 255}));
function over(shelf, e, n) {
  const vs = vertices(shelf);
  let best = null;
  for (let t = 0; t < shelf.indices.length; t += 3) {
    const [a, b, c] = [0, 1, 2].map(k => vs[shelf.indices[t + k]]), area = (b.e - a.e) * (c.n - a.n) - (b.n - a.n) * (c.e - a.e);
    if (Math.abs(area) < 1e-9) continue;
    const wa = ((b.e - e) * (c.n - n) - (b.n - n) * (c.e - e)) / area, wb = ((c.e - e) * (a.n - n) - (c.n - n) * (a.e - e)) / area, wc = 1 - wa - wb;
    if (Math.min(wa, wb, wc) < -1e-6) continue;
    const z = wa * a.z + wb * b.z + wc * c.z;
    if (best === null || z > best) best = z;
  }
  return best;
}

test('the shelf goes on level from the edge, never steeper than the shallowest bent ray, and its colour is gone where it ends', () => {
  near(shelfFall(0), 0);
  near(shelfFall(SHELF_EASE), SHELF_SLOPE * SHELF_EASE / 2);
  near(shelfFall(SHELF_METRES), SHELF_SLOPE * (SHELF_METRES - SHELF_EASE / 2));
  const shallowest = -refract([Math.sqrt(1 - 1e-6), 0, -1e-3], [0, 0, 1])[2]; // the descent of a ray that came in along the water
  let steepest = 0;
  for (let d = 0; d < 2 * SHELF_METRES; d += 0.25) {
    const slope = (shelfFall(d + 0.25) - shelfFall(d)) / 0.25;
    assert.ok(slope >= 0);
    steepest = Math.max(steepest, slope);
  }
  assert.ok(steepest <= SHELF_SLOPE + 1e-9 && steepest < shallowest / Math.sqrt(1 - shallowest * shallowest), 'every descending ray meets the floor');
  assert.deepEqual([shelfShare(0), shelfShare(SHELF_METRES / 2), shelfShare(SHELF_METRES), shelfShare(900)], [1, 0.5, 0, 0]);
  assert.equal(SHELF_ROWS.at(-1), SHELF_METRES);
  // A dry edge's floor lies as far under the ocean as its ground stands over it, so the floor is whole across a shoreline.
  assert.deepEqual([shelfTop(12, OCEAN), shelfTop(20, OCEAN), shelfTop(25, OCEAN)], [12, 20, 15]);
});

test('a level region gets a shelf along its coasts and round its corners, mirrored in its own picture', () => {
  const mesh = terrain(4, 64, () => 12), alone = shelfOf(mesh, [1000 * 256, 1000 * 256], regions([[1000, 1000]]));
  assert.deepEqual([alone.strips, alone.fans], [16, 4], 'four sides of four pieces, a quarter circle at each corner');
  // Every triangle faces up, and no vertex lies over the region.
  const vs = vertices(alone);
  for (let t = 0; t < alone.indices.length; t += 3) {
    const [a, b, c] = [0, 1, 2].map(k => vs[alone.indices[t + k]]);
    assert.ok((b.e - a.e) * (c.n - a.n) - (b.n - a.n) * (c.e - a.e) >= -1e-3, 'counter-clockwise from above');
  }
  assert.ok(vs.every(v => !(v.e > 0.01 && v.e < 255.99 && v.n > 0.01 && v.n < 255.99)));
  for (const v of vs) {
    const d = Math.hypot(Math.max(-v.e, v.e - 256, 0), Math.max(-v.n, v.n - 256, 0));
    near(v.z, 12 - shelfFall(d), 1e-3);
    near(v.share, shelfShare(d), 0.003);
    // The picture at the point mirrored at the edge: inside the tile.
    const {fold} = outside([v.e, v.n], {x0: 0, y0: 0, size: 256});
    near(v.u * 256, fold[0], 1e-2);
    near((1 - v.v) * 256, fold[1], 1e-2);
  }
  // Between the rows it is within a hand of the arithmetic the region's own shader traces.
  for (const [e, n] of [[-3, 100], [-13, 40.5], [120, 270], [262, 262], [-30, -9]]) {
    const d = Math.hypot(Math.max(-e, e - 256, 0), Math.max(-n, n - 256, 0));
    near(over(alone, e, n), 12 - shelfFall(d), 0.15, `(${e}, ${n})`);
  }
  assert.equal(over(alone, -70, 100), null);
});

test('no shelf toward a region, none at a region of another level, and none without an ocean or a place on the grid', () => {
  const mesh = terrain(1, 256, () => 12), at = [1000 * 256, 1000 * 256];
  const beside = shelfOf(mesh, at, regions([[1000, 1000], [1001, 1000, 40]]));
  assert.equal(beside.strips, 3, 'the side toward the neighbour, whatever its level, is not a coast');
  assert.ok(vertices(beside).every(v => v.e <= 256.01 || v.n < 0.01 || v.n > 255.99));
  // The column's own tile, a pit's, and the steps the server leaves without a pane.
  for (const [water, strips] of [[40, 0], [10, 0], [OCEAN + 2 * LEVEL_STEP, 0], [OCEAN - LEVEL_STEP, 4], [OCEAN + LEVEL_STEP, 4]]) {
    assert.equal(shelfOf(mesh, at, regions([[1000, 1000, water]]))?.strips ?? 0, strips, `water at ${water}`);
    assert.equal(level({water}, OCEAN), strips > 0);
  }
  assert.equal(level(undefined, OCEAN), false);
  assert.equal(buildShelf({...mesh, corner: at, regions: regions([[1000, 1000]]), ocean: null, bottom: 0}), null);
  assert.equal(shelfOf(mesh, null, regions([[1000, 1000]])), null);
});

test('coasts of two depths meet in a slope, an inner corner has no quarter circle, and a hole in a parent is a coast', () => {
  const map = regions([[1000, 1000], [1001, 1000]]), both = [shelfOf(terrain(1, 256, () => 12), [256000, 256000], map), shelfOf(terrain(1, 256, () => 4), [256256, 256000], map)];
  // Off the line between them (north of both, x = 256 in the first's frame) the shallow one's floor slopes down over the deep one's.
  const floor = e => Math.max(over(both[0], e, 266) ?? -Infinity, over(both[1], e - 256, 266) ?? -Infinity);
  let last = floor(240), biggest = 0;
  for (let e = 241; e < 320; e++) { const now = floor(e); biggest = Math.max(biggest, last - now); last = now; }
  assert.ok(biggest < 0.6 && last < floor(240) - 7, `a slope from one to the other, not a step (${biggest})`);
  // An L of three regions: at the inner corner the fourth cell is empty and its two sides are coasts, with no quarter circle over a region.
  const ell = regions([[0, 0], [1, 0], [0, 1]]), parent = shelfOf(terrain(8, 64, () => 12, (i, j) => i >= 4 && j >= 4), [0, 0], ell);
  for (const v of vertices(parent)) assert.ok(!ell.has(`${Math.floor((v.e + (v.e < 1 ? -0.01 : 0)) / 256)},${Math.floor((v.n + (v.n < 1 ? -0.01 : 0)) / 256)}`) || [v.e, v.n].some(c => Math.abs(c - 256 * Math.round(c / 256)) < 0.01),
    `(${v.e}, ${v.n}) lies over a region`);
  near(over(parent, 300, 300), 12 - shelfFall(44), 0.2, 'in the empty cell, the nearer side\'s floor');
});

test('the shoreline of a climbing edge is a corner of the floor, and nothing hangs under the walls\' bottom', () => {
  const beach = shelfOf(terrain(1, 256, (e, n) => 12 + n / 16), [0, 0], regions([[0, 0]]));
  assert.ok(vertices(beach).some(v => Math.abs(v.n - 128) < 1e-3 && Math.abs(v.z - OCEAN) < 1e-3), 'a vertex where the edge crosses the ocean');
  near(over(beach, -0.01, 64), 16, 0.01);
  near(over(beach, -0.01, 192), 16, 0.01);
  const deep = shelfOf(terrain(1, 256, () => -110), [0, 0], regions([[0, 0]]), -120);
  assert.ok(vertices(deep).every(v => v.z >= -120));
});

test('a node learns its corner and whether a shelf stands at it, and its box stays as it is', () => {
  const map = regions([[1000, 1000], [1001, 1000], [1004, 1000, 40]]), plugin = shelfPlugin({regions: map, ocean: OCEAN});
  const node = (x, y, size) => ({transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, 0, 1], boundingVolume: {box: [size / 2, size / 2, 10, size / 2, 0, 0, 0, size / 2, 0, 0, 0, 10]}, internal: {}});
  const root = node(256000, 256000, 2048), leaf = node(256, 0, 256), column = node(1024, 0, 256), before = JSON.stringify(root.boundingVolume);
  plugin.preprocessNode(root, '', null);
  plugin.preprocessNode(leaf, '', root);
  plugin.preprocessNode(column, '', root);
  assert.deepEqual([leaf.internal.anaxCorner, leaf.internal.anaxCoast], [[256256, 256000], true]);
  assert.deepEqual([root.internal.anaxCoast, column.internal.anaxCoast], [true, false]);
  assert.equal(JSON.stringify(root.boundingVolume), before);
  const turned = node(0, 0, 256);
  turned.transform[0] = 0.5;
  plugin.preprocessNode(turned, '', root);
  assert.deepEqual([turned.internal.anaxCorner, turned.internal.anaxCoast], [null, false], 'a scaled node has no place on the grid');
  // A region with a neighbour on every side has no coast.
  const inner = regions([[1, 1], [0, 1], [2, 1], [1, 0], [1, 2]]), box = [128, 128, 10, 128, 0, 0, 0, 128, 0, 0, 0, 10];
  assert.deepEqual([hasCoast(box, [256, 256], inner, OCEAN), hasCoast(box, [0, 256], inner, OCEAN)], [false, true]);
});

test('one shelf a coast: the tiles in force, else the finest loaded that makes up all of a tile\'s coasts', () => {
  // A parent of four leaves, three of them with a coast, under a root.
  const tile = (name, coast, children = []) => { const t = {name, children, internal: {anaxCoast: coast}}; for (const c of children) c.parent = t; return t; };
  const [a, b, c, inland] = [tile('a', true), tile('b', true), tile('c', true), tile('inland', false)], parent = tile('parent', true, [a, b, c, inland]), other = tile('other', true), root = tile('root', true, [parent, other]);
  const names = (loaded, active) => [...shownShelves(new Map(loaded.map(t => [t, {}])), new Set(active))].map(t => t.name).sort();
  assert.deepEqual(names([root, parent, a, b, c, other], [a, b, c, inland, other]), ['a', 'b', 'c', 'other']);
  assert.deepEqual(names([root, parent, a, b, c, other], [parent, other]), ['other', 'parent']);
  // Out of view but held: the leaves if all are, else their parent; never both.
  assert.deepEqual(names([parent, a, b, c], []), ['a', 'b', 'c']);
  assert.deepEqual(names([parent, a, b], []), ['parent']);
  assert.deepEqual(names([a, b], []), ['a', 'b']);
  // One leaf in force: its parent is over it, so the others are drawn as they are.
  assert.deepEqual(names([parent, a, b, c], [a]), ['a', 'b', 'c']);
  assert.deepEqual(names([], [a]), []);
});

// The pane rule on the page (the server draws the panes: TileMeshPaneTests): what a ray finds where it leaves its tile.
test('past the edge: one sea at one level, an open face over a lower one, nothing between equal levels or under both waters', () => {
  const at = (top, water, region, z, facing = 0.9) => pastEdge({top, across: {water, region}, z, facing, ior: IOR});
  assert.equal(at(20, OCEAN, false, 15), 'shelf');
  assert.equal(at(20 + LEVEL_STEP, OCEAN, false, 15), 'shelf', 'within the threshold');
  assert.equal(at(20 - LEVEL_STEP, OCEAN, false, 15), 'shelf');
  // The region over the ocean (a column): through its face over the ocean's level, mirrored beyond the critical angle; below it both sides are water.
  assert.equal(at(40, OCEAN, false, 30), 'open');
  assert.equal(at(40, OCEAN, false, 30, 0.5), 'mirror');
  assert.equal(at(40, OCEAN, false, 15, 0.5), 'open');
  // Under the ocean (a pit): the ocean's water goes on.
  assert.equal(at(10, OCEAN, false, 5, 0.5), 'open');
  // Region to region, both ways and level: its ground is drawn; only a face over lower water is a mirror.
  assert.deepEqual([at(20, 20, true, 15, 0.5), at(20, 40, true, 15, 0.5), at(40, 20, true, 15, 0.5), at(40, 20, true, 30, 0.9), at(40, 20, true, 30, 0.5)], ['edge', 'edge', 'edge', 'edge', 'mirror']);
  assert.equal(at(20, null, false, 15), 'edge', 'no ocean, nothing known');
  // Not in deep water, where the reflection would end at the next tile's side.
  assert.equal(pastEdge({top: 255, across: {water: OCEAN, region: false}, z: 100, facing: 0.5, ior: IOR, range: MIRROR_DEPTH + 1}), 'open');
  // The critical angle: cos = sqrt(1 - 1 / IOR^2).
  const critical = Math.sqrt(1 - 1 / IOR ** 2);
  assert.deepEqual([at(40, OCEAN, false, 30, critical + 1e-6), at(40, OCEAN, false, 30, critical - 1e-6)], ['open', 'mirror']);
});

test('a region\'s ray goes on over the shelf, is mirrored into its tile by an open face, and is unbent past any other edge', () => {
  const tile = {x0: 0, y0: 0, size: 256, heightAt: x => 12 + 0.01 * (256 - x), range: DEPTH_RANGE}, eye = [240, 128, 40], forward = [Math.SQRT1_2, 0, -Math.SQRT1_2];
  const ray = (top, x, across, sceneZ = Infinity) => {
    const point = [x, 128, top], d = [point[0] - eye[0], 0, point[2] - eye[2]], distance = Math.hypot(...d), view = d.map(c => c / distance);
    return bedRay({view, distance, forward, normal: [0, 0, 1], pane: false, eye, top, sceneZ}, () => sceneZ, {...tile, across}, null);
  };
  const ocean = () => ({water: OCEAN, region: false});
  const shelf = ray(OCEAN, 253, ocean);
  assert.deepEqual([shelf.reason, shelf.whole], ['shelf', true]);
  const beyond = shelf.bed[0] - 256;
  assert.ok(beyond > 0 && beyond < 8);
  near(shelf.bed[2], tile.heightAt(256) - shelfFall(beyond), 0.02, 'on the shelf\'s floor');
  near(shelf.fold[0], 256 - beyond, 1e-9);
  near(shelf.share, shelfShare(beyond));
  // It is where the shelf's geometry puts it: across the edge the hits run on without a jump.
  const before = ray(OCEAN, 249, ocean), step = ray(OCEAN, 250, ocean);
  assert.equal(before.reason, 'bed');
  let last = before.scene;
  for (let x = 249.25; x < 256; x += 0.25) { const s = ray(OCEAN, x, ocean).scene; assert.ok(Math.abs(s - last) < 0.1, `the path at ${x}: ${last} to ${s}`); last = s; }
  assert.ok(step.scene > 0);
  // A tile 20 m over the ocean: the face turns the steep ray back; the bed it meets is the tile's own, as far inside as the ray would have gone out.
  eye[2] = 60;
  const top = 40, mirrored = ray(top, 255, ocean);
  assert.deepEqual([mirrored.reason, mirrored.whole, mirrored.share], ['mirror', true, 1]);
  assert.ok(mirrored.bed[0] < 256 && mirrored.bed[0] > 200);
  near(mirrored.bed[2], tile.heightAt(mirrored.bed[0]), 0.02);
  // The same tile beside a region at its level, or one whose water is over it: the edge fade as before; without `across` too (the C# reference).
  eye[2] = 40;
  for (const across of [() => ({water: 20, region: true}), () => ({water: 40, region: true}), undefined]) assert.equal(ray(OCEAN, 255.9, across).reason, 'edge');
  // Under a higher ocean (a pit): the unbent ray, no share of a bed read past the edge.
  tile.heightAt = () => 4;
  const pit = ray(10, 255.9, ocean);
  assert.deepEqual([pit.reason, pit.share, pit.refracted], ['edge', 0, false]);
});

test('followWater: over the shelf the whole path is water, and past an edge with nothing drawn the bed shows alone', () => {
  const across = () => ({water: OCEAN, region: false}), eye = [240, 128, 40], point = [254, 128, OCEAN], d = point.map((c, k) => c - eye[k]), distance = Math.hypot(...d);
  const input = {view: d.map(c => c / distance), distance, forward: [Math.SQRT1_2, 0, -Math.SQRT1_2], normal: [0, 0, 1], pane: false, eye, top: OCEAN, ocean: OCEAN, sceneZ: Infinity};
  const scene = extra => ({sceneAlong: () => Infinity, waterIn: () => OCEAN, exitNormal: () => [0, 0, 1], voidAt: cx => cx !== 0,
    bed: {x0: 0, y0: 0, size: 256, heightAt: () => 12, range: DEPTH_RANGE, ...extra}});
  const on = followWater(input, scene({across}));
  assert.ok(on.seen && on.ray.reason === 'shelf' && on.path === on.ray.scene && on.behind.share === on.ray.share && !on.behind.sample);
  const fade = followWater(input, scene({}));
  assert.ok(fade.ray.reason === 'edge' && fade.behind.alone === true);
});

test('traceBed past the edge reads the bed level, falling or mirrored', () => {
  const bed = {x0: 0, y0: 0, size: 256, heightAt: x => 10 + x / 256, range: DEPTH_RANGE}, start = [250, 128, OCEAN], dir = [Math.SQRT1_2, 0, -Math.SQRT1_2], limit = bedLimit(start, dir, OCEAN);
  const met = past => traceBed(start, dir, bed, limit, false, past).point;
  near(met('edge')[2], 11, 1e-3);
  const shelf = met('shelf');
  near(shelf[2], 11 - shelfFall(shelf[0] - 256), 0.01);
  const mirror = met('mirror');
  near(mirror[2], 10 + (512 - mirror[0]) / 256, 0.01);
});

test('the ocean takes a level region\'s water look at its edge and the grid default\'s farther out', () => {
  const map = regions([[0, 0], [1, 0], [4, 0, 40]]), looksOf = (x, y, lookAt = x_ => x_ < 256 ? 1 : 2) => oceanLooks(x, y, {regions: map, ocean: OCEAN, voidLook: 0, lookAt});
  const weight = (list, look) => list.find(f => f.look === look)?.weight ?? 0;
  const check = list => near(list.reduce((s, f) => s + f.weight, 0), 1, 1e-9);
  const edge = looksOf(100, -0.001);
  check(edge);
  near(weight(edge, 1), 1, 1e-3);
  const half = looksOf(100, -LOOK_METRES / 2);
  check(half);
  assert.ok(weight(half, 0) > 0.49 && weight(half, 0) < 0.51);
  assert.deepEqual(looksOf(100, -LOOK_METRES), [{look: 0, weight: 1}]);
  assert.deepEqual(looksOf(4 * 256 + 100, -1), [{look: 0, weight: 1}], 'beside a column the ocean is the open ocean');
  // Off the line between two regions of different looks the one gives way to the other without a jump, and at each edge it is that region's.
  near(weight(looksOf(300, -0.001), 2), 1, 1e-3);
  let last = weight(looksOf(200, -20), 1);
  for (let x = 201; x < 320; x++) { const now = weight(looksOf(x, -20), 1); assert.ok(now <= last + 1e-9 && last - now < 0.05, `at ${x}`); last = now; }
  // A region whose look is the grid default's changes nothing.
  assert.deepEqual(looksOf(100, -5, () => 0).map(f => f.look), [0]);
  assert.equal(lookShare(0), 1);
});

test('the shaders say the same: the shelf in the region\'s and the pane\'s, the looks in the ocean\'s, one step for one level', () => {
  for (const kind of ['surface', 'pane']) {
    const text = fragmentShader(kind);
    assert.ok(text.includes(`float shelfFall(float d) { return d < ${SHELF_EASE}.0 ? ${SHELF_SLOPE / 2 / SHELF_EASE} * d * d : ${SHELF_SLOPE} * (d - ${SHELF_EASE / 2}.0); }`));
    assert.ok(text.includes(`bedSeen *= 1.0 - smoothstep(0.0, ${SHELF_METRES}.0, length(outsideOf(bedXY)));`));
    assert.ok(text.includes(`if (!region && abs(top - beside) <= ${LEVEL_STEP}) { bedPast = PAST_SHELF;`));
    assert.ok(text.includes(`else if (u_depthRange <= ${MIRROR_DEPTH}.0 && top - beside > ${LEVEL_STEP} && bQ.z > beside && 1.0 - IOR * IOR * (1.0 - facing * facing) < 0.0) bedPast = PAST_MIRROR;`));
  }
  const ocean = fragmentShader('ocean');
  assert.ok(ocean.includes(`float share = shore < NODEPTH * 0.5 ? 1.0 - smoothstep(0.0, ${LOOK_METRES}.0, shore) : 0.0;`));
  assert.ok(ocean.includes(`if (r.z < -1.5 || abs(r.y - u_oceanHeight) > ${LEVEL_STEP}) continue;`));
  // Samplers: WebGL2 guarantees 16 (MIRROR's two are counted for both).
  const samplers = text => new Set([...text.matchAll(/^\s*uniform (?:highp )?sampler\w+ (\w+);/gm)].map(m => m[1])).size;
  assert.ok(samplers(ocean) <= 16 && samplers(fragmentShader('surface')) <= 16, `${samplers(ocean)}, ${samplers(fragmentShader('surface'))}`);
  assert.ok(!fragmentShader('flat').includes('oceanLooks('));
});
