import assert from 'node:assert/strict';
import test from 'node:test';
import {FENCES, FRESH_MS, GIVE_IN_MS, GIVE_UP_MS, NEW_MS, POLL_MS, READY_MS, SILENT_MS, createPrograms, createPulse, drawnSignature} from './view3d-programs.js';

const DOUBLE = 2;
/** A stand-in for the parts of three.js and of the GPU process that the programs touch, on a clock the test turns. */
function setup({parallel = true, idle = () => true} = {}) {
  let time = 0, ids = 0;
  const timers = [], cache = new Map(), used = [];
  const programOf = (material, clips) => {
    const key = `${material.name}|${JSON.stringify(material.defines ?? null)}|${clips}`;
    if (!cache.has(key)) {
      const program = {id: ids++, key, usedTimes: 0, compiled: !parallel, isReady: () => program.compiled, getUniforms: () => { used.push(key); }};
      cache.set(key, program);
      renderer.info.programs.push(program);
    }
    const program = cache.get(key);
    program.usedTimes++;
    return program;
  };
  const current = new Map(), all = new Map();
  const renderer = {clippingPlanes: ['drawn'], info: {programs: []}, extensions: {has: name => parallel && name === 'KHR_parallel_shader_compile'},
    properties: {get: material => ({currentProgram: current.get(material), programs: all.get(material)})},
    compile(what) {
      what.traverse(({material}) => {
        const sides = material.transparent && material.side === DOUBLE ? ['back', 'front'] : [''];
        for (const side of sides) {
          current.set(material, programOf({...material, name: material.name + side}, renderer.clippingPlanes.length));
          all.set(material, (all.get(material) ?? new Map()).set(current.get(material).key, current.get(material)));
        }
      });
    }};
  const pulse = {fresh: true, beat() { return this.fresh; }, reset() {}};
  const programs = createPrograms({THREE: {Scene: class {}, Plane: class {}, DoubleSide: DOUBLE}, renderer, camera: {}, pulse, idle, now: () => time, later: (run, ms) => timers.push({run, at: time + ms})});
  const pass = ms => {
    for (const end = time + ms; ;) {
      timers.sort((a, b) => a.at - b.at);
      if (!timers.length || timers[0].at > end) { time = end; return; }
      const timer = timers.shift();
      time = Math.max(time, timer.at);
      timer.run();
    }
  };
  const mesh = {material: 'its own', geometry: {}};
  const entry = (name, more = {}) => ({material: {name, defines: {DRAWN: 1}}, mesh, defines: {WANTED: 1}, key: name, ...more});
  const done = name => { for (const program of cache.values()) if (program.key.startsWith(name)) program.compiled = true; };
  return {programs, renderer, pulse, pass, entry, done, used, mesh, cache, timers};
}

test('a job is ready only when its programs are, nothing is used before, and the material and renderer are left as they were', async () => {
  const {programs, renderer, pass, entry, done, used, mesh} = setup();
  const wanted = entry('water', {clips: [0, 1, 2]}), job = programs.prepare([wanted]);
  assert.equal(job.ready, false);
  assert.deepEqual([wanted.material.defines, wanted.material.needsUpdate, mesh.material, renderer.clippingPlanes], [{DRAWN: 1}, true, 'its own', ['drawn']]);
  assert.deepEqual(renderer.info.programs.map(p => p.key), [0, 1, 2].map(n => `water|{"WANTED":1}|${n}`));
  pass(1000);
  assert.deepEqual([job.ready, programs.making, programs.required, used.length], [false, 3, 1, 0], 'a program is never asked for before it is ready');
  done('water');
  pass(POLL_MS);
  assert.equal(job.ready, true);
  await job.promise;
  assert.deepEqual([programs.making, programs.required, used.length, programs.held], [0, 0, 3, 3]);
  assert.equal(programs.busy, true, 'new for a while');
  pass(NEW_MS);
  assert.equal(programs.busy, false);
  assert.ok(renderer.info.programs.every(p => p.usedTimes === 2), 'held beside the material\'s own use, so a dropped tile does not take them along');
});

test('what was made before is ready at once, and one name covers every material and mesh of its kind', () => {
  const {programs, renderer, pass, entry, done} = setup();
  programs.prepare([entry('tile')]);
  done('tile');
  pass(POLL_MS);
  const again = entry('tile');
  assert.equal(programs.prepare([again]).ready, true);
  assert.equal(again.material.needsUpdate, undefined, 'not even compiled for');
  assert.equal(programs.prepare([entry('tile', {defines: {OTHER: 1}})]).ready, false);
  assert.equal(programs.prepare([]).ready, true);
  assert.equal(renderer.info.programs.length, 2);
});

test('nothing asks the GPU process while it does not answer; a small program does not wait for a big one', () => {
  const {programs, pulse, pass, entry, done, used} = setup();
  const big = programs.prepare([entry('big')]), small = programs.prepare([entry('small')]);
  pulse.fresh = false;
  done('small');
  pass(READY_MS + 100);
  assert.deepEqual([small.ready, used.length], [false, 0]);
  assert.equal(programs.wantsQuiet, true, `ready for ${READY_MS} ms and no quiet moment: a frame may be left out`);
  pulse.fresh = true;
  pass(POLL_MS);
  assert.deepEqual([small.ready, big.ready, programs.wantsQuiet], [true, false, false]);
});

test('no page waits for ever: a pulse that is never quiet, and a browser that never says ready', () => {
  const {programs, pulse, pass, entry, done} = setup();
  const job = programs.prepare([entry('a')]);
  pulse.fresh = false;
  done('a');
  pass(GIVE_IN_MS + 2 * POLL_MS);
  assert.equal(job.ready, true);
  const never = programs.prepare([entry('b')]);
  pass(GIVE_UP_MS - 1000);
  assert.equal(never.ready, false);
  pass(2000);
  assert.equal(never.ready, true);
});

test('an optional job makes one program after another while the page rests, and may be dropped', async () => {
  let rests = false;
  const {programs, renderer, pass, entry, done} = setup({idle: () => rests});
  const job = programs.prepare([entry('a'), entry('b'), entry('c')], {optional: true});
  pass(500);
  assert.deepEqual([renderer.info.programs.length, programs.required], [0, 0], 'nothing while something moves, and the picture does not wait for it');
  rests = true;
  pass(500);
  assert.equal(renderer.info.programs.length, 1);
  done('a');
  pass(POLL_MS * 2);
  assert.equal(renderer.info.programs.length, 2);
  rests = false;
  done('b');
  pass(500);
  assert.equal(renderer.info.programs.length, 2, 'the next waits for the next rest');
  programs.drop(job);
  await job.promise;
  rests = true;
  pass(500);
  assert.deepEqual([job.ready, renderer.info.programs.length], [false, 2]);
  programs.drop(null);
});

test('without KHR_parallel_shader_compile the first uses, which block, are spread out one at a time', () => {
  const {programs, pass, entry, used} = setup({parallel: false});
  const job = programs.prepare([entry('a'), entry('b'), entry('c')]);
  for (let n = 1; n <= 3; n++) { pass(POLL_MS); assert.equal(used.length, n); }
  assert.equal(job.ready, true);
});

test('a see-through double-sided material has a program for each side, and is ready when both are', () => {
  const {programs, renderer, pass, entry, done} = setup();
  const pane = entry('pane'), material = {...pane.material, transparent: true, side: DOUBLE}, job = programs.prepare([{...pane, material}]);
  assert.equal(renderer.info.programs.length, 2);
  done('panefront');
  pass(POLL_MS);
  assert.equal(job.ready, false, 'the back faces are drawn first');
  done('paneback');
  pass(POLL_MS);
  assert.equal(job.ready, true);
  programs.look();
  assert.equal(programs.missed, 0);
  assert.equal(programs.prepare([{...pane, material: {...material}}]).ready, true);
});

test('a program made by a draw is counted, one prepared is not', () => {
  const {programs, renderer, pass, entry, done} = setup();
  programs.prepare([entry('a')]);
  done('a');
  pass(POLL_MS);
  programs.look();
  assert.equal(programs.missed, 0);
  renderer.info.programs.unshift({id: -1});
  programs.look(); programs.look();
  assert.equal(programs.missed, 1);
});

test('a restored context starts from nothing: jobs are let go, and the same entry is made again', async () => {
  const {programs, pass, entry, timers} = setup();
  const job = programs.prepare([entry('a')]);
  programs.reset();
  await job.promise;
  assert.deepEqual([job.ready, programs.making, programs.held], [false, 0, 0]);
  pass(100);
  assert.equal(timers.length, 0, 'the old polling stops');
  assert.equal(programs.prepare([entry('a')]).ready, false);
  assert.equal(programs.making, 1);
});

test('a signature tells apart what changes the program, and not the caustics that are prepared for separately', () => {
  const mesh = {geometry: {attributes: {normal: {}}}}, material = {type: 'MeshBasicMaterial', side: 0, defines: {}};
  const base = drawnSignature(mesh, material);
  assert.equal(drawnSignature(mesh, {...material, defines: {CAUSTICS: 2}}), base);
  for (const [m, o] of [[{map: {channel: 0}}], [{vertexColors: true}], [{alphaTest: 0.5}], [{side: 2}], [{customProgramCacheKey: () => 'patched'}], [{defines: {X: 1}}],
    [{}, {isInstancedMesh: true}], [{}, {geometry: {attributes: {color: {itemSize: 4}}}}]]) {
    assert.notEqual(drawnSignature({...mesh, ...o}, {...material, ...m}), base, JSON.stringify([m, o]));
  }
});

test('the pulse never waits: fresh only when all sent is done, near while little is behind, and a browser without answers counts as well', () => {
  let time = 0;
  const signalled = new Set(), gl = {SIGNALED: 1, lost: false, made: 0, isContextLost: () => gl.lost, flush() {}, deleteSync() {}, fenceSync: () => (gl.lost ? null : {n: gl.made++}),
    getSyncParameter: fence => (signalled.has(fence.n) ? 1 : 0)};
  const pulse = createPulse(gl, () => time);
  assert.equal(pulse.beat(), false, 'nothing heard yet');
  signalled.add(0);
  time = 10;
  assert.deepEqual([pulse.beat(), pulse.near], [true, true]);
  pulse.mark(); // a frame
  assert.deepEqual([pulse.beat(), pulse.near], [false, true], 'the frame is not done');
  time += 200;
  assert.deepEqual([pulse.beat(), pulse.near], [false, false], 'and holds the process');
  for (let i = 0; i < 100; i++) pulse.mark();
  assert.ok(gl.made <= FENCES + 1, 'no pile of fences');
  for (let i = 0; i < 20; i++) signalled.add(i);
  assert.equal(pulse.beat(), true);
  time += FRESH_MS;
  assert.equal(pulse.fresh, false);
  pulse.beat();
  time += SILENT_MS + 1;
  signalled.clear();
  gl.getSyncParameter = () => 0;
  assert.deepEqual([pulse.beat(), pulse.near], [true, true], 'fences that say nothing do not hold the page');
  gl.lost = true;
  assert.equal(pulse.beat(), true, 'nothing blocks on a lost context');
});
