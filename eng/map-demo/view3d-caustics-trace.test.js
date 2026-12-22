import assert from 'node:assert/strict';
import test from 'node:test';
import {CAUSTIC_ARRAY_LAYERS, causticArrayBytes, causticArrayLayer, causticPatterns} from './view3d-caustics.js';
import {TRACE_SLICE_MS, traceCaustics} from './view3d-caustics-trace.js';

const size = 16, rgb = Uint8Array.from({length: size * size * 3}, (_, i) => (i % 3 === 2 ? 250 : 128 + Math.round(40 * Math.sin(i * 0.7)))), request = {rgb, size, sun: [0.28, 0, 0.96], lean: [2, 2]};
const quiet = t => t.mock.method(console, 'info', () => {});

/** A worker that runs the real worker's module body in this thread. */
async function worker(behave = {}) {
  const self = {}, seen = {terminated: 0, transferred: null};
  globalThis.self = self;
  await import('./view3d-caustics-worker.js');
  const {onmessage} = globalThis.self.onmessage ? globalThis.self : worker.kept;
  worker.kept = {onmessage};
  delete globalThis.self;
  return {seen, make: () => {
    const made = {terminate() { seen.terminated++; }, postMessage(data) {
      if (behave.silent) return;
      if (behave.fails) { setImmediate(() => made.onerror({message: behave.fails})); return; }
      globalThis.self = {postMessage: (answer, buffers) => { seen.transferred = buffers; setImmediate(() => made.onmessage({data: structuredClone(answer)})); }};
      void onmessage({data: structuredClone(behave.data ?? data)});
    }};
    return made;
  }};
}

test('the worker, the page\'s slices and one uninterrupted trace give the same bytes', async t => {
  quiet(t);
  const whole = await causticPatterns(rgb, size, request), {make, seen} = await worker();
  const there = await traceCaustics(request, {make});
  assert.equal(there.worker, true);
  assert.deepEqual([there.patterns, there.bytes], [whole, causticArrayBytes(rgb, size, whole)]);
  assert.equal(seen.terminated, 1, 'the worker goes when it is done');
  assert.equal(new Set(seen.transferred).size, seen.transferred.length);
  assert.equal(seen.transferred.length, 1 + whole.layers.reduce((n, layer) => n + layer.brackets.reduce((m, b) => m + b.levels.length, 0), 0), 'every buffer is handed over, not copied');
  const here = await traceCaustics(request, {make: null});
  assert.equal(here.worker, false);
  assert.deepEqual([here.patterns, here.bytes], [there.patterns, there.bytes]);
});

test('without a worker, with one that fails, is refused or never answers, the page traces in slices', async t => {
  quiet(t);
  for (const make of [(await worker({fails: 'blocked'})).make, () => { throw new Error('refused by the policy'); }, (await worker({silent: true})).make, (await worker({data: {rgb, size, sun: request.sun}})).make]) {
    let time = 0, rests = 0;
    const got = await traceCaustics(request, {make, patience: 20, now: () => (time += 1), rest: async () => { rests++; }});
    assert.equal(got.worker, false);
    assert.ok(got.patterns);
    assert.ok(rests > 3, `${rests} pauses of the page's own, at most ${TRACE_SLICE_MS} ms apart`);
  }
});

test('a trace overtaken by another stops; a map that allows no patterns gives none', async () => {
  let calls = 0;
  assert.equal(await traceCaustics(request, {make: null, stale: () => ++calls > 5}), null);
  assert.equal(calls, 6);
  assert.equal((await traceCaustics({...request, sun: [1, 0, 0]}, {make: null})).patterns, null);
});

test('the array\'s bytes: the normal map bottom row first with full alpha, then each pattern; the map alone without patterns', async () => {
  const patterns = await causticPatterns(rgb, size, request), bytes = causticArrayBytes(rgb, size, patterns), layer = size * size * 4;
  assert.equal(bytes.length, layer * CAUSTIC_ARRAY_LAYERS);
  assert.deepEqual([...bytes.subarray(0, 4)], [...rgb.subarray((size - 1) * size * 3, (size - 1) * size * 3 + 3), 255]);
  assert.deepEqual(bytes.subarray(layer * causticArrayLayer(1, 2), layer * (causticArrayLayer(1, 2) + 1)), patterns.layers[1].brackets[2].levels[0]);
  assert.deepEqual(causticArrayBytes(rgb, size, null), bytes.subarray(0, layer));
});
