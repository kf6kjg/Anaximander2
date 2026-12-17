import assert from 'node:assert/strict';
import test from 'node:test';
import {HYSTERESIS, MIN_INTERVAL, SKIP, buildHeightGrid, createOcclusion, gridHeight, occludedAfter, terrainClearance} from './view3d-occlusion.js';

// A square of terrain [x0, x0 + size] x [y0, y0 + size] as two triangles, its height a function of the point (bilinear is not needed: the fixtures are planes).
function plane(x0, y0, size, heightAt) {
  const corners = [[x0, y0], [x0 + size, y0], [x0 + size, y0 + size], [x0, y0 + size]];
  const positions = new Float32Array(corners.flatMap(([x, y]) => [x, y, heightAt(x, y)]));
  return buildHeightGrid({positions, indices: new Uint16Array([0, 1, 2, 0, 2, 3])});
}
const flat = (x0, y0, size, z) => plane(x0, y0, size, () => z);

test('a height grid of a ramp follows the ramp and holds nothing outside the mesh', () => {
  const ramp = plane(1000, 2000, 256, (x, y) => (y - 2000) * 100 / 256);
  assert.equal(ramp.nx, 64);
  assert.ok(Math.abs(gridHeight(ramp, 1128, 2128) - 50) < 1.5, `mid-ramp: ${gridHeight(ramp, 1128, 2128)}`);
  assert.ok(Math.abs(gridHeight(ramp, 1010, 2200) - 200 * 100 / 256) < 1.5);
  assert.ok(gridHeight(ramp, 1128, 2255.9) > 98, 'the top edge holds the top');
  assert.equal(gridHeight(ramp, 999, 2100), -Infinity);
  assert.equal(gridHeight(ramp, 1100, 2257), -Infinity);
  assert.equal(buildHeightGrid({positions: new Float32Array(9), indices: new Uint16Array([0, 1, 2])}), null, 'a mesh with no extent has no grid');
  // A large tile is held to 128 cells a side, not one per 4 m.
  assert.equal(flat(0, 0, 4096, 5).nx, 128);
});

test('a ridge between the eye and the anchor hides it, and the clearance says by how much', () => {
  const ground = flat(0, 0, 1000, 10), ridge = flat(300, 400, 200, 100);
  const eye = [50, 500, 40];
  const behind = terrainClearance([ground, ridge], eye, [700, 500, 32]);
  assert.ok(behind < -55 && behind > -70, `the ridge stands about 60 m above the line: ${behind}`);
  // The same anchor from above the ridge, or with the anchor high enough to clear it, is clear.
  assert.ok(terrainClearance([ground, ridge], [350, 500, 600], [700, 500, 32]) > 20, "from above the line stays over the ground and ends 22 m over it");
  assert.ok(terrainClearance([ground, ridge], eye, [700, 500, 400]) > 0);
  // Beside the ridge the line is over open ground: its clearance is the eye's height above it (the sight line is level here).
  assert.equal(terrainClearance([ground, ridge], [50, 800, 40], [700, 800, 40]), 30);
});

test('the eye\'s own ground is not tested, an anchor with nothing under it is not hidden, and a short line is clear', () => {
  const ground = flat(0, 0, 1000, 10);
  // The camera's foot: a bump right at the eye does not count within SKIP, one further along does.
  const bump = flat(40, 490, 20, 200), further = flat(100, 490, 20, 200);
  assert.equal(terrainClearance([ground, bump], [50, 500, 40], [700, 500, 60]), terrainClearance([ground], [50, 500, 40], [700, 500, 60]));
  assert.ok(terrainClearance([ground, further], [50, 500, 40], [700, 500, 60]) < 0, 'a bump beyond the skip does hide');
  assert.equal(SKIP, 12);
  assert.ok(terrainClearance([ground, bump], [50, 500, 40], [51, 500, 41]) === Infinity, 'a line shorter than the skip is clear');
  assert.equal(terrainClearance([flat(5000, 5000, 100, 0)], [50, 500, 40], [700, 500, 60]), null, 'no grid under the line: unknown');
  assert.equal(terrainClearance([], [50, 500, 40], [700, 500, 60]), null);
});

test('a hidden tag shows again only past the dead band, and a shown tag hides only past it', () => {
  assert.equal(HYSTERESIS, 3);
  assert.equal(occludedAfter(undefined, -0.1), true, 'a first look hides what terrain covers');
  assert.equal(occludedAfter(undefined, 0.1), false);
  assert.equal(occludedAfter(false, -2.9), false, 'shown: blocked by less than the margin stays shown');
  assert.equal(occludedAfter(false, -3.1), true);
  assert.equal(occludedAfter(true, 2.9), true, 'hidden: cleared by less than the margin stays hidden');
  assert.equal(occludedAfter(true, 3.1), false);
  assert.equal(occludedAfter(true, null), false, 'unknown (no terrain drawn there) hides nothing');
  // A line grazing the ridge edge does not flip the tag back and forth.
  let was;
  const flips = [0.5, -0.5, 1, -1, 2, -2, 2.5].map(c => (was = occludedAfter(was, c)));
  assert.deepEqual(flips, [false, false, false, false, false, false, false]);
  was = undefined;
  assert.deepEqual([-1, 1, -1, 2.9, 3.5, -2, -3.5].map(c => (was = occludedAfter(was, c))), [true, true, true, true, false, false, true]);
});

test('verdicts are kept until the view or the tiles change, re-tested no faster than the interval, and a new tag is tested at once', () => {
  let time = 0, calls = [];
  const cache = createOcclusion({now: () => time});
  const sight = anchor => { calls.push(anchor[0]); return anchor[2]; };
  const wanted = [{key: 'a', anchor: [1, 0, -10]}, {key: 'b', anchor: [2, 0, 10]}];
  let result = cache.update(wanted, {stamp: 's1', sight});
  assert.deepEqual([...result.occluded], ['a']);
  assert.equal(result.pending, false);
  assert.deepEqual(calls, [1, 2]);
  // The same stamp: nothing is tested.
  cache.update(wanted, {stamp: 's1', sight});
  assert.equal(calls.length, 2);
  // The view moved, but 100 ms have not passed since the last test: the old verdicts stand and the caller is asked to draw again.
  time = 150;
  result = cache.update(wanted, {stamp: 's2', sight});
  assert.equal(calls.length, 4, 'the first pass after the tags appeared may refresh (it began at -Infinity)');
  time = 200;
  result = cache.update(wanted, {stamp: 's3', sight});
  assert.equal(calls.length, 4);
  assert.equal(result.pending, true);
  assert.deepEqual([...result.occluded], ['a']);
  // A tag that comes on screen is tested at once, even inside the interval.
  result = cache.update([...wanted, {key: 'c', anchor: [3, 0, -5]}], {stamp: 's3', sight});
  assert.deepEqual([...result.occluded].sort(), ['a', 'c']);
  assert.equal(calls.length, 5);
  assert.equal(result.pending, true, 'the others still wait for their re-test');
  // After the interval the re-test happens, once.
  time = 150 + MIN_INTERVAL;
  result = cache.update([...wanted, {key: 'c', anchor: [3, 0, -5]}], {stamp: 's3', sight});
  assert.equal(calls.length, 7, 'a and b again; c was tested a moment ago');
  assert.equal(result.pending, false);
  // A tag no longer wanted is forgotten.
  cache.update([wanted[1]], {stamp: 's3', sight});
  assert.deepEqual(Object.keys(cache.clearances), ['b']);
});

test('a verdict keeps the dead band across re-tests', () => {
  let time = 0, clearance = -1;
  const cache = createOcclusion({now: () => time});
  const wanted = [{key: 'a', anchor: [0, 0, 0]}];
  const ask = stamp => { time += 1000; return cache.update(wanted, {stamp, sight: () => clearance}).occluded.has('a'); };
  assert.equal(ask(1), true);
  clearance = 2; assert.equal(ask(2), true, 'cleared by 2 m: still hidden');
  clearance = 4; assert.equal(ask(3), false);
  clearance = -2; assert.equal(ask(4), false, 'blocked by 2 m: still shown');
  clearance = -4; assert.equal(ask(5), true);
});
