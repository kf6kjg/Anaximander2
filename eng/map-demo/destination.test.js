import assert from 'node:assert/strict';
import test from 'node:test';
import {GROUP_GAP, mainGroup, handoff, readViewFragment, viewFragment, worldDestination} from './destination.js';

const target = {x: 0, y: 0, localX: 255, localY: 0, z: 417};

test('destination survives a viewer switch with a fractional zoom over the western ocean', () => {
  const view = {x: -57.125, y: 130.5, zoom: 1.625};
  assert.deepEqual(readViewFragment(viewFragment(view, target)), {view, target});
  assert.deepEqual(worldDestination(target), {x: 255, y: 0});
});

test('invalid fragment discards an invalid destination while retaining a valid camera', () => {
  assert.equal(readViewFragment('#x=2&y=Infinity&zoom=0'), null);
  assert.deepEqual(readViewFragment('#x=2&y=3&zoom=0&destination=0,0,256,0,128'),
    {view: {x: 2, y: 3, zoom: 0}, target: null});
});

test('Firestorm handoff uses the configured authority and one escaped path segment', () => {
  const settings = {sample: false, gridAuthority: 'grid.example:8002'};
  assert.deepEqual(handoff({name: "Matériaux / 🌊 '", online: null}, target, settings), {
    url: 'hop://grid.example:8002/Mat%C3%A9riaux%20%2F%20%F0%9F%8C%8A%20%27/255/0/417',
  });
  for (const [region, config] of [
    [{name: 'Named', online: false}, settings],
    [{name: ''}, settings],
    [{name: 'Pelican'}, {...settings, sample: true}],
    [{name: 'Named'}, {...settings, gridAuthority: null}],
  ]) assert.ok(handoff(region, target, config).reason);
  assert.ok(handoff({name: 'Named'}, {...target, z: 10001}, settings).reason);
});

test('the maps open on the largest group of regions, not on the box round two far corners', () => {
  const at = (...pairs) => pairs.map(([x, y]) => ({x, y}));
  const box = regions => [Math.min(...regions.map(r => r.x)), Math.min(...regions.map(r => r.y)), Math.max(...regions.map(r => r.x)), Math.max(...regions.map(r => r.y))];
  const corner = at([0, 0], [0, 1], [1, 0], [1, 1], [2, 0]), isles = at([985, 986], [1000, 1000], [1016, 1016], [1000, 984], [1001, 1000], [1023, 1009]);
  assert.deepEqual(box(mainGroup([...corner, ...isles])), [985, 984, 1023, 1016]);
  assert.equal(mainGroup([...corner, ...isles]).length, 6);
  // GROUP_GAP apart is one group, one more is not, on either axis, across a cell's edge and below zero.
  assert.equal(mainGroup(at([15, 5], [15 + GROUP_GAP, 5])).length, 2);
  assert.equal(mainGroup(at([15, 5], [16 + GROUP_GAP, 5])).length, 1);
  assert.equal(mainGroup(at([5, -9], [5, -9 + GROUP_GAP])).length, 2);
  assert.equal(mainGroup(at([5, -9], [5, -8 + GROUP_GAP])).length, 1);
  // Equal groups: the south-western one, whatever order they come in; nothing in, nothing out; a region listed twice counts once.
  const pair = at([500, 500], [501, 500], [10, 900], [11, 900]);
  assert.deepEqual(box(mainGroup(pair)), [10, 900, 11, 900]);
  assert.deepEqual(box(mainGroup([...pair].reverse())), [10, 900, 11, 900]);
  assert.deepEqual(mainGroup([]), []);
  assert.deepEqual(box(mainGroup(at([1, 1], [1, 1], [1, 1], [90, 90], [91, 90]))), [90, 90, 91, 90]);
  // A large solid grid is one group, and is found in one pass.
  const many = [];
  for (let x = 0; x < 200; x++) for (let y = 0; y < 200; y++) many.push({x, y});
  assert.equal(mainGroup(many).length, 40000);
});
