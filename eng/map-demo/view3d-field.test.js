// ADR 0076 amended: the structure field's squares and the trace of the bent ray through it, against analytic scenes.
import assert from 'node:assert/strict';
import test from 'node:test';
import {FIELD_DEPTH, FIELD_MIN_TEXEL, FIELD_REACH, FIELD_SIZE, createFieldPasses, fieldFrame, footprint, isPlant, nearFrame, overlap, structureBox} from './view3d-field.js';
import {FIELD_NORMAL_REACH, FIELD_REFINE, FIELD_STEPS, SIDE_AMBIENT, bedRay, fieldNormal, fieldSpan, fieldTexel, followWater, inColumn, shadedColour,
  structureShade, traceField} from './view3d-water.js';
import {fragmentShader} from './view3d-water-glsl.js';

const unit = v => { const l = Math.hypot(...v); return v.map(c => c / l); };
const near = (a, b, e = 1e-9) => Math.abs(a - b) <= e;

// A field drawn from solid boxes {x0, y0, x1, y1, bottom, top, colour} under a plane at `height`, over `levels`, as view3d-field.js draws it: per texel
// the highest top among the boxes covering the texel's centre and that box's bottom, the top cut at the plane.
function fieldOf(boxes, levels, height) {
  const at = (level, i, j) => {
    const f = levels[level], x = f.x0 + (i + 0.5) * f.texel, y = f.y0 + (j + 0.5) * f.texel;
    let best = null;
    for (const b of boxes) if (x >= b.x0 && x < b.x1 && y >= b.y0 && y < b.y1 && b.bottom < height && (!best || b.top > best.top)) best = b;
    return best;
  };
  const box = structureBox(boxes.map(b => ({x0: b.x0, y0: b.y0, z0: b.bottom, x1: b.x1, y1: b.y1, z1: b.top})), levels, height);
  return {levels, box, height,
    top: (level, i, j) => { const b = at(level, i, j); return b ? Math.min(b.top, height) : -Infinity; },
    bottom: (level, i, j) => { const b = at(level, i, j); return b ? b.bottom : Infinity; },
    colour: (level, i, j) => at(level, i, j)?.colour ?? null};
}
const coarse = {x0: 0, y0: 0, texel: 0.5, n: 64};
const block = {x0: 10, y0: 8, x1: 12, y1: 14, bottom: 2, top: 6, colour: [0.8, 0.2, 0.4]};

test('the footprint is the plane under the frustum, reached at most FIELD_REACH from the eye', () => {
  const eye = [100, 100, 30], corners = [unit([-1, 1, -1]), unit([1, 1, -1]), unit([-1, 3, -0.2]), unit([1, 3, -0.2])];
  const f = footprint(eye, corners, 20);
  // The near corners meet the plane 10 m down, 10 m out; the far ones 50 m out along y and as far along x.
  assert.ok(near(f.x0, 50) && near(f.x1, 150) && near(f.y0, 100) && near(f.y1, 250), JSON.stringify(f));
  // A ray above the horizon stands in at FIELD_REACH along its level direction; the box never leaves the eye's reach.
  const up = footprint(eye, [unit([0, 1, 0.5]), unit([0, -1, -1])], 20);
  assert.ok(near(up.y1, 100 + FIELD_REACH) && near(up.y0, 90), JSON.stringify(up));
  assert.deepEqual(overlap({x0: 0, y0: 0, x1: 2, y1: 2}, {x0: 1, y0: 1, x1: 3, y1: 3}), {x0: 1, y0: 1, x1: 2, y1: 2});
  assert.equal(overlap({x0: 0, y0: 0, x1: 1, y1: 1}, {x0: 1, y0: 0, x1: 2, y1: 1}), null);
});

test('a field\'s square: a power-of-two texel on whole texels holds the area, kept across a frame unless too fine or twice too coarse', () => {
  const area = {x0: 1000.3, y0: 2000.7, x1: 1200.1, y1: 2100};
  const f = fieldFrame(area);
  assert.equal(f.n, FIELD_SIZE);
  assert.ok(Number.isInteger(Math.log2(f.texel)));
  assert.ok(f.x0 <= area.x0 && f.y0 <= area.y0 && f.x0 + f.n * f.texel >= area.x1 && f.y0 + f.n * f.texel >= area.y1);
  assert.ok(Number.isInteger(f.x0 / f.texel) && Number.isInteger(f.y0 / f.texel));
  assert.ok(fieldFrame(area, f.texel / 2).texel === f.texel, 'a finer texel than needed is not kept');
  assert.ok(fieldFrame(area, f.texel * 2).texel === f.texel * 2 && fieldFrame(area, f.texel * 4).texel === f.texel, 'kept to twice');
  assert.equal(fieldFrame({x0: 0, y0: 0, x1: 1, y1: 1}).texel, FIELD_MIN_TEXEL);
  // The near square: a fine texel ahead of the eye, null where it would be no finer than the far one.
  const n = nearFrame([1100, 2050, 30], [0, 1], 20, 2 * Math.tan(Math.PI / 6) / 900, f);
  assert.ok(n && n.texel < f.texel && Number.isInteger(Math.log2(n.texel)), JSON.stringify(n));
  const cy = n.y0 + n.n * n.texel / 2;
  assert.ok(cy > 2050 && n.x0 <= 1100 && n.x0 + n.n * n.texel >= 1100, 'ahead of the eye along its level direction');
  assert.equal(nearFrame([1100, 2050, 3000], [0, 1], 20, 2 * Math.tan(Math.PI / 6) / 900, f), null);
});

test('the structures\' box keeps what reaches under the plane within the squares, clipped to the field\'s depth', () => {
  const boxes = [{x0: 5, y0: 5, z0: -100, x1: 8, y1: 8, z1: 30}, {x0: 20, y0: 20, z0: 25, x1: 21, y1: 21, z1: 26}, {x0: 500, y0: 5, z0: 0, x1: 501, y1: 6, z1: 1}];
  assert.deepEqual(structureBox(boxes, [coarse], 20), {x0: 5, y0: 5, z0: 20 - FIELD_DEPTH, x1: 8, y1: 8, z1: 20});
  assert.equal(structureBox(boxes.slice(1), [coarse], 20), null);
});

test('the field trace meets a column\'s top, side and bottom, the nearer face first, with the face\'s outward normal', () => {
  const field = fieldOf([block], [coarse], 10);
  // Steeply down onto the top.
  const down = unit([0.1, 0, -1]), top = traceField([11, 11, 10], down, field, 50);
  assert.equal(top.kind, 'hit');
  assert.equal(top.face, 'top');
  assert.deepEqual(top.normal, [0, 0, 1]);
  assert.ok(near(top.point[2], 6, 0.05) && near(top.point[0], 11.4, 0.01), JSON.stringify(top.point));
  // At 45 degrees from the west: the west side, at x = 10 and z = 5.
  const side = traceField([5, 11, 10], unit([1, 0, -1]), field, 50);
  assert.equal(side.face, 'side');
  assert.ok(near(side.normal[0], -1) && near(side.normal[1], 0) && side.normal[2] === 0, JSON.stringify(side.normal));
  assert.ok(near(side.point[0], 10, 0.05) && near(side.point[2], 5, 0.05), JSON.stringify(side.point));
  // Up from under it: the bottom.
  const bottom = traceField([11, 11, 0], unit([0.05, 0, 1]), field, 50);
  assert.equal(bottom.face, 'bottom');
  assert.deepEqual(bottom.normal, [0, 0, -1]);
  assert.ok(near(bottom.point[2], 2, 0.05));
  // Level under the column's bottom: nothing. Stopped short of it (the bed nearer): nothing.
  assert.equal(traceField([8, 11, 1], [1, 0, 0], field, 50).kind, 'none');
  assert.equal(traceField([5, 11, 10], unit([1, 0, -1]), field, 6).kind, 'none');
  // Starting inside: a hit where it starts.
  const inside = traceField([11, 11, 5], down, field, 50);
  assert.ok(inside.kind === 'hit' && inside.s === 0 && inside.face === 'top');
  // An empty field (no box) meets nothing.
  assert.equal(traceField([11, 11, 10], down, {...field, box: null}, 50).kind, 'none');
  assert.ok(FIELD_STEPS >= 16 && FIELD_REFINE >= 4 && FIELD_NORMAL_REACH >= 1);
});

test('the field trace reads the fine square first: a post thinner than the coarse texel is met where it stands', () => {
  const fine = {x0: 8, y0: 8, texel: 0.0625, n: 128};
  const post = {x0: 10, y0: 10, x1: 10.25, y1: 10.25, bottom: 0, top: 12, colour: [0.5, 0.3, 0.1]};
  const field = fieldOf([post], [fine, coarse], 10);
  assert.deepEqual(fieldTexel(field, 10.1, 10.1), [32, 33, 0].map((v, k) => (k === 2 ? 0 : Math.floor((10.1 - 8) / 0.0625))));
  assert.deepEqual(fieldTexel(field, 20, 20), [40, 40, 1]);
  assert.equal(fieldTexel(field, -1, 0), null);
  const hit = traceField([9, 10.12, 10], unit([1, 0, -1]), field, 50);
  assert.equal(hit.kind, 'hit');
  assert.equal(hit.texel[2], 0);
  assert.ok(near(hit.point[0], 10, 0.02), JSON.stringify(hit.point));
  assert.equal(field.top(0, ...hit.texel.slice(0, 2)), 10, 'a post standing out of the water is cut at the plane');
});

test('a tilted top is a top, not a side: steps of a few centimetres between its texels are not taken for walls', () => {
  // A slab whose top rises 1 cm a texel eastward (a 2 % tilt): every ray from above meets its top.
  const steps = Array.from({length: 8}, (_, k) => ({x0: 10 + k * 0.5, y0: 10, x1: 10.5 + k * 0.5, y1: 14, bottom: 2, top: 6 + 0.01 * k, colour: [1, 1, 1]}));
  const field = fieldOf(steps, [coarse], 10);
  let sides = 0;
  for (let k = 0; k < 64; k++) {
    const hit = traceField([9.5 + k * 0.07, 12, 10], unit([0.6, 0.05, -1]), field, 50);
    if (hit.kind === 'hit' && hit.face !== 'top') sides++;
  }
  assert.equal(sides, 0);
});

test('a side is shaded by its facing against the top, smoothly over a slanted side drawn in steps', () => {
  const light = unit([0.3, -0.5, 0.8]);
  assert.equal(structureShade([0, 0, 1], light), 1);
  assert.ok(near(structureShade([0, 1, 0], light), SIDE_AMBIENT / (SIDE_AMBIENT + (1 - SIDE_AMBIENT) * light[2])));
  assert.ok(structureShade([0, -1, 0], light) > structureShade([0, 1, 0], light));
  assert.ok(structureShade([0, -1, 0], unit([0, -1, 0.01])) === 2, 'at most twice the top');
  assert.deepEqual(shadedColour([0.5, 0.5, 0.5], 1).map(c => +c.toFixed(12)), [0.5, 0.5, 0.5]);
  // A wall at 30 degrees off the x axis, drawn in 0.5 m texels: its normals over its run stay within 20 degrees of the true one.
  const angle = Math.PI / 6, n = [-Math.sin(angle), Math.cos(angle)];
  const field = {levels: [coarse], box: {x0: 0, y0: 0, z0: 0, x1: 32, y1: 32, z1: 10},
    top: (l, i, j) => ((i + 0.5) * 0.5 - 16) * n[0] + ((j + 0.5) * 0.5 - 16) * n[1] < 0 ? 8 : -Infinity, bottom: () => 0};
  for (let t = -4; t <= 4; t += 0.37) {
    const q = [16 + Math.cos(angle) * t, 16 + Math.sin(angle) * t, 5];
    const got = fieldNormal(field, q, 0.5, [0, 0, 0]);
    assert.ok(got[0] * n[0] + got[1] * n[1] > Math.cos(Math.PI / 9), `${t}: ${got}`);
  }
  assert.ok(inColumn(field, [16 - n[0], 16 - n[1], 5]) && !inColumn(field, [16 + n[0], 16 + n[1], 5]));
  const span = fieldSpan([0, 16, 20], [1, 0, 0], field.box, 100);
  assert.ok(span.b <= span.a, 'above the box: no stretch');
  const across = fieldSpan([-5, 16, 5], [1, 0, 0], field.box, 100);
  assert.deepEqual([across.a, across.b, across.axis], [5, 37, 0]);
});

test('the bent ray takes a submerged structure the field holds, behind anything the screen shows, and the bed where there is none', () => {
  // Water 10 m deep over a flat bed; a block standing on it seen from above the water 20 m away; the screen shows a wall in front of it (the case the
  // screen-space march lost).
  const bed = {x0: 0, y0: 0, size: 64, heightAt: () => 0};
  const field = fieldOf([{...block, x0: 20, x1: 24, y0: 10, y1: 14, bottom: 0, top: 6}], [coarse], 10);
  const eye = [5, 12, 16], view = unit([1, 0, -0.6]), distance = 6 / 0.6 * Math.hypot(1, 0.6);
  const forward = view, wall = () => 2;
  const input = {view, distance, forward, normal: [0, 0, 1], pane: false, sceneZ: wall(view), eye, top: 10, ocean: null};
  const r = bedRay(input, wall, bed, field);
  assert.equal(r.reason, 'structure');
  assert.equal(r.structure.face, 'side');
  assert.ok(near(r.structure.point[0], 20, 0.05));
  const none = bedRay(input, wall, bed, {...field, box: null});
  assert.equal(none.reason, 'bed');
  const f = followWater(input, {sceneAlong: wall, sceneBelow: wall, bed, field, waterIn: () => 10, exitNormal: () => [0, 0, 1], voidAt: () => false});
  assert.ok(f.behind.structure && f.behind.structure.face === 'side', JSON.stringify(f.behind));
});

// The leg in the air beyond where the ray leaves the water is hazed from there; the haze pass hazes the eye's stretch to the
// water. The followed ray's three stretches (eye to water, in the water, in the air) meet end to end, so each metre is hazed once.
test('the leg in the air starts where the ray leaves the water and the three stretches meet end to end', () => {
  const eye = [230, 128, 30], view = unit([1, 0, -0.5]), distance = 10 * Math.hypot(1, 0.5);
  const input = {view, distance, forward: view, normal: [0, 0, 1], pane: false, sceneZ: Infinity, eye, top: 20, ocean: 0};
  const scene = {sceneAlong: () => Infinity, waterIn: (cx, cy) => (cx === 0 && cy === 0 ? 20 : null), exitNormal: () => [0, 0, 1],
    voidAt: (cx, cy) => !(cx === 0 && cy === 0)};
  const f = followWater(input, scene);
  assert.ok(f.behind?.ocean && f.air, JSON.stringify(f));
  assert.ok(near(f.air.from[0], 256, 1e-6), 'it leaves through the pane at the region edge');
  const water = eye.map((c, k) => c + view[k] * distance);
  for (let k = 0; k < 3; k++) assert.ok(near(f.air.from[k], water[k] + f.ray.dir[k] * f.path, 1e-9));
  assert.ok(near(distance + f.path + f.air.length, f.behind.ocean.distance, 1e-9), 'eye to water, in the water and the leg in the air add up');
  // The page: a pane's one walk's code, run a second time for the leg in the air (from where the ray leaves, with the eye's own view of its direction) only
  // with the haze (LEGS), the reflected leg's walk otherwise unchanged; the walk is called once per kind.
  for (const kind of [false, true, 'ocean']) {
    const text = fragmentShader(kind);
    assert.ok(text.includes('int walks = airLeg >= 0.0 && shows != SHOW_NONE ? 2 : 1;') && text.includes('legWalk(air ? airFrom : p, air ? airDir : rDir,')
      && text.includes('air ? transpose(u_eyeToGrid) * airDir : rEye'), String(kind));
    assert.equal(text.split('  WALKS(').length, 2, 'the panes walk the leg in the air; the surfaces and the ocean keep the one walk');
    assert.equal(text.split('legWalk(').length, 5, 'the definition, the panes\' walks with and without the haze, the surfaces\' walk');
    assert.ok(text.includes('airFrom = p + dir * l;') && text.includes('airFrom = e;') && text.includes('airFrom = e + b * l2;'));
  }
});

test('a Linden plant is an instanced mesh or a mesh under a node marked as a plant (ADR 0080); a structure is neither', () => {
  const node = {userData: {anaximander: {plant: {kind: 'tree', species: 3, lod: 0}}}, parent: null};
  assert.equal(isPlant({isInstancedMesh: true, userData: {}, parent: null}), true);
  assert.equal(isPlant({userData: {}, parent: node}), true);
  assert.equal(isPlant({userData: {}, parent: {userData: {}, parent: null}}), false);
});

test('the fields draw an instanced plant by its instance matrices and cut its leaves by its mask', () => {
  // A stand-in for three's classes: only what createFieldPasses touches before a frame is drawn.
  const made = [];
  class Material { constructor(o) { Object.assign(this, o); made.push(this); } dispose() {} }
  class V { set() { return this; } copy() { return this; } }
  const THREE = {RawShaderMaterial: Material, GLSL3: '300 es', DoubleSide: 2, Color: class extends V { setRGB() { return this; } }, Vector3: V,
    OrthographicCamera: class { constructor() { this.quaternion = {setFromAxisAngle() {}}; this.layers = {set() {}}; } }, Box3: V};
  createFieldPasses({THREE, engine: {renderer: {}, scene: {}}});
  const [top, bottom] = made;
  for (const material of [top, bottom]) {
    assert.match(material.vertexShader, /in mat4 instanceMatrix;/);
    assert.match(material.vertexShader, /u_instanced > 0\.5 \? instanceMatrix \* vec4\(position, 1\.0\)/);
    assert.match(material.fragmentShader, /u_alphaTest > 0\.0 && .*< u_alphaTest\) discard;/);
    const map = {}, own = {map, alphaTest: 0.5, color: null, vertexColors: true};
    material.onBeforeRender(null, null, null, {getAttribute: () => ({})}, {isInstancedMesh: true, material: own}, null);
    assert.equal(material.uniforms.u_instanced.value, 1);
    assert.equal(material.uniforms.u_alphaTest.value, 0.5);
    assert.equal(material.uniforms.map.value, map);
    material.onBeforeRender(null, null, null, {getAttribute: () => null}, {material: {map: null}}, null);
    assert.equal(material.uniforms.u_instanced.value, 0);
    assert.equal(material.uniforms.u_alphaTest.value, 0);
  }
});

test('the fields colour a plant with its baked light as its own material does, and other meshes without it', () => {
  const made = [];
  class Material { constructor(o) { Object.assign(this, o); made.push(this); } dispose() {} }
  class V { set() { return this; } copy() { return this; } }
  const THREE = {RawShaderMaterial: Material, GLSL3: '300 es', DoubleSide: 2, Color: class extends V { setRGB() { return this; } }, Vector3: V,
    OrthographicCamera: class { constructor() { this.quaternion = {setFromAxisAngle() {}}; this.layers = {set() {}}; } }, Box3: V};
  createFieldPasses({THREE, engine: {renderer: {}, scene: {}}});
  const [top] = made;
  assert.match(top.vertexShader, /in float _LIGHTGRID;/);
  assert.match(top.vertexShader, /vAnaxLocal = position;/);
  assert.match(top.fragmentShader, /anaxPlantLight\(vColor\.rgb, vAnaxAmbient, anaxGridSample\(vAnaxLocal, vAnaxSlot\)\)/);
  assert.match(top.fragmentShader, /anaxPlantLight\(vColor\.rgb, vAnaxAmbient, vAnaxLight\)/);
  const grid = {isTexture: true}, min = {}, size = {}, layout = {};
  const uniforms = {anaxLightGrid: {value: grid}, anaxBoxMin: {value: min}, anaxBoxSize: {value: size}, anaxGridLayout: {value: layout}, anaxLocalRange: {value: 16}};
  const plant = {map: null, alphaTest: 0.5, vertexColors: true, userData: {anaxPlantLight: {mode: 1, uniforms}}};
  top.onBeforeRender(null, null, null, {getAttribute: () => ({})}, {isInstancedMesh: true, material: plant}, null);
  assert.equal(top.uniforms.u_plantLight.value, 1);
  assert.equal(top.uniforms.anaxLightGrid.value, grid);
  assert.equal(top.uniforms.anaxBoxMin.value, min);
  assert.equal(top.uniforms.anaxLocalRange.value, 16);
  top.onBeforeRender(null, null, null, {getAttribute: () => ({})}, {material: {map: null, userData: {}}}, null);
  assert.equal(top.uniforms.u_plantLight.value, 0);
  assert.equal(top.uniforms.anaxLightGrid.value, null);
});
