import test from 'node:test';
import assert from 'node:assert/strict';
import {anaxTile, gridPosition, nativeMaxZoom, oceanCells, tileKey, tilePlan, wheelZoomDelta,
  WHEEL_ZOOM_PER_PIXEL, PINCH_ZOOM_PER_PIXEL, WHEEL_MAX_STEP} from './coordinates.js';
import {regionLabelLines} from './labels.js';

test('Leaflet negative image Y maps to the southwest grid origin at every zoom', () => {
  assert.deepEqual(anaxTile({z: 0, x: 1000, y: -1001}), {z: 1, x: 1000, y: 1000});
  assert.deepEqual(anaxTile({z: -1, x: 500, y: -501}), {z: 2, x: 1000, y: 1000});
  assert.deepEqual(anaxTile({z: -7, x: 7, y: -8}), {z: 8, x: 896, y: 896});
  assert.deepEqual(anaxTile({z: 0, x: 0, y: -1}), {z: 1, x: 0, y: 0});
});

test('clicks preserve X/Y and region boundaries without transposition or rounding', () => {
  assert.deepEqual(gridPosition({lat: 1001 * 256 - .1, lng: 1000 * 256 + 13.9}),
    {x: 1000, y: 1000, localX: 13, localY: 255});
  assert.deepEqual(gridPosition({lat: 1001 * 256, lng: 1001 * 256}),
    {x: 1001, y: 1001, localX: 0, localY: 0});
  assert.deepEqual(gridPosition({lat: -.1, lng: -.1}), {x: -1, y: -1, localX: 255, localY: 255});
});

const plan = (request, tiles) => tilePlan(request, tiles, new Map(tiles.map(t => [tileKey(t), t])));
test('missing ancestor composes children north-up without painting a child twice', () => {
  const southwest = {z: 1, x: 1000, y: 1000};
  const northeast = {z: 1, x: 1001, y: 1001};
  const pieces = plan({z: 2, x: 1000, y: 1000}, [southwest, northeast]);
  assert.deepEqual(pieces, [{tile: southwest, x: 0, y: 128, size: 128},
    {tile: northeast, x: 128, y: 0, size: 128}]);
  assert.deepEqual(plan({z: 3, x: 1000, y: 1000}, [{z: 2, x: 1000, y: 1000}, southwest]).length, 1);
});

test('missing child crops the correct northern or southern quadrant of its parent', () => {
  const parent = {z: 2, x: 1000, y: 1000};
  assert.deepEqual(plan({z: 1, x: 1000, y: 1000}, [parent]), [{tile: parent, x: 0, y: -256, size: 512}]);
  assert.deepEqual(plan({z: 1, x: 1001, y: 1001}, [parent]), [{tile: parent, x: -256, y: 0, size: 512}]);
  assert.deepEqual(plan({z: 1, x: 0, y: 0}, [parent]), []);
});

test('three-line region labels distinguish offline, zero users and unavailable data', () => {
  assert.deepEqual(regionLabelLines({name: 'Harbor', online: false, users: 0, rating: 'PG', x: 10, y: 20}),
    ['Harbor (offline)', '(0 - PG)', '10, 20']);
  assert.deepEqual(regionLabelLines({name: 'Harbor', online: true, users: 12, rating: 'Adult', x: 10, y: 20}),
    ['Harbor', '(12 - Adult)', '10, 20']);
  assert.deepEqual(regionLabelLines({x: 10, y: 20}), ['Unknown region', '(— - —)', '10, 20']);
  assert.deepEqual(regionLabelLines({name: '<script>bad()</script>', users: -1, x: 10, y: 20}),
    ['<script>bad()</script>', '(— - —)', '10, 20']);
});

test('magnified views crop the region tile, so 1024 px tiles stay sharp past zoom 0', () => {
  const region = {z: 1, x: 1000, y: 1000};
  // Leaflet zoom 2 covers a quarter region per tile: the south-west quarter of the region.
  const request = anaxTile({z: 2, x: 4000, y: -4001});
  assert.deepEqual(request, {z: -1, x: 1000, y: 1000});
  assert.deepEqual(plan(request, [region]), [{tile: region, x: 0, y: -768, size: 1024}]);
  // The north-east quarter is the opposite corner of the same image.
  const northeast = anaxTile({z: 2, x: 4003, y: -4004});
  assert.deepEqual(plan(northeast, [region]), [{tile: region, x: -768, y: 0, size: 1024}]);
  // A magnified view of a position with no tile has nothing to draw: ocean only.
  assert.deepEqual(plan(anaxTile({z: 2, x: 0, y: -1}), [region]), []);
});

test('ocean repeats once per region and is skipped when its cells are tiny', () => {
  assert.deepEqual(oceanCells({z: 1, x: 3, y: 4}), [{x: 0, y: 0, size: 256}]);
  assert.deepEqual(oceanCells({z: 2, x: 2, y: 2}).length, 4);
  assert.deepEqual(oceanCells({z: 2, x: 2, y: 2})[0], {x: 0, y: 128, size: 128});
  // Quarter-region request: one cell, offset into the repeating image.
  assert.deepEqual(oceanCells({z: -1, x: 3.25, y: 4.5}), [{x: -256, y: -256, size: 1024}]);
  assert.deepEqual(oceanCells({z: 5, x: 0, y: 0}), []);
});

test('native zoom follows the tile pixel size per 256 m region', () => {
  assert.equal(nativeMaxZoom(256), 0);
  assert.equal(nativeMaxZoom(512), 1);
  assert.equal(nativeMaxZoom(1024), 2);
  assert.equal(nativeMaxZoom(300), 0);
  assert.equal(nativeMaxZoom(4096), 3);
  assert.equal(nativeMaxZoom(64), 0);
});

test('a wheel notch zooms by under half a level, proportionally and in the right direction', () => {
  const notch = wheelZoomDelta({deltaY: -100});
  assert.ok(notch > 0.3 && notch <= 0.5, `notch ${notch}`);
  assert.equal(wheelZoomDelta({deltaY: 100}), -notch);
  // Trackpad: many small deltas add up to the same as one equal-sized notch.
  let total = 0;
  for (let i = 0; i < 50; i++) total += wheelZoomDelta({deltaY: -2});
  assert.ok(Math.abs(total - notch) < 1e-9);
  assert.ok(Math.abs(wheelZoomDelta({deltaY: -50}) - notch / 2) < 1e-9);
  assert.equal(wheelZoomDelta({deltaY: 0}), 0);
  assert.equal(wheelZoomDelta({deltaY: NaN}), 0);
  assert.ok(Math.abs(WHEEL_ZOOM_PER_PIXEL * 100 - notch) < 1e-9);
});

test('line and page deltas are normalised, pinch is more sensitive and one event is capped', () => {
  // Three lines is a notch (Firefox on Linux), whatever the pixel size.
  assert.ok(Math.abs(wheelZoomDelta({deltaY: -3, deltaMode: 1}) - wheelZoomDelta({deltaY: -100})) < 1e-9);
  assert.equal(wheelZoomDelta({deltaY: -1, deltaMode: 2}, 500), WHEEL_MAX_STEP); // a page is capped
  assert.ok(Math.abs(wheelZoomDelta({deltaY: -1, deltaMode: 2}, 100) - 0.4) < 1e-9);
  assert.ok(Math.abs(wheelZoomDelta({deltaY: -10, ctrlKey: true}) - 10 * PINCH_ZOOM_PER_PIXEL) < 1e-9);
  assert.equal(wheelZoomDelta({deltaY: -100000}), WHEEL_MAX_STEP);
  assert.equal(wheelZoomDelta({deltaY: 100000}), -WHEEL_MAX_STEP);
});
