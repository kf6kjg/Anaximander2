import assert from 'node:assert/strict';
import test from 'node:test';
import {DEFAULT_WINDOW, createFrameWindow, createStatsOverlay, median, readoutLines, windowSize} from './view3d-stats.js';

// The frame-time readout behind /3d?stats, engine-free.

test('the median window size comes from ?stats=N, clamped, with a default', () => {
  assert.equal(windowSize('?stats'), DEFAULT_WINDOW);
  assert.equal(windowSize('?stats='), DEFAULT_WINDOW);
  assert.equal(windowSize('?stats=30'), 30);
  assert.equal(windowSize('?stats=1'), 2);
  assert.equal(windowSize('?stats=99999'), 600);
  assert.equal(windowSize('?stats=abc'), DEFAULT_WINDOW);
});

test('the median is the upper middle value and null for none', () => {
  assert.equal(median([]), null);
  assert.equal(median([5]), 5);
  assert.equal(median([9, 1, 5]), 5);
  assert.equal(median([4, 1, 3, 2]), 3);
});

test('only intervals between consecutive drawn frames count; idle spells and the first frame do not', () => {
  const w = createFrameWindow(4);
  w.sample(0, 0); // first sample: nothing to compare with
  w.sample(16, 1); // the first drawn frame: no interval yet
  w.sample(33, 2); // 17 ms
  w.sample(50, 3); // 17 ms
  assert.deepEqual([w.count, w.median], [2, 17]);
  w.sample(70, 3); // nothing drawn: a gap
  w.sample(5000, 3);
  w.sample(5016, 4); // the first frame after the gap is not an interval
  assert.equal(w.count, 2);
  w.sample(5100, 5); // 84 ms
  assert.equal(w.count, 3);
  assert.equal(w.max, 84);
  w.sample(5200, 6);
  w.sample(5300, 7);
  w.sample(5400, 8);
  assert.equal(w.count, 4, 'only the last four intervals are kept');
  assert.equal(w.median, 100);
  w.reset();
  assert.deepEqual([w.count, w.median, w.max], [0, null, null]);
});

test('the readout names the numbers it was given', () => {
  const lines = readoutLines({median: 25, count: 60, tier: 'off', loaded: 85, failed: 0, textures: 120, geometries: 77, heapBytes: 52428800});
  assert.deepEqual(lines, ['frame: 25.0 ms median (40 fps), last 60', 'reflections: off', 'tiles: 85 loaded', 'GL: 120 textures, 77 geometries; JS heap 50 MB']);
  const waiting = readoutLines({median: null, count: 0, tier: 'full', loaded: 3, failed: 2, textures: 0, geometries: 0, heapBytes: null});
  assert.match(waiting[0], /waiting/);
  assert.equal(waiting[2], 'tiles: 3 loaded, 2 failed');
  assert.equal(waiting[3], 'GL: 0 textures, 0 geometries');
});

test('the overlay measures from the page counter, writes a box, and removes itself', () => {
  const appended = [];
  const box = {className: '', text: '', attrs: {}, setAttribute(k, v) { this.attrs[k] = v; }, remove() { appended.length = 0; }, set textContent(v) { this.text = v; }, get textContent() { return this.text; }};
  const body = {dataset: {}};
  const container = {ownerDocument: {createElement: () => box, body}, append: element => appended.push(element)};
  let callback = null, cancelled = null, counter = 0;
  const anax3d = {get stats() { return {frames: counter, loaded: 7, failed: 0}; }, renderer: {info: {memory: {textures: 3, geometries: 4}}}, reflections: {tier: 'full'}};
  const stop = createStatsOverlay({anax3d, container, search: '?stats=10', requestFrame: cb => { callback = cb; return 42; }, cancelFrame: handle => { cancelled = handle; }});
  assert.deepEqual([appended.length, box.className, box.attrs['aria-hidden']], [1, 'stats-overlay', 'true']);
  for (let t = 0; t <= 2000; t += 20) { counter++; callback(t); }
  assert.match(box.text, /frame: 20\.0 ms median \(50 fps\), last 10/);
  assert.match(box.text, /reflections: full\ntiles: 7 loaded\nGL: 3 textures, 4 geometries/);
  assert.equal(body.dataset.statsMedian, '20.00');
  stop();
  assert.deepEqual([cancelled, appended.length], [42, 0]);
});
