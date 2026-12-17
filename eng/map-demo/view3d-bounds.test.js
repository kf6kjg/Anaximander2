import assert from 'node:assert/strict';
import test from 'node:test';
import {FLAT_ALPHA, FLAT_BELOW_PX, LINE, LINE_ALPHA, MIN_ABOVE_WATER, PITCH, boundsFaces, boundsGeometry, regionHeights, stripeAlpha} from './view3d-bounds.js';

const flat = {bottom: -120, top: 80};

test('four faces per region, the shared edge of two regions once, with the height of both', () => {
  const faces = boundsFaces([{x: 1000, y: 1000}], () => flat);
  assert.equal(faces.length, 4);
  const pair = boundsFaces([{x: 1000, y: 1000}, {x: 1001, y: 1000}], region => region.x === 1000 ? {bottom: -120, top: 80} : {bottom: -50, top: 140});
  assert.equal(pair.length, 7, 'two squares share one edge');
  const shared = pair.find(face => face.edge === 'v1001,1000');
  assert.deepEqual([shared.x0, shared.y0, shared.x1, shared.y1, shared.bottom, shared.top], [1001 * 256, 1000 * 256, 1001 * 256, 1001 * 256, -120, 140]);
  // Every face is a vertical rectangle of one edge of a square: its two ends are 256 m apart on one axis.
  for (const face of pair) {
    assert.equal(Math.hypot(face.x1 - face.x0, face.y1 - face.y0), 256);
    assert.equal(face.horizontal, face.y0 === face.y1);
  }
  // The four edges of one region are its south, north, west and east sides.
  const sides = faces.map(f => `${f.x0},${f.y0},${f.x1},${f.y1}`).sort();
  assert.deepEqual(sides, ['256000,256000,256000,256256', '256000,256000,256256,256000', '256000,256256,256256,256256', '256256,256000,256256,256256']);
});

test('the selected region\'s faces are marked, including the ones it shares', () => {
  const faces = boundsFaces([{x: 1, y: 1}, {x: 2, y: 1}], () => flat, '2,1');
  assert.deepEqual(faces.filter(f => f.selected).map(f => f.edge).sort(), ['h2,1', 'h2,2', 'v2,1', 'v3,1']);
  assert.equal(boundsFaces([{x: 1, y: 1}], () => flat, null).some(f => f.selected), false);
  assert.equal(boundsFaces([{x: 1, y: 1}, {x: 2, y: 1}], () => flat, '1,1').find(f => f.edge === 'v2,1').selected, true);
});

test('a face runs from the wall bottom (or the region\'s lower floor) to the top of its box, at least 30 m above its water', () => {
  assert.deepEqual(regionHeights({look: {floor: -5, water: 20}, top: 90, wallBottom: -120, ocean: 0}), {bottom: -120, top: 90});
  assert.deepEqual(regionHeights({look: {floor: -300, water: 20}, top: 90, wallBottom: -120, ocean: 0}), {bottom: -300, top: 90});
  assert.deepEqual(regionHeights({look: {floor: 4, water: 20}, top: 31, wallBottom: 0, ocean: 0}), {bottom: 0, top: 20 + MIN_ABOVE_WATER});
  // No look record: the ocean's height stands for the water, and with no index leaf the box is the water's 30 m.
  assert.deepEqual(regionHeights({look: null, top: null, wallBottom: 0, ocean: 20}), {bottom: 0, top: 50});
  assert.deepEqual(regionHeights({}), {bottom: 0, top: 30});
});

test('the geometry is vertical faces only: no triangle faces up or down, and each spans its edge, floor and top', () => {
  const faces = boundsFaces([{x: 1000, y: 1000}, {x: 1001, y: 1000}], () => flat, '1000,1000');
  const origin = {x: 1000 * 256, y: 1000 * 256};
  const {position, along, emphasis} = boundsGeometry(faces, origin);
  assert.equal(position.length, faces.length * 18);
  assert.equal(along.length, faces.length * 6);
  for (let i = 0; i < position.length; i += 9) {
    const [a, b, c] = [0, 3, 6].map(k => [...position.slice(i + k, i + k + 3)]);
    const u = b.map((v, k) => v - a[k]), w = c.map((v, k) => v - a[k]);
    const normalZ = u[0] * w[1] - u[1] * w[0];
    assert.equal(normalZ, 0, 'a vertical triangle\'s normal lies in the ground plane (its footprint is a line)');
    const normal = [u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2]];
    assert.ok(Math.hypot(...normal) > 0, 'and it is not degenerate');
  }
  // Heights span exactly the face's bottom and top, positions are relative to the origin, `along` runs 0 to 256 and the emphasis follows the selection.
  const zs = [...position].filter((_, k) => k % 3 === 2);
  assert.deepEqual([Math.min(...zs), Math.max(...zs)], [-120, 80]);
  const xs = [...position].filter((_, k) => k % 3 === 0), ys = [...position].filter((_, k) => k % 3 === 1);
  assert.deepEqual([Math.min(...xs), Math.max(...xs), Math.min(...ys), Math.max(...ys)], [0, 512, 0, 256]);
  assert.deepEqual([Math.min(...along), Math.max(...along)], [0, 256]);
  const marked = faces.filter(f => f.selected).length;
  assert.equal([...emphasis].filter(v => v === 1).length, marked * 6);
});

test('the stripes are 45 degree lines 4 m apart and 0.5 m wide that thin out to a flat faint alpha once a period is under 3 px', () => {
  assert.equal(PITCH, 4);
  assert.equal(LINE, 0.5);
  // Close up (a pixel is a hundredth of a period): the line's centre is the line alpha, halfway between two lines is clear.
  const close = 0.01;
  assert.ok(Math.abs(stripeAlpha(0, close) - LINE_ALPHA) < 1e-6);
  assert.ok(Math.abs(stripeAlpha(2, close)) < 1e-6);
  assert.ok(Math.abs(stripeAlpha(PITCH, close) - LINE_ALPHA) < 1e-6, 'periodic');
  assert.ok(Math.abs(stripeAlpha(PITCH + 0.2, close) - stripeAlpha(0.2, close)) < 1e-9);
  // The same on either side of the line; the line is 0.5 m wide (alpha above half its peak for about the width).
  assert.ok(Math.abs(stripeAlpha(0.1, close) - stripeAlpha(-0.1, close)) < 1e-9);
  assert.ok(stripeAlpha(0.2, close) > LINE_ALPHA / 2 && stripeAlpha(0.3, close) < LINE_ALPHA / 2);
  // At a distance (a period under 3 px) the pattern is the flat alpha everywhere, between the two it blends.
  const far = 1 / FLAT_BELOW_PX;
  for (const s of [0, 0.3, 1, 2, 3.7]) assert.ok(Math.abs(stripeAlpha(s, far) - FLAT_ALPHA) < 1e-9, `s ${s}`);
  const mid = stripeAlpha(0, 0.25);
  assert.ok(mid > FLAT_ALPHA - 1e-9 && mid < LINE_ALPHA + 1e-9);
  // Monotone: farther never makes the line stronger at its centre.
  let last = Infinity;
  for (let px = 0.01; px < 0.5; px += 0.01) { const a = stripeAlpha(0, px); assert.ok(a <= last + 1e-9 || a >= FLAT_ALPHA - 1e-9); last = a; }
  assert.ok(FLAT_ALPHA < LINE_ALPHA);
});
