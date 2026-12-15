import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import {DEFAULT_FOV, NAME_PATTERN, PRESETS, eyeGrid, eyeOfView, exportPresets, findPreset, frustumFov, lookDirection, parseCameraParam,
  presetFromSearch, presetNames, viewForPreset} from './view3d-presets.js';
import {PITCH_MIN} from './view3d-logic.js';

const near = (actual, expected, tolerance = 1e-9) => assert.ok(Math.abs(actual - expected) <= tolerance, `${actual} vs ${expected}`);

test('the preset table is well formed: unique safe names, sane cameras, eye rounded to 0.1 m', () => {
  assert.equal(new Set(presetNames()).size, PRESETS.length);
  for (const entry of PRESETS) {
    assert.match(entry.name, NAME_PATTERN);
    assert.ok(Number.isInteger(entry.region[0]) && Number.isInteger(entry.region[1]), entry.name);
    assert.ok(entry.pitchDown >= 0 && entry.pitchDown <= 90 && entry.heading >= 0 && entry.heading < 360, entry.name);
    assert.equal(entry.fov, DEFAULT_FOV);
    for (const value of entry.eye) assert.ok(Math.abs(value * 10 - Math.round(value * 10)) < 1e-6, `${entry.name} ${value}`);
    assert.ok(entry.eye[0] >= 0 && entry.eye[0] < 256 && entry.eye[1] >= 0 && entry.eye[1] < 256, `${entry.name} eye is inside its region`);
    assert.ok(Object.isFrozen(entry));
  }
});

test('each preset looks at its target: the eye plus the look direction reaches the target', () => {
  for (const entry of PRESETS) {
    const d = lookDirection(entry);
    const distance = Math.hypot(entry.target[0] - entry.eye[0], entry.target[1] - entry.eye[1], entry.target[2] - entry.eye[2]);
    for (let axis = 0; axis < 3; axis++) near(entry.eye[axis] + d[axis] * distance, entry.target[axis], 0.1); // eye rounding
    near(Math.hypot(...d), 1);
  }
  const p30 = findPreset('water-p30');
  assert.deepEqual([p30.heading, p30.pitchDown], [90, 30]);
  assert.ok(p30.eye[0] < p30.target[0] && p30.eye[2] > p30.target[2], 'looking east and down from the west');
});

test('known preset names resolve and unknown or malformed ones do not', () => {
  assert.equal(findPreset('water-p10').name, 'water-p10');
  assert.equal(findPreset('nope'), null);
  assert.equal(presetFromSearch('?preset=water-p10').preset.name, 'water-p10');
  assert.deepEqual(presetFromSearch(''), {});
  assert.deepEqual(presetFromSearch('?reload=5'), {});
  for (const bad of ['?preset=', '?preset=../x', '?preset=WATER-P10', '?preset=water-p10%0a', '?preset=' + 'a'.repeat(65), '?preset=<script>']) {
    assert.match(presetFromSearch(bad).error, /Unknown camera preset/, bad);
  }
  assert.ok(presetFromSearch('?preset=nope').error.includes('water-p10'), 'the error lists the known names');
});

test('a camera parameter is parsed strictly', () => {
  const camera = parseCameraParam('1010,1010,80,78,37.4,90,10');
  assert.deepEqual([camera.region, camera.eye, camera.heading, camera.pitchDown, camera.fov], [[1010, 1010], [80, 78, 37.4], 90, 10, 60]);
  assert.equal(parseCameraParam('1,2,3,4,5,-90,45,35').heading, 270);
  assert.equal(parseCameraParam('1,2,3,4,5,-90,45,35').fov, 35);
  for (const bad of ['', '1,2,3', '1,2,3,4,5,6', '1,2,3,4,5,6,7,8,9', '1.5,2,3,4,5,6,7', '-1,2,3,4,5,6,7', '1,2,3,4,5,6,91', '1,2,3,4,5,6,-1',
    '1,2,3,4,5,6,7,5', '1,2,3,4,5,6,7,121', '1,2,3,4,5,6,NaN', '1,2,3,4,5,6,Infinity', '1,2,3,4,5,,7', '1,2,3,4,1e9,6,7', '1,2,0x10,4,5,6,7',
    'a'.repeat(300), '1,2,3,4,5,6,7;drop']) {
    assert.equal(parseCameraParam(bad), null, bad);
  }
  assert.match(presetFromSearch('?camera=junk').error, /camera parameter/);
  assert.equal(presetFromSearch('?camera=1010,1010,80,78,37.4,90,10').preset.name, 'custom');
  assert.equal(presetFromSearch('?preset=water-p10&camera=junk').preset.name, 'water-p10', 'a preset name wins');
});

test('the orbit view puts the camera exactly at the eye, in grid metres, for every preset', () => {
  for (const entry of PRESETS) {
    const view = viewForPreset(entry), eye = eyeGrid(entry), back = eyeOfView(view);
    near(back.x, eye.x, 1e-6); near(back.y, eye.y, 1e-6); near(back.z, eye.z, 1e-6);
    assert.ok(view.range >= 8 && view.heading >= 0 && view.heading < 2 * Math.PI, entry.name);
    near(view.pitch, -entry.pitchDown * Math.PI / 180);
  }
  const eye = eyeGrid(findPreset('water-p10'));
  assert.deepEqual([eye.x, eye.y], [1010 * 256 + 29.5, 1000 * 256 + 160]);
  // Straight down is allowed here even though dragging never reaches it (view3d-logic.js clamps the controls, not setView).
  assert.ok(viewForPreset(findPreset('land-down-1040-1010')).pitch < PITCH_MIN);
});

test('CesiumJS fov (horizontal on a wide canvas) gives the viewer vertical field of view at any aspect', () => {
  const fovy = 60 * Math.PI / 180;
  near(frustumFov(fovy, 1), fovy);
  near(frustumFov(fovy, 0.5), fovy);
  for (const aspect of [1.0001, 4 / 3, 16 / 9, 21 / 9]) {
    const fov = frustumFov(fovy, aspect);
    near(2 * Math.atan(Math.tan(fov / 2) / aspect), fovy); // CesiumJS: fovy = 2 atan(tan(fov / 2) / aspect) when aspect > 1
  }
});

test('the exported table for the fidelity scripts is current', () => {
  const committed = JSON.parse(readFileSync(new URL('../fidelity/presets.json', import.meta.url), 'utf8'));
  assert.deepEqual(committed, JSON.parse(JSON.stringify(exportPresets())),
    'run: node eng/fidelity/export-presets.mjs > eng/fidelity/presets.json');
});
