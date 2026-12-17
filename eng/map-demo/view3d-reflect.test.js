import assert from 'node:assert/strict';
import test from 'node:test';
import {CLIMB_MS, DROP_FRAMES, DROP_MS, EYE_CLEARANCE, PROBE_FRAMES, RETRY_MAX_MS, RETRY_MS, SETTLE_MS, START_TIER, TIERS, TIER_SETTINGS, ladderState,
  ladderStep, ladderWantsFrames, mirrorAxes, mirrorEye, mirrorTexel, parseTier, pinLadder, rankMirrorPlanes, viewShare} from './view3d-reflect.js';
import {fragmentShader} from './view3d-water-glsl.js';

// ADR 0076 amended: the reflection ladder's decisions, the planes it mirrors and the mirror's geometry, engine-free.

/** Runs a script of events through the ladder: [ms or null, moving, dt] per step; returns the tier after each step. */
function run(state, script, start = 0) {
  let now = start;
  const tiers = [];
  for (const [ms, moving = false, dt = ms ?? 16] of script) {
    now += dt;
    state = ladderStep(state, {now, ms, moving});
    tiers.push(state.tier);
  }
  return {state, tiers, now};
}
const frames = (n, ms, moving = false) => Array.from({length: n}, () => [ms, moving]);

test('tiers are parsed from a URL parameter or the API, and anything else lets the ladder choose', () => {
  assert.deepEqual(TIERS, ['off', 'reduced', 'full', 'best']);
  for (const tier of TIERS) assert.equal(parseTier(tier), tier);
  assert.equal(parseTier(' Best '), 'best');
  for (const value of ['auto', '', 'on', null, undefined, 2, 'fullest']) assert.equal(parseTier(value), null);
  assert.deepEqual(TIER_SETTINGS.best, {planes: 2, scale: 1, others: true});
  assert.deepEqual(TIER_SETTINGS.full, {planes: 2, scale: 0.5, others: true});
  assert.deepEqual(TIER_SETTINGS.reduced, {planes: 1, scale: 0.25, others: false});
  assert.deepEqual(TIER_SETTINGS.off, {planes: 0, scale: 0, others: false});
  assert.ok(CLIMB_MS < DROP_MS, 'the climb threshold lies below the drop threshold (the hysteresis)');
});

test('a pinned tier never moves, whatever the frames, and unpinning lets the ladder choose from where it is', () => {
  for (const tier of TIERS) {
    const {tiers, state} = run(ladderState(tier), [...frames(20, 500, true), ...frames(40, 5), [null, false, 5000], ...frames(20, 5)]);
    assert.ok(tiers.every(t => t === tier), `${tier}: ${tiers}`);
    assert.equal(ladderWantsFrames(state, 1e9), false, 'a pinned ladder asks for no frames');
  }
  let state = pinLadder(ladderState(), 'full');
  assert.deepEqual([state.tier, state.pinned], ['full', 'full']);
  state = pinLadder(state, 'auto');
  assert.deepEqual([state.tier, state.pinned], ['full', null]);
  // Slow frames while moving now drop it.
  assert.equal(run(state, frames(1 + DROP_FRAMES, 60, true)).state.tier, 'reduced');
});

test('fast frames climb one tier at a time once the camera has settled, measuring each tier first', () => {
  const start = ladderState(null, 0);
  assert.equal(start.tier, START_TIER);
  assert.equal(START_TIER, 'off');
  assert.ok(ladderWantsFrames(start, SETTLE_MS), 'a fresh ladder asks for frames to measure');
  // Moving: no climb however fast.
  const moving = run(start, frames(30, 10, true));
  assert.ok(moving.tiers.every(t => t === 'off'), moving.tiers.join());
  // Settled: off -> reduced -> full -> best, each after a skipped first frame and PROBE_FRAMES measured ones.
  const settled = run(moving.state, [[null, false, SETTLE_MS], ...frames(3 * (1 + PROBE_FRAMES) + 4, 16)], moving.now);
  const changes = settled.tiers.filter((t, i) => t !== (settled.tiers[i - 1] ?? 'off'));
  assert.deepEqual(changes, ['reduced', 'full', 'best']);
  assert.equal(settled.state.tier, 'best');
  assert.equal(ladderWantsFrames(settled.state, settled.now), false, 'at the top, kept: no more frames needed');
});

test('frames between the thresholds neither drop nor climb (hysteresis), and slow ones drop a tier only after several in a row', () => {
  let state = pinLadder(pinLadder(ladderState(), 'full'), 'auto');
  const middle = (CLIMB_MS + DROP_MS) / 2;
  const between = run(state, [...frames(10, middle, true), [null, false, 2 * SETTLE_MS], ...frames(20, middle)]);
  assert.ok(between.tiers.every(t => t === 'full'), between.tiers.join());
  // DROP_FRAMES - 1 slow frames, then a fast one: no drop (a single hitch is forgiven).
  const hitch = run(between.state, [...frames(DROP_FRAMES - 1, 3 * DROP_MS, true), [10, true], ...frames(DROP_FRAMES - 1, 3 * DROP_MS, true)], between.now);
  assert.ok(hitch.tiers.every(t => t === 'full'), hitch.tiers.join());
  const slow = run(hitch.state, frames(1, 3 * DROP_MS, true), hitch.now);
  assert.equal(slow.state.tier, 'reduced');
  // The first frame after a change is not measured (the shaders may compile), then slow frames drop it again.
  state = run(slow.state, [[5000, true], ...frames(DROP_FRAMES, 3 * DROP_MS, true)], slow.now).state;
  assert.equal(state.tier, 'off');
  assert.equal(run(state, frames(20, 1000, true)).state.tier, 'off', 'off is the floor');
});

test('a tier dropped while moving is tried again once the camera settles, after a wait that doubles while it keeps failing', () => {
  let {state, now} = run(pinLadder(pinLadder(ladderState(), 'best'), 'auto'), [[null, false, 0], ...frames(1 + DROP_FRAMES, 60, true)]);
  assert.equal(state.tier, 'full');
  assert.equal(state.retryAt.best, now + RETRY_MS);
  // Moving fast at full: no climb while moving.
  ({state, now} = run(state, frames(10, 12, true), now));
  assert.equal(state.tier, 'full');
  // Settled but before the retry time: no climb, and no frames asked for.
  ({state, now} = run(state, [[null, false, SETTLE_MS]], now));
  assert.ok(now < state.retryAt.best);
  assert.equal(state.tier, 'full');
  assert.equal(ladderWantsFrames(state, now), false);
  // At the retry time it climbs back (an idle tick does it: a settled page draws nothing).
  ({state, now} = run(state, [[null, false, state.retryAt.best - now]], now));
  assert.equal(state.tier, 'best');
  assert.ok(state.trial && ladderWantsFrames(state, now), 'on trial: frames are wanted to measure it');
  // Still slow while settled: the trial fails, and the next wait is twice as long.
  ({state, now} = run(state, frames(1 + DROP_FRAMES, 60), now));
  assert.equal(state.tier, 'full');
  assert.equal(state.retryAt.best, now + 2 * RETRY_MS);
  // Failing again and again: the wait grows to its cap, so a still page changes tier at most once per wait.
  // Each retry first measures the tier it is at (a tier climbs only from fresh frames), then tries the one above.
  const waits = [];
  for (let i = 0; i < 8; i++) {
    ({state, now} = run(state, [[null, false, state.retryAt.best - now]], now));
    assert.equal(state.tier, 'full');
    assert.ok(ladderWantsFrames(state, now), 'at the retry time it asks for frames to measure');
    ({state, now} = run(state, frames(1 + PROBE_FRAMES, 12), now));
    assert.equal(state.tier, 'best');
    ({state, now} = run(state, frames(1 + DROP_FRAMES, 60), now));
    assert.equal(state.tier, 'full');
    waits.push(state.retryAt.best - now);
  }
  assert.deepEqual(waits, [4, 8, 16, 32, 64, 128, 256, 512].map(k => Math.min(k * RETRY_MS, RETRY_MAX_MS)));
  // A trial that holds through its probe resets the wait.
  ({state, now} = run(state, [[null, false, state.retryAt.best - now], ...frames(1 + PROBE_FRAMES, 16), ...frames(1 + PROBE_FRAMES, 16)], now));
  assert.deepEqual([state.tier, state.trial, state.wait.best], ['best', false, RETRY_MS]);
});

test('a slow page (software WebGL) stays off: it never draws a mirror unless one is pinned', () => {
  const {tiers, state, now} = run(ladderState(), [...frames(10, 400), [null, false, 2000], ...frames(10, 450), [null, false, 60000]]);
  assert.ok(tiers.every(t => t === 'off'), tiers.join());
  assert.equal(ladderWantsFrames(state, now), false, 'once measured, it stops asking for frames');
});

test('the ocean is mirrored first, then the other water height that covers most of the view, only below the eye', () => {
  const ocean = {key: 2000, height: 20};
  const regions = [{key: 4000, height: 40, distance: 30, area: 0.2}, {key: 2500, height: 25, distance: 10, area: 0.05},
    {key: 2000, height: 20, distance: 5, area: 0.5}, {key: 9000, height: 90, distance: 1, area: 0.9}];
  const ranked = rankMirrorPlanes({regions, ocean, eyeZ: 60, others: true});
  assert.deepEqual(ranked.map(p => [p.key, p.distance]), [[2000, 0], [4000, 1], [2500, 2]], 'the 90 m water is above the eye; region water at the ocean height shares its plane');
  assert.deepEqual(rankMirrorPlanes({regions, ocean, eyeZ: 60, others: false}).map(p => p.key), [2000], 'reduced: the ocean only');
  assert.deepEqual(rankMirrorPlanes({regions, ocean: null, eyeZ: 60, others: false}), []);
  assert.deepEqual(rankMirrorPlanes({regions, ocean, eyeZ: 20 + EYE_CLEARANCE / 2, others: true}), [], 'level with the water: nothing is mirrored');
  // Shares of the view: a sphere filling the view is 1; far away it falls with the square of the distance.
  assert.equal(viewShare(10, 5), 1);
  assert.ok(Math.abs(viewShare(1, 100) / viewShare(1, 200) - 4) < 1e-3);
});

test('the mirror camera sees a point above the water where the eye sees its reflection, as a rotation (faces culled as usual)', () => {
  const unit = a => { const l = Math.hypot(...a); return a.map(c => c / l); };
  const cross = (a, b) => [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];
  const dot = (a, b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
  const tan = [Math.tan(0.6) * 1.6, Math.tan(0.6)];
  let cases = 0;
  for (const [heading, pitch, eye, h, x] of [
    [0.3, -0.25, [10, -40, 35], 20, [60, 120, 48]],
    [2.1, -0.6, [128, 128, 70], 40, [40, -10, 45]],
    [-1.2, -0.05, [0, 0, 22], 20, [-300, -80, 60]],
    [Math.PI, -1.2, [5, 5, 300], 20, [10, -60, 21]],
  ]) {
    const forward = [Math.sin(heading) * Math.cos(pitch), Math.cos(heading) * Math.cos(pitch), Math.sin(pitch)];
    const right = unit(cross(forward, [0, 0, 1])), up = cross(right, forward), back = forward.map(c => -c);
    const axes = mirrorAxes(right, up, back), own = [right, up, back];
    assert.ok(Math.abs(dot(cross(axes[0], axes[1]), axes[2]) - 1) < 1e-12, 'the mirror camera\'s axes are a rotation');
    // The shader's mirrorEye (from the eye's own axes) is the eye space of the camera view3d-planes.js builds (the mirror axes at the reflected eye).
    const mirrored = [eye[0], eye[1], 2 * h - eye[2]], d = x.map((c, k) => c - mirrored[k]);
    const built = axes.map(a => dot(a, d)), shader = mirrorEye(x, eye, own, h);
    assert.ok(built.every((c, k) => Math.abs(c - shader[k]) < 1e-9), JSON.stringify({built, shader}));
    // Where the eye sees x's reflection: the water point on the line from the eye to x reflected about the plane.
    const xr = [x[0], x[1], 2 * h - x[2]], t = (eye[2] - h) / (eye[2] - xr[2]);
    const p = [0, 1, 2].map(k => eye[k] + (xr[k] - eye[k]) * t);
    const sx = mirrorTexel(mirrorEye(x, eye, own, h), tan), sp = mirrorTexel(mirrorEye(p, eye, own, h), tan);
    assert.ok(sx && sp && Math.hypot(sx[0] - sp[0], sx[1] - sp[1]) < 1e-9, JSON.stringify({sx, sp}));
    // The eye sees p at the texel the mirror shows it at, mirrored left to right (the mirror camera's right is reversed).
    const q = [dot(right, p.map((c, k) => c - eye[k])), dot(up, p.map((c, k) => c - eye[k])), dot(back, p.map((c, k) => c - eye[k]))];
    const seen = mirrorTexel(q, tan);
    assert.ok(Math.abs(seen[0] - (1 - sp[0])) < 1e-9 && Math.abs(seen[1] - sp[1]) < 1e-9, JSON.stringify({seen, sp}));
    cases++;
  }
  assert.equal(cases, 4);
});

test('the shader compiles the mirror in only with MIRROR, reads it in surfaces, panes and the ocean, and repeats mirrorEye', () => {
  for (const kind of [false, true, 'ocean']) {
    const source = fragmentShader(kind);
    assert.match(source, /#ifdef MIRROR\n(?:float|\/\/ )/);
    assert.match(source, /vec3 mirrorEye\(vec3 x\) \{\n  vec3 d = x - vec3\(u_camLocal\.xy, 2\.0 \* u_mirrorHeight - u_camLocal\.z\);\n  vec3 t = transpose\(u_eyeToGrid\) \* vec3\(d\.xy, -d\.z\);\n  return vec3\(-t\.x, t\.y, t\.z\);/);
    assert.match(source, kind === true ? /mirrorToward\(p, reflect\(v, face\)/ : /mirrorAt\(p, r, dist, look, mirrorAlong\)/);
    assert.match(source, /#define MIRROR_SHARE 0\.0/, 'without MIRROR the diagnostic reads no mirror');
  }
  assert.doesNotMatch(fragmentShader('flat'), /mirror/i, 'the flat ocean (water pass off) reads no mirror');
});
