// Shader programs made in the background (ADR 0095). A program's first use waits for its compile: two to five seconds for one of the water's on a first
// visit, with the page frozen. So nothing is drawn with a program until it is ready: the page asks for the programs a change needs (`prepare`), goes on
// drawing what it drew, and changes over when the job is `ready`. A program nobody asked for still draws, and right, but it blocks (`missed` counts them).
//
// three.js finds a program by a key made of a material's shaders, its defines, the mesh's features and the number of clipping planes, so compiling the same
// material and mesh with other defines beforehand (`renderer.compile`) makes the very program a later draw looks up.
//
// Two things block even when no program is waited for, both measured on an NVIDIA card's OpenGL (ADR 0095): the driver holds the whole GPU process for about the
// last third of a big program's compile, and any call that needs an answer from that process waits as long. The first cannot be helped, only had less
// often: fewer programs, and those that can wait one at a time while nothing moves. For the second, `createPulse` tells whether the process answers just now.

/** A program not reported ready after this long (ms) is used all the same: a browser that never says so must not keep the page waiting. */
export const GIVE_UP_MS = 60000;
/** How often programs under way are looked at (ms). */
export const POLL_MS = 15;
/** An answer from the GPU process is fresh for this long (ms). */
export const FRESH_MS = 40;
/** How far behind the process may be for a call that cannot wait for it to be done with everything (ms), and the most fences on their way. */
export const BEHIND_MS = 60, FENCES = 8;
/** A program that has been ready for this long (ms) without a quiet moment for its first use asks for one (`wantsQuiet`), and after GIVE_IN_MS does without. */
export const READY_MS = 200, GIVE_IN_MS = 5000;
/** For this long (ms) after its first use a program counts as new. */
export const NEW_MS = 3000;
/** How long without an answer means that a browser's fences say nothing (ms): the pulse then counts as fresh. */
export const SILENT_MS = 10000;

/**
 * Whether the GPU process answers: fences are sent and asked about later, never waited for. `mark()` is called after every frame's draws and every upload, and
 * `beat()` now and then (it returns `fresh`). `fresh`: the process has done everything it was sent, a moment ago. `near`: it is no more than BEHIND_MS behind, which
 * is the most to hope for where frames follow each other without a pause.
 */
export function createPulse(gl, now = () => performance.now()) {
  const sent = []; // the fences without an answer, oldest first: {fence, at}
  let heard = -Infinity;
  function mark() {
    if (sent.length >= FENCES) return; // far behind: the ones under way say so
    const fence = gl.fenceSync(gl.SYNC_GPU_COMMANDS_COMPLETE, 0);
    if (!fence) { heard = now(); return; } // a lost context gives none, and nothing blocks on it
    gl.flush();
    sent.push({fence, at: now()});
  }
  const pulse = {
    get fresh() { return (sent.length === 0 && now() - heard < FRESH_MS) || silent(); },
    get near() { return sent.length === 0 ? now() - heard < BEHIND_MS : now() - sent[0].at < BEHIND_MS || silent(); },
    mark,
    beat() {
      while (sent.length && (gl.isContextLost() || gl.getSyncParameter(sent[0].fence, gl.SYNC_STATUS) === gl.SIGNALED)) {
        gl.deleteSync(sent.shift().fence);
        heard = now();
      }
      if (!sent.length && now() - heard >= FRESH_MS) mark();
      return pulse.fresh;
    },
    /** A restored context: the old fences are gone with the old one. */
    reset() { sent.length = 0; heard = -Infinity; },
  };
  const silent = () => sent.length > 0 && now() - sent[0].at > SILENT_MS;
  return pulse;
}

/**
 * What of a mesh and its material decides its program, but for the defines and the clipping planes that vary (`programKey` below). Two that differ only in
 * something this leaves out would make the second one block at its first draw, never draw wrong.
 */
export function drawnSignature(mesh, material) {
  const has = mesh.geometry?.attributes ?? {}, defines = Object.entries(material.defines ?? {}).filter(([name]) => name !== 'CAUSTICS');
  return [material.type, material.name && material.isRawShaderMaterial ? material.name : '', Boolean(material.map), material.map?.channel ?? 0, Boolean(material.vertexColors),
    material.alphaTest > 0, material.side, Boolean(material.transparent), Boolean(material.alphaToCoverage), Boolean(material.flatShading),
    Boolean(has.normal), has.color?.itemSize ?? 0, Boolean(has.tangent), Boolean(mesh.isInstancedMesh), Boolean(mesh.instanceColor), defines.join(';'),
    material.customProgramCacheKey?.() ?? ''].join('|');
}

/**
 * The programs' controller. `renderer` is three.js's, `camera` any camera. An entry to prepare is {material, mesh, defines (the material's own when left out), clips
 * (the numbers of clipping planes it is drawn with, [0] when left out), key (optional: a name for the material and mesh, under which entries made before are
 * not made again)}. `idle()` says whether nothing moves or loads, which is when the programs of an `optional` job are made, one after another. `worked()` is
 * called when a compile is started or finished. `later(run, ms)` and `now()` are the clock (tests pass their own).
 */
export function createPrograms({THREE, renderer, camera, pulse, idle = () => true, worked = () => {}, later = (run, ms) => setTimeout(run, ms), now = () => performance.now()}) {
  const nothing = new THREE.Scene(), planes = [new THREE.Plane(), new THREE.Plane()];
  const known = new Map(); // key|defines|clips -> its programs
  const held = new Set();  // programs held for the page's life
  const making = new Map(); // programs under way -> {since: when they were started, ready: when first seen ready, or null}
  const jobs = new Set();
  let polling = false, changed = -Infinity, generation = 0;
  const strangers = new Set(); // programs a draw made

  /** Start one entry's programs; returns them. */
  function start({material, mesh, defines, clips = [0], key = null}) {
    const drawn = material.defines, planesDrawn = renderer.clippingPlanes, own = mesh.material, out = [];
    const code = JSON.stringify(defines ?? drawn ?? null);
    // `compile` walks what it is given; this is the one mesh, without its children.
    const alone = {traverse: visit => visit(mesh), traverseVisible() {}};
    let made = false;
    for (const count of clips) {
      const name = key === null ? null : `${key}|${code}|${count}`, before = name && known.get(name);
      if (before) { out.push(...before); continue; }
      mesh.material = material;
      if (defines) material.defines = defines;
      renderer.clippingPlanes = planes.slice(0, count);
      renderer.compile(alone, camera, nothing);
      const {currentProgram, programs} = renderer.properties.get(material);
      made = true;
      // three.js draws a see-through double-sided material in two passes, back faces first, with a program each; only the second is the current one.
      const both = material.transparent && material.side === THREE.DoubleSide && !material.forceSinglePass;
      const list = both ? [...programs.values()] : [currentProgram];
      if (name) known.set(name, list);
      for (const program of list) { hold(program); out.push(program); }
    }
    if (made) {
      mesh.material = own;
      material.defines = drawn;
      renderer.clippingPlanes = planesDrawn;
      material.needsUpdate = true; // its next draw looks its own program up again
    }
    return out;
  }
  // A program goes when the last material that uses it does, and is then compiled again for the next tile: the page keeps the few dozen it ever makes.
  function hold(program) {
    if (held.has(program)) return;
    held.add(program);
    program.usedTimes++;
    making.set(program, {since: now(), ready: null});
    worked();
  }
  const isReady = (program, state) => { if (state.ready === null && program.isReady()) state.ready = now(); return state.ready !== null; };
  /** Whether a program can be drawn with at once. Its first use asks the GPU process for its uniforms, so that waits for a moment when it answers. */
  function finish(program) {
    const state = making.get(program);
    if (!state) return true;
    if (now() - state.since < GIVE_UP_MS && !(isReady(program, state) && (pulse.fresh || now() - state.ready > GIVE_IN_MS))) return false;
    making.delete(program);
    program.getUniforms();
    changed = now();
    worked();
    return true;
  }
  function settle(job) {
    while (job.waiting.length && (!job.optional || (job.programs.every(p => !making.has(p)) && idle()))) {
      job.programs.push(...start(job.waiting.shift()));
      if (job.optional && job.programs.some(p => making.has(p))) break;
    }
    if (job.waiting.length || job.programs.some(p => making.has(p))) return;
    job.ready = true;
    jobs.delete(job);
    job.done();
  }
  function poll() {
    polling = false;
    pulse.beat();
    // Without KHR_parallel_shader_compile every program says it is ready and blocks at its first use: then one is finished at a time, so the page draws between.
    const parallel = Boolean(renderer.extensions?.has('KHR_parallel_shader_compile'));
    for (const program of [...making.keys()]) if (finish(program) && !parallel) break;
    for (const job of [...jobs]) settle(job);
    schedule();
  }
  function schedule() {
    if (polling || (!jobs.size && !making.size)) return;
    polling = true;
    const of = generation;
    later(() => { if (of === generation) poll(); }, POLL_MS);
  }

  return {
    /** Make programs. Returns the job: `ready` (true at once when they were all made before), and `promise`, which resolves then (or when the job is dropped). */
    prepare(entries, {optional = false} = {}) {
      const job = {optional, waiting: [...entries], programs: [], ready: false, done: null, promise: null};
      job.promise = new Promise(done => { job.done = done; });
      jobs.add(job);
      settle(job);
      schedule();
      return job;
    },
    /** Forget a job nobody waits for any more: what it has started is finished, what it has not is left. */
    drop(job) { if (job && !job.ready && jobs.delete(job)) job.done(); },
    /** Programs being made. */
    get making() { return making.size; },
    /** Whether a frame left out now would let a program be finished: the GPU process has been busy with frames ever since the program was ready. */
    get wantsQuiet() { for (const state of making.values()) if (state.ready !== null && now() - state.ready > READY_MS) return true; return false; },
    /** Whether programs are made, or were first used within NEW_MS: their first draws may hold the GPU process too. */
    get busy() { return making.size > 0 || now() - changed < NEW_MS; },
    /** Jobs under way that change the picture once done (an `optional` one leads to a better picture than the settled one). */
    get required() { let n = 0; for (const job of jobs) if (!job.optional) n++; return n; },
    get held() { return held.size; },
    /** Programs a draw made without their having been prepared. Call `look` after a frame. */
    get missed() { return strangers.size; },
    look() {
      for (const program of renderer.info.programs ?? []) if (!held.has(program)) strangers.add(program);
    },
    /** A restored context has none of the programs. */
    reset() {
      generation++;
      polling = false;
      known.clear(); held.clear(); making.clear();
      for (const job of jobs) job.done();
      jobs.clear();
      pulse.reset();
    },
  };
}
