import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {decodeLook, decodeWater, parseLookFile} from './view3d-aerial.js';
import {BED_REFERENCE, FAR_RIPPLE, FRAGMENT_SHADER, LAYERS, OCEAN_DEPTH, bedTrust, depthOf, flatten, shade, shadeOcean, waterTable, wavePhases} from './view3d-water.js';

// Made by the C# reference (UnitTests.Eep.WaterViewTests); the mirror must reproduce it.
const golden = JSON.parse(readFileSync(new URL('./testdata/water-golden.json', import.meta.url), 'utf8'));
const looks = golden.looks.map(l => ({...decodeLook(l), water: decodeWater(l.water)}));

test('the page mirror reproduces the C# reference water for every golden case', () => {
  assert.ok(golden.cases.length >= 64);
  let worst = 0;
  for (const c of golden.cases) {
    const look = looks[c.look];
    const result = shade({view: c.view, distance: c.distance, depth: c.depth, lit: c.lit, bed: c.bed, w1: c.w1, w2: c.w2, w3: c.w3},
      look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(result.target[i] - c.target[i]), Math.abs(result.color[i] - c.color[i]));
    worst = Math.max(worst, Math.abs(result.alpha - c.alpha));
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
});

test('the page mirror reproduces the C# reference water for every golden case with a scene path', () => {
  assert.ok(golden.paths.length >= 48);
  let worst = 0, trusted = 0, untrusted = 0;
  for (const c of golden.paths) {
    const look = looks[c.look];
    const result = shade({view: c.view, distance: c.distance, depth: c.depth, lit: c.lit, path: c.path, bed: c.bed, w1: c.w1, w2: c.w2, w3: c.w3},
      look, look.water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(result.target[i] - c.target[i]), Math.abs(result.color[i] - c.color[i]));
    worst = Math.max(worst, Math.abs(result.alpha - c.alpha));
    const flat = Math.max(c.depth, 0.1) / Math.max(-c.view[2], 0.02);
    if (bedTrust(c.path, Math.min(Math.max(flat, 0.1), 4096), c.view) > 0.5) trusted++; else untrusted++;
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
  assert.ok(trusted > 3 && untrusted > 3, `the cases cover both: ${trusted} trusted, ${untrusted} not`);
});

test('the bed picture is trusted only where it is what is seen, and otherwise a mid grey is assumed', () => {
  assert.equal(BED_REFERENCE, 0.5);
  const down = [0, 0, -1], oblique = [0, Math.SQRT1_2, -Math.SQRT1_2];
  assert.equal(bedTrust(5, 5, down), 1);
  assert.equal(bedTrust(0.5, 14, down), 0);
  assert.equal(bedTrust(30, 14, down), 0);
  assert.equal(bedTrust(14 * Math.SQRT2, 14 * Math.SQRT2, oblique), 0);
  assert.ok(Math.abs(bedTrust(0.2, 0.2, oblique) - 1) < 1e-9);
  // A dark footprint in the bed picture changes nothing where the path went elsewhere.
  const look = looks[golden.void], up = [0, 0, 1];
  const at = bed => shade({view: down, distance: 60, depth: 13.5, lit: 1, path: 0.5, bed, w1: up, w2: up, w3: up}, look, look.water, look, golden.sky);
  const dark = at([0.2, 0.17, 0.12]), plain = at([0.4, 0.34, 0.24]);
  for (let i = 0; i < 3; i++) assert.ok(Math.abs(dark.target[i] - plain.target[i]) < 1e-12 && Math.abs(dark.color[i] - plain.color[i]) < 1e-12);
});

test('the page mirror reproduces the C# reference ocean for every golden case', () => {
  assert.equal(golden.oceanDepth, OCEAN_DEPTH);
  assert.equal(golden.farRipple, FAR_RIPPLE);
  assert.ok(golden.ocean.length >= 24);
  let worst = 0;
  for (const c of golden.ocean) {
    const target = shadeOcean({view: c.view, distance: c.distance, lit: c.lit, ripple: c.ripple, w1: c.w1, w2: c.w2, w3: c.w3},
      looks[golden.void], looks[golden.void].water, looks[golden.void], golden.sky);
    for (let i = 0; i < 3; i++) worst = Math.max(worst, Math.abs(target[i] - c.target[i]));
  }
  assert.ok(worst <= 1e-9, `worst difference ${worst}`);
});

test('the ocean flattens its waves by the ripple strength and keeps a floor of them', () => {
  const w = [0.3, -0.2, Math.sqrt(1 - 0.13)];
  const slope = n => Math.hypot(n[0], n[1]) / n[2];
  const base = slope(w);
  assert.ok(Math.abs(slope(flatten(w, 1)) - base) < 1e-12);
  assert.ok(Math.abs(slope(flatten(w, 0)) - base * FAR_RIPPLE) < 1e-12);
  assert.ok(slope(flatten(w, 0.5)) > slope(flatten(w, 0)) && slope(flatten(w, 0.5)) < slope(flatten(w, 1)));
  assert.deepEqual(flatten(w, NaN), flatten(w, 0));
  assert.deepEqual(flatten(w, 7), flatten(w, 1));
});

test('a schema 3 look file carries water values and a schema 2 file none', () => {
  const look = golden.looks[0];
  const {name, water, ...aerial} = look;
  const base = {format: 'anaximander-aerial', void: 0, sky: golden.sky, regions: [{x: 1, y: 2, floor: 0, water: 5120, cells: [0, 4096]}]};
  const v3 = parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky, looks: [{...aerial, water}], regions: base.regions});
  // The current schema (4, ADR 0069) has the shape of schema 3.
  assert.equal(parseLookFile({format: base.format, version: 4, void: 0, sky: base.sky, looks: [{...aerial, water}], regions: base.regions}).water, true);
  assert.throws(() => parseLookFile({format: base.format, version: 5, void: 0, sky: base.sky, looks: [{...aerial, water}], regions: base.regions}), /unsupported/);
  assert.equal(v3.water, true);
  assert.ok(v3.looks[0].water.thick > 0);
  const v2 = parseLookFile({format: base.format, version: 2, void: 0, sky: base.sky, looks: [aerial], regions: base.regions});
  assert.equal(v2.water, false);
  assert.equal(v2.looks[0].water, null);
  // A schema 3 look without water, or with a code out of range, is refused.
  assert.throws(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky, looks: [aerial], regions: base.regions}));
  assert.throws(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky,
    looks: [{...aerial, water: {...water, fog: [0, 0, 2000]}}], regions: base.regions}));
  // The sun's elevation is capped at +-90 degrees and its azimuth at 359 3/4 (quarter degrees).
  for (const sun of [[0, 361], [0, -361], [1440, 0], [-1, 0]]) {
    assert.throws(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky,
      looks: [{...aerial, water: {...water, sun}}], regions: base.regions}), /bad water look/, String(sun));
  }
  assert.doesNotThrow(() => parseLookFile({format: base.format, version: 3, void: 0, sky: base.sky,
    looks: [{...aerial, water: {...water, sun: [1439, 360]}}], regions: base.regions}));
  const table = waterTable(v3);
  assert.equal(table.width, 7);
  assert.equal(table.data.length, 7 * 4);
});

test('the depth code is finer near the surface', () => {
  assert.equal(depthOf(0), 0);
  assert.equal(depthOf(1), 64);
  assert.ok(depthOf(1 / 255) < 0.001);
});

test('the wave phases keep single-precision arithmetic small and match the absolute positions', () => {
  const rx = 1000, ry = 1003, p = wavePhases(rx, ry);
  for (const [i, [sx, sy]] of LAYERS.entries()) {
    const local = [37.5, 101.25];
    const absolute = [(rx * 256 + local[0]) * sx, (ry * 256 + local[1]) * sy];
    const relative = [p.layers[i][0] + local[0] * sx, p.layers[i][1] + local[1] * sy];
    for (let k = 0; k < 2; k++) assert.ok(Math.abs((absolute[k] - relative[k]) - Math.round(absolute[k] - relative[k])) < 1e-6);
  }
  assert.ok(p.warp.every(a => a >= 0 && a < 2 * Math.PI));
});

test('the custom shader reads only the marker attribute, the property texture and its own uniforms', () => {
  assert.match(FRAGMENT_SHADER, /fsInput\.attributes\.anaxwater/);
  for (const property of ['depth', 'lit', 'bed']) assert.match(FRAGMENT_SHADER, new RegExp(`fsInput\\.metadata\\.${property}`));
  assert.doesNotMatch(FRAGMENT_SHADER, /czm_frameNumber|czm_time|u_time/, 'static: no time');
  // The ocean branch: marker above 1.5, bottomless, opaque, the ripple strength from the marker.
  assert.match(FRAGMENT_SHADER, /marker > 1\.5/);
  // The scene depth behind the surface (owner report 2026-12-16): the one built-in the shader reads.
  assert.match(FRAGMENT_SHADER, /czm_globeDepthTexture/);
  assert.match(FRAGMENT_SHADER, new RegExp(`${OCEAN_DEPTH}\\.0`));
  assert.match(FRAGMENT_SHADER, /if \(ocean\) \{ color = target; alpha = 1\.0; \}/);
});
