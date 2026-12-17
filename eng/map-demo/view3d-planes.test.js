import assert from 'node:assert/strict';
import test from 'node:test';
import {MAX_PLANES, PLANE_EASE_MS, PLANE_SNAP, choosePlanes, easeShares, planeKey} from './view3d-planes.js';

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
