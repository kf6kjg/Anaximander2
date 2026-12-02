import assert from 'node:assert/strict';
import test from 'node:test';
import {handoff, readViewFragment, viewFragment, worldDestination} from './destination.js';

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
