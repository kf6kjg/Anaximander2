import test from 'node:test';
import assert from 'node:assert/strict';
import {anaxTile, gridPosition, tileKey, tilePlan} from './coordinates.js';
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
