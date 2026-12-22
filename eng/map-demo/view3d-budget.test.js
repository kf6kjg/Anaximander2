import test from 'node:test';
import assert from 'node:assert/strict';
import {readdir} from 'node:fs/promises';
import {DESKTOP_MAX_MIB, DESKTOP_MIB, FIRST_GUESS, HARD_SHARE, MIB, MOVING_SHARE, PIN_MAX_MIB, SETTLE_MS, TOUCH_MIB, chooseBudget, detailRungs, detailState, detailStep, fitToBudget,
  loadOrder, modelBytes, tileWeights, tilesAt} from './view3d-budget.js';

test('the budget follows the device, never under the library\'s own limit, and ?tileBudget= pins it', () => {
  const mib = options => { const {bytes, source} = chooseBudget(options); return [bytes / MIB, source]; };
  assert.equal(TOUCH_MIB * MIB, 0.4 * 2 ** 30, 'the limit of 3DTilesRendererJS, so a view that fitted it still fits');
  assert.deepEqual(mib({touch: true}), [TOUCH_MIB, 'touch']);
  assert.deepEqual(mib({touch: true, deviceMemory: 8}), [TOUCH_MIB, 'touch'], 'a phone stays at the phone\'s budget however much memory it reports');
  assert.deepEqual(mib({}), [DESKTOP_MIB, 'desktop'], 'Firefox and Safari do not say');
  assert.deepEqual(mib({deviceMemory: 8}), [1536, 'memory']);
  assert.deepEqual(mib({deviceMemory: 4}), [768, 'memory']);
  assert.deepEqual(mib({deviceMemory: 0.5}), [TOUCH_MIB, 'memory']);
  assert.deepEqual(mib({deviceMemory: 64}), [DESKTOP_MAX_MIB, 'memory']);
  assert.deepEqual(mib({pinned: '200', touch: true, deviceMemory: 8}), [200, 'url']);
  assert.deepEqual(mib({pinned: '0.25'}), [0.25, 'url']);
  assert.deepEqual(mib({pinned: '1e9'}), [PIN_MAX_MIB, 'url']);
  for (const pinned of ['', ' ', 'much', '0', '-5', 'NaN', 'Infinity', null]) assert.equal(chooseBudget({pinned}).source, 'desktop', `not a budget: ${pinned}`);
});

test('the rungs go from the usual detail to the root\'s children alone', () => {
  const rungs = detailRungs(8);
  assert.deepEqual(rungs[0], {errorTarget: 8, maxDepth: Infinity});
  assert.equal(rungs.at(-1).maxDepth, 2);
  rungs.slice(1).forEach((rung, i) => assert.ok(rung.errorTarget > rungs[i].errorTarget || rung.maxDepth < rungs[i].maxDepth));
});

test('an unseen tile weighs what others of its kind did, at least the lightest, and a first guess before any', () => {
  const w = tileWeights();
  assert.equal(w.expected({name: 'a', kind: 1}), FIRST_GUESS);
  assert.equal(w.atLeast({name: 'a', kind: 1}), 0);
  w.learn('a', 10, 1); w.learn('b', 20, 1); w.learn('c', 90, 2); w.learn('a', 999, 1); w.learn('d', 0, 1);
  assert.equal(w.size, 3);
  assert.equal(w.expected({name: 'a', kind: 1}), 10, 'a seen tile is exact');
  assert.equal(w.expected({name: 'z', kind: 1}), 15);
  assert.equal(w.expected({name: 'z', kind: 2}), 90);
  assert.equal(w.expected({name: 'z', kind: 3}), 40);
  assert.equal(w.atLeast({name: 'z', kind: 2}), 10);
});

// Two regions' worth of tree for the state machine alone: a root over one coarse tile over four fine ones.
const small = ({loaded = true, inView = true} = {}) => ({name: null, kind: 1, error: Infinity, depth: 0, inView: true, loaded: true, children: [
  {name: 'coarse', kind: 1, error: 100, depth: 1, inView: true, loaded: true, children: inView
    ? ['a', 'b', 'c', 'd'].map(name => ({name, kind: 1, error: 0, depth: 2, inView: true, loaded, children: null})) : null}]});
const known = bytes => { const w = tileWeights(); for (const name of ['coarse', 'a', 'b', 'c', 'd']) w.learn(name, bytes); return w; };

test('the detail comes down at once, and goes back up only when the camera is still or there is plenty of room', () => {
  const rungs = detailRungs(8), weights = known(10), step = (state, options) => detailStep(state, {root: small(), rungs, weights, ...options});
  let s = step(detailState(), {now: 0, budget: 50, moving: true});
  assert.deepEqual([s.rung, s.settled], [0, true], '50 bytes hold all five tiles');
  s = step(s, {now: 16, budget: 49, moving: true});
  assert.ok(s.rung > 0 && rungs[s.rung].errorTarget >= 100, 'one byte short: the coarse tile alone');
  assert.equal(s.settled, false);
  const down = s.rung;
  s = step(s, {now: 32, budget: 50, moving: true});
  assert.equal(s.rung, down, 'it fits again, but only just, and the camera moves');
  s = step(s, {now: 32 + SETTLE_MS - 1, budget: 50});
  assert.equal(s.rung, down, 'not still for long enough');
  s = step(s, {now: 32 + SETTLE_MS, budget: 50});
  assert.ok(s.rung < down);
  while (s.rung > 0) { const before = s.rung; s = step(s, {now: 2000, budget: 50}); assert.ok(s.rung < before, 'and on to the usual detail'); }
  assert.ok(s.settled);
  s = step({rung: down, stillSince: 0, settled: false}, {now: 16, budget: 50 / MOVING_SHARE, moving: true});
  assert.ok(s.rung < down, 'with room to spare it does not wait for the camera');
});

test('a finer view is tried only once the present one is in, and settles where nothing finer can fit', () => {
  const rungs = detailRungs(8), at = {rung: 8, stillSince: 0, settled: false};
  const lone = tileWeights();
  lone.learn('coarse', 10);
  const absent = small();
  absent.children[0].loaded = false;
  assert.deepEqual(detailStep(at, {now: 9999, root: absent, rungs, budget: 50, weights: lone}), at);
  assert.equal(detailStep(at, {now: 9999, root: small({loaded: false}), rungs, budget: 50, weights: lone}).rung, 7, 'unseen tiles count as the lightest: worth a try');
  assert.deepEqual(detailStep(at, {now: 9999, root: small(), rungs, budget: 49, weights: known(10)}), {rung: 8, stillSince: 0, settled: true});
});

test('tiles are ordered by what their arrival changes, siblings together', () => {
  const tile = (depth, error, parent, extra = {}) => ({parent, internal: {depth}, traversal: {used: true, error, distanceFromCamera: 1, ...extra}});
  const root = tile(0, Infinity, null), near = tile(1, 900, root), far = tile(1, 2, root), child = tile(2, 450, near), sibling = tile(2, 3, near), deep = tile(3, 0, child);
  const order = [deep, sibling, far, child, near].sort((a, b) => -loadOrder(a, b));
  assert.deepEqual(order, [near, far, child, sibling, deep], 'the far child of the root before every finer tile');
  assert.ok(loadOrder(far, tile(1, 900, root, {used: false})) > 0);
  assert.ok(loadOrder({...deep, priority: 1}, near) > 0);
});

// The rest runs against the library itself: its core (traversal, cache and queues) needs no engine. The world is a quadtree of flat tiles, as the
// renderer writes: an empty root over a wide tile and, far away, a small one, the shape that drew nothing (a sibling the view never sees, asked for last).
const build = new URL('./vendor/3d-tiles-renderer/build/', import.meta.url);
async function libraryCore() {
  for (const name of (await readdir(build)).filter(name => /^renderer-.*\.js$/.test(name))) {
    let module;
    try { module = await import(new URL(name, build)); } catch { continue; } // the half that imports three.js
    const found = Object.values(module).find(value => typeof value === 'function' && value.prototype?.requestTileContents);
    if (found) return found;
  }
  throw new Error('3DTilesRendererJS has no engine-free core any more: these tests need another way in');
}
let frames = [];
globalThis.requestAnimationFrame = callback => { frames.push(callback); return frames.length; };
globalThis.cancelAnimationFrame = () => {};
globalThis.window ??= {location: {href: 'http://map.test/3d'}};
const Core = await libraryCore();

const KB = 1000;
/** A tile of `side` metres at (x, y), split down to 256 m; every tenth weighs five times the others. */
function quad(x, y, side, count = {n: 0}) {
  const bytes = count.n++ % 10 === 3 ? 50 * KB : 10 * KB;
  return {geometricError: side > 256 ? side / 32 : 0, content: {uri: `${side}-${x}-${y}.glb`}, boundingVolume: {}, extras: {x, y, side, bytes},
    children: side > 256 ? [[0, 0], [1, 0], [0, 1], [1, 1]].map(([i, j]) => quad(x + i * side / 2, y + j * side / 2, side / 2, count)) : []};
}
const world = () => ({asset: {version: '1.1'}, geometricError: 4096, root: {geometricError: 2048, refine: 'REPLACE', boundingVolume: {}, extras: {x: -1e6, y: -1e6, side: 2e6},
  children: [quad(0, 0, 8192), {geometricError: 0, content: {uri: 'far.glb'}, boundingVolume: {}, extras: {x: -9e5, y: -9e5, side: 256, bytes: 10 * KB}, children: []}]}});

/** The library over that world: `view` {x, y, z, half} is an eye looking down on a square. `run` draws frames until all is quiet. */
class World extends Core {
  constructor() {
    super('http://map.test/tileset.json');
    this.listeners = {};
    this.cameras = [];
    this.cameraMap = new Map();
    this.view = null;
    this.fetched = [];
    this.now = 0;
    this.maxTilesProcessed = Infinity; // read the whole tree at once, as a map of a few hundred regions is
    this.registerPlugin({name: 'TEST_WORLD', fetchData: async url => {
      if (url.endsWith('.json')) return world();
      this.fetched.push(url.split('/').pop());
      for (let i = 0; i < (url.endsWith('far.glb') ? 40 : 3); i++) await new Promise(resolve => setImmediate(resolve)); // a few frames on the way, the far one more
      return {};
    }});
  }
  addEventListener(type, listener) { (this.listeners[type] ??= []).push(listener); }
  dispatchEvent(event) { for (const listener of this.listeners[event.type] ?? []) listener(event); }
  async parseTile(data, tile) {
    tile.engineData.scene = {};
    this.resourceTracker.track(tile, tile.engineData.scene, {label: 'texture', bytes: tile.extras.bytes});
  }
  calculateTileViewError(tile, out) {
    const {x, y, side} = tile.extras, v = this.view, off = (at, low) => Math.max(low - at, 0, at - low - side);
    const distance = Math.hypot(off(v.x, x), off(v.y, y), v.z);
    out.inView = x < v.x + v.half && x + side > v.x - v.half && y < v.y + v.half && y + side > v.y - v.half;
    out.error = tile.geometricError * 1000 / distance;
    out.distanceFromCamera = distance;
  }
  look(view) {
    this.view = view;
    const camera = {matrixWorld: {elements: [view.x, view.y, view.z]}, projectionMatrix: {elements: [view.half]}};
    this.cameras = [camera];
    this.cameraMap = new Map([[camera, {x: 1000, y: 1000}]]);
  }
  async frame() {
    this.now += 16;
    this.fitting?.update(this.now);
    this.update();
    for (const callback of frames.splice(0)) callback();
    await new Promise(resolve => setImmediate(resolve));
  }
  get quiet() {
    const s = this.stats;
    return Boolean(this.root) && s.queued + s.downloading + s.parsing + s.refused === 0 && !(this.fitting && !this.fitting.settled);
  }
  async run({least = 5, most = 2000, each = null} = {}) {
    let still = 0;
    for (let i = 0; i < most; i++) {
      await this.frame();
      each?.();
      still = this.quiet ? still + 1 : 0;
      if (still >= least) return i;
    }
    throw new Error(`not quiet after ${most} frames: ${JSON.stringify({...this.stats, ...this.fitting?.stats})}`);
  }
  get drawn() { return [...this.activeTiles].filter(tile => tile.engineData.scene).map(tile => tile.extras); }
  /** The points of the view with ground under them where nothing is drawn. */
  get holes() {
    const {x, y, half} = this.view, drawn = this.drawn, holes = [];
    for (let i = 0; i < 21; i++) for (let j = 0; j < 21; j++) {
      const p = [x + half * (i / 10.5 - 0.95), y + half * (j / 10.5 - 0.95)];
      if (p.some(c => c < 0 || c >= 8192)) continue;
      if (!drawn.some(t => p[0] >= t.x && p[0] < t.x + t.side && p[1] >= t.y && p[1] < t.y + t.side)) holes.push(p);
    }
    return holes;
  }
  get finest() { return Math.min(...this.drawn.filter(t => t.x >= 0).map(t => t.side)); }
}
/** The library's own way: a cache with a limit, and nothing that heeds it. */
function ownCache(tiles, bytes) {
  const {unloadPriorityCallback} = tiles.lruCache;
  tiles.lruCache = Object.assign(new tiles.lruCache.constructor(), {minBytesSize: bytes * 0.75, maxBytesSize: bytes, unloadPriorityCallback});
}
const BASE = 8, WIDE = {x: 4000, y: 4000, z: 1500, half: 1800}, NEAR = {x: 900, y: 900, z: 300, half: 60};
function held(budget, weights = tileWeights()) {
  const tiles = new World();
  tiles.fitting = fitToBudget(tiles, {budget, base: BASE, weights});
  return tiles;
}

// ADR 0095: a tile is read for longer now that its pictures are uploaded before it is shown.
test('a tile dropped while it is still being read teaches nothing: it holds only a part of its weight then', async () => {
  const weights = tileWeights(), learnt = [], tiles = held(Infinity, {...weights, learn: name => learnt.push(name)});
  let parsed;
  tiles.parseTile = async (data, tile) => {
    tile.engineData.scene = {};
    tiles.resourceTracker.track(tile, tile.engineData.scene, {label: 'texture', bytes: 1}); // its terrain is in, its structures are not
    await new Promise(resolve => { if (parsed) resolve(); else parsed = [tile, resolve]; });
  };
  tiles.look(NEAR);
  for (let i = 0; i < 30 && !parsed; i++) await tiles.frame();
  const [tile, finish] = parsed, uri = tile.content.uri;
  assert.equal(tile.internal.loadingState, 3);
  tiles.lruCache.remove(tile);
  assert.ok(!learnt.includes(uri), `${uri} was dropped with only its terrain in`);
  finish();
  await tiles.run();
  assert.ok(learnt.includes(uri), 'read again to the end, it is known');
});

test('a tile the cache would throw away as it arrives goes before its pictures are uploaded, and its whole weight is remembered', () => {
  const weights = tileWeights(), tiles = held(100 * KB, weights), cache = tiles.lruCache, removed = [];
  cache.maxBytesSize = 100 * KB;
  cache.remove = tile => removed.push(tile);
  const tile = (uri, extra = {}) => ({content: {uri}, internal: {loadingState: 3, bytesUsed: 0, ...extra}});
  assert.equal(tiles.fitting.arrive(tile('light'), 90 * KB), true);
  assert.equal(tiles.fitting.arrive(tile('heavy'), 100 * KB), false);
  assert.equal(weights.atLeast({name: 'heavy'}), 100 * KB);
  // Two contents: judged with the last, by their sum; a second read of the tile starts anew.
  const two = tile('two', {extraUris: ['structures'], anaxContent: 0});
  for (const [second, fits] of [[30 * KB, true], [60 * KB, false]]) {
    two.internal.anaxContent = 0;
    assert.equal(tiles.fitting.arrive(two, 50 * KB), true);
    two.internal.anaxContent = 1;
    assert.equal(tiles.fitting.arrive(two, second), fits);
  }
  assert.equal(weights.atLeast({name: 'two'}), 110 * KB);
  assert.deepEqual(removed.map(t => t.content.uri), ['heavy', 'two']);
  assert.equal(tiles.fitting.arrive(tile('known', {bytesUsed: 100 * KB}), 100 * KB), true, 'the library keeps one whose weight it has set aside');
  cache.maxBytesSize = Infinity;
  assert.equal(tiles.fitting.arrive(tile('needed'), 1000 * KB), true, 'nothing is refused while the grid is not covered');
});

test('a model weighs each geometry and each picture once, whatever shows them', () => {
  const picture = (bytes, source = {}) => ({isTexture: true, bytes, source}), shared = {}, geometry = {bytes: 10.4};
  const meshes = [{geometry, material: {map: picture(100, shared), name: 'a'}}, {geometry, material: {map: picture(999, shared), light: picture(7)}, userData: {structuralMetadata: {textures: [null, picture(3)]}}},
    {geometry: {bytes: 5}, userData: {meshFeatures: {textures: [picture(1)]}}}, {}];
  assert.equal(modelBytes({traverse: visit => meshes.forEach(visit)}, {geometryBytes: g => g.bytes, textureBytes: t => t.bytes}), 10 + 100 + 7 + 3 + 5 + 1);
});

test('the library alone draws nothing when its cache fills before the root\'s far child, and calls itself done', async () => {
  const tiles = new World();
  ownCache(tiles, 400 * KB);
  tiles.errorTarget = BASE;
  tiles.look(WIDE);
  for (let i = 0; i < 60; i++) await tiles.frame();
  const s = tiles.stats;
  assert.equal(s.queued + s.downloading + s.parsing, 0);
  assert.ok(s.refused > 0);
  assert.deepEqual(tiles.drawn, [], 'if this fails the library no longer has the defect the budget is there for');
});

test('the tiles expected at each rung are the ones the library asks for', async () => {
  for (const view of [WIDE, NEAR, {x: 8300, y: 300, z: 700, half: 900}]) for (const rung of detailRungs(BASE)) {
    const tiles = new World();
    ownCache(tiles, Infinity);
    Object.assign(tiles, rung);
    tiles.registerPlugin({preprocessNode: tile => { if (!tile.content) tile.geometricError = Infinity; }});
    tiles.look(view);
    await tiles.run();
    const seen = {};
    const lookAt = tile => {
      tiles.calculateTileViewErrorWithPlugin(tile, seen);
      const {inView, error} = seen;
      return {name: tile.content?.uri ?? null, error, depth: tile.internal.depth, inView, children: tile.children.length ? tile.children.map(lookAt) : null};
    };
    const used = [];
    tiles.traverse(tile => { if (tile.internal.loadingState === 4) used.push(tile.content.uri); return false; });
    assert.deepEqual(tilesAt(lookAt(tiles.root), rung).wanted.map(tile => tile.name).sort(), used.sort(), JSON.stringify({view, rung}));
  }
});

test('a view that fits is drawn at the usual detail, with nothing else changed', async () => {
  const free = held(Infinity);
  free.look(WIDE);
  await free.run();
  const need = free.fitting.stats.tileBytes;
  assert.deepEqual([free.fitting.stats.detail, free.errorTarget, free.maxDepth], ['full', BASE, Infinity]);
  assert.equal(free.finest, 256);
  // Just enough: whatever it expected of tiles it had not seen, it ends at the same picture.
  const exact = held(need);
  exact.look(WIDE);
  await exact.run();
  assert.deepEqual([exact.fitting.stats.detail, exact.errorTarget], ['full', BASE]);
  assert.deepEqual(exact.drawn.map(t => [t.x, t.y, t.side]).sort(), free.drawn.map(t => [t.x, t.y, t.side]).sort());
});

test('a view that does not fit is drawn coarser everywhere, never with a hole, however small the budget', async () => {
  const free = held(Infinity);
  free.look(WIDE);
  await free.run();
  const need = free.fitting.stats.tileBytes;
  let coarser = 256;
  for (const share of [0.99, 0.7, 0.4, 0.2, 0.05, 1e-6]) {
    const tiles = held(need * share), changes = [];
    let covered = false; // whether the root's children were in when the last frame was drawn
    tiles.look(WIDE);
    await tiles.run({each: () => {
      if (covered) assert.deepEqual(tiles.holes, [], `share ${share}: a hole while loading`);
      covered ||= Boolean(tiles.root?.children.every(tile => tile.internal?.loadingState === 4));
      if (changes.at(-1) !== tiles.errorTarget) changes.push(tiles.errorTarget);
    }});
    const {detail, tileBytes, maxDepth} = tiles.fitting.stats;
    assert.equal(detail, 'reduced');
    assert.equal(tiles.stats.refused, 0, 'nothing it asks for is refused once it has settled');
    assert.deepEqual(tiles.holes, []);
    assert.ok(tileBytes <= need * share || maxDepth === 2, `share ${share}: ${tileBytes} of ${need * share}`);
    assert.ok(tiles.finest >= coarser, 'a smaller budget never draws finer');
    coarser = tiles.finest;
    const times = {};
    for (const name of tiles.fetched) times[name] = (times[name] ?? 0) + 1;
    assert.ok(Math.max(...Object.values(times)) <= 2, `share ${share}: no tile fetched over and over: ${JSON.stringify(times)}`);
    // Settled means settled: a second of frames later nothing has been fetched, dropped or changed.
    const before = [tiles.fetched.length, tiles.errorTarget, tiles.stats.loaded];
    for (let i = 0; i < 80; i++) await tiles.frame();
    assert.deepEqual([tiles.fetched.length, tiles.errorTarget, tiles.stats.loaded], before);
    // It starts where the first guess puts it, climbs, and steps back only from a rung that proved too much.
    assert.ok(changes.filter((target, i) => i > 0 && target > changes[i - 1]).length <= 2, JSON.stringify(changes));
  }
  assert.equal(coarser, 8192, 'the last resort is the root\'s children, which are never refused');
});

test('the detail comes back when the view gets cheaper, and a trembling camera does not make it flicker', async () => {
  const weights = tileWeights(), free = held(Infinity, weights);
  free.look(WIDE);
  await free.run();
  const budget = free.fitting.stats.tileBytes * 0.6;
  const tiles = held(budget, weights);
  tiles.look(WIDE);
  await tiles.run();
  assert.equal(tiles.fitting.stats.detail, 'reduced');
  const fetched = tiles.fetched.length;
  let changes = 0, last = tiles.errorTarget, most = 0;
  for (let i = 0; i < 200; i++) {
    tiles.look({...WIDE, x: WIDE.x + (i % 2 ? 3 : -3)});
    await tiles.frame();
    assert.deepEqual(tiles.holes, []);
    if (tiles.errorTarget !== last) { changes++; last = tiles.errorTarget; }
    most = Math.max(most, tiles.fitting.stats.tileBytes);
  }
  assert.ok(changes <= 1, `${changes} changes of detail`);
  assert.ok(tiles.fetched.length - fetched <= 2, `${tiles.fetched.length - fetched} tiles fetched again`);
  assert.ok(most <= budget * HARD_SHARE);
  tiles.look(NEAR);
  await tiles.run();
  assert.deepEqual([tiles.fitting.stats.detail, tiles.errorTarget, tiles.finest], ['full', BASE, 256]);
  assert.deepEqual(tiles.holes, []);
  tiles.look(WIDE);
  await tiles.run({each: () => assert.deepEqual(tiles.holes, [])});
  assert.equal(tiles.fitting.stats.detail, 'reduced');
});

test('a new tileset loads beside the one on screen: neither takes the other\'s room', async () => {
  const old = held(Infinity);
  old.look(WIDE);
  await old.run();
  const need = old.fitting.stats.tileBytes, shown = held(need), next = held(need);
  for (const tiles of [shown, next]) { tiles.look(WIDE); await tiles.run(); }
  assert.deepEqual([shown.fitting.stats.detail, next.fitting.stats.detail], ['full', 'full']);
  assert.deepEqual(shown.holes, []);
  assert.deepEqual(next.holes, []);
});

test('from very far away the root still gives way to its children', async () => {
  const tiles = held(Infinity);
  tiles.look({x: 4000, y: 4000, z: 3e6, half: 2e6});
  await tiles.run();
  assert.deepEqual(tiles.drawn.map(t => t.side).sort((a, b) => a - b), [256, 8192]);
  assert.equal(tiles.errorTarget, BASE);
});
