import assert from 'node:assert/strict';
import test from 'node:test';
import {LEVEL_STEP, MOST_LEGS, RAY_REFINE, RAY_STEPS, clearLength, groundShare, marchSeen, outOfWater, waterAhead, waterRay, waterWalk} from './view3d-water-ray.js';
import {DEPTH_RANGE, FALLOFF, IOR, UNKNOWN_DEPTH, WALK_COLUMNS, edgeFade, planeTolerance, refract} from './view3d-water.js';
import {coastDistance} from './view3d-ocean.js';
import {fadeDepth} from './view3d-wall.js';
import {fragmentShader} from './view3d-water-glsl.js';

const near = (actual, expected, tolerance = 1e-6, message = '') => assert.ok(Math.abs(actual - expected) <= tolerance, `${message} ${actual} is not ${expected}`);
const unit = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
const dot = (a, b) => a.reduce((s, c, k) => s + c * b[k], 0);
const OCEAN = 20, BOTTOM = -120, UP = [0, 0, 1];

/**
 * A world of regions `list` [{x, y, bed, water}] in the ocean, as the page draws it: each region's flat ground, the walls under its edges (down to `BOTTOM`, single
 * sided, but between two regions only down to the lower ground) and upright boxes. `see(eye, forward)` is what the camera sees along a ray.
 */
function world(list, {boxes = [], ocean = OCEAN} = {}) {
  const at = (cx, cy) => list.find(r => r.x === cx && r.y === cy) ?? null;
  const meets = (eye, d) => {
    let t = Infinity, what = null;
    const take = (s, name) => { if (s > 1e-9 && s < t) { t = s; what = name; } };
    for (const r of list) {
      const lo = [r.x * 256, r.y * 256], hi = lo.map(c => c + 256), inside = (q, k) => q[k] >= lo[k] - 1e-9 && q[k] <= hi[k] + 1e-9;
      if (d[2] < 0) { const s = (r.bed - eye[2]) / d[2], q = eye.map((c, k) => c + d[k] * s); if (inside(q, 0) && inside(q, 1)) take(s, 'ground'); }
      for (const k of [0, 1]) {
        if (d[k] === 0) continue;
        const s = ((d[k] > 0 ? lo : hi)[k] - eye[k]) / d[k], q = eye.map((c, i) => c + d[i] * s);
        if (inside(q, 1 - k) && q[2] <= r.bed && q[2] >= BOTTOM) take(s, 'cliff');
      }
    }
    for (const b of boxes) {
      let a = 0, e = Infinity;
      for (let k = 0; k < 3; k++) { const s1 = (b.lo[k] - eye[k]) / d[k], s2 = (b.hi[k] - eye[k]) / d[k]; a = Math.max(a, Math.min(s1, s2)); e = Math.min(e, Math.max(s1, s2)); }
      if (a < e) take(a, 'box');
    }
    return {t, what};
  };
  const waterIn = (cx, cy) => at(cx, cy)?.water ?? ocean;
  return {
    meets, waterIn,
    /** The path of the view from `eye` to `point` (on the water's surface, or on a pane with the face normal `face`). */
    follow(eye, point, {face = null, tile = true, narrow = null, ...input} = {}) {
      const d = point.map((c, k) => c - eye[k]), distance = Math.hypot(...d), view = unit(d), forward = view;
      const sceneAlong = ray => { if (narrow && dot(ray, forward) < narrow) return NaN; const {t} = meets(eye, ray); return t * dot(ray, forward); };
      const own = point.map((c, k) => (k < 2 ? Math.floor((c + view[k] * 0.05) / 256) : 0)), region = at(own[0], own[1]);
      const bed = tile && region ? {x0: own[0] * 256, y0: own[1] * 256, size: 256, heightAt: () => region.bed, range: Math.max(DEPTH_RANGE, region.water - region.bed)} : null;
      return waterRay({view, distance, forward, eye, normal: face ?? UP, pane: Boolean(face), top: face ? region?.water : point[2], sceneZ: sceneAlong(view), ...input},
        {sceneAlong, waterIn, regionAt: (cx, cy) => at(cx, cy) !== null, exitNormal: () => UP, bed, ocean, bottom: BOTTOM, land: region ? 0 : coastDistance(point[0], point[1], (cx, cy) => at(cx, cy) !== null)});
    },
    /** What stands where a followed ray ends: the kind, and the point of it. */
    met(eye, result) {
      const {t, what} = meets(eye, result.behind.sample);
      return {what, point: eye.map((c, k) => c + result.behind.sample[k] * t)};
    },
  };
}
const ISLAND = [{x: 0, y: 0, bed: 12, water: OCEAN}];

test('the ocean\'s ray meets a region\'s cliff under its edge, passes over the edge onto its bed, or goes down to nothing', () => {
  const {follow, met} = world(ISLAND), eye = [-60, 128, 45];
  // The ray bends down 0.6 of the way: from 5 m before the edge it is more than 8 m down there, from 2 m before it is not.
  const cliff = follow(eye, [-12, 128, OCEAN]), hit = met(eye, cliff);
  assert.deepEqual([cliff.ends, hit.what], ['scene', 'cliff']);
  near(hit.point[0], 0, 0.05);
  assert.ok(hit.point[2] < 12);
  const d = refract(unit([48, 0, -25]), UP);
  near(cliff.path, 12 / d[0], 0.05, 'the water before it');
  const bed = follow(eye, [-2, 128, OCEAN]), ground = met(eye, bed);
  assert.deepEqual([bed.ends, ground.what], ['scene', 'ground']);
  assert.ok(ground.point[0] > 0);
  near(bed.path, 8 / -refract(unit([58, 0, -25]), UP)[2], 0.05);
  // Away from the region, or passing under nothing at all: the deep.
  for (const point of [[-90, 128, OCEAN], [-60, 300, OCEAN]]) {
    const deep = follow(eye, point);
    assert.deepEqual([deep.ends, deep.path, deep.seen, deep.behind], ['nothing', Infinity, false, null]);
  }
});

test('a region\'s ray that leaves its square under water goes on through the ocean by the same rules: into the deep, or to a neighbour across the gap', () => {
  const eye = [200, 128, 45], {follow} = world(ISLAND);
  const inside = follow(eye, [240, 128, OCEAN]);
  assert.equal(inside.ends, 'bed');
  near(inside.behind.bed[2], 12, 1e-6);
  // Past the edge there is nothing: never the rim of the bed it left, though the camera sees that just before the ray.
  let last = 'bed', changes = 0;
  for (let x = 241; x < 256; x += 0.05) {
    const {ends} = follow(eye, [x, 128, OCEAN]);
    assert.ok(ends === 'bed' || ends === 'nothing', `${ends} at ${x}`);
    if (ends !== last) { changes++; last = ends; }
  }
  assert.deepEqual([last, changes], ['nothing', 1], 'the bed ends once, in a clean edge');
  // Two regions and a gap a region wide with deep water look the same from both sides: a steep bank stands in it here as a box.
  const bank = world(ISLAND, {boxes: [{lo: [262, 0, -120], hi: [300, 256, 18]}]}), ray = bank.follow(eye, [254, 128, OCEAN]), hit = bank.met(eye, ray);
  assert.deepEqual([ray.ends, hit.what], ['scene', 'box']);
  near(hit.point[0], 262, 0.05);
  // A neighbour region's lower ground, and its cliff where it stands higher.
  const lower = world([...ISLAND, {x: 1, y: 0, bed: 6, water: OCEAN}]), down = lower.follow(eye, [254, 128, OCEAN]);
  assert.deepEqual([down.ends, lower.met(eye, down).what], ['scene', 'ground']);
  near(lower.met(eye, down).point[2], 6, 1e-6);
  const higher = world([{x: 0, y: 0, bed: 6, water: OCEAN}, {x: 1, y: 0, bed: 17, water: OCEAN}]), up = higher.follow(eye, [251, 128, OCEAN]);
  assert.deepEqual([up.ends, higher.met(eye, up).what], ['scene', 'cliff']);
});

test('nothing is met outside a region\'s square under water but its cliff', () => {
  // The guard: from many eyes, every ray of the ocean and of the region at one level ends inside the region's square, on its cliff, or at nothing.
  const {follow, met} = world(ISLAND);
  const seen = {ground: 0, cliff: 0, bed: 0, nothing: 0};
  for (const eye of [[-60, 128, 45], [300, -40, 60], [128, 128, 90], [250, 250, 30], [-20, 270, 140]]) {
    for (let x = -100; x <= 356; x += 7.3) for (let y = -100; y <= 356; y += 11.9) {
      const r = follow(eye, [x, y, OCEAN]);
      if (r.ends === 'nothing') { assert.equal(r.path, Infinity); seen.nothing++; continue; }
      const at = r.ends === 'bed' ? {what: 'bed', point: r.behind.bed} : met(eye, r), out = Math.max(...[0, 1].map(k => Math.abs(at.point[k] - 128) - 128));
      assert.ok(r.ends === 'bed' || r.ends === 'scene', r.ends);
      seen[at.what]++;
      assert.ok(at.what === 'cliff' ? Math.abs(out) < 0.05 : out < 1e-6, `${at.what} at ${at.point} from ${eye}`);
    }
  }
  assert.ok(Object.values(seen).every(n => n > 20), JSON.stringify(seen));
});

test('a ray that leaves the open side of raised water is bent into the air and meets land, a building, the ocean or the sky', () => {
  // Water 40 m over the ocean, 60 m deep; the eye looks through its west pane, level enough to leave through the east side.
  const raised = {x: 0, y: 0, bed: 0, water: 60}, eye = [-40, 128, 50], face = [-1, 0, 0];
  const through = (point, others = [], extra = {}) => { const w = world([raised, ...others], extra); return [w.follow(eye, point, {face}), w]; };
  const [level, open] = through([0, 128, 50]);
  // Straight on through two parallel sides: the ray leaves as it came.
  assert.equal(level.ends, 'sky');
  near(level.path, 256, 1e-6);
  assert.deepEqual(level.air.from.map(c => Math.round(c)), [256, 128, 50]);
  const [low] = through([0, 128, 49]), view = unit([40, 0, -1]);
  assert.equal(low.ends, 'water');
  low.air.dir.forEach((c, k) => near(c, view[k], 1e-12, 'parallel sides'));
  near(low.behind.water.point[2], OCEAN, 1e-9, 'the ocean\'s surface');
  assert.equal(low.behind.water.path, Infinity);
  near(low.legs.reduce((s, l) => s + l.length, Math.hypot(40, 1)), low.behind.water.distance, 1e-9, 'the legs meet end to end');
  // Land behind (30 m high, 400 m away), and a building on it.
  const land = {x: 2, y: 0, bed: 45, water: OCEAN};
  const [onLand, w] = through([0, 128, 49.5], [land]);
  assert.deepEqual([onLand.ends, w.met(eye, onLand).what], ['scene', 'cliff']);
  const [onHouse, h] = through([0, 128, 50.2], [land], {boxes: [{lo: [600, 100, 45], hi: [620, 160, 80]}]});
  assert.deepEqual([onHouse.ends, h.met(eye, onHouse).what], ['scene', 'box']);
  // Lower water of a neighbour, with its ground under it.
  const [onLake] = through([0, 128, 47], [{x: 1, y: 0, bed: 26, water: 30}, {x: 2, y: 0, bed: 26, water: 30}]);
  assert.equal(onLake.ends, 'water');
  assert.ok(onLake.behind.water.path > 0 && onLake.behind.water.path < Infinity, 'what is drawn under it');
  assert.ok(open.meets(eye, [1, 0, 0]).t === Infinity);
});

test('beyond the critical angle an open side reflects the ray whole back into the water', () => {
  const {follow} = world([{x: 0, y: 0, bed: 25, water: 40}]);
  const steep = follow([240, 128, 70], [254, 128, 40]);
  assert.ok(steep.bend.reflected && steep.ends === 'bed');
  assert.ok(steep.bend.dir[0] < 0 && steep.behind.bed[0] < 256 && steep.legs.length === 2);
  // The path is the length of the ray unfolded: straight down to the bed.
  near(steep.path, 15 / -steep.bend.dir[2], 1e-6);
  // Looking out low enough it leaves, bent toward the ocean.
  const shallow = follow([100, 128, 45], [254, 128, 40]);
  assert.ok(!shallow.bend.reflected && shallow.ends === 'water');
  near(Math.abs(shallow.air.dir[2]) / IOR, Math.abs(shallow.legs[0].dir[2]), 1e-9, 'Snell along the side');
  const critical = Math.sqrt(1 - 1 / IOR ** 2), ray = c => outOfWater([c, 0, -Math.sqrt(1 - c * c)], [1, 0, 0]);
  assert.deepEqual([ray(critical + 1e-6).reflected, ray(critical - 1e-6).reflected], [false, true]);
  near(Math.hypot(...ray(0.9).dir), 1, 1e-12);
  // Its light goes out whole but for a fiftieth straight on, and none at the critical angle, so nothing jumps there.
  near(ray(1).through, 1 - ((IOR - 1) / (IOR + 1)) ** 2, 1e-9);
  assert.ok(ray(critical + 1e-9).through < 1e-3 && shallow.share === shallow.bend.through && steep.share === 1);
  // No open side between waters of one level, nor within the step the server leaves without a pane.
  for (const water of [OCEAN, OCEAN + LEVEL_STEP, OCEAN - LEVEL_STEP]) assert.equal(world([{x: 0, y: 0, bed: 12, water}]).follow([200, 128, 45], [255.9, 128, water]).ends, 'nothing');
});

test('up through the surface: into the air to the sky, or back down from under it', () => {
  const {follow} = world([{x: 0, y: 0, bed: 0, water: 60}]), face = [-1, 0, 0];
  // Seen from below the surface, looking up through the pane: the ray in the water never climbs steeply enough to leave (its rise is at most 0.75).
  const under = follow([-10, 128, 40], [0, 128, 50], {face});
  assert.ok(under.bend.reflected && under.bend.dir[2] < 0);
  assert.ok(['bed', 'nothing', 'sky', 'water'].includes(under.ends));
  assert.deepEqual(waterWalk([10, 10, 5], unit([1, 0, 1]), 10, Infinity, () => 10), {exit: 'top', s: 5 * Math.SQRT2, axis: -1, h: 10, land: 0});
});

test('the ocean over a pit leaves through its side into the pit\'s air and meets the pit\'s lower water', () => {
  const r = world([{x: 0, y: 0, bed: 4, water: 10}]).follow([-10, 128, 45], [-1, 128, OCEAN]);
  // It is steep: beyond the critical angle the side sends it back into the ocean, and from low over the water it goes on into the pit.
  assert.ok(r.bend.reflected && r.ends === 'nothing');
  const low = world([{x: 0, y: 0, bed: 4, water: 10}]).follow([-200, 128, 25], [-1, 128, OCEAN]);
  assert.equal(low.ends, 'water');
  near(low.behind.water.point[2], 10, 1e-9);
});

test('through the ocean\'s side over a pit, both ways, by the one path (ADR 0101 amended)', () => {
  // A pit: ground at 4 m under water at 10 m, in the ocean at 20 m.
  const pit = {x: 1, y: 0, bed: 4, water: 10}, west = [1, 0, 0], sea = (w, eye, point, face) => w.follow(eye, point, {face, tile: false, top: OCEAN});
  // From inside, looking level at the west side: into the ocean, where there is nothing.
  const eye = [300, 128, 16], into = sea(world([pit]), eye, [256, 128, 15], west);
  assert.deepEqual([into.ends, into.path, into.legs.length], ['nothing', Infinity, 1]);
  near(into.legs[0].dir[2], unit([-44, 0, -1])[2] / IOR, 1e-9, 'Snell at the side');
  // Land in the ocean behind it is met through the water: its cliff.
  const gap = world([pit, {x: -1, y: 0, bed: 18, water: OCEAN}]);
  const cliff = sea(gap, eye, [256, 128, 15], west);
  assert.deepEqual([cliff.ends, gap.met(eye, cliff).what], ['scene', 'cliff']);
  near(cliff.path, 256 / -into.legs[0].dir[0], 0.6);
  // Looking up through it the ocean's surface is seen from below, and sends the ray down again whole.
  const up = sea(world([pit]), [270, 128, 12], [256, 128, 17], west);
  assert.ok(up.legs.length === 2 && up.bend.reflected && up.bend.dir[2] < 0 && up.ends === 'nothing');
  near(up.legs[1].from[2], OCEAN, 1e-9);
  // From the ocean into the pit's air: over its water to the ocean's side beyond, or down onto the water; the eye is low, or the side would send the ray back.
  const low = [-250, 128, 21.5], across = world([pit]).follow(low, [254, 128, OCEAN]);
  assert.ok(!across.bend.reflected && across.air);
  assert.equal(across.air.from[0], 256);
  assert.equal(across.ends, 'water');
  // Out of the ocean at the pit's side, under the ground there, is the cliff: nothing leaves through it.
  const dry = world([{x: 1, y: 0, bed: 16, water: 0}]), foot = dry.follow([150, 128, 40], [246, 128, OCEAN]);
  assert.deepEqual([foot.ends, foot.bend, dry.met([150, 128, 40], foot).what], ['scene', null, 'cliff']);
  near(dry.met([150, 128, 40], foot).point[0], 256, 0.05);
  // In the pit's air a ray meets the side at its face, between the pit's water and the ocean's height, and over it the sky.
  const {waterIn} = world([pit]);
  near(waterAhead([400, 128, 15], unit([1, 0, 0.01]), waterIn, OCEAN), 112 * Math.hypot(1, 0.01), 1e-9);
  assert.equal(waterAhead([400, 128, 15], unit([1, 0, 0.1]), waterIn, OCEAN), Infinity);
  // The pit's own water goes on into the ocean under its foot: no side between them there.
  const under = world([pit]).follow([490, 128, 30], [505, 128, 10]);
  assert.ok(under.legs.every(l => l.wet) && ['bed', 'nothing', 'scene'].includes(under.ends));
});

test('where the camera cannot see, a first leg among regions shows the unbent ray\'s pixel, and one that heads into the open ocean nothing', () => {
  // The step up to the neighbour's higher ground is hidden behind a hull standing between it and the eye.
  const hull = {lo: [250, 100, 14], hi: [252, 156, 19.9]};
  const two = world([{x: 0, y: 0, bed: 6, water: OCEAN}, {x: 1, y: 0, bed: 6, water: OCEAN}], {boxes: [hull]});
  const hidden = two.follow([200, 128, 45], [253.5, 128, OCEAN], {narrow: 0.99999999});
  assert.equal(hidden.ends, 'scene');
  hidden.behind.sample.forEach((c, k) => near(c, unit([53.5, 0, -25])[k], 1e-12, 'the pixel itself'));
  assert.equal(world(ISLAND).follow([200, 128, 45], [255, 128, OCEAN], {narrow: 0.99999999}).ends, 'nothing');
  // Near the screen's edge the ocean's view slides to that pixel; with nothing there it fades into the deep.
  const island = world(ISLAND), eye = [-60, 128, 45], whole = island.follow(eye, [-2, 128, OCEAN]), half = island.follow(eye, [-2, 128, OCEAN], {fade: () => 0.5}), none = island.follow(eye, [-2, 128, OCEAN], {fade: () => 0});
  const straight = island.follow(eye, [-2, 128, OCEAN], {on: false});
  near(none.path, straight.path, 1e-9);
  assert.ok(half.path > Math.min(whole.path, straight.path) && half.path < Math.max(whole.path, straight.path));
  const box = world([], {boxes: [{lo: [0, 0, -100], hi: [0.5, 256, 11]}]}), over = box.follow(eye, [-1, 128, OCEAN], {sceneZ: Infinity, fade: () => 0.25});
  if (over.ends === 'scene') assert.equal(over.share, 0.25);
});

test('with refraction off the same path runs unbent', () => {
  const eye = [200, 128, 45], off = world(ISLAND).follow(eye, [240, 128, OCEAN], {on: false});
  assert.deepEqual([off.ends, off.legs.length], ['scene', 1]);
  near(off.path, 8 / 25 * Math.hypot(40, 25), 1e-9);
  assert.equal(world(ISLAND).follow(eye, [255.9, 128, OCEAN], {on: false}).ends, 'nothing');
  const raised = world([{x: 0, y: 0, bed: 0, water: 60}]).follow([-40, 128, 50], [0, 128, 49], {face: [-1, 0, 0], on: false});
  assert.equal(raised.ends, 'water');
});

test('over a bed of unknown depth the ray is refraction off\'s, also where it leaves the tile first', () => {
  const bed = {x0: 0, y0: 0, size: 256, heightAt: () => 255 - UNKNOWN_DEPTH}, eye = [200, 128, 275];
  for (const x of [205, 250, 255.5]) {
    const d = [x - eye[0], 0, -20], distance = Math.hypot(...d), input = {view: unit(d), distance, forward: unit(d), eye, normal: UP, pane: false, top: 255, sceneZ: 300};
    const scene = {sceneAlong: () => 300, waterIn: (cx, cy) => (cx === 0 && cy === 0 ? 255 : OCEAN), exitNormal: () => UP, bed, ocean: OCEAN, bottom: BOTTOM};
    assert.deepEqual(waterRay(input, scene), waterRay({...input, on: false}, scene), `at ${x}`);
  }
});

test('the march meets what is drawn in the ray\'s own column, refines it, and says whether it saw the whole stretch', () => {
  const eye = [0, 0, 30], forward = [0, 0, -1], floor = z => ray => (z - 30) / ray[2] * -ray[2];
  const start = [2, 0, 20], dir = unit([0.4, 0, -1]), scene = {eye, forward, sceneAlong: floor(10)};
  const hit = marchSeen(start, dir, 100, scene);
  assert.equal(hit.kind, 'hit');
  near(hit.s, 10 / -dir[2], 100 / 2 ** RAY_REFINE);
  assert.equal(marchSeen(start, dir, 5, scene).kind, 'nothing');
  assert.equal(marchSeen(start, dir, 100, {...scene, sceneAlong: () => 5}).kind, 'lost', 'behind something');
  assert.equal(marchSeen(start, dir, 100, {...scene, sceneAlong: () => NaN}).kind, 'lost', 'off the screen');
  assert.equal(marchSeen(start, dir, 100, {...scene, lo: 10 + 2 * planeTolerance(20)}).kind, 'lost', 'under the surface it left');
  // The rim of a bed the ray has left, a little before it as the camera sees it, is not met.
  assert.notEqual(marchSeen([0.2, 0, 9.5], unit([0.1, 0, -1]), 40, {eye: [-20, 0, 30], forward, sceneAlong: ray => (-20 + ray[0] * 20 / -ray[2] < 0 ? 20 : Infinity)}).kind, 'hit');
});

test('the next water in the air, the length of water that hides all, and where caustics lie', () => {
  const waterIn = (cx, cy) => (cx === 0 && cy === 0 ? 60 : cx === 1 && cy === 0 ? null : OCEAN);
  near(waterAhead([256, 128, 40], unit([1, 0, -0.1]), waterIn, OCEAN), 256 * Math.hypot(1, 0.1), 1e-9, 'on past a column without water to the side of the next');
  assert.equal(waterAhead([300, 128, 40], [0, 0, -1], waterIn, OCEAN), Infinity, 'no water in the column');
  near(waterAhead([-10, 128, 40], [1, 0, 0], waterIn, OCEAN), 10, 1e-9, 'the side of water that stands higher');
  assert.equal(waterAhead([-10, 128, 40], [-1, 0, 0], () => null, null), Infinity);
  near(FALLOFF ** (2 * clearLength(2)), 1 / 255, 1e-9);
  assert.ok(Math.ceil(clearLength(2) / 10) * 10 === fadeDepth(2) && clearLength(0) === Infinity, 'the walls\' own rule');
  const island = (cx, cy) => cx === 0 && cy === 0;
  assert.deepEqual([groundShare(128, 128, island), groundShare(0, 128, island), groundShare(256, 128, island), groundShare(300, 128, island)], [1, 0, 0, 0]);
});

test('the shaders follow the same ray in every kind of water, and draw no floor that is not there', () => {
  const kinds = ['surface', 'pane', 'ocean'].map(kind => fragmentShader(kind)), body = (text, name) => text.slice(text.indexOf(name), text.indexOf('\n}\n', text.indexOf(name)));
  for (const text of kinds) {
    assert.ok(text.includes(`for (int leg = 0; leg < ${MOST_LEGS} && !straight; leg++) {`) && text.includes(`for (int k = 1; k <= ${RAY_STEPS}; k++) {`) && text.includes(`for (int j = 0; j < ${RAY_REFINE}; j++) {`));
    assert.ok(text.includes(`abs(water - h) > ${LEVEL_STEP}) { exitKind = X_FACE; return leave; }`) && text.includes(`const int WALK_COLUMNS = ${WALK_COLUMNS};`));
    for (const gone of ['shelf', 'PAST_', 'exitShare', 'foldedIn', 'refrShare']) assert.ok(!text.toLowerCase().includes(gone.toLowerCase()), gone);
    // One march, one walk and one place where the ray is bent in the shader: the same code whatever the water.
    assert.equal(text.split('= marchSeen(').length - 1, 1);
    const samplers = new Set([...text.matchAll(/^\s*uniform (?:highp )?sampler\w+ (\w+)[;,]/gm)].map(m => m[1]));
    assert.ok(samplers.size <= 16, `${samplers.size} samplers`);
  }
  for (const name of ['float waterWalk(', 'float waterAhead(', 'int marchSeen(', 'void inAir(', 'void followStraight(', 'vec3 waterSeen(', 'float w_causticGain(', 'vec3 exitNormalAt(']) {
    assert.ok(body(kinds[0], name).length > 100, name);
    assert.ok(kinds.every(text => body(text, name) === body(kinds[0], name)), `${name} is one`);
  }
  assert.ok(edgeFade(0.5, 0.5) === 1);
});
