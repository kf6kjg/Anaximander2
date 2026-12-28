// ADR 0076 amended: the structure field's squares and the trace of the bent ray through it, against analytic scenes.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import test from 'node:test';
import * as fieldModule from './view3d-field.js';
import {FIELD_DEPTH, FIELD_FLUSH, FIELD_GAP, FIELD_MIN_TEXEL, FIELD_REACH, FIELD_SAMPLES, FIELD_SIZE, FIELD_TALL, columnOf, createFieldPasses, crossesPlane, cutByPlane, fieldFrame, footprint, isPlant, nearFrame, nearness, overlap, structureBox} from './view3d-field.js';
import {FIELD_CELLS, FIELD_COARSE, FIELD_NORMAL_REACH, FIELD_PLANE_TOLERANCE, IOR, SIDE_AMBIENT, bedRay, coarseCell, fieldFor, fieldNormal, fieldSpan, fieldTexel,
  followWater, gridWalk, inColumn, shadedColour, SIDE_SEEN_SLANT, SIDE_SEEN_TEXELS, sideSeen, sideTolerance, soundAt, structureShade, traceField} from './view3d-water.js';
import {waterRay} from './view3d-water-ray.js';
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

// ADR 0076 amended 2026-12-21: a structure on a bed deeper than the 80 m the field saw was left out of it, so refraction lost it.
test('the field reaches the deepest bed of its plane\'s tiles and the margin, and 80 m where none is deeper: a build 230 m down is found', () => {
  const {fieldDepth} = fieldModule;
  assert.deepEqual([fieldDepth(undefined), fieldDepth(0), fieldDepth(64), fieldDepth(65), fieldDepth(251), fieldDepth(1e9)], [80, 80, 80, 81, 267, 4112]);
  const top = 255, depth = fieldDepth(251), build = {x0: 10, y0: 8, x1: 14, y1: 14, bottom: 4, top: 25, colour: [0.8, 0.2, 0.4]};
  const boxes = [{x0: 10, y0: 8, z0: 4, x1: 14, y1: 14, z1: 25}];
  assert.equal(structureBox(boxes, [coarse], top), null, 'out of an 80 m field\'s reach');
  const box = structureBox(boxes, [coarse], top, depth);
  assert.deepEqual(box, {x0: 10, y0: 8, z0: 4, x1: 14, y1: 14, z1: 25});
  // The field's half floats hold heights under the plane: to an eighth of a metre between 128 and 256 m down.
  const eighth = z => top + Math.round((z - top) * 8) / 8;
  const field = {...fieldOf([build], [coarse], top), box, top: (l, i, j) => i >= 20 && i < 28 && j >= 16 && j < 28 ? eighth(25.05) : -Infinity};
  const bed = {x0: 0, y0: 0, size: 256, range: 251, heightAt: () => 4};
  const input = {view: [0, 0, -1], distance: 20, forward: [0, 0, -1], normal: [0, 0, 1], pane: false, sceneZ: Infinity, eye: [12, 11, top + 20], top, ocean: null};
  const ray = bedRay(input, () => Infinity, bed, field);
  assert.equal(ray.reason, 'structure');
  assert.ok(near(ray.scene, 230, 0.13), `${ray.scene}`);
  const beside = bedRay({...input, eye: [30, 11, top + 20]}, () => Infinity, bed, field);
  assert.deepEqual([beside.reason, near(beside.scene, 251, 1e-6)], ['bed', true]);
});

test('the field passes draw each plane to its own depth: the cameras\' reach, the cleared floor and the open box\'s', () => {
  class V { constructor() { this.x = this.y = this.z = 0; } set(x, y, z) { Object.assign(this, {x, y, z}); return this; } copy() { return this; } setRGB(r) { this.r = r; return this; } setScalar() { return this; } }
  const cameras = [], floors = [], clears = [], reaches = [], overs = [], cuts = [], drawn = [];
  class Camera { constructor(l, r, t, b, near, far) { Object.assign(this, {near, far, position: new V(), quaternion: {setFromAxisAngle() {}}, layers: {set() {}}}); cameras.push(this); } updateProjectionMatrix() {} updateMatrixWorld() {} }
  class Material { constructor(o) { Object.assign(this, o); } dispose() {} }
  class Target { constructor(width, height) { Object.assign(this, {width, height}); this.textures = [{}, {}]; this.texture = this.textures[0]; this.viewport = this.scissor = new V(); } dispose() {} }
  let highest = 250;
  class Box3 { constructor() { this.min = {x: 0, y: 0, z: 4}; this.max = {x: 8, y: 8, get z() { return highest; }}; } copy() { return this; } applyMatrix4() { return this; } }
  const THREE = {RawShaderMaterial: Material, GLSL3: '', Color: V, Vector3: V, OrthographicCamera: Camera, Box3, WebGLRenderTarget: Target, BufferGeometry: class { setAttribute() {} dispose() {} },
    Float32BufferAttribute: class {}, Mesh: class { constructor(geometry, material) { this.material = material; this.layers = {set() {}}; } }, Scene: class { add(mesh) { this.mesh = mesh; } }};
  const scene = {overrideMaterial: null};
  const renderer = {setRenderTarget() {}, setClearColor: c => clears.push(c.r), clear() {}, render(what, camera) {
    drawn.push(what === scene ? scene.overrideMaterial.name : what.mesh.material.name);
    if (what === scene && scene.overrideMaterial.name === 'anax-field-over') { overs.push([camera.far, camera.position.z]); return; }
    if (what === scene && scene.overrideMaterial.name === 'anax-field-top') cuts.push(scene.overrideMaterial.uniforms.u_cut.value);
    if (what === scene) { floors.push(scene.overrideMaterial.uniforms.u_floor.value); reaches.push([camera.far, camera.position.z]); } }};
  const fields = createFieldPasses({THREE, engine: {renderer, scene, origin: {x: 0, y: 0}}});
  const mesh = {isMesh: true, visible: true, parent: null, userData: {anaxStructure: true}, geometry: {boundingBox: {}}, matrixWorld: {}};
  fields.adopt({traverse: f => f(mesh)});
  const corners = [unit([-1, 1, -1]), unit([1, 1, -1]), unit([-1, -1, -1]), unit([1, -1, -1])], area = {x0: 0, y0: 0, x1: 256, y1: 256};
  for (const [range, depth] of [[64, 80], [251, 267]]) {
    floors.length = clears.length = reaches.length = 0;
    fields.frame([{key: 1, height: 255, distance: 5, water: area, range}], [4, 4, 260], corners, 0.001);
    assert.equal(fields.count, 1);
    assert.ok(floors.length >= 2 && floors.every(f => f === depth), `${range}: ${floors}`);
    assert.ok(clears.includes(1 + depth), `${range}: a texel with nothing seen from below it is open down to the floor: ${clears}`);
    assert.ok(reaches.every(([far, z]) => far === depth && (z === 255 || z === 255 - depth)), `${range}: ${JSON.stringify(reaches)}`);
    assert.equal(fields.fields[0].box.z0, Math.max(4, 255 - depth));
  }
  // What stands over the plane is drawn only where a structure crosses it, once a square, from just under the plane to over the highest structure; the
  // build at 250 m that stays under the water costs nothing more and is cut nowhere.
  assert.deepEqual([overs.length, fields.overs], [0, 0]);
  assert.ok(cuts.length >= 2 && cuts.every(c => c === 0));
  highest = 300;
  cuts.length = 0;
  fields.frame([{key: 1, height: 255, distance: 5, water: area, range: 251}], [4, 4, 260], corners, 0.001);
  assert.equal(fields.overs, 1);
  assert.equal(overs.length, fields.fields[0].levels.length);
  assert.ok(overs.every(([far, z]) => z === 255 - FIELD_FLUSH && z + far >= 300), JSON.stringify(overs));
  // A square is seen down from the plane and, a second time, from the water kept.
  assert.ok(cuts.length === 2 * overs.length && cuts.every(c => c === 1));
  // Two solids a texel take three more draws of the structures a square than one: the counts, and the looks down and up from the water kept.
  const levels = fields.fields[0].levels.length;
  // Each pass has its program made beforehand (ADR 0095), with the caustic tier's define for the tops alone.
  const entries = fields.programEntries(2);
  const frame = layers => {
    drawn.length = 0;
    fields.frame([{key: 1, height: 255, distance: 5, water: area, range: 251}], [4, 4, 260], corners, 0.001, layers);
    return drawn.reduce((n, name) => ({...n, [name.replace('anax-field-', '')]: (n[name.replace('anax-field-', '')] ?? 0) + 1}), {});
  };
  assert.deepEqual(frame(2), {over: levels, top: 2 * levels, bottom: 2 * levels, count: levels, gap: levels, columns: levels, colour: 2 * levels, coarse: 1});
  assert.equal(fields.seconds, 1);
  assert.deepEqual([...new Set(drawn)].sort(), entries.map(e => e.material.name).sort());
  assert.deepEqual(entries.filter(e => Object.keys(e.defines).length).map(e => [e.key, e.defines]), [['field-top', {CAUSTICS: 2}]]);
  assert.ok(new Set(entries.map(e => e.key)).size === 8 && entries.every(e => e.mesh));
  assert.deepEqual(frame(1), {over: levels, top: levels, bottom: levels, columns: levels, colour: levels, coarse: 1});
  assert.equal(fields.seconds, 0);
});

// ADR 0076 amended 2026-12-22: a region's builds are one mesh, so whether the plane cuts a back face seen from above is asked at each texel.
test('the plane cuts a back face seen from above only where a solid goes on through it at that texel', () => {
  // The faces over the plane at a texel, [height over the plane, +1 a back face seen looking up (a solid is left) or -1 a front one (entered)].
  const cut = faces => {
    const nearest = side => Math.max(0, ...faces.filter(f => f[1] === side).map(f => nearness(f[0])));
    return cutByPlane(nearest(1), nearest(-1), faces.reduce((sum, f) => sum + f[1], 0));
  };
  assert.equal(cut([]), false, 'nothing over it: an open or inside-out piece, or a hull open to the sky');
  assert.equal(cut([[3, 1]]), true, 'a post: its top');
  assert.equal(cut([[2, -1], [2.5, 1], [2.8, 1]]), true, 'a post that ends inside its deck: the deck\'s underside comes first');
  assert.equal(cut([[1, 1], [6, -1], [7, 1]]), true, 'a hull under a closed roof');
  assert.equal(cut([[1, 1], [6, -1]]), true, 'and under an open one');
  assert.equal(cut([[0.7, -1], [3, 1]]), false, 'a closed platform clear over the water, over a piece far below (Lantern Deep)');
  assert.equal(cut([[0, 1]]), true, 'a slab flush with the water, seen from FIELD_FLUSH under the plane');
  assert.equal(cut([[2, 1], [2, -1]]), false, 'a sheet with two faces at one height is no solid');
  assert.ok(nearness(0) === 1 && nearness(3) > nearness(3.5) && nearness(4000) > 0);
});

test('a structure crosses a plane where its box holds the plane\'s height within the field\'s squares', () => {
  const at = (z0, z1, x0 = 5) => ({x0, y0: 5, z0, x1: x0 + 3, y1: 8, z1});
  assert.equal(crossesPlane([at(4, 258)], [coarse], 255), true);
  assert.equal(crossesPlane([at(4, 255)], [coarse], 255), true, 'flush');
  assert.equal(crossesPlane([at(4, 212), at(256, 258)], [coarse], 255), false, 'all under it, and all over it');
  assert.equal(crossesPlane([at(4, 258, 900)], [coarse], 255), false, 'beside the squares');
  assert.equal(crossesPlane([at(4, 258, 900)], [coarse, {x0: 890, y0: 0, texel: 1 / 32, n: 1024}], 255), true, 'in the other square');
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
  assert.ok(FIELD_COARSE >= 4 && FIELD_CELLS >= 64 && FIELD_NORMAL_REACH >= 1);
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

// The sunken cube's walls lean out by a hair, so straight down the top camera sees a sliver of each wall along the top's edge: the
// edge texel holds the wall's colour and a height part way down it. A side ray under that height met the edge texel (the wall's dark colour), one over
// it the next texel (the top's): bands across the side where the height changes along it. A side now takes the colour the opaque pass drew at its point.
test('a side shows the colour the opaque pass drew at its point, not the column\'s seen from above, where that pass drew that very point', () => {
  const wall = [0.34, 0.1, 0.04], topColour = [0.65, 0.2, 0.08];
  // The cube's west edge in 0.5 m texels: a sliver texel (x 9.5 to 10) 4 m high, the cube (x 10 to 12) 6 m high.
  const field = fieldOf([{x0: 9.5, y0: 8, x1: 10, y1: 14, bottom: 2, top: 4, colour: wall}, {...block, colour: topColour}], [coarse], 10);
  const low = traceField([2.5, 11, 10], unit([1, 0, -1]), field, 50), high = traceField([5, 11, 10], unit([1, 0, -1]), field, 50);
  assert.ok(low.face === 'side' && high.face === 'side', JSON.stringify([low, high]));
  assert.deepEqual([field.colour(...[low.texel[2], low.texel[0], low.texel[1]]), field.colour(high.texel[2], high.texel[0], high.texel[1])], [wall, topColour],
    'the field gives two colours to one side: the wall\'s under the sliver\'s height, the top\'s over it (the bands)');
  // Each hit faces the eye; where the opaque pass drew it (the depth there within the tolerance), its colour is the side's own, whatever the texel.
  const z = 20, size = 0.5, cosine = -Math.SQRT1_2;
  assert.ok(sideSeen(z, z, 1, size, cosine) && sideSeen(z, z + 0.4, 1, size, cosine) && sideSeen(z, z - 0.4, 1, size, cosine));
  assert.ok(!sideSeen(z, z - 3, 1, size, cosine), 'something in front of the point (above the water) hides it: the field\'s shading stands');
  assert.ok(!sideSeen(z, z + 3, 1, size, cosine), 'the screen shows something behind it there: not this point');
  assert.ok(!sideSeen(z, Infinity, 1, size, cosine) && !sideSeen(-1, -1, 1, size, cosine), 'nothing drawn, or behind the eye');
  assert.ok(!sideSeen(z, z, 0.5, size, cosine), 'a pixel covered in part (a silhouette) mixes another colour in');
  // The tolerance: the march's thickness, or two texels across the face at its slant (a grazing look at a coarse texel reaches farther).
  assert.equal(sideTolerance(z, 1 / 32, 1), Math.max(0.5, 0.03 * z));
  assert.ok(near(sideTolerance(z, 0.5, 0.1), SIDE_SEEN_TEXELS * 0.5 / SIDE_SEEN_SLANT));
  assert.ok(near(sideTolerance(z, 0.5, -0.8), Math.max(0.6, SIDE_SEEN_TEXELS * 0.5 / 0.8)));
  // The page's shader: a side's colour is the opaque pass's at the hit's own pixel under the same test, the shaded column's elsewhere.
  const text = fragmentShader(false);
  assert.ok(text.includes('vec4 drawn = textureLod(sceneColor, st, 0.0);') && text.includes('abs(zs - z) <= max(max(MARCH_THICKNESS, MARCH_THICKNESS_SHARE * z), SIDE_SEEN_TEXELS * size / slant)')
    && text.includes('drawn.a >= 254.5 / 255.0') && text.includes('return drawn.rgb;'), 'fieldColour reads the side from the opaque pass');
  assert.ok(text.indexOf('return drawn.rgb;') < text.indexOf('float k = min((SIDE_AMBIENT'), 'before the shaded column');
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
  // The page's ray (ADR 0101) takes it alike, with the same path.
  const page = waterRay(input, {sceneAlong: wall, bed, field, waterIn: () => 10, exitNormal: () => [0, 0, 1]});
  assert.deepEqual([page.ends, page.behind.structure.face, page.path], ['structure', 'side', f.path]);
});

// The leg in the air beyond where the ray leaves the water is hazed from there; the haze pass hazes the eye's stretch to the
// water. The followed ray's three stretches (eye to water, in the water, in the air) meet end to end, so each metre is hazed once.
test('the leg in the air starts where the ray leaves the water and the three stretches meet end to end', () => {
  const eye = [230, 128, 30], view = unit([1, 0, -0.5]), distance = 10 * Math.hypot(1, 0.5);
  const input = {view, distance, forward: view, normal: [0, 0, 1], pane: false, sceneZ: Infinity, eye, top: 20};
  const scene = {sceneAlong: () => Infinity, waterIn: (cx, cy) => (cx === 0 && cy === 0 ? 20 : 0), exitNormal: () => [0, 0, 1], ocean: 0};
  const f = waterRay(input, scene);
  assert.ok(f.behind?.water && f.air, JSON.stringify(f));
  assert.ok(near(f.air.from[0], 256, 1e-6), 'it leaves through the pane at the region edge');
  const water = eye.map((c, k) => c + view[k] * distance);
  for (let k = 0; k < 3; k++) assert.ok(near(f.air.from[k], water[k] + f.legs[0].dir[k] * f.path, 1e-9));
  assert.ok(near(distance + f.path + f.air.length, f.behind.water.distance, 1e-9), 'eye to water, in the water and the leg in the air add up');
  // The page: a pane's one walk's code, run a second time for the leg in the air (from where the ray leaves, with the eye's own view of its direction) only
  // with the haze (LEGS), the reflected leg's walk otherwise unchanged; the walk is called once per kind.
  for (const kind of [false, true, 'ocean']) {
    const text = fragmentShader(kind);
    assert.ok(text.includes('int walks = r_airLeg >= 0.0 ? 2 : 1;') && text.includes('legWalk(air ? r_from : p, air ? r_dir : rDir,')
      && text.includes('air ? transpose(u_eyeToGrid) * r_dir : rEye'), String(kind));
    assert.equal(text.split('  WALKS(').length, 2, 'the panes walk the leg in the air; the surfaces and the ocean keep the one walk');
    assert.equal(text.split('legWalk(').length, 5, 'the definition, the panes\' walks with and without the haze, the surfaces\' walk');
    assert.ok(text.includes('inAir(o, d, m == M_HIT ? crossed : NODEPTH);') && text.includes('inAir(p + v * l, v,'), 'from where the ray leaves');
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
  assert.match(top.fragmentShader, /sample_ = anaxGridSample\(vAnaxLocal, vAnaxSlot\);\s+c \*= anaxPlantLight\(vColor\.rgb, vAnaxAmbient, sample_, vAnaxWater\)/);
  assert.match(top.fragmentShader, /anaxPlantLight\(vColor\.rgb, vAnaxAmbient, vAnaxLight, vAnaxWater\)/);
  // A submerged plant's tint (ADR 0087) only where its mesh has one: other meshes read white.
  assert.match(top.vertexShader, /in vec4 _WATER;/);
  assert.match(top.vertexShader, /vAnaxWater = u_plantWater > 0\.5 \? _WATER\.rgb : vec3\(1\.0\);/);
  const grid = {isTexture: true}, min = {}, size = {}, layout = {};
  const uniforms = {anaxLightGrid: {value: grid}, anaxBoxMin: {value: min}, anaxBoxSize: {value: size}, anaxGridLayout: {value: layout}, anaxLocalRange: {value: 16}};
  const plant = {map: null, alphaTest: 0.5, vertexColors: true, userData: {anaxPlantLight: {mode: 1, uniforms}}};
  top.onBeforeRender(null, null, null, {getAttribute: () => ({})}, {isInstancedMesh: true, material: plant}, null);
  assert.equal(top.uniforms.u_plantLight.value, 1);
  assert.equal(top.uniforms.u_plantWater.value, 0, 'a dry plant reads no tint');
  assert.equal(top.uniforms.anaxLightGrid.value, grid);
  assert.equal(top.uniforms.anaxBoxMin.value, min);
  assert.equal(top.uniforms.anaxLocalRange.value, 16);
  const wet = {...plant, userData: {anaxPlantLight: {mode: 2, water: true, uniforms}}};
  top.onBeforeRender(null, null, null, {getAttribute: () => ({})}, {isInstancedMesh: true, material: wet}, null);
  assert.equal(top.uniforms.u_plantWater.value, 1, 'a submerged plant reads its tint');
  top.onBeforeRender(null, null, null, {getAttribute: () => ({})}, {material: {map: null, userData: {}}}, null);
  assert.equal(top.uniforms.u_plantLight.value, 0);
  assert.equal(top.uniforms.u_plantWater.value, 0);
  assert.equal(top.uniforms.anaxLightGrid.value, null);
});

// The trace walks the field's texels, so it meets every column the ray passes through, however thin, where the earlier 32 even steps along
// the ray passed through it.
const refract = v => { const eta = 1 / IOR, c = -v[2]; return unit([eta * v[0], eta * v[1], eta * v[2] + eta * c - Math.sqrt(1 - eta * eta * (1 - c * c))]); };
// Whether a ray from p along d meets the box {x0, x1, y0, y1, bottom, top} within `end` metres.
const meets = (p, d, b, end) => {
  let a = 0, e = end;
  const lo = [b.x0, b.y0, b.bottom], hi = [b.x1, b.y1, b.top];
  for (let k = 0; k < 3; k++) {
    if (d[k] === 0) { if (p[k] < lo[k] || p[k] > hi[k]) return false; continue; }
    const t1 = (lo[k] - p[k]) / d[k], t2 = (hi[k] - p[k]) / d[k];
    a = Math.max(a, Math.min(t1, t2)); e = Math.min(e, Math.max(t1, t2));
  }
  return a <= e;
};

test('a grid walk visits the cells a ray crosses in order, their stretches end to end', () => {
  const seen = [];
  gridWalk([0.5, 0.25, 0], unit([1, 0.7, 0]), 0, 0, 1, 8, 0, 6, -1, 64, (i, j, a, b, axis) => { seen.push({i, j, a, b, axis}); return null; });
  assert.deepEqual(seen.slice(0, 4).map(c => [c.i, c.j, c.axis]), [[0, 0, -1], [1, 0, 0], [1, 1, 1], [2, 1, 0]]);
  for (let k = 1; k < seen.length; k++) {
    assert.ok(near(seen[k].a, seen[k - 1].b, 1e-12), 'end to end');
    assert.equal(Math.abs(seen[k].i - seen[k - 1].i) + Math.abs(seen[k].j - seen[k - 1].j), 1, 'one side at a time');
  }
  assert.ok(near(seen.at(-1).b, 6, 1e-12));
  // A cell's visit that returns something ends the walk; so do the grid's side and the limit.
  assert.equal(gridWalk([0.5, 0.5, 0], [1, 0, 0], 0, 0, 1, 8, 0, 100, -1, 64, i => (i === 3 ? 'three' : null)), 'three');
  let n = 0;
  assert.equal(gridWalk([0.5, 0.5, 0], [1, 0, 0], 0, 0, 1, 8, 0, 100, -1, 64, () => { n++; return null; }), null);
  assert.equal(n, 8);
  n = 0;
  gridWalk([0.5, 0.5, 0], [1, 0, 0], 0, 0, 1, 8, 0, 100, -1, 3, () => { n++; return null; });
  assert.equal(n, 3);
});

test('the trace meets a slab straddling the surface wherever the bent ray passes through its submerged half metre', () => {
  // A plank 1 m thick at the surface (19.5 to 20.5 m; the field cuts it at the plane), seen from 3.5 m over the water 8 m off its end and 2 m off its
  // long side: the rays bent at the surface in front of it meet its submerged sides within a few tens of centimetres of the surface. The earlier trace met 23 of
  // the 44 that meet its end and none past the first step for some long-side rays.
  const slab = {x0: 160, x1: 185, y0: 75, y1: 77.4, bottom: 19.5, top: 20.5, colour: [0.6, 0.3, 0.1]};
  const levels = [{x0: 170, y0: 60, texel: 1 / 32, n: 1024}, {x0: 0, y0: 0, texel: 0.5, n: 1024}];
  const field = fieldOf([slab], levels, 20);
  for (const [eye, from, step, along] of [[[192, 76.2, 23.5], [185.003, 76.2], [0.01, 0], 'its end'], [[172.3, 65, 22], [172.3, 73.903], [0, 0.011], 'its side']]) {
    let met = 0, agree = 0;
    for (let k = 0; k < 100; k++) {
      const p = [from[0] + step[0] * k, from[1] + step[1] * k, 20], t = refract(unit(p.map((c, n) => c - eye[n]))), end = (12 - 20) / t[2];
      const truth = meets(p, t, {...slab, top: 20}, end), hit = traceField(p, t, field, end);
      met += truth;
      agree += truth === (hit.kind === 'hit');
      if (truth && hit.kind === 'hit') assert.ok(Math.abs(hit.point[2] - 19.75) <= 0.25 + 1e-9, JSON.stringify(hit));
    }
    assert.ok(met >= 30, `${along}: ${met} rays meet it`);
    assert.equal(agree, 100, `${along}: the trace meets it exactly where the bent ray does`);
  }
});

test('the trace meets a wall a texel thin and a column held as a sheet, at any slant', () => {
  // A wall 1/16 m thick and 6 m tall, and a sheet (top and bottom at one height: what the earlier field held for a box open underneath).
  const wall = {x0: 20, x1: 20.0625, y0: 0, y1: 64, bottom: 4, top: 10, colour: [1, 1, 1]};
  const sheet = {x0: 40, x1: 46, y0: 10, y1: 16, bottom: 6.5, top: 6.5, colour: [1, 0, 1]};
  const fine = {x0: 0, y0: 0, texel: 1 / 16, n: 1024};
  const field = fieldOf([wall, sheet], [fine], 10);
  for (let k = 0; k < 200; k++) {
    const t = unit([1, 0.13 * (k % 7), -(0.25 + k / 120)]), p = [20 - 6 * t[0] / Math.hypot(t[0], t[1]), 12, 10];
    const hit = traceField(p, t, field, 40);
    assert.equal(hit.kind === 'hit', meets(p, t, wall, 40), JSON.stringify({k, hit}));
  }
  for (let k = 0; k < 64; k++) {
    const p = [38 + k * 0.1, 13, 10], t = unit([0.4, 0.05, -1]);
    const hit = traceField(p, t, field, 40);
    assert.equal(hit.kind === 'hit' && hit.face === 'top', meets(p, t, sheet, 40), JSON.stringify({k, hit}));
  }
});

test('the coarse cells hold the highest top and the lowest bottom of their texels, and the walk skips the empty ones', () => {
  const field = fieldOf([block], [coarse], 10);
  // The block covers texels 20 to 23 east and 16 to 27 north (0.5 m texels): coarse cell (1, 1) of 16 x 16 texels holds it, the others nothing.
  assert.deepEqual(coarseCell(field, 0, 1, 1), [2, 6, Infinity, -Infinity]);
  assert.deepEqual(coarseCell(field, 0, 0, 0), [Infinity, -Infinity, Infinity, -Infinity]);
  let reads = 0;
  const counted = {...field, top: (...a) => { reads++; return field.top(...a); }};
  assert.equal(traceField([1, 1, 9], unit([1, 0.05, -0.02]), counted, 7).kind, 'none');
  assert.ok(reads <= 2 * FIELD_COARSE * FIELD_COARSE, `the texels of the empty cells are read once, for their cells: ${reads}`);
  // The page's own coarse cells, when it gives them, are read instead.
  const given = {...field, coarse: () => [Infinity, -Infinity]};
  assert.equal(traceField([11, 11, 10], unit([0.1, 0, -1]), given, 50).kind, 'none');
});

test('a field serves only the water at its own plane: a mesh of surfaces at 20 and 40 m traces its 20 m field from 20 m only', () => {
  const field = fieldOf([block], [coarse], 10);
  assert.equal(fieldFor(field, 10), field);
  assert.equal(fieldFor(field, 10 + FIELD_PLANE_TOLERANCE / 2), field);
  assert.equal(fieldFor(field, 30), null);
  assert.equal(fieldFor({...field, height: undefined}, 30)?.box, field.box, "a field that names no plane serves any (the tests' fields)");
  assert.equal(fieldFor(null, 10), null);
  const bed = {x0: 0, y0: 0, size: 64, heightAt: () => 0};
  const input = {view: unit([0.1, 0, -1]), distance: 10, forward: unit([0.1, 0, -1]), normal: [0, 0, 1], pane: false, sceneZ: Infinity, eye: [10, 11, 20], top: 10, ocean: null};
  assert.equal(bedRay(input, () => Infinity, bed, field).reason, 'structure');
  assert.equal(bedRay({...input, eye: [10, 11, 40], distance: 10, top: 30}, () => Infinity, bed, field).reason !== 'structure', true);
});

test('the field passes draw a box open underneath as a column down to the floor, a piece the plane does not cut at its own height, and their coarse cells from the texels', () => {
  const made = [];
  class Material { constructor(o) { Object.assign(this, o); made.push(this); } dispose() {} }
  class V { set() { return this; } copy() { return this; } }
  const THREE = {RawShaderMaterial: Material, GLSL3: '300 es', DoubleSide: 2, Color: class extends V { setRGB() { return this; } }, Vector3: V,
    OrthographicCamera: class { constructor() { this.quaternion = {setFromAxisAngle() {}}; this.layers = {set() {}}; } }, Box3: V};
  createFieldPasses({THREE, engine: {renderer: {}, scene: {}}});
  const [top, bottom, over, count] = made, source = readFileSync(new URL('./view3d-field.js', import.meta.url), 'utf8');
  assert.match(bottom.fragmentShader, /!gl_FrontFacing && !\(u_alphaTest > 0\.0\) \? 1\.0 - z : z,/);
  assert.match(source, /if \(open && low \+ u_floor <= \$\{FIELD_DEPTH\}\.0 && mark < 0\.75\) low = -u_floor;/);
  // The second look of each, from the water kept, and the counts: every face counts, a leaf none.
  assert.match(top.fragmentShader, /if \(u_under > 0\.5 && !\(vZ - u_plane < texelFetch\(u_over, .*\)\.r\)\) discard;/);
  assert.match(bottom.fragmentShader, /if \(!\(at > -5000\.0 && z >= at\)\) discard;/);
  assert.match(count.fragmentShader, /if \(u_alphaTest > 0\.0\) discard;/);
  assert.deepEqual([count.name, count.depthTest, count.depthWrite], ['anax-field-count', false, false]);
  // The plane's cut (cutByPlane, ADR 0076 amended 2026-12-22), a back face at its own height elsewhere and marked for the bottom pass; leaves are sheets.
  assert.match(top.fragmentShader, /bool back = !gl_FrontFacing && !\(u_alphaTest > 0\.0\), cut = false;\s+float solids = 0\.0;\s+if \(back && u_cut > 0\.5 && u_under < 0\.5\)/);
  assert.match(top.fragmentShader, /cut = over\.r > over\.g \|\| over\.a > 0\.5;/);
  assert.match(top.fragmentShader, /cut \? 0\.0 : min\(vZ - u_plane, 0\.0\)\);\s+fragMark = vec4\(back \? \(cut \? solids \/ 255\.0 : 1\.0\) : 0\.0\);/);
  assert.match(over.fragmentShader, /if \(u_alphaTest > 0\.0\) discard;/);
  assert.match(over.fragmentShader, /gl_FrontFacing \? vec4\(0\.0, near, 0\.0, -1\.0\) : vec4\(near, 0\.0, 0\.0, 1\.0\);/);
  assert.deepEqual([over.depthTest, over.depthWrite], [false, false], 'every face over the plane counts');
  assert.ok(FIELD_SIZE % FIELD_COARSE === 0 && FIELD_CELLS * FIELD_COARSE >= 2 * FIELD_SIZE / 8, 'whole coarse cells; the walk reaches far enough');
});

// ADR 0076 amended 2026-12-22 (two solids a texel): what the passes make of a texel's faces, [height under the plane, 1 a front face seen from above, -1 a
// back one, 0 a masked sheet].
const slab = (low, high) => [[high, 1], [low, -1]], heights = solids => solids.map(s => [s.top, s.bottom]);
test('a column holds the thing that floats and what it floats over as two solids, with the tallest open water between them', () => {
  // A fish over a coral in 10 m of water, and a platform at the surface over a city 240 m down.
  assert.deepEqual(columnOf([...slab(-4, -3.7), ...slab(-9, -6)]), [{top: -3.7, bottom: -4, kept: null}, {top: -6, bottom: -9, kept: null}]);
  assert.deepEqual(heights(columnOf([...slab(-3, -1), ...slab(-245, -240)], {floor: 267})), [[-1, -3], [-240, -245]]);
  // One thing, two that touch, and two closer than FIELD_GAP are one.
  assert.deepEqual(heights(columnOf(slab(-6, -4))), [[-4, -6]]);
  assert.deepEqual(heights(columnOf([...slab(-6, -4), ...slab(-8, -6)])), [[-4, -8]]);
  assert.deepEqual(heights(columnOf([...slab(-6, -4), ...slab(-8, -6 - FIELD_GAP / 2)])), [[-4, -8]]);
  // Things that run into each other are one, with water under them; things inside a closed solid do not hollow it.
  assert.deepEqual(heights(columnOf([...slab(-3, -1), ...slab(-4, -2), ...slab(-9, -8)])), [[-1, -4], [-8, -9]]);
  assert.deepEqual(columnOf([...slab(-9, -1), ...slab(-3, -2), ...slab(-8, -7)]), [{top: -1, bottom: -9, kept: null}]);
  assert.deepEqual(columnOf([]), []);
});

test('a third solid is one with its nearer neighbour, and the field says how much of that to believe', () => {
  const [upper, lower] = columnOf([...slab(-2, -1), ...slab(-4, -3), ...slab(-10, -9)]);
  assert.deepEqual([upper.top, upper.bottom, lower.top, lower.bottom, lower.kept], [-1, -4, -9, -10, null], 'the shorter water is filled');
  // The solid of two things is kept from its top to the first sample in the water between them where the screen cannot say.
  const step = 9 / FIELD_SAMPLES;
  assert.ok(upper.kept * 3 >= 1 - 1e-9 && upper.kept * 3 <= 1 + step, `${upper.kept}`);
  const under = columnOf([...slab(-2, -1), ...slab(-8, -7), ...slab(-10, -9)])[1];
  assert.ok(under.top === -7 && under.bottom === -10 && under.kept * 3 >= 1 - 1e-9 && under.kept * 3 <= 1 + step, JSON.stringify(under));
  // A solid taller than FIELD_TALL is doubted where it stands alone, or where its column's faces do not pair up; a tower whose neighbours hold it is not.
  const tower = [[-10, 1], [-240, -1]];
  assert.deepEqual([8, 2].map(beside => columnOf([...slab(-2, -1), ...tower], {floor: 267, beside})[1].kept), [null, 0]);
  assert.equal(columnOf([[-10, 1], [-20, 1], [-60, -1]], {floor: 267})[0].kept, 1);
  assert.ok(FIELD_TALL > 20, 'water 20 m deep has none');
  assert.equal(columnOf([[-6, 1]], {beside: 0})[0].kept, null, 'a post the ground cuts, whose column goes on to the field\'s floor, is as tall as its faces');
});

test('posts through the surface, pieces, sheets and what the ground cuts keep their shapes with something under or over them', () => {
  // A post through the surface that ends over a box, one that runs up into its deck, and one that goes down to the bed.
  assert.deepEqual(heights(columnOf([[-2, -1], ...slab(-9, -6)], {over: [[3, 1]]})), [[0, -2], [-6, -9]]);
  assert.deepEqual(heights(columnOf([[-2, -1], ...slab(-9, -6)], {over: [[2, -1], [2.5, 1], [2.8, 1]]})), [[0, -2], [-6, -9]]);
  assert.deepEqual(heights(columnOf([[-10, -1]], {over: [[3, 1]]})), [[0, -10]]);
  assert.deepEqual(columnOf([], {over: [[3, 1]]}), []);
  // A box the ground cuts (no bottom left) reaches the field's floor, alone and under a fish; in a deep field only near the floor.
  assert.deepEqual(heights(columnOf([[-6, 1]])), [[-6, -FIELD_DEPTH]]);
  assert.deepEqual(heights(columnOf([...slab(-4, -3.7), [-6, 1]])), [[-3.7, -4], [-6, -FIELD_DEPTH]]);
  assert.deepEqual(heights(columnOf([...slab(-3, -1), [-60, 1]], {floor: 267})), [[-1, -3], [-60, -60]]);
  // An open piece that looks down, over a solid and under a fish; an inside-out box, alone, over a solid and under one: each ends where it is.
  assert.deepEqual(heights(columnOf([[-3, -1], ...slab(-9, -6)])), [[-3, -3], [-6, -9]]);
  assert.deepEqual(heights(columnOf([...slab(-4, -3.7), [-8, -1]])), [[-3.7, -4], [-8, -8]]);
  assert.deepEqual(heights(columnOf([[-3, -1], [-4, 1]])), [[-3, -4]]);
  assert.deepEqual(heights(columnOf([[-3, -1], [-4, 1], ...slab(-9, -6)])), [[-3, -4], [-6, -9]]);
  assert.deepEqual(heights(columnOf([...slab(-2, -1), [-6, -1], [-7, 1]])), [[-1, -2], [-6, -7]], 'no pole down to the floor');
  // A sheet over a sheet: leaves (masked) and a plane with two faces at one height; an open sheet that looks up, over a solid.
  assert.deepEqual(heights(columnOf([[-3, 0], [-7, 0]])), [[-3, -3], [-7, -7]]);
  assert.deepEqual(heights(columnOf([[-3, 1], [-3, -1], [-7, 1], [-7, -1]])), [[-3, -3], [-7, -7]]);
  assert.equal(columnOf([[-3, 1], ...slab(-9, -6)]).length, 1, 'a lone face that looks up may be the top of a solid the ground cuts: one, as before');
});

// A field whose texels hold up to two solids: boxes {x0, y0, x1, y1, bottom, top, colour, kept} by layer, at most one a texel in each.
function layeredField(first, second, levels, height) {
  const of = (level, i, j, layer = 0) => {
    const f = levels[level], x = f.x0 + (i + 0.5) * f.texel, y = f.y0 + (j + 0.5) * f.texel;
    return (layer ? second : first).find(b => x >= b.x0 && x < b.x1 && y >= b.y0 && y < b.y1) ?? null;
  };
  const bounds = [...first, ...second].map(b => ({x0: b.x0, y0: b.y0, z0: b.bottom, x1: b.x1, y1: b.y1, z1: b.top}));
  return {levels, height, layers: 2, box: structureBox(bounds, levels, height), top: (...t) => { const b = of(...t); return b ? Math.min(b.top, height) : -Infinity; },
    bottom: (...t) => of(...t)?.bottom ?? Infinity, colour: (...t) => of(...t)?.colour ?? [0, 0, 0], doubted: (...t) => of(...t)?.kept ?? null};
}
// The distance along the ray from p along d to where it enters the box, or null.
function enters(p, d, b) {
  let a = 0, e = Infinity;
  const lo = [b.x0, b.y0, b.bottom], hi = [b.x1, b.y1, b.top];
  for (let k = 0; k < 3; k++) {
    if (d[k] === 0) { if (p[k] < lo[k] || p[k] > hi[k]) return null; continue; }
    const t1 = (lo[k] - p[k]) / d[k], t2 = (hi[k] - p[k]) / d[k];
    a = Math.max(a, Math.min(t1, t2)); e = Math.min(e, Math.max(t1, t2));
  }
  return a <= e ? a : null;
}
// A yellow box (x 14 to 16, z 7 to 8) over a red one (x 10 to 20, z 1 to 3): under the yellow one the red is the second solid, beside it the first.
const yellow = {x0: 14, y0: 10, x1: 16, y1: 12, bottom: 7, top: 8, colour: [1, 1, 0]}, red = {x0: 10, y0: 6, x1: 20, y1: 16, bottom: 1, top: 3, colour: [1, 0, 0]};
const around = [{...red, x1: 14}, {...red, x0: 16}, {...red, x0: 14, x1: 16, y1: 10}, {...red, x0: 14, x1: 16, y0: 12}], beneath = {...red, x0: 14, x1: 16, y0: 10, y1: 12};

test('a ray passes through the water between two solids and meets the lower one, whose colour and faces are its own', () => {
  const field = layeredField([yellow, ...around], [beneath], [coarse], 10);
  // At many slants, against the two boxes met exactly: the same hit, height and colour.
  let through = 0, lower = 0, met = 0;
  for (let k = 0; k < 600; k++) {
    const d = unit([Math.cos(k), Math.sin(k), -(0.3 + 0.01 * (k % 90))]), aim = [13 + 0.41 * (k % 11), 9.2 + 0.37 * (k % 13), 3], p = aim.map((c, n) => c - d[n] * (10 - 3) / -d[2]);
    const hit = traceField(p, d, field, 60);
    const first = [yellow, red].map(b => ({b, s: enters(p, d, b)})).filter(r => r.s !== null).sort((a, b) => a.s - b.s)[0];
    assert.ok(first && hit.kind === 'hit' && near(hit.s, first.s, 1e-9), JSON.stringify({k, hit, first}));
    assert.deepEqual(field.colour(hit.texel[2], hit.texel[0], hit.texel[1], hit.layer), first.b.colour, JSON.stringify({k, hit}));
    met++;
    if (first.b === red && enters(p, d, {...yellow, bottom: 3.01}) !== null) through++;
    if (hit.layer === 1) lower++;
  }
  assert.ok(met === 600 && through > 60 && lower > 20, `${through} rays went through where the streak was, ${lower} met the second solid`);
});

test('the lower solid\'s side and the upper\'s underside are met with their own normals; a post through the surface stands over a box', () => {
  const post = {x0: 14, y0: 10, x1: 16, y1: 12, bottom: 6, top: 14, colour: [0.4, 0.2, 0.1]};
  const field = layeredField([post], [beneath], [coarse], 10);
  const side = traceField([4, 11, 10], unit([1, 0, -0.8]), field, 60);
  assert.deepEqual([side.layer, side.face, near(side.point[0], 14), near(side.point[2], 2)], [1, 'side', true, true], JSON.stringify(side));
  assert.ok(side.normal[0] < -0.85 && side.normal[2] === 0, JSON.stringify(side.normal));
  const above = traceField([10, 11, 10], unit([1, 0, -0.5]), field, 60);
  assert.deepEqual([above.layer, above.face, near(above.point[2], 8)], [0, 'side', true], 'the post, cut at the plane');
  assert.equal(field.top(0, 28, 20, 0), 10);
  const under = traceField([10, 11, 1.8], unit([1, 0, 0.85]), field, 60);
  assert.deepEqual([under.layer, under.face, near(under.point[2], 6)], [0, 'bottom', true], JSON.stringify(under));
  assert.equal(traceField([5, 11, 5], [1, 0, 0], field, 60).kind, 'none', 'level through the water between them');
  // A point is in a solid by either layer: under the yellow box the red one goes on, with no wall where it changes layer.
  const joined = layeredField([yellow, ...around], [beneath], [coarse], 10);
  assert.ok(inColumn(joined, [15, 11, 2]) && inColumn(joined, [12, 11, 2]) && !inColumn(joined, [15, 11, 5]) && inColumn(joined, [15, 11, 7.5]));
  assert.deepEqual(fieldNormal(joined, [15.25, 11.25, 2], 0.5, [0, 0, 9]), [0, 0, 9], 'inside the red box: no side there');
});

test('the coarse cells hold each solid\'s range, and a ray in the water between them reads no texel', () => {
  assert.deepEqual(coarseCell(layeredField([yellow, ...around], [beneath], [coarse], 10), 0, 1, 1), [1, 8, 1, 3]);
  const wide = {x0: 8, x1: 24, y0: 8, y1: 16}, field = layeredField([{...yellow, ...wide}], [{...red, ...wide}], [coarse], 10);
  let reads = 0;
  const counted = {...field, top: (...a) => { reads++; return field.top(...a); }};
  for (let I = 0; I < 4; I++) for (let J = 0; J < 4; J++) coarseCell(counted, 0, I, J);
  reads = 0;
  assert.equal(traceField([6, 11, 5.2], unit([1, 0.01, -0.01]), counted, 30).kind, 'none');
  assert.equal(reads, 0);
  assert.equal(traceField([6, 11, 5.2], unit([1, 0.01, -0.3]), counted, 30).layer, 1);
});

test('a doubted solid is met where the screen shows it, passed through where the eye sees through it, and by its kept share where the screen cannot say', () => {
  const ring = {x0: 14, y0: 10, x1: 16, y1: 12, bottom: 3, top: 9, colour: [1, 1, 1], kept: 1 / 6};
  const field = layeredField([ring], [], [coarse], 10), p = [9, 11, 10], d = unit([1, 0, -0.8]);
  assert.equal(traceField(p, d, field, 60).kind, 'hit', 'without a word from the screen it stands');
  assert.equal(traceField(p, d, field, 60, () => 1).kind, 'hit');
  assert.equal(traceField(p, d, field, 60, () => -1).kind, 'none');
  assert.equal(traceField(p, d, field, 60, () => 0).kind, 'none', 'hidden or off the screen, 3 m under its top: only the first metre is kept');
  assert.equal(traceField([13, 11, 10], d, field, 60, () => 0).face, 'top');
  assert.equal(traceField(p, d, layeredField([{...ring, kept: null}], [], [coarse], 10), 60, () => -1).kind, 'hit', 'a solid that is not doubted is not asked about');
  // Seen to be water down to 4 m: the ray goes on to there.
  const steep = traceField([13.9, 11, 10], unit([0.15, 0, -1]), field, 60, q => (q[2] > 4 ? -1 : 1));
  assert.ok(steep.kind === 'hit' && steep.point[2] <= 4 && steep.point[2] > 3, JSON.stringify(steep));
  // The lower solid keeps from its bottom.
  const low = layeredField([], [ring], [coarse], 10);
  assert.equal(traceField(p, d, low, 60, () => 0).kind, 'none');
  assert.equal(traceField([5.7, 11, 10], unit([1, 0, -0.8]), low, 60, () => 0).layer, 1);
  assert.deepEqual([soundAt(30, 20), soundAt(20.3, 20), soundAt(12, 20), soundAt(NaN, 20), soundAt(Infinity, 20), soundAt(5, -1)], [-1, 1, 0, 0, -1, 0]);
  // bedRay asks the opaque depth: nothing drawn along the camera's ray to the point, so there is water; something drawn right there, and it stands.
  const bed = {x0: 0, y0: 0, size: 64, heightAt: () => 0}, eye = [5, 11, 16], view = unit([1, 0, -0.75]);
  const input = {view, distance: 6 / 0.75 * Math.hypot(1, 0.75), forward: view, normal: [0, 0, 1], pane: false, sceneZ: Infinity, eye, top: 10, ocean: null};
  assert.equal(bedRay(input, () => Infinity, bed, field).reason, 'bed');
  const face = dir => (14 - eye[0]) / dir[0] * (dir[0] * view[0] + dir[1] * view[1] + dir[2] * view[2]);
  assert.equal(bedRay(input, face, bed, field).reason, 'structure');
});
