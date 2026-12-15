import assert from 'node:assert/strict';
import test from 'node:test';
import {readViewFragment, viewFragment} from './destination.js';
import {fromFragmentView, framing, framingRegions, loadSummary, occupiedRegions, orbit, pan, rangeForZoom, region, reloadSeconds, toFragmentView, zoomForRange,
  zoomRange, PITCH_MAX, PITCH_MIN, RELOAD_MAX_SECONDS, RELOAD_SECONDS} from './view3d-logic.js';

const camera = {heightPx: 800, fovy: Math.PI / 3};
const near = (actual, expected, tolerance = 1e-9) => assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} vs ${expected}`);

test('zoom and range are inverse and 2D zoom is 2^zoom CSS pixels per metre', () => {
  for (const zoom of [-8, -2.5, 0, 1.25, 4]) near(zoomForRange(rangeForZoom(zoom, camera), camera), zoom);
  // Zoom 0 shows 800 m from top to bottom: the visible height at the pivot is 2 * range * tan(fov / 2).
  near(2 * rangeForZoom(0, camera) * Math.tan(camera.fovy / 2), 800, 1e-6);
  assert.equal(zoomForRange(1e-3, camera), 5);
  assert.equal(zoomForRange(1e9, camera), -10);
});

test('a 3D view survives the fragment round trip with the destination, and the farthest view stays valid', () => {
  const target = {x: 3, y: 4, localX: 5, localY: 6, z: 7};
  const view = {x: 256128.5, y: 256300, z: 25, heading: 1, pitch: -1, range: 900};
  const read = readViewFragment(viewFragment(toFragmentView(view, camera), target));
  assert.deepEqual(read.target, target);
  near(read.view.x, 256128.5, 1e-3);
  near(read.view.y, 256300, 1e-3);
  const back = fromFragmentView(read.view, camera);
  assert.ok(Math.abs(back.range - 900) / 900 < 1e-4);
  assert.equal(back.pitch, -Math.PI / 4);
  assert.ok(readViewFragment(viewFragment(toFragmentView({...view, range: 2e6}, camera), null)));
});

test('orbit turns the scene with the cursor and keeps the pitch within its limits', () => {
  const turned = orbit({heading: 0.1, pitch: -0.5}, 20, 10, 0.01);
  near(turned.heading, 2 * Math.PI - 0.1);
  near(turned.pitch, -0.6);
  assert.equal(orbit({heading: 0, pitch: -1}, 0, -1e6).pitch, PITCH_MAX);
  assert.equal(orbit({heading: 0, pitch: -1}, 0, 1e6).pitch, PITCH_MIN);
});

test('pan moves the pivot opposite the drag along the heading, and stretches vertical drags at a low pitch', () => {
  const top = {x: 0, y: 0, z: 25, heading: 0, pitch: -Math.PI / 2, range: 400};
  const step = 2 * 400 * Math.tan(camera.fovy / 2) / 800;
  const east = pan(top, 10, 0, camera);
  near(east.x, -10 * step);
  near(east.y, 0, 1e-9);
  const north = pan(top, 0, 10, camera);
  near(north.y, 10 * step, 1e-6);
  const turned = pan({...top, heading: Math.PI / 2}, 0, 10, camera); // looking east: a downward drag moves the pivot east
  near(turned.x, 10 * step, 1e-6);
  const low = pan({...top, pitch: -Math.PI / 6}, 0, 10, camera);
  near(low.y, 10 * step * 2, 1e-6);
});

test('wheel zoom is proportional and bounded', () => {
  assert.ok(zoomRange(100, 100) > 100 && zoomRange(100, -100) < 100);
  near(zoomRange(zoomRange(100, 80), -80), 100, 1e-9);
  assert.equal(zoomRange(10, -1e6), 8);
  assert.equal(zoomRange(1e6, 1e6), 2e6);
});

test('framing centres on the root box and sees all of it', () => {
  const box = [256500, 256200, 40, 600, 0, 0, 0, 300, 0, 0, 0, 40];
  const view = framing(box, camera);
  assert.deepEqual([view.x, view.y], [256500, 256200]);
  assert.ok(view.z >= 25);
  assert.ok(view.range * 2 * Math.tan(camera.fovy / 2) >= 1200);
});

test('the first view frames the region tiles, not the mostly empty ancestors', () => {
  const index = {root: {children: [{content: {uri: '8-896-896-0123456789abcdef.glb'}, children: [
    {content: {uri: '1-1000-1000-0123456789abcdef.glb'}}, {content: {uri: '1-1001-1000-0123456789abcdef.glb'}},
    {content: {uri: '1-1000-1000-nothex.glb'}}, {},
    // A node with structures (ADR 0060): terrain first, the structure content second, which is not a region tile name.
    {contents: [{uri: '1-1001-1001-0123456789abcdef.glb'}, {uri: '1-1001-1001-structure-0123456789abcdef.glb'}]},
    {contents: [{uri: '1-1002-1001-structure-0123456789abcdef.glb'}]}]}]}};
  assert.deepEqual(occupiedRegions(index), [{x: 1000, y: 1000}, {x: 1001, y: 1000}, {x: 1001, y: 1001}]);
  assert.deepEqual(occupiedRegions({}), []);
  const view = framingRegions(occupiedRegions(index), camera);
  assert.deepEqual([view.x, view.y], [1001 * 256, 1001 * 256]);
  assert.ok(view.range * 2 * Math.tan(camera.fovy / 2) >= 512);
});

test('the load indicator counts what is finished against what has been asked for', () => {
  assert.deepEqual(loadSummary({pending: 0, processing: 0, done: 12}), {busy: false, percent: 100, text: 'All tiles loaded'});
  assert.deepEqual(loadSummary({pending: 3, processing: 1, done: 4}), {busy: true, percent: 50, text: 'Loading 3D tiles: 4 done, 3 requested, 1 decoding'});
  assert.equal(loadSummary({pending: 2, processing: 0, done: 0}).percent, 0);
  assert.equal(loadSummary({pending: 0, processing: 6, done: 0}).text, 'Loading 3D tiles: 0 done, 6 decoding');
  // Never a full bar while something is open, and a closer view that asks for more lowers it again.
  assert.equal(loadSummary({pending: 1, processing: 0, done: 5000}).percent, 99);
  assert.ok(loadSummary({pending: 21, processing: 0, done: 9}).percent < loadSummary({pending: 1, processing: 0, done: 9}).percent);
  assert.equal(loadSummary({pending: -1, processing: 0, done: 1}).busy, false);
});

test('region coordinates and the reload interval', () => {
  assert.deepEqual(region({x: 256128, y: 256300}), {x: 1000, y: 1001, localX: 128, localY: 44});
  assert.equal(reloadSeconds(''), RELOAD_SECONDS);
  assert.equal(reloadSeconds('?reload=2'), 2);
  assert.equal(reloadSeconds('?reload=0'), RELOAD_SECONDS);
  assert.equal(reloadSeconds('?reload=junk'), RELOAD_SECONDS);
  assert.equal(reloadSeconds('?reload=99999'), RELOAD_MAX_SECONDS);
  assert.ok(RELOAD_MAX_SECONDS * 6 <= 3600, 'at most a sixth of the smallest retention (1 hour)');
});
