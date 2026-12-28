import assert from 'node:assert/strict';
import test from 'node:test';
import {LOOK_METRES, level, lookShare, oceanLooks} from './view3d-ocean-looks.js';
import {LEVEL_STEP} from './view3d-water-ray.js';
import {fragmentShader} from './view3d-water-glsl.js';

const near = (actual, expected, tolerance = 1e-9) => assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} is not ${expected}`);
const OCEAN = 20;
const regions = list => new Map(list.map(([x, y, water = OCEAN]) => [`${x},${y}`, {x, y, water}]));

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

test('water levels up to the server\'s pane threshold apart are one level, and the shader mixes the looks as the reference does', () => {
  for (const [water, same] of [[40, false], [10, false], [OCEAN + 2 * LEVEL_STEP, false], [OCEAN - LEVEL_STEP, true], [OCEAN + LEVEL_STEP, true]]) assert.equal(level({water}, OCEAN), same, `water at ${water}`);
  assert.equal(level(undefined, OCEAN), false);
  const ocean = fragmentShader('ocean');
  assert.ok(ocean.includes(`float share = shore < NODEPTH * 0.5 ? 1.0 - smoothstep(0.0, ${LOOK_METRES}.0, shore) : 0.0;`));
  assert.ok(ocean.includes(`if (r.z < -1.5 || abs(r.y - u_oceanHeight) > ${LEVEL_STEP}) continue;`));
  assert.ok(!fragmentShader('flat').includes('oceanLooks('));
});
