import assert from 'node:assert/strict';
import test from 'node:test';
import {readFile} from 'node:fs/promises';
import {MAX_SIDE, TARGETS, chooseTarget, createTranscoder, emptyLevels, ktx2Header, levelBytes, levelStrips} from './view3d-ktx2.js';

// 16 x 8 texels, left half dark blue and right half orange, as the server writes it (UASTC level 1, five levels, Zstandard): Ktx2TileTests.TheBrowserKtx2FixtureIsCurrent.
const FIXTURE = new URL('./testdata/two-colours.ktx2', import.meta.url);
const fixture = async () => new Uint8Array(await readFile(FIXTURE));

test('the best block format the card offers is taken, BC7 before ASTC, and plain texels where there is none', () => {
  const offers = (...names) => chooseTarget(name => names.includes(name)).name;
  assert.equal(offers('WEBGL_compressed_texture_astc', 'EXT_texture_compression_bptc', 'WEBGL_compressed_texture_s3tc'), 'BC7');
  assert.equal(offers('WEBGL_compressed_texture_etc', 'WEBGL_compressed_texture_astc'), 'ASTC');
  assert.equal(offers('WEBGL_compressed_texture_etc'), 'ETC2');
  assert.equal(offers('WEBGL_compressed_texture_s3tc'), 'BC1');
  assert.equal(offers(), 'RGBA');
  // A picture with alpha keeps it: the same format where that has it, the older ones' larger form otherwise.
  const clear = name => { const {name: format, blockBytes} = chooseTarget(offered => offered === name, true); return [format, blockBytes]; };
  assert.deepEqual([clear('EXT_texture_compression_bptc'), clear('WEBGL_compressed_texture_astc'), clear('WEBGL_compressed_texture_etc'), clear('WEBGL_compressed_texture_s3tc'), clear('none')],
    [['BC7', 16], ['ASTC', 16], ['ETC2 with alpha', 16], ['BC3', 16], ['RGBA', 0]]);
  const [bc7, , etc2, , rgba] = TARGETS;
  assert.deepEqual([levelBytes(bc7, 1024, 1024), levelBytes(etc2, 1024, 1024), levelBytes(rgba, 1024, 1024)], [2 ** 20, 2 ** 19, 2 ** 22]);
  assert.deepEqual([levelBytes(bc7, 2, 1), levelBytes(rgba, 2, 1)], [16, 8]);
});

test('the header gives a picture\'s size and levels, and nothing for a file that is no plain picture of whole blocks', async () => {
  const good = await fixture();
  assert.deepEqual(ktx2Header(good), {type: 'image/ktx2', width: 16, height: 8, levels: 5, alpha: false});
  const withU32 = (at, value) => { const copy = good.slice(); new DataView(copy.buffer).setUint32(at, value, true); return copy; };
  for (const [at, value] of [[0, 1], [20, 0], [20, 18], [20, 0x7ffffffc], [24, 2], [28, 1], [32, 3], [36, 6], [40, 0], [40, 6], [40, 99999]]) assert.equal(ktx2Header(withU32(at, value)), null, `${value} at ${at}`);
  assert.equal(ktx2Header(good.subarray(0, 90)), null);
  // No larger than the tiles' own can be (ConfigurationValidation's PixelScale, StructureAtlas.MaxPage): the page makes storage of the size the file states.
  const sized = (width, height) => { const copy = good.slice(), view = new DataView(copy.buffer); view.setUint32(20, width, true); view.setUint32(24, height, true); return ktx2Header(copy); };
  assert.deepEqual([MAX_SIDE, sized(MAX_SIDE, MAX_SIDE)?.width, sized(MAX_SIDE + 4, 4), sized(4, MAX_SIDE + 4), sized(16384, 16384)], [4096, 4096, null, null, null]);
  const clear = good.slice();
  clear[new DataView(clear.buffer).getUint32(48, true) + 31] = 3;
  assert.equal(ktx2Header(clear).alpha, true);
  assert.deepEqual(emptyLevels({width: 16, height: 8, levels: 5}).map(l => [l.width, l.height]), [[16, 8], [8, 4], [4, 2], [2, 1], [1, 1]]);
});

test('the strips of a level are whole blocks, cover its bytes once and hold no more than asked', () => {
  for (const target of TARGETS) {
    for (const [width, height] of [[2048, 2048], [2048, 64], [100, 60], [2, 1], [1, 1], [16384, 8]]) {
      let row = 0, byte = 0;
      for (const [y, rows, at, bytes] of levelStrips(target, {width, height}, 65536)) {
        assert.deepEqual([y, at], [row, byte]);
        assert.ok(bytes <= 65536 || rows <= 4);
        assert.ok(!target.blockBytes || y % 4 === 0);
        row += rows; byte += bytes;
      }
      assert.deepEqual([row, byte], [height, levelBytes(target, width, height)], `${target.name} ${width} x ${height}`);
    }
  }
});

/** A stand-in worker the test answers for. */
function workers() {
  const made = [];
  return {made, make: () => { const worker = {sent: [], ended: false, postMessage(data) { this.sent.push(data); }, terminate() { this.ended = true; }}; made.push(worker); return worker; }};
}

test('a second worker starts only when the first is busy, each has one picture at a time, and each answer goes to its own picture', async () => {
  const {made, make} = workers(), transcoder = createTranscoder({make, most: 2});
  assert.equal(made.length, 0, 'none before the first picture');
  const jobs = [1, 2, 3, 4].map(n => transcoder.transcode(new ArrayBuffer(n), 6));
  assert.deepEqual(made.map(w => w.sent.map(m => m.buffer.byteLength)), [[1], [2]], 'the others wait on the page');
  const answer = (worker, data) => worker.onmessage({data: {id: worker.sent.at(-1).id, ...data}});
  answer(made[1], {levels: ['second']});
  answer(made[0], {levels: ['first']});
  assert.deepEqual(await Promise.all([jobs[0], jobs[1]]), [['first'], ['second']]);
  assert.deepEqual(made.map(w => w.sent.map(m => m.buffer.byteLength)), [[1, 4], [2, 3]]);
  // A picture the transcoder refuses is that picture's alone, and the worker goes on.
  answer(made[1], {error: 'not ours'});
  await assert.rejects(jobs[2], /not ours/);
  answer(made[0], {levels: ['fourth']});
  assert.deepEqual([await jobs[3], transcoder.workers, transcoder.missing], [['fourth'], 2, null]);
});

test('a picture that stops the module costs no other picture anything, and its worker is replaced', async () => {
  const {made, make} = workers(), transcoder = createTranscoder({make, most: 2});
  const jobs = [1, 2, 3, 4, 5].map(n => transcoder.transcode(new ArrayBuffer(n), 6));
  const answer = (worker, data) => worker.onmessage({data: {id: worker.sent.at(-1).id, ...data}});
  answer(made[0], {error: 'unreachable', broken: true});
  await assert.rejects(jobs[0], /unreachable/);
  assert.deepEqual([made[0].ended, transcoder.workers, transcoder.missing, made.length], [true, 2, null, 3]);
  assert.deepEqual(made.map(w => w.sent.map(m => m.buffer.byteLength)), [[1], [2], [3]]);
  // Until every worker has met such a one, and the rest still come.
  answer(made[1], {error: 'unreachable', broken: true});
  answer(made[2], {levels: ['third']});
  answer(made[3], {levels: ['fourth']});
  answer(made[2], {levels: ['fifth']});
  await assert.rejects(jobs[1], /unreachable/);
  assert.deepEqual(await Promise.all(jobs.slice(2)), [['third'], ['fourth'], ['fifth']]);
  assert.equal(transcoder.workers, 2);
});

test('without WebAssembly, or without the module, every picture is refused and it is said once', async () => {
  for (const fail of [worker => worker.onmessage({data: {id: null, error: 'WebAssembly is not defined'}}), worker => worker.onerror({message: 'refused by the policy'})]) {
    const {made, make} = workers(), said = [], transcoder = createTranscoder({make, unavailable: reason => said.push(reason)});
    const jobs = [transcoder.transcode(new ArrayBuffer(1), 6), transcoder.transcode(new ArrayBuffer(1), 6)];
    fail(made[0]);
    for (const job of jobs) await assert.rejects(job);
    await assert.rejects(transcoder.transcode(new ArrayBuffer(1), 6));
    assert.deepEqual([said.length, made.every(w => w.ended), made.length], [1, true, 2]);
    assert.equal(transcoder.missing, said[0]);
  }
  const said = [], none = createTranscoder({make() { throw new Error('no workers here'); }, unavailable: reason => said.push(reason)});
  await assert.rejects(none.transcode(new ArrayBuffer(1), 6), /no workers here/);
  assert.deepEqual(said, ['no workers here']);
});

test('the worker\'s own code turns a file into every format, and refuses a damaged one without harm to the next', async t => {
  const {default: vm} = await import('node:vm');
  const module = await readFile(new URL('./vendor/basis/basisu_transcoder_module_st.wasm', import.meta.url));
  const answers = [];
  const self = {location: {href: 'http://127.0.0.1/view3d-basis-worker.js'}, postMessage: data => answers.push(data)};
  const code = await readFile(new URL('./view3d-basis-worker.js', import.meta.url), 'utf8');
  vm.runInNewContext(code, {self, WebAssembly, URL, DataView, Uint8Array, BigInt, Number, Error, String, fetch: async url => {
    assert.equal(String(url), 'http://127.0.0.1/vendor/basis/basisu_transcoder_module_st.wasm');
    return {ok: true, arrayBuffer: async () => module.buffer.slice(module.byteOffset, module.byteOffset + module.byteLength)};
  }});
  const file = await fixture();
  let id = 0;
  const ask = async (bytes, target) => { answers.length = 0; await self.onmessage({data: {id: ++id, buffer: bytes.slice().buffer, target: target.target}}); assert.equal(answers.length, 1); assert.equal(answers[0].id, id); return answers[0]; };
  for (const target of TARGETS.flatMap(t => (t.alpha ? [t, t.alpha] : [t]))) {
    const {levels, error} = await ask(file, target);
    assert.equal(error, undefined, target.name);
    assert.deepEqual([...levels].map(l => [l.width, l.height, l.data.byteLength]), [[16, 8], [8, 4], [4, 2], [2, 1], [1, 1]].map(([w, h]) => [w, h, levelBytes(target, w, h)]), target.name);
  }
  const {levels: [first]} = await ask(file, TARGETS.at(-1));
  const texel = x => [...first.data.subarray(4 * x, 4 * x + 4)];
  for (const [x, colour] of [[1, [20, 30, 120, 255]], [14, [230, 130, 20, 255]]]) texel(x).forEach((value, k) => assert.ok(Math.abs(value - colour[k]) <= 3, `texel ${x}: ${texel(x)}`));
  for (const cut of [file.slice(0, 100), file.slice(0, file.length - 9), Uint8Array.from({length: 300}, (_, i) => i)]) assert.ok((await ask(cut, TARGETS[0])).error);
  assert.equal((await ask(file, TARGETS[0])).levels.length, 5);
  t.diagnostic(`${module.length} bytes of WebAssembly`);
});
