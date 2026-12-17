import assert from 'node:assert/strict';
import test from 'node:test';
import {MAX_PLANES, PANE_CLIP, PLANE_EASE_MS, PLANE_SNAP, choosePlanes, clipPlanes, easeShares, planeKey} from './view3d-planes.js';

// ADR 0076 amended: the per-plane passes' choice of planes and the easing of their shares, engine-free.

test('heights within the snap are one plane', () => {
  assert.equal(planeKey(20), planeKey(20 + PLANE_SNAP / 4));
  assert.notEqual(planeKey(20), planeKey(20 + PLANE_SNAP * 2));
  assert.equal(planeKey(19.999999999999993), planeKey(20));
});

test('the nearest planes up to the cap are wanted; a plane beyond the cap keeps its source only while its share eases out', () => {
  const candidates = [5, 1, 4, 2, 3].map(d => ({key: d * 100, height: d, distance: d * 10}));
  const {wanted, drawn} = choosePlanes(candidates, new Map(), 3);
  assert.deepEqual([...wanted].sort((a, b) => a - b), [100, 200, 300]);
  assert.deepEqual(drawn.map(p => p.key), [100, 200, 300]);
  // A plane pushed beyond the cap with a share left is drawn after the wanted ones, up to the cap more.
  const fading = choosePlanes(candidates, new Map([[400, 0.5], [500, 0]]), 3);
  assert.deepEqual(fading.drawn.map(p => p.key), [100, 200, 300, 400]);
  assert.ok(MAX_PLANES >= 1);
});

test('a pane plane keeps its axis, coordinate and facing through the choice, and the ranking distance is dropped', () => {
  const panes = [{key: 1, axis: 0, coord: 256, outward: -1, distance: 1}, {key: 2, axis: 1, coord: 0, outward: -1, distance: 0}];
  assert.deepEqual(choosePlanes(panes, new Map(), 2).drawn, [{key: 2, axis: 1, coord: 0, outward: -1}, {key: 1, axis: 0, coord: 256, outward: -1}]);
  assert.deepEqual(choosePlanes([{key: 7, height: 20, distance: 3}], new Map(), 1).drawn, [{key: 7, height: 20}]);
});

test('a pane mirror keeps the side its plane faces, and over the drawn ocean only what lies above it', () => {
  const kept = (clips, x) => clips.every(({normal, constant}) => normal[0] * x[0] + normal[1] * x[1] + normal[2] * x[2] + constant >= 0);
  const origin = {x: 256000, y: 256000};
  // The west pane of a region at x 256000 faces west (outward -1): the side west of it is mirrored, not the wall in its own plane.
  const west = {key: 1, axis: 0, coord: 256000, outward: -1};
  const alone = clipPlanes(west, {keep: 'above', origin});
  assert.equal(alone.length, 1);
  assert.ok(kept(alone, [-50, 0, -30]) && !kept(alone, [0, 0, 10]) && !kept(alone, [-PANE_CLIP / 2, 0, 10]) && kept(alone, [-PANE_CLIP * 2, 0, 10]));
  // With the ocean drawn at 20 m, a wall hanging under it west of the pane is left out; what stands above it stays.
  const overOcean = clipPlanes(west, {keep: 'above', origin, floor: 20});
  assert.ok(kept(overOcean, [-300, 5, 25]) && !kept(overOcean, [-300, 5, 19]) && !kept(overOcean, [10, 5, 25]));
  // A south pane (axis 1, outward -1) and a north one (outward 1).
  assert.ok(kept(clipPlanes({key: 2, axis: 1, coord: 256256, outward: 1}, {keep: 'above', origin}), [0, 300, 0]));
  assert.ok(!kept(clipPlanes({key: 2, axis: 1, coord: 256256, outward: 1}, {keep: 'above', origin}), [0, 200, 0]));
  // A water plane is clipped by its height alone, whatever the ocean.
  assert.deepEqual(clipPlanes({key: 3, height: 40}, {keep: 'above', origin, floor: 20}), [{normal: [0, 0, 1], constant: -40}]);
  assert.deepEqual(clipPlanes({key: 3, height: 40}, {keep: 'below', origin}), [{normal: [0, 0, -1], constant: 40}]);
});

test('shares ease toward 1 for wanted planes and toward 0 for the rest, and a plane new to the view starts where it belongs', () => {
  const wanted = new Set([1, 2]);
  const first = easeShares(new Map(), wanted, [1, 2, 3], 16);
  assert.deepEqual([...first.shares], [[1, 1], [2, 1], [3, 0]]);
  assert.equal(first.easing, false);
  // Plane 2 loses its source: it falls by dt / PLANE_EASE_MS a frame; plane 3 gains one and rises; plane 1 stays at 1.
  const next = easeShares(first.shares, new Set([1, 3]), [1, 2, 3], PLANE_EASE_MS / 4);
  assert.deepEqual([...next.shares], [[1, 1], [2, 0.75], [3, 0.25]]);
  assert.equal(next.easing, true);
  const done = easeShares(next.shares, new Set([1, 3]), [1, 2, 3], PLANE_EASE_MS);
  assert.deepEqual([...done.shares], [[1, 1], [2, 0], [3, 1]]);
  assert.equal(done.easing, false);
  // Out of view, a plane is forgotten.
  assert.deepEqual([...easeShares(done.shares, new Set([1]), [1], 16).shares], [[1, 1]]);
});
