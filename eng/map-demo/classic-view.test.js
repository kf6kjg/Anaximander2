import test from 'node:test';
import assert from 'node:assert/strict';
import {anchoredView, boundedCenter, fittedView, projectPoint, rasterPlan, viewBounds, worldPoint} from './classic-view.js';
import {tileKey} from './coordinates.js';

const near = (actual, expected) => assert.ok(Math.abs(actual - expected) < 1e-8,
  `expected ${actual} to equal ${expected}`);

test('fractional camera projects grid metres north-up in CSS pixels and round trips', () => {
  const camera = {x: 256170, y: 120, zoom: 1.25};
  const point = projectPoint(camera, 975, 610, 256180, 130);
  near(point.x, 487.5 + 10 * 2 ** 1.25);
  near(point.y, 305 - 10 * 2 ** 1.25);
  const world = worldPoint(camera, 975, 610, point.x, point.y);
  near(world.x, 256180); near(world.y, 130);
  const bounds = viewBounds(camera, 975, 610);
  const nw = projectPoint(camera, 975, 610, bounds.west, bounds.north);
  near(nw.x, 0); near(nw.y, 0);
});

test('fit keeps zero edges, symmetric padding, small screens and a maximum zoom', () => {
  const bounds = {west: 0, south: 0, east: 512, north: 1024};
  const fit = fittedView(bounds, 1100, 682, 2);
  assert.deepEqual(fit, {x: 256, y: 512, zoom: -1});
  assert.equal(projectPoint(fit, 1100, 682, 0, 1024).y, 85);
  assert.equal(fittedView(bounds, 1100, 768, -3).zoom, -3);
  assert.ok(Number.isFinite(fittedView(bounds, 95, 99, 2).zoom));
});

test('pointer anchored zoom keeps the grabbed world point beneath a moving pinch midpoint', () => {
  const view = {x: 10485, y: 220, zoom: -1.25};
  const anchor = worldPoint(view, 900, 750, 120, 660);
  for (const focus of [{x: 120, y: 660}, {x: 141.5, y: 680}]) {
    const next = anchoredView(anchor, focus, 1.75, 900, 750);
    const screen = projectPoint(next, 900, 750, anchor.x, anchor.y);
    near(screen.x, focus.x); near(screen.y, focus.y);
  }
});

test('camera bounds keep ocean padding and recenter an oversized viewport', () => {
  const extent = {west: 0, south: 0, east: 256, north: 256};
  assert.deepEqual(boundedCenter({x: -400, y: 200, zoom: 1}, extent, 512, 512),
    {x: -128, y: 200, zoom: 1});
  assert.deepEqual(boundedCenter({x: -400, y: 200, zoom: -1}, extent, 512, 512),
    {x: 128, y: 128, zoom: -1});
});

test('raster uses exact cells, crops ancestors to missing cells, leaves empty space for ocean', () => {
  const base = {z: 1, x: 0, y: 0}, parent = {z: 2, x: 0, y: 0};
  const tiles = [parent, base];
  const index = new Map(tiles.map(tile => [tileKey(tile), tile]));
  assert.deepEqual(rasterPlan({z: 1, left: 0, right: 3, bottom: 0, top: 1}, tiles, index), [
    {tile: base, west: 0, south: 0, east: 256, north: 256},
    {tile: parent, west: 256, south: 0, east: 512, north: 256}
  ]);
  assert.deepEqual(rasterPlan({z: 3, left: 0, right: 1, bottom: 0, top: 1}, tiles, index), [
    {tile: parent, west: 0, south: 0, east: 512, north: 512}
  ]);
});
